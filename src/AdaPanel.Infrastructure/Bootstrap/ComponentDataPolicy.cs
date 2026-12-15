using AdaPanel.Core.Common;
using AdaPanel.Core.Dtos.Components;

namespace AdaPanel.Infrastructure.Bootstrap;

/// <summary>
/// Hangi bileşen müşteri verisi tutar, o veri nerede durur. Kaldırma, güncelleme ve yeniden kurulum
/// aynı tablodan okur; iki yerde iki liste tutulmaz.
/// </summary>
/// <remarks>
/// Kural: KALDIRMA VERİYİ KORUR. Yalnız program dosyaları ve servis gider. Veriyi silmek
/// <see cref="ComponentRemovalOptions.DeleteData"/> + bileşen adını yazma onayı ister
/// (<see cref="EnsureDeletionConfirmed"/>); denetim sunucudadır, arayüz yalnız kolaylıktır.
/// </remarks>
internal static class ComponentDataPolicy
{
    /// <summary>Kurulum dizinine göre kullanıcı verisi yolları (silinirse müşteri veri kaybeder).</summary>
    internal static IReadOnlyList<string> UserDataPaths(string componentId)
        => (componentId ?? string.Empty).Trim().ToLowerInvariant() switch
        {
            "mariadb-11" or "mysql-8" or "postgresql-16" => ["data"],
            // Posta kutuları data/, üretilmiş yapılandırma (yönetici kimliği dahil) etc/ altında.
            "stalwart-mail" => ["data", "etc"],
            // dump.rdb / appendonly dosyaları AdaRedis'in `dir` ayarıyla data/ altına yazılır.
            "redis" => ["data"],
            // MailEnable kendi kurulum dizininde posta alanlarını, yapılandırmayı ve kuyrukları tutar.
            "mailenable-standard" => ["Config", "Postoffices", "Queues", "Bad Mail"],
            "roundcube" => ["adapanel-data"],
            _ => []
        };

    /// <summary>Panelin kaldırmada hiç dokunmadığı, bileşen dizini dışındaki veri yolları.</summary>
    internal static IReadOnlyList<string> ExternalDataPaths(string componentId)
        => (componentId ?? string.Empty).Trim().ToLowerInvariant() switch
        {
            // dockerd varsayılan data-root'u (imajlar, hacimler, kapsayıcı durumu). Kaldırma bunu silmez.
            "docker-engine" => [Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), "docker")],
            _ => []
        };

    internal static string Kind(string componentId)
        => (componentId ?? string.Empty).Trim().ToLowerInvariant() switch
        {
            "mariadb-11" or "mysql-8" or "postgresql-16" => "database",
            "stalwart-mail" or "mailenable-standard" => "mail",
            "redis" => "cache",
            "roundcube" => "webmail",
            "docker-engine" => "containers",
            _ => string.Empty
        };

    internal static bool HoldsData(string componentId)
        => UserDataPaths(componentId).Count > 0 || ExternalDataPaths(componentId).Count > 0;

    /// <summary>Diskte gerçekten var olan veri yolları (mutlak).</summary>
    internal static IReadOnlyList<string> ExistingDataPaths(string componentId, string installDirectory)
    {
        if (string.IsNullOrWhiteSpace(installDirectory)) return [];
        var root = Path.GetFullPath(installDirectory);
        return UserDataPaths(componentId)
            .Select(relative => Path.GetFullPath(Path.Combine(root, relative)))
            .Where(path => Directory.Exists(path) || File.Exists(path))
            .ToArray();
    }

    /// <summary>
    /// Veri silme isteğini SUNUCUDA doğrular: bileşenin adı ya da kimliği birebir yazılmış olmalı
    /// (büyük/küçük harf ve baştaki/sondaki boşluk hariç).
    /// </summary>
    internal static void EnsureDeletionConfirmed(
        string componentId, string displayName, ComponentRemovalOptions? options)
    {
        if (options is null || !options.DeleteData) return;
        var typed = (options.ConfirmationName ?? string.Empty).Trim();
        if (typed.Length > 0 &&
            (string.Equals(typed, (displayName ?? string.Empty).Trim(), StringComparison.OrdinalIgnoreCase) ||
             string.Equals(typed, (componentId ?? string.Empty).Trim(), StringComparison.OrdinalIgnoreCase)))
            return;

        throw new AppException("software.remove.data_confirmation_required", 400, 400,
            $"Component={componentId}\r\nExpected the component name '{displayName}' to confirm deleting its data.");
    }
}
