using System.Reflection;
using AdaPanel.Core.Common;
using AdaPanel.Core.Dtos.Backup;
using AdaPanel.Core.Dtos.Sites;
using AdaPanel.Core.Dtos.Store;
using AdaPanel.Core.Interfaces;
using AdaPanel.Infrastructure.AppStore;
using AdaPanel.Infrastructure.Options;
using Microsoft.Extensions.Logging.Abstractions;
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

    private (AppStoreService Service, List<BackupSiteRequest> Backups) Kur(bool backupFails = false, bool noBackupService = false)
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
        var service = new AppStoreService(iis, null!, null!, null!, null!, null!,
            Microsoft.Extensions.Options.Options.Create(new PanelRuntimeOptions { DataRoot = kok }),
            NullLogger<AppStoreService>.Instance, backup);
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
    public async Task Kurulum_dusunce_tasinan_icerik_geri_konur_site_bos_kalmaz()
    {
        File.WriteAllText(Path.Combine(siteRoot, "musteri.php"), "ONEMLI");
        Directory.CreateDirectory(Path.Combine(siteRoot, "uploads"));
        File.WriteAllText(Path.Combine(siteRoot, "uploads", "a.txt"), "A");
        var (service, _) = Kur();
        // grav: http istemcisi yok -> kurulum, icerik tasindiktan SONRA patlar
        await Assert.ThrowsAnyAsync<Exception>(() => service.InstallAsync(new InstallAppTemplateRequest { TemplateId = "grav", SiteName = "s.test", CleanInstall = true }));
        Assert.Equal("ONEMLI", File.ReadAllText(Path.Combine(siteRoot, "musteri.php")));
        Assert.Equal("A", File.ReadAllText(Path.Combine(siteRoot, "uploads", "a.txt")));
        Assert.Empty(Directory.GetDirectories(kok, "*yedek*", SearchOption.TopDirectoryOnly));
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
}
