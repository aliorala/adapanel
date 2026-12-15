using System.IO.Compression;
using System.Text;
using AdaPanel.Core.Common;
using AdaPanel.Core.Dtos.Backup;
using AdaPanel.Infrastructure.Backup;
using AdaPanel.Infrastructure.Support;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace AdaPanel.Infrastructure.Tests;

/// <summary>
/// Denetim 1. tur (maddeler 1, 2, 3, 5, 8): gozat onbellegi sizintisi, kapanis/acilis temizligi, birlesik gorunumun
/// dokum/posta kurali, tam geri yuklemede dosya&lt;-&gt;klasor degisimi, indirme kapilari ve budamada onbellek dusurme.
/// </summary>
[Collection("adabk-remote-temp")]
public sealed class BackupChainAuditFixTests
{
    private static string[] RemoteTemp() => Directory.GetFiles(Path.GetTempPath(), "adabk-remote-*");

    // ---- 1: suresi dolan kaydin ACIK kopyasi diskte kalmasin ----
    [Fact]
    public async Task AnExpiredCachedCopyDroppedDuringALookupIsDeletedFromDisk()
    {
        using var alan = new BulutAlani();
        var ftp = new SahteFtp();
        var (servis, kayit, _) = await BackupChainBrowseTests.SadeceUzakKayitAsync(alan, ftp);
        try
        {
            await servis.GetEntriesAsync(kayit.Id, null, alan.Iptal);
            Assert.Single(RemoteTemp());

            BackupService.SetRemoteBrowseLimitsForTests(TimeSpan.Zero, TimeSpan.Zero);   // kayit suresi doldu
            await servis.GetEntriesAsync(kayit.Id, null, alan.Iptal);                   // arama dolan kaydi listeden dusurur

            Assert.Single(RemoteTemp());                                               // eski kopya DISKTE KALMADI (yalniz yenisi)
        }
        finally
        {
            BackupService.SetRemoteBrowseLimitsForTests(TimeSpan.Zero, TimeSpan.Zero);
            BackupService.SweepRemoteBrowseCache();
            BackupService.SetRemoteBrowseLimitsForTests(TimeSpan.FromMinutes(5), TimeSpan.FromMinutes(20));
        }
    }

    // ---- 2: kapanista onbellek bosalir; acilista onceki surecin artiklari yas beklemeden silinir ----
    [Fact]
    public async Task StoppingTheHostedServiceClearsTheBrowseCache()
    {
        using var alan = new BulutAlani();
        var ftp = new SahteFtp();
        BackupService.ShutdownRemoteBrowseCache();
        var (servis, kayit, _) = await BackupChainBrowseTests.SadeceUzakKayitAsync(alan, ftp);
        await servis.GetEntriesAsync(kayit.Id, null, alan.Iptal);
        Assert.Equal(1, BackupService.RemoteBrowseCachedCount);

        var worker = new BackupTestRestoreCleanupWorker(null!, NullLogger<BackupTestRestoreCleanupWorker>.Instance);
        await worker.StopAsync(CancellationToken.None);

        Assert.Equal(0, BackupService.RemoteBrowseCachedCount);
        Assert.Empty(RemoteTemp());
    }

