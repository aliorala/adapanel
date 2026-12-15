using AdaPanel.Core.Common;
using AdaPanel.Core.Dtos.Backup;
using AdaPanel.Infrastructure.Backup;
using Xunit;

namespace AdaPanel.Infrastructure.Tests;

/// <summary>
/// H1 madde 7: yerel dosya yoksa yedek uzak kopyadan GEÇİCİ adla indirilir, özeti kayıtla
/// karşılaştırılır ve ancak sonra normal geri yükleme yoluna girer. Doğrulanamayan ya da yarım inen
/// kopya canlı dosyalara ASLA dokunmaz. Canlı hedef FTP olduğu için ana yol FTP'dir.
/// <para>
/// DÜRÜSTLÜK NOTU: FTP sunucusu SAHTEDİR (komut katmanı); gerçek sunucuda indirmenin çalıştığı bu
/// testlerden çıkarılamaz.
/// </para>
/// </summary>
[Collection("adabk-remote-temp")]
public sealed class BackupRemoteRestoreTests
{
    private const string FtpUrl = "ftp://ftp.example.test/backups";

    private static async Task<(BackupService Servis, BackupRecordDto Kayit, byte[] Bayt)> UzakliKayitAsync(
        BulutAlani alan, SahteFtp ftp, string hedefTuru = "ftp", string uzakAdres = FtpUrl + "/2026-12-15/sites/shop/yedek.zip")
    {
        var servis = alan.ServisKur(new SahteBulut(), ftp: ftp);
        var kayit = await servis.BackupSiteAsync(new BackupSiteRequest
        {
            SiteName = BulutAlani.Site, IncludeFiles = true, IncludeConfig = false, TargetType = "local"
        }, alan.Iptal);
        var bayt = await File.ReadAllBytesAsync(kayit.Path, alan.Iptal);
        var kayitlar = await servis.GetBackupsAsync(alan.Iptal);
        var saklanan = kayitlar.Single(item => item.Id == kayit.Id);
        File.Delete(saklanan.Path);                       // yerel kopya YOK
        saklanan.TargetType = hedefTuru;
        saklanan.RemoteUri = uzakAdres;
        saklanan.RemoteState = BackupPresence.Present;
        saklanan.RemoteMissing = false;
        await alan.KayitlariYazAsync(saklanan);
        await File.WriteAllTextAsync(Path.Combine(alan.SiteKoku, "index.php"), "CANLI-ESKI-ICERIK", alan.Iptal);
        return (servis, saklanan, bayt);
    }

    [Fact]
    public async Task Missing_local_file_is_downloaded_over_ftp_verified_and_restored()
    {
        using var alan = new BulutAlani();
        await alan.UzakHedefiYazAsync("ftp", FtpUrl, "kullanici", SahteKoruyucu.Onek + "ftp-parolasi");
        var ftp = new SahteFtp();
        var (servis, kayit, bayt) = await UzakliKayitAsync(alan, ftp);
        ftp.IndirmeIcerigi = _ => bayt;

        var sonuc = await servis.RestoreAsync(new RestoreBackupRequest { BackupId = kayit.Id }, alan.Iptal);

        Assert.Equal("restored", sonuc.Status);
        Assert.Contains(ftp.Komutlar, komut => komut.StartsWith("RETR ftp://ftp.example.test/backups/", StringComparison.Ordinal));
        Assert.Equal("MUSTERI ICERIGI", await File.ReadAllTextAsync(Path.Combine(alan.SiteKoku, "index.php"), alan.Iptal));
        Assert.Empty(Directory.GetFiles(Path.GetTempPath(), "adabk-remote-*"));
    }

    [Fact]
    public async Task Corrupt_download_fails_the_hash_check_and_live_files_are_never_touched()
    {
        using var alan = new BulutAlani();
        await alan.UzakHedefiYazAsync("ftp", FtpUrl, "kullanici", SahteKoruyucu.Onek + "ftp-parolasi");
        var ftp = new SahteFtp();
        var (servis, kayit, bayt) = await UzakliKayitAsync(alan, ftp);
        var bozuk = (byte[])bayt.Clone();
        bozuk[bozuk.Length / 2] ^= 0xFF;
        ftp.IndirmeIcerigi = _ => bozuk;

        var hata = await Assert.ThrowsAsync<AppException>(() => servis.RestoreAsync(new RestoreBackupRequest { BackupId = kayit.Id }, alan.Iptal));

        Assert.Equal("backup.integrity_mismatch", hata.MessageKey);
        Assert.Equal("CANLI-ESKI-ICERIK", await File.ReadAllTextAsync(Path.Combine(alan.SiteKoku, "index.php"), alan.Iptal));
        Assert.False(Directory.Exists(Path.GetDirectoryName(alan.SiteKoku)! + "x"));
        Assert.Empty(Directory.GetFiles(Path.GetTempPath(), "adabk-remote-*"));
    }

