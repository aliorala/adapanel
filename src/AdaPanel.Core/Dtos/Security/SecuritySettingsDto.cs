namespace AdaPanel.Core.Dtos.Security;

public sealed class SecuritySettingsDto
{
    public string SecureEntryPath { get; init; } = string.Empty;

    public string[] AllowedIpAddresses { get; init; } = [];

    public bool HasIpRestrictions { get; init; }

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
        CallerIpAddress = callerIpAddress ?? string.Empty
    };
}

