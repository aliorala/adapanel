using System.Text.RegularExpressions;
using AdaPanel.Core.Common;
using AdaPanel.Core.Dtos.Databases;
using AdaPanel.Core.Dtos.Settings;
using AdaPanel.Core.Interfaces;
using AdaPanel.Api.Controllers;
using AdaPanel.Infrastructure.Database;
using AdaPanel.Infrastructure.Options;
using AdaPanel.Infrastructure.Support;
using Xunit;

namespace AdaPanel.Infrastructure.Tests;

/// <summary>
/// The server-wide "Remote access" switch (3306). Addresses come from the per-user records only; the
/// request's IP box used to be accepted and ignored. A simulated firewall is used: no real rule is touched.
/// </summary>
[Collection("Database account lifecycle")]
public sealed class RemoteDbAccessLegacyEndpointTests : IDisposable
{
    private readonly string root = Path.Combine(Path.GetTempPath(), "adapanel-remote-legacy-" + Guid.NewGuid().ToString("N"));
    private readonly JsonFileStore files;
    private readonly FakeFirewall firewall = new();

    public RemoteDbAccessLegacyEndpointTests()
    {
        Directory.CreateDirectory(root);
        files = new JsonFileStore(Microsoft.Extensions.Options.Options.Create(new PanelRuntimeOptions { DataRoot = root }));
    }

    private RemoteDbAccessService Service() =>
        new(new Preferences(), null!, null!, null!, [], null!, null!, files) { Firewall = new RemoteFirewall(firewall.Run) };

    private Task Seed(params (string User, string Mode, string[] Origins)[] users) =>
        files.WriteAsync("config/remote-db.json", new RemoteDbAccessService.RemoteDbState
        {
            Users = users.ToDictionary(x => $"mariadb|{x.User}",
                x => new RemoteDbAccessService.RemoteUserAccessState { Mode = x.Mode, Origins = [.. x.Origins] })
        });

    [Fact]
    public async Task EnableWithTypedIpIsRejectedAndNothingIsTouched()
    {
        await Seed(("site_a", "allowlist", ["198.51.100.7"]));
        var error = await Assert.ThrowsAsync<AppException>(() => Service().SetAsync(
            new UpdateRemoteDbAccessRequest { Enabled = true, AllowedIp = "203.0.113.9" }));
        Assert.Equal("database.remote_allowed_ip_unsupported", error.MessageKey);
        Assert.Empty(firewall.Scripts);
    }

    [Fact]
    public async Task DisableAlwaysWorksEvenWithAStaleIpNoUsersAndAnImportHoldingTheEngine()
    {
        firewall.Rule = ["Any"];
        using var importRunning = await DatabaseLifecycle.EnterSharedEngineAsync("mariadb");
        var result = await Service().SetAsync(new UpdateRemoteDbAccessRequest { Enabled = false, AllowedIp = "203.0.113.9" });
        Assert.Null(firewall.Rule);
        Assert.False(result.Enabled);
        Assert.Empty(result.FirewallAddresses);
    }

    [Fact]
    public async Task EnableOpensExactlyTheUserRecordAddressesAndReadsThemBack()
    {
        await Seed(("site_a", "allowlist", ["198.51.100.7", "10.0.0.0/8"]), ("closed_user", "closed", []));
        var result = await Service().SetAsync(new UpdateRemoteDbAccessRequest { Enabled = true });
        Assert.Equal(["198.51.100.7", "10.0.0.0/8"], firewall.Rule);
        Assert.True(result.Enabled);
        Assert.False(result.AnywhereOpen);
        Assert.Equal(["198.51.100.7", "10.0.0.0/8"], result.FirewallAddresses);
        var source = Assert.Single(result.Sources);
        Assert.Equal("site_a", source.UserName);
        Assert.Equal("allowlist", source.Mode);
    }

