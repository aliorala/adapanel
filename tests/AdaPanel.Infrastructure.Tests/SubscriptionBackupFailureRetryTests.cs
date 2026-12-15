using Microsoft.EntityFrameworkCore;
using System.Reflection;
using System.Text.Json.Nodes;
using AdaPanel.Core.Dtos.Backup;
using AdaPanel.Core.Dtos.Notifications;
using AdaPanel.Core.Interfaces;
using AdaPanel.Infrastructure.Options;
using AdaPanel.Infrastructure.RunningJobs;
using AdaPanel.Infrastructure.Services;
using AdaPanel.Infrastructure.Subscriptions;
using AdaPanel.Infrastructure.Support;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace AdaPanel.Infrastructure.Tests;

/// <summary>
/// Madde 27: basarisiz programli abonelik yedegi "calisti" sayilmaz; sinirli aralikla yeniden denenir,
/// bildirim gider (ilk basarisizlikta ve vazgecilince; ara denemeler sessiz), sonsuz dongu yoktur.
/// </summary>
public sealed class SubscriptionBackupFailureRetryTests : IDisposable
{
    private readonly string root = Path.Combine(Path.GetTempPath(), "adapanel-sub-retry-" + Guid.NewGuid().ToString("N"));
    private readonly JsonFileStore store;
    private readonly SubscriptionBackupScheduleService schedules;
    private readonly Notifier notifier = new();
    private readonly Guid user = Guid.NewGuid();
    private int produced;
    private bool failProduction = true;
    private readonly CancellationTokenSource lifetime = new(TimeSpan.FromSeconds(60));

    public SubscriptionBackupFailureRetryTests()
    {
        Directory.CreateDirectory(root);
        store = new JsonFileStore(Microsoft.Extensions.Options.Options.Create(new PanelRuntimeOptions { DataRoot = root }));
        var scope = DispatchProxy.Create<ICustomerScopeService, Proxy>();
        ((Proxy)(object)scope).Callback = (method, _) => method.Name == "GetScopeAsync"
            ? Task.FromResult(new CustomerScope([], 0, 0, 0, 0, 0)) : throw new NotSupportedException(method.Name);
        var backups = DispatchProxy.Create<IBackupService, Proxy>();
        ((Proxy)(object)backups).Callback = (method, _) => method.Name switch
        {
            "BackupSubscriptionAsync" => Produce(),
            "PruneSubscriptionAsync" => Task.FromResult(new BackupPruneResultDto()),
            _ => throw new NotSupportedException(method.Name)
        };
        var plans = DispatchProxy.Create<IServicePlanService, Proxy>();
        ((Proxy)(object)plans).Callback = (method, _) => throw new NotSupportedException(method.Name);
        schedules = new SubscriptionBackupScheduleService(store, backups, scope, plans, new Identity(), new ConcurrencyLock(),
            new RunningJobService(store, NullLogger<RunningJobService>.Instance),
            NullLogger<SubscriptionBackupScheduleService>.Instance, null, notifier);
    }

    private Task<BackupRecordDto> Produce()
    {
        produced++;
        if (failProduction) throw new IOException("fixture archive failed");
        return Task.FromResult(new BackupRecordDto { Id = "ok", Name = "ok.zip", Type = "subscription", Status = "created", ItemCount = 1, Size = 1024 });
    }

    private async Task SetupAsync(bool alerts = true)
    {
        await schedules.UpdateScheduleAsync(user, new UpdateSubscriptionBackupScheduleRequest
        { Enabled = true, ScheduleMode = "interval", IntervalHours = 1, TargetType = "local" }, lifetime.Token);
        await Edit(item => { item["lastRunUtc"] = DateTime.UtcNow.AddHours(-2); item["lastStatus"] = "completed"; });
        await store.WriteAsync("config/automation.json", new Dictionary<string, object> { ["alertsEnabled"] = alerts }, lifetime.Token);
    }

    private Task Edit(Action<JsonNode> change) => store.UpdateAsync<JsonNode>("config/subscription-backups.json", new JsonArray(), state =>
    {
        change(state.AsArray().Single(row => row!["userId"]!.GetValue<string>() == user.ToString("N"))!);
        return state;
    }, lifetime.Token);

    private Task ExpireBackoff() => Edit(item => item["nextRetryUtc"] = DateTime.UtcNow.AddMinutes(-1));

    [Fact]
    public async Task AFailedScheduledRunIsNotCountedAsRunAndIsRetriedAfterABackoffNotEveryMinute()
    {
        await SetupAsync();
        var before = (await schedules.GetScheduleAsync(user, lifetime.Token)).LastRunUtc;

        await schedules.RunDueAsync(lifetime.Token);

        var afterFailure = await schedules.GetScheduleAsync(user, lifetime.Token);
        Assert.Equal("failed", afterFailure.LastStatus);
        Assert.Equal(before, afterFailure.LastRunUtc);                 // "calisti" SAYILMADI
        Assert.True(afterFailure.NextRunUtc > DateTime.UtcNow.AddMinutes(10));   // sonraki deneme ~15 dk sonra
        Assert.Equal(1, produced);
        Assert.Single(notifier.Emails);                                 // ilk basarisizlikta bildirim

        await schedules.RunDueAsync(lifetime.Token);                    // bekleme suresi dolmadi
        Assert.Equal(1, produced);
        Assert.Single(notifier.Emails);
    }

