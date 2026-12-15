using System.IO.Compression;
using System.Text.Json;
using AdaPanel.Core.Dtos.Backup;
using AdaPanel.Core.Dtos.Mail;
using AdaPanel.Core.Dtos.Settings;
using AdaPanel.Core.Dtos.Sites;
using AdaPanel.Core.Interfaces;
using AdaPanel.Infrastructure.Backup;
using AdaPanel.Infrastructure.Mail;
using AdaPanel.Infrastructure.Options;
using AdaPanel.Infrastructure.Support;
using Xunit;

namespace AdaPanel.Infrastructure.Tests;

/// <summary>
/// SITE BASINA POSTA YEDEGI: arsivde GERCEK ileti var mi, yok mu -- ve arsiv bunu DOGRU soyluyor mu?
/// </summary>
/// <remarks>
/// <para>
/// KULLANICININ BIREBIR SARTI: "geri yuklenemeyen bir posta arsivi uretip 'yedeklendi' demek, hic
/// yedeklememekten KOTUDUR." Bu yuzden buradaki testlerin cogu MUTLULUK YOLUNU degil, YALAN
/// SOYLEME ihtimalini korur: posta alinamadiginda arsiv "posta dahil" DEMEMELI ve NEDENI
/// tasimalidir.
/// </para>
/// <para>
/// <b>NE TAKLIT EDILIYOR:</b> <c>vandelay</c> ve canli Stalwart calistirilmaz;
/// <see cref="IMailAccountArchiver"/> sahtelenir. Yani dogrulanan sey YEDEK SERVISININ KARARLARIDIR
/// (parca eklendi mi, manifest ne diyor, geri yukleme hangi alan adina hangi dosyalari verdi).
/// Vandelay'in kendi ice/disa aktarimi burada dogrulanmaz -- o, canli sunucuda ayrica olculdu.
/// </para>
/// </remarks>
public sealed class MailPerSiteBackupTests
{
    private const string Site = "ornek.com";

    // ===========================================================================================
    // 1) POSTA ALINAMADIGINDA ARSIV "DAHIL" DEMEZ
    // ===========================================================================================

    [Fact]
    public async Task Arsivleyici_YOKSA_posta_dahil_denmez_ve_neden_manifeste_yazilir()
    {
        using var alan = new PostaAlani();
        var servis = alan.ServisKur(arsivleyici: null);

        var kayit = await servis.BackupSiteAsync(alan.SiteIstegi(), alan.Iptal);

        var manifest = alan.Manifest(kayit);
        Assert.DoesNotContain("mail-messages", alan.Parcalar(manifest));
        Assert.Empty(alan.PostaGirdileri(kayit));

        // Manifest UYARIYI ve NEDENI tasir; sessiz kalmaz.
        Assert.Contains("MESSAGES are NOT included", manifest.GetProperty("mailNote").GetString());
        Assert.Contains("vandelay", manifest.GetProperty("mailMessagesError").GetString());
    }

    [Fact]
    public async Task On_kontrol_gecmezse_posta_dahil_denmez_ve_SEBEP_arsivde_durur()
    {
        using var alan = new PostaAlani();
        // Gercek hayattaki en olasi sebep: Stalwart'in duyurdugu JMAP adresi 443'ten karsilanmiyor.
        var arsivleyici = SahteArsivleyici.OnKontrolDusuyor(
            "Stalwart'in duyurdugu JMAP adresi (https://mail.ornek.com/.well-known/jmap) bu sunucudan ulasilamiyor");
        var servis = alan.ServisKur(arsivleyici);

        var kayit = await servis.BackupSiteAsync(alan.SiteIstegi(), alan.Iptal);

        var manifest = alan.Manifest(kayit);
        Assert.DoesNotContain("mail-messages", alan.Parcalar(manifest));
        Assert.Empty(alan.PostaGirdileri(kayit));
        Assert.Contains("ulasilamiyor", manifest.GetProperty("mailMessagesError").GetString());
    }

    /// <summary>
    /// KISMI BASARI = BASARISIZLIK. Iki hesabin biri alinamadiysa arsive HICBIRI konmaz.
    /// </summary>
    /// <remarks>
    /// Yarim bir posta arsivi en tehlikeli ciktidir: kullanici postasinin yedeklendigini sanir,
    /// eksigi ancak geri yuklerken -- yani en kotu anda -- gorur.
    /// </remarks>
    [Fact]
    public async Task Tek_hesap_bile_alinamazsa_HICBIR_hesap_arsive_konmaz()
    {
        using var alan = new PostaAlani();
        var arsivleyici = SahteArsivleyici.KismiBasari(
            basarili: ["kutu@" + Site],
            hatali: ["muhasebe@" + Site + ": baglanti koptu"]);
        var servis = alan.ServisKur(arsivleyici);

        var kayit = await servis.BackupSiteAsync(alan.SiteIstegi(), alan.Iptal);

        Assert.Empty(alan.PostaGirdileri(kayit));
        var manifest = alan.Manifest(kayit);
        Assert.DoesNotContain("mail-messages", alan.Parcalar(manifest));
        Assert.Contains("muhasebe@" + Site, manifest.GetProperty("mailMessagesError").GetString());
    }

    // ===========================================================================================
    // 2) POSTA ALINDIGINDA ARSIVDE GERCEKTEN DURUR
    // ===========================================================================================

