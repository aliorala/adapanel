namespace AdaPanel.Core.Interfaces;

/// <summary>Bir müşteri hesabının kaynak kapsamı: atanmış siteler + limitler.</summary>
/// <summary>
/// Bir aboneliğin etkin kaynak kapsamı ve durumu.
/// </summary>
/// <remarks>
/// Yeni alanlar SONA ve varsayılanlı eklendi: mevcut çağrı yerleri (testler dahil) olduğu gibi
/// derlenmeye devam etsin diye. Limitler bir plana bağlıysa <see cref="PlanId"/> doludur ve
/// değerler okuma anında PLANDAN çözülür — plan değişince bağlı bütün abonelikler değişir.
/// </remarks>
public sealed record CustomerScope(
    IReadOnlyList<string> Sites,
    int MaxSites,
    int MaxDiskMb,
    int MaxDatabases,
    int MaxMailboxes,
    int MaxScheduledTasks,
    int MaxFtpUsers = 0,
    int MaxTrafficGbPerMonth = 0,
    string PlanId = "",
    string PlanName = "",
    DateTime? ExpiresAtUtc = null,
    DateTime? SuspendedAtUtc = null,
    string SuspendReason = "")
{
    /// <summary>
    /// Limitlerin kaynağı PLAN mı? Plan bağı VAR ve plan hâlâ duruyor (silinmiş planın son değerleri
    /// kayıttadır ve düzenlenebilir). Sunucu (kullanıcı güncelleme) ve ekran aynı soruyu buradan sorar.
    /// </summary>
    public bool IsPlanManaged => PlanId.Length > 0 && PlanName.Length > 0;

    /// <summary>Abonelik şu an askıda mı (askı, giriş engelinden AYRI bir durumdur).</summary>
    public bool IsSuspended => SuspendedAtUtc is not null;

    /// <summary>
    /// Süresi dolmuş mu (süresiz aboneliklerde daima false). Bitiş GÜNÜNÜN sonunda (Türkiye saati)
    /// dolar — kural tek kaynakta: <see cref="Common.SubscriptionExpiry"/>.
    /// </summary>
    public bool IsExpired => Common.SubscriptionExpiry.IsExpired(ExpiresAtUtc, DateTime.UtcNow);
}

/// <summary>
/// Bir aboneliğin disk kullanımı — VE o sayının TAM ölçüm mü yoksa ALT SINIR mı olduğu.
/// </summary>
/// <remarks>
/// <para>
/// <b>Neden düz bir sayı DEĞİL (kapatılan açık):</b> kullanım bütçeli bir ağaç yürüyüşüyle ölçülür
/// (<c>SafeDirectoryWalk</c>). Yürüyüş öge/süre bütçesine takılırsa, bir klasör okunamazsa ya da bir
/// site IIS'ten hiç okunamazsa dönen sayı gerçek kullanımın ALT SINIRIDIR. Bu bilgi KAYNAKTA VARDI
/// (<c>SafeDirectoryWalkResult.Truncated</c>) ama dönüş tipi taşımadığı için YOLDA KAYBOLUYORDU:
/// zorlama yolu alt sınırı kesin bir ölçüymüş gibi karşılaştırıyor, kullanıcı listesi ve fatura
/// ekranı da eksik sayıyı TAM değermiş gibi yazıyordu — yani panel, bilmediği bir şeyi biliyormuş
/// gibi gösteriyordu.
/// </para>
/// <para>
/// <b>Kalıp uydurulmadı, panelin İKİNCİ kotasından kopyalandı:</b> trafik kotası aynı soruyu
/// <c>SubscriptionEnforcementService.TrafikOlcAsync</c>'te <c>(Bytes, Measured)</c> ikilisiyle
/// cevaplar ve ölçülemeyen abonelikte kotayı UYGULAMAZ (<c>SubscriptionUsageDto.TrafficMeasured</c>).
/// İki kotanın iki ayrı felsefeyle çalışması, birini sıkılaştırıp diğerini unutmanın yoludur.
/// </para>
/// </remarks>
/// <param name="UsageMb">Ölçülen kullanım (MB). <paramref name="Measured"/> <c>false</c> ise bu bir
/// ALT SINIRDIR: gerçek kullanım EN AZ bu kadardır.</param>
/// <param name="Measured">Ölçüm tam mı? <c>false</c> ise ağacın bir kısmına HİÇ bakılamadı.</param>
/// <param name="TruncatedReasonKey">
/// Eksikliğin sebebinin çeviri anahtarı (<c>files.size_truncated_entries|_time|_denied</c>); ölçüm
/// tamsa boş. <b>Boş olması "ölçüm tam" demek DEĞİLDİR</b> — tek doğru soru
/// <paramref name="Measured"/>'dır; sebebi olmayan tek eksiklik hâli, sitenin IIS'ten hiç
/// okunamamasıdır (o durumun çevrilmiş bir anahtarı yok ve olmayan bir anahtar uydurmak,
/// kullanıcının ekranda ham anahtar görmesi demekti).
/// </param>
public readonly record struct DiskUsage(long UsageMb, bool Measured, string TruncatedReasonKey)
{
    /// <summary>
    /// Observed bytes before conversion to MiB. This is still a lower bound when
    /// Measured is false; null preserves compatibility with older measurement providers.
    /// </summary>
    public long? UsageBytes { get; init; }
}

