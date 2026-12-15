using System.IO.Compression;
using AdaPanel.Core.Common;
using AdaPanel.Core.Dtos.Backup;
using AdaPanel.Infrastructure.Backup;
using Xunit;

namespace AdaPanel.Infrastructure.Tests;

/// <summary>
/// Madde 25 (artimli zincirde gozatma + secerek geri yukleme/indirme tek halkayi goruyordu) ve
/// Y1 (yalniz uzak kopyasi olan yedekte Gozat / Test geri yukleme uzak kopyayi kullanmiyordu).
/// DURUSTLUK NOTU: FTP SAHTEDIR; gercek sunucuda indirmenin calistigi bu testlerden cikarilamaz.
/// Ayni gecici klasoru (adabk-remote-*) olcen BackupRemoteRestoreTests ile ayni koleksiyondadir.
/// </summary>
[Collection("adabk-remote-temp")]
public sealed class BackupChainBrowseTests
{
    internal const string FtpUrl = "ftp://ftp.example.test/backups";

    private static BackupSiteRequest Istek() => new()
    {
        SiteName = BulutAlani.Site, IncludeFiles = true, IncludeConfig = false, IncludeMail = false,
        Incremental = true, FullBackupEveryDays = 365, TargetType = "local"
    };

    private static async Task<(BackupRecordDto Tam, BackupRecordDto Artimli)> ZincirKurAsync(BulutAlani alan, BackupService servis)
    {
        File.WriteAllText(Path.Combine(alan.SiteKoku, "a.txt"), "A1");
        File.WriteAllText(Path.Combine(alan.SiteKoku, "b.txt"), "B1");
        File.WriteAllText(Path.Combine(alan.SiteKoku, "c.txt"), "C1");
        var tam = await servis.BackupSiteAsync(Istek(), alan.Iptal);
        File.WriteAllText(Path.Combine(alan.SiteKoku, "b.txt"), "B2-daha-uzun");
        File.Delete(Path.Combine(alan.SiteKoku, "c.txt"));
        File.WriteAllText(Path.Combine(alan.SiteKoku, "d.txt"), "D1");
        var artimli = await servis.BackupSiteAsync(Istek(), alan.Iptal);
        Assert.Equal("incremental", artimli.BackupMode);
        return (tam, artimli);
    }

    [Fact]
    public async Task BrowsingAnIncrementalLinkShowsTheWholeChainWithDeletionsApplied()
    {
        using var alan = new BulutAlani();
        var servis = alan.ServisKur(new SahteBulut());
        var (_, artimli) = await ZincirKurAsync(alan, servis);

        var liste = await servis.GetEntriesAsync(artimli.Id, "files/", alan.Iptal);

        var adlar = liste.Entries.Select(entry => entry.Name).OrderBy(ad => ad, StringComparer.Ordinal).ToArray();
        Assert.Equal(["a.txt", "b.txt", "d.txt", "index.php"], adlar);   // c.txt silinmisti
    }

    [Fact]
    public async Task SelectedRestoreAndDownloadTakeEachFileFromTheLinkThatHoldsIt()
    {
        using var alan = new BulutAlani();
        var servis = alan.ServisKur(new SahteBulut());
        var (_, artimli) = await ZincirKurAsync(alan, servis);

        var sonuc = await servis.RestoreItemsAsync(new RestoreBackupItemsRequest
        {
            BackupId = artimli.Id, Items = ["files/a.txt", "files/b.txt"]
        }, alan.Iptal);
        Assert.Equal(2, sonuc.RestoredCount);
        Assert.Equal("A1", File.ReadAllText(Path.Combine(sonuc.TargetRoot, "files", "a.txt")));          // tam yedekten
        Assert.Equal("B2-daha-uzun", File.ReadAllText(Path.Combine(sonuc.TargetRoot, "files", "b.txt"))); // artimli halkadan

        using var indirme = await servis.DownloadItemsAsync(new DownloadBackupItemsRequest
        {
            BackupId = artimli.Id, Items = ["files/a.txt", "files/b.txt"]
        }, (_, _) => Task.CompletedTask, alan.Iptal);
        using var zip = new ZipArchive(indirme.Content, ZipArchiveMode.Read);
        Assert.Equal("A1", new StreamReader(zip.GetEntry("files/a.txt")!.Open()).ReadToEnd());
        Assert.Equal("B2-daha-uzun", new StreamReader(zip.GetEntry("files/b.txt")!.Open()).ReadToEnd());

        // Artimli halkada silinmis dosya secilemez: "bulunamadi", eski halkadan geri gelmez.
        var hata = await Assert.ThrowsAsync<AppException>(() => servis.RestoreItemsAsync(new RestoreBackupItemsRequest
        {
            BackupId = artimli.Id, Items = ["files/c.txt"]
        }, alan.Iptal));
        Assert.Equal("backup.items_not_found", hata.MessageKey);
    }

