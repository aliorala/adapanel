using System.Reflection;
using AdaPanel.Core.Common;
using AdaPanel.Core.Dtos.Backup;
using AdaPanel.Core.Dtos.Sites;
using AdaPanel.Core.Dtos.Store;
using AdaPanel.Core.Interfaces;
using AdaPanel.Infrastructure.AppStore;
using AdaPanel.Infrastructure.Options;
using Microsoft.Extensions.Logging.Abstractions;
using System.IO.Compression;
using System.Net;
using Xunit;

namespace AdaPanel.Infrastructure.Tests;

/// <summary>H1-12: mağaza dolu siteyi uyarısız ezmez; "üstüne kur" yedeksiz başlamaz; plain-php phpinfo bırakmaz.</summary>
public sealed class H1AppStoreOverwriteTests : IDisposable
{
    private readonly string kok = Path.Combine(Path.GetTempPath(), "adapanel-h1-12-" + Guid.NewGuid().ToString("N"));
    private readonly string siteRoot;
    public H1AppStoreOverwriteTests() { siteRoot = Path.Combine(kok, "wwwroot"); Directory.CreateDirectory(siteRoot); }
    public void Dispose() { try { Directory.Delete(kok, true); } catch { } }

    public class Fake : DispatchProxy
    {
        public Func<MethodInfo, object?[]?, object?>? Handler { get; set; }
        protected override object? Invoke(MethodInfo? method, object?[]? args)
        {
            try { return Handler!(method!, args); }
            catch (Exception e) when (method!.ReturnType.IsGenericType)
            {
                var inner = method.ReturnType.GetGenericArguments()[0];
                return typeof(Task).GetMethod(nameof(Task.FromException), 1, [typeof(Exception)])!.MakeGenericMethod(inner).Invoke(null, [e]);
            }
        }
    }
    private static T Make<T>(Func<MethodInfo, object?[]?, object?> h) where T : class
    { var p = DispatchProxy.Create<T, Fake>(); ((Fake)(object)p).Handler = h; return p; }

    private (AppStoreService Service, List<BackupSiteRequest> Backups) Kur(bool backupFails = false, bool noBackupService = false, IHttpClientFactory? http = null, Func<string, CancellationToken, Task>? wordpress = null)
    {
        var backups = new List<BackupSiteRequest>();
        // Panelin PHP sitesine yazdığı handler: "üstüne kur" sonunda .php ölçümü bunu arar.
        var panelConfig = Path.Combine(siteRoot, "web.config");
        if (!File.Exists(panelConfig)) File.WriteAllText(panelConfig, "<configuration><system.webServer><handlers><add name=\"AdaPanel.Php.8\" path=\"*.php\" verb=\"*\" modules=\"FastCgiModule\" /></handlers></system.webServer></configuration>");
        var iis = Make<IIisSiteService>((m, a) => m.Name == nameof(IIisSiteService.GetSiteAsync)
            ? Task.FromResult(new SiteDto { Name = "s.test", PhysicalPath = siteRoot, ApplicationRootPath = siteRoot })
            : throw new NotSupportedException(m.Name));
        var backup = noBackupService ? null : Make<IBackupService>((m, a) =>
        {
            if (m.Name != nameof(IBackupService.BackupSiteAsync)) throw new NotSupportedException(m.Name);
            backups.Add((BackupSiteRequest)a![0]!);
            if (backupFails) throw new IOException("disk dolu");
            return Task.FromResult(new BackupRecordDto { Id = "b1", Path = Path.Combine(kok, "b1.zip"), Status = "created" });
        });
        var service = new AppStoreService(iis, http!, null!, null!, null!, null!,
            Microsoft.Extensions.Options.Options.Create(new PanelRuntimeOptions { DataRoot = kok }),
            NullLogger<AppStoreService>.Instance, backup) { PrepareWordPressFiles = wordpress };
        return (service, backups);
    }

    private static InstallAppTemplateRequest Req(bool clean) => new() { TemplateId = "plain-php", SiteName = "s.test", CleanInstall = clean };