    [Fact]
    public void StartupSweepRemovesLeftoversFromBeforeThisProcessWithoutWaitingForAnAgeThreshold()
    {
        var klasor = Path.Combine(Path.GetTempPath(), "adabk-sweep-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(klasor);
        try
        {
            var start = System.Diagnostics.Process.GetCurrentProcess().StartTime.ToUniversalTime();
            string Yaz(string ad, DateTime yazilma)
            {
                var yol = Path.Combine(klasor, ad);
                File.WriteAllText(yol, "x");
                File.SetLastWriteTimeUtc(yol, yazilma);
                return yol;
            }

            var eski = Yaz("adabk-remote-" + new string('a', 32) + ".dl", start.AddMinutes(-1));       // onceki surecten, 1 dk once
            var eskiAcik = Yaz("adabk-open-" + new string('b', 32) + ".tmp", start.AddSeconds(-5));      // 10 dk esigi DOLMAMIS ama onceki surec
            var yeni = Yaz("adabk-remote-" + new string('c', 32) + ".dl", DateTime.UtcNow);              // bu surecin dosyasi
            var baskasi = Yaz("kullanici-notu.txt", start.AddDays(-3));                                  // panelin adi degil

            var silinen = SecureTempFile.SweepBeforeProcessStart(klasor);

            Assert.Equal(2, silinen);
            Assert.False(File.Exists(eski));
            Assert.False(File.Exists(eskiAcik));
            Assert.True(File.Exists(yeni));
            Assert.True(File.Exists(baskasi));
        }
        finally { Directory.Delete(klasor, true); }
    }

    // ---- 3: birlesik gorunum yalniz dosya onekleri birlestirir ----
    [Fact]
    public void TheMergedViewTakesDumpsAndMailOnlyFromTheLastLinkAndMergesOnlyFilePrefixes()
    {
        using var ilk = Zip(("files/a.txt", "A"), ("databases/eski.sql", "d"), ("mail/x.json", "{}"), ("sites/s/files/p.txt", "P"), ("sites/s/config/c.json", "{}"));
        using var son = Zip(("files/b.txt", "B"), ("databases/yeni.sql", "d2"), ("deleted.json", "[]"));

        var adlar = BackupService.MergeChainEntries([ilk, son], CancellationToken.None)
            .Select(entry => entry.FullName).OrderBy(ad => ad, StringComparer.Ordinal).ToArray();

        Assert.Equal(["databases/yeni.sql", "deleted.json", "files/a.txt", "files/b.txt", "sites/s/files/p.txt"], adlar);
    }

    [Fact]
    public void RestoreAndViewShareOneMergeRule()
    {
        Assert.True(BackupService.IsChainMergedPath(BackupService.ChainMergedFilesPrefix + "x"));
        Assert.True(BackupService.IsChainMergedPath(BackupService.SiteChainFilesPrefix("shop.example.com") + "x"));
        Assert.False(BackupService.IsChainMergedPath("sites/shop.example.com/config/x"));
        Assert.False(BackupService.IsChainMergedPath("filesx/a"));
        Assert.False(BackupService.IsChainMergedPath("databases/a.sql"));
    }

    private static ZipArchive Zip(params (string Ad, string Icerik)[] girdiler)
    {
        var akis = new MemoryStream();
        using (var yazici = new ZipArchive(akis, ZipArchiveMode.Create, leaveOpen: true))
            foreach (var (ad, icerik) in girdiler)
            {
                using var yaz = new StreamWriter(yazici.CreateEntry(ad).Open(), new UTF8Encoding(false));
                yaz.Write(icerik);
            }

        akis.Position = 0;
        return new ZipArchive(akis, ZipArchiveMode.Read);
    }

    // ---- 5: tam geri yuklemede ayni yolun dosya<->klasor degisimi ----
    [Fact]
    public async Task AFullRestoreOfAChainWhereAFileBecameAFolderAndAFolderBecameAFileSucceedsWithoutErrors()
    {
        using var alan = new BulutAlani();
        var servis = alan.ServisKur(new SahteBulut());
        File.WriteAllText(Path.Combine(alan.SiteKoku, "swap"), "ESKI-DOSYA");
        Directory.CreateDirectory(Path.Combine(alan.SiteKoku, "up"));
        File.WriteAllText(Path.Combine(alan.SiteKoku, "up", "old.txt"), "ESKI-ICERIK");
        var istek = new BackupSiteRequest
        {
            SiteName = BulutAlani.Site, IncludeFiles = true, IncludeConfig = false, IncludeMail = false,
            Incremental = true, FullBackupEveryDays = 365, TargetType = "local"
        };
        await servis.BackupSiteAsync(istek, alan.Iptal);

        File.Delete(Path.Combine(alan.SiteKoku, "swap"));
        Directory.CreateDirectory(Path.Combine(alan.SiteKoku, "swap"));
        File.WriteAllText(Path.Combine(alan.SiteKoku, "swap", "inner.txt"), "YENI-KLASOR");
        Directory.Delete(Path.Combine(alan.SiteKoku, "up"), true);
        File.WriteAllText(Path.Combine(alan.SiteKoku, "up"), "YENI-DOSYA");
        var artimli = await servis.BackupSiteAsync(istek, alan.Iptal);
        Assert.Equal("incremental", artimli.BackupMode);

        var sonuc = await servis.RestoreAsync(new RestoreBackupRequest { BackupId = artimli.Id }, alan.Iptal);

        Assert.Equal("restored", sonuc.Status);
        Assert.Empty(sonuc.Warnings);
        Assert.Equal("YENI-KLASOR", File.ReadAllText(Path.Combine(alan.SiteKoku, "swap", "inner.txt")));
        Assert.Equal("YENI-DOSYA", File.ReadAllText(Path.Combine(alan.SiteKoku, "up")));
    }

    // ---- 8: indirme kapilari + budamada onbellek ----
    [Fact]
    public async Task ASlowDownloadOfOneBackupDoesNotBlockAnotherAndTooManyWaitersGetABusyAnswer()
    {
        using var alan = new BulutAlani();
        var ftp = new SahteFtp();
        var (servis, a, bayt) = await BackupChainBrowseTests.SadeceUzakKayitAsync(alan, ftp);
        BackupService.ShutdownRemoteBrowseCache();
        var (b, ikinciBayt) = await IkinciUzakKayitAsync(alan, servis, a);
        using var yavas = new ManualResetEventSlim(false);
        var baslayan = new TaskCompletionSource();
        ftp.IndirmeIcerigi = uri =>
        {
            if (uri.ToString().Contains("ikinci", StringComparison.Ordinal)) return ikinciBayt;
            baslayan.TrySetResult();
            yavas.Wait(TimeSpan.FromSeconds(20));
            return bayt;
        };
        try
        {
            BackupService.SetRemoteBrowseDownloadLimitsForTests(2, TimeSpan.FromMilliseconds(300), TimeSpan.FromSeconds(5));
            var bekleyen = Task.Run(() => servis.GetEntriesAsync(a.Id, null, alan.Iptal));
            await baslayan.Task.WaitAsync(TimeSpan.FromSeconds(10));

            // Baska yedek, A'nin yavas indirmesi surerken HEMEN acilir (eskiden tek kilit herkesi bekletirdi).
            var liste = await servis.GetEntriesAsync(b.Id, null, alan.Iptal).WaitAsync(TimeSpan.FromSeconds(10));
            Assert.NotEmpty(liste.Entries);

            // Ayni yedegin ikinci istegi A'yi bekler; sure kisa oldugundan "mesgul" cevabi alir (sonsuz beklemez).
            BackupService.SetRemoteBrowseDownloadLimitsForTests(2, TimeSpan.FromMilliseconds(300), TimeSpan.FromMilliseconds(300));
            var hata = await Assert.ThrowsAsync<AppException>(() => servis.GetEntriesAsync(a.Id, null, alan.Iptal));
            Assert.Equal("backup.remote_browse_busy", hata.MessageKey);

            yavas.Set();
            await bekleyen.WaitAsync(TimeSpan.FromSeconds(10));
        }
        finally
        {
            yavas.Set();
            BackupService.SetRemoteBrowseDownloadLimitsForTests(2, TimeSpan.FromSeconds(30), TimeSpan.FromMinutes(10));
            BackupService.ShutdownRemoteBrowseCache();
        }
    }

    private static async Task<(BackupRecordDto Kayit, byte[] Bayt)> IkinciUzakKayitAsync(BulutAlani alan, BackupService servis, BackupRecordDto birinci)
    {
        File.WriteAllText(Path.Combine(alan.SiteKoku, "a.txt"), "A2");
        var ikinci = await servis.BackupSiteAsync(new BackupSiteRequest
        {
            SiteName = BulutAlani.Site, IncludeFiles = true, IncludeConfig = false, TargetType = "local"
        }, alan.Iptal);
        var tum = (await servis.GetBackupsAsync(alan.Iptal)).ToList();
        var saklanan = tum.Single(item => item.Id == ikinci.Id);
        saklanan.TargetType = "ftp";
        saklanan.RemoteUri = BackupChainBrowseTests.FtpUrl + "/2026-12-15/sites/shop/ikinci.zip";
        saklanan.RemoteState = BackupPresence.Present;
        saklanan.RemoteMissing = false;
        var yeniBayt = await File.ReadAllBytesAsync(saklanan.Path, alan.Iptal);
        File.Delete(saklanan.Path);
        await alan.KayitlariYazAsync(tum.ToArray());
        return (saklanan, yeniBayt);
    }

    [Fact]
    public async Task PruningARecordDropsItsBrowseCopy()
    {
        using var alan = new BulutAlani();
        var ftp = new SahteFtp();
        BackupService.ShutdownRemoteBrowseCache();
        var (servis, eski, _) = await BackupChainBrowseTests.SadeceUzakKayitAsync(alan, ftp);
        await servis.GetEntriesAsync(eski.Id, null, alan.Iptal);
        Assert.Equal(1, BackupService.RemoteBrowseCachedCount);

        File.WriteAllText(Path.Combine(alan.SiteKoku, "a.txt"), "A2");
        var yeni = await servis.BackupSiteAsync(new BackupSiteRequest
        {
            SiteName = BulutAlani.Site, IncludeFiles = true, IncludeConfig = false, TargetType = "local"
        }, alan.Iptal);
        var tum = (await servis.GetBackupsAsync(alan.Iptal)).ToList();
        var eskiKayit = tum.Single(item => item.Id == eski.Id);
        eskiKayit.CreatedAtUtc = DateTime.UtcNow.AddDays(-30);
        var yeniKayit = tum.Single(item => item.Id == yeni.Id);
        yeniKayit.TargetType = "ftp";
        yeniKayit.RemoteUri = BackupChainBrowseTests.FtpUrl + "/2026-12-15/sites/shop/yeni.zip";
        yeniKayit.RemoteState = BackupPresence.Present;
        yeniKayit.RemoteMissing = false;
        await alan.KayitlariYazAsync(tum.ToArray());
        ftp.ListeYaniti = new(true, [], 226, "226 Directory send OK.");

        var sonuc = await servis.PruneAsync(7, new BackupPruneRemoteOptions { RemoteUrl = BackupChainBrowseTests.FtpUrl, UserName = "kullanici", Password = "ftp-parolasi" }, alan.Iptal);

        Assert.True(sonuc.Removed >= 1, string.Join("; ", sonuc.Failures.Concat(sonuc.RetentionNotes)));
        Assert.Equal(0, BackupService.RemoteBrowseCachedCount);
        Assert.Empty(RemoteTemp());
    }
}
