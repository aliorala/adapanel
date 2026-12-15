namespace AdaPanel.Infrastructure.Services;

/// <summary>
/// Gizli giriş yolu olarak KULLANILAMAYAN adlar (madde 54).
/// </summary>
/// <remarks>
/// <c>SecureEntryPathMiddleware</c> bu adlardaki ilk segmenti kendi işi için ayırır: <c>/api</c> ve <c>/mcp</c>
/// uç noktalarına, <c>/assets</c> statik dosyalara gider. Gizli yol bunlardan biri olursa kök adres
/// <c>/api</c>'ye yönlenir, panel açılmaz ve yönetici kendini dışarıda bırakır. Tek kaynak burasıdır.
/// </remarks>
public static class SecureEntryPathRules
{
    /// <summary>Panelin güvenli varsayılan gizli yolu (kurulumdaki varsayılanla aynı).</summary>
    public const string SafeDefault = "panel";

    private static readonly HashSet<string> Reserved = new(StringComparer.OrdinalIgnoreCase) { "api", "mcp", "assets" };

    public static bool IsReserved(string? normalizedPath)
        => !string.IsNullOrWhiteSpace(normalizedPath) && Reserved.Contains(normalizedPath.Trim().Trim('/'));
}
