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
using System.Security.AccessControl;
using System.Security.Principal;
using AdaPanel.Infrastructure.Support;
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

    private (AppStoreService Service, List<BackupSiteRequest> Backups) Kur(bool backupFails = false, bool noBackupService = false, IHttpClientFactory? http = null, Func<string, CancellationToken, Task>? wordpress = null, Func<string, long>? freeSpace = null, Func<bool?>? phpEffective = null)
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
        var php = phpEffective is null ? null! : Make<IPhpService>((m, a) => m.Name == nameof(IPhpService.SiteHasEffectivePhpHandlerAsync)
            ? Task.FromResult(phpEffective())
            : throw new NotSupportedException(m.Name));
        var service = new AppStoreService(iis, http!, null!, php, null!, null!,
            Microsoft.Extensions.Options.Options.Create(new PanelRuntimeOptions { DataRoot = kok }),
            NullLogger<AppStoreService>.Instance, backup) { PrepareWordPressFiles = wordpress, FreeSpaceProvider = freeSpace };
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

    // ---------- H1 DÜZELT 3. tur ----------

    private static readonly SecurityIdentifier[] Owners = [new(WellKnownSidType.LocalSystemSid, null), new(WellKnownSidType.BuiltinAdministratorsSid, null), WindowsIdentity.GetCurrent().User!];

    private static void AssertClosedAcl(string directory)
    {
        var security = new DirectoryInfo(directory).GetAccessControl(AccessControlSections.Access);
        Assert.True(security.AreAccessRulesProtected, $"{directory}: miras kapalı olmalı");
        foreach (var rule in security.GetAccessRules(true, true, typeof(SecurityIdentifier)).Cast<FileSystemAccessRule>())
        {
            Assert.Contains(rule.IdentityReference, Owners);
        }
    }

    [Fact]
    public void Yeni_klasorler_hassas_listede()
    {
        foreach (var name in new[] { "app-install-previous", "app-install-backups", "app-install-journal" })
        {
            Assert.Contains(name, AdaPanel.Infrastructure.Bootstrap.DataRootHardeningService.SensitiveDirectories);
        }
    }

    [Fact]
    public async Task Yana_alma_ve_kayit_klasorleri_yazmadan_once_kapali_ACL_ile_olusur_ve_zip_klasoru_da()
    {
        if (!OperatingSystem.IsWindows()) return;
        MusteriIcerigiKur();
        var (service, _) = Kur();
        var result = await service.InstallAsync(new InstallAppTemplateRequest { TemplateId = "plain-php", SiteName = "s.test", CleanInstall = true });
        AssertClosedAcl(Path.Combine(kok, "app-install-previous"));
        AssertClosedAcl(result.PreservedFolder);
        AssertClosedAcl(AppInstallJournal.Directory_(kok));

        var target = Path.Combine(Path.GetTempPath(), "adapanel-h1-acl-" + Guid.NewGuid().ToString("N"), "site");
        Directory.CreateDirectory(target);
        try
        {
            File.WriteAllText(Path.Combine(target, "wp-config.php"), "SIR");
            var zipped = await service.InstallAsync(new InstallAppTemplateRequest { TemplateId = "plain-php", TargetPath = target, CleanInstall = true });
            AssertClosedAcl(Path.GetDirectoryName(zipped.BackupPath)!);
        }
        finally { try { Directory.Delete(Path.GetDirectoryName(target)!, true); } catch { } }
    }

    private static string[] EffectiveRules(string path)
    {
        var security = new FileInfo(path).GetAccessControl(AccessControlSections.Access);
        return security.GetAccessRules(true, true, typeof(SecurityIdentifier)).Cast<FileSystemAccessRule>()
            .Select(rule => $"{rule.IdentityReference.Value}|{(int)rule.FileSystemRights}|{rule.AccessControlType}|{rule.IsInherited}")
            .OrderBy(x => x, StringComparer.Ordinal).ToArray();
    }

    private (string Site, string File, SecurityIdentifier Pool) AclSite()
    {
        var site = Path.Combine(kok, "aclsite");
        Directory.CreateDirectory(site);
        var pool = new SecurityIdentifier(WellKnownSidType.BuiltinGuestsSid, null); // havuz kimliğinin yerine
        var dirSecurity = new DirectoryInfo(site).GetAccessControl();
        dirSecurity.AddAccessRule(new FileSystemAccessRule(pool, FileSystemRights.ReadAndExecute, InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit, PropagationFlags.None, AccessControlType.Allow));
        new DirectoryInfo(site).SetAccessControl(dirSecurity);
        var file = Path.Combine(site, "index.php");
        File.WriteAllText(file, "x");
        var fileSecurity = new FileInfo(file).GetAccessControl();
        fileSecurity.AddAccessRule(new FileSystemAccessRule(new SecurityIdentifier(WellKnownSidType.WorldSid, null), FileSystemRights.Read, AccessControlType.Allow)); // açık (explicit) izin
        new FileInfo(file).SetAccessControl(fileSecurity);
        return (site, file, pool);
    }

    [Fact]
    public void Tasi_sertlestir_geri_koy_ozgun_etkin_izne_doner_acik_izinler_korunur()
    {
        if (!OperatingSystem.IsWindows()) return;
        var (site, file, pool) = AclSite();
        var original = EffectiveRules(file);
        Assert.Contains(original, rule => rule.StartsWith(pool.Value) && rule.EndsWith("True"));

        var sideline = Path.Combine(kok, "app-install-previous", "aclsite_x");
        AdaPanel.Infrastructure.Bootstrap.DataRootHardeningService.EnsureSecureDirectory(Path.Combine(kok, "app-install-previous"));
        AdaPanel.Infrastructure.Bootstrap.DataRootHardeningService.EnsureSecureDirectory(sideline);
        var moved = ContentSideline.MoveAside(site, sideline);
        // sertleştirme (miras yayılır): havuz izni taşınan dosyadan SİLİNİR
        AdaPanel.Infrastructure.Bootstrap.DataRootHardeningService.EnsureSecureDirectory(sideline);
        Assert.DoesNotContain(EffectiveRules(Path.Combine(sideline, "index.php")), rule => rule.StartsWith(pool.Value));

        ContentSideline.MoveBack(site, moved);
        Assert.Equal(original, EffectiveRules(file));
    }

    [Fact]
    public void Surec_olumu_kurtarma_da_ayni_sekilde_mirasi_hedeften_yeniden_kurar()
    {
        if (!OperatingSystem.IsWindows()) return;
        var (site, file, pool) = AclSite();
        var original = EffectiveRules(file);
        var sideline = Path.Combine(kok, "app-install-previous", "aclsite_y");
        AdaPanel.Infrastructure.Bootstrap.DataRootHardeningService.EnsureSecureDirectory(Path.Combine(kok, "app-install-previous"));
        AdaPanel.Infrastructure.Bootstrap.DataRootHardeningService.EnsureSecureDirectory(sideline);
        AppInstallJournal.Begin(kok, site, sideline, ["index.php"]);
        ContentSideline.MoveAside(site, sideline);
        AdaPanel.Infrastructure.Bootstrap.DataRootHardeningService.EnsureSecureDirectory(sideline);
        var outcome = Assert.Single(AppInstallJournal.RecoverAll(kok));
        Assert.True(outcome.Restored);
        Assert.Equal(original, EffectiveRules(file));
    }

    [Fact]
    public void Yayimlandiktan_sonra_olum_bitti_sayilmaz_kayit_bildirilene_kadar_durur_attention_gorur()
    {
        MusteriIcerigiKur();
        var sideline = Path.Combine(kok, "app-install-previous", "w_z");
        var id = AppInstallJournal.Begin(kok, siteRoot, sideline, ["musteri.php"]);
        Directory.CreateDirectory(sideline);
        File.Move(Path.Combine(siteRoot, "musteri.php"), Path.Combine(sideline, "musteri.php"));
        AppInstallJournal.MarkPublished(kok, id); // kopya bitti; PHP/DB/wp-cli adımında süreç öldü
        var first = Assert.Single(AppInstallJournal.RecoverAll(kok));
        Assert.True(first.NeedsAdmin);
        Assert.False(File.Exists(Path.Combine(siteRoot, "musteri.php")), "yayımlanmış kurulumun üstüne eski dosya karıştırılmaz");
        Assert.Single(AppInstallJournal.AttentionEntries(kok));
        // bildirilince bir sonraki açılışta kayıt kalkar
        AppInstallJournal.MarkNotified(kok, first.Entry);
        var second = Assert.Single(AppInstallJournal.RecoverAll(kok));
        Assert.False(second.NeedsAdmin);
        Assert.Empty(Directory.GetFiles(AppInstallJournal.Directory_(kok), "*.json"));
    }

    [Fact]
    public void Attention_yarim_kalan_kurulumu_gosterir()
    {
        var sideline = Path.Combine(kok, "app-install-previous", "att");
        var id = AppInstallJournal.Begin(kok, siteRoot, sideline, ["a"]);
        var entry = AppInstallJournal.RecoverAll(kok); // sideline yok -> kayıt silinir (uyarı yok)
        Assert.Empty(AppInstallJournal.AttentionEntries(kok));
        Directory.CreateDirectory(sideline);
        File.WriteAllText(Path.Combine(sideline, "a"), "1");
        AppInstallJournal.Begin(kok, siteRoot, sideline, ["a"]);
        File.WriteAllText(Path.Combine(siteRoot, "a"), "yeni");
        AppInstallJournal.RecoverAll(kok);
        var attention = new AdaPanel.Infrastructure.Advisor.AttentionService(
            Make<IAdvisorService>((m, a) => Task.FromResult(new AdaPanel.Core.Dtos.Advisor.AdvisorReportDto())), Make<IComponentBootstrapper>((m, a) => Task.FromResult(0)),
            null!, null!, null!, null!, runtimeOptions: Microsoft.Extensions.Options.Options.Create(new PanelRuntimeOptions { DataRoot = kok }));
        var summary = attention.GetSummaryAsync().GetAwaiter().GetResult();
        Assert.Contains(summary.Items, item => item.Id == "app-install-interrupted" && item.Detail.Contains(sideline));
    }

    [Fact]
    public void Geri_alma_basarisiz_girdileri_doner_ve_klasor_yolu_hatada_cikar()
    {
        var sideline = Path.Combine(kok, "yok");
        var failed = AppStoreService.RestoreDeployment(new AppStoreService.DeploymentState(siteRoot, sideline, [],
            [new SidelinedEntry("kayip.php", Path.Combine(sideline, "kayip.php"), false)]));
        Assert.Equal(["kayip.php"], failed);
        var error = Assert.Throws<AppException>(() => AppStoreService.ThrowIfNotRestored(failed, new AppStoreService.DestinationPreparation(sideline, [])));
        Assert.Equal("store.restore_failed", error.MessageKey);
        Assert.Contains(sideline, error.Details);
    }

    [Fact]
    public async Task Bos_sayilan_sitede_bile_paketin_web_config_i_PHP_handlerini_ezmez()
    {
        // site yalnız panelin handler'lı web.config'ini taşıyor (existing.Count == 0); paket kökünde kendi web.config'i var
        var (service, _) = Kur(wordpress: (stage, _) =>
        {
            File.WriteAllText(Path.Combine(stage, "web.config"), "<configuration><system.webServer><rewrite><rules><rule name=\"Paket\"><match url=\".\" /><action type=\"None\" /></rule></rules></rewrite></system.webServer></configuration>");
            File.WriteAllText(Path.Combine(stage, "index.php"), "<?php");
            return Task.CompletedTask;
        });
        await service.InstallAsync(new InstallAppTemplateRequest { TemplateId = "wordpress", SiteName = "s.test" });
        Assert.True(AppStoreService.HasPhpHandler(siteRoot));
        Assert.Contains("Paket", File.ReadAllText(Path.Combine(siteRoot, "web.config")));
    }

    [Fact]
    public void Saklama_30_gunden_eskiyi_siler_en_yeniyi_ve_bekleyen_kayda_bagliyi_silmez()
    {
        var previous = Path.Combine(kok, "app-install-previous");
        Directory.CreateDirectory(previous);
        var now = DateTime.UtcNow;
        string Make(string name, int ageDays) { var path = Path.Combine(previous, name); Directory.CreateDirectory(path); File.WriteAllText(Path.Combine(path, "f"), "x"); Directory.SetLastWriteTimeUtc(path, now.AddDays(-ageDays)); return path; }
        var newest = Make("yeni", 1);
        var old = Make("eski", 40);
        var pending = Make("bekleyen", 60);
        AppInstallJournal.Begin(kok, siteRoot, pending, ["f"]);
        var removed = AppInstallJournal.CleanOld(kok, now);
        Assert.Equal(1, removed);
        Assert.True(Directory.Exists(newest));
        Assert.False(Directory.Exists(old));
        Assert.True(Directory.Exists(pending));
        // yalnız eski kopyalar varsa en yenisi yine kalır
        var only = AppInstallJournal.CleanOld(kok, now.AddDays(400));
        Assert.True(Directory.Exists(newest));
        Assert.True(Directory.Exists(pending));
        Assert.Equal(0, only);
    }

    [Fact]
    public async Task Bos_alan_yetmezse_yedek_yazilmaz_kurulum_baslamaz()
    {
        var target = Path.Combine(Path.GetTempPath(), "adapanel-h1-space-" + Guid.NewGuid().ToString("N"), "site");
        Directory.CreateDirectory(target);
        try
        {
            File.WriteAllText(Path.Combine(target, "musteri.php"), "ONEMLI");
            var (service, _) = Kur(freeSpace: _ => 1024);
            var error = await Assert.ThrowsAsync<AppException>(() => service.InstallAsync(new InstallAppTemplateRequest { TemplateId = "plain-php", TargetPath = target, CleanInstall = true }));
            Assert.Equal("store.insufficient_space", error.MessageKey);
            Assert.Equal("ONEMLI", File.ReadAllText(Path.Combine(target, "musteri.php")));
            Assert.False(Directory.Exists(Path.Combine(kok, "app-install-previous")));
        }
        finally { try { Directory.Delete(Path.GetDirectoryName(target)!, true); } catch { } }
    }

    [Fact]
    public void Cakisma_yuzunden_bekleyen_kayit_sonraki_acilista_kendiliginden_geri_koymaz_yalniz_uyarir()
    {
        var sideline = Path.Combine(kok, "app-install-previous", "b");
        AppInstallJournal.Begin(kok, siteRoot, sideline, ["musteri.php"]);
        Directory.CreateDirectory(sideline);
        File.WriteAllText(Path.Combine(sideline, "musteri.php"), "ESKI");
        File.WriteAllText(Path.Combine(siteRoot, "musteri.php"), "YENI");
        Assert.True(Assert.Single(AppInstallJournal.RecoverAll(kok)).NeedsAdmin);
        File.Delete(Path.Combine(siteRoot, "musteri.php")); // çakışma ortadan kalktı
        var again = Assert.Single(AppInstallJournal.RecoverAll(kok));
        Assert.False(again.Restored);
        Assert.True(again.NeedsAdmin);
        Assert.False(File.Exists(Path.Combine(siteRoot, "musteri.php")));
        Assert.Equal("ESKI", File.ReadAllText(Path.Combine(sideline, "musteri.php")));
    }

    [Fact]
    public void Kayit_yalniz_her_sey_geri_dondsuyse_silinir()
    {
        var sideline = Path.Combine(kok, "app-install-previous", "c");
        var id = AppInstallJournal.Begin(kok, siteRoot, sideline, ["a.php"]);
        Directory.CreateDirectory(sideline);
        File.WriteAllText(Path.Combine(sideline, "a.php"), "x");
        AppInstallJournal.DeleteIfRestored(kok, id);
        Assert.Single(Directory.GetFiles(AppInstallJournal.Directory_(kok), "*.json"));
        File.Move(Path.Combine(sideline, "a.php"), Path.Combine(siteRoot, "a.php"));
        AppInstallJournal.DeleteIfRestored(kok, id);
        Assert.Empty(Directory.GetFiles(AppInstallJournal.Directory_(kok), "*.json"));
    }

    [Fact]
    public async Task Site_adi_ve_hedef_klasor_birlikte_verilirse_yedek_hedef_klasorden_alinir()
    {
        var target = Path.Combine(Path.GetTempPath(), "adapanel-h1-both-" + Guid.NewGuid().ToString("N"), "site");
        Directory.CreateDirectory(target);
        try
        {
            File.WriteAllText(Path.Combine(target, "hedef.php"), "HEDEF");
            var (service, backups) = Kur();
            var result = await service.InstallAsync(new InstallAppTemplateRequest { TemplateId = "plain-php", SiteName = "s.test", TargetPath = target, CleanInstall = true });
            Assert.Empty(backups); // site kökünün servis yedeği DEĞİL
            using var zip = ZipFile.OpenRead(result.BackupPath);
            Assert.Contains(zip.Entries, entry => entry.FullName == "hedef.php");
        }
        finally { try { Directory.Delete(Path.GetDirectoryName(target)!, true); } catch { } }
    }

    [Fact]
    public void Laravel_icin_musterinin_WAF_kurali_ve_basligi_korunur_PHP_handleri_tasinmaz_ve_taşınan_klasor_gosterilir()
    {
        var skipped = new List<string>();
        var target = Path.Combine(siteRoot, "web.config");
        File.WriteAllText(target, "<configuration><system.webServer><rewrite><rules><rule name=\"Laravel\" /></rules></rewrite></system.webServer></configuration>");
        AppStoreService.PreservedConfigFiles.MergeXml(System.Text.Encoding.UTF8.GetBytes("""
            <configuration><system.webServer>
              <handlers><add name="AdaPanel.Php.8" path="*.php" /></handlers>
              <rewrite><rules><rule name="Waf"><match url="evil" /><action type="AbortRequest" /></rule><rule name="EskiYonlendirme"><match url="old" /><action type="Redirect" url="/new" /></rule></rules></rewrite>
              <httpProtocol><customHeaders><add name="X-Musteri" value="1" /></customHeaders></httpProtocol>
            </system.webServer></configuration>
            """), target, includeHandlers: false, blockingRulesOnly: true, skippedRules: skipped);
        var text = File.ReadAllText(target);
        Assert.Contains("name=\"Waf\"", text);
        Assert.Contains("X-Musteri", text);
        Assert.Contains("name=\"Laravel\"", text);
        Assert.DoesNotContain("AdaPanel.Php.8", text);
        Assert.DoesNotContain("EskiYonlendirme", text); // engelleyici olmayan kural yeni uygulamanın önüne eklenmez
        Assert.Equal(["EskiYonlendirme"], skipped);

        var shown = AppStoreService.ResultWithBackup("laravel", null, new AppStoreService.DestinationPreparation("C:/x/prev", [new SidelinedEntry("a", "C:/x/prev/a", false)]));
        Assert.Equal("C:/x/prev", shown.PreservedFolder);
        Assert.Equal(1, shown.PreviousEntryCount);
    }

    private async Task<AppInstallResultDto> PhpKur(Func<bool?>? effective)
    {
        File.WriteAllText(Path.Combine(siteRoot, "web.config"), "<configuration><system.webServer /></configuration>"); // handler YOK
        var (service, _) = Kur(wordpress: (stage, _) => { File.WriteAllText(Path.Combine(stage, "index.php"), "<?php"); return Task.CompletedTask; }, phpEffective: effective);
        return await service.InstallAsync(new InstallAppTemplateRequest { TemplateId = "wordpress", SiteName = "s.test" });
    }

    [Fact]
    public async Task Handler_hic_yoksa_sonuc_PHP_etkin_degil_uyarisi_tasir_kurulum_basarili_kalir()
    {
        var result = await PhpKur(() => false);
        Assert.True(result.PhpNotEnabled);
        Assert.True(File.Exists(Path.Combine(siteRoot, "index.php")));
    }

    [Fact]
    public async Task Handler_sunucu_genelinden_miras_aliniyorsa_ya_da_olculemediyse_uyari_verilmez()
    {
        Assert.False((await PhpKur(() => true)).PhpNotEnabled);
        foreach (var path in Directory.GetFileSystemEntries(siteRoot)) File.Delete(path); // ikinci kurulum temiz siteye
        Assert.False((await PhpKur(() => null)).PhpNotEnabled);
    }

    [Fact]
    public void Etkin_yapilandirma_olcumu_yalniz_php_yolunu_sayar()
    {
        Assert.True(AdaPanel.Infrastructure.Php.PhpService.HasPhpPathHandler([new("StaticFile", "*"), new("AdaPanel.Php.8", "*.php")]));
        Assert.True(AdaPanel.Infrastructure.Php.PhpService.HasPhpPathHandler([new("PHP_via_FastCGI", "*.PHP")]));
        Assert.False(AdaPanel.Infrastructure.Php.PhpService.HasPhpPathHandler([new("StaticFile", "*"), new("ASPClassic", "*.asp")]));
    }

    private static string Sddl(string path)
        => (Directory.Exists(path) ? (NativeObjectSecurity)new DirectoryInfo(path).GetAccessControl(AccessControlSections.Access) : new FileInfo(path).GetAccessControl(AccessControlSections.Access))
            .GetSecurityDescriptorSddlForm(AccessControlSections.Access);

    [Fact]
    public void Korumali_dosya_ve_klasor_tasi_sertlestir_geri_koy_sonrasi_ayni_SDDL_de_kalir()
    {
        if (!OperatingSystem.IsWindows()) return;
        var (site, file, pool) = AclSite();
        var me = WindowsIdentity.GetCurrent().User!;
        void Lock(FileSystemSecurity security)
        {
            security.SetAccessRuleProtection(true, false);
            security.AddAccessRule(new FileSystemAccessRule(me, FileSystemRights.FullControl, AccessControlType.Allow));
        }
        var env = Path.Combine(site, ".env");
        File.WriteAllText(env, "SIR");
        var envSecurity = new FileInfo(env).GetAccessControl(); Lock(envSecurity); new FileInfo(env).SetAccessControl(envSecurity);
        var secret = Path.Combine(site, "secret");
        Directory.CreateDirectory(secret);
        var dirSecurity = new DirectoryInfo(secret).GetAccessControl();
        dirSecurity.SetAccessRuleProtection(true, false);
        dirSecurity.AddAccessRule(new FileSystemAccessRule(me, FileSystemRights.FullControl, InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit, PropagationFlags.None, AccessControlType.Allow));
        new DirectoryInfo(secret).SetAccessControl(dirSecurity);
        var child = Path.Combine(secret, "inner.txt");
        File.WriteAllText(child, "x");
        var innerSecret = Path.Combine(secret, "deep");
        Directory.CreateDirectory(innerSecret);
        var deepSecurity = new DirectoryInfo(innerSecret).GetAccessControl(); Lock(deepSecurity); new DirectoryInfo(innerSecret).SetAccessControl(deepSecurity);

        var before = new[] { env, secret, child, innerSecret }.ToDictionary(path => path, Sddl);
        var sideline = Path.Combine(kok, "app-install-previous", "prot");
        AdaPanel.Infrastructure.Bootstrap.DataRootHardeningService.EnsureSecureDirectory(Path.Combine(kok, "app-install-previous"));
        AdaPanel.Infrastructure.Bootstrap.DataRootHardeningService.EnsureSecureDirectory(sideline);
        var moved = ContentSideline.MoveAside(site, sideline);
        AdaPanel.Infrastructure.Bootstrap.DataRootHardeningService.EnsureSecureDirectory(sideline);
        ContentSideline.MoveBack(site, moved);
        foreach (var (path, sddl) in before)
        {
            Assert.Equal(sddl, Sddl(path));
        }
    }

    // ---------- bağlantı (junction) güvenliği ----------

    private static void Junction(string link, string target)
    {
        var info = new System.Diagnostics.ProcessStartInfo("powershell", $"-NoProfile -Command \"New-Item -ItemType Junction -Path '{link}' -Target '{target}' | Out-Null\"") { UseShellExecute = false, CreateNoWindow = true };
        using var process = System.Diagnostics.Process.Start(info)!;
        process.WaitForExit();
        Assert.Equal(0, process.ExitCode);
    }

    /// <summary>Site DIŞINDA, eski miras izni taşıyan (bayat) bir dosya: yanlışlıkla yeniden miras ettirilirse SDDL'i DEĞİŞİR.</summary>
    private (string Dir, string File, string Sddl) OutsideFile()
    {
        var guest = new SecurityIdentifier(WellKnownSidType.BuiltinGuestsSid, null);
        var source = Path.Combine(kok, "dis-kaynak");
        Directory.CreateDirectory(source);
        var sourceSecurity = new DirectoryInfo(source).GetAccessControl();
        sourceSecurity.AddAccessRule(new FileSystemAccessRule(guest, FileSystemRights.ReadAndExecute, InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit, PropagationFlags.None, AccessControlType.Allow));
        new DirectoryInfo(source).SetAccessControl(sourceSecurity);
        var staging = Path.Combine(source, "dis.txt");
        File.WriteAllText(staging, "DIS-ICERIK");
        var outside = Path.Combine(kok, "dis");
        Directory.CreateDirectory(outside);
        var file = Path.Combine(outside, "dis.txt");
        File.Move(staging, file); // bayat Guests miras izni TAŞINIR
        var sddl = Sddl(file);
        Assert.Contains(";;;BG)", sddl);
        return (outside, file, sddl);
    }

    [Fact]
    public void Miras_yenileme_junction_icinden_site_disina_cikmaz_dis_dosyanin_SDDL_ve_icerigi_degismez()
    {
        if (!OperatingSystem.IsWindows()) return;
        var (outside, file, sddl) = OutsideFile();
        var site = Path.Combine(kok, "junctionsite");
        Directory.CreateDirectory(site);
        File.WriteAllText(Path.Combine(site, "a.txt"), "a");
        Junction(Path.Combine(site, "link"), outside);
        var failures = ContentSideline.RestoreInheritance(site);
        Assert.Empty(failures);
        Assert.Equal(sddl, Sddl(file));
        Assert.Equal("DIS-ICERIK", File.ReadAllText(file));
        Assert.Equal("a", File.ReadAllText(Path.Combine(site, "a.txt")));
    }

    [Fact]
    public void Hidden_ve_System_dosyalar_miras_yenilemede_atlanmaz_zip_de_baglantiya_girmez()
    {
        if (!OperatingSystem.IsWindows()) return;
        var (outside, file, sddl) = OutsideFile();
        var site = Path.Combine(kok, "gizlisite");
        Directory.CreateDirectory(site);
        var hidden = Path.Combine(site, ".env");
        File.WriteAllText(hidden, "SIR");
        File.SetAttributes(hidden, FileAttributes.Hidden | FileAttributes.System);
        Junction(Path.Combine(site, "link"), outside);
        Assert.Contains(ContentSideline.WalkWithoutLinks(site), item => item.Name == ".env");
        Assert.DoesNotContain(ContentSideline.WalkWithoutLinks(site), item => item.Name == "link" || item.Name == "dis.txt");

        var zip = Path.Combine(kok, "yedek.zip");
        AppStoreService.ZipWithoutLinks(site, zip);
        using (var archive = ZipFile.OpenRead(zip))
        {
            Assert.Contains(archive.Entries, entry => entry.FullName == ".env");
            Assert.DoesNotContain(archive.Entries, entry => entry.FullName.Contains("dis.txt"));
        }

        Assert.Equal(sddl, Sddl(file));
    }

    [Fact]
    public void Sertlestirme_ve_saklama_temizligi_yana_alma_klasorundeki_baglantidan_disari_cikmaz()
    {
        if (!OperatingSystem.IsWindows()) return;
        var (outside, file, sddl) = OutsideFile();
        var previous = Path.Combine(kok, "app-install-previous");
        var sideline = Path.Combine(previous, "eski");
        AdaPanel.Infrastructure.Bootstrap.DataRootHardeningService.EnsureSecureDirectory(previous);
        AdaPanel.Infrastructure.Bootstrap.DataRootHardeningService.EnsureSecureDirectory(sideline);
        Junction(Path.Combine(sideline, "link"), outside);
        AdaPanel.Infrastructure.Bootstrap.DataRootHardeningService.EnsureSecureDirectory(sideline); // yayılım
        Directory.SetLastWriteTimeUtc(sideline, DateTime.UtcNow.AddDays(-90));
        var yeni = Path.Combine(previous, "yeni");
        Directory.CreateDirectory(yeni);
        var log = new CapLogger();
        var removed = AppInstallJournal.CleanOld(kok, DateTime.UtcNow, 30, log);
        Assert.True(removed == 1, string.Join(" | ", log.Messages));
        Assert.False(Directory.Exists(sideline));
        Assert.Equal("DIS-ICERIK", File.ReadAllText(file));
        Assert.Equal(sddl, Sddl(file));
    }

    [Fact]
    public void Kurtarma_tek_girdi_hata_verse_de_kalanlari_geri_koyar_hatalileri_bildirir()
    {
        var sideline = Path.Combine(kok, "app-install-previous", "kurtar");
        AppInstallJournal.Begin(kok, siteRoot, sideline, ["a.txt", "b.txt", "c.txt"]);
        Directory.CreateDirectory(sideline);
        foreach (var name in new[] { "a.txt", "b.txt", "c.txt" }) File.WriteAllText(Path.Combine(sideline, name), name);
        using var kilit = new FileStream(Path.Combine(sideline, "b.txt"), FileMode.Open, FileAccess.Read, FileShare.None); // b taşınamaz
        var outcome = Assert.Single(AppInstallJournal.RecoverAll(kok));
        Assert.False(outcome.Restored);
        Assert.True(outcome.NeedsAdmin);
        Assert.Contains("b.txt", outcome.Message);
        Assert.True(File.Exists(Path.Combine(siteRoot, "a.txt")));
        Assert.True(File.Exists(Path.Combine(siteRoot, "c.txt")));
        Assert.True(File.Exists(Path.Combine(sideline, "b.txt")));
    }

    [Fact]
    public void Baglanti_ayrimi_saf_fonksiyonla_gercek_baglanti_atlanir_tekilleştirilmis_dosya_atlanmaz_belirsiz_klasor_girilmez()
    {
        const FileAttributes reparse = FileAttributes.ReparsePoint;
        Assert.Equal(ContentSideline.EntryKind.Normal, ContentSideline.ClassifyEntry(FileAttributes.Normal, false, false));
        Assert.Equal(ContentSideline.EntryKind.Link, ContentSideline.ClassifyEntry(reparse | FileAttributes.Directory, true, true));
        Assert.Equal(ContentSideline.EntryKind.Link, ContentSideline.ClassifyEntry(reparse, false, true));
        Assert.Equal(ContentSideline.EntryKind.Normal, ContentSideline.ClassifyEntry(reparse, false, false)); // veri tekilleştirme: LinkTarget null
        Assert.Equal(ContentSideline.EntryKind.Unknown, ContentSideline.ClassifyEntry(reparse | FileAttributes.Directory, true, false));
    }

    [System.Runtime.InteropServices.DllImport("kernel32.dll", SetLastError = true, CharSet = System.Runtime.InteropServices.CharSet.Unicode)]
    private static extern Microsoft.Win32.SafeHandles.SafeFileHandle CreateFile(string name, uint access, uint share, IntPtr security, uint disposition, uint flags, IntPtr template);

    private static Microsoft.Win32.SafeHandles.SafeFileHandle HoldDirectoryExclusively(string directory)
    {
        // GENERIC_READ, paylaşım YOK, OPEN_EXISTING, FILE_FLAG_BACKUP_SEMANTICS (dizin açmak için)
        var handle = CreateFile(directory, 0x80000000, 0, IntPtr.Zero, 3, 0x02000000, IntPtr.Zero);
        Assert.False(handle.IsInvalid, "dizin paylaşımsız açılamadı");
        return handle;
    }

    [Fact]
    public async Task Listelenemeyen_alt_klasor_yedegi_durdurur_kurulum_baslamaz_icerik_yerinde_yarim_zip_yok()
    {
        if (!OperatingSystem.IsWindows()) return;
        var target = Path.Combine(Path.GetTempPath(), "adapanel-h1-deny-" + Guid.NewGuid().ToString("N"), "site");
        var locked = Path.Combine(target, "kilitli");
        Directory.CreateDirectory(locked);
        File.WriteAllText(Path.Combine(target, "musteri.php"), "ONEMLI");
        File.WriteAllText(Path.Combine(locked, "gizli.txt"), "G");
        // Bu makinede (yedekleme ayrıcalığı olan yönetici süreci) Deny ACL'si listelemeyi ENGELLEMİYOR (Deny FullControl ile de denendi).
        // Listelenemeyen klasör, dizin tanıtıcısı PAYLAŞIMSIZ açılarak elde edilir: gerçek bir IOException (paylaşım ihlali).
        using var exclusive = HoldDirectoryExclusively(locked);
        try
        {
            var (service, _) = Kur();
            var error = await Assert.ThrowsAsync<AppException>(() => service.InstallAsync(new InstallAppTemplateRequest { TemplateId = "plain-php", TargetPath = target, CleanInstall = true }));
            Assert.Equal("store.backup_failed", error.MessageKey);
            Assert.Equal("ONEMLI", File.ReadAllText(Path.Combine(target, "musteri.php")));
            Assert.False(File.Exists(Path.Combine(target, "index.php")));
            Assert.False(Directory.Exists(Path.Combine(kok, "app-install-previous")));
            var zips = Directory.Exists(Path.Combine(kok, "app-install-backups")) ? Directory.GetFiles(Path.Combine(kok, "app-install-backups")) : [];
            Assert.Empty(zips);
        }
        finally
        {
            exclusive.Dispose(); // "izni geri ver": tanıtıcıyı bırak
            try { Directory.Delete(Path.GetDirectoryName(target)!, true); } catch { }
        }
    }

    private sealed class CapLogger : Microsoft.Extensions.Logging.ILogger
    {
        public List<string> Messages { get; } = [];
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(Microsoft.Extensions.Logging.LogLevel logLevel) => true;
        public void Log<TState>(Microsoft.Extensions.Logging.LogLevel logLevel, Microsoft.Extensions.Logging.EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
            => Messages.Add(formatter(state, exception) + " " + exception?.Message);
    }
}
