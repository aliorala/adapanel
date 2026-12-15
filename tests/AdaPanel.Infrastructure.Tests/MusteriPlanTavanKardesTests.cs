using System.Security.Claims;
using AdaPanel.Api.Controllers;
using AdaPanel.Api.Security;
using AdaPanel.Core.Common;
using AdaPanel.Core.Dtos.Mail;
using AdaPanel.Core.Dtos.Sites;
using AdaPanel.Core.Dtos.Users;
using AdaPanel.Core.Interfaces;
using AdaPanel.Infrastructure.Options;
using AdaPanel.Infrastructure.Security;
using AdaPanel.Infrastructure.Services;
using AdaPanel.Infrastructure.Subscriptions;
using AdaPanel.Infrastructure.Support;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace AdaPanel.Infrastructure.Tests;

/// <summary>Kardeş yollar: WordPress klonu, belirsiz sahipte yönetici, yönetici plan mesajı, bitiş kuralı taraması.</summary>
public sealed class MusteriPlanTavanKardesTests : IDisposable
{
    private static readonly Guid Bayi = Guid.Parse("aaaaaaaa-1111-1111-1111-111111111111");
    private static readonly Guid MusteriA = Guid.Parse("cccccccc-3333-3333-3333-333333333333");
    private static readonly Guid MusteriB = Guid.Parse("dddddddd-4444-4444-4444-444444444444");
    private static readonly Guid Yonetici = Guid.Parse("ffffffff-6666-6666-6666-666666666666");

    private readonly string kok = Path.Combine(Path.GetTempPath(), "ada-kardes-" + Guid.NewGuid().ToString("N"));
    private readonly Tavan tavanlar = new();
    private readonly ServicePlanService planlar;
    private readonly CustomerScopeService kapsamlar;
    private readonly List<string> arac = [];

    public MusteriPlanTavanKardesTests()
    {
        Directory.CreateDirectory(kok);
        var store = new JsonFileStore(Microsoft.Extensions.Options.Options.Create(new PanelRuntimeOptions { DataRoot = kok }));
        planlar = new ServicePlanService(store);
        kapsamlar = new CustomerScopeService(store, planlar, tavanlar, new ResellerSiteAssignmentTests.KullanilmayanSiteServisi());
    }

    public void Dispose()
    {
        try { Directory.Delete(kok, recursive: true); } catch { /* en iyi caba */ }
    }

    private static ClaimsPrincipal Kullanici(Guid id, string rol) => new(new ClaimsIdentity(
        [new Claim(ClaimTypes.NameIdentifier, id.ToString()), new Claim(ClaimTypes.Role, rol)], "test"));

    private sealed class Tavan : IResellerQuotaService
    {
        private readonly Dictionary<Guid, ResellerQuotaDto> k = [];
        public void Ata(Guid id, int s, int d) => k[id] = new ResellerQuotaDto { ResellerId = id, MaxSites = s, MaxDiskMb = d };
        public Task<ResellerQuotaDto?> GetQuotaAsync(Guid id, CancellationToken ct = default) => Task.FromResult(k.TryGetValue(id, out var v) ? v : null);
        public Task<ResellerQuotaDto> SetQuotaAsync(Guid id, ResellerQuotaRequest r, CancellationToken ct = default) => throw new NotSupportedException();
        public Task RemoveQuotaAsync(Guid id, CancellationToken ct = default) => throw new NotSupportedException();
    }

    // ---------------- 1) WordPress klonu: bayinin kendi sitesi = SitesController ile aynı hesap + kilit ----------------

    private async Task<ActionResult<AdaPanel.Core.Dtos.Common.ApiResponse<WordPressCloneResultDto>>> KlonlaAsync()
    {
        var araclar = MailServerIdentityTests.IdentityProxy.Make<IWordPressToolkitService>((metot, _) =>
        {
            arac.Add(metot);
            return Task.FromResult(new WordPressCloneResultDto { TargetSiteName = "b1-staging", TargetUrl = "http://s.test" });
        });
        var siteler = MailServerIdentityTests.IdentityProxy.Make<IIisSiteService>((metot, _) => metot switch
        {
            nameof(IIisSiteService.GetSitesAsync) => Task.FromResult<IReadOnlyCollection<SiteDto>>([]),
            nameof(IIisSiteService.GetSiteAsync) => Task.FromException<SiteDto>(new AppException("sites.not_found", 404, 404)),
            _ => throw new NotSupportedException(metot)
        });
        var posta = MailServerIdentityTests.IdentityProxy.Make<IMailService>((metot, _) => Task.FromResult(new MailWorkspaceDto()));
        var servisler = new ServiceCollection().AddSingleton<IResellerQuotaService>(tavanlar).BuildServiceProvider();
        var denetleyici = new WordPressController(araclar, kapsamlar, new RecordingAuditService())
        {
            ControllerContext = new ControllerContext
            {
                HttpContext = new DefaultHttpContext { User = Kullanici(Bayi, "Reseller"), RequestServices = servisler }
            }
        };
        return await denetleyici.CloneAsync("b1", new CloneWordPressRequest { TargetSiteName = "b1-staging", TargetHostName = "staging.b1.test" },
            siteler, posta, NullLogger<WordPressController>.Instance, CancellationToken.None);
    }

