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
}
