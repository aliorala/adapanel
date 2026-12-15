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
    /// <summary>Aynı kurtarma bayrağı en çok kaç açılışta yeniden denenir (sonsuza dek tekrarlamaz).</summary>
    public const int MaxRetryBoots = 3;

    /// <summary>İlk denemede silinemeyen IP engellerinin adları ve kaçıncı yeniden deneme olduğu. Bayrak dosyasının içeriği.</summary>
    public sealed record RetryFlag(int Attempt, IReadOnlyList<string> Rules);

    /// <summary>
    /// Sonraki bayrak durumu: null = bayrak SİLİNİR. IP engellerinin hepsi kalktıysa, ölçülemediyse (liste okunamadı; adı bilinmeyen
    /// kuralı sonsuza dek aramayız) ya da deneme hakkı bittiyse silinir. Aksi halde YALNIZ silinemeyen kuralların adları ve
    /// artan sayaçla kalır: sonraki açılış yalnız onları dener, kurtarmadan SONRA eklenen yeni engellere dokunmaz.
    /// </summary>
    public static RetryFlag? NextFlag(FirewallBlockCleanupReport report, int previousAttempt)
    {
        if (report.Temiz || !report.Measured || report.Remaining.Count == 0) return null;
        return previousAttempt + 1 >= MaxRetryBoots ? null : new RetryFlag(previousAttempt + 1, [.. report.Remaining]);
    }

    /// <summary>Bayrak bir yeniden deneme bayrağıysa içeriğini okur; olağan (boş) bayrak ya da okunamayan içerik için null.</summary>
    public static RetryFlag? TryReadRetryFlag(string flagPath)
    {
        try
        {
            var node = JsonNode.Parse(File.ReadAllText(flagPath));
            var rules = (node?["rules"] as JsonArray)?.Select(item => item?.GetValue<string>() ?? string.Empty)
                .Where(name => name.StartsWith(IpBlockService.RulePrefix, StringComparison.Ordinal)).ToArray();
            var attempt = node?["attempt"]?.GetValue<int>();
            return rules is null || attempt is null ? null : new RetryFlag(attempt.Value, rules);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or JsonException or InvalidOperationException or FormatException)
        {
            return null;
        }
    }

    public static string SerializeRetryFlag(RetryFlag flag) =>
        new JsonObject { ["attempt"] = flag.Attempt, ["rules"] = new JsonArray([.. flag.Rules.Select(name => (JsonNode?)JsonValue.Create(name))]) }.ToJsonString();

    public static async Task<FirewallBlockCleanupReport> ClearAsync(
        string stateFilePath,
        IIpBlockRuleWriter ruleWriter,
        ILogger logger,
        CancellationToken cancellationToken = default,
        IReadOnlyCollection<string>? onlyRules = null)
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
            // onlyRules verilmişse (yeniden deneme) YALNIZ o adlar işlenir: kurtarmadan sonra eklenen yeni engeller korunur.
            if (node is null || string.IsNullOrWhiteSpace(name) || !name.StartsWith(IpBlockService.RulePrefix, StringComparison.Ordinal) ||
                (onlyRules is not null && !onlyRules.Contains(name, StringComparer.Ordinal)))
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
