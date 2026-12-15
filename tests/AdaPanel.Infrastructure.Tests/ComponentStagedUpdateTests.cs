using AdaPanel.Core.Common;
using AdaPanel.Core.Dtos.Components;
using AdaPanel.Infrastructure.Bootstrap;
using AdaPanel.Infrastructure.Options;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace AdaPanel.Infrastructure.Tests;

/// <summary>
/// Madde 22: başarısız güncelleme çalışan sürümü silmez. Yeni sürüm ayrı klasörde hazırlanır; her adım düşerse
/// eski klasör + veri geri gelir; eski klasör yalnız sağlık ölçümü geçince silinir; süreç ölürse açılışta toparlanır.
/// </summary>
public sealed class ComponentStagedUpdateTests : IDisposable
{
    private readonly string root = Path.Combine(Path.GetTempPath(), "adapanel-staged-" + Guid.NewGuid().ToString("N"));
    private string Install => Path.Combine(root, "runtimes", "redis");
    private string Journals => Path.Combine(root, "config", "component-swaps");

    private ComponentBootstrapper Create() => new(null!, null!, null!, null!,
        Microsoft.Extensions.Options.Options.Create(new PanelRuntimeOptions { DataRoot = root }), null!, null!,
        NullLogger<ComponentBootstrapper>.Instance);

