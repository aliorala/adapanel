namespace AdaPanel.Core.Dtos.Databases;

/// <summary>
/// "Uzak Veritabanı Erişimi" durumu: 3306 portunun Windows Güvenlik Duvarı'nda GERÇEKTE hangi adreslere
/// açık olduğu ve bu adreslerin hangi veritabanı kullanıcı kayıtlarından geldiği. Adres kaynağı
/// kullanıcı başına uzak erişim kayıtlarıdır; bu ekrandan adres yazılamaz.
/// </summary>
public sealed class RemoteDbAccessDto
{
    /// <summary>Güvenlik duvarında kural var mı (okunamadıysa false ve <see cref="WarningKey"/> dolu).</summary>
    public bool Enabled { get; set; }

    /// <summary>Eski istemciler için: kuralın GERÇEK adreslerinden "Any" dışındakiler. Yazılabilir bir alan değildir.</summary>
    public string AllowedIp { get; set; } = string.Empty;

    /// <summary>Kuralın şu an izin verdiği adresler ("Any" dahil).</summary>
    public IReadOnlyList<string> FirewallAddresses { get; set; } = [];

    /// <summary>Kural her adrese açık.</summary>
    public bool AnywhereOpen { get; set; }

    /// <summary>Kural durumu doğrulanamadıysa i18n anahtarı; boş = sorun yok.</summary>
    public string WarningKey { get; set; } = string.Empty;

    /// <summary>Adreslerin kaynağı: uzak erişimi açık olan kullanıcılar.</summary>
    public IReadOnlyList<RemoteDbAccessSourceDto> Sources { get; set; } = [];

    /// <summary>Masaüstü istemcinin bağlanacağı sunucu adresi (panel sunucu adresi).</summary>
    public string ServerHost { get; set; } = string.Empty;

    public int Port { get; set; } = 3306;
}

public sealed class RemoteDbAccessSourceDto
{
    public string Engine { get; init; } = string.Empty;

    public string UserName { get; init; } = string.Empty;

    /// <summary>allowlist | anywhere</summary>
    public string Mode { get; init; } = string.Empty;

    public IReadOnlyList<string> Origins { get; init; } = [];
}

public sealed class UpdateRemoteDbAccessRequest
{
    public bool Enabled { get; init; }

    /// <summary>
    /// KULLANILMAZ: adresler kullanıcı kayıtlarından gelir. Etkinleştirirken dolu gelirse istek
    /// anlaşılır bir hatayla reddedilir (eski istemci, yazdığı IP'nin uygulanmadığını bilsin);
    /// kapatırken yok sayılır, kapatma her koşulda çalışır.
    /// </summary>
    public string? AllowedIp { get; init; }

    /// <summary>Kayıtlarda "her yer" varsa etkinleştirme için ayrıca onay.</summary>
    public bool ConfirmAnywhere { get; init; }
}
