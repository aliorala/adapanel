using AdaPanel.Core.Dtos.Sites;
using AdaPanel.Core.Dtos.Statistics;
using AdaPanel.Core.Dtos.Users;
using AdaPanel.Core.Entities;
using AdaPanel.Core.Interfaces;
using AdaPanel.Data.Persistence;
using AdaPanel.Infrastructure.Subscriptions;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;
using UsageTrafficCache = AdaPanel.Infrastructure.Subscriptions.SubscriptionEnforcementService.UsageTrafficCache;

namespace AdaPanel.Infrastructure.Tests;

/// <summary>
/// Abonelik kurallarının UYGULANMASI: kota dolunca askıya alma, süre bitince askıya alma, sebep
/// kalkınca geri açma.
/// </summary>
/// <remarks>
/// Panelde limitler zaten tanımlanabiliyordu ama dolunca <b>hiçbir şey olmuyordu</b> — yani kota
/// bir iş modeli değil, süstü. Bu testler kuralın gerçekten işlediğini ve en az onun kadar
/// önemlisi <b>yanlışlıkla işlemediğini</b> (ölçülemeyen trafikte askıya almama) doğrular.
/// </remarks>
public sealed class SubscriptionEnforcementTests : IDisposable
{
    private static readonly Guid Musteri = Guid.Parse("22222222-2222-2222-2222-222222222222");

    private readonly SqliteConnection baglanti;
    private readonly AdaPanelDbContext dbContext;

    public SubscriptionEnforcementTests()
    {
        baglanti = new SqliteConnection("Filename=:memory:");
        baglanti.Open();
        dbContext = new AdaPanelDbContext(new DbContextOptionsBuilder<AdaPanelDbContext>().UseSqlite(baglanti).Options);
        dbContext.Database.EnsureCreated();
        dbContext.Users.Add(new PanelUser
        {
            Id = Musteri,
            UserName = "musteri",
            Email = "musteri@ornek.test",
            Role = Core.Enums.UserRole.Customer,
            PasswordHash = "x",
            IsActive = true
        });
        dbContext.SaveChanges();
    }

    public void Dispose()
    {
        dbContext.Dispose();
        baglanti.Dispose();
    }

    [Fact]
    public async Task Trafik_kotasi_dolunca_ASKIYA_ALINIR_ve_siteler_DURDURULUR()
    {
        // 2 GB kota, 3 GB kullanım.
        var kapsam = new SahteAbonelik(trafikGb: 2);
        var siteler = new SahteSiteKontrol();
        var servis = Servis(kapsam, siteler, baytPerSite: 3L * 1024 * 1024 * 1024);

        var degisenler = await servis.EnforceAllAsync();

        var degisim = Assert.Single(degisenler);
        Assert.Equal("suspended", degisim.Action);
        Assert.Equal("traffic", degisim.Reason);
        Assert.True(kapsam.Askida);
        Assert.Contains("ornek-site", siteler.Durdurulanlar);
    }

    [Fact]
    public async Task Kota_altindaki_abonelik_askiya_ALINMAZ()
    {
        var kapsam = new SahteAbonelik(trafikGb: 10);
        var servis = Servis(kapsam, new SahteSiteKontrol(), baytPerSite: 1L * 1024 * 1024 * 1024);

        Assert.Empty(await servis.EnforceAllAsync());
        Assert.False(kapsam.Askida);
    }

    [Fact]
    public async Task Trafik_OLCULEMEZSE_kota_uygulanmaz()
    {
        // ÖLÇEMEDİĞİMİZ İÇİN ASKIYA ALMAK, kimsenin aşmadığı bir kotadan dolayı müşteriyi
        // yayından kaldırmak olurdu. Günlük okunamıyorsa (IIS günlük tutmuyor, klasör erişilemez)
        // kural işlemez.
        var kapsam = new SahteAbonelik(trafikGb: 1);
        var servis = Servis(kapsam, new SahteSiteKontrol(), baytPerSite: 0, olcumPatlasin: true);

        Assert.Empty(await servis.EnforceAllAsync());
        Assert.False(kapsam.Askida);
    }

    [Fact]
    public async Task Suresi_dolan_abonelik_askiya_alinir()
    {
        var kapsam = new SahteAbonelik(trafikGb: 0, bitis: DateTime.UtcNow.AddDays(-1));
        var servis = Servis(kapsam, new SahteSiteKontrol(), baytPerSite: 0);

        var degisim = Assert.Single(await servis.EnforceAllAsync());
        Assert.Equal("suspended", degisim.Action);
        Assert.Equal("expired", degisim.Reason);
    }

