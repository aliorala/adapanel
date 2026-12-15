using System.Reflection;
using AdaPanel.Core.Common;
using AdaPanel.Core.Dtos.Sites;
using AdaPanel.Core.Interfaces;
using AdaPanel.Infrastructure.Iis;
using AdaPanel.Infrastructure.Options;
using AdaPanel.Infrastructure.Services;
using AdaPanel.Infrastructure.Support;
using Xunit;

namespace AdaPanel.Infrastructure.Tests;

/// <summary>H1-16: WordPress otomatik güncelleme sabit komutlu ayrı uçtan çalışır; kısmi başarı başarı sayılmaz.</summary>
public sealed class H1WordPressAutoUpdateTests : IDisposable
{
    private readonly string root = Path.Combine(Path.GetTempPath(), "adapanel-h1-16-" + Guid.NewGuid().ToString("N"));
    private string SiteRoot => Path.Combine(root, "site");
    public H1WordPressAutoUpdateTests() { Directory.CreateDirectory(SiteRoot); File.WriteAllText(Path.Combine(SiteRoot, "wp-load.php"), "<?php"); }
    public void Dispose() { try { Directory.Delete(root, true); } catch { } }

    public class Fake : DispatchProxy
    {
        public Func<MethodInfo, object?[]?, object?>? Handler { get; set; }
        protected override object? Invoke(MethodInfo? method, object?[]? args) => Handler!(method!, args);
    }

    private SiteHostingSettingsService Service(Func<string, ComposerRunResultDto> runner, List<string>? calls = null)
    {
        var options = Microsoft.Extensions.Options.Options.Create(new PanelRuntimeOptions { DataRoot = Path.Combine(root, "data") });
        var iis = DispatchProxy.Create<IIisSiteService, Fake>();
        ((Fake)(object)iis).Handler = (m, _) => m.Name == "GetSiteAsync"
            ? Task.FromResult(new SiteDto { Name = "site.test", PhysicalPath = SiteRoot })
            : throw new InvalidOperationException(m.Name);
        return new SiteHostingSettingsService(iis, DispatchProxy.Create<IComponentBootstrapper, Fake>(), DispatchProxy.Create<ISchedulerService, Fake>(),
            options, new ConcurrencyLock(), new JsonFileStore(options))
        {
            WpCliStepRunner = (arguments, _) => { calls?.Add(arguments); return Task.FromResult(runner(arguments)); }
        };
    }

    private static ComposerRunResultDto Ok(string output = "") => new() { ExitCode = 0, Output = output };
    private static ComposerRunResultDto Fail(string error = "boom") => new() { ExitCode = 1, Error = error };

    [Theory, InlineData(true, "true", "enable"), InlineData(false, "false", "disable")]
    public async Task Yalniz_uc_sabit_komut_calisir_ve_hepsi_basariliysa_basari_sayilir(bool enable, string constant, string verb)
    {
        var calls = new List<string>();
        var result = await Service(_ => Ok(), calls).SetWordPressAutoUpdatesAsync("site.test", enable);
        Assert.Equal(
            [$"config set WP_AUTO_UPDATE_CORE {constant} --raw", $"plugin auto-updates {verb} --all", $"theme auto-updates {verb} --all"],
            calls);
        Assert.True(result.Succeeded);
        Assert.False(result.PartiallyApplied);
        Assert.Equal("wp.autoupdate_done", result.MessageKey);
        Assert.Equal(["core", "plugins", "themes"], result.Steps.Select(step => step.Name));
    }

    [Fact]
    public async Task Kismi_basari_basari_gibi_gorunmez_adimlar_ayri_raporlanir()
    {
        var result = await Service(args => args.StartsWith("plugin", StringComparison.Ordinal) ? Fail("plugin hata") : Ok())
            .SetWordPressAutoUpdatesAsync("site.test", true);
        Assert.False(result.Succeeded);
        Assert.True(result.PartiallyApplied);
        Assert.Equal("wp.autoupdate_partial", result.MessageKey);
        Assert.Equal([true, false, true], result.Steps.Select(step => step.Succeeded));
        Assert.Equal("plugin hata", result.Steps[1].Error);
    }

    [Fact]
    public async Task Calistirilamayan_adim_digerlerini_durdurmaz_ve_basarisiz_raporlanir()
    {
        var calls = new List<string>();
        var service = Service(args => args.StartsWith("config", StringComparison.Ordinal) ? throw new IOException("php yok") : Ok(), calls);
        var result = await service.SetWordPressAutoUpdatesAsync("site.test", true);
        Assert.Equal(3, calls.Count);
        Assert.False(result.Steps[0].Succeeded);
        Assert.Equal("php yok", result.Steps[0].Error);
        Assert.True(result.PartiallyApplied);
    }

