namespace AdaPanel.Core.Dtos.Components;

/// <summary>
/// Bileşen kaldırma seçenekleri. VARSAYILAN VERİYİ KORUR: yalnız program dosyaları ve servis gider.
/// </summary>
/// <remarks>
/// Veriyi silmek AYRI ve AÇIK bir istektir: <see cref="DeleteData"/> true olmalı VE
/// <see cref="ConfirmationName"/> bileşenin görünen adı (ya da kimliği) ile birebir eşleşmeli.
/// Denetim sunucuda yapılır; yalnız arayüzde bırakılmaz (API/MCP çağıranı da aynı kuralla karşılaşır).
/// </remarks>
public sealed class ComponentRemovalOptions
{
    public bool DeleteData { get; init; }

    public string? ConfirmationName { get; init; }
}

/// <summary>Kaldırma penceresinin göstereceği etki: veri nerede kalır, neler durur.</summary>
public sealed class ComponentRemovalImpactDto
{
    public string ComponentId { get; set; } = string.Empty;

    public string DisplayName { get; set; } = string.Empty;

    /// <summary>Bu bileşen müşteri verisi tutar mı (veritabanı, posta kutusu, önbellek verisi).</summary>
    public bool HoldsData { get; set; }

    /// <summary>"database", "mail", "cache", "webmail" ya da boş.</summary>
    public string DataKind { get; set; } = string.Empty;

    /// <summary>Şu an diskte bulunan ve kaldırmada KORUNACAK veri yolları.</summary>
    public IReadOnlyList<string> DataPaths { get; set; } = [];

    /// <summary>Panelin hiç dokunmadığı, bileşen dışındaki veri yolları (ör. Docker imaj/hacim klasörü).</summary>
    public IReadOnlyList<string> ExternalDataPaths { get; set; } = [];

    /// <summary>Veri silme onayı için kullanıcının yazması gereken ad.</summary>
    public string ConfirmationName { get; set; } = string.Empty;

    /// <summary>Hizmeti duracak panel kaynakları (kontrolcü doldurur): veritabanı adları.</summary>
    public IReadOnlyList<string> AffectedDatabases { get; set; } = [];

    /// <summary>Hizmeti duracak posta alan adları (kontrolcü doldurur).</summary>
    public IReadOnlyList<string> AffectedMailDomains { get; set; } = [];

    /// <summary>Etkilenen kaynak listesi ÖLÇÜLEBİLDİ mi. false = liste eksik olabilir, "yok" demek değildir.</summary>
    public bool AffectedMeasured { get; set; } = true;
}
