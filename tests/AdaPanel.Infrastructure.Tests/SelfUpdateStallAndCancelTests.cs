using System.Net;
using AdaPanel.Core.Common;
using AdaPanel.Core.Dtos.Update;
using AdaPanel.Core.Interfaces;
using AdaPanel.Infrastructure.Options;
using AdaPanel.Infrastructure.SelfUpdate;
using AdaPanel.Infrastructure.Support;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace AdaPanel.Infrastructure.Tests;

/// <summary>Madde 69: takilan indirme zaman asimina ugrar, iptal edilebilir; eski paketler yalniz panelin adayi ise ve kullanimda degilse silinir.</summary>
public sealed class SelfUpdateStallAndCancelTests : IDisposable
{
    private readonly string root = Path.Combine(Path.GetTempPath(), "adapanel-stall-" + Guid.NewGuid().ToString("N"));

    public SelfUpdateStallAndCancelTests() => Directory.CreateDirectory(root);

    public void Dispose()
    {
        try { Directory.Delete(root, recursive: true); } catch { }
    }

    // Ilk parcayi verir, sonra HIC veri gelmeden bekler (yarida donan baglanti).
    private sealed class StalledHandler : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var content = new StreamContent(new StallingStream());
            content.Headers.ContentLength = 1_000_000;
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = content });
        }
    }

    private sealed class StallingStream : Stream
    {
        private bool first = true;
        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            if (first) { first = false; buffer.Span[0] = 1; return 1; }
            await Task.Delay(Timeout.Infinite, cancellationToken);
            return 0;
        }
    }

    [Fact]
    public async Task A_stalled_download_times_out_instead_of_waiting_forever()
    {
        using var client = new HttpClient(new StalledHandler()) { Timeout = Timeout.InfiniteTimeSpan };
        var destination = Path.Combine(root, "AdaPanelUpdate-" + Guid.NewGuid().ToString("N") + ".exe");

        var timeout = Task.Delay(TimeSpan.FromSeconds(20));
        var work = SelfUpdateService.DownloadPackageAsync(client, new Uri("https://example.test/p.exe"), destination, null,
            TimeSpan.FromMilliseconds(300), TimeSpan.FromMinutes(5), CancellationToken.None);
        Assert.Same(work, await Task.WhenAny(work, timeout));

        var error = await Assert.ThrowsAsync<AppException>(() => work);
        Assert.Equal("update.download_timeout", error.MessageKey);
    }

    [Fact]
    public async Task Caller_cancellation_stays_a_cancellation_not_a_timeout()
    {
        using var client = new HttpClient(new StalledHandler()) { Timeout = Timeout.InfiniteTimeSpan };
        using var cts = new CancellationTokenSource(TimeSpan.FromMilliseconds(200));
        var destination = Path.Combine(root, "AdaPanelUpdate-" + Guid.NewGuid().ToString("N") + ".exe");
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => SelfUpdateService.DownloadPackageAsync(
            client, new Uri("https://example.test/p.exe"), destination, null, TimeSpan.FromMinutes(5), TimeSpan.FromMinutes(5), cts.Token));
    }

    [Fact]
    public void Sweep_removes_only_old_panel_candidates_and_never_the_protected_or_fresh_or_foreign_files()
    {
        var now = DateTime.UtcNow;
        string Make(string name, TimeSpan age)
        {
            var path = Path.Combine(root, name);
            File.WriteAllBytes(path, [1]);
            File.SetLastWriteTimeUtc(path, now - age);
            return path;
        }
        var orphan = Make("AdaPanelUpdate-" + Guid.NewGuid().ToString("N") + ".exe", TimeSpan.FromHours(5));
        var pending = Make("AdaPanelUpdate-" + Guid.NewGuid().ToString("N") + ".exe", TimeSpan.FromHours(5));
        var downloading = Make("AdaPanelUpdate-" + Guid.NewGuid().ToString("N") + ".exe", TimeSpan.FromMinutes(1));
        var foreign = Make("kullanici-dosyasi.exe", TimeSpan.FromHours(5));
        var lookalike = Make("AdaPanelUpdate-notaguid.exe", TimeSpan.FromHours(5));
        var json = Make("pending-update.json", TimeSpan.FromHours(5));

        var removed = SelfUpdateService.SweepOrphanedPackages(root, [pending], TimeSpan.FromHours(2), now);

        Assert.Equal(1, removed);
        Assert.False(File.Exists(orphan));
        Assert.True(File.Exists(pending));
        Assert.True(File.Exists(downloading));
        Assert.True(File.Exists(foreign));
        Assert.True(File.Exists(lookalike));
        Assert.True(File.Exists(json));
    }

    [Fact]
    public void Sweep_skips_a_file_the_installer_still_holds_without_failing()
    {
        var locked = Path.Combine(root, "AdaPanelUpdate-" + Guid.NewGuid().ToString("N") + ".exe");
        File.WriteAllBytes(locked, [1]);
        File.SetLastWriteTimeUtc(locked, DateTime.UtcNow - TimeSpan.FromHours(5));
        using var held = new FileStream(locked, FileMode.Open, FileAccess.Read, FileShare.Read);

        var removed = SelfUpdateService.SweepOrphanedPackages(root, [], TimeSpan.FromHours(2), DateTime.UtcNow);

        Assert.Equal(0, removed);
        Assert.True(File.Exists(locked));
    }

    private sealed class BlockingUpdateService : ISelfUpdateService
    {
        public TaskCompletionSource Entered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public async Task<UpdateStatusDto> ApplyUpdateAsync(ApplyUpdateRequest request, Func<UpdateDownloadProgress, Task>? report, CancellationToken cancellationToken = default)
        {
            Entered.TrySetResult();
            await Task.Delay(Timeout.Infinite, cancellationToken);
            return new UpdateStatusDto();
        }
        public Task<UpdateStatusDto> ApplyUpdateAsync(ApplyUpdateRequest request, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<UpdateStatusDto> CheckForUpdateAsync(bool forceRefresh = false, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<UpdateStatusDto> InstallPreparedUpdateAsync(CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<UpdateStatusDto> InstallPreparedUpdateAsync(InstallUpdateRequest request, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<UpdateStatusDto> SetGithubRepoAsync(string repo, CancellationToken cancellationToken = default) => throw new NotSupportedException();
    }

    [Fact]
    public async Task Cancelling_a_running_download_ends_it_as_cancelled_and_is_a_noop_when_nothing_runs()
    {
        var store = new JsonFileStore(Microsoft.Extensions.Options.Options.Create(new PanelRuntimeOptions { DataRoot = root }));
        var fake = new BlockingUpdateService();
        var services = new ServiceCollection();
        services.AddScoped<ISelfUpdateService>(_ => fake);
        var coordinator = new UpdateDownloadCoordinator(store, services.BuildServiceProvider().GetRequiredService<IServiceScopeFactory>(),
            NullLogger<UpdateDownloadCoordinator>.Instance);

        var idle = await coordinator.CancelDownloadAsync(CancellationToken.None);
        Assert.False(idle.Cancelled);

        await coordinator.StartDownloadAsync(new ApplyUpdateRequest(), CancellationToken.None);
        await fake.Entered.Task.WaitAsync(TimeSpan.FromSeconds(10));

        var result = await coordinator.CancelDownloadAsync(CancellationToken.None);

        Assert.True(result.Cancelled);
        Assert.Equal(UpdateDownloadDto.Failed, result.Download.State);
        Assert.Equal("update.download_cancelled", result.Download.ErrorKey);
    }
}
