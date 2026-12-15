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
    private readonly Func<string, CancellationToken, Task<CommandResult>> run =
        runner ?? ((script, token) => ProcessRunner.RunPowerShellAsync(script, token));

    /// <summary>
    /// Rule name contains the port so every engine has its own rule. The 3306 name equals the one the
    /// first version of the service used on purpose: otherwise the old rule would be orphaned and the
    /// panel would say "closed" while the port stayed open.
    /// </summary>
    internal static string RuleName(int port) => $"AdaPanel RemoteDB {port}";

    /// <summary>Rewrites the rule for exactly <paramref name="addresses"/>; an empty list removes it.</summary>
    internal async Task SyncAsync(int port, IReadOnlyList<string> addresses, CancellationToken cancellationToken)
    {
        if (addresses.Count == 0)
        {
            await RemoveAsync(port, cancellationToken);
            return;
        }

        var script =
            $"$ErrorActionPreference = 'Stop'; " +
            $"Remove-NetFirewallRule -DisplayName '{RuleName(port)}' -ErrorAction SilentlyContinue | Out-Null; " +
            $"New-NetFirewallRule -DisplayName '{RuleName(port)}' -Direction Inbound -Action Allow -Protocol TCP " +
            $"-LocalPort {port} -RemoteAddress {string.Join(",", addresses)} -Profile Any | Out-Null";

        var result = await run(script, cancellationToken);
        if (!result.Success)
        {
            throw new AppException("database.remote_firewall_failed", 500, 500, result.StandardError);
        }
    }

    /// <summary>
    /// Closing is checked as strictly as opening: a rule that could not be removed (group policy, other
    /// profile, no permission) must not be reported as closed. A missing rule is not an error.
    /// </summary>
    internal async Task RemoveAsync(int port, CancellationToken cancellationToken)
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
