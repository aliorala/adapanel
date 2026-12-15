using System.Reflection;
using AdaPanel.Core.Dtos.Health;
using AdaPanel.Core.Dtos.Notifications;
using AdaPanel.Core.Interfaces;
using AdaPanel.Infrastructure.Automation;
using AdaPanel.Infrastructure.Logs;
using AdaPanel.Infrastructure.Options;
using AdaPanel.Infrastructure.RunningJobs;
using AdaPanel.Infrastructure.Services;
using AdaPanel.Infrastructure.Support;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace AdaPanel.Infrastructure.Tests;

/// <summary>
/// Madde 29: izleme verisi okunamayinca butun uyarilar susuyordu ve nobetcinin ilk adimi (ban temizligi)
/// hata korumasizdi. Artik yalniz disk/RAM uyarilari uretilemez (ve bu acikca soylenir), kalan uyarilar surer.
/// </summary>
public sealed class AutomationWatchdogResilienceTests : IDisposable
{
    private readonly string root = Path.Combine(Path.GetTempPath(), "adapanel-watchdog-" + Guid.NewGuid().ToString("N"));
    private readonly JsonFileStore store;
    private readonly List<string> emails = [];
    private readonly AutomationService service;
    private readonly AutomationRunningJobTests.AsyncProxy monitoring;
    private readonly AutomationRunningJobTests.AsyncProxy brute;

    public AutomationWatchdogResilienceTests()
    {
        store = new JsonFileStore(Microsoft.Extensions.Options.Options.Create(new PanelRuntimeOptions { DataRoot = root }));
        var monitor = Stub<ISystemMonitoringService>(); monitoring = (AutomationRunningJobTests.AsyncProxy)(object)monitor;
        var ban = Stub<IBruteForceProtectionService>(); brute = (AutomationRunningJobTests.AsyncProxy)(object)ban;
        var notify = Stub<INotificationService>();
        ((AutomationRunningJobTests.AsyncProxy)(object)notify).Handler = (method, args) => method.Name switch
        {
            "IsEmailConfiguredAsync" => Task.FromResult(true),
            "GetSettingsAsync" => Task.FromResult(new NotificationSettingsDto()),
            "SendEmailAsync" => Record((string)args![1]!),
            "SendWebhookAsync" => Task.CompletedTask,
            _ => throw new NotSupportedException(method.Name)
        };
        var health = Stub<IHealthService>();
        ((AutomationRunningJobTests.AsyncProxy)(object)health).Handler = (method, _) =>
            Task.FromResult<IReadOnlyCollection<ServiceHealthDto>>([new ServiceHealthDto { Name = "W3SVC", Label = "IIS", Status = "Stopped" }]);
        var scheduler = Stub<ISchedulerService>();
        ((AutomationRunningJobTests.AsyncProxy)(object)scheduler).Handler = (method, _) =>
            Task.FromResult<IReadOnlyCollection<AdaPanel.Core.Dtos.Scheduler.ScheduledTaskDto>>([]);
        service = new AutomationService(store, Stub<IBackupService>(), Stub<ISslService>(), Stub<IMailService>(), Stub<IIisSiteService>(),
            Stub<IDnsService>(), Stub<IComponentBootstrapper>(), Stub<ISelfUpdateService>(), Stub<IDatabaseService>(),
            ban, Stub<ISecretProtector>(), notify, monitor, health, scheduler,
            Stub<IErrorReportSender>(), new ConcurrencyLock(), Stub<ILogRotationService>(), Stub<IDatabaseOwnershipService>(),
            new RunningJobService(store, NullLogger<RunningJobService>.Instance), NullLogger<AutomationService>.Instance);
        store.WriteAsync("config/automation.json", new { alertsEnabled = true, serviceDownAlertsEnabled = true }).GetAwaiter().GetResult();
    }

    private Task Record(string body) { lock (emails) emails.Add(body); return Task.CompletedTask; }

    [Fact]
    public async Task UnreadableMonitoringDoesNotSilenceTheOtherAlertsAndIsReportedItself()
    {
        monitoring.Handler = (method, _) => method.Name == "GetOverviewAsync"
            ? throw new IOException("counter unavailable")
            : Task.CompletedTask;

        await service.RunWatchdogsAsync();

        Assert.Contains(emails, body => body.Contains("calismiyor (Stopped)", StringComparison.Ordinal));   // servis uyarisi suruyor
        Assert.Contains(emails, body => body.Contains("izleme verisi okunamadi", StringComparison.OrdinalIgnoreCase)
            || body.Contains("Sunucu izleme verisi okunamadi", StringComparison.Ordinal));                 // ve ölçülemedi söyleniyor
    }

    [Fact]
    public async Task AFailingBanCleanupDoesNotStopTheRestOfTheWatchdogRound()
    {
        brute.Handler = (method, _) => throw new InvalidOperationException("ban store locked");
        monitoring.Handler = (method, _) => method.Name == "GetOverviewAsync"
            ? Task.FromResult(new AdaPanel.Core.Dtos.System.SystemOverviewDto())
            : Task.CompletedTask;

        var round = await Record2(() => service.RunWatchdogsAsync());

        Assert.Null(round);
        Assert.Contains(emails, body => body.Contains("calismiyor (Stopped)", StringComparison.Ordinal));
    }

    private static async Task<Exception?> Record2(Func<Task> work)
    {
        try { await work(); return null; }
        catch (Exception exception) { return exception; }
    }

    private static T Stub<T>() where T : class => DispatchProxy.Create<T, AutomationRunningJobTests.AsyncProxy>();

    public void Dispose() { try { Directory.Delete(root, true); } catch (IOException) { } }
}
