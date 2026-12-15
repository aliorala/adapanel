namespace AdaPanel.Core.Dtos.Waf;

public sealed class SetSiteRateLimitRequest
{
    /// <summary>0 = hız sınırı kapalı (var olan sınır kaldırılır). Negatif değer reddedilir.</summary>
    public int RequestsPerMinute { get; set; } = 120;

    // Burst KALDIRILDI: IIS dynamicIpSecurity şemasında karşılığı yok; eskiden alınıp hiç kullanılmıyordu.
}
