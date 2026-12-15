using AdaPanel.Core.Dtos.Mail;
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
    public async Task Punycode_ve_Unicode_ayni_alan_sayilir()
    {
        var kapsam = Kapsam(Site("web-site", "www.bücher.example"));
        await kapsam.SetScopeAsync(Musteri, ["web-site"], 5, 1024);
        var izinli = (await kapsam.GetAllowedMailDomainsAsync(Musteri)).ToArray();
        Assert.Contains("xn--bcher-kva.example", izinli);
        Assert.Contains("bücher.example", izinli);

        var kapsam2 = Kapsam(Site("xn--bcher-kva.example", "www.bücher.example"));
        await kapsam2.SetScopeAsync(Musteri, ["xn--bcher-kva.example"], 5, 1024);
        Assert.Contains("xn--bcher-kva.example", await kapsam2.GetAllowedMailDomainsAsync(Musteri));   // ad bağlamayla (farklı yazımla) örtüşür
    }

    [Fact]
    public async Task Adi_gercek_alan_olup_yalniz_alt_alana_bagli_site_alanini_yitirmez()
    {
        var kapsam = Kapsam(Site("alan.com", "mail.alan.com", "blog.alan.com"));
        await kapsam.SetScopeAsync(Musteri, ["alan.com"], 5, 1024);
        Assert.Contains("alan.com", await kapsam.GetAllowedMailDomainsAsync(Musteri));
        // ... ama adı bağlamaların üst alanı OLMAYAN site (sahte IIS adı) yine daralır.
        var sahte = Kapsam(Site("web-alan.com", "mail.alan.com"));
        await sahte.SetScopeAsync(Musteri, ["web-alan.com"], 5, 1024);
        Assert.DoesNotContain("web-alan.com", await sahte.GetAllowedMailDomainsAsync(Musteri));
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

    [Fact]
    public void Sahte_alanin_kalintisi_adiyla_bildirilir_yalniz_sahteye_ozgu_kayit_silinir_gercek_alana_dokunulmaz()
    {
        const string sahte = "www.alan.com";
        var dns = new MailDnsDto
        {
            Domain = sahte,
            Records =
            [
                new() { Type = "MX", Host = "@", Value = "mail.www.alan.com", Priority = 10, Purpose = "mx" },
                new() { Type = "A", Host = "mail", Value = "203.0.113.5", Purpose = "a" },
                new() { Type = "TXT", Host = "@", Value = "v=spf1 mx a ip4:203.0.113.5 ~all", Purpose = "spf" },
                new() { Type = "TXT", Host = "_dmarc", Value = "v=DMARC1; p=quarantine; rua=mailto:postmaster@www.alan.com", Purpose = "dmarc" },
            ]
        };
        var bolge = new SiteDnsZoneDto
        {
            ZoneName = "alan.com",
            Records =
            [
                new() { Id = "1", Type = "MX", Host = "@", Value = "mail.www.alan.com", Priority = 10 },
                new() { Id = "2", Type = "A", Host = "mail", Value = "203.0.113.5" },
                new() { Id = "3", Type = "TXT", Host = "@", Value = "v=spf1 mx a ip4:203.0.113.5 ~all" },
                new() { Id = "4", Type = "TXT", Host = "_dmarc", Value = "v=DMARC1; p=quarantine; rua=mailto:postmaster@www.alan.com" },
                new() { Id = "5", Type = "MX", Host = "@", Value = "mail.alan.com", Priority = 10 },   // gerçek alanın MX'i
            ]
        };
        var (sil, kalinti) = MailDnsPublication.SplitFakeDomainRecords(dns, sahte, bolge);
        Assert.Equal(["1", "4"], sil.Select(r => r.Id).OrderBy(x => x).ToArray());
        Assert.Contains("A mail", kalinti);
        Assert.Contains("TXT @", kalinti);
        Assert.DoesNotContain(sil, r => r.Id is "2" or "3" or "5");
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
