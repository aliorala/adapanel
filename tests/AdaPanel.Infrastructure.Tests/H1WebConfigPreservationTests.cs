using System.Reflection;
using System.Text;
using System.Xml.Linq;
using AdaPanel.Core.Common;
using AdaPanel.Core.Dtos.Sites;
using AdaPanel.Core.Interfaces;
using AdaPanel.Infrastructure.Iis;
using AdaPanel.Infrastructure.Options;
using AdaPanel.Infrastructure.Services;
using AdaPanel.Infrastructure.Support;
using Microsoft.Extensions.Options;
using Xunit;

namespace AdaPanel.Infrastructure.Tests;

/// <summary>H1-13: barındırma ayarı ekranı gerçek web.config'i gösterir; kayıt elle yazılmış öğeleri silmez.</summary>
public sealed class H1WebConfigPreservationTests : IDisposable
{
    private const string Realistic = """
        <?xml version="1.0" encoding="utf-8"?>
        <configuration>
          <!-- musteri notu: dokunmayin -->
          <appSettings><add key="x" value="y" /></appSettings>
          <system.webServer>
            <rewrite><rules><rule name="Wp" stopProcessing="true"><match url=".*" /><action type="Rewrite" url="index.php" /></rule></rules></rewrite>
            <handlers><add name="php" path="*.php" verb="*" modules="FastCgiModule" scriptProcessor="C:\php\php-cgi.exe" resourceType="Either" /></handlers>
            <httpProtocol><customHeaders><add name="X-Custom" value="1" /><remove name="X-Powered-By" /></customHeaders></httpProtocol>
            <defaultDocument><files><clear /><add value="home.php" /></files></defaultDocument>
            <staticContent><mimeMap fileExtension=".webmanifest" mimeType="application/manifest+json" /></staticContent>
            <httpErrors errorMode="DetailedLocalOnly"><error statusCode="404" path="/404.php" responseMode="ExecuteURL" /></httpErrors>
          </system.webServer>
          <location path="admin"><system.webServer><security><authentication><anonymousAuthentication enabled="false" /></authentication></security></system.webServer></location>
        </configuration>
        """;

    private readonly string root = Path.Combine(Path.GetTempPath(), "adapanel-h1-13-" + Guid.NewGuid().ToString("N"));
    private string SiteRoot => Path.Combine(root, "site");
    private string Config => Path.Combine(SiteRoot, "web.config");
    public H1WebConfigPreservationTests() => Directory.CreateDirectory(SiteRoot);
    public void Dispose() { try { Directory.Delete(root, true); } catch { } }

    public class Fake : DispatchProxy
    {
        public Func<MethodInfo, object?[]?, object?>? Handler { get; set; }
        protected override object? Invoke(MethodInfo? method, object?[]? args) => Handler!(method!, args);
    }

    private SiteHostingSettingsService Service()
    {
        var options = Microsoft.Extensions.Options.Options.Create(new PanelRuntimeOptions { DataRoot = Path.Combine(root, "data") });
        var iis = DispatchProxy.Create<IIisSiteService, Fake>();
        ((Fake)(object)iis).Handler = (m, _) => m.Name == "GetSiteAsync"
            ? Task.FromResult(new SiteDto { Name = "site.test", PhysicalPath = SiteRoot })
            : throw new InvalidOperationException(m.Name);
        return new SiteHostingSettingsService(iis, DispatchProxy.Create<IComponentBootstrapper, Fake>(), DispatchProxy.Create<ISchedulerService, Fake>(),
            options, new ConcurrencyLock(), new JsonFileStore(options))
        {
            IisLimitsWriter = (_, _, _) => { },
            WebConfigurationProbe = _ => null
        };
    }

