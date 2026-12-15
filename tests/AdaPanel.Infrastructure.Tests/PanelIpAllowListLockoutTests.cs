using AdaPanel.Core.Common;
using AdaPanel.Core.Constants;
using AdaPanel.Core.Dtos.Security;
using AdaPanel.Data.Persistence;
using AdaPanel.Infrastructure.Options;
using AdaPanel.Infrastructure.Security;
using AdaPanel.Infrastructure.Services;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace AdaPanel.Infrastructure.Tests;

/// <summary>
/// Madde 19: panel IP izin listesi kaydedeni dışarıda bırakamaz; erişim kurtarma bayrağı listeyi temizler.
/// </summary>
public sealed class PanelIpAllowListLockoutTests : IDisposable
{
    private readonly SqliteConnection baglanti = new("Filename=:memory:");
    private readonly AdaPanelDbContext db;
    private readonly RecordingAuditService denetim = new();
    private readonly PanelSecurityService servis;

    public PanelIpAllowListLockoutTests()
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

    private static UpdateSecuritySettingsRequest Istek(params string[] ipler) =>
        new() { SecureEntryPath = "yonetim", AllowedIpAddresses = ipler };

    [Fact]
    public async Task ListWithoutTheCallersAddress_IsRefusedAndNothingIsStored()
    {
        var hata = await Assert.ThrowsAsync<AppException>(() =>
            servis.UpdateSettingsAsync(Istek("203.0.113.5"), Guid.NewGuid(), "198.51.100.7"));

        Assert.Equal("security.ip_self_lockout", hata.MessageKey);
        Assert.Equal("198.51.100.7", hata.Details);
        Assert.Empty(db.Settings.Local);
        Assert.Empty(denetim.Actions);
    }

    [Fact]
    public async Task ListWithoutAnyKnownCaller_IsRefused()
    {
        var hata = await Assert.ThrowsAsync<AppException>(() =>
            servis.UpdateSettingsAsync(Istek("203.0.113.5"), Guid.NewGuid(), null));

        Assert.Equal("security.ip_self_lockout", hata.MessageKey);
    }

    [Fact]
    public async Task ListContainingTheCaller_IsAccepted_EvenWhenSeenAsIpv4MappedIpv6()
    {
        var sonuc = await servis.UpdateSettingsAsync(Istek("198.51.100.7", "203.0.113.5"), Guid.NewGuid(), "::ffff:198.51.100.7");

        Assert.True(sonuc.HasIpRestrictions);
        Assert.Contains("security.settings.updated", denetim.Actions);
    }

    [Fact]
    public async Task EmptyList_RemovesTheRestrictionInsteadOfLockingEveryoneOut()
    {
        var sonuc = await servis.UpdateSettingsAsync(Istek(" ", ""), Guid.NewGuid(), "198.51.100.7");

        Assert.False(sonuc.HasIpRestrictions);
        Assert.True(await servis.IsIpAllowedAsync("203.0.113.99"));
    }

    [Fact]
    public async Task InvalidEntryOrCidr_IsRefused()
    {
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            servis.UpdateSettingsAsync(Istek("198.51.100.7", "10.0.0.0/8"), Guid.NewGuid(), "198.51.100.7"));
        Assert.Empty(db.Settings.Local);
    }

    [Fact]
    public async Task AccessRecovery_ClearsTheAllowList_AndWritesAnAuditRecord()
    {
        db.Settings.Add(new AdaPanel.Core.Entities.PanelSetting { Key = PanelSettingKeys.AllowedIpAddresses, Value = "203.0.113.5,203.0.113.6", UpdatedAtUtc = DateTime.UtcNow });
        await db.SaveChangesAsync();
        Assert.False(await servis.IsIpAllowedAsync("198.51.100.7"));

        var temizlenen = await AccessRecoveryAllowList.ClearAsync(db);
        await db.SaveChangesAsync();

        Assert.Equal(2, temizlenen);
        Assert.True(await servis.IsIpAllowedAsync("198.51.100.7"));
        Assert.Single(db.AuditLogs.Where(k => k.Action == "security.access_recovery.ip_allowlist_cleared"));
    }

    [Fact]
    public async Task AccessRecovery_WithNoList_ChangesNothing()
    {
        Assert.Equal(0, await AccessRecoveryAllowList.ClearAsync(db));
        await db.SaveChangesAsync();
        Assert.Empty(db.AuditLogs);
    }
}
