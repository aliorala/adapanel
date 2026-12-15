using AdaPanel.Core.Dtos.Settings;
using AdaPanel.Infrastructure.Options;
using AdaPanel.Infrastructure.Services;
using AdaPanel.Infrastructure.Support;
using Xunit;

namespace AdaPanel.Infrastructure.Tests;

/// <summary>
/// Madde 73: ayardaki "tercih edilen port" servis komut satirindaki --urls portunu EZMEZ. Ayar uygulanmamissa bu
/// acikca soylenir ve e-posta baglantilari CALISAN (dinlenen) portu kullanir.
/// </summary>
public sealed class PanelHttpsPortAppliedTests : IDisposable
{
    private readonly string root = Path.Combine(Path.GetTempPath(), "adapanel-port-" + Guid.NewGuid().ToString("N"));

    public PanelHttpsPortAppliedTests() => Directory.CreateDirectory(root);

    public void Dispose()
    {
        try { Directory.Delete(root, recursive: true); } catch { }
    }

    private PanelPreferencesService Create(int activePort)
    {
        var options = Microsoft.Extensions.Options.Options.Create(
            new PanelRuntimeOptions { DataRoot = root, PreferredHttpsPort = 8890, ActiveHttpsPort = activePort });
        return new PanelPreferencesService(new JsonFileStore(options), options);
    }

    private UpdatePanelPreferencesRequest Request(int port) => new()
    {
        PanelName = "AdaPanel",
        DefaultLanguage = "tr",
        ThemeMode = "light",
        UiDensity = "compact",
        DefaultSiteRoot = Path.Combine(root, "siteler"),
        DefaultBackupRoot = Path.Combine(root, "backups"),
        ServerAddress = "panel.ornek.com",
        PreferredHttpsPort = port,
        LoginLockoutMinutes = 15,
        DefaultRuntimeProfile = "auto",
        InstallRuntimeIfMissing = true
    };

    [Fact]
    public async Task The_port_is_fixed_at_install_time_a_different_port_is_rejected_and_the_same_value_is_accepted()
    {
        var service = Create(activePort: 8890);

        var error = await Assert.ThrowsAsync<AdaPanel.Core.Common.AppException>(() => service.UpdateAsync(Request(9443)));
        Assert.Equal("settings.https_port_fixed", error.MessageKey);

        // Eski istemci GET'in dondurdugu (gercek) portu aynen geri yollar: kabul edilir.
        var saved = await service.UpdateAsync(Request(8890));
        Assert.Equal(8890, saved.PreferredHttpsPort);
        Assert.Equal(8890, saved.ActiveHttpsPort);
    }

    [Fact]
    public async Task A_stale_never_applied_value_on_disk_is_not_shown_the_real_port_is()
    {
        var options = Microsoft.Extensions.Options.Options.Create(
            new PanelRuntimeOptions { DataRoot = root, PreferredHttpsPort = 8890, ActiveHttpsPort = 8890 });
        var store = new JsonFileStore(options);
        await store.WriteAsync("config/panel-preferences.json", new PanelPreferencesDto { PreferredHttpsPort = 9443, ServerAddress = "panel.ornek.com" });

        var read = await new PanelPreferencesService(store, options).GetAsync();

        Assert.Equal(8890, read.PreferredHttpsPort);
    }

    [Fact]
    public void Link_priority_is_public_host_then_explicit_measured_port_then_preference()
    {
        // 1) Panel alan adi (IIS ters vekil, 443) tanimliysa onu kullanir; ic port yazilmaz.
        var proxied = new PanelPreferencesDto { ServerAddress = "203.0.113.5", PanelHostName = "panel.ornek.com", PreferredHttpsPort = 8890, ActiveHttpsPort = 8890 };
        Assert.Equal("https://panel.ornek.com", PanelAddress.BuildBaseUrl(proxied.LinkServerAddress, proxied.LinkPort));

        // 2) Tanim yok: olculen ic port.
        var plain = new PanelPreferencesDto { ServerAddress = "203.0.113.5", PreferredHttpsPort = 9443, ActiveHttpsPort = 8890 };
        Assert.Equal("https://203.0.113.5:8890", PanelAddress.BuildBaseUrl(plain.LinkServerAddress, plain.LinkPort));

        // 3) Adreste acik port yazili (NAT / port yonlendirme, eski kayit): o kazanir.
        var nat = new PanelPreferencesDto { ServerAddress = "203.0.113.5:9443", PreferredHttpsPort = 8890, ActiveHttpsPort = 8890 };
        Assert.Equal("https://203.0.113.5:9443", PanelAddress.BuildBaseUrl(nat.LinkServerAddress, nat.LinkPort));

        // 4) Olculmediyse kayitli tercih.
        var unmeasured = new PanelPreferencesDto { ServerAddress = "203.0.113.5", PreferredHttpsPort = 9443, ActiveHttpsPort = 0 };
        Assert.Equal("https://203.0.113.5:9443", PanelAddress.BuildBaseUrl(unmeasured.LinkServerAddress, unmeasured.LinkPort));
    }

    [Fact]
    public void Every_email_link_builder_uses_the_working_port_not_the_raw_preference()
    {
        var files = new[]
        {
            ("src", "AdaPanel.Infrastructure", "Services", "AuthService.cs"),
            ("src", "AdaPanel.Infrastructure", "Services", "ParolaSifirlamaPostasi.cs"),
            ("src", "AdaPanel.Infrastructure", "Services", "UserManagementService.cs"),
            ("src", "AdaPanel.Api", "Controllers", "MailListPublicController.cs")
        };
        foreach (var file in files)
        {
            var path = ScriptTestHost.ScriptPath(file.Item1, file.Item2, file.Item3, file.Item4);
            var text = File.ReadAllText(path);
            Assert.Contains("LinkPort", text);
            Assert.Contains("LinkServerAddress", text);
            Assert.DoesNotContain("preferences.PreferredHttpsPort", text);
        }
    }
}
