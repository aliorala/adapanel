using System.Reflection;
using System.Security.Claims;
using AdaPanel.Api.Controllers;
using AdaPanel.Core.Common;
using AdaPanel.Core.Dtos.Components;
using AdaPanel.Core.Entities;
using AdaPanel.Core.Enums;
using AdaPanel.Core.Interfaces;
using AdaPanel.Data.Persistence;
using AdaPanel.Infrastructure.Bootstrap;
using AdaPanel.Infrastructure.Options;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace AdaPanel.Infrastructure.Tests;

/// <summary>Denetçi engelleri: korunan parola, yarım kalan kaldırma/güncelleme, açılış toparlama işçisi ve yeniden kurulum yolu.</summary>
public sealed class ComponentRecoveryTests : IDisposable
{
    private readonly string root = Path.Combine(Path.GetTempPath(), "adapanel-recovery-" + Guid.NewGuid().ToString("N"));
    private readonly SqliteConnection connection = new("Data Source=:memory:");
    private readonly AdaPanelDbContext db;
    private readonly List<string> audits = [];
    private string Install => Path.Combine(root, "runtimes", "redis");
    private string SwapJournals => Path.Combine(root, "config", "component-swaps");
    private string RemovalJournals => Path.Combine(root, "config", "component-removals");
    private static readonly ComponentManifestItemDto Redis = new() { Id = "redis", Type = "zip", DisplayName = "Redis" };

    public ComponentRecoveryTests()
    {
        connection.Open();
        db = new AdaPanelDbContext(new DbContextOptionsBuilder<AdaPanelDbContext>().UseSqlite(connection).Options);
        db.Database.EnsureCreated();
        ComponentSwap.ProbeAttempts = 2;
        ComponentSwap.ProbeDelay = TimeSpan.FromMilliseconds(10);
    }