    private static UpdateSiteHostingSettingsRequest AsRequest(SiteHostingSettingsDto d) => new()
    {
        MaximumBandwidthBytesPerSecond = d.MaximumBandwidthBytesPerSecond,
        MaximumConnections = d.MaximumConnections,
        DeniedIpAddresses = d.DeniedIpAddresses,
        RedirectUrl = d.RedirectUrl,
        DirectoryBrowsingEnabled = d.DirectoryBrowsingEnabled,
        DefaultDocuments = d.DefaultDocuments,
        DetailedErrorsEnabled = d.DetailedErrorsEnabled,
        StaticCompressionEnabled = d.StaticCompressionEnabled,
        DynamicCompressionEnabled = d.DynamicCompressionEnabled,
        MaximumUploadBytes = d.MaximumUploadBytes,
        HotlinkProtectionEnabled = d.HotlinkProtectionEnabled,
        AllowedReferrerHosts = d.AllowedReferrerHosts,
        ProtectedExtensions = d.ProtectedExtensions,
        CustomErrorPages = d.CustomErrorPages,
        MimeTypes = d.MimeTypes,
        HstsEnabled = d.HstsEnabled,
        HstsMaxAgeSeconds = d.HstsMaxAgeSeconds,
        HstsIncludeSubDomains = d.HstsIncludeSubDomains,
        HstsPreload = d.HstsPreload
    };

    private static void AssertHandmadePreserved(XDocument document)
    {
        var text = document.ToString(SaveOptions.DisableFormatting);
        Assert.Contains("musteri notu", text);
        Assert.Contains("name=\"Wp\"", text);
        Assert.Contains("FastCgiModule", text);
        Assert.Contains("X-Custom", text);
        Assert.Contains("name=\"X-Powered-By\"", text);
        Assert.Contains("home.php", text);
        Assert.Contains(".webmanifest", text);
        Assert.Contains("/404.php", text);
        Assert.Contains("anonymousAuthentication", text);
        Assert.Contains("appSettings", text);
    }

    [Fact]
    public async Task Ekran_acilista_mevcut_web_config_degerlerini_gosterir()
    {
        File.WriteAllText(Config, Realistic);
        var shown = await Service().GetAsync("site.test");
        Assert.False(shown.WebConfigReadFailed);
        Assert.Equal(["home.php"], shown.DefaultDocuments);
        Assert.Contains(shown.MimeTypes, mime => mime.Extension == ".webmanifest");
        Assert.Contains(shown.CustomErrorPages, page => page.StatusCode == 404 && page.Path == "/404.php");
    }

    [Fact]
    public async Task Degismeden_kaydet_dosyaya_hic_dokunmaz_degisen_grup_digerlerini_silmez()
    {
        File.WriteAllText(Config, Realistic);
        var before = File.ReadAllBytes(Config);
        var service = Service();
        var shown = await service.GetAsync("site.test");

        await service.UpdateAsync("site.test", AsRequest(shown));
        Assert.Equal(before, File.ReadAllBytes(Config)); // değişmeyen kayıt = bayt bayt aynı

        var request = AsRequest(shown);
        request.DirectoryBrowsingEnabled = true;
        await service.UpdateAsync("site.test", request);
        var after = XDocument.Load(Config);
        AssertHandmadePreserved(after);
        Assert.Equal("true", (string?)after.Root!.Element("system.webServer")!.Element("directoryBrowse")!.Attribute("enabled"));

        // kaydet-oku turu: ikinci turda da kaybolmaz
        var again = await service.GetAsync("site.test");
        Assert.True(again.DirectoryBrowsingEnabled);
        await service.UpdateAsync("site.test", AsRequest(again));
        AssertHandmadePreserved(XDocument.Load(Config));
    }

    [Fact]
    public async Task Yazmadan_once_tek_yedek_kopya_alinir()
    {
        File.WriteAllText(Config, Realistic);
        var service = Service();
        var request = AsRequest(await service.GetAsync("site.test"));
        request.DirectoryBrowsingEnabled = true;
        await service.UpdateAsync("site.test", request);
        var backups = Directory.GetFiles(Path.Combine(root, "data"), "*.web.config.bak", SearchOption.AllDirectories);
        var backup = Assert.Single(backups);
        Assert.Equal(Realistic, File.ReadAllText(backup));
    }

