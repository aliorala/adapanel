using System.IO.Compression;
using AdaPanel.Core.Dtos.Backup;
using AdaPanel.Infrastructure.Backup;
using Xunit;

namespace AdaPanel.Infrastructure.Tests;

/// <summary>
/// H1 madde 5: "Yedekleri doğrula" kayıttaki özeti (SHA) dosyanın şimdiki özetiyle karşılaştırır;
/// özetsiz eski kayıtta arşivi sonuna kadar okur; şifreli ve çözülemeyeni "sağlam" saymaz;
/// bozuk halkaya dayanan zincir halkaları etkilenmiş görünür.
/// </summary>
public sealed class BackupDeepVerificationTests
{
    private const string Password = "dogrulama-parolasi";

    [Fact]
    public async Task HashMismatch_marks_a_structurally_valid_stored_zip_as_corrupt_with_a_warning()
    {
        using var alan = new BulutAlani();
        var kayit = await ZipKayit(alan, "bozuk", withHash: true);
        FlipByteInsideEntryData(kayit.Path);
        await alan.KayitlariYazAsync(kayit);
        var servis = alan.ServisKur(new SahteBulut());

        var sonuc = await servis.VerifyBackupsAsync(alan.Iptal);

        Assert.Equal(1, sonuc.Unsound);
        Assert.Contains(sonuc.Issues, issue => issue.MessageKey == "backup.verify.hash_mismatch" && issue.BackupId == kayit.Id);
        var saklanan = Assert.Single(await servis.GetBackupsAsync(alan.Iptal));
        Assert.Equal(BackupIntegrity.Unsound, saklanan.IntegrityState);
        Assert.Contains(saklanan.Warnings, warning => warning.MessageKey == "backup.integrity_mismatch");
    }

    [Fact]
    public async Task Untouched_stamped_encrypted_backup_passes_but_a_flipped_encrypted_byte_is_corrupt()
    {
        using var alan = new BulutAlani();
        var saglam = await SifreliKayit(alan, "saglam");
        var bozuk = await SifreliKayit(alan, "bozuk");
        var bayt = await File.ReadAllBytesAsync(bozuk.Path, alan.Iptal);
        bayt[^30] ^= 0xFF;
        await File.WriteAllBytesAsync(bozuk.Path, bayt, alan.Iptal);
        await alan.KayitlariYazAsync(saglam, bozuk);

        var sonuc = await alan.ServisKur(new SahteBulut()).VerifyBackupsAsync(alan.Iptal);

        Assert.Equal(1, sonuc.Unsound);
        Assert.Equal(0, sonuc.Unverifiable);
        Assert.Equal(bozuk.Id, Assert.Single(sonuc.Issues, issue => issue.MessageKey == "backup.verify.hash_mismatch").BackupId);
    }

    [Fact]
    public async Task Encrypted_legacy_backup_without_hash_and_without_password_is_unverifiable_never_sound()
    {
        using var alan = new BulutAlani();
        var kayit = await SifreliKayit(alan, "eski");
        kayit.ContentHash = string.Empty;
        kayit.IntegrityState = BackupIntegrity.Unknown;
        await alan.KayitlariYazAsync(kayit);
        var servis = alan.ServisKur(new SahteBulut());

        var sonuc = await servis.VerifyBackupsAsync(alan.Iptal);

        Assert.Equal(1, sonuc.Unverifiable);
        Assert.Equal(0, sonuc.Unsound);
        Assert.Contains(sonuc.Issues, issue => issue.MessageKey == "backup.verify.unverifiable");
        Assert.Equal(BackupIntegrity.Unknown, Assert.Single(await servis.GetBackupsAsync(alan.Iptal)).IntegrityState);
    }

    [Fact]
    public async Task Legacy_plain_zip_without_hash_is_read_to_the_end_and_passes_when_intact()
    {
        using var alan = new BulutAlani();
        var kayit = await ZipKayit(alan, "eski-zip", withHash: false);
        await alan.KayitlariYazAsync(kayit);

        var sonuc = await alan.ServisKur(new SahteBulut()).VerifyBackupsAsync(alan.Iptal);

        Assert.Equal(0, sonuc.Unsound);
        Assert.Equal(0, sonuc.Unverifiable);
        Assert.Empty(sonuc.Issues);
    }

