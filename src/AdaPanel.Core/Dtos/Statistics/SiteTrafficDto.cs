namespace AdaPanel.Core.Dtos.Statistics;

/// <summary>
/// Sitenin KOTA için ölçülen gönderilen trafiği (IIS günlüğündeki <c>sc-bytes</c> toplamı).
/// </summary>
/// <remarks>
/// <para>
/// <see cref="Measured"/> false ise <see cref="Bytes"/> bir ALT SINIRDIR (okunabilen kısmın toplamı), gerçek
/// kullanım değildir. Alt sınır kotayı zaten aşıyorsa gerçek kullanım da aşar; aşmıyorsa "kota aşılmadı"
/// denemez. Ölçülemeyen trafik SIFIR gösterilmez ve "ölçüldü" sayılmaz.
/// </para>
/// </remarks>
public sealed class SiteTrafficDto
{
    public string SiteName { get; set; } = string.Empty;

    public long Bytes { get; set; }

    public bool Measured { get; set; } = true;

    /// <summary>Ölçülemediyse sebep kodları: <c>file_unreadable</c>, <c>bytes_field_missing</c>, <c>header_missing</c>, <c>scan_limit</c>.</summary>
    public IReadOnlyList<string> Reasons { get; set; } = [];

    public static class ReasonCodes
    {
        public const string FileUnreadable = "file_unreadable";
        public const string BytesFieldMissing = "bytes_field_missing";
        public const string HeaderMissing = "header_missing";
        public const string ScanLimit = "scan_limit";
        public const string LoggingUnavailable = "logging_unavailable";
    }

    /// <summary>Eski (satır sınırlı) istatistikten türetilen ölçüm: sınıra dayanmışsa ölçülmüş SAYILMAZ.</summary>
    public static SiteTrafficDto FromStatistics(WebStatisticsDto statistics) => new()
    {
        SiteName = statistics.SiteName,
        Bytes = statistics.TotalBytes,
        Measured = !statistics.ScanLimitReached,
        Reasons = statistics.ScanLimitReached ? [ReasonCodes.ScanLimit] : []
    };
}