    [Fact]
    public async Task Trafik_kota_altina_dusunce_KENDILIGINDEN_geri_acilir()
    {
        // Yeni ay başlayınca sayaç sıfırlanır; müşterinin yöneticiyi aramasına gerek kalmamalı.
        var kapsam = new SahteAbonelik(trafikGb: 2) { Askida = true, Sebep = "traffic" };
        var siteler = new SahteSiteKontrol();
        var servis = Servis(kapsam, siteler, baytPerSite: 100 * 1024 * 1024);

        var degisim = Assert.Single(await servis.EnforceAllAsync());
        Assert.Equal("resumed", degisim.Action);
        Assert.False(kapsam.Askida);
        Assert.Contains("ornek-site", siteler.Baslatilanlar);
    }

    [Fact]
    public async Task ELLE_askiya_alinmis_abonelik_KENDILIGINDEN_acilmaz()
    {
        // Yönetici bilerek kapattıysa (ödeme yok, kötüye kullanım) kota denetimi onu geri açmamalı.
        var kapsam = new SahteAbonelik(trafikGb: 2) { Askida = true, Sebep = "manual" };
        var servis = Servis(kapsam, new SahteSiteKontrol(), baytPerSite: 1024);

        Assert.Empty(await servis.EnforceAllAsync());
        Assert.True(kapsam.Askida);
    }

    [Fact]
    public async Task Plan_SINIRSIZ_trafige_cevrilince_trafik_askisi_ACILIR()
    {
        // Trafik kotasi yuzunden askidaki abonelik; plan sonradan sinirsiz trafige (0) cevrildi.
        // Eskiden kota 0 iken trafik dali hic calismiyordu: acacak kural kalmiyor, abonelik
        // artik var olmayan bir sinir yuzunden sonsuza dek kapali kaliyordu.
        var kapsam = new SahteAbonelik(trafikGb: 0) { Askida = true, Sebep = "traffic" };
        var siteler = new SahteSiteKontrol();
        var servis = Servis(kapsam, siteler, baytPerSite: 500L * 1024 * 1024 * 1024);

        var degisim = Assert.Single(await servis.EnforceAllAsync());
        Assert.Equal("resumed", degisim.Action);
        Assert.Equal("traffic", degisim.Reason);
        Assert.False(kapsam.Askida);
        Assert.Contains("ornek-site", siteler.Baslatilanlar);
    }

    [Theory]
    [InlineData("manual")]
    [InlineData("payment")]
    [InlineData("expired")]
    public async Task Plan_SINIRSIZ_trafige_cevrilince_ELLE_ODEME_ya_da_SURE_askisi_ACILMAZ(string sebep)
    {
        var kapsam = new SahteAbonelik(trafikGb: 0) { Askida = true, Sebep = sebep };
        var servis = Servis(kapsam, new SahteSiteKontrol(), baytPerSite: 1024);

        Assert.Empty(await servis.EnforceAllAsync());
        Assert.True(kapsam.Askida);
        Assert.Equal(sebep, kapsam.Sebep);
    }

    [Fact]
    public async Task Trafik_askisi_sinirsizda_acilir_ama_SURESI_DOLMUSSA_acilmaz()
    {
        var kapsam = new SahteAbonelik(trafikGb: 0, bitis: DateTime.UtcNow.AddDays(-2)) { Askida = true, Sebep = "traffic" };
        var servis = Servis(kapsam, new SahteSiteKontrol(), baytPerSite: 0);

        Assert.True(kapsam.Askida);
        var degisenler = await servis.EnforceAllAsync();
        Assert.DoesNotContain(degisenler, degisim => degisim.Action == "resumed");
    }

