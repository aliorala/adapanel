using AdaPanel.Core.Constants;
using AdaPanel.Core.Entities;
using AdaPanel.Data.Persistence;
using Microsoft.EntityFrameworkCore;

namespace AdaPanel.Infrastructure.Security;

/// <summary>
/// Erişim kurtarma bayrağının panel IP izin listesini temizleyen adımı.
/// <para>
/// Neden var: izin listesi yanlış kaydedilirse (kaydeden dışarıda kalırsa) panel her adresten 403 verir
/// ve kurtarma bayrağı yalnız kullanıcı kilitlerini ve IP engellerini temizlerdi; liste yerinde
/// kalıp panel kapalı kalıyordu. Liste temizlenince kısıt kalkar (kullanıcı yeniden tanımlar).
/// Değişiklik denetim kaydına yazılır; kaydı yazan çağıranın SaveChanges çağrısıdır.
/// </para>
/// </summary>
public static class AccessRecoveryAllowList
{
    /// <summary>Listeyi temizler ve denetim kaydını ekler (kaydetmez). Temizlenen adres sayısını döner; liste yoksa 0.</summary>
    public static async Task<int> ClearAsync(AdaPanelDbContext dbContext, CancellationToken cancellationToken = default)
    {
        var setting = await dbContext.Settings
            .FirstOrDefaultAsync(item => item.Key == PanelSettingKeys.AllowedIpAddresses, cancellationToken);
        if (setting is null || string.IsNullOrWhiteSpace(setting.Value))
        {
            return 0;
        }

        var count = setting.Value.Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries).Length;
        dbContext.Settings.Remove(setting);
        dbContext.AuditLogs.Add(new AuditLog
        {
            Action = "security.access_recovery.ip_allowlist_cleared",
            Resource = "security",
            Details = $"Erisim kurtarma bayragi panel IP izin listesini temizledi ({count} adres). Panel IP kisiti kalkti.",
            UserId = null,
            CreatedAtUtc = DateTime.UtcNow
        });
        return count;
    }
}
