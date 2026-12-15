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
        // Özetsiz zip'te CRC denetlenmedi: bu ekranda SÖYLENİR (başarı gibi sessiz geçmez).
        Assert.Equal("backup.verify.crc_not_checked", Assert.Single(sonuc.Issues).MessageKey);
    }

    [Fact]
    public async Task Encrypted_record_whose_header_is_corrupt_is_never_called_sound()
    {
        using var alan = new BulutAlani();
        var yol = Path.Combine(alan.Kok, "sifreli-bozuk.sql.enc");
        // Kayıt "şifreli" diyor; ilk 8 bayt (başlık) bozuk, özet yok.
        await File.WriteAllBytesAsync(yol, [.. "BOZUKBAS"u8.ToArray(), .. new byte[2048]], alan.Iptal);
        var kayit = Kayit("sifreli-bozuk", yol, "sql", string.Empty);
        kayit.Encrypted = true;
        kayit.IntegrityState = BackupIntegrity.Unknown;
        await alan.KayitlariYazAsync(kayit);
        var servis = alan.ServisKur(new SahteBulut());

        var sonuc = await servis.VerifyBackupsAsync(alan.Iptal);

        Assert.Equal(1, sonuc.Unsound);
        Assert.DoesNotContain(sonuc.Issues, issue => issue.MessageKey == "backup.verify.crc_not_checked");
        Assert.Equal(BackupIntegrity.Unsound, Assert.Single(await servis.GetBackupsAsync(alan.Iptal)).IntegrityState);
    }

    [Fact]
    public async Task Repaired_file_whose_hash_matches_again_clears_the_corrupt_warning()
    {
        using var alan = new BulutAlani();
        var kayit = await ZipKayit(alan, "duzelen", withHash: true);
        var orijinal = await File.ReadAllBytesAsync(kayit.Path, alan.Iptal);
        FlipByteInsideEntryData(kayit.Path);
        await alan.KayitlariYazAsync(kayit);
        var servis = alan.ServisKur(new SahteBulut());
        await servis.VerifyBackupsAsync(alan.Iptal);
        Assert.Contains(Assert.Single(await servis.GetBackupsAsync(alan.Iptal)).Warnings,
            warning => warning.MessageKey == "backup.integrity_mismatch");

        await File.WriteAllBytesAsync(kayit.Path, orijinal, alan.Iptal);
        await servis.VerifyBackupsAsync(alan.Iptal);

        var son = Assert.Single(await servis.GetBackupsAsync(alan.Iptal));
        Assert.Equal(BackupIntegrity.Sound, son.IntegrityState);
        Assert.DoesNotContain(son.Warnings, warning => warning.MessageKey is "backup.integrity_mismatch" or "backup.verify.unsound");
    }

    [Theory]
    [InlineData("create")]
    [InlineData("")]
    public async Task Unsound_stamp_from_creation_or_unknown_source_survives_a_later_clean_verification(string kaynak)
    {
        using var alan = new BulutAlani();
        // Oluşturma anında bozuk ölçüldü; sonra dosya şifrelenip özeti alındı (şimdi sağlam görünüyor).
        var kayit = await SifreliKayit(alan, "sonradan-sifrelenen");
        kayit.IntegrityState = BackupIntegrity.Unsound;
        kayit.IntegritySource = kaynak;
        kayit.Warnings.Add(new BackupRestoreWarningDto { MessageKey = "backup.verify.unsound", Detail = "source=verify" });
        await alan.KayitlariYazAsync(kayit);
        var servis = alan.ServisKur(new SahteBulut());

        await servis.VerifyBackupsAsync(alan.Iptal);

        var son = Assert.Single(await servis.GetBackupsAsync(alan.Iptal));
        Assert.Equal(BackupIntegrity.Unsound, son.IntegrityState);
        Assert.Contains(son.Warnings, warning => warning.MessageKey == "backup.verify.unsound");
    }

    [Fact]
    public async Task Creation_stamped_unsound_backup_shows_as_a_row_in_the_verify_result_even_when_it_now_measures_sound()
    {
        using var alan = new BulutAlani();
        var kayit = await SifreliKayit(alan, "damgali");
        kayit.IntegrityState = BackupIntegrity.Unsound;
        kayit.IntegritySource = "create";
        await alan.KayitlariYazAsync(kayit);
        var servis = alan.ServisKur(new SahteBulut());

        var sonuc = await servis.VerifyBackupsAsync(alan.Iptal);

        var satir = Assert.Single(sonuc.Issues, item => item.BackupId == kayit.Id && item.MessageKey == "backup.verify.unsound");
        Assert.Contains("stamped_unsound=true", satir.Detail, StringComparison.Ordinal);
        Assert.Equal(1, sonuc.Unsound);
    }

    [Fact]
    public async Task Verification_written_unsound_stamp_records_its_source_and_is_cleared_only_by_verification()
    {
        using var alan = new BulutAlani();
        var kayit = await ZipKayit(alan, "kaynakli", withHash: true);
        var orijinal = await File.ReadAllBytesAsync(kayit.Path, alan.Iptal);
        FlipByteInsideEntryData(kayit.Path);
        await alan.KayitlariYazAsync(kayit);
        var servis = alan.ServisKur(new SahteBulut());
        await servis.VerifyBackupsAsync(alan.Iptal);
        Assert.Equal("verify", Assert.Single(await servis.GetBackupsAsync(alan.Iptal)).IntegritySource);

        await File.WriteAllBytesAsync(kayit.Path, orijinal, alan.Iptal);
        await servis.VerifyBackupsAsync(alan.Iptal);

        var son = Assert.Single(await servis.GetBackupsAsync(alan.Iptal));
        Assert.Equal(BackupIntegrity.Sound, son.IntegrityState);
        Assert.Equal(string.Empty, son.IntegritySource);
    }

    [Fact]
    public async Task Insufficient_temp_space_makes_only_that_record_unverifiable_and_the_run_continues()
    {
        using var alan = new BulutAlani();
        // Sıkıştırılmış döküm (parola gerekmez): açma öncesi boş alan denetimine GERÇEKTEN girer.
        var ham = Path.Combine(alan.Kok, "yer-yok.sql");
        await File.WriteAllTextAsync(ham, string.Join('\n', Enumerable.Repeat("INSERT INTO t VALUES (1);", 200)), alan.Iptal);
        var sikisik = Path.Combine(alan.Kok, "yer-yok.sql.zst");
        await BackupDumpCompression.CompressFileAsync(ham, sikisik, alan.Iptal);
        File.Delete(ham);
        var sifreli = Kayit("yer-yok", sikisik, "sql", string.Empty);
        sifreli.Compressed = true;
        var duz = await ZipKayit(alan, "yer-var", withHash: true);
        await alan.KayitlariYazAsync(sifreli, duz);
        var servis = alan.ServisKur(new SahteBulut());

        BackupService.FreeSpaceOverrideForTests.Value = 1;
        BackupVerificationResultDto sonuc;
        try { sonuc = await servis.VerifyBackupsAsync(alan.Iptal); }
        finally { BackupService.FreeSpaceOverrideForTests.Value = null; }

        Assert.Equal(1, sonuc.Unverifiable);
        Assert.Equal(0, sonuc.Unsound);
        Assert.Contains(sonuc.Issues, issue => issue.BackupId == "yer-yok" && issue.MessageKey == "backup.verify.unverifiable");
    }

    [Fact]
    public async Task Cancellation_still_escapes_the_verification_loop()
    {
        using var alan = new BulutAlani();
        await alan.KayitlariYazAsync(await ZipKayit(alan, "iptal-yer", withHash: true));
        using var kaynak = new CancellationTokenSource();
        await kaynak.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => alan.ServisKur(new SahteBulut()).VerifyBackupsAsync(kaynak.Token));
    }

    [Fact]
    public async Task Locked_file_is_unverifiable_not_corrupt_or_unencrypted()
    {
        using var alan = new BulutAlani();
        var kayit = await SifreliKayit(alan, "kilitli");
        kayit.ContentHash = string.Empty;
        await alan.KayitlariYazAsync(kayit);
        using var kilit = new FileStream(kayit.Path, FileMode.Open, FileAccess.Read, FileShare.None);

        var sonuc = await alan.ServisKur(new SahteBulut()).VerifyBackupsAsync(alan.Iptal);

        Assert.Equal(0, sonuc.Unsound);
        Assert.Equal(1, sonuc.Unverifiable);
    }

    [Fact]
    public void Secure_temp_directory_is_protected_and_stale_ones_are_swept()
    {
        if (!OperatingSystem.IsWindows()) return;
        var klasor = AdaPanel.Infrastructure.Support.SecureTempFile.CreateDirectory("ada-mail");
        try
        {
            var guvenlik = new DirectoryInfo(klasor).GetAccessControl();
            Assert.True(guvenlik.AreAccessRulesProtected);
            Assert.DoesNotContain(guvenlik.GetAccessRules(true, true, typeof(System.Security.Principal.SecurityIdentifier))
                .Cast<System.Security.AccessControl.FileSystemAccessRule>(), rule => rule.IdentityReference.Value.EndsWith("-568", StringComparison.Ordinal));
            Directory.SetLastWriteTimeUtc(klasor, DateTime.UtcNow.AddHours(-2));
            Assert.True(AdaPanel.Infrastructure.Support.SecureTempFile.SweepStale(Path.GetTempPath(), TimeSpan.FromMinutes(10)) >= 1);
            Assert.False(Directory.Exists(klasor));
        }
        finally { if (Directory.Exists(klasor)) Directory.Delete(klasor, true); }
    }

    [Fact]
    public async Task Decrypted_verification_copy_is_not_readable_by_iis_users_and_is_removed()
    {
        if (!OperatingSystem.IsWindows()) return;
        using var alan = new BulutAlani();
        var kayit = await SifreliKayit(alan, "acl");
        kayit.ContentHash = string.Empty;
        await alan.KayitlariYazAsync(kayit);

        // Çözülen kopyanın DACL'i açılışta kurulur: miras kapalı, IIS_IUSRS yok.
        var hedef = AdaPanel.Infrastructure.Support.SecureTempFile.BuildPath("adabk-verify", ".tmp");
        await BackupArchiveCipher.DecryptFileAsync(kayit.Path, hedef, Password, alan.Iptal);
        try
        {
            var guvenlik = new FileInfo(hedef).GetAccessControl();
            Assert.True(guvenlik.AreAccessRulesProtected);
            var iis = new System.Security.Principal.SecurityIdentifier(System.Security.Principal.WellKnownSidType.BuiltinUsersSid, null);
            Assert.DoesNotContain(guvenlik.GetAccessRules(true, true, typeof(System.Security.Principal.SecurityIdentifier)).Cast<System.Security.AccessControl.FileSystemAccessRule>(),
                rule => rule.IdentityReference.Value.EndsWith("-568", StringComparison.Ordinal) || rule.IdentityReference == iis);
        }
        finally { File.Delete(hedef); }
    }

    [Fact]
    public void Stale_decrypted_temp_files_are_swept_but_only_the_panels_own_names()
    {
        var klasor = Path.Combine(Path.GetTempPath(), "adabk-sweep-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(klasor);
        try
        {
            var sahip = Path.Combine(klasor, "adabk-open-" + new string('a', 32) + ".tmp");
            var yeni = Path.Combine(klasor, "adabk-verify-" + new string('b', 32) + ".tmp");
            var yabanci = Path.Combine(klasor, "adabk-open-baskasinin.tmp");
            foreach (var dosya in new[] { sahip, yeni, yabanci }) File.WriteAllText(dosya, "x");
            File.SetLastWriteTimeUtc(sahip, DateTime.UtcNow.AddHours(-2));
            File.SetLastWriteTimeUtc(yabanci, DateTime.UtcNow.AddHours(-2));

            var silinen = AdaPanel.Infrastructure.Support.SecureTempFile.SweepStale(klasor, TimeSpan.FromMinutes(10));

            Assert.Equal(1, silinen);
            Assert.False(File.Exists(sahip));
            Assert.True(File.Exists(yeni));
            Assert.True(File.Exists(yabanci));
        }
        finally { Directory.Delete(klasor, true); }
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