    [Fact]
    public async Task Hesaplar_alindiginda_arsivde_ALAN_ADI_klasorunde_durur_ve_parca_eklenir()
    {
        using var alan = new PostaAlani();
        var servis = alan.ServisKur(SahteArsivleyici.Basarili(["kutu@" + Site, "muhasebe@" + Site]));

        var kayit = await servis.BackupSiteAsync(alan.SiteIstegi(), alan.Iptal);

        Assert.Equal(
            new[]
            {
                $"mail-messages/{Site}/kutu@{Site}.sqlite",
                $"mail-messages/{Site}/muhasebe@{Site}.sqlite"
            },
            alan.PostaGirdileri(kayit).OrderBy(ad => ad, StringComparer.Ordinal));

        var manifest = alan.Manifest(kayit);
        Assert.Contains("mail-messages", alan.Parcalar(manifest));
        Assert.Contains("messages included", manifest.GetProperty("mailNote").GetString());
        Assert.Equal(string.Empty, manifest.GetProperty("mailMessagesError").GetString());
    }

    /// <summary>Envanter (hesap/alias listesi) KALDIRILMADI: iletiler alinsa da alinmasa da yazilir.</summary>
    [Fact]
    public async Task Hesap_envanteri_iletilerden_BAGIMSIZ_olarak_korunur()
    {
        using var alan = new PostaAlani();
        var kayit = await alan.ServisKur(SahteArsivleyici.Basarili(["kutu@" + Site]))
            .BackupSiteAsync(alan.SiteIstegi(), alan.Iptal);

        Assert.Contains($"mail/{Site}.json", alan.Girdiler(kayit));
        Assert.Contains("mail-inventory", alan.Parcalar(alan.Manifest(kayit)));
    }

    // ===========================================================================================
    // 3) GERI YUKLEME TEK ALAN ADINI YAZAR
    // ===========================================================================================

    /// <summary>
    /// TATBIKAT: arsivde IKI alan adinin postasi varsa, her biri KENDI cagrisinda ve YALNIZ kendi
    /// dosyalariyla geri yuklenir. Bir alanin dosyasi digerinin cagrisina KARISMAZ.
    /// </summary>
    [Fact]
    public async Task Geri_yukleme_her_alan_adina_YALNIZ_kendi_dosyalarini_verir()
    {
        using var alan = new PostaAlani();
        var arsivleyici = SahteArsivleyici.Basarili(["kutu@" + Site]);
        var servis = alan.ServisKur(arsivleyici);

        var kayit = await servis.BackupSiteAsync(alan.SiteIstegi(), alan.Iptal);

        // Arsive BASKA bir musterinin alan adi da eklenir: geri yukleme onu kendi cagrisinda ve
        // ayri klasorde gormeli; iki alanin dosyalari asla ayni cagriya girmemeli.
        alan.ArsiveEkle(kayit, "mail-messages/komsu.com/kutu@komsu.com.sqlite");

        arsivleyici.GeriYuklemeler.Clear();
        await servis.RestoreAsync(new RestoreBackupRequest { BackupId = kayit.Id }, alan.Iptal);

        // Sahiplik denetimi: siteyle ilgisiz (başka müşterinin) alan adı GERİ YAZILMAZ; her çağrı yalnız kendi dosyalarını alır.
        var cagrilar = arsivleyici.GeriYuklemeler.ToDictionary(cagri => cagri.Alan, cagri => cagri.Dosyalar);
        Assert.Equal([Site], cagrilar.Keys.ToArray());
        Assert.Equal([$"kutu@{Site}.sqlite"], cagrilar[Site]);
    }

    /// <summary>
    /// Arsivde posta VAR ama geri yukleyecek arac YOKSA: sessiz gecilmez, UYARI uretilir.
    /// </summary>
    [Fact]
    public async Task Arac_yokken_arsivdeki_posta_SESSIZCE_atlanmaz()
    {
        using var alan = new PostaAlani();
        var kayit = await alan.ServisKur(SahteArsivleyici.Basarili(["kutu@" + Site]))
            .BackupSiteAsync(alan.SiteIstegi(), alan.Iptal);

        // Ayni yedegi arsivleyicisi OLMAYAN bir servisle geri yukle (vandelay kaldirilmis sunucu).
        var sonuc = await alan.ServisKur(arsivleyici: null)
            .RestoreAsync(new RestoreBackupRequest { BackupId = kayit.Id }, alan.Iptal);

        // Anahtar MEVCUT ve cevrili olan "backup.mail_account_failed"tir (yeni anahtar uydurmak,
        // cevirisi olmayan HAM bir anahtarin ekranda gorunmesi demekti); durumu ayirt eden bilgi
        // Detail'de tasinir.
        var uyari = Assert.Single(sonuc.Warnings, item => item.Detail.Contains("vandelay"));
        Assert.Equal("backup.mail_account_failed", uyari.MessageKey);
        Assert.Contains(Site, uyari.Target);

        // AYRINTI DILDEN BAGIMSIZ. `Detail` bu depoda cevrilmez ve arayuz onu cevirinin altina HAM
        // basar; buradaki eski cumle Turkce harf de tasiyordu ("Arsivde ... YUKLENMEDI"), yani
        // Ingilizce panelde yari cevrilmis satir en gorunur haliyle cikiyordu. Denetim
        // TenantTreeWalkGuardTests'teki ORTAK nobetciyle yapilir.
        //
        // UC OLGU DA KORUNDU: arsivde posta kutusu var, eksik bilesen hangisi, sonuc ne.
        Assert.Contains("mailboxes=present", uyari.Detail, StringComparison.Ordinal);
        Assert.Contains("archiver=vandelay", uyari.Detail, StringComparison.Ordinal);
        Assert.Contains("archiver_state=not_configured", uyari.Detail, StringComparison.Ordinal);
        Assert.Contains("mail=not_restored", uyari.Detail, StringComparison.Ordinal);
        TenantTreeWalkGuardTests.DildenBagimsizOlmali(uyari.Detail, "posta arsivleyicisi yok uyarisi");
    }

