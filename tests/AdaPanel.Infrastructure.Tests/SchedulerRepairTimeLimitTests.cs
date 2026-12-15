using AdaPanel.Infrastructure.Scheduler;
using Xunit;

namespace AdaPanel.Infrastructure.Tests;

/// <summary>
/// Madde 28: acilis onarimi gorevlerin sure sinirini (ExecutionTimeLimit) degistirmez; PT4H'i PT0S
/// (sinirsiz) yapmak takilan bir gorevi sonsuza dek calisir birakirdi ve kullanicinin 4 saatlik secimini ezerdi.
/// DURUSTLUK NOTU: betik gercek Gorev Zamanlayici'ya karsi calistirilmaz (makineyi degistirir); metni olculur.
/// </summary>
public sealed class SchedulerRepairTimeLimitTests
{
    [Fact]
    public void TheRepairScriptNeverTouchesTheExecutionTimeLimit()
    {
        var script = SchedulerService.BuildRepairSettingsScript();

        Assert.DoesNotContain("ExecutionTimeLimit", script, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("PT4H", script, StringComparison.Ordinal);
        Assert.DoesNotContain("PT0S", script, StringComparison.Ordinal);
    }

    [Fact]
    public void TheRepairScriptStillFixesBatteryAndMissedRunSettingsOnlyInThePanelsOwnFolder()
    {
        var script = SchedulerService.BuildRepairSettingsScript();

        Assert.Contains("-TaskPath '\\AdaPanel\\'", script, StringComparison.Ordinal);
        Assert.Contains("$s.DisallowStartIfOnBatteries = $false", script, StringComparison.Ordinal);
        Assert.Contains("$s.StopIfGoingOnBatteries = $false", script, StringComparison.Ordinal);
        Assert.Contains("$s.StartWhenAvailable = $true", script, StringComparison.Ordinal);
        Assert.Contains("Set-ScheduledTask", script, StringComparison.Ordinal);
    }
}