    [Fact]
    public async Task Dolu_site_409_ile_durur_hicbir_dosya_degismez()
    {
        File.WriteAllText(Path.Combine(siteRoot, "musteri.php"), "ONEMLI");
        var (service, backups) = Kur();
        var error = await Assert.ThrowsAsync<AppException>(() => service.InstallAsync(Req(false)));
        Assert.Equal("store.site_has_content", error.MessageKey);
        Assert.Equal(409, error.HttpStatusCode);
        Assert.Contains("Existing file count: 1", error.Details);
        Assert.Equal("ONEMLI", File.ReadAllText(Path.Combine(siteRoot, "musteri.php")));
        Assert.False(File.Exists(Path.Combine(siteRoot, "index.php")));
        Assert.Empty(backups);
    }

    [Fact]
    public async Task Ustune_kur_once_yedek_alir_sonra_tasir_ve_sayiyi_yeri_dondurur()
    {
        File.WriteAllText(Path.Combine(siteRoot, "musteri.php"), "ONEMLI");
        Directory.CreateDirectory(Path.Combine(siteRoot, "uploads"));
        var (service, backups) = Kur();
        var result = await service.InstallAsync(Req(true));
        Assert.Single(backups);
        Assert.True(backups[0].IncludeFiles);
        Assert.Equal("s.test", backups[0].SiteName);
        Assert.Equal(2, result.PreviousEntryCount);
        Assert.Equal("b1", result.BackupId);
        Assert.False(string.IsNullOrEmpty(result.BackupPath));
        Assert.True(Directory.Exists(result.PreservedFolder));
        Assert.Equal("ONEMLI", File.ReadAllText(Path.Combine(result.PreservedFolder, "musteri.php")));
        Assert.False(File.Exists(Path.Combine(siteRoot, "musteri.php")));
    }

    [Theory, InlineData(true, false), InlineData(false, true)]
    public async Task Yedek_basarisiz_ya_da_yoksa_kurulum_baslamaz(bool backupFails, bool noService)
    {
        File.WriteAllText(Path.Combine(siteRoot, "musteri.php"), "ONEMLI");
        var (service, _) = Kur(backupFails, noService);
        var error = await Assert.ThrowsAsync<AppException>(() => service.InstallAsync(Req(true)));
        Assert.Equal(noService ? "store.backup_unavailable" : "store.backup_failed", error.MessageKey);
        Assert.Equal("ONEMLI", File.ReadAllText(Path.Combine(siteRoot, "musteri.php")));
        Assert.False(File.Exists(Path.Combine(siteRoot, "index.php")));
    }

