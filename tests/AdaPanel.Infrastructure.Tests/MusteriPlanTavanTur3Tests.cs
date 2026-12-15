using System.Security.Claims;
using AdaPanel.Api.Controllers;
using AdaPanel.Core.Common;
using AdaPanel.Core.Dtos.Users;
using AdaPanel.Core.Entities;
using AdaPanel.Core.Enums;
using AdaPanel.Core.Interfaces;
using AdaPanel.Data.Persistence;
using AdaPanel.Infrastructure.Options;
using AdaPanel.Infrastructure.Security;
using AdaPanel.Infrastructure.Services;
using AdaPanel.Infrastructure.Subscriptions;
using AdaPanel.Infrastructure.Support;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace AdaPanel.Infrastructure.Tests;

/// <summary>Denetim 1. tur engelleri: plan bağını çözme/silme, plan kilidi, uç tarihler, sınırsız→sınırlı, yönetici yolları, kilit süresi.</summary>
public sealed class MusteriPlanTavanTur3Tests : IDisposable
{
    private static readonly Guid Bayi = Guid.Parse("aaaaaaaa-1111-1111-1111-111111111111");
    private static readonly Guid OtekiBayi = Guid.Parse("bbbbbbbb-2222-2222-2222-222222222222");
    private static readonly Guid MusteriA = Guid.Parse("cccccccc-3333-3333-3333-333333333333");
    private static readonly Guid MusteriB = Guid.Parse("dddddddd-4444-4444-4444-444444444444");
    private static readonly Guid MusteriC = Guid.Parse("eeeeeeee-5555-5555-5555-555555555555");
    private static readonly Guid Yonetici = Guid.Parse("ffffffff-6666-6666-6666-666666666666");

    private readonly string kok = Path.Combine(Path.GetTempPath(), "ada-tur3-" + Guid.NewGuid().ToString("N"));
    private readonly ServicePlanService planlar;
    private readonly Tavanlar tavanlar = new();
    private readonly CustomerScopeService kapsamlar;
    private readonly PlanLimitsW2bTests.DurumluSiteler siteler;

    public MusteriPlanTavanTur3Tests()
    {
        Directory.CreateDirectory(kok);
        var store = new JsonFileStore(Microsoft.Extensions.Options.Options.Create(new PanelRuntimeOptions { DataRoot = kok }));
        planlar = new ServicePlanService(store);
        siteler = new PlanLimitsW2bTests.DurumluSiteler(Path.Combine(kok, "siteler"));
        kapsamlar = new CustomerScopeService(store, planlar, tavanlar, siteler);
    }

    public void Dispose()
    {
        try { Directory.Delete(kok, recursive: true); } catch { /* en iyi caba */ }
    }

    private static ClaimsPrincipal Kullanici(Guid id, string rol) => new(new ClaimsIdentity(
        [new Claim(ClaimTypes.NameIdentifier, id.ToString()), new Claim(ClaimTypes.Role, rol)], "test"));

    private sealed class Tavanlar : IResellerQuotaService
    {
        private readonly Dictionary<Guid, ResellerQuotaDto> kayitlar = [];
        public void Ata(Guid id, int site, int disk) => kayitlar[id] = new ResellerQuotaDto { ResellerId = id, MaxSites = site, MaxDiskMb = disk };
        public Task<ResellerQuotaDto?> GetQuotaAsync(Guid resellerId, CancellationToken cancellationToken = default)
            => Task.FromResult(kayitlar.TryGetValue(resellerId, out var kayit) ? kayit : null);
        public Task<ResellerQuotaDto> SetQuotaAsync(Guid resellerId, ResellerQuotaRequest request, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task RemoveQuotaAsync(Guid resellerId, CancellationToken cancellationToken = default) => throw new NotSupportedException();
    }