    [Fact]
    public async Task Broken_base_makes_the_dependent_chain_links_look_affected()
    {
        using var alan = new BulutAlani();
        var taban = await ZipKayit(alan, "taban", withHash: true);
        var halka = await ZipKayit(alan, "halka", withHash: true);
        taban.ChainId = halka.ChainId = "zincir";
        halka.ChainIndex = 1;
        halka.BackupMode = "incremental";
        halka.BaseBackupId = taban.Id;
        FlipByteInsideEntryData(taban.Path);
        await alan.KayitlariYazAsync(taban, halka);
        var servis = alan.ServisKur(new SahteBulut());

        var sonuc = await servis.VerifyBackupsAsync(alan.Iptal);

        Assert.Equal(1, sonuc.Unsound);
        Assert.Equal(1, sonuc.ChainAffected);
        Assert.Equal(halka.Id, Assert.Single(sonuc.Issues, issue => issue.MessageKey == "backup.verify.chain_affected").BackupId);
        var liste = (await servis.GetBackupsAsync(alan.Iptal)).ToDictionary(item => item.Id);
        Assert.True(liste[halka.Id].ChainBroken);
        Assert.False(liste[taban.Id].ChainBroken);
    }

    [Fact]
    public async Task Verification_honours_cancellation()
    {
        using var alan = new BulutAlani();
        await alan.KayitlariYazAsync(await ZipKayit(alan, "iptal", withHash: true));
        using var iptal = new CancellationTokenSource();
        await iptal.CancelAsync();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => alan.ServisKur(new SahteBulut()).VerifyBackupsAsync(iptal.Token));
    }

    private static async Task<BackupRecordDto> ZipKayit(BulutAlani alan, string id, bool withHash)
    {
        var yol = Path.Combine(alan.Kok, id + ".zip");
        using (var arsiv = ZipFile.Open(yol, ZipArchiveMode.Create))
        {
            var girdi = arsiv.CreateEntry("index.php", CompressionLevel.NoCompression);
            await using var akis = girdi.Open();
            await akis.WriteAsync(System.Text.Encoding.UTF8.GetBytes("MUSTERI-ICERIGI-ABCDEFGHIJKLMNOPQRSTUVWXYZ-0123456789"));
        }

        return Kayit(id, yol, "zip", withHash ? await HashAsync(alan, yol) : string.Empty);
    }

    private static async Task<BackupRecordDto> SifreliKayit(BulutAlani alan, string id)
    {
        var duz = Path.Combine(alan.Kok, id + ".plain.zip");
        using (var arsiv = ZipFile.Open(duz, ZipArchiveMode.Create))
        {
            var girdi = arsiv.CreateEntry("index.php");
            await using var akis = girdi.Open();
            await akis.WriteAsync(System.Text.Encoding.UTF8.GetBytes(new string('X', 4096)));
        }

        var sifreli = Path.Combine(alan.Kok, id + ".zip.enc");
        await BackupArchiveCipher.EncryptFileAsync(duz, sifreli, Password, alan.Iptal);
        File.Delete(duz);
        var kayit = Kayit(id, sifreli, "zip", await HashAsync(alan, sifreli));
        kayit.Encrypted = true;
        return kayit;
    }

    private static Task<string> HashAsync(BulutAlani alan, string yol) => BackupContentHash.ComputeAsync(yol, alan.Iptal);

    private static BackupRecordDto Kayit(string id, string yol, string format, string hash) => new()
    {
        Id = id, Name = Path.GetFileName(yol), Path = yol, Format = format, Type = "site", Source = "site",
        Status = "created", IntegrityState = BackupIntegrity.Sound, CreatedAtUtc = DateTime.UtcNow.AddDays(-1),
        ContentHash = hash
    };

    /// <summary>Saklı (sıkıştırılmamış) girdinin veri baytlarından birini çevirir: zip yapısı bozulmaz.</summary>
    private static void FlipByteInsideEntryData(string yol)
    {
        var bayt = File.ReadAllBytes(yol);
        var iz = System.Text.Encoding.UTF8.GetBytes("MUSTERI-ICERIGI");
        var konum = bayt.AsSpan().IndexOf(iz);
        Assert.True(konum > 0);
        bayt[konum + 3] ^= 0x01;
        File.WriteAllBytes(yol, bayt);
    }
}
