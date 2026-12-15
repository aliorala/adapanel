using System.Xml.Linq;
using AdaPanel.Core.Common;
using AdaPanel.Core.Dtos.Sites;
using AdaPanel.Core.Dtos.Waf;
using AdaPanel.Core.Interfaces;
using AdaPanel.Infrastructure.Options;
using AdaPanel.Infrastructure.Services;
using AdaPanel.Infrastructure.Support;
using AdaPanel.Infrastructure.Waf;
using Xunit;

namespace AdaPanel.Infrastructure.Tests;

/// <summary>
/// Madde 51/52: hız sınırı rol yokken/bölüm kilitliyken YAZILMAZ (site 500.19 verirdi); 0 = kapalı ve
/// var olan sınır temizlenir; "dakikada 1"e sessiz çevirme yok.
/// </summary>
public sealed class WafRateLimitTests : IDisposable
{
    private readonly string kok = Path.Combine(Path.GetTempPath(), "waf-rate-" + Guid.NewGuid().ToString("N"));
    private readonly string siteYolu;

    public WafRateLimitTests()
    {
        siteYolu = Path.Combine(kok, "site");
        Directory.CreateDirectory(siteYolu);
    }

    public void Dispose()
    {
        try { Directory.Delete(kok, true); } catch (IOException) { }
    }

    private WafService Kur(DynamicIpSecurityState durum) => new(
        new SabitSite(siteYolu),
        new ConcurrencyLock(),
        new JsonFileStore(Microsoft.Extensions.Options.Options.Create(new PanelRuntimeOptions { DataRoot = kok })),
        _ => durum);

    private string WebConfig => Path.Combine(siteYolu, "web.config");

    [Theory]
    [InlineData(DynamicIpSecurityState.RoleMissing, "security.rate_limit_role_missing")]
    [InlineData(DynamicIpSecurityState.Locked, "security.rate_limit_section_locked")]
    [InlineData(DynamicIpSecurityState.Unknown, "security.rate_limit_unmeasured")]
    public async Task Rol_yok_kilitli_ya_da_olculemezse_web_config_YAZILMAZ(DynamicIpSecurityState durum, string anahtar)
    {
        var hata = await Assert.ThrowsAsync<AppException>(() =>
            Kur(durum).SetRateLimitAsync("s", new SetSiteRateLimitRequest { RequestsPerMinute = 120 }));

        Assert.Equal(anahtar, hata.MessageKey);
        Assert.False(File.Exists(WebConfig));
    }

    [Fact]
    public async Task Yazilabilirse_istenen_deger_yazilir_ve_1e_cevrilmez()
    {
        await Kur(DynamicIpSecurityState.Writable).SetRateLimitAsync("s", new SetSiteRateLimitRequest { RequestsPerMinute = 240 });

        var kural = XDocument.Load(WebConfig).Descendants("denyByRequestRate").Single();
        Assert.Equal("240", (string?)kural.Attribute("maxRequests"));
    }

    [Fact]
    public async Task Sifir_var_olan_siniri_temizler_ve_rol_yokken_bile_calisir()
    {
        await Kur(DynamicIpSecurityState.Writable).SetRateLimitAsync("s", new SetSiteRateLimitRequest { RequestsPerMinute = 240 });

        await Kur(DynamicIpSecurityState.RoleMissing).SetRateLimitAsync("s", new SetSiteRateLimitRequest { RequestsPerMinute = 0 });

        Assert.Empty(XDocument.Load(WebConfig).Descendants("dynamicIpSecurity"));
    }

    [Fact]
    public async Task Sifir_yoneticinin_kendi_dynamicIpSecurity_ayarina_dokunmaz()
    {
        File.WriteAllText(WebConfig,
            "<configuration><system.webServer><security><dynamicIpSecurity enableLoggingOnlyMode=\"true\">" +
            "<denyByConcurrentRequests enabled=\"true\" maxConcurrentRequests=\"5\" />" +
            "<denyByRequestRate enabled=\"true\" maxRequests=\"10\" requestIntervalInMilliseconds=\"60000\" />" +
            "</dynamicIpSecurity></security></system.webServer></configuration>");

        await Kur(DynamicIpSecurityState.Writable).SetRateLimitAsync("s", new SetSiteRateLimitRequest { RequestsPerMinute = 0 });

        var belge = XDocument.Load(WebConfig);
        Assert.Empty(belge.Descendants("denyByRequestRate"));
        Assert.Single(belge.Descendants("denyByConcurrentRequests"));
        Assert.Equal("true", (string?)belge.Descendants("dynamicIpSecurity").Single().Attribute("enableLoggingOnlyMode"));
    }