    [Fact]
    public async Task Partial_download_is_rejected_and_live_files_are_never_touched()
    {
        using var alan = new BulutAlani();
        await alan.UzakHedefiYazAsync("ftp", FtpUrl, "kullanici", SahteKoruyucu.Onek + "ftp-parolasi");
        var ftp = new SahteFtp();
        var (servis, kayit, bayt) = await UzakliKayitAsync(alan, ftp);
        ftp.IndirmeIcerigi = _ => bayt;
        ftp.IndirmeKesmeBayti = bayt.Length / 2;

        var hata = await Assert.ThrowsAsync<AppException>(() => servis.RestoreAsync(new RestoreBackupRequest { BackupId = kayit.Id }, alan.Iptal));

        Assert.Equal("backup.remote_download_incomplete", hata.MessageKey);
        Assert.Equal("CANLI-ESKI-ICERIK", await File.ReadAllTextAsync(Path.Combine(alan.SiteKoku, "index.php"), alan.Iptal));
    }

    [Fact]
    public async Task Server_refusal_is_a_clear_error_without_the_password_and_live_files_stay()
    {
        using var alan = new BulutAlani();
        await alan.UzakHedefiYazAsync("ftp", FtpUrl, "kullanici", SahteKoruyucu.Onek + "COK-GIZLI-PAROLA");
        var ftp = new SahteFtp();
        var (servis, kayit, _) = await UzakliKayitAsync(alan, ftp);

        var hata = await Assert.ThrowsAsync<AppException>(() => servis.RestoreAsync(new RestoreBackupRequest { BackupId = kayit.Id }, alan.Iptal));

        Assert.Equal("backup.remote_download_failed", hata.MessageKey);
        Assert.DoesNotContain("COK-GIZLI-PAROLA", hata.Details ?? string.Empty, StringComparison.Ordinal);
        Assert.Equal("CANLI-ESKI-ICERIK", await File.ReadAllTextAsync(Path.Combine(alan.SiteKoku, "index.php"), alan.Iptal));
    }