    private static void Write(string directory, string relative, string content)
    {
        var path = Path.Combine(directory, relative);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, content);
    }

    private static string Read(string directory, string relative) => File.ReadAllText(Path.Combine(directory, relative));

    private void SeedRunningVersion()
    {
        Write(Install, "bin/redis-server.exe", "OLD binary");
        Write(Install, "data/dump.rdb", "customer cache data");
        Write(Install, "data/nested/appendonly.aof", "customer journal");
        Write(Install, "logs/redis.log", "old log");
    }

    private static readonly ComponentManifestItemDto Redis = new() { Id = "redis", Type = "zip", DisplayName = "Redis" };

    private Task Apply(
        ComponentBootstrapper.StagedReplacementOutcome outcome,
        Func<string, Task>? stage = null,
        Func<CancellationToken, Task>? stop = null,
        Func<Task>? activate = null,
        Func<Task>? restore = null)
        => Create().ApplyStagedReplacementAsync(Redis, Install, outcome,
            stage ?? (staging => { Write(staging, "bin/redis-server.exe", "NEW binary"); Write(staging, "data/dump.rdb", "factory empty"); return Task.CompletedTask; }),
            stop ?? (_ => Task.CompletedTask),
            activate ?? (() => Task.CompletedTask),
            restore ?? (() => Task.CompletedTask),
            default);

    /// <param name="journalKept">Dosyalar geri konduktan sonra servis geri gelip ölçülene kadar günlük "files-restored" evresinde KALIR.</param>
    private void AssertOldVersionAndDataBack(bool journalKept = false)
    {
        if (journalKept)
        {
            Assert.Contains("files-restored", File.ReadAllText(Assert.Single(Directory.GetFiles(Journals, "*.json"))));
            ComponentSwap.CompleteRecovery(Journals, "redis");
        }

        Assert.Equal("OLD binary", Read(Install, "bin/redis-server.exe"));
        Assert.Equal("customer cache data", Read(Install, "data/dump.rdb"));
        Assert.Equal("customer journal", Read(Install, "data/nested/appendonly.aof"));
        Assert.Equal("old log", Read(Install, "logs/redis.log"));
        AssertNoLeftovers();
    }

    private void AssertNoLeftovers()
    {
        Assert.False(Directory.Exists(ComponentSwap.StagingPathFor(Install)));
        Assert.False(Directory.Exists(ComponentSwap.PreviousPathFor(Install)));
        Assert.Empty(Directory.Exists(Journals) ? Directory.GetFiles(Journals) : []);
    }

    [Fact]
    public async Task Successful_update_swaps_the_program_keeps_the_data_and_deletes_the_old_folder_only_after_the_health_check()
    {
        SeedRunningVersion();
        var oldFolderExistedDuringHealthCheck = false;
        var outcome = new ComponentBootstrapper.StagedReplacementOutcome();

        await Apply(outcome, activate: () =>
        {
            // Sağlık ölçümü sırasında eski klasör HÂLÂ duruyor (geri dönüş yolu).
            oldFolderExistedDuringHealthCheck = Directory.Exists(ComponentSwap.PreviousPathFor(Install));
            Assert.Equal("NEW binary", Read(Install, "bin/redis-server.exe"));
            Assert.Equal("customer cache data", Read(Install, "data/dump.rdb"));
            return Task.CompletedTask;
        });

        Assert.True(oldFolderExistedDuringHealthCheck);
        Assert.Equal("NEW binary", Read(Install, "bin/redis-server.exe"));
        Assert.Equal("customer cache data", Read(Install, "data/dump.rdb"));
        Assert.Equal("customer journal", Read(Install, "data/nested/appendonly.aof"));
        AssertNoLeftovers();
    }

    [Fact]
    public async Task Failure_while_preparing_the_new_version_never_touches_the_running_one()
    {
        SeedRunningVersion();
        var stopped = false;
        var outcome = new ComponentBootstrapper.StagedReplacementOutcome();

        var error = await Assert.ThrowsAsync<IOException>(() => Apply(outcome,
            stage: _ => throw new IOException("download is corrupt"), stop: _ => { stopped = true; return Task.CompletedTask; }));

        Assert.Equal("download is corrupt", error.Message);
        Assert.False(stopped);
        Assert.True(outcome.PreviousRunning);
        AssertOldVersionAndDataBack();
    }

    [Fact]
    public async Task Failure_after_the_swap_restores_the_old_folder_the_data_and_the_service_and_says_the_old_version_runs()
    {
        SeedRunningVersion();
        var outcome = new ComponentBootstrapper.StagedReplacementOutcome();
        var restored = false;
        var stops = 0;

        var error = await Assert.ThrowsAsync<AppException>(() => Apply(outcome,
            stop: _ => { stops++; return Task.CompletedTask; },
            activate: () => throw new InvalidOperationException("service did not start"),
            restore: () => { restored = true; Assert.Equal("OLD binary", Read(Install, "bin/redis-server.exe")); return Task.CompletedTask; }));

        Assert.Equal("software.update_failed_previous_running", error.MessageKey);
        Assert.Contains("service did not start", error.Details);
        Assert.True(restored);
        Assert.True(outcome.PreviousRunning);
        Assert.Equal(2, stops); // eski çalışma durduruldu, yenisi geri almadan önce yeniden durduruldu
        AssertOldVersionAndDataBack();
    }

    [Fact]
    public async Task Data_inside_the_program_folder_is_never_lost_while_it_is_moved_and_moved_back()
    {
        SeedRunningVersion();
        string? seenDuringHealthCheck = null;
        var outcome = new ComponentBootstrapper.StagedReplacementOutcome();

        await Assert.ThrowsAsync<AppException>(() => Apply(outcome, activate: () =>
        {
            seenDuringHealthCheck = Read(Install, "data/nested/appendonly.aof");
            throw new InvalidOperationException("health check failed");
        }));

        Assert.Equal("customer journal", seenDuringHealthCheck);
        AssertOldVersionAndDataBack();
        Assert.Equal(["appendonly.aof"], Directory.GetFiles(Path.Combine(Install, "data", "nested")).Select(Path.GetFileName).ToArray());
        Assert.Equal(["dump.rdb"], Directory.GetFiles(Path.Combine(Install, "data")).Select(Path.GetFileName).ToArray());
    }

    [Fact]
    public async Task Failed_rollback_is_reported_loudly_and_the_old_folder_is_never_deleted_then_recovered_at_next_start()
    {
        SeedRunningVersion();
        var outcome = new ComponentBootstrapper.StagedReplacementOutcome();
        FileStream? lockFile = null;

        var error = await Assert.ThrowsAsync<AppException>(() => Apply(outcome, activate: () =>
        {
            // Yeni sürümün bir dosyası açık kalır: klasör geri adlandırılamaz.
            lockFile = new FileStream(Path.Combine(Install, "bin", "redis-server.exe"), FileMode.Open, FileAccess.Read, FileShare.None);
            throw new InvalidOperationException("health check failed");
        }));

        try
        {
            Assert.Equal("software.update_rollback_failed", error.MessageKey);
            Assert.False(outcome.PreviousRunning);
            Assert.Contains(ComponentSwap.PreviousPathFor(Install), error.Details);
            // Eski klasör ve içindeki eski sürüm SİLİNMEDİ.
            Assert.Equal("OLD binary", Read(ComponentSwap.PreviousPathFor(Install), "bin/redis-server.exe"));
            Assert.Single(Directory.GetFiles(Journals));
        }
        finally { lockFile?.Dispose(); }

        var recovered = ComponentSwap.RecoverAll(Journals);

        Assert.Equal(ComponentSwap.RecoveryOutcome.RolledBack, Assert.Single(recovered).Outcome);
        AssertOldVersionAndDataBack(journalKept: true);
    }

    [Fact]
    public async Task Failure_to_restart_the_old_version_after_a_good_rollback_says_the_files_are_back_but_health_is_unconfirmed()
    {
        SeedRunningVersion();
        var outcome = new ComponentBootstrapper.StagedReplacementOutcome();

        var error = await Assert.ThrowsAsync<AppException>(() => Apply(outcome,
            activate: () => throw new InvalidOperationException("new version unhealthy"),
            restore: () => throw new InvalidOperationException("old service would not start")));

        Assert.Equal("software.update_rollback_failed", error.MessageKey);
        Assert.False(outcome.PreviousRunning);
        Assert.Contains("old service would not start", error.Details);
        AssertOldVersionAndDataBack(journalKept: true);
    }

    [Fact]
    public async Task Fresh_install_failure_leaves_nothing_behind_and_keeps_the_original_error()
    {
        var outcome = new ComponentBootstrapper.StagedReplacementOutcome();

        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => Apply(outcome,
            activate: () => throw new InvalidOperationException("postInstall failed")));

        Assert.Equal("postInstall failed", error.Message);
        Assert.False(outcome.PreviousRunning);
        Assert.False(Directory.Exists(Install));
        AssertNoLeftovers();
    }

    [Fact]
    public async Task Process_death_midway_is_recovered_at_the_next_start_with_the_old_version_and_data_back()
    {
        SeedRunningVersion();
        var swap = ComponentSwap.Begin(Journals, "redis", Install);
        Write(swap.StagingDirectory, "bin/redis-server.exe", "NEW binary");
        Write(swap.StagingDirectory, "data/dump.rdb", "factory empty");
        // Süreç ölür: klasörler değişti, veri taşınırken yarıda kaldı (yol dışarı taşıyor -> Activate patlar, geri alma YOK).
        Assert.Throws<AppException>(() => swap.Activate(["data", "../escape"]));
        Assert.Equal("NEW binary", Read(Install, "bin/redis-server.exe"));

        var results = ComponentSwap.RecoverAll(Journals);

        var result = Assert.Single(results);
        Assert.Equal(ComponentSwap.RecoveryOutcome.RolledBack, result.Outcome);
        Assert.True(result.RuntimeNeedsRepair);
        AssertOldVersionAndDataBack(journalKept: true);
    }

    [Fact]
    public async Task Process_death_while_the_new_version_is_still_being_extracted_leaves_no_staging_folder()
    {
        SeedRunningVersion();
        var swap = ComponentSwap.Begin(Journals, "redis", Install);
        Write(swap.StagingDirectory, "bin/half-extracted.exe", "partial");

        var results = ComponentSwap.RecoverAll(Journals);

        Assert.Equal(ComponentSwap.RecoveryOutcome.RolledBack, Assert.Single(results).Outcome);
        AssertOldVersionAndDataBack();
        await Task.CompletedTask;
    }

    [Fact]
    public async Task Undeletable_old_folder_after_a_good_update_is_reported_and_finished_at_the_next_start()
    {
        SeedRunningVersion();
        var swap = ComponentSwap.Begin(Journals, "redis", Install);
        Write(swap.StagingDirectory, "bin/redis-server.exe", "NEW binary");
        swap.Activate(["data"]);
        using var held = new FileStream(Path.Combine(swap.PreviousDirectory, "bin", "redis-server.exe"), FileMode.Open, FileAccess.Read, FileShare.None);

        var warning = swap.Commit();

        Assert.NotNull(warning);
        Assert.Contains(swap.PreviousDirectory, warning);
        Assert.Equal("customer cache data", Read(Install, "data/dump.rdb"));
        held.Dispose();

        var results = ComponentSwap.RecoverAll(Journals);

        Assert.Equal(ComponentSwap.RecoveryOutcome.Finalized, Assert.Single(results).Outcome);
        Assert.Equal("NEW binary", Read(Install, "bin/redis-server.exe"));
        AssertNoLeftovers();
        await Task.CompletedTask;
    }

    [Fact]
    public void An_unrecovered_journal_blocks_a_new_update_instead_of_being_overwritten()
    {
        SeedRunningVersion();
        ComponentSwap.Begin(Journals, "redis", Install);

        var error = Assert.Throws<AppException>(() => ComponentSwap.Begin(Journals, "redis", Install));

        Assert.Equal("software.update_pending_recovery", error.MessageKey);
    }

    [Theory]
    [InlineData("zip", true)]
    [InlineData("targz", true)]
    [InlineData("phar", true)]
    [InlineData("phpFile", true)]
    [InlineData("msi", false)]
    [InlineData("installer", false)]
    public void Only_archive_types_can_be_staged_so_automatic_updates_of_php_and_nginx_use_the_same_path(string type, bool staged)
        => Assert.Equal(staged, ComponentBootstrapper.UsesStagedReplacement(new() { Id = "x", Type = type }));

    public void Dispose()
    {
        if (Directory.Exists(root)) Directory.Delete(root, recursive: true);
    }
}
