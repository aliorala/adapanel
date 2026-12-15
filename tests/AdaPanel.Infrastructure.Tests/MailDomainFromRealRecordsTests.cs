using AdaPanel.Api.Controllers;
using AdaPanel.Core.Common;
using AdaPanel.Core.Dtos.Sites;
using AdaPanel.Core.Dtos.Users;
using AdaPanel.Core.Interfaces;
using AdaPanel.Infrastructure.Mail;
using AdaPanel.Infrastructure.Options;
using AdaPanel.Infrastructure.Security;
using AdaPanel.Infrastructure.Support;
using Xunit;

namespace AdaPanel.Infrastructure.Tests;

/// <summary>Maddeler 30/32/33: posta alanı IIS adından değil gerçek alan/bağlama kayıtlarından belirlenir.</summary>
public sealed class MailDomainFromRealRecordsTests : IDisposable
{
    private static readonly Guid Musteri = Guid.Parse("aaaaaaaa-1111-1111-1111-111111111111");
    private readonly string dataRoot = Path.Combine(Path.GetTempPath(), $"ada-maildom-{Guid.NewGuid():N}");

    private static SiteDto Site(string ad, params string[] hostlar) => new()
    {
        Name = ad,
        Bindings = hostlar.Select(host => new SiteBindingDto { Protocol = "http", HostName = host, Port = 80 }).ToArray()
    };

    [Fact]
    public void Iis_adi_degil_baglanan_gercek_alan_posta_alanidir()
    {
        Assert.Equal("adapanel.host", ResolveSite(Site("web-adapanel.host", "adapanel.host", "www.adapanel.host")));
        // Yalnız www ile bağlı: "www.alan" değil "alan".
        Assert.Equal("adapanel.host", ResolveSite(Site("web-adapanel.host", "www.adapanel.host")));
        // IIS adı alanın kendisiyse de aynı.
        Assert.Equal("ornek.com", ResolveSite(Site("ornek.com", "www.ornek.com")));
    }

    [Fact]
    public void Gercek_alan_yoksa_sahte_alan_uretilmez_ama_istekteki_gecerli_alan_kullanilir()
    {
        Assert.Equal(string.Empty, ResolveSite(Site("siteA")));
        Assert.Equal(string.Empty, ResolveSite(Site("siteA", "203.0.113.5")));
        // Bağlamasız ama adı gerçek alan olan site: DNS bölgesi de adından açıldığı için ad kullanılır (WebDomain ile aynı).
        Assert.Equal("ornek.com", ResolveSite(Site("ornek.com")));
        Assert.Equal("alan.com", ResolveSite(Site("siteA"), "www.alan.com"));
    }

    private static string ResolveSite(SiteDto site, string? istek = null) => SitesController.ResolveSiteMailDomain(site, istek);

    [Fact]
    public async Task Izinli_posta_alani_IIS_adini_degil_gercek_baglamayi_izler()
    {
        var kapsam = Kapsam(Site("web-adapanel.host", "adapanel.host", "www.adapanel.host"));
        await kapsam.SetScopeAsync(Musteri, ["web-adapanel.host"], 5, 1024);
        var izinli = (await kapsam.GetAllowedMailDomainsAsync(Musteri)).ToArray();
        Assert.Contains("adapanel.host", izinli);
        Assert.DoesNotContain("web-adapanel.host", izinli);
    }

    [Fact]
    public async Task Baglamasiz_site_ve_okunamayan_site_icin_ad_korunur()
    {
        var kapsam = Kapsam(Site("ornek.com"));   // bağlamasız: ad tek kaynak
        await kapsam.SetScopeAsync(Musteri, ["ornek.com", "kayip.com"], 5, 1024);   // kayip.com IIS'te okunamaz
        var izinli = (await kapsam.GetAllowedMailDomainsAsync(Musteri)).ToArray();
        Assert.Contains("ornek.com", izinli);
        Assert.Contains("kayip.com", izinli);
    }

    [Fact]
    public async Task Ad_baglamayla_ortusuyorsa_korunur()
    {
        var kapsam = Kapsam(Site("ornek.com", "www.ornek.com"));
        await kapsam.SetScopeAsync(Musteri, ["ornek.com"], 5, 1024);
        Assert.Contains("ornek.com", await kapsam.GetAllowedMailDomainsAsync(Musteri));
    }

