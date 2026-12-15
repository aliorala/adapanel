using System.Text.Json;
using System.Text.Json.Nodes;
using AdaPanel.Core.Dtos.Firewall;
using Microsoft.Extensions.Logging;

namespace AdaPanel.Infrastructure.Firewall;

/// <summary>
/// Erişim kurtarma bayrağının PANELİN IP engellerini (<c>AdaPanel IpBlock &lt;id&gt;</c>) kaldıran adımı (madde 56).
/// </summary>
/// <remarks>
/// <para>
/// Eskiden bayrak yalnız brute-force engellerini ve "AdaPanel Block*" kurallarını temizliyordu; Engeller
/// ekranından eklenen IpBlock kuralları yerinde kalıyordu. Yönetici kendi ağını engellediyse (kilitlenme
/// koruması yalnız oturum adresine bakar) panele dönemiyor, bayrak da işe yaramıyordu.
/// </para>
/// <para>
/// YALNIZ panelin kurallarına dokunur: kural adı <see cref="IpBlockService.RulePrefix"/> ile başlamıyorsa
/// (durum dosyası elle düzenlenmiş olabilir) o girdiye ve kurala DOKUNULMAZ. Kural kaldırıldığı geri okunarak
/// doğrulanmadan kayıt silinmez; kaldırılamayanlar kayıtta KALIR ve ADIYLA raporlanır.
/// </para>
/// </remarks>
public static class IpBlockRecovery
{
    public static async Task<FirewallBlockCleanupReport> ClearAsync(
        string stateFilePath,
        IIpBlockRuleWriter ruleWriter,
        ILogger logger,
        CancellationToken cancellationToken = default)
    {
        if (!File.Exists(stateFilePath))
        {
            return FirewallBlockCleanupReport.Bos;
        }

        JsonArray entries;
        try
        {
            entries = JsonNode.Parse(await File.ReadAllTextAsync(stateFilePath, cancellationToken)) as JsonArray
                ?? throw new JsonException("ip-blocklist.json is not an array");
        }
        catch (Exception exception) when (exception is JsonException or IOException or UnauthorizedAccessException)
        {
            // Okunamadı: "engel yok" DENMEZ.
            logger.LogWarning(exception, "Erişim kurtarma: IP engel listesi okunamadı; IP engellerine ne olduğu ÖLÇÜLEMEDİ.");
            return FirewallBlockCleanupReport.Olculemedi;
        }

        var removed = new List<string>();
        var remaining = new List<string>();
        var keep = new JsonArray();
        foreach (var node in entries)
        {
            var name = node?["ruleName"]?.GetValue<string>();
            if (node is null || string.IsNullOrWhiteSpace(name) || !name.StartsWith(IpBlockService.RulePrefix, StringComparison.Ordinal))
            {
                if (node is not null)
                {
                    keep.Add(node.DeepClone());
                }

                continue;
            }

            var (done, error) = await ruleWriter.RemoveAsync(name, cancellationToken);
            if (done)
            {
                removed.Add(name);
            }
            else
            {
                logger.LogWarning("Erişim kurtarma: IP engel kuralı '{Rule}' kaldırılamadı: {Error}", name, error);
                remaining.Add(name);
                keep.Add(node.DeepClone());
            }
        }

        if (removed.Count > 0)
        {
            await File.WriteAllTextAsync(
                stateFilePath,
                keep.ToJsonString(new JsonSerializerOptions { WriteIndented = true }),
                cancellationToken);
        }

        return new FirewallBlockCleanupReport(true, removed, remaining);
    }
}
