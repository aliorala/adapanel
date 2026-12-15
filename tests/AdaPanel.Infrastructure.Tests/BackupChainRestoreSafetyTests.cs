using System.IO.Compression;
using System.Text.Json;
using AdaPanel.Core.Common;
using AdaPanel.Core.Dtos.Backup;
using AdaPanel.Core.Dtos.Sites;
using AdaPanel.Core.Interfaces;
using AdaPanel.Infrastructure.Backup;
using AdaPanel.Infrastructure.Options;
using AdaPanel.Infrastructure.Support;
using Xunit;

namespace AdaPanel.Infrastructure.Tests;

/// <summary>
/// H1 madde 6 ve 8: abonelik zincirine sonradan eklenen site geri gelir, zincir içinde silinen gelmez;
/// eski zincirde eksik kalan site adıyla söylenir. Zincirin BÜTÜN halkaları canlı içeriğe dokunmadan
/// ÖNCE doğrulanır; sonradan hata olursa yana alınan canlı içerik geri konur.
/// </summary>
public sealed class BackupChainRestoreSafetyTests
{
    private sealed class Alan : IDisposable
    {
        public string Kok { get; } = Path.Combine(Path.GetTempPath(), $"adapanel-zincir-{Guid.NewGuid():N}");
        public JsonFileStore Depo { get; }
        public Dictionary<string, string> Kokler { get; } = new(StringComparer.OrdinalIgnoreCase);

        public Alan()
        {
            Directory.CreateDirectory(Kok);
            Depo = new JsonFileStore(Microsoft.Extensions.Options.Options.Create(new PanelRuntimeOptions { DataRoot = Kok }));
        }

        public string SiteKoku(string ad, string eskiIcerik = "CANLI-ESKI")
        {
            var yol = Path.Combine(Kok, "wwwroot", ad);
            Directory.CreateDirectory(yol);
            File.WriteAllText(Path.Combine(yol, "eski.txt"), eskiIcerik);
            Kokler[ad] = yol;
            return yol;
        }

        public string Zip(string ad, IDictionary<string, string> girdiler)
        {
            var yol = Path.Combine(Kok, ad + ".zip");
            using var arsiv = ZipFile.Open(yol, ZipArchiveMode.Create);
            foreach (var (girdiAdi, icerik) in girdiler)
            {
                using var yazici = new StreamWriter(arsiv.CreateEntry(girdiAdi).Open());
                yazici.Write(icerik);
            }

            return yol;
        }

        public BackupService Servis(params BackupRecordDto[] kayitlar)
        {
            Depo.WriteAsync("config/backups.json", kayitlar).GetAwaiter().GetResult();
            return new BackupService(new KokluSiteServisi(Kokler), null!, null!, null!, null!, Depo, null!);
        }

