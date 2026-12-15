using System.Net;
using System.Text.RegularExpressions;
using AdaPanel.Core.Common;
using AdaPanel.Core.Constants;
using AdaPanel.Core.Dtos.Security;
using AdaPanel.Core.Entities;
using AdaPanel.Core.Interfaces;
using AdaPanel.Data.Persistence;
using AdaPanel.Infrastructure.Options;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;

namespace AdaPanel.Infrastructure.Services;

public sealed partial class PanelSecurityService(
    AdaPanelDbContext dbContext,
    IAuditService auditService,
    IOptions<PanelRuntimeOptions> runtimeOptions,
    Microsoft.Extensions.Logging.ILogger<PanelSecurityService>? logger = null) : IPanelSecurityService
{
    private readonly PanelRuntimeOptions runtimeOptions = runtimeOptions.Value;

    public async Task<SecuritySettingsDto> GetSettingsAsync(CancellationToken cancellationToken = default)
    {
        var secureEntryPath = await GetSecureEntryPathAsync(cancellationToken);
        string[] allowedIpAddresses;
        var corrupt = false;
        try
        {
            allowedIpAddresses = await GetAllowedIpAddressesAsync(cancellationToken);
        }
        catch (StoredAllowListCorruptException)
        {
            // Ayar sayfası HATA vermesin: bozuk olduğu söylenir, kısıt geçerli sayılır (IsIpAllowedAsync kapalı kalır).
            allowedIpAddresses = [];
            corrupt = true;
        }

        return new SecuritySettingsDto
        {
            SecureEntryPath = $"/{secureEntryPath}",
            AllowedIpAddresses = allowedIpAddresses,
            HasIpRestrictions = allowedIpAddresses.Length > 0 || corrupt,
            StoredListCorrupt = corrupt
        };
    }

    public async Task<SecuritySettingsDto> UpdateSettingsAsync(
        UpdateSecuritySettingsRequest request,
        Guid actorUserId,
        string? ipAddress,
        CancellationToken cancellationToken = default)
    {
        var secureEntryPath = NormalizeSecurePath(request.SecureEntryPath);
        if (!SecurePathPattern().IsMatch(secureEntryPath))
        {
            throw new InvalidOperationException("security.invalid_secure_path");
        }

        // "api", "mcp", "assets": middleware bu adları kendi işi için ayırır; gizli yol olurlarsa panel açılmaz (madde 54).
        if (SecureEntryPathRules.IsReserved(secureEntryPath))
        {
            throw new AppException("security.secure_path_reserved", 400, 400);
        }

        var normalizedIps = request.AllowedIpAddresses
            .Where(ip => !string.IsNullOrWhiteSpace(ip))
            .Select(NormalizeIpAddress)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToArray();

        // KENDİNİ KİLİTLEME KORUMASI: liste doluysa KAYDEDENİN sunucunun gördüğü adresi listede
        // olmak zorunda. Aksi hâlde kayıt anında yönetici panelin dışında kalır. Loopback (127.0.0.1)
        // için ÖZEL İSTİSNA YOKTUR: panel öndeki bir ters vekilin arkasındaysa dışarıdan gelen her istek
        // 127.0.0.1 görünür, yani loopback'i "yerel" saymak herkese kapıyı açardı. Kilitlenen yönetici
        // için çıkış yolu erişim kurtarma bayrağıdır (recover-access.flag, izin listesini de temizler).
        // Adres bilinmiyorsa da reddedilir (kapalı kalan taraf). Kayıt YAZILMADAN reddedilir.
        if (normalizedIps.Length > 0 && !ContainsAddress(normalizedIps, ipAddress))
        {
            throw new AppException("security.ip_self_lockout", 400, 400, ipAddress ?? string.Empty);
        }

        // Saklı liste BOZUKKEN boş liste kaydetmek kısıtı sessizce kaldırırdı; çıkış yolu kurtarma bayrağıdır.
        if (normalizedIps.Length == 0)
        {
            try
            {
                await GetAllowedIpAddressesAsync(cancellationToken);
            }
            catch (StoredAllowListCorruptException)
            {
                throw new AppException("security.stored_list_corrupt", 409, 409);
            }
        }

        UpsertSetting(PanelSettingKeys.SecureEntryPath, secureEntryPath);
        UpsertSetting(PanelSettingKeys.AllowedIpAddresses, string.Join(',', normalizedIps));

        await auditService.WriteAsync(
            "security.settings.updated",
            "security",
            $"Secure entry path updated to '/{secureEntryPath}' and {normalizedIps.Length} IP restrictions configured.",
            actorUserId,
            ipAddress,
            cancellationToken);

        return new SecuritySettingsDto
        {
            SecureEntryPath = $"/{secureEntryPath}",
            AllowedIpAddresses = normalizedIps,
            HasIpRestrictions = normalizedIps.Length > 0
        };
    }

    public async Task<string> GetSecureEntryPathAsync(CancellationToken cancellationToken = default)
    {
        var configuredPath = await GetSettingAsync(PanelSettingKeys.SecureEntryPath, runtimeOptions.SecureEntryPath, cancellationToken);
        var normalized = NormalizeSecurePath(configuredPath);
        if (SecureEntryPathRules.IsReserved(normalized))
        {
            // Eskiden kaydedilmiş ayrılmış ad: panel bununla AÇILAMAZ (kök adres /api'ye yönlenir). Kilitli
            // bırakmak yerine güvenli varsayılana dönülür ve nedeni günlüğe yazılır; yönetici Ayarlar'dan yenisini seçer.
            if (logger is not null && ShouldLogCorruption("reserved-entry:" + normalized, DateTime.UtcNow))
            {
                Microsoft.Extensions.Logging.LoggerExtensions.LogWarning(logger,
                    "Kayıtlı gizli giriş yolu '/{Path}' panelin ayırdığı bir ad (api, mcp, assets); panel güvenli varsayılan '/{Default}' ile açılıyor. Ayarlar > Güvenlik'ten yeni bir yol seçin.",
                    normalized, SecureEntryPathRules.SafeDefault);
            }

            return SecureEntryPathRules.SafeDefault;
        }

        return normalized;
    }

    private static readonly System.Collections.Concurrent.ConcurrentDictionary<string, DateTime> CorruptionLoggedAt = new();

    /// <summary>Aynı bozuk değer için günlük EN ÇOK dakikada bir yazılır (her istekte yazılırsa günlük dolar).</summary>
    internal static bool ShouldLogCorruption(string key, DateTime nowUtc)
    {
        var due = false;
        CorruptionLoggedAt.AddOrUpdate(key,
            _ => { due = true; return nowUtc; },
            (_, last) => { if (nowUtc - last >= TimeSpan.FromMinutes(1)) { due = true; return nowUtc; } return last; });
        return due;
    }

    public async Task<bool> IsIpAllowedAsync(string? ipAddress, CancellationToken cancellationToken = default)
    {
        string[] allowedIpAddresses;
        try
        {
            allowedIpAddresses = await GetAllowedIpAddressesAsync(cancellationToken);
        }
        catch (StoredAllowListCorruptException exception)
        {
            // Saklı liste BOZUK (geçersiz adres). Her isteği 500'e düşürmek de, kısıtı sessizce kaldırmak da
            // yanlış: GÜVENLİ YÖNDE KAPALI kalırız (kimseyi içeri almayız) ve nedeni ile çıkış yolunu söyleriz.
            if (logger is not null && ShouldLogCorruption(exception.StoredValue, DateTime.UtcNow)) Microsoft.Extensions.Logging.LoggerExtensions.LogError(logger, exception,
                "Panel IP izin listesi bozuk (geçersiz adres): bütün adresler reddediliyor. Çıkış yolu: sunucuda " +
                "'config\\recover-access.flag' dosyasını oluşturup servisi yeniden başlatın; bayrak izin listesini temizler.");
            return false;
        }

        if (allowedIpAddresses.Length == 0)
        {
            return true;
        }

        if (string.IsNullOrWhiteSpace(ipAddress))
        {
            return false;
        }

        return ContainsAddress(allowedIpAddresses, ipAddress);
    }

    private static bool ContainsAddress(string[] allowedIpAddresses, string? ipAddress)
    {
        if (string.IsNullOrWhiteSpace(ipAddress))
        {
            return false;
        }

        var normalizedIp = NormalizeIpAddress(ipAddress);
        return allowedIpAddresses.Contains(normalizedIp, StringComparer.OrdinalIgnoreCase);
    }

    private async Task<string[]> GetAllowedIpAddressesAsync(CancellationToken cancellationToken)
    {
        var rawValue = await GetSettingAsync(PanelSettingKeys.AllowedIpAddresses, string.Empty, cancellationToken);
        try
        {
            return rawValue
                .Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries)
                .Select(NormalizeIpAddress)
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToArray();
        }
        catch (InvalidOperationException exception)
        {
            // YALNIZ liste ayrıştırma hatası "bozuk liste" sayılır (veritabanı hataları buraya düşmez).
            throw new StoredAllowListCorruptException(rawValue, exception);
        }
    }

    /// <summary>Saklı IP izin listesi ayrıştırılamadı. <see cref="InvalidOperationException"/>'dan türer: diğer çağıranlar değişmez.</summary>
    private sealed class StoredAllowListCorruptException(string storedValue, Exception inner)
        : InvalidOperationException(inner.Message, inner)
    {
        public string StoredValue { get; } = storedValue;
    }

    private async Task<string> GetSettingAsync(string key, string fallbackValue, CancellationToken cancellationToken)
    {
        return await dbContext.Settings
            .Where(setting => setting.Key == key)
            .Select(setting => setting.Value)
            .FirstOrDefaultAsync(cancellationToken)
            ?? fallbackValue;
    }

    private void UpsertSetting(string key, string value)
    {
        var existingSetting = dbContext.Settings.Local.FirstOrDefault(setting => setting.Key == key)
            ?? dbContext.Settings.FirstOrDefault(setting => setting.Key == key);

        if (existingSetting is null)
        {
            dbContext.Settings.Add(new PanelSetting
            {
                Key = key,
                Value = value,
                UpdatedAtUtc = DateTime.UtcNow
            });

            return;
        }

        existingSetting.Value = value;
        existingSetting.UpdatedAtUtc = DateTime.UtcNow;
    }

    private static string NormalizeSecurePath(string secureEntryPath)
    {
        return secureEntryPath.Trim().Trim('/').ToLowerInvariant();
    }

    private static string NormalizeIpAddress(string ipAddress)
    {
        if (!IPAddress.TryParse(ipAddress.Trim(), out var parsedAddress))
        {
            throw new InvalidOperationException("security.invalid_ip_address");
        }

        if (parsedAddress.IsIPv4MappedToIPv6)
        {
            parsedAddress = parsedAddress.MapToIPv4();
        }

        return parsedAddress.ToString();
    }

    [GeneratedRegex("^[a-z0-9-]{3,64}$", RegexOptions.Compiled)]
    private static partial Regex SecurePathPattern();
}