    private sealed class SahteDayatma : ISubscriptionEnforcementService
    {
        public Task<SubscriptionUsageDto> GetUsageAsync(Guid userId, CancellationToken cancellationToken = default)
            => Task.FromResult(new SubscriptionUsageDto { UserId = userId });
        public Task<IReadOnlyCollection<SubscriptionEnforcementChangeDto>> EnforceAllAsync(CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task SuspendAsync(Guid userId, string reason, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task ResumeAsync(Guid userId, CancellationToken cancellationToken = default) => throw new NotSupportedException();
    }

    private SubscriptionsController AbonelikDenetleyici(Guid id, string rol) => new(new SahteDayatma(), kapsamlar, planlar, tavanlar, new RecordingAuditService())
    {
        ControllerContext = new ControllerContext { HttpContext = new DefaultHttpContext { User = Kullanici(id, rol) } }
    };

    private ServicePlansController PlanDenetleyici(Guid id, string rol) => new(planlar, tavanlar, kapsamlar, new RecordingAuditService())
    {
        ControllerContext = new ControllerContext { HttpContext = new DefaultHttpContext { User = Kullanici(id, rol) } }
    };

    private Task<ServicePlanDto> PlanAsync(string ad, int site, int disk, Guid? sahip = null)
        => planlar.CreatePlanAsync(new ServicePlanRequest { Name = ad, MaxSites = site, MaxDiskMb = disk, MaxFtpUsers = 3, MaxTrafficGbPerMonth = 7 }, sahip);

    private static ServicePlanRequest PlanIstegi(string ad, int site, int disk) => new() { Name = ad, MaxSites = site, MaxDiskMb = disk, MaxFtpUsers = 3, MaxTrafficGbPerMonth = 7 };

    private async Task MusteriKurAsync(Guid id, Guid bayi, int site, int disk)
    {
        await kapsamlar.SetOwnerAsync(id, bayi);
        await kapsamlar.SetScopeAsync(id, [], site, disk);
    }

    /// <summary>Tavan 10. A plana (5) bağlandı, plan sonra 1'e KÜÇÜLDÜ (etkin 1, kayıtta eski 5); B özel 5 + C özel 4 eklendi: toplam 1+5+4 = 10.</summary>
    private async Task<ServicePlanDto> KucultulmusPlanKurAsync()
    {
        tavanlar.Ata(Bayi, 10, 1_000_000);
        var plan = await PlanAsync("P", 5, 500, Bayi);
        await kapsamlar.SetOwnerAsync(MusteriA, Bayi);
        await kapsamlar.SetPlanAsync(MusteriA, plan.Id);
        await planlar.UpdatePlanAsync(plan.Id, PlanIstegi("P", 1, 100));
        await MusteriKurAsync(MusteriB, Bayi, 5, 500);
        await MusteriKurAsync(MusteriC, Bayi, 4, 400);
        return plan;
    }

    // ---------------- 1 + 2: bağı çözmek / planı silmek tavanı delmez ----------------

    [Fact]
    public async Task Plan_bagini_cozmek_o_an_gecerli_limitleri_yazar_toplam_DEGISMEZ_tavan_delinmez()
    {
        await KucultulmusPlanKurAsync();

        await AbonelikDenetleyici(Bayi, "Reseller").SetPlanAsync(MusteriA, new SetSubscriptionPlanRequest { PlanId = "" }, default);

        var a = await kapsamlar.GetScopeAsync(MusteriA);
        Assert.False(a.IsPlanManaged);
        Assert.Equal(1, a.MaxSites); // eski kayit degeri (5) degil, cozulmeden onceki etkin deger
        Assert.Equal(100, a.MaxDiskMb);
        Assert.Equal(3, a.MaxFtpUsers); // bagliyken olculen FTP siniri kayitta kalir
        Assert.Equal(7, a.MaxTrafficGbPerMonth);
        var toplam = (await kapsamlar.GetScopeAsync(MusteriA)).MaxSites + (await kapsamlar.GetScopeAsync(MusteriB)).MaxSites + (await kapsamlar.GetScopeAsync(MusteriC)).MaxSites;
        Assert.Equal(10, toplam);
    }

    [Fact]
    public async Task Plani_silmek_bagli_musterilere_o_an_gecerli_limitleri_yazar_toplam_DEGISMEZ()
    {
        var plan = await KucultulmusPlanKurAsync();

        await PlanDenetleyici(Yonetici, "Administrator").DeleteAsync(plan.Id, default);

        Assert.Null(await planlar.GetPlanAsync(plan.Id));
        var a = await kapsamlar.GetScopeAsync(MusteriA);
        Assert.Equal(1, a.MaxSites);
        Assert.Equal(100, a.MaxDiskMb);
        Assert.Equal(3, a.MaxFtpUsers);
        Assert.Equal(7, a.MaxTrafficGbPerMonth);
    }

    // ---------------- 3: plan kilidi (a: bağlama, b: oluştururken bağlama) ----------------

    [Fact]
    public async Task Baglama_denetim_ile_yazma_arasinda_plan_BUYUYEMEZ_plan_kilit_icinde_okunur()
    {
        tavanlar.Ata(Bayi, 6, 1_000_000);
        var plan = await PlanAsync("P3", 3, 300, Bayi);
        await MusteriKurAsync(MusteriA, Bayi, 1, 100);
        await MusteriKurAsync(MusteriB, Bayi, 1, 100);

        // Plani degistiren baska bir istek kilidi TUTUYOR (plan guncelleme ayni kilidi alir).
        var tutan = await ResellerQuotaGuard.EnterPlanAsync(plan.Id);
        var baglama = AbonelikDenetleyici(Bayi, "Reseller").SetPlanAsync(MusteriA, new SetSubscriptionPlanRequest { PlanId = plan.Id }, default);
        await Task.Delay(300);
        Assert.False(baglama.IsCompleted); // kilit yoksa eski (3) planla denetleyip yazardi
        await planlar.UpdatePlanAsync(plan.Id, PlanIstegi("P3", 9, 300));
        tutan.Dispose();

        var hata = await Assert.ThrowsAsync<AppException>(() => baglama);
        Assert.Equal("reseller.site_quota_exceeded", hata.MessageKey);
        Assert.False((await kapsamlar.GetScopeAsync(MusteriA)).IsPlanManaged);
    }

    [Fact]
    public async Task Musteri_olustururken_plan_KILIT_ICINDE_okunur_okuma_ile_yazma_arasinda_buyuyemez()
    {
        using var k = KullanicilariKur();
        tavanlar.Ata(k.BayiId, 5, 1_000_000);
        var plan = await PlanAsync("P4", 3, 300);

        var tutan = await ResellerQuotaGuard.EnterPlanAsync(plan.Id);
        var olustur = k.Servis.CreateUserAsync(Olustur("yeni3", plan.Id), k.BayiId, "127.0.0.1");
        await Task.Delay(300);
        Assert.False(olustur.IsCompleted);
        await planlar.UpdatePlanAsync(plan.Id, PlanIstegi("P4", 9, 300));
        tutan.Dispose();

        var hata = await Assert.ThrowsAsync<AppException>(() => olustur);
        Assert.Equal("reseller.site_quota_exceeded", hata.MessageKey);
        Assert.Equal(3, await k.Db.Users.CountAsync()); // yeni kullanici yazilmadi
    }

    // ---------------- 4: uç tarihler ----------------

    [Fact]
    public async Task Bitis_uc_degerleri_istisna_atmaz_ve_dogru_yonde_sonuclanir()
    {
        var simdi = DateTime.UtcNow;
        Assert.False(SubscriptionExpiry.IsExpired(DateTime.MaxValue, simdi));
        Assert.False(SubscriptionExpiry.IsExpired(new DateTime(9999, 12, 31, 0, 0, 0, DateTimeKind.Utc), simdi));
        Assert.False(SubscriptionExpiry.IsExpired(DateTime.SpecifyKind(DateTime.MaxValue, DateTimeKind.Unspecified), simdi));
        Assert.True(SubscriptionExpiry.IsExpired(DateTime.MinValue, simdi));
        Assert.Equal(DateTime.MaxValue.Date, SubscriptionExpiry.DateOf(DateTime.MaxValue));
        _ = SubscriptionExpiry.EndInstantUtc(DateTime.MaxValue);
        _ = SubscriptionExpiry.EndInstantUtc(DateTime.MinValue);
        Assert.Equal(DateTime.MaxValue.Date, SubscriptionExpiry.AddDaysClamped(DateTime.MaxValue.Date, 30));

        await kapsamlar.SetScopeAsync(MusteriA, [], 1, 1);
        await kapsamlar.SetExpiryAsync(MusteriA, new DateTime(9999, 12, 31, 0, 0, 0, DateTimeKind.Utc));
        Assert.False((await kapsamlar.GetScopeAsync(MusteriA)).IsExpired);
    }

    // ---------------- 6: sınırsızdan sınırlıya = azalış ----------------

    [Fact]
    public async Task Sinirsizdan_sayiya_indirmek_ARTIS_degildir_ama_sinirliden_sinirsiza_gecmek_artistir()
    {
        tavanlar.Ata(Bayi, 10, 1_000_000);
        await MusteriKurAsync(MusteriA, Bayi, 0, 0);
        await MusteriKurAsync(MusteriB, Bayi, 0, 0); // ikinci sinirsiz pay: eski kod buyuk "artis" gorup reddediyordu
        await MusteriKurAsync(MusteriC, Bayi, 2, 200);

        await ResellerQuotaGuard.EnsureAllocationFitsAsync(tavanlar, kapsamlar, Bayi, MusteriA, 3, 0);

        var hata = await Assert.ThrowsAsync<AppException>(
            () => ResellerQuotaGuard.EnsureAllocationFitsAsync(tavanlar, kapsamlar, Bayi, MusteriC, 0, 200));
        Assert.Equal("reseller.site_quota_exceeded", hata.MessageKey);
    }

    // ---------------- 7: belirsiz sahipte askı kalkınca site AÇILMAZ ----------------

    private sealed class Gunluk<T> : ILogger<T>
    {
        public List<LogLevel> Seviyeler { get; } = [];
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => true;
        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter) => Seviyeler.Add(logLevel);
    }