    [Fact]
    public async Task Panelin_karsilama_sayfasi_dolu_sayilmaz_ve_plain_php_phpinfo_birakmaz()
    {
        File.WriteAllText(Path.Combine(siteRoot, "index.html"), "<html><!-- adapanel-starter --></html>");
        var (service, backups) = Kur();
        var result = await service.InstallAsync(Req(false));
        Assert.Equal(0, result.PreviousEntryCount);
        Assert.Empty(backups);
        var index = File.ReadAllText(Path.Combine(siteRoot, "index.php"));
        Assert.DoesNotContain("phpinfo", index, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("phpinfo", AppStoreService.PlainPhpStarterPage, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task Kullanicinin_kendi_index_html_i_karsilama_sayfasi_sayilmaz()
    {
        File.WriteAllText(Path.Combine(siteRoot, "index.html"), "<h1>benim sitem</h1>");
        var (service, _) = Kur();
        var error = await Assert.ThrowsAsync<AppException>(() => service.InstallAsync(Req(false)));
        Assert.Equal("store.site_has_content", error.MessageKey);
    }

    [Fact]
    public async Task Ustune_kur_web_config_ve_user_ini_yerinde_kalir_handler_ve_kurallar_korunur()
    {
        const string config = "<?xml version=\"1.0\"?><configuration><system.webServer><handlers><add name=\"php\" path=\"*.php\" verb=\"*\" modules=\"FastCgiModule\" scriptProcessor=\"C:\\php\\php-cgi.exe\" /></handlers><rewrite><rules><rule name=\"Waf\"><match url=\".*\" /><action type=\"None\" /></rule></rules></rewrite></system.webServer></configuration>";
        File.WriteAllText(Path.Combine(siteRoot, "web.config"), config);
        File.WriteAllText(Path.Combine(siteRoot, ".user.ini"), "post_max_size=100M");
        File.WriteAllText(Path.Combine(siteRoot, "musteri.php"), "ONEMLI");
        var (service, _) = Kur();
        await service.InstallAsync(Req(true));
        var text = File.ReadAllText(Path.Combine(siteRoot, "web.config"));
        Assert.Contains("FastCgiModule", text);
        Assert.Contains("name=\"Waf\"", text);
        Assert.Equal("post_max_size=100M", File.ReadAllText(Path.Combine(siteRoot, ".user.ini")));
        Assert.True(AppStoreService.HasPhpHandler(siteRoot));
    }

    [Fact]
    public void Panel_isaretli_dosyalar_dolu_sayilmaz_musterinin_ayni_adli_dosyasi_sayilir()
    {
        File.WriteAllText(Path.Combine(siteRoot, "index.php"), "<?php /* adapanel-starter */");
        File.WriteAllText(Path.Combine(siteRoot, "web.config"), "<configuration><!-- adapanel-starter --></configuration>");
        Assert.Empty(AppStoreService.ListUserContent(siteRoot));
        File.WriteAllText(Path.Combine(siteRoot, "web.config"),
            "<configuration><system.webServer><handlers><add name=\"AdaPanel.Php.8\" path=\"*.php\" /></handlers><defaultDocument><files><add value=\"index.php\" /></files></defaultDocument></system.webServer></configuration>");
        Assert.Empty(AppStoreService.ListUserContent(siteRoot));
        File.WriteAllText(Path.Combine(siteRoot, "index.php"), "<?php echo 'benim';");
        File.WriteAllText(Path.Combine(siteRoot, "web.config"), "<configuration><system.webServer><rewrite /></system.webServer></configuration>");
        Assert.Equal(["index.php", "web.config"], AppStoreService.ListUserContent(siteRoot).OrderBy(x => x).ToArray());
    }

    [Theory, InlineData("laravel"), InlineData("roundcube")]
    public async Task Laravel_ve_Roundcube_da_ayni_409_ve_yedek_kapisindan_gecer(string template)
    {
        File.WriteAllText(Path.Combine(siteRoot, "index.php"), "<?php echo 'benim';");
        var (service, backups) = Kur();
        var error = await Assert.ThrowsAsync<AppException>(() => service.InstallAsync(new InstallAppTemplateRequest { TemplateId = template, SiteName = "s.test" }));
        Assert.Equal("store.site_has_content", error.MessageKey);
        Assert.Empty(backups);

        var (failing, _) = Kur(backupFails: true);
        var failure = await Assert.ThrowsAsync<AppException>(() => failing.InstallAsync(new InstallAppTemplateRequest { TemplateId = template, SiteName = "s.test", CleanInstall = true }));
        Assert.Equal("store.backup_failed", failure.MessageKey);
        Assert.Equal("<?php echo 'benim';", File.ReadAllText(Path.Combine(siteRoot, "index.php")));
    }

    private sealed class Handler(Func<HttpResponseMessage> make) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) => Task.FromResult(make());
    }

    private sealed class Http(Func<HttpResponseMessage> make) : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => new(new Handler(make));
    }

    private static byte[] AnyZip()
    {
        using var buffer = new MemoryStream();
        using (var zip = new ZipArchive(buffer, ZipArchiveMode.Create, true))
        {
            using var writer = new StreamWriter(zip.CreateEntry("x/index.php").Open());
            writer.Write("<?php");
        }

        return buffer.ToArray();
    }

    private void MusteriIcerigiKur()
    {
        File.WriteAllText(Path.Combine(siteRoot, "musteri.php"), "ONEMLI");
        Directory.CreateDirectory(Path.Combine(siteRoot, "uploads"));
        File.WriteAllText(Path.Combine(siteRoot, "uploads", "a.txt"), "A");
    }