    /// <summary>Geri yukleme hatalari YUTULMAZ; kullaniciya uyari olarak doner.</summary>
    [Fact]
    public async Task Geri_yukleme_hatasi_uyari_olarak_raporlanir()
    {
        using var alan = new PostaAlani();
        var arsivleyici = SahteArsivleyici.Basarili(["kutu@" + Site]);
        var servis = alan.ServisKur(arsivleyici);
        var kayit = await servis.BackupSiteAsync(alan.SiteIstegi(), alan.Iptal);

        arsivleyici.GeriYuklemeHatasi = "kutu@" + Site + ": JMAP ucu cevap vermedi";
        var sonuc = await servis.RestoreAsync(new RestoreBackupRequest { BackupId = kayit.Id }, alan.Iptal);

        var uyari = Assert.Single(sonuc.Warnings, item => item.Detail.Contains("JMAP ucu cevap vermedi"));
        Assert.Equal("backup.mail_account_failed", uyari.MessageKey);
        Assert.Equal(Site, uyari.Target);
    }

    // ===========================================================================================
    // 4) IZOLASYON KAPISI (saf): hangi hesap arsivi hangi alana yazilabilir?
    // ===========================================================================================

    [Theory]
    [InlineData("kutu@ornek.com", "ornek.com", true)]
    [InlineData("KUTU@Ornek.COM", "ornek.com", true)]
    [InlineData("kutu@komsu.com", "ornek.com", false)]
    [InlineData("kutu@alt.ornek.com", "ornek.com", false)]   // ALT alan bu alan degildir
    [InlineData("kutu@kotuornek.com", "ornek.com", false)]
    [InlineData("kutu", "ornek.com", false)]                  // alan adi yok
    [InlineData("@ornek.com", "ornek.com", false)]             // yerel kisim yok
    [InlineData("kutu@", "ornek.com", false)]
    public void Yabanci_alan_adina_ait_hesap_arsivi_REDDEDILIR(string adres, string alanAdi, bool beklenen)
        => Assert.Equal(beklenen, StalwartAccountArchiver.BelongsToDomain(adres, alanAdi));

    // ===========================================================================================
    // Sahteler ve alan
    // ===========================================================================================

    private sealed class SahteArsivleyici : IMailAccountArchiver
    {
        private MailArchivePreflightDto _onKontrol = new() { IsReady = true, SessionUrl = "https://mail.ornek.com/.well-known/jmap", ToolPath = "vandelay.exe" };
        private string[] _basarili = [];
        private string[] _hatali = [];

        public List<(string Alan, string[] Dosyalar)> GeriYuklemeler { get; } = [];

        public string? GeriYuklemeHatasi { get; set; }

        public static SahteArsivleyici Basarili(string[] adresler) => new() { _basarili = adresler };

        public static SahteArsivleyici KismiBasari(string[] basarili, string[] hatali) =>
            new() { _basarili = basarili, _hatali = hatali };

        public static SahteArsivleyici OnKontrolDusuyor(string neden) =>
            new() { _onKontrol = new MailArchivePreflightDto { IsReady = false, Reason = neden } };

        public Task<MailArchivePreflightDto> CheckAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult(_onKontrol);

        public Task<MailArchiveResultDto> ArchiveDomainAsync(string domain, string outputDirectory, CancellationToken cancellationToken = default)
        {
            if (!_onKontrol.IsReady)
            {
                return Task.FromResult(new MailArchiveResultDto { Failures = [_onKontrol.Reason] });
            }

            Directory.CreateDirectory(outputDirectory);
            var hesaplar = new List<MailAccountArchiveDto>();
            foreach (var adres in _basarili)
            {
                var yol = Path.Combine(outputDirectory, adres + ".sqlite");
                File.WriteAllText(yol, "SAHTE SQLITE ARSIVI");
                hesaplar.Add(new MailAccountArchiveDto { Address = adres, FilePath = yol });
            }

            return Task.FromResult(new MailArchiveResultDto { Accounts = hesaplar, Failures = _hatali });
        }

        public Task<IReadOnlyList<string>> RestoreDomainAsync(string domain, string archiveDirectory, CancellationToken cancellationToken = default)
        {
            var dosyalar = Directory.GetFiles(archiveDirectory, "*.sqlite").Select(Path.GetFileName).OfType<string>().OrderBy(ad => ad).ToArray();
            GeriYuklemeler.Add((domain, dosyalar));
            IReadOnlyList<string> hatalar = GeriYuklemeHatasi is null ? [] : [GeriYuklemeHatasi];
            return Task.FromResult(hatalar);
        }
    }

    // ===========================================================================================
    // H1 madde 9: posta alan adı gerçek kayıtlardan bulunur; alınamayan posta SÖYLENİR
    // ===========================================================================================