    internal static async Task<(BackupService Servis, BackupRecordDto Kayit, byte[] Bayt)> SadeceUzakKayitAsync(
        BulutAlani alan, SahteFtp ftp)
    {
        await alan.UzakHedefiYazAsync("ftp", FtpUrl, "kullanici", SahteKoruyucu.Onek + "ftp-parolasi");
        var servis = alan.ServisKur(new SahteBulut(), ftp: ftp);
        File.WriteAllText(Path.Combine(alan.SiteKoku, "a.txt"), "A1");
        var kayit = await servis.BackupSiteAsync(new BackupSiteRequest
        {
            SiteName = BulutAlani.Site, IncludeFiles = true, IncludeConfig = false, TargetType = "local"
        }, alan.Iptal);
        var bayt = await File.ReadAllBytesAsync(kayit.Path, alan.Iptal);
        var saklanan = (await servis.GetBackupsAsync(alan.Iptal)).Single(item => item.Id == kayit.Id);
        File.Delete(saklanan.Path);
        saklanan.TargetType = "ftp";
        saklanan.RemoteUri = FtpUrl + "/2026-12-15/sites/shop/yedek.zip";
        saklanan.RemoteState = BackupPresence.Present;
        saklanan.RemoteMissing = false;
        await alan.KayitlariYazAsync(saklanan);
        ftp.IndirmeIcerigi = _ => bayt;
        return (servis, saklanan, bayt);
    }

    internal static int Indirme(SahteFtp ftp) => ftp.Komutlar.Count(komut => komut.StartsWith("RETR", StringComparison.Ordinal));

    [Fact]
    public async Task BrowsingARemoteOnlyBackupDownloadsOnceAndTheTemporaryCopyExpires()
    {
        using var alan = new BulutAlani();
        var ftp = new SahteFtp();
        var (servis, kayit, _) = await SadeceUzakKayitAsync(alan, ftp);
        try
        {
            var kok = await servis.GetEntriesAsync(kayit.Id, null, alan.Iptal);
            Assert.Contains(kok.Entries, entry => entry.Name == "files" && entry.IsDirectory);
            var altKlasor = await servis.GetEntriesAsync(kayit.Id, "files/", alan.Iptal);
            Assert.Contains(altKlasor.Entries, entry => entry.Name == "a.txt");

            Assert.Equal(1, Indirme(ftp));                                   // klasor tiklamasi yeniden indirmez
            Assert.Equal(1, BackupService.RemoteBrowseCachedCount);
            Assert.NotEmpty(Directory.GetFiles(Path.GetTempPath(), "adabk-remote-*"));

            BackupService.SetRemoteBrowseLimitsForTests(TimeSpan.Zero, TimeSpan.Zero);   // omur doldu
            BackupService.SweepRemoteBrowseCache();
            Assert.Equal(0, BackupService.RemoteBrowseCachedCount);
            Assert.Empty(Directory.GetFiles(Path.GetTempPath(), "adabk-remote-*"));

            await servis.GetEntriesAsync(kayit.Id, null, alan.Iptal);
            Assert.Equal(2, Indirme(ftp));                                   // sure dolunca yeniden iner
        }
        finally
        {
            BackupService.SetRemoteBrowseLimitsForTests(TimeSpan.FromMinutes(5), TimeSpan.FromMinutes(20));
            BackupService.SweepRemoteBrowseCache();
            BackupService.SetRemoteBrowseLimitsForTests(TimeSpan.Zero, TimeSpan.Zero);
            BackupService.SweepRemoteBrowseCache();
            BackupService.SetRemoteBrowseLimitsForTests(TimeSpan.FromMinutes(5), TimeSpan.FromMinutes(20));
        }
    }

