namespace AdaPanel.Core.Dtos.Users;

/// <summary>
/// Aboneliğin YALNIZ kayıttan okunan askı/süre durumu. Trafik ve disk ölçümü İÇERMEZ: ekranın askı
/// durumunu dakikada bir tazelemesi için hafif uçtur (günlük okutmaz, diski yürütmez).
/// </summary>
public sealed class SubscriptionStatusDto
{
    public bool IsSuspended { get; set; }

    public string? SuspendReason { get; set; }

    public DateTime? SuspendedAtUtc { get; set; }

    public DateTime? ExpiresAtUtc { get; set; }

    public bool IsExpired { get; set; }
}