    /// <summary>
    /// ABONELİK EKRANI, DİSK SAYISININ EKSİK OLABİLECEĞİNİ SÖYLER — sayıyı tam gibi göstermez.
    /// </summary>
    /// <remarks>
    /// <para>
    /// Bu ekran müşterinin "kotamın ne kadarı kaldı" sorusunu sorduğu yerdir ve aynı DTO faturalama
    /// raporuna da gider. Disk kullanımı bütçeli bir ağaç yürüyüşüyle ölçülür; bütçe dolduğunda
    /// dönen sayı bir ALT SINIRDIR. Eksik sayıyı "1,2 GB" diye yazmak, müşteriyi dolmak üzere olan
    /// bir kotayla "yerim var" sanmaya bırakırdı — bu depoda eksik sonucu tam göstermek yasaktır.
    /// </para>
    /// <para>
    /// Kardeşi <c>TrafficMeasured</c> ile aynı sözleşme: sayının yanında "ölçülebildi mi" de
    /// taşınır. Sebep anahtarı da geçer, çünkü çevirisi zaten olan
    /// <c>files.size_truncated_*</c> anahtarları kullanıcıya NEDEN eksik olduğunu söyleyebilir.
    /// </para>
    /// </remarks>
    [Fact]
    public async Task Abonelik_ekrani_OLCULEMEYEN_diski_BILDIRIR()
    {
        var kapsam = new SahteAbonelik(trafikGb: 10)
        {
            DiskKullanimi = new DiskUsage(1200, false, "files.size_truncated_entries")
        };
        var servis = Servis(kapsam, new SahteSiteKontrol(), baytPerSite: 0);

        var kullanim = await servis.GetUsageAsync(Musteri);

        // Sayı DÜŞÜRÜLMEZ (alt sınır bile kullanışlı bilgidir)...
        Assert.Equal(1200, kullanim.DiskUsageMb);

        // ...ama eksik olduğu ve NEDEN eksik olduğu söylenir.
        Assert.False(kullanim.DiskMeasured);
        Assert.Equal("files.size_truncated_entries", kullanim.DiskUsageTruncatedReasonKey);
    }

    /// <summary>MUTASYON KONTROLÜ: TAM ölçülen disk "eksik" damgalanmaz.</summary>
    /// <remarks>
    /// Bu olmadan "bayrağı hep false yaz" da yukarıdaki testi geçerdi; o hâlde her abonelik ekranı
    /// kalıcı bir uyarı gösterir ve uyarı, gerçekten eksik olan aboneliklerde anlamını yitirirdi.
    /// </remarks>
    [Fact]
    public async Task Tam_olculen_disk_EKSIK_damgalanmaz()
    {
        var kapsam = new SahteAbonelik(trafikGb: 10)
        {
            DiskKullanimi = new DiskUsage(512, true, string.Empty)
        };
        var servis = Servis(kapsam, new SahteSiteKontrol(), baytPerSite: 0);

        var kullanim = await servis.GetUsageAsync(Musteri);

        Assert.Equal(512, kullanim.DiskUsageMb);
        Assert.True(kullanim.DiskMeasured);
        Assert.Equal(string.Empty, kullanim.DiskUsageTruncatedReasonKey);
    }

    // --- Madde 15: ölçülemeyen trafik ---

    private SubscriptionEnforcementService TrafikServisi(SahteAbonelik kapsam, SiteTrafficDto trafik, SahteSiteKontrol? siteler = null)
        => new(
            kapsam,
            new SahteTrafikIstatistik(trafik),
            siteler ?? new SahteSiteKontrol(),
            new RecordingAuditService(),
            dbContext,
            NullLogger<SubscriptionEnforcementService>.Instance);

    [Fact]
    public async Task Eksik_olcumde_ALT_SINIR_kotayi_asiyorsa_kota_UYGULANIR()
    {
        // Okunabilen kısım zaten 3 GB; okunamayan kısım bunu azaltamaz.
        var kapsam = new SahteAbonelik(trafikGb: 2);
        var servis = TrafikServisi(kapsam, new SiteTrafficDto { Bytes = 3L * 1024 * 1024 * 1024, Measured = false, Reasons = ["file_unreadable"] });

        var degisim = Assert.Single(await servis.EnforceAllAsync());
        Assert.Equal("suspended", degisim.Action);
        Assert.Equal("traffic", degisim.Reason);
        Assert.True(kapsam.Askida);
    }

    [Fact]
    public async Task Eksik_olcumde_alt_sinir_asmiyorsa_ASKIYA_ALINMAZ_ama_yonetici_uyarisi_konur()
    {
        var kapsam = new SahteAbonelik(trafikGb: 2);
        var servis = TrafikServisi(kapsam, new SiteTrafficDto { Bytes = 1024, Measured = false, Reasons = ["bytes_field_missing"] });

        Assert.Empty(await servis.EnforceAllAsync());
        Assert.False(kapsam.Askida);
        // "aşılmadı" denmez: ölçülemedi bayrağı yazılır, sebebiyle.
        Assert.NotNull(kapsam.OlculemediBayragi);
        Assert.Equal("bytes_field_missing", kapsam.OlculemediBayragi!.Reasons);
        Assert.Equal(1024, kapsam.OlculemediBayragi.LowerBoundBytes);
    }

