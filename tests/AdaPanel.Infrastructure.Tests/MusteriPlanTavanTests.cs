using System.Reflection;
using System.Security.Claims;
using AdaPanel.Api.Controllers;
using AdaPanel.Core.Common;
using AdaPanel.Core.Dtos.Common;
using AdaPanel.Core.Dtos.Mail;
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
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace AdaPanel.Infrastructure.Tests;

/// <summary>
/// Müşteri/plan/bayi tavanı mantık hataları (58, 60, 62, 63, 64, 65). Gerçek kapsam servisi, gerçek plan
/// servisi, gerçek <see cref="UserManagementService"/> ve gerçek denetleyiciler; yalnız tavan deposu ve
/// IIS/posta sahte.
/// </summary>
public sealed class MusteriPlanTavanTests : IDisposable
{
    private static readonly Guid Bayi = Guid.Parse("aaaaaaaa-1111-1111-1111-111111111111");
    private static readonly Guid OtekiBayi = Guid.Parse("bbbbbbbb-2222-2222-2222-222222222222");
    private static readonly Guid MusteriA = Guid.Parse("cccccccc-3333-3333-3333-333333333333");
    private static readonly Guid MusteriB = Guid.Parse("dddddddd-4444-4444-4444-444444444444");
    private static readonly Guid MusteriC = Guid.Parse("eeeeeeee-5555-5555-5555-555555555555");
    private static readonly Guid Yonetici = Guid.Parse("ffffffff-6666-6666-6666-666666666666");

    private readonly string kok = Path.Combine(Path.GetTempPath(), "ada-musteri-plan-" + Guid.NewGuid().ToString("N"));
    private readonly JsonFileStore store;
    private readonly ServicePlanService planlar;
    private readonly Tavanlar tavanlar = new();
    private readonly CustomerScopeService kapsamlar;
    private readonly PlanLimitsW2bTests.DurumluSiteler siteler;
    private readonly List<string> postaCagrilari = [];

