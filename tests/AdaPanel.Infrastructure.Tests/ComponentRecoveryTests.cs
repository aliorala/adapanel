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

        await worker.RecoverAsync(default,
            repair: (id, _) => { order.Add("repair:" + File.ReadAllText(Path.Combine(Install, "bin", "redis-server.exe"))); return Task.CompletedTask; },
            stopRuntime: state => order.Add("stop:" + state.ServiceName + ":" + File.ReadAllText(Path.Combine(Install, "bin", "redis-server.exe"))));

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

        await Worker(out _).RecoverAsync(default, repair: (_, _) => throw new IOException("port busy"), stopRuntime: _ => { });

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

        await Worker(out _).RecoverAsync(default, repair: (_, _) => { calls++; return Task.CompletedTask; }, stopRuntime: _ => calls++);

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
            await Worker(out _).RecoverAsync(default, repair: (_, _) => Task.CompletedTask, stopRuntime: _ => { });

            // Hiçbir şey taşınmadı: yeni sürüm yerinde, eski klasör ve veri öncekinde.
            Assert.True(File.Exists(Path.Combine(ComponentSwap.PreviousPathFor(Install), "bin", "redis-server.exe")));
            Assert.Equal("customer cache data", File.ReadAllText(Path.Combine(Install, "data", "dump.rdb")));
            var row = await db.InstalledComponents.AsNoTracking().SingleAsync();
            Assert.Equal(ComponentInstallStatus.Failed, row.Status);
            Assert.Contains("nothing was moved", row.LastError);
        }
        finally { held.Dispose(); held = null; }

        await Worker(out _).RecoverAsync(default, repair: (_, _) => Task.CompletedTask, stopRuntime: _ => { });

        Assert.Equal("OLD binary", File.ReadAllText(Path.Combine(Install, "bin", "redis-server.exe")));
        Assert.Equal(ComponentInstallStatus.Installed, (await db.InstalledComponents.AsNoTracking().SingleAsync()).Status);
    }

    [Fact]
    public async Task Worker_also_puts_back_data_set_aside_by_an_interrupted_removal()
    {
        SeedRedis();
        ComponentStatePreservation.Capture(Install, ["data"], Path.Combine(RemovalJournals, "redis-x.json"));

        await Worker(out _).RecoverAsync(default, repair: (_, _) => Task.CompletedTask, stopRuntime: _ => { });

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