/// <summary>
/// Müşteri panelinin bölüm anahtarları (alt-kullanıcı izin matrisinin evreni).
/// Frontend menü kimlikleriyle birebir aynıdır; home/settings/exit her zaman açıktır, listelenmez.
/// </summary>
public static class CustomerPanelSections
{
    public static readonly IReadOnlyList<string> All = ["sites", "mail", "database", "files", "backup", "tasks"];

    public static bool IsKnown(string section) =>
        All.Contains(section, StringComparer.OrdinalIgnoreCase);
}

/// <summary>
/// Customer rolündeki kullanıcıların erişebileceği siteler ve kaynak limitlerinin
/// kalıcı kaydı (config/customer-scopes.json). Yetki ve kota denetimi bunun üzerinden yapılır.
/// </summary>
public interface ICustomerScopeService
{
    Task<IReadOnlyCollection<string>> GetAssignedSitesAsync(Guid userId, CancellationToken cancellationToken = default);

    Task<CustomerScope> GetScopeAsync(Guid userId, CancellationToken cancellationToken = default);

    Task SetScopeAsync(Guid userId, IEnumerable<string> siteNames, int maxSites, int maxDiskMb, CancellationToken cancellationToken = default);

    /// <summary>Müşterinin ek kaynak kotaları (panel MaxDatabases / MaxMailboxes / MaxScheduledTasks). 0 = limitsiz.</summary>
    Task SetExtraLimitsAsync(Guid userId, int maxDatabases, int maxMailboxes, int maxScheduledTasks, CancellationToken cancellationToken = default);

    Task RemoveUserAsync(Guid userId, CancellationToken cancellationToken = default);

    /// <summary>Bir site silindiğinde tüm müşteri atamalarından o siteyi kaldırır (yetim atama kalmaz).</summary>
    Task RemoveSiteFromAllScopesAsync(string siteName, CancellationToken cancellationToken = default);

    /// <summary>Atanan sitelerin adları + bağlama (binding) host'larından türetilen mail domain kümesi.</summary>
    Task<IReadOnlyCollection<string>> GetAllowedMailDomainsAsync(Guid userId, CancellationToken cancellationToken = default);

    /// <summary>
    /// Müşterinin atanan sitelerinin toplam disk kullanımı (MB) — ve o sayının ÖLÇÜLDÜĞÜ mü yoksa
    /// bir ALT SINIR mı olduğu (<see cref="DiskUsage"/>).
    /// </summary>
    Task<DiskUsage> GetDiskUsageMbAsync(Guid userId, CancellationToken cancellationToken = default);

