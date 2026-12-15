using System.Collections.Concurrent;
using System.Text.RegularExpressions;
using AdaPanel.Core.Common;
using AdaPanel.Infrastructure.Support;

namespace AdaPanel.Infrastructure.Database;

/// <summary>
/// The Windows Firewall rule that opens a database port ("AdaPanel RemoteDB {port}"). The PowerShell
/// runner is injectable so tests never touch a real firewall.
/// </summary>
internal sealed partial class RemoteFirewall(Func<string, CancellationToken, Task<CommandResult>>? runner = null)
{
    private readonly Func<string, CancellationToken, Task<CommandResult>> runner =
        runner ?? ((script, token) => ProcessRunner.RunPowerShellAsync(script, token));

    /// <summary>A wall call must not hang the request (and the wall lock) for the 10 minute process default.</summary>
    internal TimeSpan CallTimeout { get; init; } = TimeSpan.FromSeconds(60);

    private async Task<CommandResult> run(string script, CancellationToken cancellationToken)
    {
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        limit.CancelAfter(CallTimeout);
        try
        {
            return await runner(script, limit.Token);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            throw new AppException("database.remote_firewall_failed", 504, 504,
                $"The firewall command did not finish within {CallTimeout.TotalSeconds:0} seconds; the rule may be unchanged.");
        }
    }

    /// <summary>
    /// Rule name contains the port so every engine has its own rule. The 3306 name equals the one the
    /// first version of the service used on purpose: otherwise the old rule would be orphaned and the
    /// panel would say "closed" while the port stayed open.
    /// </summary>
    internal static string RuleName(int port) => $"AdaPanel RemoteDB {port}";

    // Short wall lock, separate from the engine lease: closing must never wait for a long import, yet a
    // slower open/user-setting/cleanup request must not write a rule AFTER a close that came in meanwhile.
    private static readonly SemaphoreSlim WallGate = new(1, 1);
    private static readonly ConcurrentDictionary<int, long> Closes = new();

    /// <summary>Take BEFORE reading the records a later <see cref="SyncAsync"/> is based on.</summary>
    internal static long Snapshot(int port) => Closes.TryGetValue(port, out var count) ? count : 0;

    /// <summary>
    /// Rewrites the rule for exactly <paramref name="addresses"/>; an empty list removes it. If a close
    /// happened after <paramref name="snapshot"/> was taken the stale request writes nothing and says so.
    /// </summary>
    internal async Task SyncAsync(int port, IReadOnlyList<string> addresses, CancellationToken cancellationToken, long? snapshot = null)
    {
        await WallGate.WaitAsync(cancellationToken);
        try
        {
            if (snapshot is not null && Snapshot(port) != snapshot)
            {
                throw new AppException("database.remote_closed_meanwhile", 409, 409);
            }

            if (addresses.Count == 0)
            {
                await RemoveCoreAsync(port, cancellationToken);
                return;
            }

            // An existing rule is updated IN PLACE: if the write fails the old rule (and the user's connections) stays.
            var list = string.Join(",", addresses);
            var script =
                $"$ErrorActionPreference = 'Stop'; " +
                $"if (Get-NetFirewallRule -DisplayName '{RuleName(port)}' -ErrorAction SilentlyContinue) {{ " +
                $"Set-NetFirewallRule -DisplayName '{RuleName(port)}' -Direction Inbound -Action Allow -Protocol TCP " +
                $"-LocalPort {port} -RemoteAddress {list} -Profile Any -Enabled True | Out-Null }} else {{ " +
                $"New-NetFirewallRule -DisplayName '{RuleName(port)}' -Direction Inbound -Action Allow -Protocol TCP " +
                $"-LocalPort {port} -RemoteAddress {list} -Profile Any | Out-Null }}";

            var result = await run(script, cancellationToken);
            if (!result.Success)
            {
                throw new AppException("database.remote_firewall_failed", 500, 500, result.StandardError);
            }
        }
        finally
        {
            WallGate.Release();
        }
    }

    /// <summary>
    /// Closing is checked as strictly as opening: a rule that could not be removed (group policy, other
    /// profile, no permission) must not be reported as closed. A missing rule is not an error.
    /// Every successful close is counted so stale writers can recognise it.
    /// </summary>
    internal async Task RemoveAsync(int port, CancellationToken cancellationToken)
    {
        await WallGate.WaitAsync(cancellationToken);
        try
        {
            await RemoveCoreAsync(port, cancellationToken);
        }
        finally
        {
            WallGate.Release();
        }
    }

    private async Task RemoveCoreAsync(int port, CancellationToken cancellationToken)
    {
        var script =
            $"$ErrorActionPreference = 'Stop'; " +
            $"$rule = Get-NetFirewallRule -DisplayName '{RuleName(port)}' -ErrorAction SilentlyContinue; " +
            $"if ($rule) {{ Remove-NetFirewallRule -DisplayName '{RuleName(port)}' | Out-Null }}; " +
            $"if (Get-NetFirewallRule -DisplayName '{RuleName(port)}' -ErrorAction SilentlyContinue) {{ throw 'kural silinemedi' }}";

        var result = await run(script, cancellationToken);
        if (!result.Success)
        {
            throw new AppException("database.remote_firewall_failed", 500, 500, result.StandardError);
        }

        Closes.AddOrUpdate(port, 1, (_, count) => count + 1);
    }

    /// <summary>The addresses the rule REALLY allows right now. Unknown is not closed: a warning key is returned.</summary>
    internal async Task<(bool Open, IReadOnlyList<string> Addresses, string WarningKey)> ReadAsync(
        int port, CancellationToken cancellationToken)
    {
        var script =
            $"$rule = Get-NetFirewallRule -DisplayName '{RuleName(port)}' -ErrorAction SilentlyContinue | Select-Object -First 1; " +
            $"if ($rule) {{ " +
            $"$adres = (Get-NetFirewallAddressFilter -AssociatedNetFirewallRule $rule).RemoteAddress; " +
            $"[Console]::Out.WriteLine('ADAPANEL-KURAL=' + ($adres -join ';')) }} " +
            $"else {{ [Console]::Out.WriteLine('ADAPANEL-KURAL-YOK') }}";

        var result = await run(script, cancellationToken);
        var output = result.StandardOutput ?? string.Empty;

        if (output.Contains("ADAPANEL-KURAL-YOK", StringComparison.Ordinal))
        {
            return (false, [], string.Empty);
        }

        var match = OutputPattern().Match(output);
        if (!match.Success)
        {
            // UNKNOWN is not CLOSED. If PowerShell did not run, saying "closed" would be an unverified assurance.
            return (false, [], "database.remote_firewall_unknown");
        }

        var addresses = match.Groups[1].Value
            .Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .ToArray();

        return (true, addresses, string.Empty);
    }

    [GeneratedRegex(@"ADAPANEL-KURAL=(.*)", RegexOptions.Compiled)]
    private static partial Regex OutputPattern();
}
