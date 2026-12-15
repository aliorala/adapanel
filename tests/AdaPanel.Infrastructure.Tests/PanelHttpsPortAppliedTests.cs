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
    public async Task A_saved_port_that_differs_from_the_listening_port_is_reported_as_not_applied_and_links_keep_the_working_port()
    {
        var service = Create(activePort: 8890);

        var saved = await service.UpdateAsync(Request(9443));
        var read = await service.GetAsync();

        foreach (var dto in new[] { saved, read })
        {
            Assert.Equal(9443, dto.PreferredHttpsPort);
            Assert.Equal(8890, dto.ActiveHttpsPort);
            Assert.True(dto.HttpsPortNotApplied);
            Assert.Equal(8890, dto.LinkPort);
            Assert.Equal("https://panel.ornek.com:8890", PanelAddress.BuildBaseUrl(dto.ServerAddress, dto.LinkPort));
        }
        // Port degisikligi "yeniden baslat" demez: yeniden baslatma da uygulamaz.
        Assert.False(saved.RestartRequired);
    }

    [Fact]
    public async Task When_the_listening_port_was_not_measured_nothing_is_claimed_and_the_preference_is_used()
    {
        var service = Create(activePort: 0);

        var saved = await service.UpdateAsync(Request(9443));

        Assert.False(saved.HttpsPortNotApplied);
        Assert.Equal(9443, saved.LinkPort);
    }

    [Fact]
    public async Task Matching_ports_report_applied()
    {
        var service = Create(activePort: 8890);

        var saved = await service.UpdateAsync(Request(8890));

        Assert.False(saved.HttpsPortNotApplied);
        Assert.Equal(8890, saved.LinkPort);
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
            Assert.DoesNotContain("preferences.PreferredHttpsPort", text);
        }
    }
}
