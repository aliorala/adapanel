namespace AdaPanel.Core.Dtos.Security;

public sealed class SecuritySettingsDto
{
    public string SecureEntryPath { get; init; } = string.Empty;

    public string[] AllowedIpAddresses { get; init; } = [];

    public bool HasIpRestrictions { get; init; }

    /// <summary>
    /// Kayıtlı IP izin listesi AYRIŞTIRILAMADI (bozuk). Kısıt yine de geçerlidir (panel kapalı kalır, kimseyi içeri almaz);
    /// çıkış yolu sunucudaki erişim kurtarma bayrağıdır (recover-access.flag, listeyi temizler).
    /// </summary>
    public bool StoredListCorrupt { get; init; }

    /// <summary>
    /// İsteği yapan kişinin SUNUCUNUN GÖRDÜĞÜ adresi. Ekran listeyi kaydetmeden önce bu adresi
    /// gösterir ve eklemeyi önerir; kayıt, bu adres listede yoksa zaten reddedilir.
    /// </summary>
    public string CallerIpAddress { get; init; } = string.Empty;

    public SecuritySettingsDto WithCaller(string? callerIpAddress) => new()
    {
        SecureEntryPath = SecureEntryPath,
        AllowedIpAddresses = AllowedIpAddresses,
        HasIpRestrictions = HasIpRestrictions,
        StoredListCorrupt = StoredListCorrupt,
        CallerIpAddress = callerIpAddress ?? string.Empty
    };
}

