using AdaPanel.Core.Common;
using AdaPanel.Core.Dtos.Users;
using AdaPanel.Core.Interfaces;
using AdaPanel.Infrastructure.Options;
using AdaPanel.Infrastructure.Security;
using AdaPanel.Infrastructure.Services;
using AdaPanel.Infrastructure.Support;
using Xunit;

namespace AdaPanel.Infrastructure.Tests;

/// <summary>
/// Abonelik bitiş günü, Türkiye saatiyle gün SONUNA kadar açıktır (eskiden 03:00'te kapanıyordu).
/// </summary>
public sealed class AbonelikBitisGunuTests : IDisposable
{
    private readonly string kok = Path.Combine(Path.GetTempPath(), "ada-bitis-" + Guid.NewGuid().ToString("N"));
    private readonly ServicePlanService planlar;
    private readonly CustomerScopeService kapsamlar;

    public AbonelikBitisGunuTests()
    {
        Directory.CreateDirectory(kok);
        var store = new JsonFileStore(
            Microsoft.Extensions.Options.Options.Create(new PanelRuntimeOptions { DataRoot = kok }));
        planlar = new ServicePlanService(store);
        kapsamlar = new CustomerScopeService(store, planlar, new AskiDenetimKaydiDurustlukTests.TavansizServis(), new ResellerSiteAssignmentTests.KullanilmayanSiteServisi());
    }

    public void Dispose()
    {
        try { Directory.Delete(kok, recursive: true); } catch { /* en iyi caba */ }
    }

    // ESKI KAYIT: ekran ve plan suresi bitis gununu "00:00 UTC" olarak yazmisti.
    private static readonly DateTime EskiKayit = new(2026, 12, 20, 0, 0, 0, DateTimeKind.Utc);

    [Theory]
    [InlineData("2026-12-20T00:00:01Z", false)] // Turkiye 03:00: eski kural burada kapatiyordu
    [InlineData("2026-12-20T09:00:00Z", false)] // Turkiye 12:00
    [InlineData("2026-12-20T20:59:59Z", false)] // Turkiye 23:59:59
    [InlineData("2026-12-20T21:00:00Z", true)]  // Turkiye ertesi gun 00:00
    [InlineData("2026-12-21T10:00:00Z", true)]
    public void Bitis_gunu_Turkiye_saatiyle_gun_SONUNA_kadar_acik_kalir(string simdi, bool beklenen)
    {
        var an = DateTime.Parse(simdi, null, System.Globalization.DateTimeStyles.AdjustToUniversal);
        Assert.Equal(beklenen, SubscriptionExpiry.IsExpired(EskiKayit, an));
    }

    [Fact]
    public void Suresiz_abonelik_asla_dolmaz()
        => Assert.False(SubscriptionExpiry.IsExpired(null, DateTime.UtcNow));

    [Fact]
    public void Kapsamin_IsExpired_ayni_kurali_kullanir()
    {
        var bugun = SubscriptionExpiry.TodayStoredValue(DateTime.UtcNow);
        Assert.False(new CustomerScope([], 0, 0, 0, 0, 0, ExpiresAtUtc: bugun).IsExpired);
        Assert.True(new CustomerScope([], 0, 0, 0, 0, 0, ExpiresAtUtc: bugun.AddDays(-1)).IsExpired);
    }

    [Fact]
    public async Task Plan_suresi_bugunun_Turkiye_gununden_sayilir_ve_gun_sonunda_biter()
    {
        var plan = await planlar.CreatePlanAsync(new ServicePlanRequest { Name = "30 gun", ValidityDays = 30 });
        var kullanici = Guid.NewGuid();

        await kapsamlar.SetPlanAsync(kullanici, plan.Id);

        var bitis = (await kapsamlar.GetScopeAsync(kullanici)).ExpiresAtUtc;
        Assert.Equal(SubscriptionExpiry.TodayStoredValue(DateTime.UtcNow).AddDays(30), bitis);
        // 30. gunun icinde acik, ertesi gun kapali.
        Assert.False(SubscriptionExpiry.IsExpired(bitis, bitis!.Value.AddHours(20)));
        Assert.True(SubscriptionExpiry.IsExpired(bitis, bitis!.Value.AddHours(21)));
    }
}