        public void Dispose()
        {
            try { Directory.Delete(Kok, true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
        }
    }

    private static string SiteJson(string ad) => JsonSerializer.Serialize(new SiteDto { Name = ad });

    private static BackupRecordDto Halka(string id, string yol, int sira, DateTime? zaman = null) => new()
    {
        Id = id, Name = Path.GetFileName(yol), Type = "subscription", Source = "kullanici-1", SubscriptionUserId = "kullanici-1",
        Path = yol, Format = "zip", CreatedAtUtc = zaman ?? DateTime.UtcNow.AddMinutes(sira), ChainId = "z1",
        ChainIndex = sira, BackupMode = sira == 0 ? "full" : "incremental", BaseBackupId = sira == 0 ? string.Empty : "h" + (sira - 1),
        Status = "created", IntegrityState = BackupIntegrity.Unknown
    };

    [Fact]
    public async Task Site_added_after_the_chain_started_is_restored_and_a_site_deleted_inside_the_chain_is_not()
    {
        using var alan = new Alan();
        var a = alan.SiteKoku("a.test");
        var b = alan.SiteKoku("b.test");
        var gone = alan.SiteKoku("gone.test", "GONE-CANLI");
        var h0 = alan.Zip("h0", new Dictionary<string, string>
        {
            ["sites/a.test/config/site.json"] = SiteJson("a.test"), ["sites/a.test/files/a0.txt"] = "A0",
            ["sites/gone.test/config/site.json"] = SiteJson("gone.test"), ["sites/gone.test/files/g.txt"] = "G0"
        });
        var h1 = alan.Zip("h1", new Dictionary<string, string>
        {
            ["sites/a.test/config/site.json"] = SiteJson("a.test"), ["sites/a.test/files/a1.txt"] = "A1",
            ["sites/b.test/config/site.json"] = SiteJson("b.test"), ["sites/b.test/files/b1.txt"] = "B1-TAM-ICERIK"
        });
        var servis = alan.Servis(Halka("h0", h0, 0), Halka("h1", h1, 1));

        var sonuc = await servis.RestoreAsync(new RestoreBackupRequest { BackupId = "h1" });

        Assert.Equal("B1-TAM-ICERIK", await File.ReadAllTextAsync(Path.Combine(b, "b1.txt")));
        Assert.Equal("A0", await File.ReadAllTextAsync(Path.Combine(a, "a0.txt")));
        Assert.Equal("A1", await File.ReadAllTextAsync(Path.Combine(a, "a1.txt")));
        // Zincir içinde silinen site geri gelmez: canlı içeriği olduğu gibi durur.
        Assert.False(File.Exists(Path.Combine(gone, "g.txt")));
        Assert.Equal("GONE-CANLI", await File.ReadAllTextAsync(Path.Combine(gone, "eski.txt")));
        Assert.Equal("restored", sonuc.Status);
    }

    [Fact]
    public async Task Old_chain_missing_files_of_a_site_are_named_before_restore_and_success_is_not_claimed()
    {
        using var alan = new Alan();
        alan.SiteKoku("b.test");
        var h0 = alan.Zip("h0", new Dictionary<string, string>
        {
            ["sites/a.test/config/site.json"] = SiteJson("a.test"), ["sites/a.test/files/a0.txt"] = "A0"
        });
        var indeks = JsonSerializer.Serialize(new BackupFileIndex
        {
            Complete = true,
            Entries =
            [
                new BackupFileIndexEntry { Path = "sites/b.test/files/yok.txt", Size = 3 },
                new BackupFileIndexEntry { Path = "sites/a.test/files/a0.txt", Size = 2 }
            ]
        });
        var h1 = alan.Zip("h1", new Dictionary<string, string>
        {
            ["sites/a.test/config/site.json"] = SiteJson("a.test"),
            ["sites/b.test/config/site.json"] = SiteJson("b.test"),
            ["index.json"] = indeks
        });
        var servis = alan.Servis(Halka("h0", h0, 0), Halka("h1", h1, 1));

        var sonuc = await servis.RestoreAsync(new RestoreBackupRequest { BackupId = "h1" });

        var uyari = Assert.Single(sonuc.Warnings, w => w.MessageKey == "backup.subscription_site_incomplete");
        Assert.Equal("b.test", uyari.Target);
        Assert.NotEqual("restored", sonuc.Status);
    }

    [Fact]
    public async Task Corrupt_middle_link_is_found_before_any_live_file_is_moved()
    {
        using var alan = new Alan();
        var a = alan.SiteKoku("a.test");
        var h0 = alan.Zip("h0", new Dictionary<string, string>
        { ["sites/a.test/config/site.json"] = SiteJson("a.test"), ["sites/a.test/files/a0.txt"] = "A0" });
        var h1 = Path.Combine(alan.Kok, "h1.zip");
        await File.WriteAllBytesAsync(h1, new byte[512]);   // zip değil: açılamaz
        var h2 = alan.Zip("h2", new Dictionary<string, string>
        { ["sites/a.test/config/site.json"] = SiteJson("a.test"), ["sites/a.test/files/a2.txt"] = "A2" });
        var servis = alan.Servis(Halka("h0", h0, 0), Halka("h1", h1, 1), Halka("h2", h2, 2));

        var hata = await Assert.ThrowsAsync<AppException>(() => servis.RestoreAsync(new RestoreBackupRequest { BackupId = "h2" }));

        Assert.Equal("backup.archive_corrupt", hata.MessageKey);
        Assert.Equal("CANLI-ESKI", await File.ReadAllTextAsync(Path.Combine(a, "eski.txt")));
        Assert.False(File.Exists(Path.Combine(a, "a0.txt")));
        Assert.Empty(Directory.GetDirectories(Path.Combine(alan.Kok, "wwwroot"), "*_*"));   // yana alma klasörü oluşmadı
    }

    [Fact]
    public async Task Failure_after_the_first_site_was_moved_aside_puts_the_live_content_back()
    {
        if (!OperatingSystem.IsWindows()) return;
        using var alan = new Alan();
        var a = alan.SiteKoku("a.test", "A-CANLI");
        var b = alan.SiteKoku("b.test", "B-CANLI");
        var h0 = alan.Zip("h0", new Dictionary<string, string>
        { ["sites/a.test/config/site.json"] = SiteJson("a.test"), ["sites/a.test/files/a0.txt"] = "A0" });
        var h1 = alan.Zip("h1", new Dictionary<string, string>
        {
            ["sites/a.test/config/site.json"] = SiteJson("a.test"),
            ["sites/b.test/config/site.json"] = SiteJson("b.test"), ["sites/b.test/files/b1.txt"] = "B1"
        });
        var servis = alan.Servis(Halka("h0", h0, 0), Halka("h1", h1, 1));

        // b'nin canlı dosyası kilitli: ikinci halkada b yana alınamaz -> a (birinci halkada yana alındı) geri konmalı.
        using var kilit = new FileStream(Path.Combine(b, "eski.txt"), FileMode.Open, FileAccess.Read, FileShare.None);
        await Assert.ThrowsAnyAsync<Exception>(() => servis.RestoreAsync(new RestoreBackupRequest { BackupId = "h1" }));

        Assert.Equal("A-CANLI", await File.ReadAllTextAsync(Path.Combine(a, "eski.txt")));
        Assert.False(File.Exists(Path.Combine(a, "a0.txt")));
        var kayit = (await servis.GetBackupsAsync()).Single(item => item.Id == "h1");
        Assert.Contains(kayit.Warnings, w => w.MessageKey == "backup.restore_rolled_back");
    }

    [Fact]
    public async Task Site_that_was_temporarily_unreadable_at_backup_time_is_named_not_treated_as_deleted()
    {
        using var alan = new Alan();
        alan.SiteKoku("a.test");
        var h0 = alan.Zip("h0", new Dictionary<string, string>
        { ["sites/a.test/config/site.json"] = SiteJson("a.test"), ["sites/a.test/files/a0.txt"] = "A0" });
        var kayit = Halka("h0", h0, 0);
        kayit.Warnings.Add(new BackupRestoreWarningDto { MessageKey = "backup.site_unavailable", Target = "x.test" });
        var servis = alan.Servis(kayit);

        var sonuc = await servis.RestoreAsync(new RestoreBackupRequest { BackupId = "h0" });

        var uyari = Assert.Single(sonuc.Warnings, w => w.MessageKey == "backup.site_unavailable" && w.Detail.Contains("restore=not_restored"));
        Assert.Equal("x.test", uyari.Target);
    }

    private sealed class KokluSiteServisi(Dictionary<string, string> kokler) : IIisSiteService
    {
        public Task<SiteDto> GetSiteAsync(string siteName, CancellationToken cancellationToken = default) =>
            kokler.TryGetValue(siteName, out var kok)
                ? Task.FromResult(new SiteDto { Name = siteName, PhysicalPath = kok, ApplicationRootPath = kok })
                : throw new AppException("sites.site_not_found", 404, 404);

        public Task<IReadOnlyCollection<SiteDto>> GetSitesAsync(CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<SiteDto> CreateSiteAsync(CreateSiteRequest request, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<SiteDto> UpdatePhysicalPathAsync(string siteName, string physicalPath, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task DeleteSiteAsync(string siteName, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<SiteDto> StartSiteAsync(string siteName, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<SiteDto> StopSiteAsync(string siteName, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<SiteDto> AddBindingAsync(string siteName, SiteBindingRequest request, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<SiteDto> RemoveBindingAsync(string siteName, RemoveSiteBindingRequest request, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<IReadOnlyCollection<SiteDto>> ImportExistingSitesAsync(CancellationToken cancellationToken = default) => throw new NotSupportedException();
    }
}