    [Fact]
    public async Task AnywhereRecordNeedsExtraConfirmationBeforeEnabling()
    {
        await Seed(("site_a", "allowlist", ["198.51.100.7"]), ("rsmc", "anywhere", ["%"]));
        var error = await Assert.ThrowsAsync<AppException>(() => Service().SetAsync(new UpdateRemoteDbAccessRequest { Enabled = true }));
        Assert.Equal("database.remote_anywhere_not_confirmed", error.MessageKey);
        Assert.Null(firewall.Rule);
        var result = await Service().SetAsync(new UpdateRemoteDbAccessRequest { Enabled = true, ConfirmAnywhere = true });
        Assert.True(result.AnywhereOpen);
        Assert.Equal(["Any"], result.FirewallAddresses);
        Assert.Contains(result.Sources, x => x.UserName == "rsmc" && x.Mode == "anywhere");
    }

    [Fact]
    public async Task EnableWithoutAnyUserAccessIsRefused()
    {
        var error = await Assert.ThrowsAsync<AppException>(() => Service().SetAsync(new UpdateRemoteDbAccessRequest { Enabled = true }));
        Assert.Equal("database.remote_no_user_access", error.MessageKey);
    }

    [Fact]
    public async Task UnreadableFirewallIsReportedAsUnknownNotAsClosed()
    {
        firewall.Garbage = true;
        var result = await Service().GetAsync();
        Assert.Equal("database.remote_firewall_unknown", result.WarningKey);
    }

    [Fact]
    public async Task ExistingRulesAndUserRecordsAreNeverChangedByReading()
    {
        await Seed(("rsmc", "anywhere", ["%"]));
        firewall.Rule = ["Any"];
        await Service().GetAsync();
        Assert.Equal(["Any"], firewall.Rule);
        Assert.DoesNotContain(firewall.Scripts, x => x.Contains("New-NetFirewallRule") || x.Contains("Remove-NetFirewallRule"));
        var state = await files.ReadAsync("config/remote-db.json", new RemoteDbAccessService.RemoteDbState());
        Assert.Equal("anywhere", state.Users["mariadb|rsmc"].Mode);
    }

    // ---- Live data: rule = Any, rsmc_alarmm and iptvhub "%", top-level enabled=false / allowedIp="".
    [Fact]
    public async Task LiveData_ReadingAndListingChangeNeitherTheAnyRuleNorTheTwoRecordsAndTheScreenShowsTheWallNotTheOldFlag()
    {
        await files.WriteAsync("config/remote-db.json", new RemoteDbAccessService.RemoteDbState
        {
            Enabled = false,
            AllowedIp = "",
            Users = new Dictionary<string, RemoteDbAccessService.RemoteUserAccessState>
            {
                ["mariadb|rsmc_alarmm"] = new() { Mode = "anywhere", Origins = ["%"] },
                ["mariadb|iptvhub"] = new() { Mode = "anywhere", Origins = ["%"] }
            }
        });
        firewall.Rule = ["Any"];
        var before = await File.ReadAllTextAsync(Path.Combine(root, "config", "remote-db.json"));

        var shown = await Service().GetAsync();

        // The legacy top-level flag says "off"; the wall says "Any": the screen must report the wall.
        Assert.True(shown.Enabled);
        Assert.True(shown.AnywhereOpen);
        Assert.Equal(["Any"], shown.FirewallAddresses);
        Assert.Equal(["iptvhub", "rsmc_alarmm"], shown.Sources.Select(x => x.UserName).OrderBy(x => x));
        Assert.All(shown.Sources, x => Assert.Equal("anywhere", x.Mode));
        Assert.Equal(["Any"], firewall.Rule);
        Assert.DoesNotContain(firewall.Scripts, x => x.Contains("New-NetFirewallRule") || x.Contains("Remove-NetFirewallRule"));
        Assert.Equal(before, await File.ReadAllTextAsync(Path.Combine(root, "config", "remote-db.json")));
    }