    [Fact]
    public async Task Ask_kalkarken_sahibi_BELIRSIZ_site_baslatilmaz_ve_uyari_yazilir()
    {
        var gunluk = new Gunluk<SubscriptionResourceSuspender>();
        var suspender = new SubscriptionResourceSuspender(kapsamlar, siteler, gunluk);
        await kapsamlar.SetScopeAsync(MusteriA, ["x.test"], 5, 100);
        await kapsamlar.SetScopeAsync(MusteriB, ["x.test"], 5, 100);
        await kapsamlar.SetScopeAsync(MusteriC, [], 5, 100); // askidaki musteri: site kendi kapsaminda degil
        siteler.Ekle("x.test", "Stopped");
        await kapsamlar.SetSuspensionStateAsync(MusteriC, new SubscriptionSuspensionState { OpenBefore = { "site:x.test" } }, default);

        await suspender.RestoreAsync(MusteriC, default);

        Assert.Equal("Stopped", siteler.Durum["x.test"]);
        Assert.Contains(LogLevel.Warning, gunluk.Seviyeler);
    }

    // ---------------- 8: yönetici de aynı tavan ve kilit ----------------

    [Fact]
    public async Task Yonetici_bayinin_musterisine_plan_baglarken_AYNI_tavana_takilir_ve_mesaj_yoneticiye_soyler()
    {
        tavanlar.Ata(Bayi, 6, 1_000_000);
        var plan = await PlanAsync("Buyuk", 9, 900);
        await MusteriKurAsync(MusteriA, Bayi, 1, 100);

        var hata = await Assert.ThrowsAsync<AppException>(
            () => AbonelikDenetleyici(Yonetici, "Administrator").SetPlanAsync(MusteriA, new SetSubscriptionPlanRequest { PlanId = plan.Id }, default));

        Assert.Equal("reseller.ceiling_exceeded_admin", hata.MessageKey);
        Assert.Contains(Bayi.ToString("N"), hata.Details);
        Assert.Contains("sites 6", hata.Details);
        Assert.False((await kapsamlar.GetScopeAsync(MusteriA)).IsPlanManaged);
    }

