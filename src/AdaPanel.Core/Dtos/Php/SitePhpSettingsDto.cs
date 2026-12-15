using System.ComponentModel.DataAnnotations;

namespace AdaPanel.Core.Dtos.Php;

/// <summary>
/// Site başına PHP ayarları (panel "PHP Settings"). Sitenin kök dizinindeki <c>.user.ini</c>
/// dosyasına yazılır; PHP bu dosyayı per-dizin okur (FastCGI/CGI).
/// </summary>
public sealed class SitePhpSettingsDto
{
    public PhpErrorLoggingDto? ErrorLogging { get; set; }
    public string SiteName { get; set; } = string.Empty;

    public string MemoryLimit { get; set; } = "256M";

    public int MaxExecutionTime { get; set; } = 120;

    public string UploadMaxFilesize { get; set; } = "64M";

    public string PostMaxSize { get; set; } = "64M";

    public bool DisplayErrors { get; set; }

    /// <summary>
    /// open_basedir izolasyonu açık mı. Açıkken PHP sitenin köküne (Laravel'de ApplicationRootPath,
    /// yani public'in ÜSTÜ) sınırlanır; yükleme/oturum/temp de site içindeki <c>tmp</c>'ye bağlanır,
    /// böylece ortak OS temp izin listesinden tamamen düşer. Diğer siteleri / panel verisini okuyamaz.
    /// <para>
    /// YENİ SİTELERDE VARSAYILAN AÇIK (paylaşımlı barındırmanın tanımı budur). Değer sitenin kökündeki
    /// <c>.user.ini</c>'den DEĞİL, paylaşılan php.ini'deki <c>[PATH=]</c> bloğundan okunur — kiracının
    /// silebildiği bir dosya izolasyon durumunun kaynağı olamaz.
    /// </para>
    /// </summary>
    public bool OpenBasedirEnabled { get; set; }

    /// <summary>.user.ini mevcut mu (yani daha önce özelleştirildi mi).</summary>
    public bool Configured { get; set; }

    /// <summary>phpredis (Redis) uzantısı PHP'de yüklü/etkin mi (global). UI'de "Etkin/Devre dışı" rozeti için.</summary>
    public bool RedisEnabled { get; set; }

    /// <summary>İzolasyon değişti ama sitenin havuzu yenilenemedi: değişiklik bir sonraki havuz dönüşünde geçerli olur.</summary>
    public bool PoolRecycleFailed { get; set; }

    /// <summary>
    /// IIS yükleme limiti (web.config) bu sitenin post_max_size değerinden KÜÇÜK: büyük yüklemeler 413 ile düşer. Bilerek
    /// ayarlanmış (Barındırma ekranı) ya da başarısız bir yazma olabilir; panel ezmez, kullanıcıya söyler.
    /// </summary>
    public bool IisUploadLimitBelowPostMax { get; set; }
}

public sealed class UpdateSitePhpSettingsRequest
{
    /// <summary>
    /// İstek bir KİRACI (müşteri) adına mı geliyor? Yalnız denetleyici koyar; JSON'dan okunmaz.
    /// Kiracı yolunda sunucu geneli yan etkiler (tüm php-cgi'yi öldürme, tüm FastCGI zaman aşımını
    /// yükseltme) KAPALIDIR: bir müşterinin ayar kaydı başka kiracıların PHP'sini kesemez.
    /// </summary>
    [global::System.Text.Json.Serialization.JsonIgnore]
    public bool TenantScope { get; set; }

    [Required]
    [RegularExpression(@"^-?\d+[KMG]?$")]
    [StringLength(16)]
    public string MemoryLimit { get; init; } = "256M";

    [Range(0, 3600)]
    public int MaxExecutionTime { get; init; } = 120;

    [Required]
    [RegularExpression(@"^\d+[KMG]?$")]
    [StringLength(16)]
    public string UploadMaxFilesize { get; init; } = "64M";

    [Required]
    [RegularExpression(@"^\d+[KMG]?$")]
    [StringLength(16)]
    public string PostMaxSize { get; init; } = "64M";

    public bool DisplayErrors { get; init; }

    /// <summary>
    /// open_basedir izolasyonunu aç/kapat. <c>null</c> = DOKUNMA (mevcut durum korunur).
    /// </summary>
    /// <remarks>
    /// Neden <c>bool?</c>: alan eskiden <c>bool</c> idi ve JSON'da hiç gönderilmediğinde <c>false</c>
    /// oluyordu. Yani yalnız "memory_limit" güncelleyen eski bir arayüz/istemci, farkında olmadan
    /// sitenin KİRACI İZOLASYONUNU KAPATIRDI. Bu depoda "bir taraf yazıyor, öteki sessizce
    /// başka şey anlıyor" hata sınıfı defalarca ölçüldü; söylenmeyen alan artık DEĞİŞTİRMEZ.
    /// </remarks>
    public bool? OpenBasedirEnabled { get; init; }
}
