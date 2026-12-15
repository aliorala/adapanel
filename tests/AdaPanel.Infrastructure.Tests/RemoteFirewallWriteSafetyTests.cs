using AdaPanel.Core.Common;
using AdaPanel.Infrastructure.Database;
using AdaPanel.Infrastructure.Support;
using Xunit;

namespace AdaPanel.Infrastructure.Tests;

public sealed class RemoteFirewallWriteSafetyTests
{
    [Fact]
    public async Task FailedRuleUpdateKeepsTheExistingAnyRule()
    {
        var fake = new RemoteDbAccessLegacyEndpointTests.FakeFirewall { Rule = ["Any"], FailWrites = true };
        var firewall = new RemoteFirewall(fake.Run);
        var error = await Assert.ThrowsAsync<AppException>(() => firewall.SyncAsync(3306, ["203.0.113.5"], default));
        Assert.Equal("database.remote_firewall_failed", error.MessageKey);
        Assert.Equal(["Any"], fake.Rule);
    }

    [Fact]
    public async Task ExistingRuleIsUpdatedInPlaceAndMissingRuleIsCreated()
    {
        var fake = new RemoteDbAccessLegacyEndpointTests.FakeFirewall { Rule = ["Any"] };
        var firewall = new RemoteFirewall(fake.Run);
        await firewall.SyncAsync(3306, ["203.0.113.5", "198.51.100.0/24"], default);
        Assert.Equal(["203.0.113.5", "198.51.100.0/24"], fake.Rule);
        Assert.DoesNotContain(fake.Scripts, x => x.IndexOf("Remove-NetFirewallRule", StringComparison.Ordinal) >= 0);
    }

    [Fact]
    public async Task HangingFirewallCallEndsWithAClearErrorNotAnEndlessWait()
    {
        var firewall = new RemoteFirewall(async (_, token) => { await Task.Delay(Timeout.Infinite, token); return new CommandResult(); })
        { CallTimeout = TimeSpan.FromMilliseconds(200) };
        var error = await Assert.ThrowsAsync<AppException>(() => firewall.ReadAsync(3306, default));
        Assert.Equal("database.remote_firewall_failed", error.MessageKey);
    }

    [Fact]
    public async Task CallerCancellationStillCancels()
    {
        using var cts = new CancellationTokenSource(100);
        var firewall = new RemoteFirewall(async (_, token) => { await Task.Delay(Timeout.Infinite, token); return new CommandResult(); });
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => firewall.ReadAsync(3306, cts.Token));
    }
}
