namespace AdaPanel.Core.Common;

/// <summary>
/// Abonelik bitiş günü kuralı — TEK KAYNAK (sunucu ve ekran aynı kuralı kullanır).
/// </summary>
/// <remarks>
/// <para>
/// <b>Kural:</b> bitiş tarihi bir GÜNDÜR, anı değil. Abonelik, o günün Türkiye saatiyle
/// (UTC+3, yaz saati uygulaması yok) SON ANINA kadar açık kalır. Eskiden kayıtlı değer ham an
/// olarak karşılaştırılıyordu: ekran "20 Aralık" için 20 Aralık 00:00 UTC yazıyor, yani
/// abonelik bitiş gününün sabah 03:00'ünde (Türkiye) kapanıyordu.
/// </para>
/// <para>
/// <b>Eski kayıtlar:</b> saklanan değer DEĞİŞTİRİLMEZ; gün, değerin Türkiye takvimindeki
/// tarihinden okunur. 00:00 UTC olarak kaydedilmiş her eski değer (ekranın ve plan süresinin
/// yazdığı biçim) doğru güne çözülür; başka bir ana düşen değer de içinde bulunduğu Türkiye
/// gününün sonunda biter.
/// </para>
/// </remarks>
public static class SubscriptionExpiry
{
    /// <summary>Türkiye saat farkı (kalıcı UTC+3).</summary>
    public static readonly TimeSpan TurkeyOffset = TimeSpan.FromHours(3);

    private static DateTime AsUtc(DateTime value) => value.Kind switch
    {
        DateTimeKind.Local => value.ToUniversalTime(),
        DateTimeKind.Utc => value,
        _ => DateTime.SpecifyKind(value, DateTimeKind.Utc)
    };

    /// <summary>Kayıtlı değerin Türkiye takvimindeki günü (saat 00:00).</summary>
    public static DateTime DateOf(DateTime expiresAtUtc) => (AsUtc(expiresAtUtc) + TurkeyOffset).Date;

    /// <summary>Aboneliğin kapanacağı an (UTC): bitiş gününü izleyen günün Türkiye 00:00'ı.</summary>
    public static DateTime EndInstantUtc(DateTime expiresAtUtc)
        => DateTime.SpecifyKind(DateOf(expiresAtUtc).AddDays(1) - TurkeyOffset, DateTimeKind.Utc);

    public static bool IsExpired(DateTime? expiresAtUtc, DateTime nowUtc)
        => expiresAtUtc is { } bitis && AsUtc(nowUtc) >= EndInstantUtc(bitis);

    /// <summary>Türkiye takvimine göre BUGÜN, kayıt biçiminde (günün 00:00 UTC'si).</summary>
    public static DateTime TodayStoredValue(DateTime nowUtc)
        => DateTime.SpecifyKind((AsUtc(nowUtc) + TurkeyOffset).Date, DateTimeKind.Utc);
}