    private void MusteriIcerigiDokunulmamis()
    {
        Assert.Equal("ONEMLI", File.ReadAllText(Path.Combine(siteRoot, "musteri.php")));
        Assert.Equal("A", File.ReadAllText(Path.Combine(siteRoot, "uploads", "a.txt")));
        Assert.False(Directory.Exists(Path.Combine(kok, "app-install-previous")), "yana alma klasoru hic olusmamali");
        Assert.False(Directory.Exists(AppInstallJournal.Directory_(kok)) && Directory.GetFiles(AppInstallJournal.Directory_(kok)).Length > 0, "tasima kaydi olusmamali");
    }

    [Fact]
    public async Task Indirme_duserse_musteri_dosyalarina_hic_dokunulmaz()
    {
        MusteriIcerigiKur();
        var (service, backups) = Kur(http: new Http(() => throw new HttpRequestException("ag koptu")));
        await Assert.ThrowsAnyAsync<Exception>(() => service.InstallAsync(new InstallAppTemplateRequest { TemplateId = "grav", SiteName = "s.test", CleanInstall = true }));
        MusteriIcerigiDokunulmamis();
    }

    [Fact]
    public async Task Ozet_tutmazsa_musteri_dosyalarina_hic_dokunulmaz()
    {
        MusteriIcerigiKur();
        var bytes = AnyZip();
        var (service, _) = Kur(http: new Http(() => new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(bytes) }));
        var error = await Assert.ThrowsAnyAsync<AppException>(() => service.InstallAsync(new InstallAppTemplateRequest { TemplateId = "grav", SiteName = "s.test", CleanInstall = true }));
        Assert.NotEqual("store.site_has_content", error.MessageKey);
        MusteriIcerigiDokunulmamis();
    }

    [Fact]
    public async Task Indirme_asamasinda_icerik_yerinde_durur_tasima_ancak_sonra_olur()
    {
        MusteriIcerigiKur();
        var seenAtDownload = false;
        var (service, _) = Kur(wordpress: (stage, _) =>
        {
            seenAtDownload = File.Exists(Path.Combine(siteRoot, "musteri.php")) && !Directory.Exists(Path.Combine(kok, "app-install-previous"));
            File.WriteAllText(Path.Combine(stage, "index.php"), "<?php // WP");
            return Task.CompletedTask;
        });
        var result = await service.InstallAsync(new InstallAppTemplateRequest { TemplateId = "wordpress", SiteName = "s.test", CleanInstall = true });
        Assert.True(seenAtDownload);
        Assert.Equal("<?php // WP", File.ReadAllText(Path.Combine(siteRoot, "index.php")));
        Assert.StartsWith(Path.Combine(kok, "app-install-previous"), result.PreservedFolder);
        Assert.Equal("ONEMLI", File.ReadAllText(Path.Combine(result.PreservedFolder, "musteri.php")));
        Assert.Empty(Directory.Exists(AppInstallJournal.Directory_(kok)) ? Directory.GetFiles(AppInstallJournal.Directory_(kok)) : []);
    }

    [Fact]
    public async Task Tasimadan_sonra_kurulum_duserse_icerik_geri_konur()
    {
        MusteriIcerigiKur();
        // Müşterinin PHP handler'sız kendi web.config'i: kurulum sonu .php ölçümü düşer (PHP bileşeni yok) -> geri al.
        const string customerConfig = "<configuration><system.webServer><rewrite><rules><rule name=\"Benim\" /></rules></rewrite></system.webServer></configuration>";
        File.WriteAllText(Path.Combine(siteRoot, "web.config"), customerConfig);
        var (service, _) = Kur(wordpress: (stage, _) => { File.WriteAllText(Path.Combine(stage, "index.php"), "<?php // WP"); return Task.CompletedTask; });
        await Assert.ThrowsAnyAsync<Exception>(() => service.InstallAsync(new InstallAppTemplateRequest { TemplateId = "wordpress", SiteName = "s.test", CleanInstall = true }));
        Assert.Equal("ONEMLI", File.ReadAllText(Path.Combine(siteRoot, "musteri.php")));
        Assert.Equal("A", File.ReadAllText(Path.Combine(siteRoot, "uploads", "a.txt")));
        Assert.Equal(customerConfig, File.ReadAllText(Path.Combine(siteRoot, "web.config")));
        Assert.False(File.Exists(Path.Combine(siteRoot, "index.php")), "kurulumun dosyalari kalmamali");
        Assert.Empty(Directory.Exists(AppInstallJournal.Directory_(kok)) ? Directory.GetFiles(AppInstallJournal.Directory_(kok)) : []);
    }

    [Fact]
    public void Surec_olumu_acilista_tasima_kaydindan_icerik_geri_konur()
    {
        MusteriIcerigiKur();
        var sideline = Path.Combine(kok, "app-install-previous", "wwwroot_x");
        var id = AppInstallJournal.Begin(kok, siteRoot, sideline, ["musteri.php", "uploads"]);
        // panel taşımadan sonra öldü:
        Directory.CreateDirectory(sideline);
        File.Move(Path.Combine(siteRoot, "musteri.php"), Path.Combine(sideline, "musteri.php"));
        Directory.Move(Path.Combine(siteRoot, "uploads"), Path.Combine(sideline, "uploads"));
        File.WriteAllText(Path.Combine(siteRoot, "index.php"), "yarim kurulum"); // çakışmayan yeni kalıntı
        var outcome = Assert.Single(AppInstallJournal.RecoverAll(kok));
        Assert.True(outcome.Restored);
        Assert.Equal("ONEMLI", File.ReadAllText(Path.Combine(siteRoot, "musteri.php")));
        Assert.Equal("A", File.ReadAllText(Path.Combine(siteRoot, "uploads", "a.txt")));
        Assert.Empty(Directory.GetFiles(AppInstallJournal.Directory_(kok), "*.json"));
        Assert.NotNull(id);
    }

    [Fact]
    public void Surec_olumunde_guvenle_geri_konamiyorsa_hicbir_sey_silinmez_ve_yol_bildirilir()
    {
        var sideline = Path.Combine(kok, "app-install-previous", "wwwroot_y");
        AppInstallJournal.Begin(kok, siteRoot, sideline, ["musteri.php"]);
        Directory.CreateDirectory(sideline);
        File.WriteAllText(Path.Combine(sideline, "musteri.php"), "ESKI");
        File.WriteAllText(Path.Combine(siteRoot, "musteri.php"), "YENI-AYNI-AD");
        var outcome = Assert.Single(AppInstallJournal.RecoverAll(kok));
        Assert.False(outcome.Restored);
        Assert.True(outcome.NeedsAdmin);
        Assert.Contains(sideline, outcome.Message);
        Assert.Equal("ESKI", File.ReadAllText(Path.Combine(sideline, "musteri.php")));
        Assert.Equal("YENI-AYNI-AD", File.ReadAllText(Path.Combine(siteRoot, "musteri.php")));
        Assert.Single(Directory.GetFiles(AppInstallJournal.Directory_(kok), "*.json")); // kayıt durur: uyarı yeniden denenir
    }

    [Theory, InlineData("laravel"), InlineData("roundcube")]
    public async Task Laravel_ve_Roundcube_indirme_oncesi_asamada_dusunce_icerik_tasinmamistir(string template)
    {
        MusteriIcerigiKur();
        var (service, _) = Kur();
        await Assert.ThrowsAnyAsync<Exception>(() => service.InstallAsync(new InstallAppTemplateRequest { TemplateId = template, SiteName = "s.test", CleanInstall = true }));
        MusteriIcerigiDokunulmamis();
    }

    [Fact]
    public async Task Hedef_klasorlu_dolu_kurulum_409_verir_onayla_webden_erisilemeyen_yere_yedek_alir()
    {
        var target = Path.Combine(Path.GetTempPath(), "adapanel-h1-target-" + Guid.NewGuid().ToString("N"), "site");
        Directory.CreateDirectory(target);
        try
        {
            File.WriteAllText(Path.Combine(target, "musteri.php"), "ONEMLI");
            var (service, backups) = Kur();
            var error = await Assert.ThrowsAsync<AppException>(() => service.InstallAsync(new InstallAppTemplateRequest { TemplateId = "plain-php", TargetPath = target }));
            Assert.Equal("store.site_has_content", error.MessageKey);
            Assert.Equal("ONEMLI", File.ReadAllText(Path.Combine(target, "musteri.php")));

            var result = await service.InstallAsync(new InstallAppTemplateRequest { TemplateId = "plain-php", TargetPath = target, CleanInstall = true });
            Assert.Empty(backups); // site adı yok: servis yedeği yok, klasör zip'i var
            Assert.StartsWith(Path.Combine(kok, "app-install-backups"), result.BackupPath);
            using (var zip = ZipFile.OpenRead(result.BackupPath))
            {
                Assert.Contains(zip.Entries, entry => entry.FullName == "musteri.php");
            }

            Assert.StartsWith(Path.Combine(kok, "app-install-previous"), result.PreservedFolder);
            Assert.False(File.Exists(Path.Combine(target, "musteri.php")));
            Assert.True(File.Exists(Path.Combine(target, "index.php")));
            Assert.DoesNotContain(Directory.GetFileSystemEntries(target), path => path.EndsWith(".zip"));
        }
        finally
        {
            try { Directory.Delete(Path.GetDirectoryName(target)!, true); } catch { }
        }
    }

    [Fact]
    public void Kurulum_web_config_i_degistirse_de_handler_kural_ve_baslik_korunur_cift_eklenmez_gecerli_xml()
    {
        const string original = """
            <?xml version="1.0" encoding="utf-8"?>
            <configuration><system.webServer>
              <handlers><add name="AdaPanel.Php.8" path="*.php" verb="*" modules="FastCgiModule" scriptProcessor="C:\php\php-cgi.exe" /></handlers>
              <rewrite><rules><rule name="WafBlock"><match url="evil" /><action type="AbortRequest" /></rule></rules></rewrite>
              <httpProtocol><customHeaders><add name="X-Musteri" value="1" /></customHeaders></httpProtocol>
              <defaultDocument><files><add value="home.php" /></files></defaultDocument>
            </system.webServer></configuration>
            """;
        File.WriteAllText(Path.Combine(siteRoot, "web.config"), original);
        File.WriteAllText(Path.Combine(siteRoot, ".user.ini"), "upload_max_filesize=64M");
        var preserved = AppStoreService.PreservedConfigFiles.Capture(siteRoot);

        // Kurulum paketi kendi web.config'ini yazdı: WAF kuralı AYNI adla zaten var, handler yok, başlık yok.
        File.WriteAllText(Path.Combine(siteRoot, "web.config"), """
            <?xml version="1.0" encoding="utf-8"?>
            <configuration><system.webServer>
              <rewrite><rules><rule name="WafBlock"><match url="evil" /><action type="AbortRequest" /></rule><rule name="Kurulum"><match url="." /><action type="None" /></rule></rules></rewrite>
            </system.webServer></configuration>
            """);
        File.Delete(Path.Combine(siteRoot, ".user.ini"));
        preserved.MergeBack(siteRoot);

        var doc = System.Xml.Linq.XDocument.Load(Path.Combine(siteRoot, "web.config")); // geçerli XML
        Assert.Single(doc.Descendants("add"), e => (string?)e.Attribute("name") == "AdaPanel.Php.8");
        Assert.Single(doc.Descendants("rule"), e => (string?)e.Attribute("name") == "WafBlock");
        Assert.Single(doc.Descendants("rule"), e => (string?)e.Attribute("name") == "Kurulum");
        Assert.Single(doc.Descendants("add"), e => (string?)e.Attribute("name") == "X-Musteri");
        Assert.Equal("upload_max_filesize=64M", File.ReadAllText(Path.Combine(siteRoot, ".user.ini")));
        Assert.True(AppStoreService.HasPhpHandler(siteRoot));

        // ikinci birleştirme çift eklemez
        preserved.MergeBack(siteRoot);
        doc = System.Xml.Linq.XDocument.Load(Path.Combine(siteRoot, "web.config"));
        Assert.Single(doc.Descendants("add"), e => (string?)e.Attribute("name") == "AdaPanel.Php.8");
        Assert.Single(doc.Descendants("add"), e => (string?)e.Attribute("name") == "X-Musteri");
    }
}