    [Fact]
    public void AuditTextNamesTheAppliedAddressesNotTheRequestedOnes()
    {
        var request = new UpdateRemoteDbAccessRequest { Enabled = true, AllowedIp = "203.0.113.9" };
        var applied = new RemoteDbAccessDto
        {
            Enabled = true, FirewallAddresses = ["Any"], AnywhereOpen = true,
            Sources = [new RemoteDbAccessSourceDto { UserName = "rsmc", Mode = "anywhere", Origins = ["%"] }]
        };
        var text = DatabasesController.DescribeAppliedRemoteAccess(request, applied);
        Assert.Contains("rule now allows: Any", text);
        Assert.Contains("rsmc [anywhere: %]", text);
        Assert.DoesNotContain("203.0.113.9", text);
    }

    [Fact]
    public async Task CloseThatLandedMeanwhileStopsTheOlderRequestFromWritingTheRule()
    {
        var wall = new RemoteFirewall(firewall.Run);
        var snapshot = RemoteFirewall.Snapshot(3306);
        // A slower open/user-setting/cleanup request already read its records; then someone closes.
        await new RemoteFirewall(firewall.Run).RemoveAsync(3306, default);
        var error = await Assert.ThrowsAsync<AppException>(() => wall.SyncAsync(3306, ["198.51.100.7"], default, snapshot));
        Assert.Equal("database.remote_closed_meanwhile", error.MessageKey);
        Assert.Null(firewall.Rule);
        // A request that starts after the close is not stale.
        await wall.SyncAsync(3306, ["198.51.100.7"], default, RemoteFirewall.Snapshot(3306));
        Assert.Equal(["198.51.100.7"], firewall.Rule);
    }

    public void Dispose() => Directory.Delete(root, true);

    private sealed class Preferences : IPanelPreferencesService
    {
        public Task<PanelPreferencesDto> GetAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult(new PanelPreferencesDto { ServerAddress = "db.example.test" });
        public Task<PanelPreferencesDto> UpdateAsync(UpdatePanelPreferencesRequest request, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();
    }

    /// <summary>Simulates Get/New/Remove-NetFirewallRule by script text; never runs PowerShell.</summary>
    internal sealed class FakeFirewall
    {
        public List<string>? Rule;
        public bool Garbage;
        public bool FailWrites;
        public Func<Task>? OnRead;
        public List<string> Scripts { get; } = [];

        public async Task<CommandResult> Run(string script, CancellationToken token)
        {
            Scripts.Add(script);
            var result = Execute(script);
            // The reader already got its answer; the "meanwhile" action happens after it.
            if (script.Contains("ADAPANEL-KURAL") && OnRead is not null) await OnRead();
            return result;
        }

        private CommandResult Execute(string script)
        {
            if (Garbage) return new CommandResult { ExitCode = 0, StandardOutput = "???" };
            if (script.Contains("ADAPANEL-KURAL"))
                return new CommandResult { StandardOutput = Rule is null ? "ADAPANEL-KURAL-YOK" : "ADAPANEL-KURAL=" + string.Join(";", Rule) };
            // A script that deletes the rule first and only then fails writing has already lost the rule.
            if (FailWrites && script.Contains("Remove-NetFirewallRule") && !script.Contains("Set-NetFirewallRule")
                && script.IndexOf("Remove-NetFirewallRule", StringComparison.Ordinal) < script.IndexOf("New-NetFirewallRule", StringComparison.Ordinal))
                Rule = null;
            if (FailWrites && (script.Contains("New-NetFirewallRule") || script.Contains("Set-NetFirewallRule") || script.Contains("Remove-NetFirewallRule")))
                return new CommandResult { ExitCode = 1, StandardError = "access denied" };
            if (script.Contains("New-NetFirewallRule") || script.Contains("Set-NetFirewallRule"))
            {
                // "if exists Set else New": a script that removes the rule first loses it even if the write then fails.
                Rule = [.. Regex.Match(script, @"-RemoteAddress (\S+)").Groups[1].Value.Split(',')];
            }
            else if (script.Contains("Remove-NetFirewallRule"))
                Rule = null;
            return new CommandResult();
        }
    }
}