    [Fact]
    public void Dns_kaydi_icin_yalniz_www_bagli_site_bulunur_belirsizse_hata()
    {
        var siteler = new[] { Site("web-adapanel.host", "www.adapanel.host"), Site("baska", "baska.com") };
        Assert.Equal("web-adapanel.host", MailService.ResolveManagedMailZoneSite(siteler, "adapanel.host").Name);
        Assert.Throws<AppException>(() => MailService.ResolveManagedMailZoneSite(siteler, "yok.com"));
        var cift = new[] { Site("a", "www.x.com"), Site("b", "www.x.com") };
        Assert.Throws<AppException>(() => MailService.ResolveManagedMailZoneSite(cift, "x.com"));
    }

    [Fact]
    public void Alt_alan_ust_bolgesi_IIS_adiyla_degil_gercek_alanla_bulunur()
    {
        var yeni = Site("blog-site", "blog.adapanel.host");
        var siteler = new[] { Site("web-adapanel.host", "adapanel.host", "www.adapanel.host"), Site("baska", "baska.com"), yeni };
        var ust = SitesController.FindParentZoneSite(siteler, yeni, "blog.adapanel.host");
        Assert.Equal(("web-adapanel.host", "adapanel.host"), ust);
        Assert.Null(SitesController.FindParentZoneSite(siteler, yeni, "blog.disarida.com"));
    }

    private CustomerScopeService Kapsam(params SiteDto[] siteler)
    {
        Directory.CreateDirectory(dataRoot);
        var store = new JsonFileStore(Microsoft.Extensions.Options.Options.Create(new PanelRuntimeOptions { DataRoot = dataRoot }));
        return new CustomerScopeService(store, new PlansizServis(), new TavansizServis(), new SiteServisi(siteler));
    }

    public void Dispose() { try { Directory.Delete(dataRoot, true); } catch { } }

    private sealed class PlansizServis : IServicePlanService
    {
        public Task<ServicePlanDto?> GetPlanAsync(string id, CancellationToken cancellationToken = default) => Task.FromResult<ServicePlanDto?>(null);
        public Task<IReadOnlyCollection<ServicePlanDto>> GetPlansAsync(CancellationToken cancellationToken = default) => Task.FromResult<IReadOnlyCollection<ServicePlanDto>>([]);
        public Task<ServicePlanDto> CreatePlanAsync(ServicePlanRequest request, Guid? ownerId = null, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<ServicePlanDto> UpdatePlanAsync(string id, ServicePlanRequest request, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task DeletePlanAsync(string id, CancellationToken cancellationToken = default) => throw new NotSupportedException();
    }

    private sealed class TavansizServis : IResellerQuotaService
    {
        public Task<ResellerQuotaDto?> GetQuotaAsync(Guid resellerId, CancellationToken cancellationToken = default) => Task.FromResult<ResellerQuotaDto?>(null);
        public Task<ResellerQuotaDto> SetQuotaAsync(Guid resellerId, ResellerQuotaRequest request, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task RemoveQuotaAsync(Guid resellerId, CancellationToken cancellationToken = default) => throw new NotSupportedException();
    }

    private sealed class SiteServisi(IReadOnlyCollection<SiteDto> siteler) : IIisSiteService
    {
        public Task<IReadOnlyCollection<SiteDto>> GetSitesAsync(CancellationToken cancellationToken = default) => Task.FromResult(siteler);
        public Task<SiteDto> GetSiteAsync(string siteName, CancellationToken cancellationToken = default)
            => siteler.FirstOrDefault(site => string.Equals(site.Name, siteName, StringComparison.OrdinalIgnoreCase)) is { } bulunan
                ? Task.FromResult(bulunan)
                : throw new AppException("sites.site_not_found", 404, 404);
        public Task<SiteDto> CreateSiteAsync(CreateSiteRequest request, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<SiteDto> UpdatePhysicalPathAsync(string siteName, string physicalPath, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task DeleteSiteAsync(string siteName, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<SiteDto> StartSiteAsync(string siteName, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<SiteDto> StopSiteAsync(string siteName, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<SiteDto> AddBindingAsync(string siteName, SiteBindingRequest request, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<SiteDto> RemoveBindingAsync(string siteName, RemoveSiteBindingRequest request, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<IReadOnlyCollection<SiteDto>> ImportExistingSitesAsync(CancellationToken cancellationToken = default) => throw new NotSupportedException();
    }
}