    [Fact]
    public async Task Current_target_pointing_at_another_server_is_not_used_to_download()
    {
        using var alan = new BulutAlani();
        await alan.UzakHedefiYazAsync("ftp", "ftp://baska-sunucu.example.test/yedek", "kullanici", SahteKoruyucu.Onek + "p");
        var ftp = new SahteFtp { IndirmeIcerigi = _ => [1, 2, 3] };
        var (servis, kayit, _) = await UzakliKayitAsync(alan, ftp);

        var hata = await Assert.ThrowsAsync<AppException>(() => servis.RestoreAsync(new RestoreBackupRequest { BackupId = kayit.Id }, alan.Iptal));

        Assert.Equal("backup.remote_download_target_changed", hata.MessageKey);
        Assert.DoesNotContain(ftp.Komutlar, komut => komut.StartsWith("RETR", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Keyless_signed_s3_target_states_that_download_is_unsupported()
    {
        using var alan = new BulutAlani();
        await alan.UzakHedefiYazAsync("s3", "https://kova.s3.example.test/yedek.zip?X-Amz-Signature=abc", "", SahteKoruyucu.Onek + "p");
        var (servis, kayit, _) = await UzakliKayitAsync(alan, new SahteFtp(), "s3", "https://kova.s3.example.test/yedek.zip");

        var hata = await Assert.ThrowsAsync<AppException>(() => servis.RestoreAsync(new RestoreBackupRequest { BackupId = kayit.Id }, alan.Iptal));

        Assert.Equal("backup.remote_download_unsupported", hata.MessageKey);
        Assert.Equal("CANLI-ESKI-ICERIK", await File.ReadAllTextAsync(Path.Combine(alan.SiteKoku, "index.php"), alan.Iptal));
    }

    [Fact]
    public async Task Without_any_remote_copy_the_old_file_missing_error_remains()
    {
        using var alan = new BulutAlani();
        var (servis, kayit, _) = await UzakliKayitAsync(alan, new SahteFtp());
        kayit.RemoteUri = string.Empty;
        await alan.KayitlariYazAsync(kayit);

        var hata = await Assert.ThrowsAsync<AppException>(() => servis.RestoreAsync(new RestoreBackupRequest { BackupId = kayit.Id }, alan.Iptal));

        Assert.Equal("backup.file_missing", hata.MessageKey);
    }

    [Fact]
    public async Task Webdav_download_uses_basic_auth_and_restores()
    {
        using var alan = new BulutAlani();
        var bulut = new SahteBulut();
        var servis = alan.ServisKur(bulut);
        var kayit = await servis.BackupSiteAsync(new BackupSiteRequest
        {
            SiteName = BulutAlani.Site, IncludeFiles = true, IncludeConfig = false, TargetType = "local"
        }, alan.Iptal);
        var bayt = await File.ReadAllBytesAsync(kayit.Path, alan.Iptal);
        var saklanan = (await servis.GetBackupsAsync(alan.Iptal)).Single();
        File.Delete(saklanan.Path);
        saklanan.TargetType = "webdav";
        saklanan.RemoteUri = "https://dav.example.test/yedekler/yedek.zip";
        saklanan.RemoteState = BackupPresence.Present;
        await alan.KayitlariYazAsync(saklanan);
        await alan.UzakHedefiYazAsync("webdav", "https://dav.example.test/yedekler", "u", SahteKoruyucu.Onek + "dav-parolasi");
        await File.WriteAllTextAsync(Path.Combine(alan.SiteKoku, "index.php"), "CANLI-ESKI-ICERIK", alan.Iptal);
        bulut.YanitBayt("GET", "yedek.zip", bayt);

        var sonuc = await servis.RestoreAsync(new RestoreBackupRequest { BackupId = saklanan.Id }, alan.Iptal);

        Assert.Equal("restored", sonuc.Status);
        var get = Assert.Single(bulut.Istekler, item => item.Method == "GET");
        Assert.StartsWith("Basic ", get.Authorization, StringComparison.Ordinal);
        Assert.Equal("MUSTERI ICERIGI", await File.ReadAllTextAsync(Path.Combine(alan.SiteKoku, "index.php"), alan.Iptal));
    }

    [Fact]
    public async Task Old_ftp_record_with_current_ftps_setting_downloads_over_ftps_never_plain()
    {
        using var alan = new BulutAlani();
        await alan.UzakHedefiYazAsync("ftp", "ftps://ftp.example.test/backups", "kullanici", SahteKoruyucu.Onek + "ftp-parolasi");
        var ftp = new SahteFtp();
        var (servis, kayit, bayt) = await UzakliKayitAsync(alan, ftp, uzakAdres: "ftp://ftp.example.test/backups/2026-12-15/sites/shop/yedek.zip");
        ftp.IndirmeIcerigi = _ => bayt;

        var sonuc = await servis.RestoreAsync(new RestoreBackupRequest { BackupId = kayit.Id }, alan.Iptal);

        Assert.Equal("restored", sonuc.Status);
        Assert.All(ftp.Komutlar.Where(komut => komut.StartsWith("RETR", StringComparison.Ordinal)),
            komut => Assert.StartsWith("RETR ftps://", komut, StringComparison.Ordinal));
    }

    [Theory]
    [InlineData("ftp://ftp.example.test:2121/backups", "ftp://ftp.example.test/backups/2026-12-15/y.zip")]   // port farklı
    [InlineData("ftp://ftp.example.test/backups", "ftps://ftp.example.test/backups/2026-12-15/y.zip")]       // TLS'ten düşüş
    public async Task Different_port_or_tls_downgrade_counts_as_a_changed_target(string simdikiAyar, string kayitAdresi)
    {
        using var alan = new BulutAlani();
        await alan.UzakHedefiYazAsync("ftp", simdikiAyar, "kullanici", SahteKoruyucu.Onek + "p");
        var ftp = new SahteFtp { IndirmeIcerigi = _ => [1, 2, 3] };
        var (servis, kayit, _) = await UzakliKayitAsync(alan, ftp, uzakAdres: kayitAdresi);

        var hata = await Assert.ThrowsAsync<AppException>(() => servis.RestoreAsync(new RestoreBackupRequest { BackupId = kayit.Id }, alan.Iptal));

        Assert.Equal("backup.remote_download_target_changed", hata.MessageKey);
        Assert.DoesNotContain(ftp.Komutlar, komut => komut.StartsWith("RETR", StringComparison.Ordinal));
    }
}
