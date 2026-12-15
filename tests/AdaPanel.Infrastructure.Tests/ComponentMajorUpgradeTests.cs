using AdaPanel.Core.Common;
using AdaPanel.Core.Dtos.Components;
using AdaPanel.Core.Entities;
using AdaPanel.Core.Enums;
using AdaPanel.Infrastructure.Bootstrap;
using Xunit;

namespace AdaPanel.Infrastructure.Tests;

/// <summary>Madde 70: ana sürüm atlaması açık onay ister; otomatik güncelleme onay göndermez.</summary>
public sealed class ComponentMajorUpgradeTests
{
    private static InstalledComponent Installed(string version, ComponentInstallStatus status = ComponentInstallStatus.Installed)
        => new() { ComponentId = "adminer", Version = version, Status = status };

    private static ComponentManifestItemDto Target(string version) => new() { Id = "adminer", Version = version };

    [Fact]
    public void Onaysiz_ana_surum_atlamasi_hicbir_sey_yapilmadan_reddedilir()
    {
        var hata = Assert.Throws<AppException>(() =>
            ComponentBootstrapper.EnsureMajorUpgradeConfirmed(Target("5.4.2"), Installed("4.8.1"), confirmed: false));

        Assert.Equal("software.major_upgrade_confirmation_required", hata.MessageKey);
        Assert.Contains("Installed=4.8.1", hata.Details);
        Assert.Contains("Available=5.4.2", hata.Details);
    }

    [Fact]
    public void Onayli_gecis_ayni_seri_alt_surum_ve_olculemeyen_surum_engellenmez()
    {
        ComponentBootstrapper.EnsureMajorUpgradeConfirmed(Target("5.4.2"), Installed("4.8.1"), confirmed: true);
        ComponentBootstrapper.EnsureMajorUpgradeConfirmed(Target("4.9.0"), Installed("4.8.1"), confirmed: false);
        ComponentBootstrapper.EnsureMajorUpgradeConfirmed(Target("latest"), Installed("4.8.1"), confirmed: false);
        ComponentBootstrapper.EnsureMajorUpgradeConfirmed(Target("5.4.2"), Installed("unknown"), confirmed: false);
        // Ilk kurulum / basarisiz kayit / geri alma (daha dusuk ana surum) engel degil.
        ComponentBootstrapper.EnsureMajorUpgradeConfirmed(Target("5.4.2"), null, confirmed: false);
        ComponentBootstrapper.EnsureMajorUpgradeConfirmed(Target("5.4.2"), Installed("4.8.1", ComponentInstallStatus.Failed), confirmed: false);
        ComponentBootstrapper.EnsureMajorUpgradeConfirmed(Target("4.8.1"), Installed("5.4.2"), confirmed: false);
    }
}
