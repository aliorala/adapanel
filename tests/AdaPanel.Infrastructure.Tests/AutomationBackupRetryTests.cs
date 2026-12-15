using System.Reflection;
using System.Text.Json;
using AdaPanel.Core.Dtos.Backup;
using AdaPanel.Core.Dtos.Health;
using AdaPanel.Core.Dtos.Notifications;
using AdaPanel.Core.Dtos.Sites;
using AdaPanel.Core.Interfaces;
using AdaPanel.Infrastructure.Automation;
using AdaPanel.Infrastructure.Logs;
using AdaPanel.Infrastructure.Services;
using AdaPanel.Infrastructure.Options;
using AdaPanel.Infrastructure.RunningJobs;
using AdaPanel.Infrastructure.Support;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace AdaPanel.Infrastructure.Tests;

/// <summary>
/// Denetim 1/6 (madde 27'nin ikizi): ana gunluk yedek basarisizken donem tuketiliyordu ("calisti" sayiliyordu).
/// Artik basarisiz zamanlanmis tur donemi tuketmez, sinirli (3 deneme, 15/60 dk) yeniden dener, kismen basarili
/// turda basarili siteler tekrar yedeklenmez, donem degisince sayac sifirlanir ve bildirim donemi tasir.
/// </summary>
public sealed class AutomationBackupRetryTests : IDisposable
{
    private readonly string root = Path.Combine(Path.GetTempPath(), "adapanel-bkretry-" + Guid.NewGuid().ToString("N"));
    private readonly JsonFileStore store;
    private readonly AutomationService service;
    private readonly Dictionary<string, int> calls = new(StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<string> failing = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, string> producedStatus = new(StringComparer.OrdinalIgnoreCase);
    private int uploadRetries;
    private readonly List<string> emails = [];
    private string StatePath => Path.Combine(root, "config", "automation.json");

    public AutomationBackupRetryTests()
    {
        store = new JsonFileStore(Microsoft.Extensions.Options.Options.Create(new PanelRuntimeOptions { DataRoot = root }));
        var backups = Stub<IBackupService>();
        Proxy(backups).Handler = (method, args) =>
        {
            if (method.Name == "BackupSiteAsync")
            {
                var site = ((BackupSiteRequest)args![0]!).SiteName;
                lock (calls) calls[site] = calls.GetValueOrDefault(site) + 1;
                if (failing.Contains(site)) throw new InvalidOperationException("disk full");
                var status = producedStatus.GetValueOrDefault(site, "created");
                return Task.FromResult(new BackupRecordDto
                {
                    Id = Guid.NewGuid().ToString("N"), Status = status, Type = "site", Source = site, Size = 10,
                    Path = "x.zip", IntegrityState = BackupIntegrity.Sound, IncludedDatabases = [],
                    TargetType = "ftp", RemoteUri = string.Empty,
                    Warnings = status == "created_with_errors" ? [new BackupRestoreWarningDto { MessageKey = "backup.file_locked" }] : []
                });
            }
            if (method.Name == "RetryRemoteUploadAsync")
            {
                Interlocked.Increment(ref uploadRetries);
                return Task.FromResult(new BackupRecordDto { Id = (string)args![0]!, Status = "created_remote_failed" });
            }
            if (method.Name == "PruneAsync") return Task.FromResult(new BackupPruneResultDto());
            return Fallback(method);
        };
        var sites = Stub<IIisSiteService>();
        Proxy(sites).Handler = (method, _) => method.Name == "GetSitesAsync"
            ? Task.FromResult<IReadOnlyCollection<SiteDto>>([new SiteDto { Name = "a.test" }, new SiteDto { Name = "b.test" }])
            : Fallback(method);
        var ownership = Stub<IDatabaseOwnershipService>();
        Proxy(ownership).Handler = (method, _) => Fallback(method);
        var notify = Stub<INotificationService>();
        Proxy(notify).Handler = (method, args) => method.Name switch
        {
            "IsEmailConfiguredAsync" => Task.FromResult(true),
            "GetSettingsAsync" => Task.FromResult(new NotificationSettingsDto()),
            "SendEmailAsync" => Record((string)args![1]!),
            _ => Task.CompletedTask
        };
        var monitoring = Stub<ISystemMonitoringService>();
        Proxy(monitoring).Handler = (method, _) => method.Name == "GetOverviewAsync"
            ? Task.FromResult(new AdaPanel.Core.Dtos.System.SystemOverviewDto())
            : Task.CompletedTask;
        var health = Stub<IHealthService>();
        Proxy(health).Handler = (method, _) => Task.FromResult<IReadOnlyCollection<ServiceHealthDto>>([]);
        var scheduler = Stub<ISchedulerService>();
        Proxy(scheduler).Handler = (method, _) =>
            Task.FromResult<IReadOnlyCollection<AdaPanel.Core.Dtos.Scheduler.ScheduledTaskDto>>([]);
        service = new AutomationService(store, backups, Stub<ISslService>(), Stub<IMailService>(), sites,
            Stub<IDnsService>(), Stub<IComponentBootstrapper>(), Stub<ISelfUpdateService>(), Stub<IDatabaseService>(),
            Stub<IBruteForceProtectionService>(), Stub<ISecretProtector>(), notify, monitoring, health, scheduler,
            Stub<IErrorReportSender>(), new ConcurrencyLock(), Stub<ILogRotationService>(), ownership,
            new RunningJobService(store, NullLogger<RunningJobService>.Instance), NullLogger<AutomationService>.Instance);
        Write(new Dictionary<string, object?>());
    }

    private Task Record(string body) { lock (emails) emails.Add(body); return Task.CompletedTask; }

    private void Write(Dictionary<string, object?> extra)
    {
        var values = new Dictionary<string, object?>
        {
            ["autoBackupEnabled"] = true, ["backupScheduleMode"] = "interval", ["backupIntervalHours"] = 24,
            ["backupSites"] = true, ["backupDatabases"] = false, ["backupMail"] = false, ["backupPanelConfig"] = false,
            ["updateCheckEnabled"] = false, ["autoSslRenewEnabled"] = false, ["logCleanupEnabled"] = false,
            ["alertsEnabled"] = true, ["serviceDownAlertsEnabled"] = false
        };
        foreach (var (key, value) in extra) values[key] = value;
        Directory.CreateDirectory(Path.GetDirectoryName(StatePath)!);
        File.WriteAllText(StatePath, JsonSerializer.Serialize(values));
    }

    private JsonElement State() => JsonDocument.Parse(File.ReadAllText(StatePath)).RootElement.Clone();

    private void Patch(string name, object? value)
    {
        var dictionary = JsonSerializer.Deserialize<Dictionary<string, object?>>(File.ReadAllText(StatePath))!;
        dictionary[name] = value;
        File.WriteAllText(StatePath, JsonSerializer.Serialize(dictionary));
    }

    private static int Attempts(JsonElement state) =>
        state.TryGetProperty("backupFailedAttempts", out var value) ? value.GetInt32() : 0;

    private static bool HasValue(JsonElement state, string name) =>
        state.TryGetProperty(name, out var value) && value.ValueKind != JsonValueKind.Null;

    [Fact]
    public async Task AFailedScheduledBackupDoesNotConsumeThePeriodAndWaitsBeforeRetrying()
    {
        failing.Add("b.test");

        await service.RunLongJobsAsync();
        var state = State();

        Assert.False(HasValue(state, "lastBackupRunUtc"));              // donem tuketilmedi
        Assert.Equal(1, Attempts(state));
        Assert.True(HasValue(state, "backupRetryNextUtc"));
        Assert.Equal("completed_with_errors", state.GetProperty("lastBackupStatus").GetString());

        await service.RunLongJobsAsync();                               // bekleme suresi dolmadan tekrar denemez
        Assert.Equal(1, calls["b.test"]);
    }

    [Fact]
    public async Task ARetryDoesNotBackUpTheSitesThatAlreadySucceeded()
    {
        failing.Add("b.test");
        await service.RunLongJobsAsync();
        failing.Clear();
        Patch("backupRetryNextUtc", DateTime.UtcNow.AddMinutes(-1));

        await service.RunLongJobsAsync();
        var state = State();

        Assert.Equal(1, calls["a.test"]);                               // basarili site tekrar yedeklenmedi
        Assert.Equal(2, calls["b.test"]);
        Assert.True(HasValue(state, "lastBackupRunUtc"));               // simdi tuketildi
        Assert.Equal(0, Attempts(state));
        Assert.Equal("completed", state.GetProperty("lastBackupStatus").GetString());
    }

    [Fact]
    public async Task AfterThreeFailedAttemptsItGivesUpAndConsumesThePeriod()
    {
        failing.Add("b.test");
        for (var i = 0; i < 3; i++)
        {
            await service.RunLongJobsAsync();
            Patch("backupRetryNextUtc", DateTime.UtcNow.AddMinutes(-1));
        }

        Assert.Equal(3, calls["b.test"]);
        var state = State();
        Assert.True(HasValue(state, "lastBackupRunUtc"));               // vazgecildi, sonsuz dongu yok
        Assert.Equal(0, Attempts(state));
        await service.RunLongJobsAsync();
        Assert.Equal(3, calls["b.test"]);                               // yeni deneme yok
    }

    [Theory]
    [InlineData("created_remote_failed")]
    [InlineData("created_with_errors")]
    public async Task ASiteWhoseLocalArchiveWasProducedIsNeverReArchivedInTheSamePeriod(string status)
    {
        producedStatus["b.test"] = status;
        Write(new Dictionary<string, object?> { ["backupRemoteUrl"] = "ftp://ftp.example.test/yedek", ["backupTargetType"] = "ftp" });
        for (var i = 0; i < 4; i++)
        {
            await service.RunLongJobsAsync();
            Patch("backupRetryNextUtc", DateTime.UtcNow.AddMinutes(-1));
        }

        Assert.Equal(1, calls["b.test"]);                                   // site basina TAM 1 arsiv
        Assert.Equal(1, calls["a.test"]);
        var state = State();
        Assert.Equal("completed_with_errors", state.GetProperty("lastBackupStatus").GetString());   // durum durust: eksik/yuklenememis
        Assert.Contains("yeniden arsivlenmedi", state.GetProperty("lastBackupDetails").GetString(), StringComparison.Ordinal);
        Assert.Equal(status == "created_remote_failed" ? 2 : 0, uploadRetries);   // yalniz yukleme yinelenir (2 yeniden deneme)
        Assert.True(HasValue(state, "lastBackupRunUtc"));                    // 3 denemede vazgecildi
    }

    [Fact]
    public async Task ANewPeriodStartsTheCounterOverSoItsFirstFailureIsNotTreatedAsTheThird()
    {
        failing.Add("b.test");
        Patch("backupFailedAttempts", 2);
        Patch("backupRetrySlotUtc", new DateTime(2000, 1, 1, 0, 0, 0, DateTimeKind.Utc));   // onceki donem

        await service.RunLongJobsAsync();
        var state = State();

        Assert.Equal(1, Attempts(state));                               // sifirlandi; 3. deneme sanilip vazgecilmedi
        Assert.False(HasValue(state, "lastBackupRunUtc"));
    }

    [Fact]
    public async Task TheHealthAlertKeyCarriesThePeriodSoTheNextPeriodsFirstFailureIsNotSuppressed()
    {
        failing.Add("b.test");
        await service.RunLongJobsAsync();
        await service.RunWatchdogsAsync();

        var cooldown = File.ReadAllText(Path.Combine(root, "config", "automation-alerts.json"));
        Assert.Contains("backup-health:", cooldown);
        Assert.Contains(emails, body => body.Contains("b.test", StringComparison.Ordinal) || body.Contains("completed_with_errors", StringComparison.Ordinal));
    }

    private static object? Fallback(MethodInfo method)
    {
        var type = method.ReturnType.GetGenericArguments()[0];
        object? value = null;
        if (type.IsGenericType && type.GetGenericArguments().Length == 1 &&
            type.GetGenericTypeDefinition().Name.StartsWith("IReadOnly", StringComparison.Ordinal))
            value = Array.CreateInstance(type.GetGenericArguments()[0], 0);
        else if (type.IsValueType) value = Activator.CreateInstance(type);
        return typeof(Task).GetMethod(nameof(Task.FromResult))!.MakeGenericMethod(type).Invoke(null, [value]);
    }

    private static AutomationRunningJobTests.AsyncProxy Proxy(object stub) => (AutomationRunningJobTests.AsyncProxy)stub;
    private static T Stub<T>() where T : class => DispatchProxy.Create<T, AutomationRunningJobTests.AsyncProxy>();

    public void Dispose() { try { Directory.Delete(root, true); } catch (IOException) { } }
}
