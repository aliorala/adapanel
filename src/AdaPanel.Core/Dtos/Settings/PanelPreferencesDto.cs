namespace AdaPanel.Core.Dtos.Settings;

public sealed class PanelPreferencesDto
{
    public ServerAddressDnsSyncDto? ServerAddressDnsSync { get; set; }
    public string PanelName { get; set; } = "AdaPanel";

    public string DefaultLanguage { get; set; } = "tr";

    public string ThemeMode { get; set; } = "light";

    public string UiDensity { get; set; } = "compact";

    public string DefaultSiteRoot { get; set; } = "C:\\inetpub\\wwwroot";

    public string DefaultBackupRoot { get; set; } = "%ProgramData%\\AdaPanel\\backups";

    public string ServerAddress { get; set; } = string.Empty;

    /// <summary>
    /// <see cref="ServerAddress"/> internetten açılabilecek bir ad/adres mi (TÜRETİLMİŞ alan).
    /// </summary>
    /// <remarks>
    /// <para>
    /// Kayda yazılan bir tercih DEĞİLDİR; okuma yolunda <c>PanelAddress.IsExternallyReachable</c>
    /// ile her seferinde yeniden hesaplanır (dosyada eski bir değer dursa bile ezilir).
    /// </para>
    /// <para>
    /// <b>Neden var:</b> panel adresi ayarlanmadığında otomatik çözülen değer NAT arkasında
    /// <c>192.168.1.5</c> gibi bir İÇ adrestir; müşteriye giden parola sıfırlama / hoş geldin /
    /// abonelikten çıkma bağlantıları o adresi taşır ve AÇILMAZ. Bu bayrak yalnız yöneticiye
    /// uyarı göstermek içindir — hiçbir gönderimi engellemez, çünkü iç ağa kurulmuş meşru bir
    /// panelde aynı adres DOĞRUDUR.
    /// </para>
    /// <para>
    /// Başlangıç değeri <c>false</c>: bilgi henüz yüklenmemişken "sorun yok" demek, tam da
    /// kapatmaya çalıştığımız sessiz başarı bildirimi olurdu.
    /// </para>
    /// </remarks>
    public bool ServerAddressExternallyReachable { get; set; }

    /// <summary>
    /// Panelin DIŞARIYA açıldığı alan adı (ör. panel.ornek.com). BOŞ = özellik pasif.
    /// <para>
    /// Ne işe yarar: panel varsayılan olarak KENDİNDEN İMZALI bir sertifikayla çalışır. Tarayıcı bu
    /// uyarıyı "devam et" ile geçebilir ama yapay zeka istemcileri (panele /mcp üzerinden kendi
    /// altyapılarından bağlananlar) geçemez — bağlantı sessizce reddedilir. Bu alan doluysa panel,
    /// bu ad için IIS'te bir ters vekil sitesi kurar (443 → yerel panel portu) ve Let's Encrypt
    /// sertifikası alıp bağlar; böylece panel geçerli bir sertifikayla dışarıya açılır.
    /// </para>
    /// <para>
    /// KURAL: burada ÜRÜNE GÖMÜLÜ hiçbir varsayılan alan adı yoktur. Değer daima yöneticiden gelir;
    /// boşsa panel dışarıya açılmaya çalışmaz. Bu alanı IPanelPublicAccessService (panel erişimi
    /// ekranı) yönetir; Ayarlar &gt; Genel formu değerin ÜZERİNE YAZMAZ.
    /// </para>
    /// </summary>
    public string PanelHostName { get; set; } = string.Empty;

    public int PreferredHttpsPort { get; set; } = 8888;

    /// <summary>
    /// Panel HTTP üzerinden de dinlesin mi.
    /// </summary>
    /// <remarks>
    /// <b>VARSAYILAN KAPALI ve bu bir güvenlik kararıdır.</b> Bu bayrak yalnız dinleyiciyi
    /// etkilemiyor; açıkken oturum çerezinin <c>Secure</c> bayrağı <c>Always</c> yerine
    /// <c>SameAsRequest</c> olur (Program.cs) — yani çerez düz HTTP üzerinden de gider ve ağı
    /// dinleyen biri tarafından okunabilir. Kapalıyken HTTP dinleyicisi 127.0.0.1'e bağlanır,
    /// dışarıya yalnız HTTPS açılır ve <c>Secure</c> çerez hiçbir şeyi kırmaz (kendinden imzalı
    /// sertifika da <c>https</c> şemasıdır). Varsayılan <c>true</c> olsaydı, alanı GÖNDERMEYEN bir
    /// istemci (elle yazılmış betik, entegrasyon) ayarları kaydettiğinde HTTP'yi ve korumasız
    /// çerezi SESSİZCE açardı; <c>appsettings.json</c> zaten <c>false</c> gönderiyor, buradaki
    /// başlangıç değeri onunla aynı yöne bakmalı.
    /// </remarks>
    public bool AllowHttpFallback { get; set; }

    public int LoginLockoutMinutes { get; set; } = 15;

    public string DefaultRuntimeProfile { get; set; } = "auto";

    public bool InstallRuntimeIfMissing { get; set; } = true;

    public bool RestartRequired { get; set; }

    /// <summary>Panelin ŞU AN gerçekten dinlediği port (başlangıçta ölçülür). 0 = ölçülmedi.</summary>
    public int ActiveHttpsPort { get; set; }

    // E-POSTA BAĞLANTISI ÖNCELİK SIRASI — TEK YER (madde 73). Dışarıya AÇIK adres/port TANIMLIYSA o kullanılır; yalnız böyle bir
    // tanım yoksa panelin ölçülen iç portu:
    //   1) Panel alan adı (PanelPublicAccessService: IIS ters vekil, 443) tanımlıysa  -> https://<alan adı>  (443)
    //   2) Adreste açık port yazılıysa (eski kayıt, NAT/port yönlendirme)            -> o port (PanelAddress.BuildBaseUrl kazandırır)
    //   3) Aksi halde panelin ölçülen dinleme portu (ActiveHttpsPort), ölçülmediyse kayıtlı port.
    // Böylece NAT ya da vekil arkasında önceden çalışan bağlantı bozulmaz.

    /// <summary>Bağlantılarda yazılacak adres: panel alan adı tanımlıysa o, değilse sunucu adresi.</summary>
    [global::System.Text.Json.Serialization.JsonIgnore]
    public string LinkServerAddress => string.IsNullOrWhiteSpace(PanelHostName) ? ServerAddress : PanelHostName.Trim();

    /// <summary>Bağlantılarda yazılacak port (yukarıdaki öncelik sırası).</summary>
    [global::System.Text.Json.Serialization.JsonIgnore]
    public int LinkPort => !string.IsNullOrWhiteSpace(PanelHostName) ? 443 : ActiveHttpsPort > 0 ? ActiveHttpsPort : PreferredHttpsPort;
}