    [Fact]
    public async Task Yonetici_bayisiz_musteriye_plan_baglayabilir_tavan_yok()
    {
        var plan = await PlanAsync("Serbest", 9, 900);
        await kapsamlar.SetScopeAsync(MusteriA, [], 1, 1);

        await AbonelikDenetleyici(Yonetici, "Administrator").SetPlanAsync(MusteriA, new SetSubscriptionPlanRequest { PlanId = plan.Id }, default);

        Assert.True((await kapsamlar.GetScopeAsync(MusteriA)).IsPlanManaged);
    }

    [Fact]
    public async Task Yonetici_limit_verirken_ve_musteriyi_bayiye_devrederken_tavan_denetlenir_ve_kilit_alinir()
    {
        using var k = KullanicilariKur();
        tavanlar.Ata(k.BayiId, 5, 1_000_000);

        // devir + limit: sahibi k.BayiId olacak, 20 site tavani asar
        var asan = new UpdateUserRequest
        {
            Email = "musteri@ornek.test", Role = nameof(UserRole.Customer), IsActive = true, OwnerId = k.BayiId, MaxSites = 20, MaxDiskMb = 100
        };
        var hata = await Assert.ThrowsAsync<AppException>(() => k.Servis.UpdateUserAsync(k.MusteriId, asan, k.YoneticiId, "127.0.0.1"));
        Assert.Equal("reseller.ceiling_exceeded_admin", hata.MessageKey);
        Assert.Contains("bayi", hata.Details); // bayi ADI yoneticiye soylenir
        Assert.Contains("sites 5", hata.Details);
        Assert.Null(await kapsamlar.GetOwnerAsync(k.MusteriId)); // devir yazilmadi

        // tavana sigan istek ayni bayi kilidini ALIR: kilit tutuluyken bekler
        var tutan = await ResellerQuotaGuard.EnterAsync(k.BayiId);
        var sigan = new UpdateUserRequest
        {
            Email = "musteri@ornek.test", Role = nameof(UserRole.Customer), IsActive = true, OwnerId = k.BayiId, MaxSites = 2, MaxDiskMb = 100
        };
        var guncelle = k.Servis.UpdateUserAsync(k.MusteriId, sigan, k.YoneticiId, "127.0.0.1");
        await Task.Delay(300);
        Assert.False(guncelle.IsCompleted);
        tutan.Dispose();
        await guncelle;
        Assert.Equal(k.BayiId, await kapsamlar.GetOwnerAsync(k.MusteriId));
    }