    [Fact]
    public async Task Negatif_deger_reddedilir()
    {
        var hata = await Assert.ThrowsAsync<AppException>(() =>
            Kur(DynamicIpSecurityState.Writable).SetRateLimitAsync("s", new SetSiteRateLimitRequest { RequestsPerMinute = -5 }));

        Assert.Equal("security.rate_limit_invalid", hata.MessageKey);
    }

    private static XDocument AppHost(bool bolumTanimli, bool modul, string? varsayilan, string? konum = null)
    {
        var bolum = bolumTanimli
            ? $"<section name=\"dynamicIpSecurity\"{(varsayilan is null ? "" : $" overrideModeDefault=\"{varsayilan}\"")} />"
            : string.Empty;
        var modulXml = modul ? "<add name=\"DynamicIpRestrictionModule\" image=\"x.dll\" />" : string.Empty;
        return XDocument.Parse(
            "<configuration><configSections><sectionGroup name=\"system.webServer\"><sectionGroup name=\"security\">" + bolum +
            "</sectionGroup></sectionGroup></configSections><system.webServer><globalModules>" + modulXml +
            "</globalModules></system.webServer>" + konum + "</configuration>");
    }

    [Fact]
    public void Kapi_rol_ve_kilit_durumlarini_ayirir()
    {
        Assert.Equal(DynamicIpSecurityState.RoleMissing, DynamicIpSecurityGate.Evaluate(AppHost(false, false, "Deny"), "s"));
        Assert.Equal(DynamicIpSecurityState.RoleMissing, DynamicIpSecurityGate.Evaluate(AppHost(true, false, "Allow"), "s"));
        Assert.Equal(DynamicIpSecurityState.Locked, DynamicIpSecurityGate.Evaluate(AppHost(true, true, "Deny"), "s"));
        Assert.Equal(DynamicIpSecurityState.Writable, DynamicIpSecurityGate.Evaluate(AppHost(true, true, "Allow"), "s"));
        Assert.Equal(DynamicIpSecurityState.Writable, DynamicIpSecurityGate.Evaluate(AppHost(true, true, null), "s"));
    }

    [Fact]
    public void Site_konumunda_Allow_kilidi_acar_Deny_kapatir()
    {
        const string izinli = "<location path=\"Benim Sitem\" overrideMode=\"Allow\"><system.webServer><security><dynamicIpSecurity /></security></system.webServer></location>";
        const string yasak = "<location path=\"Benim Sitem\" overrideMode=\"Deny\"><system.webServer><security><dynamicIpSecurity /></security></system.webServer></location>";

        Assert.Equal(DynamicIpSecurityState.Writable, DynamicIpSecurityGate.Evaluate(AppHost(true, true, "Deny", izinli), "benim sitem"));
        Assert.Equal(DynamicIpSecurityState.Locked, DynamicIpSecurityGate.Evaluate(AppHost(true, true, "Deny", izinli), "baska"));
        Assert.Equal(DynamicIpSecurityState.Locked, DynamicIpSecurityGate.Evaluate(AppHost(true, true, "Allow", yasak), "Benim Sitem"));
    }

    [Fact]
    public void Okunamayan_ya_da_bozuk_yapilandirma_Unknown_dur_ve_yok_dosya_RoleMissing()
    {
        var bozuk = Path.Combine(kok, "bozuk.config");
        File.WriteAllText(bozuk, "<configuration><oops>");

        Assert.Equal(DynamicIpSecurityState.Unknown, DynamicIpSecurityGate.Measure(bozuk, "s"));
        Assert.Equal(DynamicIpSecurityState.RoleMissing, DynamicIpSecurityGate.Measure(Path.Combine(kok, "yok.config"), "s"));
    }

    [Fact]
    public void Istek_DTOsunda_Burst_yok()
        => Assert.Null(typeof(SetSiteRateLimitRequest).GetProperty("Burst"));

    private sealed class SabitSite(string yol) : IIisSiteService
    {
        public Task<SiteDto> GetSiteAsync(string siteName, CancellationToken cancellationToken = default)
            => Task.FromResult(new SiteDto { Name = siteName, PhysicalPath = yol });
        public Task<IReadOnlyCollection<SiteDto>> GetSitesAsync(CancellationToken cancellationToken = default) => throw new NotSupportedException();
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