    // --- Bayi (Reseller) sahipliği ---

    /// <summary>Bir müşteriyi bir bayiye (sahip) bağlar. ownerId null ise sahiplik kaldırılır.</summary>
    Task SetOwnerAsync(Guid userId, Guid? ownerId, CancellationToken cancellationToken = default);

    /// <summary>Bir müşterinin sahibi (bayi) kim; yoksa null.</summary>
    Task<Guid?> GetOwnerAsync(Guid userId, CancellationToken cancellationToken = default);

    /// <summary>Verilen bayinin sahip olduğu müşteri kullanıcı kimlikleri.</summary>
    Task<IReadOnlyCollection<Guid>> GetOwnedUserIdsAsync(Guid ownerId, CancellationToken cancellationToken = default);

    /// <summary>Bayinin etkin site kümesi: sahip olduğu tüm müşterilerin atanan sitelerinin birleşimi.</summary>
    Task<IReadOnlyCollection<string>> GetResellerSitesAsync(Guid resellerId, CancellationToken cancellationToken = default);

    /// <summary>Bayinin etkin mail domain kümesi: müşterilerinin izinli mail domainlerinin birleşimi.</summary>
    Task<IReadOnlyCollection<string>> GetResellerMailDomainsAsync(Guid resellerId, CancellationToken cancellationToken = default);

    /// <summary>Verilen siteyi atanmış olarak içeren ilk müşteri (kota sahibi) kimliği; yoksa null.</summary>
    Task<Guid?> GetSiteOwnerUserIdAsync(string siteName, CancellationToken cancellationToken = default);

    // --- Abonelik altı ek kullanıcı (Plesk "additional user") ---

    /// <summary>
    /// Bir kullanıcıyı başka bir müşterinin (parent) aboneliğine "ek kullanıcı" olarak bağlar; o andan itibaren
    /// parent'ın sitelerini/kotalarını MIRAS alır (kendi kaynağı olmaz). parentUserId null ise bağ kaldırılır.
    /// </summary>
    Task SetParentSubscriptionAsync(Guid userId, Guid? parentUserId, CancellationToken cancellationToken = default);

    /// <summary>Kullanıcı bir alt-kullanıcıysa bağlı olduğu parent müşteri kimliği; değilse null.</summary>
    Task<Guid?> GetParentSubscriptionAsync(Guid userId, CancellationToken cancellationToken = default);

    /// <summary>Verilen parent müşterinin altındaki tüm alt-kullanıcı kimlikleri.</summary>
    Task<IReadOnlyCollection<Guid>> GetSubUserIdsAsync(Guid parentUserId, CancellationToken cancellationToken = default);

    /// <summary>
    /// Alt-kullanıcının panel bölümü izinleri (Plesk "additional user" izin matrisi karşılığı).
    /// null = kısıtsız (tüm müşteri bölümleri). Bilinmeyen bölüm anahtarları yok sayılır.
    /// </summary>
    Task SetSubUserSectionsAsync(Guid userId, IReadOnlyCollection<string>? sections, CancellationToken cancellationToken = default);

    /// <summary>Alt-kullanıcının izinli bölümleri; null = kısıtsız veya alt-kullanıcı değil.</summary>
    Task<IReadOnlyCollection<string>?> GetSubUserSectionsAsync(Guid userId, CancellationToken cancellationToken = default);

    // --- Abonelik iş modeli: plan bağı, süre, askıya alma ---

    /// <summary>
    /// Aboneliği bir servis planına BAĞLAR (planId boş ise bağı kaldırıp özel limitlere döner).
    /// </summary>
    /// <remarks>
    /// Plan bağlıyken limitler okuma anında plandan çözülür; bu yüzden planı düzenlemek bağlı
    /// bütün müşterileri anında etkiler. Planın <c>ValidityDays</c> değeri varsa bitiş tarihi de
    /// buradan hesaplanır.
    /// </remarks>
    Task SetPlanAsync(Guid userId, string? planId, CancellationToken cancellationToken = default);