    [Fact]
    public async Task DeletingABackupDropsItsTemporaryBrowseCopy()
    {
        using var alan = new BulutAlani();
        var ftp = new SahteFtp();
        var (servis, kayit, _) = await SadeceUzakKayitAsync(alan, ftp);
        await servis.GetEntriesAsync(kayit.Id, null, alan.Iptal);
        Assert.Equal(1, BackupService.RemoteBrowseCachedCount);

        await servis.DeleteBackupAsync(kayit.Id, alan.Iptal);

        Assert.Equal(0, BackupService.RemoteBrowseCachedCount);
        Assert.Empty(Directory.GetFiles(Path.GetTempPath(), "adabk-remote-*"));
    }

    [Fact]
    public async Task ABrowseOverTheRemoteSizeLimitSaysTheSizeAndDownloadsNothing()
    {
        using var alan = new BulutAlani();
        var ftp = new SahteFtp();
        var (servis, kayit, _) = await SadeceUzakKayitAsync(alan, ftp);
        var buyuk = (await servis.GetBackupsAsync(alan.Iptal)).Single(item => item.Id == kayit.Id);
        buyuk.Size = BackupService.RemoteBrowseMaxBytes + 1;
        await alan.KayitlariYazAsync(buyuk);

        var hata = await Assert.ThrowsAsync<AppException>(() => servis.GetEntriesAsync(kayit.Id, null, alan.Iptal));

        Assert.Equal("backup.remote_browse_too_large", hata.MessageKey);
        Assert.Contains($"size_bytes={BackupService.RemoteBrowseMaxBytes + 1}", hata.Details, StringComparison.Ordinal);
        Assert.Equal(0, Indirme(ftp));
    }

    [Fact]
    public async Task ARemoteOnlyBackupWithoutAUsableRemoteStillSaysFileMissing()
    {
        using var alan = new BulutAlani();
        var ftp = new SahteFtp();
        var (servis, kayit, _) = await SadeceUzakKayitAsync(alan, ftp);
        var yok = (await servis.GetBackupsAsync(alan.Iptal)).Single(item => item.Id == kayit.Id);
        yok.RemoteUri = string.Empty;
        await alan.KayitlariYazAsync(yok);

        var hata = await Assert.ThrowsAsync<AppException>(() => servis.GetEntriesAsync(kayit.Id, null, alan.Iptal));
        Assert.Equal("backup.file_missing", hata.MessageKey);
        var test = await servis.TestRestoreAsync(kayit.Id, null, alan.Iptal);
        Assert.Equal("not_tested", test.Outcome);
    }

    [Fact]
    public async Task TestRestoreOfARemoteOnlyBackupDownloadsVerifiesAndCleansUp()
    {
        using var alan = new BulutAlani();
        var ftp = new SahteFtp();
        var (servis, kayit, _) = await SadeceUzakKayitAsync(alan, ftp);

        var sonuc = await servis.TestRestoreAsync(kayit.Id, null, alan.Iptal);

        Assert.Equal("passed", sonuc.Outcome);
        Assert.True(sonuc.CleanedUp);
        Assert.False(sonuc.LiveDataTouched);
        Assert.Equal(1, Indirme(ftp));
        Assert.Empty(Directory.GetFiles(Path.GetTempPath(), "adabk-remote-*"));
    }

    [Fact]
    public async Task TestRestoreOfACorruptRemoteDownloadFailsTheHashCheckAndLeavesNoTemporaryFile()
    {
        using var alan = new BulutAlani();
        var ftp = new SahteFtp();
        var (servis, kayit, bayt) = await SadeceUzakKayitAsync(alan, ftp);
        var bozuk = (byte[])bayt.Clone();
        bozuk[bozuk.Length / 2] ^= 0xFF;
        ftp.IndirmeIcerigi = _ => bozuk;

        var hata = await Assert.ThrowsAsync<AppException>(() => servis.TestRestoreAsync(kayit.Id, null, alan.Iptal));

        Assert.Equal("backup.integrity_mismatch", hata.MessageKey);
        Assert.Empty(Directory.GetFiles(Path.GetTempPath(), "adabk-remote-*"));
    }
}