    [Fact]
    public async Task Bozuk_xml_okunamaz_gosterilir_ve_kayit_durur_dosya_degismez()
    {
        File.WriteAllText(Config, "<configuration><system.webServer>");
        var before = File.ReadAllBytes(Config);
        var service = Service();
        var shown = await service.GetAsync("site.test");
        Assert.True(shown.WebConfigReadFailed);
        Assert.NotEmpty(shown.WebConfigReadDetail);
        await Assert.ThrowsAsync<AppException>(() => service.UpdateAsync("site.test", AsRequest(shown)));
        Assert.Equal(before, File.ReadAllBytes(Config));
    }

    private const string IpAllowList = """
        <?xml version="1.0" encoding="utf-8"?>
        <configuration><system.webServer><security>
          <ipSecurity allowUnlisted="false"><add ipAddress="10.0.0.0" subnetMask="255.0.0.0" allowed="true" /><add ipAddress="1.2.3.4" allowed="false" /></ipSecurity>
        </security></system.webServer></configuration>
        """;

    [Fact]
    public async Task Ip_izin_listesi_kipi_ve_elle_yazilan_izin_girdileri_korunur()
    {
        File.WriteAllText(Config, IpAllowList);
        var service = Service();
        var shown = await service.GetAsync("site.test");
        Assert.True(shown.IpAllowListMode);
        Assert.Contains("10.0.0.0", shown.AllowedIpAddresses);
        var request = AsRequest(shown);
        request.DeniedIpAddresses = ["1.2.3.4", "5.6.7.8"];
        await service.UpdateAsync("site.test", request);
        var ip = XDocument.Load(Config).Descendants("ipSecurity").Single();
        Assert.Equal("false", (string?)ip.Attribute("allowUnlisted"));
        Assert.Contains(ip.Elements("add"), e => (string?)e.Attribute("ipAddress") == "10.0.0.0" && (string?)e.Attribute("subnetMask") == "255.0.0.0" && (string?)e.Attribute("allowed") == "true");
        Assert.Contains(ip.Elements("add"), e => (string?)e.Attribute("ipAddress") == "5.6.7.8" && (string?)e.Attribute("allowed") == "false");

        request.DeniedIpAddresses = ["5.6.7.8"];
        await service.UpdateAsync("site.test", request);
        ip = XDocument.Load(Config).Descendants("ipSecurity").Single();
        Assert.DoesNotContain(ip.Elements("add"), e => (string?)e.Attribute("ipAddress") == "1.2.3.4");
        Assert.Contains(ip.Elements("add"), e => (string?)e.Attribute("ipAddress") == "10.0.0.0");
    }

    [Fact]
    public async Task Hata_sayfasi_degisince_File_ve_Redirect_turu_error_dugumleri_korunur()
    {
        File.WriteAllText(Path.Combine(SiteRoot, "403.php"), "x");
        File.WriteAllText(Config, "<configuration><system.webServer><httpErrors><error statusCode=\"500\" path=\"C:\\err\\500.htm\" responseMode=\"File\" /><error statusCode=\"404\" path=\"/404.php\" responseMode=\"ExecuteURL\" /></httpErrors></system.webServer></configuration>");
        var service = Service();
        var request = AsRequest(await service.GetAsync("site.test"));
        request.CustomErrorPages = [.. request.CustomErrorPages, new SiteErrorPageDto { StatusCode = 403, Path = "/403.php" }];
        await service.UpdateAsync("site.test", request);
        var errors = XDocument.Load(Config).Descendants("error").ToArray();
        Assert.Contains(errors, e => (string?)e.Attribute("responseMode") == "File" && (string?)e.Attribute("statusCode") == "500");
        Assert.Contains(errors, e => (string?)e.Attribute("statusCode") == "403");
    }

