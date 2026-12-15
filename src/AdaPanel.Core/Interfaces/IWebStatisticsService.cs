using AdaPanel.Core.Dtos.Statistics;

namespace AdaPanel.Core.Interfaces;

/// <summary>
/// Site IIS erişim loglarını ayrıştırarak trafik istatistikleri üretir.
/// </summary>
public interface IWebStatisticsService
{
    Task<WebStatisticsDto> GetSiteStatisticsAsync(string siteName, int days, CancellationToken cancellationToken = default);

    /// <summary>
    /// KOTA için trafik toplamı: günlük satırları belleğe alınmadan akışla ve satır sınırı OLMADAN okunur.
    /// Ölçülemeyen kısım <see cref="SiteTrafficDto.Measured"/> ile söylenir. Varsayılan gövde (eski sahteler
    /// derlensin diye) satır sınırlı istatistiğe düşer ve sınıra dayanmışsa ölçülmemiş sayar.
    /// </summary>
    async Task<SiteTrafficDto> GetSiteTrafficAsync(string siteName, int days, CancellationToken cancellationToken = default)
        => SiteTrafficDto.FromStatistics(await GetSiteStatisticsAsync(siteName, days, cancellationToken));
}