    [Fact]
    public async Task Bayinin_kendi_sitesinin_klonu_dagitilan_payla_birlikte_tavani_asamaz_ve_klon_BASLAMAZ()
    {
        tavanlar.Ata(Bayi, 10, 100_000);
        await kapsamlar.SetOwnerAsync(MusteriA, Bayi);
        await kapsamlar.SetScopeAsync(MusteriA, [], 9, 900);
        await kapsamlar.SetScopeAsync(Bayi, ["b1"], 0, 0); // 9 + 1 + klon 1 = 11 > 10

        var hata = await Assert.ThrowsAsync<AppException>(KlonlaAsync);

        Assert.Equal("reseller.site_quota_exceeded", hata.MessageKey);
        Assert.DoesNotContain(nameof(IWordPressToolkitService.CloneAsync), arac);
    }

    [Fact]
    public async Task Tavana_sigan_klon_gecer_kapsama_yazilir_ve_bayi_kilidi_SERBEST_kalir()
    {
        tavanlar.Ata(Bayi, 10, 100_000);
        await kapsamlar.SetOwnerAsync(MusteriA, Bayi);
        await kapsamlar.SetScopeAsync(MusteriA, [], 7, 700);
        await kapsamlar.SetScopeAsync(Bayi, ["b1"], 0, 0);

        await KlonlaAsync();

        Assert.Contains(nameof(IWordPressToolkitService.CloneAsync), arac);
        Assert.Contains("b1-staging", await kapsamlar.GetAssignedSitesAsync(Bayi));
        using var kilit = await ResellerQuotaGuard.EnterAsync(Bayi, new CancellationTokenSource(2000).Token); // kilitli kalsaydi zaman asimi
    }

    // ---------------- 4) belirsiz sahip: yönetici çalışır, kiracı kapalı ----------------

    private async Task Belirsiz()
    {
        await kapsamlar.SetOwnerAsync(MusteriA, Bayi);
        await kapsamlar.SetOwnerAsync(MusteriB, Guid.NewGuid());
        await kapsamlar.SetScopeAsync(MusteriA, ["ortak"], 5, 500);
        await kapsamlar.SetScopeAsync(MusteriB, ["ortak"], 5, 500);
    }

    [Fact]
    public async Task Belirsiz_sahipte_YONETICI_sahipsiz_gecer_BAYI_ve_MUSTERI_kapali_kalir()
    {
        await Belirsiz();

        Assert.Null(await CustomerAccess.ResolveSiteOwnerForActorAsync(kapsamlar, Kullanici(Yonetici, "Administrator"), "ortak", default));
        foreach (var rol in new[] { "Reseller", "Customer" })
        {
            var hata = await Assert.ThrowsAsync<AppException>(
                () => CustomerAccess.ResolveSiteOwnerForActorAsync(kapsamlar, Kullanici(Bayi, rol), "ortak", default));
            Assert.Equal("sites.owner_ambiguous", hata.MessageKey);
        }
    }

    [Fact]
    public async Task Belirsiz_sahipte_disk_kapisi_yonetici_icin_gecer_kiraci_icin_kapanir()
    {
        var guard = MailServerIdentityTests.IdentityProxy.Make<IPanelWriteQuotaGuard>((_, _) =>
            Task.FromException(new AppException("sites.owner_ambiguous", 409, 409, "ortak")));
        HttpContext Baglam(string rol) => new DefaultHttpContext
        {
            User = Kullanici(Bayi, rol),
            RequestServices = new ServiceCollection().AddSingleton(guard).BuildServiceProvider()
        };

        await DiskQuotaGate.EnsureForSiteAsync(Baglam("Administrator"), "ortak", 0, default);
        await DiskQuotaGate.EnsureForCopyAsync(Baglam("Administrator"), "ortak", default);
        await Assert.ThrowsAsync<AppException>(() => DiskQuotaGate.EnsureForSiteAsync(Baglam("Customer"), "ortak", 0, default));
        await Assert.ThrowsAsync<AppException>(() => DiskQuotaGate.EnsureForCopyAsync(Baglam("Reseller"), "ortak", default));
    }