    [Fact]
    public async Task Mail_domain_is_found_from_real_domain_records_not_from_the_site_name()
    {
        using var alan = new PostaAlani();
        var servis = alan.ServisKur(SahteArsivleyici.Basarili(["kutu@" + Site]));

        // Site adı "www.ornek.com"; posta alan adı kayıtlarda "ornek.com".
        var kayit = await servis.BackupSiteAsync(alan.SiteIstegi("www." + Site), alan.Iptal);

        Assert.Contains($"mail/{Site}.json", alan.Girdiler(kayit));
        Assert.Equal($"mail-messages/{Site}/kutu@{Site}.sqlite", Assert.Single(alan.PostaGirdileri(kayit)));
        Assert.Empty(kayit.Warnings);
    }

    [Fact]
    public async Task Failed_mail_messages_make_the_backup_completed_with_warnings_and_notify()
    {
        using var alan = new PostaAlani();
        var bildirim = new SahteBildirim();
        var arsivleyici = SahteArsivleyici.OnKontrolDusuyor(
            "Stalwart'in duyurdugu JMAP adresi bu sunucudan ulasilamiyor: The SSL connection could not be established");
        var servis = alan.ServisKur(arsivleyici, bildirim: bildirim);

        var kayit = await servis.BackupSiteAsync(alan.SiteIstegi(), alan.Iptal);

        Assert.Equal("created_with_errors", kayit.Status);
        var uyari = Assert.Single(kayit.Warnings, w => w.MessageKey == "backup.mail_messages_failed");
        Assert.Equal(Site, uyari.Target);
        Assert.Contains("SSL", uyari.Detail, StringComparison.Ordinal);
        Assert.Single(bildirim.Epostalar);
        Assert.Single(bildirim.Webhooklar);
        var listelenen = Assert.Single(await servis.GetBackupsAsync(alan.Iptal));
        Assert.Equal("created_with_errors", listelenen.Status);
    }

    [Fact]
    public async Task Site_without_any_mail_domain_gets_no_warning_and_no_notification()
    {
        using var alan = new PostaAlani();
        var bildirim = new SahteBildirim();
        var servis = alan.ServisKur(SahteArsivleyici.OnKontrolDusuyor("kullanilmamali"), postaDomainleri: ["baska.com"], bildirim: bildirim);

        var kayit = await servis.BackupSiteAsync(alan.SiteIstegi(), alan.Iptal);

        Assert.Empty(kayit.Warnings);
        Assert.Equal("created", kayit.Status);
        Assert.Empty(bildirim.Epostalar);
    }

    [Fact]
    public async Task Mail_service_not_installed_means_no_mail_and_no_warning()
    {
        using var alan = new PostaAlani();
        var servis = alan.ServisKur(SahteArsivleyici.OnKontrolDusuyor("kullanilmamali"), postaKurulu: false);

        var kayit = await servis.BackupSiteAsync(alan.SiteIstegi(), alan.Iptal);

        Assert.Empty(kayit.Warnings);
    }

    // ===========================================================================================
    // E4: posta alan adı sahipliği (iki müşteri)
    // ===========================================================================================

    private static readonly Guid MusteriA = Guid.Parse("aaaaaaaa-0000-0000-0000-000000000001");
    private static readonly Guid MusteriB = Guid.Parse("bbbbbbbb-0000-0000-0000-000000000002");

    private static ICustomerScopeService Kapsam(Func<string, Guid?> siteSahibi, Func<Guid, string[]> izinliPosta, bool okunamaz = false)
    {
        var proxy = System.Reflection.DispatchProxy.Create<ICustomerScopeService, KapsamProxy>();
        var p = (KapsamProxy)(object)proxy;
        p.SiteSahibi = siteSahibi; p.IzinliPosta = izinliPosta; p.Okunamaz = okunamaz;
        return proxy;
    }

    public class KapsamProxy : System.Reflection.DispatchProxy
    {
        internal Func<string, Guid?> SiteSahibi = _ => null;
        internal Func<Guid, string[]> IzinliPosta = _ => [];
        internal bool Okunamaz;
        internal Guid[] Kullanicilar = [];
        protected override object? Invoke(System.Reflection.MethodInfo? m, object?[]? args)
        {
            if (m!.Name == "GetAllowedMailDomainsAsync" && Okunamaz)
                return Task.FromException<IReadOnlyCollection<string>>(new InvalidOperationException("kapsam okunamadi"));
            if (m.Name == "GetSubscriptionUserIdsAsync") return Task.FromResult<IReadOnlyCollection<Guid>>(Kullanicilar);
            if (m.Name == "GetSiteOwnerUserIdAsync") return Task.FromResult(SiteSahibi((string)args![0]!));
            if (m.Name == "GetAllowedMailDomainsAsync") return Task.FromResult<IReadOnlyCollection<string>>(IzinliPosta((Guid)args![0]!));
            var donus = m.ReturnType;
            if (donus == typeof(Task)) return Task.CompletedTask;
            if (donus.IsGenericType && donus.GetGenericTypeDefinition() == typeof(Task<>))
                return typeof(Task).GetMethod(nameof(Task.FromResult))!.MakeGenericMethod(donus.GetGenericArguments()[0]).Invoke(null, [null]);
            return null;
        }
    }