    [Fact]
    public async Task Olcum_duzelince_ölculemedi_bayragi_KALDIRILIR()
    {
        var kapsam = new SahteAbonelik(trafikGb: 2)
        {
            OlculemediBayragi = new TrafficUnmeasuredState { DetectedAtUtc = DateTime.UtcNow, Reasons = "bytes_field_missing" }
        };
        var servis = TrafikServisi(kapsam, new SiteTrafficDto { Bytes = 1024, Measured = true });

        Assert.Empty(await servis.EnforceAllAsync());
        Assert.Null(kapsam.OlculemediBayragi);
    }

    [Fact]
    public async Task Eksik_olcumde_trafikten_askiya_alinmis_abonelik_GERI_ACILMAZ()
    {
        // Okunamayan kısım yüzünden "kota altına indi" sonucu çıkarılamaz.
        var kapsam = new SahteAbonelik(trafikGb: 2) { Askida = true, Sebep = "traffic" };
        var servis = TrafikServisi(kapsam, new SiteTrafficDto { Bytes = 10, Measured = false, Reasons = ["file_unreadable"] });

        Assert.Empty(await servis.EnforceAllAsync());
        Assert.True(kapsam.Askida);
    }

    [Fact]
    public async Task Kullanim_ekrani_trafik_olcumunu_KISA_ONBELLEKTEN_okur_gunluk_her_acilista_okunmaz()
    {
        UsageTrafficCache.Clear();
        var sayac = new SayanTrafikIstatistik(new SiteTrafficDto { Bytes = 5, Measured = true });
        var servis = new SubscriptionEnforcementService(
            new SahteAbonelik(trafikGb: 2), sayac, new SahteSiteKontrol(), new RecordingAuditService(), dbContext,
            NullLogger<SubscriptionEnforcementService>.Instance);

        await Task.WhenAll(servis.GetUsageAsync(Musteri), servis.GetUsageAsync(Musteri), servis.GetUsageAsync(Musteri));
        await servis.GetUsageAsync(Musteri);

        Assert.Equal(1, sayac.Cagri);
    }

    // --- ÜRETİM YOLU: gerçek ServiceCollection, Scoped ömürler, ValidateScopes açık ---

    private sealed class OmurIzleyici
    {
        public int Okuma;
        public readonly TaskCompletionSource Kapi = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public readonly TaskCompletionSource Basladi = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public readonly List<KapsamBagimliligi> Bagimliliklar = [];
    }

    /// <summary>İstek kapsamına bağlı Scoped bağımlılık (DbContext gibi): kapsam kapanınca kullanılamaz.</summary>
    private sealed class KapsamBagimliligi(OmurIzleyici izleyici) : IDisposable
    {
        public bool Kapandi { get; private set; }
        public void Kullan() => ObjectDisposedException.ThrowIf(Kapandi, this);
        public void Dispose() => Kapandi = true;
        public void Kaydet() { lock (izleyici.Bagimliliklar) izleyici.Bagimliliklar.Add(this); }
    }

    private sealed class OmurluIstatistik(KapsamBagimliligi bagimlilik, OmurIzleyici izleyici) : IWebStatisticsService
    {
        public Task<WebStatisticsDto> GetSiteStatisticsAsync(string siteName, int days, CancellationToken cancellationToken = default)
            => throw new NotSupportedException();

        public async Task<SiteTrafficDto> GetSiteTrafficAsync(string siteName, int days, CancellationToken cancellationToken = default)
        {
            bagimlilik.Kaydet();
            Interlocked.Increment(ref izleyici.Okuma);
            izleyici.Basladi.TrySetResult();
            await izleyici.Kapi.Task.WaitAsync(cancellationToken);
            bagimlilik.Kullan(); // kapsamı kapanmış bağımlılığa dokunulursa ObjectDisposedException
            return new SiteTrafficDto { Bytes = 5, Measured = true };
        }
    }

