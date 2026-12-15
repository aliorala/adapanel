namespace AdaPanel.Core.Dtos.Store;

/// <summary>
/// Uygulama kurulum sonucu. WordPress gibi tam otomatik (DB + admin) kurulan şablonlarda, kullanıcının hemen giriş
/// yapabilmesi için yönetici giriş adresi + kullanıcı + parola döner (yalnız bu yanıtta gösterilir).
/// </summary>
public sealed class AppInstallResultDto
{
    public string TemplateId { get; set; } = string.Empty;
    /// <summary>Files are installed, but automatic WordPress setup was not confirmed; finish or inspect setup manually.</summary>
    public bool RequiresManualSetup { get; set; }

    /// <summary>WordPress otomatik kurulduysa yönetici paneli adresi (.../wp-admin/).</summary>
    public string AdminUrl { get; set; } = string.Empty;

    /// <summary>Oluşturulan WordPress yönetici kullanıcı adı.</summary>
    public string AdminUser { get; set; } = string.Empty;

    /// <summary>Oluşturulan WordPress yönetici parolası (kaydedin — tekrar gösterilmez).</summary>
    public string AdminPassword { get; set; } = string.Empty;

    /// <summary>"Üstüne kur" ile yedeklenen/taşınan mevcut girdi sayısı (0 = hedef zaten boştu).</summary>
    public int PreviousEntryCount { get; set; }

    /// <summary>Kurulum öncesi alınan site yedeğinin kimliği (yedek hizmeti); yoksa boş.</summary>
    public string BackupId { get; set; } = string.Empty;

    /// <summary>Site yedeğinin yeri (yedek hizmetinin kaydındaki yol ya da uzak adres).</summary>
    public string BackupPath { get; set; } = string.Empty;

    /// <summary>Müşterinin eski web.config'inden yeni uygulamaya TAŞINMAYAN (yönlendirme/yeniden yazma) kuralların adları.</summary>
    public string[] SkippedRules { get; set; } = [];

    /// <summary>PHP şablonu kuruldu ama sitede (miras dahil) ".php" işleyicisi bulunamadı: dosyalar açılmayabilir; ekran uyarır.</summary>
    public bool PhpNotEnabled { get; set; }

    /// <summary>Eski içeriğin taşındığı kardeş klasör.</summary>
    public string PreservedFolder { get; set; } = string.Empty;
}