    [Fact]
    public async Task Hepsi_basarisizsa_basarisiz_mesaji_doner()
    {
        var result = await Service(_ => Fail()).SetWordPressAutoUpdatesAsync("site.test", false);
        Assert.False(result.Succeeded);
        Assert.False(result.PartiallyApplied);
        Assert.Equal("wp.autoupdate_failed", result.MessageKey);
    }

    [Fact]
    public async Task WordPress_olmayan_sitede_hicbir_komut_calismaz()
    {
        File.Delete(Path.Combine(SiteRoot, "wp-load.php"));
        var calls = new List<string>();
        var error = await Assert.ThrowsAsync<AppException>(() => Service(_ => Ok(), calls).SetWordPressAutoUpdatesAsync("site.test", true));
        Assert.Equal("wpcli.not_wordpress", error.MessageKey);
        Assert.Empty(calls);
    }

    [Fact]
    public async Task Tehlikeli_wp_cli_yml_varsa_calismaz()
    {
        File.WriteAllText(Path.Combine(SiteRoot, "wp-cli.yml"), "require:\n  - evil.php\n");
        var calls = new List<string>();
        var error = await Assert.ThrowsAsync<AppException>(() => Service(_ => Ok(), calls).SetWordPressAutoUpdatesAsync("site.test", true));
        Assert.Equal("wpcli.unsafe_config", error.MessageKey);
        Assert.Empty(calls);
    }

    [Fact]
    public void Genel_WP_CLI_ekraninda_config_yasagi_KALIR()
    {
        var error = Assert.Throws<AppException>(() => SiteHostingSettingsService.ValidateWpCliCommand("config set WP_AUTO_UPDATE_CORE true --raw"));
        Assert.Equal("wpcli.invalid_command", error.MessageKey);
    }

    [Fact]
    public async Task Durum_gercek_ayari_okur_olculemeyeni_kapali_gostermez()
    {
        var status = await Service(args => args switch
        {
            "config get WP_AUTO_UPDATE_CORE" => Ok("true\n"),
            "plugin list --fields=name,auto_update --format=json" => Ok("Notice: x\n[{\"name\":\"a\",\"auto_update\":\"on\"},{\"name\":\"b\",\"auto_update\":\"off\"}]"),
            _ => Fail("themes okunamadi")
        }).GetWordPressAutoUpdatesAsync("site.test");
        Assert.True(status.CoreMeasured);
        Assert.Equal("true", status.CoreValue);
        Assert.True(status.PluginsMeasured);
        Assert.Equal((2, 1), (status.PluginsTotal, status.PluginsOn));
        Assert.False(status.ThemesMeasured);
        Assert.False(status.AllEnabled);
        Assert.False(status.AllDisabled);
    }

    [Fact]
    public async Task Tanimsiz_sabit_varsayilan_sayilir_ve_hepsi_acikken_AllEnabled()
    {
        var undefinedCore = await Service(args => args.StartsWith("config", StringComparison.Ordinal)
            ? Fail("Error: The constant 'WP_AUTO_UPDATE_CORE' is undefined in the 'wp-config.php' file.") : Ok("[]"))
            .GetWordPressAutoUpdatesAsync("site.test");
        Assert.True(undefinedCore.CoreMeasured);
        Assert.Equal("default", undefinedCore.CoreValue);
        Assert.True(undefinedCore.AllDisabled);

        var all = await Service(args => args.StartsWith("config", StringComparison.Ordinal) ? Ok("true")
            : Ok("[{\"name\":\"a\",\"auto_update\":\"on\"}]")).GetWordPressAutoUpdatesAsync("site.test");
        Assert.True(all.AllEnabled);
    }

    [Fact]
    public async Task Hic_eklenti_ya_da_tema_yoksa_kismen_denmez()
    {
        var result = await Service(args => args.StartsWith("config", StringComparison.Ordinal) ? Ok()
            : Fail("Error: No plugins found.")).SetWordPressAutoUpdatesAsync("site.test", true);
        Assert.True(result.Steps[1].Succeeded); // eklentiler: yapılacak iş yok
        Assert.False(result.Steps[2].Succeeded); // temalar: asıl hata (mesaj "No themes" demiyor)
        var allEmpty = await Service(args => args.StartsWith("config", StringComparison.Ordinal) ? Ok()
            : Fail(args.StartsWith("plugin") ? "No plugins found." : "No themes found.")).SetWordPressAutoUpdatesAsync("site.test", true);
        Assert.True(allEmpty.Succeeded);
        Assert.False(allEmpty.PartiallyApplied);
    }
}