    [Fact]
    public async Task Yonetici_bayinin_musterisini_tavani_asan_limitle_OLUSTURAMAZ()
    {
        using var k = KullanicilariKur();
        tavanlar.Ata(k.BayiId, 5, 1_000_000);
        var istek = Olustur("yeni4", null, site: 9, disk: 100, sahip: k.BayiId);

        var hata = await Assert.ThrowsAsync<AppException>(() => k.Servis.CreateUserAsync(istek, k.YoneticiId, "127.0.0.1"));

        Assert.Equal("reseller.ceiling_exceeded_admin", hata.MessageKey);
        Assert.Equal(3, await k.Db.Users.CountAsync());
    }

    // ---------------- 5 (sunucu): gönderilmeyen limit alanı karşılaştırılmaz ----------------

    [Fact]
    public async Task Gonderilmeyen_limit_alani_planli_musteride_409_vermez_plansizda_MEVCUT_deger_korunur()
    {
        using var k = KullanicilariKur();
        var plan = await PlanAsync("Paket", 3, 300);
        await kapsamlar.SetPlanAsync(k.MusteriId, plan.Id);
        var limitsiz = new UpdateUserRequest { Email = "musteri@ornek.test", Role = nameof(UserRole.Customer), IsActive = true };

        await k.Servis.UpdateUserAsync(k.MusteriId, limitsiz, k.YoneticiId, "127.0.0.1");
        Assert.True((await kapsamlar.GetScopeAsync(k.MusteriId)).IsPlanManaged);

        await kapsamlar.SetPlanAsync(k.MusteriId, "");
        await k.Servis.UpdateUserAsync(k.MusteriId, limitsiz, k.YoneticiId, "127.0.0.1");
        var kapsam = await kapsamlar.GetScopeAsync(k.MusteriId);
        Assert.Equal(3, kapsam.MaxSites);   // 0 (= sinirsiz) olmadi
        Assert.Equal(300, kapsam.MaxDiskMb);
    }

    // ---------------- 9: yönetici bayi hesabını düzenleyince bayinin kendi siteleri silinmez ----------------

    [Fact]
    public async Task Yonetici_bayi_hesabini_duzenleyince_bayinin_KENDI_site_kaydi_silinmez()
    {
        using var k = KullanicilariKur();
        await kapsamlar.SetScopeAsync(k.BayiId, ["b1.test"], 0, 0);

        await k.Servis.UpdateUserAsync(
            k.BayiId,
            new UpdateUserRequest { Email = "bayi@ornek.test", Role = nameof(UserRole.Reseller), IsActive = true },
            k.YoneticiId, "127.0.0.1");

        Assert.Contains("b1.test", await kapsamlar.GetAssignedSitesAsync(k.BayiId));
    }

    // ---------------- 10: kilit beklemesine süre sınırı ----------------

    [Fact]
    public async Task Kilit_beklemesi_SINIRLIDIR_dolunca_anlasilir_409_alir_asili_kalmaz()
    {
        var tutan = await ResellerQuotaGuard.EnterAsync(Bayi);
        var bekleyen = ResellerQuotaGuard.EnterAsync(Bayi, default, TimeSpan.FromMilliseconds(200));

        Assert.True(await Task.WhenAny(bekleyen, Task.Delay(5000)) == bekleyen, "bekleme sonsuza kadar surdu");
        var hata = await Assert.ThrowsAsync<AppException>(() => bekleyen);
        Assert.Equal("quota.busy", hata.MessageKey);
        Assert.Equal(409, hata.HttpStatusCode);
        tutan.Dispose();
    }