    public MusteriPlanTavanTests()
    {
        Directory.CreateDirectory(kok);
        store = new JsonFileStore(Microsoft.Extensions.Options.Options.Create(new PanelRuntimeOptions { DataRoot = kok }));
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

    private async Task<ServicePlanDto> PlanAsync(string ad, int site, int disk, Guid? sahip = null, int ftp = 0, int trafik = 0, int gun = 0)
        => await planlar.CreatePlanAsync(
            new ServicePlanRequest { Name = ad, MaxSites = site, MaxDiskMb = disk, MaxFtpUsers = ftp, MaxTrafficGbPerMonth = trafik, ValidityDays = gun }, sahip);

    private async Task MusteriKurAsync(Guid id, Guid bayi, int site = 0, int disk = 0)
    {
        await kapsamlar.SetOwnerAsync(id, bayi);
        await kapsamlar.SetScopeAsync(id, [], site, disk);
    }

    // =============================================================================================
    // 58 -- bayinin KENDI sitesi, musterilere dagitilan payla birlikte tavani asamaz
    // =============================================================================================

    [Fact]
    public async Task Bayi_kendi_sitesini_acarken_musterilere_dagitilan_pay_da_sayilir()
    {
        tavanlar.Ata(Bayi, 10, 100_000);
        await MusteriKurAsync(MusteriA, Bayi, site: 9, disk: 900);
        await kapsamlar.SetScopeAsync(Bayi, ["b1"], 0, 0); // 9 dagitilmis + 1 kendi = 10

        // Eski kod yalniz bayinin KENDI sitesine (1) bakiyordu: 1 < 10 -> gecerdi.
        var hata = await Assert.ThrowsAsync<AppException>(() => EnsureSiteQuotaCagir(Bayi, "Reseller"));
        Assert.Equal("reseller.site_quota_exceeded", hata.MessageKey);
    }

    [Fact]
    public async Task Bayi_kendi_sitesi_tavana_sigiyorsa_acilir()
    {
        tavanlar.Ata(Bayi, 10, 100_000);
        await MusteriKurAsync(MusteriA, Bayi, site: 8, disk: 800);
        await kapsamlar.SetScopeAsync(Bayi, ["b1"], 0, 0); // 8 + 1 + yeni 1 = 10

        await EnsureSiteQuotaCagir(Bayi, "Reseller");
    }

    [Fact]
    public async Task Tavani_zaten_asmis_bayinin_mevcut_musterisi_bozulmaz_yalniz_YENI_artis_reddedilir()
    {
        // Tavan sonradan dusuruldu: dagitilan 12 > tavan 10. Mevcut hesaplar dokunulmaz.
        tavanlar.Ata(Bayi, 10, 100_000);
        await MusteriKurAsync(MusteriA, Bayi, site: 6, disk: 600);
        await MusteriKurAsync(MusteriB, Bayi, site: 6, disk: 600);

        // payi AYNI birakan (yeniden kaydetme / ayni plani yeniden baglama) gecer
        await ResellerQuotaGuard.EnsureAllocationFitsAsync(tavanlar, kapsamlar, Bayi, MusteriA, 6, 600);
        // payi KUCULTEN gecer
        await ResellerQuotaGuard.EnsureAllocationFitsAsync(tavanlar, kapsamlar, Bayi, MusteriA, 3, 300);
        // payi BUYUTEN reddedilir
        var hata = await Assert.ThrowsAsync<AppException>(
            () => ResellerQuotaGuard.EnsureAllocationFitsAsync(tavanlar, kapsamlar, Bayi, MusteriA, 7, 600));
        Assert.Equal("reseller.site_quota_exceeded", hata.MessageKey);
        // yeni musteri reddedilir
        await Assert.ThrowsAsync<AppException>(
            () => ResellerQuotaGuard.EnsureAllocationFitsAsync(tavanlar, kapsamlar, Bayi, Guid.NewGuid(), 1, 100));
        // ve bayi kendi yeni sitesini acamaz
        await Assert.ThrowsAsync<AppException>(() => ResellerQuotaGuard.EnsureOwnSiteFitsAsync(tavanlar, kapsamlar, Bayi));
    }

    private async Task EnsureSiteQuotaCagir(Guid id, string rol)
    {
        var servisler = new ServiceCollection().AddSingleton<IResellerQuotaService>(tavanlar).BuildServiceProvider();
        var denetleyici = new SitesController(null!, null!, null!, null!, kapsamlar, null!, null!, null!, null!, null!, null!, null!,
            NullLogger<SitesController>.Instance)
        {
            ControllerContext = new ControllerContext
            {
                HttpContext = new DefaultHttpContext { User = Kullanici(id, rol), RequestServices = servisler }
            }
        };
        var metot = typeof(SitesController).GetMethod("EnsureSiteQuotaAsync", BindingFlags.Instance | BindingFlags.NonPublic)!;
        try
        {
            await (Task)metot.Invoke(denetleyici, [CancellationToken.None])!;
        }
        catch (TargetInvocationException hata) when (hata.InnerException is not null)
        {
            System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(hata.InnerException).Throw();
        }
    }

    // =============================================================================================
    // 62 -- plan buyutulunce tavan asilmaz (plan bir BAGdir)
    // =============================================================================================

    private ServicePlansController PlanDenetleyici(Guid id, string rol) => new(planlar, tavanlar, kapsamlar, new RecordingAuditService())
    {
        ControllerContext = new ControllerContext { HttpContext = new DefaultHttpContext { User = Kullanici(id, rol) } }
    };

    private async Task<ServicePlanDto> BagliPlanKurAsync(int planSite, Guid? sahip, params Guid[] musteriler)
    {
        var plan = await PlanAsync("Bagli", planSite, 1000, sahip);
        foreach (var musteri in musteriler)
        {
            await kapsamlar.SetOwnerAsync(musteri, Bayi);
            await kapsamlar.SetPlanAsync(musteri, plan.Id);
        }

        return plan;
    }

    [Fact]
    public async Task Bayinin_plani_buyutulunce_bagli_musterilerin_toplami_tavani_asamaz()
    {
        tavanlar.Ata(Bayi, 10, 100_000);
        var plan = await BagliPlanKurAsync(3, Bayi, MusteriA, MusteriB); // 3 + 3 = 6

        // 6 -> 12 sitelik toplam: tavan 10. Plan tavana TEK BASINA sigiyor (EnsurePlanFits gecer) ama toplam asilir.
        var hata = await Assert.ThrowsAsync<AppException>(() => PlanDenetleyici(Bayi, "Reseller")
            .UpdateAsync(plan.Id, new ServicePlanRequest { Name = "Bagli", MaxSites = 6, MaxDiskMb = 1000 }, default));
        Assert.Equal("reseller.site_quota_exceeded", hata.MessageKey);
        Assert.Equal(3, (await planlar.GetPlanAsync(plan.Id))!.MaxSites); // plan DEGISMEDI
        Assert.Equal(3, (await kapsamlar.GetScopeAsync(MusteriA)).MaxSites);

        // 5 + 5 = 10 sigar
        await PlanDenetleyici(Bayi, "Reseller")
            .UpdateAsync(plan.Id, new ServicePlanRequest { Name = "Bagli", MaxSites = 5, MaxDiskMb = 1000 }, default);
        Assert.Equal(5, (await kapsamlar.GetScopeAsync(MusteriB)).MaxSites);
    }

    [Fact]
    public async Task Yonetici_sistem_planini_buyutunce_bayinin_tavani_da_korunur()
    {
        tavanlar.Ata(Bayi, 10, 100_000);
        var sistem = await BagliPlanKurAsync(3, null, MusteriA, MusteriB);

        await Assert.ThrowsAsync<AppException>(() => PlanDenetleyici(Yonetici, "Administrator")
            .UpdateAsync(sistem.Id, new ServicePlanRequest { Name = "Bagli", MaxSites = 8, MaxDiskMb = 1000 }, default));
        Assert.Equal(3, (await planlar.GetPlanAsync(sistem.Id))!.MaxSites);
    }

    [Fact]
    public async Task Tavani_asmis_bayide_plan_kucultme_ve_ayni_birakma_serbest_buyutme_reddedilir()
    {
        var plan = await BagliPlanKurAsync(3, Bayi, MusteriA, MusteriB); // toplam 6
        tavanlar.Ata(Bayi, 4, 100_000); // tavan sonradan 4'e dustu: 6 > 4

        // ayni deger: mevcut hesaplar BOZULMAZ
        await PlanDenetleyici(Bayi, "Reseller")
            .UpdateAsync(plan.Id, new ServicePlanRequest { Name = "Bagli (yeni ad)", MaxSites = 3, MaxDiskMb = 1000 }, default);
        // kucultme
        await PlanDenetleyici(Bayi, "Reseller")
            .UpdateAsync(plan.Id, new ServicePlanRequest { Name = "Bagli", MaxSites = 2, MaxDiskMb = 1000 }, default);
        Assert.Equal(2, (await kapsamlar.GetScopeAsync(MusteriA)).MaxSites);

        // buyutme (2 -> 3) hala tavanin (4) uzerinde: reddedilir
        await Assert.ThrowsAsync<AppException>(() => PlanDenetleyici(Bayi, "Reseller")
            .UpdateAsync(plan.Id, new ServicePlanRequest { Name = "Bagli", MaxSites = 3, MaxDiskMb = 1000 }, default));
    }

    [Fact]
    public async Task Baska_bayinin_musterilerini_etkilemeyen_plan_guncellemesi_tavana_takilmaz()
    {
        tavanlar.Ata(OtekiBayi, 1, 10); // ilgisiz, cok dar tavan
        var plan = await BagliPlanKurAsync(3, null, MusteriA);

        await PlanDenetleyici(Yonetici, "Administrator")
            .UpdateAsync(plan.Id, new ServicePlanRequest { Name = "Bagli", MaxSites = 50, MaxDiskMb = 1000 }, default); // Bayi'nin tavani yok
    }

    // =============================================================================================
    // Eszamanlilik -- iki istek tavanin son payini birlikte alamaz
    // =============================================================================================

    private sealed class SahteDayatma : ISubscriptionEnforcementService
    {
        public Task<SubscriptionUsageDto> GetUsageAsync(Guid userId, CancellationToken cancellationToken = default)
            => Task.FromResult(new SubscriptionUsageDto { UserId = userId });

        public Task<IReadOnlyCollection<SubscriptionEnforcementChangeDto>> EnforceAllAsync(CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task SuspendAsync(Guid userId, string reason, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task ResumeAsync(Guid userId, CancellationToken cancellationToken = default) => throw new NotSupportedException();
    }

    [Fact]
    public async Task Eszamanli_plan_baglama_istekleri_tavani_birlikte_asamaz()
    {
        tavanlar.Ata(Bayi, 10, 100_000);
        var plan = await PlanAsync("Dort", 4, 1000, Bayi);
        Guid[] musteriler = [MusteriA, MusteriB, MusteriC];
        foreach (var musteri in musteriler)
        {
            await kapsamlar.SetOwnerAsync(musteri, Bayi);
            await kapsamlar.SetScopeAsync(musteri, [], 1, 100);
        }

        // 3 musteri x 4 = 12 > 10; paylar 1+1+1 iken her istek tek basina "sigar". Kilit yoksa HEPSI gecer.
        var sonuclar = await Task.WhenAll(musteriler.Select(async musteri =>
        {
            var denetleyici = new SubscriptionsController(new SahteDayatma(), kapsamlar, planlar, tavanlar, new RecordingAuditService())
            {
                ControllerContext = new ControllerContext { HttpContext = new DefaultHttpContext { User = Kullanici(Bayi, "Reseller") } }
            };
            try
            {
                await denetleyici.SetPlanAsync(musteri, new SetSubscriptionPlanRequest { PlanId = plan.Id }, default);
                return true;
            }
            catch (AppException)
            {
                return false;
            }
        }));

        var bagli = 0;
        foreach (var musteri in musteriler)
        {
            if ((await kapsamlar.GetScopeAsync(musteri)).IsPlanManaged) bagli++;
        }

        Assert.Equal(bagli, sonuclar.Count(basarili => basarili));
        // 4 + 1 + 1 = 6 (ilk) ; 4 + 4 + 1 = 9 (ikinci) ; 4 + 4 + 4 = 12 > 10 -> ucuncu REDDEDILIR.
        Assert.Equal(2, bagli);
    }

    // =============================================================================================
    // 63 -- site iki kapsamda olunca sahip belirlenir ya da KAPATILIR
    // =============================================================================================

    [Fact]
    public async Task Site_bayi_ve_musterisinin_kapsamindaysa_sahip_MUSTERIDIR_dosya_sirasindan_bagimsiz()
    {
        // Bayi kaydi dosyada ONCE yazilir (eski kod ilk gordugunu donduruyordu: bayi).
        await kapsamlar.SetScopeAsync(Bayi, ["ortak.test"], 0, 0);
        await MusteriKurAsync(MusteriA, Bayi);
        await kapsamlar.SetScopeAsync(MusteriA, ["ortak.test"], 5, 500);

        Assert.Equal(MusteriA, await kapsamlar.GetSiteOwnerUserIdAsync("ortak.test"));
    }

    [Fact]
    public async Task Site_iki_ILGISIZ_hesabin_kapsamindaysa_sahip_TAHMIN_EDILMEZ_islem_kapanir()
    {
        await MusteriKurAsync(MusteriA, Bayi);
        await MusteriKurAsync(MusteriB, OtekiBayi);
        await kapsamlar.SetScopeAsync(MusteriA, ["ortak.test"], 5, 500);
        await kapsamlar.SetScopeAsync(MusteriB, ["ortak.test"], 5, 500);

        var hata = await Assert.ThrowsAsync<AppException>(() => kapsamlar.GetSiteOwnerUserIdAsync("ortak.test"));
        Assert.Equal("sites.owner_ambiguous", hata.MessageKey);
        Assert.Equal(409, hata.HttpStatusCode);
    }

    [Fact]
    public async Task Ayni_bayinin_iki_musterisi_ayni_siteyi_tasiyorsa_belirsizdir()
    {
        await MusteriKurAsync(MusteriA, Bayi);
        await MusteriKurAsync(MusteriB, Bayi);
        await kapsamlar.SetScopeAsync(MusteriA, ["ortak.test"], 5, 500);
        await kapsamlar.SetScopeAsync(MusteriB, ["ortak.test"], 5, 500);
        await kapsamlar.SetScopeAsync(Bayi, ["ortak.test"], 0, 0);

        await Assert.ThrowsAsync<AppException>(() => kapsamlar.GetSiteOwnerUserIdAsync("ortak.test"));
    }

    [Fact]
    public async Task Tek_sahipli_ve_sahipsiz_site_eskisi_gibi_cozulur()
    {
        await MusteriKurAsync(MusteriA, Bayi);
        await kapsamlar.SetScopeAsync(MusteriA, ["tek.test"], 5, 500);

        Assert.Equal(MusteriA, await kapsamlar.GetSiteOwnerUserIdAsync("tek.test"));
        Assert.Null(await kapsamlar.GetSiteOwnerUserIdAsync("sahipsiz.test"));
    }

    // =============================================================================================
    // 64 -- bayi, musterinin posta kotasini atlayamaz
    // =============================================================================================

    private MailController PostaDenetleyici(Guid id, string rol, int mevcutKutu)
    {
        var posta = MailServerIdentityTests.IdentityProxy.Make<IMailService>((metot, args) =>
        {
            postaCagrilari.Add(metot);
            return metot switch
            {
                nameof(IMailService.GetWorkspaceAsync) => Task.FromResult(new MailWorkspaceDto
                {
                    Accounts = Enumerable.Range(0, mevcutKutu).Select(_ => new MailAccountDto()).ToArray(),
                    AccountsMeasured = true
                }),
                _ => Task.FromResult(new MailWorkspaceDto())
            };
        });
        return new MailController(posta, null!, kapsamlar, null!, new AskiDenetimKaydiDurustlukTests.YakalayanDenetim())
        {
            ControllerContext = new ControllerContext
            {
                HttpContext = new DefaultHttpContext { User = Kullanici(id, rol), RequestServices = new ServiceCollection().BuildServiceProvider() }
            }
        };
    }

    private async Task PostaMusterisiKurAsync(int kutuKotasi)
    {
        siteler.Ekle("a.test", "Started");
        await kapsamlar.SetOwnerAsync(MusteriA, Bayi);
        await kapsamlar.SetScopeAsync(MusteriA, ["a.test"], 5, 500);
        await kapsamlar.SetExtraLimitsAsync(MusteriA, 0, kutuKotasi, 0);
    }

    [Fact]
    public async Task Bayi_musterisinin_alan_adinda_kutu_acarken_MUSTERI_kotasi_uygulanir()
    {
        await PostaMusterisiKurAsync(kutuKotasi: 2);

        // Musterinin kotasi 2 ve zaten 2 kutu var: bayi kotayi atlayarak 3. kutuyu acamaz.
        var hata = await Assert.ThrowsAsync<AppException>(() => PostaDenetleyici(Bayi, "Reseller", mevcutKutu: 2)
            .CreateAccountAsync(new CreateMailAccountRequest { Domain = "a.test", Address = "yeni", Password = "123456" }, default));

        Assert.Equal("mail.mailbox_quota_exceeded", hata.MessageKey);
        Assert.DoesNotContain(nameof(IMailService.CreateAccountAsync), postaCagrilari);
    }

    [Fact]
    public async Task Bayi_musterinin_kotasi_bosken_kutu_acabilir()
    {
        await PostaMusterisiKurAsync(kutuKotasi: 3);

        // Kota denetimi gecer ve posta servisine ULASILIR (sonraki adimlar bu testte sahte oldugu icin patlayabilir).
        try
        {
            await PostaDenetleyici(Bayi, "Reseller", mevcutKutu: 2)
                .CreateAccountAsync(new CreateMailAccountRequest { Domain = "a.test", Address = "yeni", Password = "123456" }, default);
        }
        catch (AppException hata) when (hata.MessageKey == "mail.mailbox_quota_exceeded")
        {
            throw;
        }
        catch
        {
            // kota sonrasi adimlar (denetim/postmaster) bu testin konusu degil
        }

        Assert.Contains(nameof(IMailService.CreateAccountAsync), postaCagrilari);
    }

    [Fact]
    public async Task Musteri_kendi_kotasina_eskisi_gibi_takilir_ve_yonetici_sinirsizdir()
    {
        await PostaMusterisiKurAsync(kutuKotasi: 2);

        await Assert.ThrowsAsync<AppException>(() => PostaDenetleyici(MusteriA, "Customer", mevcutKutu: 2)
            .CreateAccountAsync(new CreateMailAccountRequest { Domain = "a.test", Address = "yeni", Password = "123456" }, default));

        postaCagrilari.Clear();
        try
        {
            await PostaDenetleyici(Yonetici, "Administrator", mevcutKutu: 5)
                .CreateAccountAsync(new CreateMailAccountRequest { Domain = "a.test", Address = "yeni", Password = "123456" }, default);
        }
        catch (AppException hata) when (hata.MessageKey == "mail.mailbox_quota_exceeded")
        {
            throw;
        }
        catch
        {
        }

        Assert.Contains(nameof(IMailService.CreateAccountAsync), postaCagrilari);
    }

    // =============================================================================================
    // 60 + 65 -- plana bagli musteri: limitlerin kaynagi plan; olustururken plan BAGI kurulur
    // =============================================================================================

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

    private static UpdateUserRequest Guncelleme(int site, int disk, int db, int posta, int gorev) => new()
    {
        Email = "musteri@ornek.test",
        Role = nameof(UserRole.Customer),
        IsActive = true,
        MaxSites = site,
        MaxDiskMb = disk,
        MaxDatabases = db,
        MaxMailboxes = posta,
        MaxScheduledTasks = gorev
    };

    [Fact]
    public async Task Plana_bagli_musterinin_limit_alani_degistirilirse_kayit_REDDEDILIR_sessizce_yutulmaz()
    {
        using var k = KullanicilariKur();
        var plan = await planlar.CreatePlanAsync(new ServicePlanRequest
        {
            Name = "Paket", MaxSites = 3, MaxDiskMb = 300, MaxDatabases = 2, MaxMailboxes = 4, MaxScheduledTasks = 5
        });
        await kapsamlar.SetPlanAsync(k.MusteriId, plan.Id);

        var hata = await Assert.ThrowsAsync<AppException>(() =>
            k.Servis.UpdateUserAsync(k.MusteriId, Guncelleme(99, 300, 2, 4, 5), k.YoneticiId, "127.0.0.1"));

        Assert.Equal("users.limits_plan_managed", hata.MessageKey);
        Assert.Equal(3, (await kapsamlar.GetScopeAsync(k.MusteriId)).MaxSites);
    }

    [Fact]
    public async Task Plana_bagli_musteri_planin_degerleriyle_kaydedilebilir_ve_ozet_PLANI_soyler()
    {
        using var k = KullanicilariKur();
        var plan = await planlar.CreatePlanAsync(new ServicePlanRequest
        {
            Name = "Paket", MaxSites = 3, MaxDiskMb = 300, MaxDatabases = 2, MaxMailboxes = 4, MaxScheduledTasks = 5
        });
        await kapsamlar.SetPlanAsync(k.MusteriId, plan.Id);

        var sonuc = await k.Servis.UpdateUserAsync(k.MusteriId, Guncelleme(3, 300, 2, 4, 5), k.YoneticiId, "127.0.0.1");

        Assert.Equal(plan.Id, sonuc.PlanId);
        Assert.Equal("Paket", sonuc.PlanName);
        var liste = await k.Servis.GetUsersAsync(k.YoneticiId);
        Assert.Equal("Paket", liste.Single(satir => satir.Id == k.MusteriId).PlanName);
    }

    [Fact]
    public async Task Plana_bagli_OLMAYAN_musterinin_limitleri_eskisi_gibi_degisir()
    {
        using var k = KullanicilariKur();

        var sonuc = await k.Servis.UpdateUserAsync(k.MusteriId, Guncelleme(7, 700, 1, 1, 1), k.YoneticiId, "127.0.0.1");

        Assert.Equal(7, sonuc.MaxSites);
        Assert.Equal(string.Empty, sonuc.PlanId);
    }

    [Fact]
    public async Task Silinmis_plana_bagli_musteri_kilitlenmez_son_degerler_duzenlenebilir()
    {
        using var k = KullanicilariKur();
        var plan = await planlar.CreatePlanAsync(new ServicePlanRequest { Name = "Gecici", MaxSites = 3, MaxDiskMb = 300 });
        await kapsamlar.SetPlanAsync(k.MusteriId, plan.Id);
        await planlar.DeletePlanAsync(plan.Id);

        var sonuc = await k.Servis.UpdateUserAsync(k.MusteriId, Guncelleme(9, 900, 0, 0, 0), k.YoneticiId, "127.0.0.1");

        Assert.Equal(9, sonuc.MaxSites);
    }

    private static CreateUserRequest Olustur(string ad, string? planId, int site = 0, int disk = 0) => new()
    {
        UserName = ad,
        Email = ad + "@ornek.test",
        Password = "CokGuvenliParola-123",
        Role = nameof(UserRole.Customer),
        PlanId = planId,
        MaxSites = site,
        MaxDiskMb = disk
    };

    [Fact]
    public async Task Musteri_olustururken_plan_BAGI_kurulur_ve_planin_BUTUN_siniri_uygulanir()
    {
        using var k = KullanicilariKur();
        var plan = await PlanAsync("Tam", 3, 300, ftp: 2, trafik: 5, gun: 10);

        // istekteki limitler (0 = sinirsiz) plani EZMEZ
        var sonuc = await k.Servis.CreateUserAsync(Olustur("yeni1", plan.Id), k.YoneticiId, "127.0.0.1");

        var kapsam = await kapsamlar.GetScopeAsync(sonuc.Id);
        Assert.True(kapsam.IsPlanManaged);
        Assert.Equal(plan.Id, kapsam.PlanId);
        Assert.Equal(3, kapsam.MaxSites);
        Assert.Equal(300, kapsam.MaxDiskMb);
        Assert.Equal(2, kapsam.MaxFtpUsers);
        Assert.Equal(5, kapsam.MaxTrafficGbPerMonth);
        Assert.Equal(SubscriptionExpiry.TodayStoredValue(DateTime.UtcNow).AddDays(10), kapsam.ExpiresAtUtc);
        Assert.Equal(plan.Id, sonuc.PlanId);
    }

    [Fact]
    public async Task Planin_tavani_asan_siniri_bayinin_musteri_olusturmasini_REDDEDER_ve_kayit_birakmaz()
    {
        using var k = KullanicilariKur();
        tavanlar.Ata(k.BayiId, 5, 100_000);
        var buyuk = await PlanAsync("Buyuk", 6, 600); // sistem plani
        var kullaniciSayisi = await k.Db.Users.CountAsync();

        var hata = await Assert.ThrowsAsync<AppException>(() =>
            k.Servis.CreateUserAsync(Olustur("yeni2", buyuk.Id), k.BayiId, "127.0.0.1"));

        Assert.Equal("reseller.site_quota_exceeded", hata.MessageKey);
        Assert.Equal(kullaniciSayisi, await k.Db.Users.CountAsync());
    }

    [Fact]
    public async Task Bayi_musteri_olustururken_BASKA_bayinin_planini_kullanamaz()
    {
        using var k = KullanicilariKur();
        var yabanci = await PlanAsync("Rakip", 2, 200, OtekiBayi);

        var hata = await Assert.ThrowsAsync<AppException>(() =>
            k.Servis.CreateUserAsync(Olustur("yeni3", yabanci.Id), k.BayiId, "127.0.0.1"));

        Assert.Equal("users.forbidden", hata.MessageKey);
    }

    [Fact]
    public async Task Olmayan_plan_ve_musteri_olmayan_rol_icin_plan_reddedilir()
    {
        using var k = KullanicilariKur();

        var yok = await Assert.ThrowsAsync<AppException>(() =>
            k.Servis.CreateUserAsync(Olustur("yeni4", "yok-boyle-plan"), k.YoneticiId, "127.0.0.1"));
        Assert.Equal("plans.not_found", yok.MessageKey);

        var plan = await PlanAsync("P", 1, 100);
        var rol = Olustur("yeni5", plan.Id);
        var operatorIstegi = new CreateUserRequest
        {
            UserName = rol.UserName, Email = rol.Email, Password = rol.Password, Role = nameof(UserRole.Operator), PlanId = plan.Id
        };
        var uygunsuz = await Assert.ThrowsAsync<AppException>(() =>
            k.Servis.CreateUserAsync(operatorIstegi, k.YoneticiId, "127.0.0.1"));
        Assert.Equal("users.plan_not_applicable", uygunsuz.MessageKey);
    }

    [Fact]
    public async Task Plansiz_olusturma_eskisi_gibi_ozel_limitlerle_calisir()
    {
        using var k = KullanicilariKur();

        var sonuc = await k.Servis.CreateUserAsync(Olustur("yeni6", null, site: 4, disk: 400), k.YoneticiId, "127.0.0.1");

        var kapsam = await kapsamlar.GetScopeAsync(sonuc.Id);
        Assert.False(kapsam.IsPlanManaged);
        Assert.Equal(4, kapsam.MaxSites);
        Assert.Null(kapsam.ExpiresAtUtc);
    }

    // =============================================================================================

    private sealed class Tavanlar : IResellerQuotaService
    {
        private readonly Dictionary<Guid, ResellerQuotaDto> kayitlar = [];

        public void Ata(Guid id, int site, int disk) =>
            kayitlar[id] = new ResellerQuotaDto { ResellerId = id, MaxSites = site, MaxDiskMb = disk };

        public Task<ResellerQuotaDto?> GetQuotaAsync(Guid resellerId, CancellationToken cancellationToken = default)
            => Task.FromResult(kayitlar.TryGetValue(resellerId, out var kayit) ? kayit : null);

        public Task<ResellerQuotaDto> SetQuotaAsync(Guid resellerId, ResellerQuotaRequest request, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task RemoveQuotaAsync(Guid resellerId, CancellationToken cancellationToken = default) => throw new NotSupportedException();
    }
}
