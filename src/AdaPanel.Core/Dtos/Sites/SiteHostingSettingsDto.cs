namespace AdaPanel.Core.Dtos.Sites;

public sealed class SiteHostingSettingsDto
{
    public string SiteName { get; set; } = string.Empty;

    /// <summary>Musteri cagrisinda bant genisligi/baglanti siniri degerleri yok sayildi (yalniz yonetici/bayi degistirir).</summary>
    public bool TenantLimitsIgnored { get; set; }

    public long MaximumBandwidthBytesPerSecond { get; set; }

    public long MaximumConnections { get; set; }

    public string[] DeniedIpAddresses { get; set; } = [];

    public string RedirectUrl { get; set; } = string.Empty;

    public bool DirectoryBrowsingEnabled { get; set; }

    public string[] DefaultDocuments { get; set; } = ["index.html", "index.php", "Default.aspx", "default.asp"];

    public bool DetailedErrorsEnabled { get; set; }

    public bool StaticCompressionEnabled { get; set; } = true;

    public bool DynamicCompressionEnabled { get; set; }

    public long MaximumUploadBytes { get; set; } = 31_457_280;

    public bool HotlinkProtectionEnabled { get; set; }

    public string[] AllowedReferrerHosts { get; set; } = [];

    public string[] ProtectedExtensions { get; set; } = [];

    /// <summary>Durum koduna göre sitenin kendi hata belgeleri.</summary>
    public SiteErrorPageDto[] CustomErrorPages { get; set; } = [];

    /// <summary>Site bazlı uzantı → MIME türü eşlemeleri.</summary>
    public SiteMimeTypeDto[] MimeTypes { get; set; } = [];

    public bool HstsEnabled { get; set; }

    /// <summary>
    /// <c>max-age</c> saniyesi. Varsayılan 1 yıl (HSTS preload listesinin alt sınırı).
    /// </summary>
    public int HstsMaxAgeSeconds { get; set; } = 31_536_000;

    public bool HstsIncludeSubDomains { get; set; }

    public bool HstsPreload { get; set; }

    /// <summary>
    /// web.config'in DISKE indigi ve IIS'in onu okuyabildigi OLCUMU. Kayit yolunda doldurulur;
    /// okuma yolunda (durum dosyasindan gelen kayitta) OLCULMEDI kalir -- cunku o an bir yazma
    /// yapilmamistir ve gecmis bir olcumu bugunun gercegi gibi gostermek yalan olurdu.
    /// </summary>
    public WebConfigWriteMeasurement WebConfigWrite { get; set; } = WebConfigWriteMeasurement.Olculemedi();

    /// <summary>
    /// Sitenin mevcut web.config'i OKUNAMADI ya da bozuk XML (H1-13). Bu durumda ekran varsayilanlari gosterir
    /// ama KAYIT REDDEDILIR: panel kullanicinin dosyasinin ustune yazmaz. Okuma yolunda doldurulur, saklanmaz.
    /// </summary>
    public bool WebConfigReadFailed { get; set; }

    /// <summary>Okunamama nedeni (ekranda gosterilir); sorun yoksa bos.</summary>
    public string WebConfigReadDetail { get; set; } = string.Empty;

    /// <summary>web.config ipSecurity izin listesi kipinde (allowUnlisted="false"): listelenmeyen herkes engelli. Salt okunur bilgi.</summary>
    public bool IpAllowListMode { get; set; }

    /// <summary>İzin listesindeki (allowed="true") adresler. Panel bunları DEĞİŞTİRMEZ; yalnız gösterir.</summary>
    public string[] AllowedIpAddresses { get; set; } = [];

    /// <summary>web.config sürümü (SHA-256). Kayıt isteği bunu geri gönderir; arada dosya değiştiyse kayıt 409 ile durur.</summary>
    public string WebConfigVersion { get; set; } = string.Empty;
}