    /// <summary>
    /// Verilen plana bağlı bütün aboneliklerin kaydına planın O ANKİ limitlerini yazar (bağ kalır). Plan
    /// silinmeden önce çağrılır: silinen planın yerine kayıttaki ESKİ (bağlama anından kalma) değerler
    /// geçerli olurdu, yani kimse bilmeden toplam değişirdi. Varsayılan: işlem yok (yalnız test sahtelerinde).
    /// </summary>
    Task FreezePlanLimitsAsync(string planId, CancellationToken cancellationToken = default) => Task.CompletedTask;

    /// <summary>Aboneliğin bitiş tarihini elle ayarlar (null = süresiz).</summary>
    Task SetExpiryAsync(Guid userId, DateTime? expiresAtUtc, CancellationToken cancellationToken = default);

    /// <summary>
    /// Aboneliği askıya alır. <paramref name="reason"/> sabit anahtardır: "traffic" | "expired" | "manual".
    /// </summary>
    /// <remarks>
    /// Askı, giriş engelinden (IsActive) AYRI bir durumdur: müşteri panele girip faturasını görebilmeli
    /// ama siteleri yayında olmamalıdır. Siteleri durdurmak çağıranın işidir (SuspensionEnforcer).
    /// </remarks>
    Task SuspendAsync(Guid userId, string reason, CancellationToken cancellationToken = default);

    /// <summary>
    /// Kullanıcıyı PASİFE ALAN tarafın kaydı ("reseller" | "admin"; yok = null). Askıdan (SuspendReason) AYRIDIR:
    /// bayi yalnız KENDİ pasife aldığını açabilir (denetim G22), /suspend bu kaydı asla yazmaz.
    /// Varsayılan gövde "kayıt yok / yazma yok": eski sahteler derlenmeye devam eder.
    /// </summary>
    Task<string?> GetInactiveSourceAsync(Guid userId, CancellationToken cancellationToken = default) => Task.FromResult<string?>(null);

    /// <summary>Pasif kaynağını yazar; null siler.</summary>
    Task SetInactiveSourceAsync(Guid userId, string? source, CancellationToken cancellationToken = default) => Task.CompletedTask;

    /// <summary>Askıyı kaldırır.</summary>
    Task ResumeAsync(Guid userId, CancellationToken cancellationToken = default);

    /// <summary>Askıda olan bütün aboneliklerin kimlikleri.</summary>
    Task<IReadOnlyCollection<Guid>> GetSuspendedUserIdsAsync(CancellationToken cancellationToken = default);

    /// <summary>Plana bağlı olsun olmasın, TOP-LEVEL bütün abonelik kimlikleri (alt-kullanıcılar hariç).</summary>
    Task<IReadOnlyCollection<Guid>> GetSubscriptionUserIdsAsync(CancellationToken cancellationToken = default);

    // --- M2: askının kaynak durumu + dikkat bayrakları (varsayılan gövdeler: eski sahteler derlenir) ---

    /// <summary>Askı sırasında kapatılan kaynakların ÖNCEKİ durumu; yoksa null. Yalnız üst düzey abonelik.</summary>
    Task<SubscriptionSuspensionState?> GetSuspensionStateAsync(Guid userId, CancellationToken cancellationToken = default)
        => Task.FromResult<SubscriptionSuspensionState?>(null);

    /// <summary>Askı kaynak durumunu yazar; null siler.</summary>
    Task SetSuspensionStateAsync(Guid userId, SubscriptionSuspensionState? state, CancellationToken cancellationToken = default)
        => Task.CompletedTask;