    [Fact]
    public async Task Elle_yazilmis_sinir_disi_deger_dokunulmayan_grupta_kaydi_durdurmaz()
    {
        File.WriteAllText(Config, "<configuration><system.webServer><security><requestFiltering><requestLimits maxAllowedContentLength=\"500000\" /></requestFiltering></security></system.webServer></configuration>");
        var service = Service();
        var request = AsRequest(await service.GetAsync("site.test"));
        Assert.Equal(500000, request.MaximumUploadBytes);
        request.DirectoryBrowsingEnabled = true;
        await service.UpdateAsync("site.test", request);
        Assert.Equal("500000", (string?)XDocument.Load(Config).Descendants("requestLimits").Single().Attribute("maxAllowedContentLength"));
        request.MaximumUploadBytes = 100; // değiştirilen sınır dışı değer yine reddedilir
        await Assert.ThrowsAsync<AppException>(() => service.UpdateAsync("site.test", request));
    }

    [Fact]
    public async Task Yukleme_limitine_dokunulmadiysa_eski_ekran_degeri_dosyadakini_ezmez()
    {
        File.WriteAllText(Config, "<configuration><system.webServer><security><requestFiltering><requestLimits maxAllowedContentLength=\"209715200\" /></requestFiltering></security></system.webServer></configuration>");
        var service = Service();
        var request = AsRequest(await service.GetAsync("site.test"));
        // Ekran eski (64 MB) değeri taşıyor ama kullanıcı o alana dokunmadı: sunucudaki değer kalır.
        request.MaximumUploadBytes = 67_108_864;
        request.KeepMaximumUploadBytes = true;
        request.ExpectedWebConfigVersion = null;
        request.DirectoryBrowsingEnabled = true;
        var saved = await service.UpdateAsync("site.test", request);
        Assert.Equal("209715200", (string?)XDocument.Load(Config).Descendants("requestLimits").Single().Attribute("maxAllowedContentLength"));
        Assert.Equal(209_715_200, saved.MaximumUploadBytes);
    }

    [Fact]
    public async Task Ekran_acikken_dosya_baska_yerden_degistiyse_kayit_409_ile_durur()
    {
        File.WriteAllText(Config, Realistic);
        var service = Service();
        var shown = await service.GetAsync("site.test");
        File.WriteAllText(Config, Realistic.Replace("home.php", "baska.php"));
        var request = AsRequest(shown);
        request.ExpectedWebConfigVersion = shown.WebConfigVersion;
        request.DirectoryBrowsingEnabled = true;
        var error = await Assert.ThrowsAsync<AppException>(() => service.UpdateAsync("site.test", request));
        Assert.Equal(409, error.HttpStatusCode);
        Assert.Contains("baska.php", File.ReadAllText(Config));
    }

    [Fact]
    public async Task Yedek_ilk_ozgun_ve_son_olarak_iki_dosyadir()
    {
        File.WriteAllText(Config, Realistic);
        var service = Service();
        var request = AsRequest(await service.GetAsync("site.test"));
        request.DirectoryBrowsingEnabled = true;
        await service.UpdateAsync("site.test", request);
        var afterFirst = File.ReadAllText(Config);
        request.DirectoryBrowsingEnabled = false;
        await service.UpdateAsync("site.test", request);
        var orig = Assert.Single(Directory.GetFiles(Path.Combine(root, "data"), "*.bak.orig", SearchOption.AllDirectories));
        var last = Assert.Single(Directory.GetFiles(Path.Combine(root, "data"), "*.web.config.bak", SearchOption.AllDirectories));
        Assert.Equal(Realistic, File.ReadAllText(orig));
        Assert.Equal(afterFirst, File.ReadAllText(last));
    }

    [Fact]
    public async Task Site_silinince_web_config_yedekleri_de_temizlenir()
    {
        File.WriteAllText(Config, Realistic);
        var service = Service();
        var request = AsRequest(await service.GetAsync("site.test"));
        request.DirectoryBrowsingEnabled = true;
        await service.UpdateAsync("site.test", request);
        var backups = Directory.GetFiles(Path.Combine(root, "data"), "*.bak*", SearchOption.AllDirectories);
        Assert.NotEmpty(backups);
        try { await service.RemoveSiteAsync("site.test"); } catch (Exception) { /* sahte bağımlılıklar sonrasını desteklemeyebilir; temizlik ilk adımdır */ }
        Assert.All(backups, path => Assert.False(File.Exists(path), path));
    }
}