    private ServiceProvider UretimBenzeriKaynak(OmurIzleyici izleyici)
    {
        var services = new Microsoft.Extensions.DependencyInjection.ServiceCollection();
        services.AddSingleton(izleyici);
        services.AddSingleton<Microsoft.Extensions.Logging.ILoggerFactory>(NullLoggerFactory.Instance);
        services.AddSingleton(typeof(Microsoft.Extensions.Logging.ILogger<>), typeof(NullLogger<>));
        // ServiceCollectionExtensions.cs ile AYNI ömürler: hepsi Scoped.
        services.AddScoped(_ => new AdaPanelDbContext(new DbContextOptionsBuilder<AdaPanelDbContext>().UseSqlite(baglanti).Options));
        services.AddScoped<ICustomerScopeService>(_ => new SahteAbonelik(trafikGb: 2));
        services.AddScoped<IIisSiteService, SahteSiteKontrol>();
        services.AddScoped<IAuditService, RecordingAuditService>();
        services.AddScoped<KapsamBagimliligi>();
        services.AddScoped<IWebStatisticsService, OmurluIstatistik>();
        services.AddScoped<ISubscriptionEnforcementService, SubscriptionEnforcementService>();
        return services.BuildServiceProvider(new Microsoft.Extensions.DependencyInjection.ServiceProviderOptions
        {
            ValidateScopes = true,
            ValidateOnBuild = true
        });
    }

    [Fact]
    public async Task Uretim_yolu_iki_AYRI_istek_kapsami_tek_okuma_yapar_olcum_kapsami_kapanir()
    {
        UsageTrafficCache.Clear();
        var izleyici = new OmurIzleyici();
        izleyici.Kapi.SetResult();
        await using var kaynak = UretimBenzeriKaynak(izleyici);

        await using (var birinci = kaynak.CreateAsyncScope())
            await birinci.ServiceProvider.GetRequiredService<ISubscriptionEnforcementService>().GetUsageAsync(Musteri);
        await using (var ikinci = kaynak.CreateAsyncScope())
            await ikinci.ServiceProvider.GetRequiredService<ISubscriptionEnforcementService>().GetUsageAsync(Musteri);

        Assert.Equal(1, izleyici.Okuma);
        // Ölçüm KENDİ kapsamında koştu ve iş bitince o kapsam kapandı (istek kapsamı olsaydı sızardı/ayrı olurdu).
        var olcum = Assert.Single(izleyici.Bagimliliklar);
        Assert.True(olcum.Kapandi);
    }

    [Fact]
    public async Task Uretim_yolu_ilk_kapsam_olcum_surerken_kapanirsa_ikinci_istek_sonucu_alir_ObjectDisposed_yok()
    {
        UsageTrafficCache.Clear();
        var izleyici = new OmurIzleyici();
        await using var kaynak = UretimBenzeriKaynak(izleyici);

        using var ilkIptal = new CancellationTokenSource();
        var birinci = kaynak.CreateAsyncScope();
        var ilkCagri = birinci.ServiceProvider.GetRequiredService<ISubscriptionEnforcementService>()
            .GetUsageAsync(Musteri, ilkIptal.Token);
        await izleyici.Basladi.Task.WaitAsync(TimeSpan.FromSeconds(5));

        var ikinci = kaynak.CreateAsyncScope();
        var ikinciCagri = ikinci.ServiceProvider.GetRequiredService<ISubscriptionEnforcementService>().GetUsageAsync(Musteri);

        // İlk istek kopar ve KAPSAMI kapanır; ölçüm hâlâ sürüyor.
        ilkIptal.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => ilkCagri);
        await birinci.DisposeAsync();

        izleyici.Kapi.SetResult();
        var kullanim = await ikinciCagri;
        await ikinci.DisposeAsync();