    /// <summary>Disk aşımı bayrağı (yoksa null).</summary>
    Task SetDiskOverageAsync(Guid userId, DiskOverageState? state, CancellationToken cancellationToken = default)
        => Task.CompletedTask;

    /// <summary>Trafik ÖLÇÜLEMEDİ bayrağı (yoksa null): kota tanımlı ama günlük okunamadığı/alanı olmadığı için "aşılmadı" denemiyor.</summary>
    Task SetTrafficUnmeasuredAsync(Guid userId, TrafficUnmeasuredState? state, CancellationToken cancellationToken = default)
        => Task.CompletedTask;

    /// <summary>Dikkat gerektiren abonelikler: bekleyen askı adımı olanlar ve diski aşanlar.</summary>
    Task<IReadOnlyCollection<SubscriptionAttentionState>> GetAttentionStatesAsync(CancellationToken cancellationToken = default)
        => Task.FromResult<IReadOnlyCollection<SubscriptionAttentionState>>([]);
}

/// <summary>
/// Askının kapattığı kaynaklar ve ÖNCEKİ halleri (M2). Açılırken yalnız askıdan ÖNCE açık olan
/// kaynaklar geri açılır: müşterinin elle durdurduğu site/FTP hesabı/görev kapalı kalır.
/// </summary>
/// <remarks>
/// Listelerdeki ögeler <c>site:ad</c>, <c>ftp:kullanici</c>, <c>cron:gorev</c> biçimindedir.
/// <see cref="PendingClose"/>/<see cref="PendingRestore"/> yeniden denenir; <see cref="Unsupported"/>
/// yeniden denenmez ama dikkat öğesi olarak GÖSTERİLİR (panel kapatamadığı şeye "kapattım" demez).
/// </remarks>
public sealed class SubscriptionSuspensionState
{
    /// <summary>Askıdan önce AÇIK olan kaynaklar (geri açılacaklar).</summary>
    public List<string> OpenBefore { get; set; } = [];

    /// <summary>Kapatılamayan (hâlâ açık) kaynaklar; her turda yeniden denenir.</summary>
    public List<string> PendingClose { get; set; } = [];

    /// <summary>Geri açılamayan (hâlâ kapalı) kaynaklar; her turda yeniden denenir.</summary>
    public List<string> PendingRestore { get; set; } = [];

    /// <summary>Panelin kapatamadığı kaynak türleri (ör. "mail", "database"); yeniden denenmez.</summary>
    public List<string> Unsupported { get; set; } = [];
}

/// <summary>Plan disk tavanının aşıldığı tespiti (yalnız bildirim; otomatik askı DEĞİL).</summary>
public sealed class DiskOverageState
{
    public DateTime DetectedAtUtc { get; set; }
    public long UsageMb { get; set; }
    public int MaxDiskMb { get; set; }
}

/// <summary>
/// Trafik kotası tanımlı ama trafik ÖLÇÜLEMEYEN abonelik (yalnız bildirim). Alt sınır kotayı aşmıyor: panel
/// "aşılmadı" DEMEZ, yönetici uyarı görür.
/// </summary>
public sealed class TrafficUnmeasuredState
{
    public DateTime DetectedAtUtc { get; set; }

    /// <summary>Okunabilen kısmın toplamı (gerçek kullanım DEĞİL, alt sınır).</summary>
    public long LowerBoundBytes { get; set; }

    /// <summary>Sebep kodları (<c>SiteTrafficDto.ReasonCodes</c>), virgülle birleşik.</summary>
    public string Reasons { get; set; } = string.Empty;
}

/// <summary>Bir abonelik için "dikkat" bilgisi.</summary>
public sealed record SubscriptionAttentionState(
    Guid UserId,
    IReadOnlyList<string> PendingClose,
    IReadOnlyList<string> PendingRestore,
    IReadOnlyList<string> Unsupported,
    DiskOverageState? DiskOverage,
    TrafficUnmeasuredState? TrafficUnmeasured = null);
