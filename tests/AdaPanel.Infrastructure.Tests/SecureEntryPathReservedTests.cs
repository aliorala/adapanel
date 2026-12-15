using AdaPanel.Core.Common;
using AdaPanel.Core.Constants;
using AdaPanel.Core.Dtos.Security;
using AdaPanel.Core.Entities;
using AdaPanel.Data.Persistence;
using AdaPanel.Infrastructure.Options;
using AdaPanel.Infrastructure.Services;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace AdaPanel.Infrastructure.Tests;

/// <summary>Madde 54: ayrılmış ad gizli giriş yolu olarak kaydedilemez; eskiden kaydedilmişse panel güvenli varsayılanla açılır.</summary>
public sealed class SecureEntryPathReservedTests : IDisposable
{
    private readonly SqliteConnection baglanti = new("Filename=:memory:");
    private readonly AdaPanelDbContext db;
    private readonly RecordingAuditService denetim = new();
    private readonly PanelSecurityService servis;

    public SecureEntryPathReservedTests()
    {
        baglanti.Open();
        db = new AdaPanelDbContext(new DbContextOptionsBuilder<AdaPanelDbContext>().UseSqlite(baglanti).Options);
        db.Database.EnsureCreated();
        servis = new PanelSecurityService(db, denetim, Microsoft.Extensions.Options.Options.Create(new PanelRuntimeOptions()));
    }

    public void Dispose()
    {
        db.Dispose();
        baglanti.Dispose();
    }

    [Theory]
    [InlineData("api")]
    [InlineData("MCP")]
    [InlineData("/assets/")]
    public async Task Ayrilmis_ad_kaydedilmez(string ad)
    {
        var hata = await Assert.ThrowsAsync<AppException>(() =>
            servis.UpdateSettingsAsync(new UpdateSecuritySettingsRequest { SecureEntryPath = ad }, Guid.NewGuid(), "198.51.100.7"));

        Assert.Equal("security.secure_path_reserved", hata.MessageKey);
        Assert.Empty(db.Settings.Local);
        Assert.Empty(denetim.Actions);
    }

    [Fact]
    public async Task Zaten_ayrilmis_adla_kayitliysa_panel_guvenli_varsayilanla_acilir()
    {
        db.Settings.Add(new PanelSetting { Key = PanelSettingKeys.SecureEntryPath, Value = "api", UpdatedAtUtc = DateTime.UtcNow });
        await db.SaveChangesAsync();

        Assert.Equal(SecureEntryPathRules.SafeDefault, await servis.GetSecureEntryPathAsync());
        Assert.Equal("/panel", (await servis.GetSettingsAsync()).SecureEntryPath);
    }

    [Fact]
    public async Task Normal_ad_aynen_doner()
    {
        db.Settings.Add(new PanelSetting { Key = PanelSettingKeys.SecureEntryPath, Value = "yonetim", UpdatedAtUtc = DateTime.UtcNow });
        await db.SaveChangesAsync();

        Assert.Equal("yonetim", await servis.GetSecureEntryPathAsync());
    }
}