    [Fact]
    public async Task Cok_bayili_kilit_meşgul_kilidi_beklerken_ILGISIZ_bayiyi_BEKLETMEZ()
    {
        var tutan = await ResellerQuotaGuard.EnterAsync(OtekiBayi); // uzun suren klon
        var hepsi = ResellerQuotaGuard.EnterAllAsync([Bayi, OtekiBayi], default, TimeSpan.FromSeconds(4));
        await Task.Delay(400);

        // Bayi'nin kilidi, OtekiBayi'yi bekleyen istek tarafindan TUTULMAMALI
        using (await ResellerQuotaGuard.EnterAsync(Bayi, default, TimeSpan.FromMilliseconds(500)))
        {
            Assert.False(hepsi.IsCompleted);
        }

        tutan.Dispose();
        (await hepsi).Dispose();
    }

    [Fact]
    public async Task Cok_bayili_kilit_suresi_dolunca_409_verir_ve_aldiklarini_BIRAKIR()
    {
        var tutan = await ResellerQuotaGuard.EnterAsync(OtekiBayi);

        var hata = await Assert.ThrowsAsync<AppException>(
            () => ResellerQuotaGuard.EnterAllAsync([Bayi, OtekiBayi], default, TimeSpan.FromMilliseconds(300)));

        Assert.Equal("quota.busy", hata.MessageKey);
        using var serbest = await ResellerQuotaGuard.EnterAsync(Bayi, default, TimeSpan.FromMilliseconds(500));
        tutan.Dispose();
    }

    // ---------------- yardımcılar: SQLite'lı kullanıcı servisi ----------------

    private sealed class Kullanicilar : IDisposable
    {
        public required SqliteConnection Baglanti { get; init; }
        public required AdaPanelDbContext Db { get; init; }
        public required UserManagementService Servis { get; init; }
        public required Guid YoneticiId { get; init; }
        public required Guid BayiId { get; init; }
        public required Guid MusteriId { get; init; }

        public void Dispose()
        {
            Db.Dispose();
            Baglanti.Dispose();
        }
    }

    private Kullanicilar KullanicilariKur()
    {
        var baglanti = new SqliteConnection("Filename=:memory:");
        baglanti.Open();
        var db = new AdaPanelDbContext(new DbContextOptionsBuilder<AdaPanelDbContext>().UseSqlite(baglanti).Options);
        db.Database.EnsureCreated();
        PanelUser Yeni(string ad, UserRole rol) => new() { UserName = ad, Email = ad + "@ornek.test", Role = rol, PasswordHash = "x", IsActive = true };
        var yonetici = Yeni("yonetici", UserRole.Administrator);
        var bayi = Yeni("bayi", UserRole.Reseller);
        var musteri = Yeni("musteri", UserRole.Customer);
        db.Users.AddRange(yonetici, bayi, musteri);
        db.SaveChanges();

        var servis = new UserManagementService(
            db,
            new PasswordHasher<PanelUser>(),
            kapsamlar,
            new ThrowingNotificationService(),
            new ThrowingPreferencesService(),
            new ThrowingSecurityService(),
            NullLogger<UserManagementService>.Instance,
            new RecordingAuditService(),
            siteler,
            new ResellerSiteAssignmentTests.KullanilmayanDbSahiplik(),
            new ResellerSiteAssignmentTests.KullanilmayanZamanlayici(),
            new ResellerSiteAssignmentTests.KullanilmayanCascade(),
            new ThrowingApiTokenService(),
            new SahipsizSunucuSahibiServisi(),
            tavanlar,
            servicePlans: planlar);
        return new Kullanicilar { Baglanti = baglanti, Db = db, Servis = servis, YoneticiId = yonetici.Id, BayiId = bayi.Id, MusteriId = musteri.Id };
    }

    private static CreateUserRequest Olustur(string ad, string? planId, int site = 0, int disk = 0, Guid? sahip = null) => new()
    {
        UserName = ad,
        Email = ad + "@ornek.test",
        Password = "CokGuvenliParola-123",
        Role = nameof(UserRole.Customer),
        PlanId = planId,
        OwnerId = sahip,
        MaxSites = site,
        MaxDiskMb = disk
    };
}