    [Fact]
    public async Task Another_customers_parent_mail_domain_is_never_taken_into_a_site_backup()
    {
        using var alan = new PostaAlani();
        // Müşteri B'nin sitesi "app.musteri-a.com"; "musteri-a.com" posta alan adı müşteri A'nındır.
        var kapsam = Kapsam(_ => MusteriB, kullanici => kullanici == MusteriA ? ["musteri-a.com"] : ["musteri-b.com"]);
        var arsivleyici = SahteArsivleyici.Basarili(["kutu@musteri-a.com"]);
        var servis = alan.ServisKur(arsivleyici, postaDomainleri: ["musteri-a.com"], kapsam: kapsam);

        var kayit = await servis.BackupSiteAsync(alan.SiteIstegi("app.musteri-a.com"), alan.Iptal);

        Assert.Empty(alan.PostaGirdileri(kayit));
        Assert.DoesNotContain("mail/musteri-a.com.json", alan.Girdiler(kayit));
    }

    [Fact]
    public async Task Parent_mail_domain_is_taken_when_the_same_known_customer_owns_both()
    {
        using var alan = new PostaAlani();
        var kapsam = Kapsam(_ => MusteriA, kullanici => ["musteri-a.com"]);
        var servis = alan.ServisKur(SahteArsivleyici.Basarili(["kutu@musteri-a.com"]), postaDomainleri: ["musteri-a.com"], kapsam: kapsam);

        var kayit = await servis.BackupSiteAsync(alan.SiteIstegi("app.musteri-a.com"), alan.Iptal);

        Assert.Contains("mail/musteri-a.com.json", alan.Girdiler(kayit));
        Assert.Single(alan.PostaGirdileri(kayit));
    }