        Assert.Equal(1, izleyici.Okuma);
        Assert.True(kullanim.TrafficMeasured);
        var olcum = Assert.Single(izleyici.Bagimliliklar);
        Assert.True(olcum.Kapandi);
    }

    private SubscriptionEnforcementService YeniServis(IWebStatisticsService istatistik)
        => new(new SahteAbonelik(trafikGb: 2), istatistik, new SahteSiteKontrol(), new RecordingAuditService(), dbContext,
            NullLogger<SubscriptionEnforcementService>.Instance);

    [Fact]
    public async Task Onbellek_iki_AYRI_servis_ve_istatistik_nesnesi_arasinda_paylasilir()
    {
        // Servisler Scoped: her istek yeni nesne üretir. Anahtarda nesne kimliği olursa önbellek hiç tutmaz.
        UsageTrafficCache.Clear();
        var sayac = new int[1];
        var bir = YeniServis(new SayanTrafikIstatistik(new SiteTrafficDto { Bytes = 5, Measured = true }, sayac));
        var iki = YeniServis(new SayanTrafikIstatistik(new SiteTrafficDto { Bytes = 5, Measured = true }, sayac));

        await bir.GetUsageAsync(Musteri);
        await iki.GetUsageAsync(Musteri);

        Assert.Equal(1, sayac[0]);
    }

    [Fact]
    public async Task Eszamanli_iki_cagri_tek_okuma_yapar()
    {
        UsageTrafficCache.Clear();
        var sayac = new int[1];
        var bir = YeniServis(new SayanTrafikIstatistik(new SiteTrafficDto { Bytes = 5, Measured = true }, sayac));
        var iki = YeniServis(new SayanTrafikIstatistik(new SiteTrafficDto { Bytes = 5, Measured = true }, sayac));

        await Task.WhenAll(bir.GetUsageAsync(Musteri), iki.GetUsageAsync(Musteri));

        Assert.Equal(1, sayac[0]);
    }

    [Fact]
    public async Task Ilk_cagiran_iptal_edilince_ikincisi_sonucu_alir_okuma_surer()
    {
        var anahtar = "iptal-" + Guid.NewGuid();
        var kapi = new TaskCompletionSource();
        var okuma = 0;
        async Task<(long, bool)> Olc(CancellationToken token)
        {
            Interlocked.Increment(ref okuma);
            await kapi.Task.WaitAsync(token);
            return (42, true);
        }

        using var ilkIptal = new CancellationTokenSource();
        var ilk = UsageTrafficCache.GetAsync(anahtar, Olc, ilkIptal.Token);
        var ikinci = UsageTrafficCache.GetAsync(anahtar, Olc, CancellationToken.None);
        ilkIptal.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => ilk);

        kapi.SetResult();
        Assert.Equal((42L, true), await ikinci);
        Assert.Equal(1, okuma);
    }

    [Fact]
    public async Task Tum_bekleyenler_vazgecince_okuma_DURDURULUR()
    {
        var anahtar = "vazgec-" + Guid.NewGuid();
        var baslayan = new TaskCompletionSource();
        var durdu = new TaskCompletionSource();
        async Task<(long, bool)> Olc(CancellationToken token)
        {
            baslayan.SetResult();
            try { await Task.Delay(Timeout.Infinite, token); }
            catch (OperationCanceledException) { durdu.SetResult(); throw; }
            return (0, true);
        }

        using var iptal = new CancellationTokenSource();
        var cagri = UsageTrafficCache.GetAsync(anahtar, Olc, iptal.Token);
        await baslayan.Task;
        iptal.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => cagri);

        await durdu.Task.WaitAsync(TimeSpan.FromSeconds(5)); // arka planda sonuna kadar okumaz
    }

    [Fact]
    public async Task Suren_okuma_gecerlilik_suresini_asarsa_bile_YENI_okuma_baslatmaz()
    {
        var anahtar = "uzun-" + Guid.NewGuid();
        var kapi = new TaskCompletionSource();
        var okuma = 0;
        async Task<(long, bool)> Olc(CancellationToken token)
        {
            Interlocked.Increment(ref okuma);
            await kapi.Task.WaitAsync(token);
            return (7, true);
        }

        var kisa = TimeSpan.FromMilliseconds(1);
        var ilk = UsageTrafficCache.GetAsync(anahtar, Olc, CancellationToken.None, kisa);
        await Task.Delay(60); // süre, okuma bitmeden çoktan geçti
        var ikinci = UsageTrafficCache.GetAsync(anahtar, Olc, CancellationToken.None, kisa);
        kapi.SetResult();
        await Task.WhenAll(ilk, ikinci);
        Assert.Equal(1, okuma);

        // Süre BİTİŞTEN başlar: bittikten sonra süre dolunca yeni okuma yapılır.
        await Task.Delay(30);
        await UsageTrafficCache.GetAsync(anahtar, Olc, CancellationToken.None, kisa);
        Assert.Equal(2, okuma);
    }

    [Fact]
    public async Task Yeni_kayit_eklenirken_suresi_dolanlar_supurulur()
    {
        UsageTrafficCache.Clear();
        var kisa = TimeSpan.FromMilliseconds(1);
        for (var i = 0; i < 5; i++)
            await UsageTrafficCache.GetAsync("supur-" + i, _ => Task.FromResult((1L, true)), CancellationToken.None, kisa);
        await Task.Delay(30);

        await UsageTrafficCache.GetAsync("supur-yeni", _ => Task.FromResult((1L, true)), CancellationToken.None, kisa);

        Assert.Equal(1, UsageTrafficCache.Count);
    }

    [Fact]
    public async Task Iki_farkli_musteri_karismaz()
    {
        var siteler = new[] { "ornek" };
        var a = UsageTrafficCache.KeyFor(Guid.NewGuid(), siteler);
        var b = UsageTrafficCache.KeyFor(Guid.NewGuid(), siteler);
        Assert.NotEqual(a, b);

        var sonucA = await UsageTrafficCache.GetAsync(a, _ => Task.FromResult((100L, true)), CancellationToken.None);
        var sonucB = await UsageTrafficCache.GetAsync(b, _ => Task.FromResult((200L, true)), CancellationToken.None);
        Assert.Equal(100L, sonucA.Bytes);
        Assert.Equal(200L, sonucB.Bytes);
    }

    private sealed class SayanTrafikIstatistik(SiteTrafficDto trafik, int[]? paylasilanSayac = null) : IWebStatisticsService
    {
        private readonly int[] sayac = paylasilanSayac ?? new int[1];
        public int Cagri => sayac[0];

        public Task<WebStatisticsDto> GetSiteStatisticsAsync(string siteName, int days, CancellationToken cancellationToken = default)
            => throw new NotSupportedException();

        public async Task<SiteTrafficDto> GetSiteTrafficAsync(string siteName, int days, CancellationToken cancellationToken = default)
        {
            Interlocked.Increment(ref sayac[0]);
            await Task.Delay(30, cancellationToken);
            return trafik;
        }
    }

    private sealed class SahteTrafikIstatistik(SiteTrafficDto trafik) : IWebStatisticsService
    {
        public Task<WebStatisticsDto> GetSiteStatisticsAsync(string siteName, int days, CancellationToken cancellationToken = default)
            => throw new NotSupportedException("Kota artık satır sınırlı istatistiği değil trafik toplamını okur.");

        public Task<SiteTrafficDto> GetSiteTrafficAsync(string siteName, int days, CancellationToken cancellationToken = default)
            => Task.FromResult(trafik);
    }

    // --- düzenek ---

    private SubscriptionEnforcementService Servis(
        SahteAbonelik kapsam,
        SahteSiteKontrol siteler,
        long baytPerSite,
        bool olcumPatlasin = false)
        => new(
            kapsam,
            new SahteIstatistik(baytPerSite, olcumPatlasin),
            siteler,
            new RecordingAuditService(),
            dbContext,
            NullLogger<SubscriptionEnforcementService>.Instance);

    /// <summary>Tek bir aboneliği temsil eder; askı çağrılarını KAYDEDER.</summary>
    private sealed class SahteAbonelik(int trafikGb, DateTime? bitis = null) : ICustomerScopeService
    {
        public bool Askida { get; set; }
        public string Sebep { get; set; } = string.Empty;

        /// <summary>"Trafik ölçülemedi" bayrağı (yazılan değer; null = yok).</summary>
        public TrafficUnmeasuredState? OlculemediBayragi { get; set; }

        public Task SetTrafficUnmeasuredAsync(Guid userId, TrafficUnmeasuredState? state, CancellationToken cancellationToken = default)
        {
            OlculemediBayragi = state;
            return Task.CompletedTask;
        }

        public Task<IReadOnlyCollection<SubscriptionAttentionState>> GetAttentionStatesAsync(CancellationToken cancellationToken = default)
            => Task.FromResult<IReadOnlyCollection<SubscriptionAttentionState>>(OlculemediBayragi is null
                ? []
                : [new SubscriptionAttentionState(Musteri, [], [], [], null, OlculemediBayragi)]);

        public Task<IReadOnlyCollection<Guid>> GetSubscriptionUserIdsAsync(CancellationToken cancellationToken = default)
            => Task.FromResult<IReadOnlyCollection<Guid>>([Musteri]);

        public Task<CustomerScope> GetScopeAsync(Guid userId, CancellationToken cancellationToken = default)
            => Task.FromResult(new CustomerScope(
                ["ornek-site"], 10, 0, 0, 0, 0,
                MaxFtpUsers: 0,
                MaxTrafficGbPerMonth: trafikGb,
                PlanId: "plan-1",
                PlanName: "Başlangıç",
                ExpiresAtUtc: bitis,
                SuspendedAtUtc: Askida ? DateTime.UtcNow.AddHours(-1) : null,
                SuspendReason: Askida ? Sebep : string.Empty));

        public Task SuspendAsync(Guid userId, string reason, CancellationToken cancellationToken = default)
        {
            Askida = true;
            Sebep = reason;
            return Task.CompletedTask;
        }

        public Task ResumeAsync(Guid userId, CancellationToken cancellationToken = default)
        {
            Askida = false;
            Sebep = string.Empty;
            return Task.CompletedTask;
        }

        /// <summary>Disk ölçümünün SONUCU testten verilir: "ölçülemedi" hâli de bir senaryodur.</summary>
        public DiskUsage DiskKullanimi { get; set; } = new(0, true, string.Empty);

        public Task<DiskUsage> GetDiskUsageMbAsync(Guid userId, CancellationToken cancellationToken = default)
            => Task.FromResult(DiskKullanimi);

        public Task<IReadOnlyCollection<string>> GetAssignedSitesAsync(Guid userId, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task SetScopeAsync(Guid userId, IEnumerable<string> siteNames, int maxSites, int maxDiskMb, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task SetExtraLimitsAsync(Guid userId, int maxDatabases, int maxMailboxes, int maxScheduledTasks, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task RemoveUserAsync(Guid userId, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task RemoveSiteFromAllScopesAsync(string siteName, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<IReadOnlyCollection<string>> GetAllowedMailDomainsAsync(Guid userId, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task SetOwnerAsync(Guid userId, Guid? ownerId, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<Guid?> GetOwnerAsync(Guid userId, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<IReadOnlyCollection<Guid>> GetOwnedUserIdsAsync(Guid ownerId, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<IReadOnlyCollection<string>> GetResellerSitesAsync(Guid resellerId, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<IReadOnlyCollection<string>> GetResellerMailDomainsAsync(Guid resellerId, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<Guid?> GetSiteOwnerUserIdAsync(string siteName, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task SetParentSubscriptionAsync(Guid userId, Guid? parentUserId, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<Guid?> GetParentSubscriptionAsync(Guid userId, CancellationToken cancellationToken = default) => Task.FromResult<Guid?>(null);
        public Task<IReadOnlyCollection<Guid>> GetSubUserIdsAsync(Guid parentUserId, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task SetSubUserSectionsAsync(Guid userId, IReadOnlyCollection<string>? sections, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<IReadOnlyCollection<string>?> GetSubUserSectionsAsync(Guid userId, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task SetPlanAsync(Guid userId, string? planId, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task SetExpiryAsync(Guid userId, DateTime? expiresAtUtc, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<IReadOnlyCollection<Guid>> GetSuspendedUserIdsAsync(CancellationToken cancellationToken = default) => throw new NotSupportedException();
    }

    private sealed class SahteIstatistik(long baytPerSite, bool patlasin) : IWebStatisticsService
    {
        public Task<WebStatisticsDto> GetSiteStatisticsAsync(string siteName, int days, CancellationToken cancellationToken = default)
            => patlasin
                ? throw new IOException("günlük okunamadı")
                : Task.FromResult(new WebStatisticsDto { SiteName = siteName, TotalBytes = baytPerSite });
    }

    /// <summary>Site başlat/durdur çağrılarını KAYDEDER: askının gerçekten yayını kestiğini doğrulamak için.</summary>
    private sealed class SahteSiteKontrol : IIisSiteService
    {
        public List<string> Durdurulanlar { get; } = [];
        public List<string> Baslatilanlar { get; } = [];

        public Task<SiteDto> StopSiteAsync(string siteName, CancellationToken cancellationToken = default)
        {
            Durdurulanlar.Add(siteName);
            return Task.FromResult(new SiteDto { Name = siteName });
        }

        public Task<SiteDto> StartSiteAsync(string siteName, CancellationToken cancellationToken = default)
        {
            Baslatilanlar.Add(siteName);
            return Task.FromResult(new SiteDto { Name = siteName });
        }

        public Task<IReadOnlyCollection<SiteDto>> GetSitesAsync(CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<SiteDto> GetSiteAsync(string siteName, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<SiteDto> CreateSiteAsync(CreateSiteRequest request, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<SiteDto> UpdatePhysicalPathAsync(string siteName, string physicalPath, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task DeleteSiteAsync(string siteName, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<SiteDto> AddBindingAsync(string siteName, SiteBindingRequest request, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<SiteDto> RemoveBindingAsync(string siteName, RemoveSiteBindingRequest request, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<IReadOnlyCollection<SiteDto>> ImportExistingSitesAsync(CancellationToken cancellationToken = default) => throw new NotSupportedException();
    }
}