    [Fact]
    public async Task RetriesAreBoundedGiveUpConsumesThePeriodAndNotificationsAreNotAStorm()
    {
        await SetupAsync();
        await schedules.RunDueAsync(lifetime.Token);       // 1. deneme
        await ExpireBackoff();
        await schedules.RunDueAsync(lifetime.Token);       // 2. deneme (sessiz)
        Assert.Equal(2, produced);
        Assert.Single(notifier.Emails);
        await ExpireBackoff();
        var lastRunBefore = (await schedules.GetScheduleAsync(user, lifetime.Token)).LastRunUtc;
        await schedules.RunDueAsync(lifetime.Token);       // 3. deneme: vazgec

        Assert.Equal(3, produced);
        Assert.Equal(2, notifier.Emails.Count);            // ilk + vazgecme; baska yok
        Assert.Contains("vazgecildi", notifier.Emails[1]);
        var gaveUp = await schedules.GetScheduleAsync(user, lifetime.Token);
        Assert.True(gaveUp.LastRunUtc > lastRunBefore);    // donem tuketildi
        await schedules.RunDueAsync(lifetime.Token);       // sonsuz dongu yok
        await schedules.RunDueAsync(lifetime.Token);
        Assert.Equal(3, produced);
        Assert.Equal(2, notifier.Emails.Count);
    }

    [Fact]
    public async Task ASuccessfulRetryClearsTheFailureStateAndSendsNoFurtherAlert()
    {
        await SetupAsync();
        await schedules.RunDueAsync(lifetime.Token);
        failProduction = false;
        await ExpireBackoff();
        await schedules.RunDueAsync(lifetime.Token);

        var current = await schedules.GetScheduleAsync(user, lifetime.Token);
        Assert.Equal("completed", current.LastStatus);
        Assert.True(current.LastRunUtc > DateTime.UtcNow.AddMinutes(-1));
        Assert.Equal(2, produced);
        Assert.Single(notifier.Emails);
    }

    [Fact]
    public async Task WithAlertsDisabledTheRetryStillHappensButNothingIsSent()
    {
        await SetupAsync(alerts: false);
        await schedules.RunDueAsync(lifetime.Token);
        Assert.Equal(1, produced);
        Assert.Empty(notifier.Emails);
        Assert.Equal("failed", (await schedules.GetScheduleAsync(user, lifetime.Token)).LastStatus);
    }

    [Fact]
    public async Task EditingTheScheduleCancelsAPendingBackoffSoTheFixCanBeTriedAtOnce()
    {
        await SetupAsync();
        await schedules.RunDueAsync(lifetime.Token);
        failProduction = false;
        await schedules.UpdateScheduleAsync(user, new UpdateSubscriptionBackupScheduleRequest
        { Enabled = true, ScheduleMode = "interval", IntervalHours = 1, TargetType = "local" }, lifetime.Token);

        await schedules.RunDueAsync(lifetime.Token);

        Assert.Equal(2, produced);
        Assert.Equal("completed", (await schedules.GetScheduleAsync(user, lifetime.Token)).LastStatus);
    }

    [Fact]
    public async Task AScheduleWhoseOwnerWasDeletedIsNeitherRunNorAlerted()
    {
        using var connection = new Microsoft.Data.Sqlite.SqliteConnection("Filename=:memory:");
        connection.Open();
        var options = new Microsoft.EntityFrameworkCore.DbContextOptionsBuilder<AdaPanel.Data.Persistence.AdaPanelDbContext>().UseSqlite(connection).Options;
        using var db = new AdaPanel.Data.Persistence.AdaPanelDbContext(options);
        db.Database.EnsureCreated();
        var scope = DispatchProxy.Create<ICustomerScopeService, Proxy>();
        ((Proxy)(object)scope).Callback = (method, _) => Task.FromResult(new CustomerScope([], 0, 0, 0, 0, 0));
        var backups = DispatchProxy.Create<IBackupService, Proxy>();
        ((Proxy)(object)backups).Callback = (method, _) => method.Name == "BackupSubscriptionAsync" ? Produce() : Task.FromResult(new BackupPruneResultDto());
        var orphanSchedules = new SubscriptionBackupScheduleService(store, backups, scope, null!, new Identity(), new ConcurrencyLock(),
            new RunningJobService(store, NullLogger<RunningJobService>.Instance),
            NullLogger<SubscriptionBackupScheduleService>.Instance, db, notifier);
        await SetupAsync();

        await orphanSchedules.RunDueAsync(lifetime.Token);

        Assert.Equal(0, produced);
        Assert.Empty(notifier.Emails);
    }

    public void Dispose()
    {
        lifetime.Cancel();
        lifetime.Dispose();
        try { Directory.Delete(root, true); } catch (IOException) { }
    }

    private sealed class Identity : ISecretProtector
    { public string Protect(string value) => value; public string Unprotect(string value) => value; }

    public class Proxy : DispatchProxy
    {
        public Func<MethodInfo, object?[], object?> Callback = null!;
        protected override object? Invoke(MethodInfo? method, object?[]? args) => Callback(method!, args ?? []);
    }

    private sealed class Notifier : INotificationService
    {
        public List<string> Emails { get; } = [];
        public Task<NotificationSettingsDto> GetSettingsAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult(new NotificationSettingsDto());
        public Task<NotificationSettingsDto> UpdateSettingsAsync(UpdateNotificationSettingsRequest request, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();
        public Task SendEmailAsync(string subject, string body, CancellationToken cancellationToken = default)
        { Emails.Add(body); return Task.CompletedTask; }
        public Task SendEmailToAsync(string toEmail, string subject, string body, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();
        public Task<bool> IsEmailConfiguredAsync(CancellationToken cancellationToken = default) => Task.FromResult(true);
        public Task SendWebhookAsync(string eventName, string body, CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task TestAsync(TestNotificationRequest request, CancellationToken cancellationToken = default) => throw new NotSupportedException();
    }
}