    [Fact]
    public async Task Unreadable_owner_means_the_parent_domain_is_not_taken_and_a_warning_says_so()
    {
        using var alan = new PostaAlani();
        var kapsam = Kapsam(_ => MusteriA, _ => ["musteri-a.com"], okunamaz: true);
        var servis = alan.ServisKur(SahteArsivleyici.Basarili(["kutu@musteri-a.com"]), postaDomainleri: ["musteri-a.com"], kapsam: kapsam);

        var kayit = await servis.BackupSiteAsync(alan.SiteIstegi("app.musteri-a.com"), alan.Iptal);

        Assert.Empty(alan.PostaGirdileri(kayit));
        var uyari = Assert.Single(kayit.Warnings, w => w.MessageKey == "backup.mail_domain_failed");
        Assert.Equal("musteri-a.com", uyari.Target);
        Assert.Contains("owner=unverified", uyari.Detail, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Restore_skips_foreign_domains_already_inside_an_old_archive_and_says_so()
    {
        using var alan = new PostaAlani();
        var arsivleyici = SahteArsivleyici.Basarili(["kutu@" + Site]);
        var servis = alan.ServisKur(arsivleyici);
        var kayit = await servis.BackupSiteAsync(alan.SiteIstegi(), alan.Iptal);
        alan.ArsiveEkle(kayit, "mail-messages/komsu.com/kutu@komsu.com.sqlite");   // bu hatayla önceden alınmış arşiv
        arsivleyici.GeriYuklemeler.Clear();

        var sonuc = await servis.RestoreAsync(new RestoreBackupRequest { BackupId = kayit.Id }, alan.Iptal);

        Assert.DoesNotContain(arsivleyici.GeriYuklemeler, cagri => cagri.Alan == "komsu.com");
        Assert.Contains(arsivleyici.GeriYuklemeler, cagri => cagri.Alan == Site);
        var uyari = Assert.Single(sonuc.Warnings, w => w.Target == "komsu.com");
        Assert.Equal("backup.mail_account_failed", uyari.MessageKey);
        Assert.Contains("mail=not_restored", uyari.Detail, StringComparison.Ordinal);
    }

    // ---- H1 Opus 3: yedek ve geri yukleme AYNI karar yardimcisini kullanir; sahipsiz ust alan adi sahte uyari uretmez ----

    private static string[] Alanlar(params string[] a) => a;

    [Fact]
    public async Task Binding_host_match_is_backed_up_and_restored_for_a_differently_named_ownerless_site()
    {
        using var alan = new PostaAlani();
        var arsivleyici = SahteArsivleyici.Basarili(["kutu@adapanel.host"]);
        var baglar = new Dictionary<string, string[]> { ["web-adapanel.host"] = Alanlar("adapanel.host") };
        var kapsam = Kapsam(_ => null, _ => []);
        var servis = alan.ServisKur(arsivleyici, postaDomainleri: ["adapanel.host"], kapsam: kapsam, baglar: baglar);

        var kayit = await servis.BackupSiteAsync(alan.SiteIstegi("web-adapanel.host"), alan.Iptal);
        Assert.Contains("mail/adapanel.host.json", alan.Girdiler(kayit));
        Assert.Single(alan.PostaGirdileri(kayit));
        arsivleyici.GeriYuklemeler.Clear();

        var sonuc = await servis.RestoreAsync(new RestoreBackupRequest { BackupId = kayit.Id }, alan.Iptal);

        Assert.Contains(arsivleyici.GeriYuklemeler, cagri => cagri.Alan == "adapanel.host");
        Assert.DoesNotContain(sonuc.Warnings, w => w.MessageKey == "backup.mail_account_failed");
    }

    [Fact]
    public async Task Restore_of_a_deleted_site_reads_bindings_from_the_archive_site_json()
    {
        using var alan = new PostaAlani();
        var kayitServisi = alan.ServisKur(SahteArsivleyici.Basarili(["kutu@adapanel.host"]), postaDomainleri: ["adapanel.host"],
            baglar: new() { ["web-adapanel.host"] = Alanlar("adapanel.host") });
        var istek = alan.SiteIstegi("web-adapanel.host");
        istek.IncludeConfig = true;
        var kayit = await kayitServisi.BackupSiteAsync(istek, alan.Iptal);
        var silinmis = alan.ServisKur(null, siteYok: true);

        using var arsiv = ZipFile.OpenRead(kayit.Path);
        var hostlar = await silinmis.ResolveRestoreMailHostsAsync("web-adapanel.host", arsiv, alan.Iptal);

        Assert.Contains("adapanel.host", hostlar);
        Assert.Contains("web-adapanel.host", hostlar);
    }

    [Fact]
    public async Task Binding_host_match_is_rejected_when_the_domain_now_belongs_to_another_customer()
    {
        using var alan = new PostaAlani();
        var baglar = new Dictionary<string, string[]> { ["web-adapanel.host"] = Alanlar("adapanel.host") };
        var kapsam = Kapsam(_ => MusteriB, kullanici => kullanici == MusteriA ? ["adapanel.host"] : ["musteri-b.com"]);
        ((KapsamProxy)(object)kapsam).Kullanicilar = [MusteriA, MusteriB];
        var servis = alan.ServisKur(SahteArsivleyici.Basarili(["kutu@adapanel.host"]), postaDomainleri: ["adapanel.host"], kapsam: kapsam, baglar: baglar);

        var hostlar = await servis.ResolveRestoreMailHostsAsync("web-adapanel.host", EmptyZip(), alan.Iptal);
        var karar = await servis.DecideSiteMailDomainAsync("web-adapanel.host", hostlar, "adapanel.host", alan.Iptal);

        Assert.Equal(BackupService.SuffixMailDecision.Skip, karar);
    }

    private static ZipArchive EmptyZip() => new(new MemoryStream(), ZipArchiveMode.Create, leaveOpen: false);

    [Fact]
    public async Task Ownerless_site_whose_parent_domain_is_covered_by_another_site_gets_no_warning()
    {
        using var alan = new PostaAlani();
        var baglar = new Dictionary<string, string[]> { ["blog.x.com"] = [], ["x.com"] = [] };
        var servis = alan.ServisKur(SahteArsivleyici.Basarili(["kutu@x.com"]), postaDomainleri: ["x.com"],
            kapsam: Kapsam(_ => null, _ => []), baglar: baglar);

        var kayit = await servis.BackupSiteAsync(alan.SiteIstegi("blog.x.com"), alan.Iptal);

        Assert.Empty(alan.PostaGirdileri(kayit));
        Assert.DoesNotContain(kayit.Warnings, w => w.MessageKey == "backup.mail_domain_failed");
    }

    [Fact]
    public async Task Ownerless_site_whose_parent_domain_no_site_covers_still_warns_and_takes_no_mail()
    {
        using var alan = new PostaAlani();
        var servis = alan.ServisKur(SahteArsivleyici.Basarili(["kutu@x.com"]), postaDomainleri: ["x.com"],
            kapsam: Kapsam(_ => null, _ => []), baglar: new() { ["blog.x.com"] = [] });

        var kayit = await servis.BackupSiteAsync(alan.SiteIstegi("blog.x.com"), alan.Iptal);

        Assert.Empty(alan.PostaGirdileri(kayit));
        var uyari = Assert.Single(kayit.Warnings, w => w.MessageKey == "backup.mail_domain_failed");
        Assert.Equal("x.com", uyari.Target);
    }

    [Fact]
    public async Task Same_mail_failure_reason_is_notified_once_per_day_not_per_site()
    {
        using var alan = new PostaAlani();
        var bildirim = new SahteBildirim();
        var servis = alan.ServisKur(SahteArsivleyici.OnKontrolDusuyor("JMAP adresi ulasilamiyor: SSL baglantisi kurulamadi"), bildirim: bildirim);

        await servis.BackupSiteAsync(alan.SiteIstegi(), alan.Iptal);
        await servis.BackupSiteAsync(alan.SiteIstegi("www." + Site), alan.Iptal);
        await servis.BackupSiteAsync(alan.SiteIstegi(), alan.Iptal);

        Assert.Single(bildirim.Epostalar);
        Assert.Single(bildirim.Webhooklar);
    }

    private sealed class SahteBildirim : INotificationService
    {
        public List<string> Epostalar { get; } = [];
        public List<string> Webhooklar { get; } = [];
        public Task<AdaPanel.Core.Dtos.Notifications.NotificationSettingsDto> GetSettingsAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult(new AdaPanel.Core.Dtos.Notifications.NotificationSettingsDto { ToEmail = "yonetici@example.test", WebhookUrl = "https://hook.example.test/x" });
        public Task<AdaPanel.Core.Dtos.Notifications.NotificationSettingsDto> UpdateSettingsAsync(AdaPanel.Core.Dtos.Notifications.UpdateNotificationSettingsRequest request, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task SendEmailAsync(string subject, string body, CancellationToken cancellationToken = default) { Epostalar.Add(subject); return Task.CompletedTask; }
        public Task SendEmailToAsync(string toEmail, string subject, string body, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<bool> IsEmailConfiguredAsync(CancellationToken cancellationToken = default) => Task.FromResult(true);
        public Task SendWebhookAsync(string eventName, string body, CancellationToken cancellationToken = default) { Webhooklar.Add(eventName); return Task.CompletedTask; }
        public Task TestAsync(AdaPanel.Core.Dtos.Notifications.TestNotificationRequest request, CancellationToken cancellationToken = default) => throw new NotSupportedException();
    }

    private sealed class PostaAlani : IDisposable
    {
        private readonly CancellationTokenSource _iptal = new(TimeSpan.FromSeconds(60));

        public PostaAlani()
        {
            Kok = Path.Combine(Path.GetTempPath(), $"adapanel-postayedek-{Guid.NewGuid():N}");
            Directory.CreateDirectory(Kok);
            DosyaDeposu = new JsonFileStore(
                Microsoft.Extensions.Options.Options.Create(new PanelRuntimeOptions { DataRoot = Kok }));
            SiteKoku = Path.Combine(Kok, "wwwroot", "site");
            Directory.CreateDirectory(SiteKoku);
            File.WriteAllText(Path.Combine(SiteKoku, "index.html"), "MUSTERI ICERIGI");
            YedekKoku = Path.Combine(Kok, "backups");
        }

        public string Kok { get; }

        public string SiteKoku { get; }

        public string YedekKoku { get; }

        public JsonFileStore DosyaDeposu { get; }

        public CancellationToken Iptal => _iptal.Token;

        public BackupService ServisKur(IMailAccountArchiver? arsivleyici, string[]? postaDomainleri = null,
            INotificationService? bildirim = null, bool postaKurulu = true, ICustomerScopeService? kapsam = null,
            Dictionary<string, string[]>? baglar = null, bool siteYok = false) =>
            new(new SahteSiteServisi(SiteKoku, baglar, siteYok),
                null!,
                new SahtePostaServisi(postaDomainleri ?? [Site], postaKurulu),
                new SahteTercihServisi(YedekKoku),
                null!,
                DosyaDeposu,
                new SahteIstemciFabrikasi(),
                encryptionStore: null,
                logger: null,
                customerScopes: kapsam,
                databaseOwnership: null,
                mailArchiver: arsivleyici,
                notificationService: bildirim);

        public BackupSiteRequest SiteIstegi(string? siteAdi = null) => new()
        {
            SiteName = siteAdi ?? Site,
            IncludeFiles = true,
            IncludeConfig = false,
            IncludeMail = true,
            TargetType = "local"
        };

        public IReadOnlyList<string> Girdiler(BackupRecordDto kayit)
        {
            using var arsiv = ZipFile.OpenRead(kayit.Path);
            return [.. arsiv.Entries.Select(girdi => girdi.FullName)];
        }

        public IEnumerable<string> PostaGirdileri(BackupRecordDto kayit) =>
            Girdiler(kayit).Where(ad => ad.StartsWith("mail-messages/", StringComparison.Ordinal));

        public JsonElement Manifest(BackupRecordDto kayit)
        {
            using var arsiv = ZipFile.OpenRead(kayit.Path);
            using var akis = arsiv.GetEntry("manifest.json")!.Open();
            using var okuyucu = new StreamReader(akis);
            return JsonDocument.Parse(okuyucu.ReadToEnd()).RootElement.Clone();
        }

        public string[] Parcalar(JsonElement manifest) =>
            [.. manifest.GetProperty("parts").EnumerateArray().Select(parca => parca.GetString() ?? string.Empty)];

        /// <summary>Var olan bir yedege elle bir girdi ekler (baska musterinin postasini taklit eder).</summary>
        /// <summary>
        /// Arsive girdi ekler: "yedek BASTAN bu girdiyi de iceriyordu" senaryosunu kurar.
        /// </summary>
        /// <remarks>
        /// ICERIK DAMGASI YENIDEN HESAPLANIR ve bu duzenegin dogru olmasi icin ZORUNLUDUR.
        /// Damga, arsivin olusturuldugu andaki halini kaydeder; duzenek dosyayi SONRADAN
        /// degistirdigi icin damga (dogru sekilde) tutmaz ve geri yukleme
        /// backup.integrity_mismatch ile reddedilir. Yani buradaki hesaplama korumayi
        /// ZAYIFLATMAZ -- kurgulanan senaryonun gercekte uretecegi kaydi uretir. Damgayi BOS
        /// birakmak da ise yarardi ama o, testi "damgasiz eski yedek" yoluna kaydirir ve bu
        /// testin olcmek istedigi seyi olcmez hale gelirdi.
        /// </remarks>
        public void ArsiveEkle(BackupRecordDto kayit, string girdiAdi)
        {
            using (var arsiv = ZipFile.Open(kayit.Path, ZipArchiveMode.Update))
            {
                using var yazici = new StreamWriter(arsiv.CreateEntry(girdiAdi).Open());
                yazici.Write("SAHTE SQLITE ARSIVI");
            }

            DamgayiTazeleAsync(kayit).GetAwaiter().GetResult();
        }

        private async Task DamgayiTazeleAsync(BackupRecordDto kayit)
        {
            var damga = await BackupContentHash.ComputeAsync(kayit.Path, CancellationToken.None);
            kayit.ContentHash = damga;

            var kayitlar = await DosyaDeposu.ReadAsync("config/backups.json", new List<BackupRecordDto>());
            foreach (var saklanan in kayitlar.Where(k => k.Id == kayit.Id))
            {
                saklanan.ContentHash = damga;
            }

            await DosyaDeposu.WriteAsync("config/backups.json", kayitlar);
        }

        public void Dispose()
        {
            _iptal.Dispose();
            try { Directory.Delete(Kok, recursive: true); } catch { /* en iyi caba */ }
        }
    }

    private sealed class SahtePostaServisi(string[] domainler, bool kurulu = true) : IMailService
    {
        public Task<MailWorkspaceDto> GetWorkspaceAsync(string? domain, CancellationToken cancellationToken = default) =>
            Task.FromResult(new MailWorkspaceDto
            {
                Installed = kurulu, Configured = kurulu, SelectedDomain = domain ?? string.Empty,
                Domains = domainler.Select(ad => new MailDomainDto { Name = ad }).ToArray()
            });

        public Task<MailWorkspaceDto> ConfigureAsync(ConfigureMailRequest request, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<MailWorkspaceDto> CreateDomainAsync(CreateMailDomainRequest request, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<MailWorkspaceDto> DeleteDomainAsync(string domainName, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<MailWorkspaceDto> CreateAccountAsync(CreateMailAccountRequest request, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<MailWorkspaceDto> DeleteAccountAsync(string address, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<MailWorkspaceDto> SetAccountPasswordAsync(SetMailAccountPasswordRequest request, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<MailWorkspaceDto> CreateAliasAsync(CreateMailAliasRequest request, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<MailWorkspaceDto> DeleteAliasAsync(string address, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<MailWorkspaceDto> CreateMailListAsync(CreateMailListRequest request, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<MailWorkspaceDto> SetMailListRecipientsAsync(SetMailListRecipientsRequest request, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<MailWorkspaceDto> DeleteMailListAsync(string address, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        // Ek adres (alias) uclari artik IMailService uzerinden geciyor; bu sahte servis posta isi yapmaz.
        public Task<MailWorkspaceDto> AddMailListAliasAsync(MailListAliasRequest request, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<MailWorkspaceDto> RemoveMailListAliasAsync(MailListAliasRequest request, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<MailWorkspaceDto> SetAccountQuotaAsync(SetMailAccountQuotaRequest request, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<MailWorkspaceDto> SetDomainQuotaAsync(SetMailDomainQuotaRequest request, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<MailAutoResponderDto> GetAutoResponderAsync(string address, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<MailAutoResponderDto> SetAutoResponderAsync(SetMailAutoResponderRequest request, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<MailDnsDto> GetDnsRecordsAsync(string domain, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<MailDiagnosticsDto> GetDiagnosticsAsync(string domain, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<MailCertificateDto> GetCertificateStatusAsync(CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<MailCertificateDto> IssueCertificateAsync(IssueMailCertificateRequest request, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<MailCertificateDto?> SyncCertificateAsync(CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<bool> EnsureServerHostnameAsync(bool applyChanges = true, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<MailSpamSettingsDto> GetSpamSettingsAsync(CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<MailSpamSettingsDto> UpdateSpamSettingsAsync(UpdateMailSpamSettingsRequest request, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<MailListenerSnapshotDto> GetListenersAsync(CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<MailClientSettingsDto?> GetClientSettingsAsync(string domain, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<MailOutboundLimitDto> GetOutboundLimitAsync(string domain, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<MailOutboundLimitDto> SetOutboundLimitAsync(string domain, int messagesPerHour, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<MailQueueDto> GetQueueAsync(int limit, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<MailQueueMessageDto?> GetQueueMessageAsync(string id, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<bool> DeleteQueueMessageAsync(string id, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<MailRelayDto> GetRelayAsync(CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<MailRelayDto> SetRelayAsync(SetMailRelayRequest request, CancellationToken cancellationToken = default) => throw new NotSupportedException();
    }

    private sealed class SahteTercihServisi(string yedekKoku) : IPanelPreferencesService
    {
        public Task<PanelPreferencesDto> GetAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult(new PanelPreferencesDto { DefaultBackupRoot = yedekKoku });

        public Task<PanelPreferencesDto> UpdateAsync(UpdatePanelPreferencesRequest request, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();
    }

    private sealed class SahteSiteServisi(string uygulamaKoku, Dictionary<string, string[]>? baglar = null, bool siteYok = false) : IIisSiteService
    {
        public Task<SiteDto> GetSiteAsync(string siteName, CancellationToken cancellationToken = default)
        {
            if (siteYok) throw new InvalidOperationException("site yok");
            return Task.FromResult(Olustur(siteName, uygulamaKoku));
        }

        private SiteDto Olustur(string ad, string koku) => new()
        {
            Name = ad, PhysicalPath = koku, ApplicationRootPath = koku,
            Bindings = (baglar is not null && baglar.TryGetValue(ad, out var hostlar) ? hostlar : [])
                .Select(host => new SiteBindingDto { Protocol = "http", HostName = host, Port = 80 }).ToArray()
        };

        public Task<IReadOnlyCollection<SiteDto>> GetSitesAsync(CancellationToken cancellationToken = default) =>
            baglar is null
                ? throw new NotSupportedException()
                : Task.FromResult<IReadOnlyCollection<SiteDto>>(baglar.Keys.Select(ad => Olustur(ad, uygulamaKoku)).ToArray());
        public Task<SiteDto> CreateSiteAsync(CreateSiteRequest request, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<SiteDto> UpdatePhysicalPathAsync(string siteName, string physicalPath, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task DeleteSiteAsync(string siteName, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<SiteDto> StartSiteAsync(string siteName, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<SiteDto> StopSiteAsync(string siteName, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<SiteDto> AddBindingAsync(string siteName, SiteBindingRequest request, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<SiteDto> RemoveBindingAsync(string siteName, RemoveSiteBindingRequest request, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<IReadOnlyCollection<SiteDto>> ImportExistingSitesAsync(CancellationToken cancellationToken = default) => throw new NotSupportedException();
    }

    private sealed class SahteIstemciFabrikasi : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => new();
    }
}