    private sealed class Gunluk : ILogger<CustomerScopeService>
    {
        public List<LogLevel> Seviyeler { get; } = [];
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => true;
        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter) => Seviyeler.Add(logLevel);
    }

    [Fact]
    public async Task Belirsiz_sahip_GUNLUGE_uyari_yazar()
    {
        var gunluk = new Gunluk();
        var store = new JsonFileStore(Microsoft.Extensions.Options.Options.Create(new PanelRuntimeOptions { DataRoot = kok }));
        var servis = new CustomerScopeService(store, planlar, tavanlar, new ResellerSiteAssignmentTests.KullanilmayanSiteServisi(), gunluk);
        await servis.SetScopeAsync(MusteriA, ["ortak"], 5, 500);
        await servis.SetScopeAsync(MusteriB, ["ortak"], 5, 500);

        await Assert.ThrowsAsync<AppException>(() => servis.GetSiteOwnerUserIdAsync("ortak"));

        Assert.Contains(LogLevel.Warning, gunluk.Seviyeler);
    }

    // ---------------- 5) yönetici plan büyütürken: bayi adı + sınır, yöneticiye ----------------

    [Fact]
    public async Task Yonetici_plan_buyutunce_takildigi_BAYIYI_ve_siniri_gorur_bayi_metni_degil()
    {
        tavanlar.Ata(Bayi, 10, 100_000);
        var plan = await planlar.CreatePlanAsync(new ServicePlanRequest { Name = "P", MaxSites = 3, MaxDiskMb = 100 });
        foreach (var m in new[] { MusteriA, MusteriB })
        {
            await kapsamlar.SetOwnerAsync(m, Bayi);
            await kapsamlar.SetPlanAsync(m, plan.Id);
        }

        var denetleyici = new ServicePlansController(planlar, tavanlar, kapsamlar, new RecordingAuditService())
        {
            ControllerContext = new ControllerContext { HttpContext = new DefaultHttpContext { User = Kullanici(Yonetici, "Administrator") } }
        };
        var hata = await Assert.ThrowsAsync<AppException>(
            () => denetleyici.UpdateAsync(plan.Id, new ServicePlanRequest { Name = "P", MaxSites = 8, MaxDiskMb = 100 }, default));

        Assert.Equal("plans.exceeds_reseller_quota", hata.MessageKey);
        Assert.Contains(Bayi.ToString("N"), hata.Details);
        Assert.Contains("sites 10", hata.Details);
    }

    // ---------------- 6) bitiş karşılaştırması tek kaynak ----------------

    [Fact]
    public void Abonelik_bitisi_SubscriptionExpiry_disinda_ham_karsilastirilmaz()
    {
        var depo = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", ".."));
        var desen = new System.Text.RegularExpressions.Regex(@"ExpiresAtUtc[^;\n]*?(<=|>=|<|>)\s*(DateTime|now)", System.Text.RegularExpressions.RegexOptions.IgnoreCase);
        var ihlaller = new List<string>();
        foreach (var klasor in new[] { "AdaPanel.Api", "AdaPanel.Infrastructure", "AdaPanel.Core" })
        {
            foreach (var dosya in Directory.EnumerateFiles(Path.Combine(depo, "src", klasor), "*.cs", SearchOption.AllDirectories)
                         .Where(d => !d.Contains($"{Path.DirectorySeparatorChar}obj{Path.DirectorySeparatorChar}") && !d.Contains($"{Path.DirectorySeparatorChar}bin{Path.DirectorySeparatorChar}") && !d.Contains("Migrations")))
            {
                var ad = Path.GetFileName(dosya);
                if (ad is "SubscriptionExpiry.cs") continue;
                // Abonelik dışı bitişler (API anahtarı, güvenlik duvarı, lisans, banlı IP...) bu kuralın konusu değil.
                if (!File.ReadAllText(dosya).Contains("CustomerScope")) continue;
                foreach (var satir in File.ReadAllLines(dosya))
                    if (desen.IsMatch(satir) && !satir.Contains("apiToken", StringComparison.OrdinalIgnoreCase) && !satir.TrimStart().StartsWith("//") && !satir.TrimStart().StartsWith("///"))
                        ihlaller.Add($"{ad}: {satir.Trim()}");
            }
        }

        Assert.Empty(ihlaller);
    }
}