    private static void Write(string directory, string relative, string content)
    {
        var path = Path.Combine(directory, relative);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, content);
    }

    private ComponentBootstrapper Create()
    {
        var audit = DispatchProxy.Create<IAuditService, ComponentRemovalDataTests.AuditProxy>();
        ((ComponentRemovalDataTests.AuditProxy)(object)audit).Sink = audits;
        return new ComponentBootstrapper(db, null!, new Plain(), audit,
            Microsoft.Extensions.Options.Options.Create(new PanelRuntimeOptions { DataRoot = root }), null!, null!,
            NullLogger<ComponentBootstrapper>.Instance);
    }

    private InstalledComponent AddRow(string id, string install, string password, string version, ComponentInstallStatus status = ComponentInstallStatus.Installed)
    {
        var row = new InstalledComponent
        {
            ComponentId = id, DisplayName = id == "mariadb-11" ? "MariaDB 11" : "Redis", Version = version, InstallDir = install,
            ServiceName = string.Empty, Status = status,
            ProtectedConfigurationJson = password.Length == 0 ? string.Empty : new Plain().Protect("{\"generatedPassword\":\"" + password + "\"}")
        };
        db.InstalledComponents.Add(row);
        db.SaveChanges();
        return row;
    }

    private void SeedRedis()
    {
        Write(Install, "bin/redis-server.exe", "OLD binary");
        Write(Install, "data/dump.rdb", "customer cache data");
    }

    // ---- Engel 1: parola kaybolmaz ----
    [Fact]
    public async Task A_failed_reinstall_without_a_password_still_finds_the_kept_one_and_a_second_removal_never_overwrites_it_with_empty_values()
    {
        var dir = Path.Combine(root, "runtimes", "mariadb", "11");
        Write(dir, "bin/x.exe", "p"); Write(dir, "data/customer.ibd", "data");
        AddRow("mariadb-11", dir, "keep-me-secret", "11.4.2");
        var service = Create();
        await service.RemoveAsync("mariadb-11", null, null);

        // Başarısız yeniden kurulum: parolasız, sürümsüz "Failed" kayıt.
        var failed = AddRow("mariadb-11", dir, "", "", ComponentInstallStatus.Failed);
        Assert.Equal("keep-me-secret", service.ResolveReinstallCredential("mariadb-11", failed).Password);

        await service.RemoveAsync("mariadb-11", null, null);

        var state = service.ReadPreservedState("mariadb-11");
        Assert.Equal("keep-me-secret", state!.GeneratedPassword);
        Assert.Equal("11.4.2", state.Version);
    }

    // ---- Engel 2: kaldırma yarıda ölürse veri günlüksüz kalmaz ----
    [Fact]
    public void Data_set_aside_by_an_interrupted_operation_is_journaled_put_back_at_start_and_blocks_a_reinstall_until_then()
    {
        SeedRedis();
        var journal = Path.Combine(RemovalJournals, "redis-test.json");
        ComponentStatePreservation.Capture(Install, ["data"], journal); // süreç burada ölür: Restore YOK
        Assert.False(Directory.Exists(Path.Combine(Install, "data")));
        Assert.True(File.Exists(journal));

        var blocked = Assert.Throws<AppException>(() =>
            ComponentBootstrapper.EnsureNoUnrestoredPreservedData("redis", Install, null, true));
        Assert.Equal("software.preserved_data_unusable", blocked.MessageKey);

        var results = ComponentStatePreservation.RecoverJournals(RemovalJournals);

        Assert.True(Assert.Single(results).Restored);
        Assert.Equal("customer cache data", File.ReadAllText(Path.Combine(Install, "data", "dump.rdb")));
        Assert.False(File.Exists(journal));
        ComponentBootstrapper.EnsureNoUnrestoredPreservedData("redis", Install, null, true);
    }

    [Fact]
    public async Task Reinstall_stops_when_the_kept_data_listed_at_removal_is_not_on_disk_and_a_normal_removal_leaves_no_journal()
    {
        SeedRedis();
        AddRow("redis", Install, "", "5.0.14");
        var service = Create();
        await service.RemoveAsync("redis", null, null);
        Assert.Empty(Directory.Exists(RemovalJournals) ? Directory.GetFiles(RemovalJournals) : []);
        var state = service.ReadPreservedState("redis")!;
        ComponentBootstrapper.EnsureNoUnrestoredPreservedData("redis", Install, state, true);

        Directory.Delete(Path.Combine(Install, "data"), true);

        var error = Assert.Throws<AppException>(() => ComponentBootstrapper.EnsureNoUnrestoredPreservedData("redis", Install, state, true));
        Assert.Equal("software.preserved_data_unusable", error.MessageKey);
    }

    [Fact]
    public async Task Removal_and_install_refuse_while_an_update_is_waiting_for_recovery_and_components_never_run_two_operations_at_once()
    {
        SeedRedis();
        AddRow("redis", Install, "", "5.0.14");
        ComponentSwap.Begin(SwapJournals, "redis", Install);
        var error = await Assert.ThrowsAsync<AppException>(() => Create().RemoveAsync("redis", null, null));
        Assert.Equal("software.update_pending_recovery", error.MessageKey);

        using var lease = await ComponentBootstrapper.EnterComponentAsync("redis", default);
        using var cts = new CancellationTokenSource(TimeSpan.FromMilliseconds(200));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => Create().RemoveAsync("redis", null, null, cts.Token));
    }

    // ---- Engel 3/4: açılış işçisi ----
    private ComponentSwapRecoveryWorker Worker(out ServiceProvider provider)
    {
        var services = new ServiceCollection();
        services.AddSingleton(db);
        services.AddSingleton(DispatchProxy.Create<IAuditService, ComponentRemovalDataTests.AuditProxy>());
        provider = services.BuildServiceProvider();
        ((ComponentRemovalDataTests.AuditProxy)(object)provider.GetRequiredService<IAuditService>()).Sink = audits;
        return new ComponentSwapRecoveryWorker(provider.GetRequiredService<IServiceScopeFactory>(),
            Microsoft.Extensions.Options.Options.Create(new PanelRuntimeOptions { DataRoot = root }),
            NullLogger<ComponentSwapRecoveryWorker>.Instance);
    }

    internal sealed class FakeRuntime : IComponentRuntimeOps
    {
        public readonly Dictionary<string, RuntimeState> States = new() { ["AdaRedis"] = RuntimeState.Running };
        public readonly List<string> Log = [];
        public Action<string, string>? OnStop;
        public bool StopDeletesRegistration;
        public bool StopsInTime = true;
        public bool StartFails;
        public bool MeasureFails;
        public bool RegisterFails;

        /// <summary>Görev tabanlı kayıtlar (Stalwart/memcached): Windows servisi DEĞİL; gerçek katmandaki gibi Stop = görevi sil.</summary>
        public readonly HashSet<string> Tasks = [];
        public bool Unreadable;

        public Task StopAsync(string serviceName, string installDirectory, CancellationToken ct)
        {
            Log.Add("stop"); OnStop?.Invoke(serviceName, installDirectory);
            if (!States.ContainsKey(serviceName)) return Task.CompletedTask;
            if (StopDeletesRegistration || Tasks.Contains(serviceName)) { States.Remove(serviceName); return Task.CompletedTask; }
            States[serviceName] = RuntimeState.Stopped;
            return Task.CompletedTask;
        }
        public Task StopKeepingRegistrationAsync(string serviceName, string installDirectory, CancellationToken ct)
        {
            Log.Add("stop-keep");
            if (States.ContainsKey(serviceName)) States[serviceName] = RuntimeState.Stopped;
            return Task.CompletedTask;
        }
        public Task<RuntimeState> GetStateAsync(string serviceName, CancellationToken ct)
            => Task.FromResult(Unreadable ? RuntimeState.Unknown : States.GetValueOrDefault(serviceName, RuntimeState.Missing));
        public Task<RuntimeState> GetServiceStateAsync(string serviceName, CancellationToken ct)
            => Task.FromResult(Tasks.Contains(serviceName) ? RuntimeState.Missing : States.GetValueOrDefault(serviceName, RuntimeState.Missing));
        public Task<bool> WaitStoppedAsync(string serviceName, TimeSpan timeout, CancellationToken ct)
        {
            Log.Add("wait");
            if (Tasks.Contains(serviceName)) return Task.FromResult(true);
            if (!StopsInTime) return Task.FromResult(false);
            States[serviceName] = RuntimeState.Stopped;
            return Task.FromResult(true);
        }
        public Task StartExistingAsync(string serviceName, CancellationToken ct)
        {
            Log.Add("start-existing");
            if (StartFails || !States.ContainsKey(serviceName)) throw new IOException("start failed");
            States[serviceName] = RuntimeState.Running;
            return Task.CompletedTask;
        }
        public Task RegisterAsync(ComponentManifestItemDto component, string installDirectory, string password, CancellationToken ct)
        {
            Log.Add("register");
            if (RegisterFails) throw new IOException("register failed");
            States[component.ServiceName] = RuntimeState.Running;
            return Task.CompletedTask;
        }
        public Task MeasureAsync(ComponentManifestItemDto component, string installDirectory, string password, bool strict, CancellationToken ct)
        {
            Log.Add(strict ? "measure-strict" : "measure");
            if (MeasureFails && strict) throw new IOException("management port 8080 not open");
            return Task.CompletedTask;
        }
    }

    private static readonly ComponentManifestItemDto RedisSvc = new() { Id = "redis", Type = "zip", DisplayName = "Redis", ServiceName = "AdaRedis" };

    private ComponentSwap DieAfterSwap()
    {
        SeedRedis();
        var swap = ComponentSwap.Begin(SwapJournals, "redis", Install, "AdaRedis");
        Write(swap.StagingDirectory, "bin/redis-server.exe", "NEW binary");
        swap.MarkRuntimeStopping();
        swap.Activate(["data"]);
        return swap;
    }

    [Fact]
    public async Task Worker_stops_the_service_first_then_restores_then_restarts_and_measures_and_keeps_a_healthy_component_installed()
    {
        var row = AddRow("redis", Install, "", "5.0.14");
        DieAfterSwap();
        var order = new List<string>();
        var worker = Worker(out _);

        var fake = new FakeRuntime { OnStop = (name, dir) => order.Add("stop:" + name + ":" + File.ReadAllText(Path.Combine(dir, "bin", "redis-server.exe"))) };
        await worker.RecoverAsync(default,
            repair: (id, _, _) => { order.Add("repair:" + File.ReadAllText(Path.Combine(Install, "bin", "redis-server.exe"))); return Task.CompletedTask; },
            runtime: fake);

        Assert.Equal(["stop:AdaRedis:NEW binary", "repair:OLD binary"], order);
        Assert.Equal("customer cache data", File.ReadAllText(Path.Combine(Install, "data", "dump.rdb")));
        Assert.Equal(ComponentInstallStatus.Installed, (await db.InstalledComponents.AsNoTracking().SingleAsync()).Status);
        Assert.Contains(audits, line => line.Contains("restarted"));
        Assert.Empty(Directory.GetFiles(SwapJournals));
        _ = row;
    }

    [Fact]
    public async Task Worker_marks_the_component_failed_only_when_the_restart_or_measurement_really_fails()
    {
        AddRow("redis", Install, "", "5.0.14");
        DieAfterSwap();

        await Worker(out _).RecoverAsync(default, repair: (_, _, _) => throw new IOException("port busy"), runtime: new FakeRuntime());

        var row = await db.InstalledComponents.AsNoTracking().SingleAsync();
        Assert.Equal(ComponentInstallStatus.Failed, row.Status);
        Assert.Contains("port busy", row.LastError);
        Assert.Equal("OLD binary", File.ReadAllText(Path.Combine(Install, "bin", "redis-server.exe")));
    }

    [Fact]
    public async Task Death_while_only_preparing_changes_nothing_stops_nothing_and_never_flags_the_running_component()
    {
        SeedRedis();
        AddRow("redis", Install, "", "5.0.14");
        var swap = ComponentSwap.Begin(SwapJournals, "redis", Install, "AdaRedis");
        Write(swap.StagingDirectory, "bin/half.exe", "partial");
        var calls = 0;

        await Worker(out _).RecoverAsync(default, repair: (_, _, _) => { calls++; return Task.CompletedTask; }, runtime: new FakeRuntime { OnStop = (_, _) => calls++ });

        Assert.Equal(0, calls);
        Assert.Equal(ComponentInstallStatus.Installed, (await db.InstalledComponents.AsNoTracking().SingleAsync()).Status);
        Assert.False(Directory.Exists(swap.StagingDirectory));
    }

    [Fact]
    public async Task A_locked_file_makes_recovery_all_or_nothing_with_an_accurate_message_and_works_after_the_lock_is_gone()
    {
        AddRow("redis", Install, "", "5.0.14");
        DieAfterSwap();
        FileStream? held = new(Path.Combine(Install, "bin", "redis-server.exe"), FileMode.Open, FileAccess.Read, FileShare.None);
        try
        {
            await Worker(out _).RecoverAsync(default, repair: (_, _, _) => Task.CompletedTask, runtime: new FakeRuntime());

            // Hiçbir şey taşınmadı: yeni sürüm yerinde, eski klasör ve veri öncekinde.
            Assert.True(File.Exists(Path.Combine(ComponentSwap.PreviousPathFor(Install), "bin", "redis-server.exe")));
            Assert.Equal("customer cache data", File.ReadAllText(Path.Combine(Install, "data", "dump.rdb")));
            var row = await db.InstalledComponents.AsNoTracking().SingleAsync();
            // Geri alma yapılamadı ama servis durdurulmuştu: yerindeki sürüm yeniden başlatıldı (Installed) ve not düşüldü.
            Assert.Equal(ComponentInstallStatus.Installed, row.Status);
            Assert.Contains("nothing was moved", row.LastError);
        }
        finally { held.Dispose(); held = null; }

        await Worker(out _).RecoverAsync(default, repair: (_, _, _) => Task.CompletedTask, runtime: new FakeRuntime());

        Assert.Equal("OLD binary", File.ReadAllText(Path.Combine(Install, "bin", "redis-server.exe")));
        Assert.Equal(ComponentInstallStatus.Installed, (await db.InstalledComponents.AsNoTracking().SingleAsync()).Status);
    }

    [Fact]
    public async Task Worker_also_puts_back_data_set_aside_by_an_interrupted_removal()
    {
        SeedRedis();
        ComponentStatePreservation.Capture(Install, ["data"], Path.Combine(RemovalJournals, "redis-x.json"));

        await Worker(out _).RecoverAsync(default, repair: (_, _, _) => Task.CompletedTask, runtime: new FakeRuntime());

        Assert.Equal("customer cache data", File.ReadAllText(Path.Combine(Install, "data", "dump.rdb")));
        Assert.Contains(audits, line => line.Contains("put back"));
    }

    // ---- Engel 5: durdurma düşünce eski servis geri başlatılır ----
    private Task Apply(ComponentBootstrapper.StagedReplacementOutcome outcome, Func<CancellationToken, Task> stop, Func<Task> restore)
        => Create().ApplyStagedReplacementAsync(Redis, Install, outcome,
            staging => { Write(staging, "bin/redis-server.exe", "NEW binary"); return Task.CompletedTask; },
            stop, () => Task.CompletedTask, restore, default);

    [Fact]
    public async Task A_failed_service_stop_restarts_and_measures_the_old_version_before_saying_it_runs()
    {
        SeedRedis();
        var restored = false;
        var outcome = new ComponentBootstrapper.StagedReplacementOutcome();

        var error = await Assert.ThrowsAsync<IOException>(() => Apply(outcome, _ => throw new IOException("service would not stop"),
            () => { restored = true; return Task.CompletedTask; }));

        Assert.Equal("service would not stop", error.Message);
        Assert.True(restored);
        Assert.True(outcome.PreviousRunning);
        Assert.Equal("OLD binary", File.ReadAllText(Path.Combine(Install, "bin", "redis-server.exe")));
        Assert.False(Directory.Exists(ComponentSwap.StagingPathFor(Install)));
    }

    [Fact]
    public async Task If_the_old_service_cannot_be_restarted_after_a_failed_stop_it_is_not_reported_running()
    {
        SeedRedis();
        var outcome = new ComponentBootstrapper.StagedReplacementOutcome();

        var error = await Assert.ThrowsAsync<AppException>(() => Apply(outcome, _ => throw new IOException("stop failed"),
            () => throw new IOException("start failed")));

        Assert.Equal("software.update_rollback_failed", error.MessageKey);
        Assert.False(outcome.PreviousRunning);
        Assert.Equal("customer cache data", File.ReadAllText(Path.Combine(Install, "data", "dump.rdb")));
    }

    // ---- Tur 2 / Engel A: geri alma ve onarım KATI doğrular ----
    [Fact]
    public async Task A_restore_after_rollback_is_strict_so_a_closed_management_port_is_not_reported_as_restored_and_running()
    {
        SeedRedis();
        var fake = new FakeRuntime { MeasureFails = true };
        var outcome = new ComponentBootstrapper.StagedReplacementOutcome();
        var restorer = Create(); restorer.Runtime = fake;

        var error = await Assert.ThrowsAsync<AppException>(() => Create().ApplyStagedReplacementAsync(RedisSvc, Install, outcome,
            staging => { Write(staging, "bin/redis-server.exe", "NEW binary"); return Task.CompletedTask; },
            ct => Task.CompletedTask, () => throw new IOException("new version unhealthy"),
            () => restorer.RestorePreviousRuntimeAsync(RedisSvc, Install, "", true, default), default));

        Assert.Equal("software.update_rollback_failed", error.MessageKey);
        Assert.False(outcome.PreviousRunning);
        Assert.Contains("measure-strict", fake.Log);
        // Dosyalar geri kondu ama servis doğrulanamadı: günlük SİLİNMEZ, sonraki açılış servisi geri getirmeyi sürdürür.
        Assert.Contains("files-restored", File.ReadAllText(Directory.GetFiles(SwapJournals, "*.json").Single()));
        Assert.Equal("OLD binary", File.ReadAllText(Path.Combine(Install, "bin", "redis-server.exe")));
    }

    [Fact]
    public async Task Startup_repair_marks_the_record_failed_with_files_restored_service_not_verified_when_strict_measurement_fails()
    {
        AddRow("redis", Install, "", "5.0.14");
        DieAfterSwap();
        var fake = new FakeRuntime { MeasureFails = true };
        var bootstrapper = Create(); bootstrapper.Runtime = fake;

        await Worker(out _).RecoverAsync(default,
            repair: (id, start, ct) => bootstrapper.RestorePreviousRuntimeAsync(RedisSvc, Install, "", start, ct), runtime: fake);

        var row = await db.InstalledComponents.AsNoTracking().SingleAsync();
        Assert.Equal(ComponentInstallStatus.Failed, row.Status);
        Assert.Contains("could not be verified", row.LastError);
        Assert.Contains("measure-strict", fake.Log);
        Assert.DoesNotContain("running", row.LastError.Replace("restoring", ""), StringComparison.OrdinalIgnoreCase);
    }

    // ---- Engel B: "files-restored" evresi ----
    [Fact]
    public async Task After_files_are_restored_a_failed_service_repair_keeps_the_journal_and_the_next_start_resumes_without_moving_files_again()
    {
        AddRow("redis", Install, "", "5.0.14");
        DieAfterSwap();

        await Worker(out _).RecoverAsync(default, repair: (_, _, _) => throw new IOException("port busy"), runtime: new FakeRuntime());

        var journal = Directory.GetFiles(SwapJournals, "*.json").Single();
        Assert.Contains("files-restored", File.ReadAllText(journal));
        Write(Install, "data/added-after-restore.txt", "written while the panel was down");
        var resumed = 0;

        await Worker(out _).RecoverAsync(default, repair: (_, _, _) => { resumed++; return Task.CompletedTask; }, runtime: new FakeRuntime());

        Assert.Equal(1, resumed);
        Assert.Empty(Directory.GetFiles(SwapJournals));
        Assert.False(Directory.Exists(ComponentSwap.PreviousPathFor(Install)));
        Assert.Equal("written while the panel was down", File.ReadAllText(Path.Combine(Install, "data", "added-after-restore.txt")));
        Assert.Equal(ComponentInstallStatus.Installed, (await db.InstalledComponents.AsNoTracking().SingleAsync()).Status);
    }

    [Fact]
    public async Task A_cancelled_repair_keeps_the_journal_for_the_next_start()
    {
        AddRow("redis", Install, "", "5.0.14");
        DieAfterSwap();

        await Assert.ThrowsAsync<OperationCanceledException>(() => Worker(out _).RecoverAsync(default,
            repair: (_, _, _) => throw new OperationCanceledException(), runtime: new FakeRuntime()));

        Assert.Contains("files-restored", File.ReadAllText(Directory.GetFiles(SwapJournals, "*.json").Single()));
    }

    // ---- Engel C: kilit yüzünden vazgeçilirse yerindeki sürüm yeniden ayağa kalkar ----
    [Fact]
    public async Task When_locks_stop_the_undo_after_the_service_was_stopped_the_version_in_place_is_re_registered_started_and_measured_and_the_journal_stays()
    {
        AddRow("redis", Install, "", "5.0.14");
        DieAfterSwap();
        var fake = new FakeRuntime { StopDeletesRegistration = true };
        var bootstrapper = Create(); bootstrapper.Runtime = fake;
        FileStream held = new(Path.Combine(Install, "bin", "redis-server.exe"), FileMode.Open, FileAccess.Read, FileShare.None);
        try
        {
            await Worker(out _).RecoverAsync(default,
                repair: (id, start, ct) => bootstrapper.RestorePreviousRuntimeAsync(RedisSvc, Install, "", start, ct), runtime: fake);
        }
        finally { held.Dispose(); }

        Assert.Equal(["stop", "register", "measure-strict"], fake.Log);
        Assert.Equal(RuntimeState.Running, fake.States["AdaRedis"]);
        Assert.Single(Directory.GetFiles(SwapJournals, "*.json"));
        Assert.Equal("NEW binary", File.ReadAllText(Path.Combine(Install, "bin", "redis-server.exe")));
        var row = await db.InstalledComponents.AsNoTracking().SingleAsync();
        Assert.Equal(ComponentInstallStatus.Installed, row.Status);
        Assert.Contains("nothing was moved", row.LastError);
    }

    [Fact]
    public async Task A_short_lived_lock_is_retried_and_the_undo_then_succeeds()
    {
        AddRow("redis", Install, "", "5.0.14");
        DieAfterSwap();
        ComponentSwap.ProbeAttempts = 50;
        FileStream held = new(Path.Combine(Install, "bin", "redis-server.exe"), FileMode.Open, FileAccess.Read, FileShare.None);
        var release = Task.Run(async () => { await Task.Delay(100); held.Dispose(); });

        await Worker(out _).RecoverAsync(default, repair: (_, _, _) => Task.CompletedTask, runtime: new FakeRuntime());
        await release;

        Assert.Equal("OLD binary", File.ReadAllText(Path.Combine(Install, "bin", "redis-server.exe")));
        Assert.Empty(Directory.GetFiles(SwapJournals));
    }

    // ---- Engel D: var olan kayıt silinmez ----
    [Fact]
    public async Task A_stopped_service_is_started_through_its_EXISTING_registration_and_never_re_registered()
    {
        SeedRedis();
        var fake = new FakeRuntime(); fake.States["AdaRedis"] = RuntimeState.Stopped;
        var bootstrapper = Create(); bootstrapper.Runtime = fake;

        await bootstrapper.RestorePreviousRuntimeAsync(RedisSvc, Install, "", true, default);

        Assert.Equal(["start-existing", "measure-strict"], fake.Log);
    }

    [Fact]
    public async Task A_service_still_stopping_is_waited_for_and_then_started_not_deleted_and_recreated()
    {
        SeedRedis();
        var fake = new FakeRuntime(); fake.States["AdaRedis"] = RuntimeState.Transitioning;
        var bootstrapper = Create(); bootstrapper.Runtime = fake;

        await bootstrapper.RestorePreviousRuntimeAsync(RedisSvc, Install, "", true, default);

        Assert.Equal(["wait", "start-existing", "measure-strict"], fake.Log);
    }

    [Fact]
    public async Task Only_a_registration_that_truly_does_not_exist_or_will_not_start_is_re_created()
    {
        SeedRedis();
        var missing = new FakeRuntime(); missing.States.Clear();
        var a = Create(); a.Runtime = missing;
        await a.RestorePreviousRuntimeAsync(RedisSvc, Install, "", true, default);
        Assert.Equal(["register", "measure-strict"], missing.Log);

        var broken = new FakeRuntime { StartFails = true }; broken.States["AdaRedis"] = RuntimeState.Stopped;
        var b = Create(); b.Runtime = broken;
        await b.RestorePreviousRuntimeAsync(RedisSvc, Install, "", true, default);
        Assert.Equal(["start-existing", "register", "measure-strict"], broken.Log);
    }

    // ---- Küçükler ----
    [Fact]
    public async Task A_service_that_was_deliberately_stopped_before_the_update_is_not_started_by_the_repair()
    {
        SeedRedis();
        var fake = new FakeRuntime(); fake.States["AdaRedis"] = RuntimeState.Stopped;
        var bootstrapper = Create(); bootstrapper.Runtime = fake;

        await bootstrapper.RestorePreviousRuntimeAsync(RedisSvc, Install, "", startIfStopped: false, default);

        Assert.DoesNotContain("start-existing", fake.Log);
        Assert.DoesNotContain("register", fake.Log);
        var swap = ComponentSwap.Begin(SwapJournals, "redis", Install, "AdaRedis", serviceWasRunning: false);
        Assert.Contains("\"serviceWasRunning\": false", File.ReadAllText(ComponentSwap.JournalPathFor(SwapJournals, "redis")));
        swap.Abandon();
    }

    [Fact]
    public void If_the_second_folder_move_fails_the_first_is_put_back_by_the_rollback()
    {
        SeedRedis();
        var swap = ComponentSwap.Begin(SwapJournals, "redis", Install, "AdaRedis");
        Write(swap.StagingDirectory, "bin/redis-server.exe", "NEW binary");
        Directory.Delete(swap.StagingDirectory, true); // ikinci taşıma düşecek

        Assert.ThrowsAny<IOException>(() => swap.Activate(["data"]));
        swap.Rollback();

        Assert.Equal("OLD binary", File.ReadAllText(Path.Combine(Install, "bin", "redis-server.exe")));
        Assert.Equal("customer cache data", File.ReadAllText(Path.Combine(Install, "data", "dump.rdb")));
    }

    [Fact]
    public void Journal_writes_are_atomic_and_leave_no_temporary_file()
    {
        SeedRedis();
        var swap = ComponentSwap.Begin(SwapJournals, "redis", Install, "AdaRedis");
        swap.MarkRuntimeStopping();

        Assert.Empty(Directory.GetFiles(SwapJournals, "*.tmp"));
        Assert.Contains("stopping", File.ReadAllText(ComponentSwap.JournalPathFor(SwapJournals, "redis")));
        swap.Abandon();
    }

    [Fact]
    public async Task An_interrupted_removal_that_is_recovered_never_leaves_the_record_installed()
    {
        SeedRedis();
        AddRow("redis", Install, "", "5.0.14");
        ComponentStatePreservation.Capture(Install, ["data"], Path.Combine(RemovalJournals, "redis-" + Guid.NewGuid().ToString("N") + ".json"));

        await Worker(out _).RecoverAsync(default, repair: (_, _, _) => Task.CompletedTask, runtime: new FakeRuntime());

        var row = await db.InstalledComponents.AsNoTracking().SingleAsync();
        Assert.Equal(ComponentInstallStatus.Failed, row.Status);
        Assert.Contains("interrupted", row.LastError);
        Assert.Equal("customer cache data", File.ReadAllText(Path.Combine(Install, "data", "dump.rdb")));
    }

    [Fact]
    public async Task Recovery_waits_for_the_component_lock_before_moving_anything()
    {
        AddRow("redis", Install, "", "5.0.14");
        DieAfterSwap();
        var lease = await ComponentBootstrapper.EnterComponentAsync("redis", default);
        var recovery = Task.Run(() => Worker(out _).RecoverAsync(default, repair: (_, _, _) => Task.CompletedTask, runtime: new FakeRuntime()));

        await Task.Delay(300);
        Assert.False(recovery.IsCompleted);
        Assert.Equal("NEW binary", File.ReadAllText(Path.Combine(Install, "bin", "redis-server.exe")));
        lease.Dispose();
        await recovery.WaitAsync(TimeSpan.FromSeconds(20));

        Assert.Equal("OLD binary", File.ReadAllText(Path.Combine(Install, "bin", "redis-server.exe")));
    }

    [Fact]
    public void Journal_less_leftovers_say_the_truth_that_they_are_not_restored_automatically()
    {
        SeedRedis();
        Directory.CreateDirectory(Path.Combine(root, "runtimes", ".redis-preserved-abc", "data"));

        var without = Assert.Throws<AppException>(() => ComponentBootstrapper.EnsureNoUnrestoredPreservedData("redis", Install, null, true));
        var with = Assert.Throws<AppException>(() => ComponentBootstrapper.EnsureNoUnrestoredPreservedData("redis", Install, null, true, hasJournal: true));

        Assert.Contains("NO change journal", without.Details);
        Assert.Contains(".redis-preserved-abc", without.Details);
        Assert.Contains("restores it at start", with.Details);
    }

    [Fact]
    public void Only_the_two_newest_PostgreSQL_update_backups_are_kept()
    {
        var dir = Path.Combine(root, "backups"); Directory.CreateDirectory(dir);
        foreach (var stamp in new[] { "20260101", "20260102", "20260103", "20260104" })
            File.WriteAllText(Path.Combine(dir, $"postgresql-16-before-update-{stamp}.sql"), "x");

        ComponentBootstrapper.PruneOldUpdateBackups(dir, 2);

        Assert.Equal(["postgresql-16-before-update-20260103.sql", "postgresql-16-before-update-20260104.sql"],
            Directory.GetFiles(dir).Select(Path.GetFileName).Order().ToArray());
    }

    // ---- Tur 3 / Engel 1: "files-restored" günlüğü bileşeni kilitlemez ----
    private static readonly ComponentManifestItemDto Maria = new() { Id = "mariadb-11", Type = "zip", DisplayName = "MariaDB 11", ServiceName = "AdaMariaDB" };

    private Task ApplyTo(ComponentBootstrapper bootstrapper, ComponentManifestItemDto component, string dir, ComponentBootstrapper.StagedReplacementOutcome outcome,
        Func<Task> activate, Func<Task>? restore = null)
        => bootstrapper.ApplyStagedReplacementAsync(component, dir, outcome,
            staging => { Write(staging, "bin/server.exe", "NEW binary"); return Task.CompletedTask; },
            ct => Task.CompletedTask, activate,
            restore ?? (() => bootstrapper.RestorePreviousRuntimeAsync(component, dir, "", true, default)), default);

    [Fact]
    public async Task Remove_keeping_data_then_reinstall_whose_service_step_fails_can_be_installed_again_and_the_data_and_password_stay()
    {
        var dir = Path.Combine(root, "runtimes", "mariadb", "11");
        Write(dir, "bin/server.exe", "OLD"); Write(dir, "data/customer.ibd", "customer rows");
        AddRow("mariadb-11", dir, "keep-me-secret", "11.4.2");
        var bootstrapper = Create(); bootstrapper.Runtime = new FakeRuntime();
        await bootstrapper.RemoveAsync("mariadb-11", null, null);
        Assert.False(File.Exists(Path.Combine(dir, "bin", "server.exe")));

        var first = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            ApplyTo(bootstrapper, Maria, dir, new ComponentBootstrapper.StagedReplacementOutcome(), () => throw new InvalidOperationException("service step failed")));
        Assert.Equal("service step failed", first.Message);
        Assert.Empty(Directory.Exists(SwapJournals) ? Directory.GetFiles(SwapJournals) : []);
        Assert.Equal("customer rows", File.ReadAllText(Path.Combine(dir, "data", "customer.ibd")));

        await ApplyTo(bootstrapper, Maria, dir, new ComponentBootstrapper.StagedReplacementOutcome(), () => Task.CompletedTask);

        Assert.Equal("customer rows", File.ReadAllText(Path.Combine(dir, "data", "customer.ibd")));
        Assert.Equal("NEW binary", File.ReadAllText(Path.Combine(dir, "bin", "server.exe")));
        Assert.Equal("keep-me-secret", bootstrapper.ReadPreservedState("mariadb-11")!.GeneratedPassword);
    }

    [Fact]
    public async Task When_the_new_version_fails_and_the_old_one_will_not_start_either_the_component_can_still_be_reinstalled_and_removed()
    {
        SeedRedis();
        AddRow("redis", Install, "", "5.0.14");
        var bootstrapper = Create(); bootstrapper.Runtime = new FakeRuntime { StartFails = true, States = { ["AdaRedis"] = RuntimeState.Stopped }, StopsInTime = true };
        var outcome = new ComponentBootstrapper.StagedReplacementOutcome();

        await Assert.ThrowsAsync<AppException>(() => ApplyTo(bootstrapper, RedisSvc, Install, outcome,
            () => throw new InvalidOperationException("new unhealthy"), () => throw new IOException("old would not start")));
        Assert.Contains("files-restored", File.ReadAllText(Directory.GetFiles(SwapJournals, "*.json").Single()));

        // Yeni kurulum günlüğü devralır (dosya ve veri yerinde, silinmez).
        await ApplyTo(bootstrapper, RedisSvc, Install, new ComponentBootstrapper.StagedReplacementOutcome(), () => Task.CompletedTask);
        Assert.Equal("customer cache data", File.ReadAllText(Path.Combine(Install, "data", "dump.rdb")));
        Assert.Empty(Directory.GetFiles(SwapJournals));

        // Kaldırma da 409 vermez.
        var other = Path.Combine(root, "runtimes", "redis");
        var stuck = ComponentSwap.Begin(SwapJournals, "redis", Install, "AdaRedis");
        Write(stuck.StagingDirectory, "bin/redis-server.exe", "NEW");
        stuck.MarkRuntimeStopping();
        stuck.Activate(["data"]);
        Assert.Equal("software.update_pending_recovery", (await Assert.ThrowsAsync<AppException>(() => bootstrapper.RemoveAsync("redis", null, null))).MessageKey);
        stuck.Rollback(); // files-restored
        await bootstrapper.RemoveAsync("redis", null, null);
        Assert.Equal("customer cache data", File.ReadAllText(Path.Combine(other, "data", "dump.rdb")));
    }

    [Fact]
    public void A_folder_with_only_kept_data_has_no_program_and_so_no_service_to_restore()
    {
        Write(Install, "data/dump.rdb", "x");
        Assert.False(ComponentBootstrapper.HasProgramFiles("redis", Install));
        Write(Install, "bin/redis-server.exe", "p");
        Assert.True(ComponentBootstrapper.HasProgramFiles("redis", Install));
    }

    [Fact]
    public async Task Restoring_a_data_only_folder_does_not_fail_looking_for_an_executable()
    {
        Write(Install, "data/dump.rdb", "x");
        var fake = new FakeRuntime(); var bootstrapper = Create(); bootstrapper.Runtime = fake;

        await bootstrapper.RestorePreviousRuntimeAsync(RedisSvc, Install, "", true, default);

        Assert.Empty(fake.Log);
    }

    // ---- Engel 2: görev tabanlı bileşen kaldırılırken 2 dk beklenmez ----
    [Fact]
    public async Task Removing_a_task_based_component_never_waits_for_a_windows_service_that_does_not_exist()
    {
        var name = "AdaTestTask-" + Guid.NewGuid().ToString("N");
        var fake = new FakeRuntime { Tasks = { name }, States = { [name] = RuntimeState.Running } };
        var bootstrapper = Create(); bootstrapper.Runtime = fake;

        await bootstrapper.TryRemoveServiceAsync(name, default).WaitAsync(TimeSpan.FromSeconds(20));

        Assert.DoesNotContain("wait", fake.Log);
    }

    // ---- Engel 3: bilerek kapalı görev silinmez ----
    private static readonly ComponentManifestItemDto Stalwart = new() { Id = "stalwart-mail", Type = "zip", DisplayName = "Stalwart", ServiceName = "AdaStalwart" };

    [Fact]
    public async Task A_deliberately_stopped_task_is_left_alone_and_a_re_registration_is_stopped_without_deleting_the_task()
    {
        var dir = Path.Combine(root, "runtimes", "stalwart");
        Write(dir, "bin/stalwart.exe", "p"); Write(dir, "data/mail.db", "m");
        var kept = new FakeRuntime { Tasks = { "AdaStalwart" }, States = { ["AdaStalwart"] = RuntimeState.Stopped } };
        var a = Create(); a.Runtime = kept;
        await a.RestorePreviousRuntimeAsync(Stalwart, dir, "", startIfStopped: false, default);
        Assert.Equal(RuntimeState.Stopped, kept.States["AdaStalwart"]);
        Assert.DoesNotContain("start-existing", kept.Log);

        var deleted = new FakeRuntime { Tasks = { "AdaStalwart" } };
        deleted.States.Clear();
        var b = Create(); b.Runtime = deleted;
        await b.RestorePreviousRuntimeAsync(Stalwart, dir, "", startIfStopped: false, default);

        Assert.Equal(["register", "stop-keep"], deleted.Log);
        Assert.Equal(RuntimeState.Stopped, deleted.States["AdaStalwart"]); // kayıt duruyor: schtasks /Run çalışır
    }

    [Fact]
    public async Task The_real_stop_deletes_a_task_so_the_fake_makes_the_difference_visible()
    {
        var fake = new FakeRuntime { Tasks = { "AdaStalwart" }, States = { ["AdaStalwart"] = RuntimeState.Running } };
        await fake.StopAsync("AdaStalwart", root, default);
        Assert.False(fake.States.ContainsKey("AdaStalwart"));
    }

    // ---- Küçükler ----
    [Fact]
    public async Task An_unreadable_state_is_not_Missing_nothing_is_re_registered_and_an_error_is_raised()
    {
        SeedRedis();
        var fake = new FakeRuntime { Unreadable = true }; var bootstrapper = Create(); bootstrapper.Runtime = fake;

        await Assert.ThrowsAsync<AppException>(() => bootstrapper.RestorePreviousRuntimeAsync(RedisSvc, Install, "", true, default));

        Assert.Empty(fake.Log);
    }

    [Fact]
    public void Recovery_re_reads_the_journal_after_it_got_the_lock_so_a_journal_finished_meanwhile_is_not_replayed()
    {
        DieAfterSwap();
        var journal = ComponentSwap.JournalPathFor(SwapJournals, "redis");

        var results = ComponentSwap.RecoverAll(SwapJournals, null, _ => { File.Delete(journal); return null; });

        Assert.Empty(results);
        Assert.False(File.Exists(journal));
    }

    [Fact]
    public async Task A_service_stop_that_fails_at_startup_still_restarts_the_version_in_place_and_keeps_the_journal()
    {
        AddRow("redis", Install, "", "5.0.14");
        DieAfterSwap();
        var repaired = 0;

        await Worker(out _).RecoverAsync(default, repair: (_, _, _) => { repaired++; return Task.CompletedTask; },
            runtime: new FakeRuntime { OnStop = (_, _) => throw new AppException("software.process_failed") });

        Assert.Equal(1, repaired);
        Assert.Single(Directory.GetFiles(SwapJournals, "*.json"));
        Assert.Equal("NEW binary", File.ReadAllText(Path.Combine(Install, "bin", "redis-server.exe")));
        Assert.Equal(ComponentInstallStatus.Installed, (await db.InstalledComponents.AsNoTracking().SingleAsync()).Status);
    }

    [Fact]
    public async Task A_lock_during_an_in_session_rollback_starts_the_version_in_place_instead_of_leaving_the_component_down()
    {
        SeedRedis();
        var restored = 0;
        FileStream? held = null;
        try
        {
            var error = await Assert.ThrowsAsync<AppException>(() => ApplyTo(Create(), RedisSvc, Install, new ComponentBootstrapper.StagedReplacementOutcome(),
                () =>
                {
                    held = new FileStream(Path.Combine(Install, "bin", "server.exe"), FileMode.Open, FileAccess.Read, FileShare.None);
                    throw new InvalidOperationException("new unhealthy");
                },
                () => { restored++; return Task.CompletedTask; }));
            Assert.Equal("software.update_rollback_failed", error.MessageKey);
        }
        finally { held?.Dispose(); }

        Assert.Equal(1, restored);
        Assert.Single(Directory.GetFiles(SwapJournals, "*.json"));
    }

    [Fact]
    public async Task The_real_runtime_layer_reads_the_state_of_an_existing_service_and_of_a_missing_one_without_changing_anything()
    {
        var ops = new WindowsComponentRuntimeOps(null!, NullLogger.Instance);

        var existing = await ops.GetServiceStateAsync("EventLog", default);
        var missingService = await ops.GetServiceStateAsync("AdaNoSuch-" + Guid.NewGuid().ToString("N"), default);
        var missingAny = await ops.GetStateAsync("AdaNoSuch-" + Guid.NewGuid().ToString("N"), default);

        Assert.True(existing is RuntimeState.Running or RuntimeState.Stopped, existing.ToString());
        Assert.Equal(RuntimeState.Missing, missingService);
        Assert.Equal(RuntimeState.Missing, missingAny);
    }

    // ---- Tur 4: kayıtsız + yarım taşıma günlüğü silinmez ----
    [Fact]
    public async Task Without_a_record_a_locked_undo_keeps_the_journal_and_previous_folder_and_a_later_start_recovers()
    {
        DieAfterSwap();
        FileStream held = new(Path.Combine(Install, "bin", "redis-server.exe"), FileMode.Open, FileAccess.Read, FileShare.None);
        try { await Worker(out _).RecoverAsync(default, repair: (_, _, _) => Task.CompletedTask, runtime: new FakeRuntime()); }
        finally { held.Dispose(); }

        Assert.Single(Directory.GetFiles(SwapJournals, "*.json"));
        Assert.True(Directory.Exists(ComponentSwap.PreviousPathFor(Install)));

        await Worker(out _).RecoverAsync(default, repair: (_, _, _) => Task.CompletedTask, runtime: new FakeRuntime());

        Assert.Equal("OLD binary", File.ReadAllText(Path.Combine(Install, "bin", "redis-server.exe")));
        Assert.False(Directory.Exists(ComponentSwap.PreviousPathFor(Install)));
    }

    [Fact]
    public async Task Without_a_record_a_service_stop_over_30_seconds_keeps_the_journal_and_previous_folder()
    {
        DieAfterSwap();

        await Worker(out _).RecoverAsync(default, repair: (_, _, _) => Task.CompletedTask,
            runtime: new FakeRuntime { OnStop = (_, _) => throw new AppException("software.process_failed") });

        Assert.Single(Directory.GetFiles(SwapJournals, "*.json"));
        Assert.True(Directory.Exists(ComponentSwap.PreviousPathFor(Install)));
    }

    // ---- Küçük: veri silme yanıtı ----
    [Fact]
    public async Task The_response_does_not_claim_the_data_was_deleted_when_it_is_still_on_disk()
    {
        var calls = 0;
        var bootstrapper = Proxy<IComponentBootstrapper>((method, _) => method.Name switch
        {
            "GetRemovalImpactAsync" => Task.FromResult(new ComponentRemovalImpactDto { ComponentId = "redis", HoldsData = true, DataPaths = ["C:\\x\\data"] }),
            "RemoveAsync" => Task.FromResult<IReadOnlyCollection<string>>([]),
            _ => throw new NotSupportedException(method.Name)
        });
        calls++;
        var controller = new SoftwareController(bootstrapper, null!, null!, null!, null!, null!)
        {
            ControllerContext = new ControllerContext
            {
                HttpContext = new DefaultHttpContext
                {
                    User = new ClaimsPrincipal(new ClaimsIdentity(
                        [new Claim(ClaimTypes.NameIdentifier, Guid.NewGuid().ToString()), new Claim(ClaimTypes.Role, "Administrator")], "test"))
                }
            }
        };

        var result = Assert.IsType<OkObjectResult>((await controller.RemoveAsync("redis", true, "Redis")).Result);

        var payload = System.Text.Json.JsonSerializer.Serialize(((dynamic)result.Value!).Data);
        Assert.Contains("\"dataDeleted\":false", payload);
        Assert.True(calls > 0);
    }

    private static T Proxy<T>(Func<MethodInfo, object?[], object?> handler) where T : class
    {
        var proxy = DispatchProxy.Create<T, PostgresDatabaseIdentityConsumersTests.StrictProxy>();
        ((PostgresDatabaseIdentityConsumersTests.StrictProxy)(object)proxy).Handler = handler;
        return proxy;
    }

    // ---- Orta dalga B1/B2/B3 (bileşen bakiyeleri) ----

    /// <summary>GetStateAsync'i FIRLATAN çalışma katmanı (B2); gerisi sahteye gider.</summary>
    private sealed class StateThrowingRuntime(FakeRuntime inner) : IComponentRuntimeOps
    {
        public Task StopAsync(string serviceName, string installDirectory, CancellationToken ct) => inner.StopAsync(serviceName, installDirectory, ct);
        public Task StopKeepingRegistrationAsync(string serviceName, string installDirectory, CancellationToken ct) => inner.StopKeepingRegistrationAsync(serviceName, installDirectory, ct);
        public Task<RuntimeState> GetStateAsync(string serviceName, CancellationToken ct) => throw new IOException("service control manager is not reachable");
        public Task<RuntimeState> GetServiceStateAsync(string serviceName, CancellationToken ct) => inner.GetServiceStateAsync(serviceName, ct);
        public Task<bool> WaitStoppedAsync(string serviceName, TimeSpan timeout, CancellationToken ct) => inner.WaitStoppedAsync(serviceName, timeout, ct);
        public Task StartExistingAsync(string serviceName, CancellationToken ct) => inner.StartExistingAsync(serviceName, ct);
        public Task RegisterAsync(ComponentManifestItemDto component, string installDirectory, string password, CancellationToken ct) => inner.RegisterAsync(component, installDirectory, password, ct);
        public Task MeasureAsync(ComponentManifestItemDto component, string installDirectory, string password, bool strict, CancellationToken ct) => inner.MeasureAsync(component, installDirectory, password, strict, ct);
    }

    [Theory]
    [InlineData("stop")]
    [InlineData("preserve")]
    public async Task B1_when_stopping_or_setting_data_aside_fails_a_service_that_was_running_is_restarted_and_measured(string failingStep)
    {
        var outcome = new ComponentBootstrapper.StagedReplacementOutcome { ServiceWasRunning = true };
        var restarted = 0;

        var error = await Assert.ThrowsAsync<IOException>(() => Create().StopAndSetAsideAsync(
            RedisSvc, outcome, hadPrevious: true,
            stopAsync: _ => failingStep == "stop" ? throw new IOException("stop failed") : Task.CompletedTask,
            preserve: () => failingStep == "preserve" ? throw new IOException("move failed") : null!,
            restoreOldAsync: () => { restarted++; return Task.CompletedTask; },
            default));

        Assert.Contains("failed", error.Message);
        Assert.Equal(1, restarted);
        Assert.True(outcome.PreviousRunning);
        Assert.True(outcome.PreviousUntouched);
    }

    [Fact]
    public async Task B1_a_service_that_was_deliberately_stopped_is_not_started_and_a_failed_restart_is_never_reported_as_running()
    {
        var stoppedBefore = new ComponentBootstrapper.StagedReplacementOutcome { ServiceWasRunning = false };
        var started = 0;
        await Assert.ThrowsAsync<IOException>(() => Create().StopAndSetAsideAsync(
            RedisSvc, stoppedBefore, true, _ => throw new IOException("stop failed"), () => null!, () => { started++; return Task.CompletedTask; }, default));
        Assert.Equal(0, started);

        var runningBefore = new ComponentBootstrapper.StagedReplacementOutcome { ServiceWasRunning = true };
        var failure = await Assert.ThrowsAsync<AppException>(() => Create().StopAndSetAsideAsync(
            RedisSvc, runningBefore, true, _ => throw new IOException("stop failed"), () => null!, () => throw new IOException("port busy"), default));
        Assert.Equal("software.update_rollback_failed", failure.MessageKey);
        Assert.False(runningBefore.PreviousRunning);
    }

    [Fact]
    public async Task B2_when_the_service_state_cannot_be_read_the_untouched_healthy_old_version_stays_installed_with_the_error()
    {
        SeedRedis();
        var row = AddRow("redis", Install, "", "5.0.14");
        var service = Create();
        service.Runtime = new StateThrowingRuntime(new FakeRuntime());
        var outcome = new ComponentBootstrapper.StagedReplacementOutcome();

        await Assert.ThrowsAsync<IOException>(() => service.ApplyStagedReplacementAsync(
            RedisSvc, Install, outcome, _ => Task.CompletedTask, _ => Task.CompletedTask, () => Task.CompletedTask, () => Task.CompletedTask, default));
        Assert.True(outcome.PreviousUntouched);

        await service.RecordInstallFailureAsync(RedisSvc, Install, row, installationFilesChanged: true, outcome, "state unreadable", default);

        var saved = await db.InstalledComponents.AsNoTracking().SingleAsync();
        Assert.Equal(ComponentInstallStatus.Installed, saved.Status);
        Assert.Equal("state unreadable", saved.LastError);
        Assert.Equal("OLD binary", File.ReadAllText(Path.Combine(Install, "bin", "redis-server.exe")));
    }

    [Fact]
    public async Task B3_a_record_whose_folder_has_no_program_and_whose_undo_was_blocked_by_a_lock_is_not_marked_installed()
    {
        AddRow("redis", Install, "", "5.0.14");
        SeedRedis();
        var swap = ComponentSwap.Begin(SwapJournals, "redis", Install, "AdaRedis");
        Write(swap.StagingDirectory, "readme.txt", "new package without a program");
        swap.MarkRuntimeStopping();
        swap.Activate(["data"]);
        var repaired = 0;

        // Durdurma düşer -> dosyalar kilitli sayılır -> InPlaceRepair; klasörde .exe yok.
        await Worker(out _).RecoverAsync(default,
            repair: (_, _, _) => { repaired++; return Task.CompletedTask; },
            runtime: new FakeRuntime { OnStop = (_, _) => throw new IOException("locked") });

        var saved = await db.InstalledComponents.AsNoTracking().SingleAsync();
        Assert.Equal(ComponentInstallStatus.Failed, saved.Status);
        Assert.Contains("NOT marked installed", saved.LastError);
        Assert.Equal(0, repaired);
        Assert.NotEmpty(Directory.GetFiles(SwapJournals)); // günlük kalır: sonraki açılışta yeniden denenir
    }

    private sealed class Plain : ISecretProtector
    {
        public string Protect(string plaintext) => "protected:" + plaintext;
        public string Unprotect(string protectedValue) => protectedValue["protected:".Length..];
    }

    public void Dispose()
    {
        db.Dispose();
        connection.Dispose();
        if (Directory.Exists(root)) Directory.Delete(root, recursive: true);
    }
}
