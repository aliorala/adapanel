using System.Security.Claims;
using AdaPanel.Core.Common;
using AdaPanel.Core.Dtos.Users;
using AdaPanel.Core.Interfaces;
using AdaPanel.Data.Persistence;
using AdaPanel.Infrastructure.Support;
using Microsoft.AspNetCore.Http;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace AdaPanel.Infrastructure.Subscriptions;

/// <inheritdoc />
/// <param name="httpContextAccessor">
/// Askıya almanın GERÇEK aktörünü ve IP'sini çözmek için.
/// <para>
/// <b>Neden isteğe bağlı ve neden bu yoldan:</b> aynı iki metot iki farklı bağlamdan çağrılır —
/// panelden (yönetici/bayi düğmeye basar) ve arka plan işçisinden (kota turu). Aktörü
/// <see cref="ISubscriptionEnforcementService"/> imzasına parametre olarak eklemek, arka plan
/// çağıranını "aktör yok" değerini elle geçirmeye zorlar ve o parametreyi unutan/yanlış dolduran
/// her çağıran sessizce yanlış kayıt üretirdi. Bağlam okunduğunda ise varsayılan DOĞRUDUR: HTTP
/// isteği varsa aktör odur, yoksa kayıt "system" kalır.
/// </para>
/// <para>
/// Varsayılanı <c>null</c>: doğrudan kurulan (testler) örnekler arka plan bağlamı gibi davranır.
/// </para>
/// </param>
public sealed class SubscriptionEnforcementService(
    ICustomerScopeService customerScopes,
    IWebStatisticsService webStatistics,
    IIisSiteService iisSiteService,
    IAuditService auditService,
    AdaPanelDbContext dbContext,
    ILogger<SubscriptionEnforcementService> logger,
    IHttpContextAccessor? httpContextAccessor = null,
    SubscriptionResourceSuspender? resourceSuspender = null,
    IServiceScopeFactory? scopeFactory = null) : ISubscriptionEnforcementService
{
    // Doğrudan kurulan (test) örneklerde de aynı mantık çalışsın: FTP/cron servisi yoksa o türler
    // "desteklenmiyor" olarak KAYDEDİLİR (sessiz geçilmez).
    private readonly SubscriptionResourceSuspender suspender = resourceSuspender
        ?? new SubscriptionResourceSuspender(
            customerScopes, iisSiteService, Microsoft.Extensions.Logging.Abstractions.NullLogger<SubscriptionResourceSuspender>.Instance);

    /// <summary>Kullanım ekranı trafik ölçümü için süreç geneli kısa önbellek (tek uçuş).</summary>
    internal static class UsageTrafficCache
    {
        internal static readonly TimeSpan DefaultTtl = TimeSpan.FromSeconds(60);
        private static readonly object Gate = new();
        private static readonly Dictionary<string, Entry> Entries = new();

        private sealed class Entry
        {
            public required Task<(long Bytes, bool Measured)> Task { get; init; }
            public required CancellationTokenSource Cts { get; init; }
            public int Waiters;
            public DateTime? CompletedUtc;
        }

        /// <summary>Anahtar: müşteri + site kümesi + gün. NESNE KİMLİĞİ YOK: servisler Scoped, her istek yeni nesne üretir.</summary>
        internal static string KeyFor(Guid userId, IEnumerable<string> sites)
            => userId.ToString("N") + "|" + string.Join('|', sites.OrderBy(site => site, StringComparer.OrdinalIgnoreCase))
               + "@" + DateTime.UtcNow.ToString("yyyy-MM-dd");

        /// <summary>
        /// Süren okuma HER ZAMAN paylaşılır; biten okuma, BİTİŞİNDEN itibaren <paramref name="ttl"/> süre geçerlidir.
        /// Ölçüm çağıranın iptal belirtecine değil ortak bir belirtece bağlıdır: tüm bekleyenler vazgeçerse okuma durdurulur
        /// (kopan isteklerin arka planda sonuna kadar okuması gerilemesi olmasın), biri bekliyorsa sürer.
        /// </summary>
        internal static async Task<(long Bytes, bool Measured)> GetAsync(
            string key, Func<CancellationToken, Task<(long Bytes, bool Measured)>> measure, CancellationToken cancellationToken, TimeSpan? ttl = null)
        {
            var geçerlilik = ttl ?? DefaultTtl;
            Entry entry;
            lock (Gate)
            {
                // Süresi dolanları süpür: anahtar gün+müşteri bazlı, süpürülmezse sözlük sınırsız büyür.
                var simdi = DateTime.UtcNow;
                foreach (var eski in Entries.Where(item => item.Value.CompletedUtc is { } bitis && simdi - bitis >= geçerlilik).Select(item => item.Key).ToArray())
                {
                    Entries.Remove(eski);
                }

                if (!Entries.TryGetValue(key, out var existing)
                    || (existing.CompletedUtc is { } done && DateTime.UtcNow - done >= geçerlilik))
                {
                    var cts = new CancellationTokenSource();
                    var created = new Entry { Cts = cts, Task = null! };
                    existing = new Entry
                    {
                        Cts = cts,
                        Task = RunAsync(key, measure, cts, () => created)
                    };
                    created = existing;
                    Entries[key] = existing;
                }

                existing.Waiters++;
                entry = existing;
            }

            try
            {
                return await entry.Task.WaitAsync(cancellationToken);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                lock (Gate)
                {
                    entry.Waiters--;
                    if (entry.Waiters <= 0 && !entry.Task.IsCompleted)
                    {
                        entry.Cts.Cancel();
                        if (Entries.TryGetValue(key, out var current) && ReferenceEquals(current, entry)) Entries.Remove(key);
                    }
                }

                throw;
            }
        }

        private static async Task<(long Bytes, bool Measured)> RunAsync(
            string key, Func<CancellationToken, Task<(long Bytes, bool Measured)>> measure, CancellationTokenSource cts, Func<Entry> self)
        {
            await Task.Yield(); // Entries yazılıp self atanana kadar bekle
            try
            {
                var result = await measure(cts.Token);
                lock (Gate) { self().CompletedUtc = DateTime.UtcNow; }
                return result;
            }
            catch
            {
                // Başarısız/iptal edilmiş okuma ÖNBELLEKLENMEZ.
                lock (Gate)
                {
                    if (Entries.TryGetValue(key, out var current) && ReferenceEquals(current, self())) Entries.Remove(key);
                }

                throw;
            }
        }

        internal static int Count { get { lock (Gate) { return Entries.Count; } } }

        internal static void Clear()
        {
            lock (Gate) { Entries.Clear(); }
        }
    }

    /// <inheritdoc />
    public async Task<SubscriptionUsageDto> GetUsageAsync(Guid userId, CancellationToken cancellationToken = default)
    {
        var scope = await customerScopes.GetScopeAsync(userId, cancellationToken);
        var kullanici = await dbContext.Users.FirstOrDefaultAsync(item => item.Id == userId, cancellationToken);

        // Kullanım EKRANI için ölçüm: kısa önbellek + tek uçuş (aynı abonelik için eşzamanlı/ardışık açılışlar
        // bütün ayın günlüğünü yeniden okutmasın). Zorlama (EnforceAllAsync) önbellek KULLANMAZ.
        var siteler = scope.Sites.ToArray();
        var (bayt, olculebildi) = await UsageTrafficCache.GetAsync(
            UsageTrafficCache.KeyFor(userId, siteler),
            async token =>
            {
                // Paylaşılan okuma, ilk çağıranın isteği bitince kapanan Scoped bağımlılıklara (DbContext, IIS) DOKUNMAZ:
                // kendi kapsamını açar. Kapsam fabrikası yoksa (doğrudan kurulan test örneği) verilen servis kullanılır.
                if (scopeFactory is null) return await TrafikOlcAsync(siteler, token);
                await using var kapsam = scopeFactory.CreateAsyncScope();
                var istatistik = kapsam.ServiceProvider.GetRequiredService<IWebStatisticsService>();
                return await TrafikOlcAsync(siteler, token, istatistik);
            },
            cancellationToken);

        // DİSK DE TRAFİK GİBİ: sayının yanında "ölçülebildi mi" de taşınır. Bu ekran müşterinin
        // kotasına ne kadar kaldığını okuduğu yerdir; kesilmiş bir ölçümü tam değer gibi yazmak,
        // müşteriyi dolmak üzere olan bir kotayla "yerim var" sanmaya bırakırdı.
        var disk = await customerScopes.GetDiskUsageMbAsync(userId, cancellationToken);

        return new SubscriptionUsageDto
        {
            UserId = userId,
            UserName = kullanici?.UserName ?? string.Empty,
            PlanId = scope.PlanId,
            PlanName = scope.PlanName,
            TrafficBytesThisMonth = bayt,
            TrafficLimitGb = scope.MaxTrafficGbPerMonth,
            TrafficMeasured = olculebildi,
            ExpiresAtUtc = scope.ExpiresAtUtc,
            IsExpired = scope.IsExpired,
            IsSuspended = scope.IsSuspended,
            SuspendedAtUtc = scope.SuspendedAtUtc,
            SuspendReason = scope.SuspendReason,
            SiteCount = scope.Sites.Count,
            MaxSites = scope.MaxSites,
            DiskUsageMb = disk.UsageMb,
            DiskMeasured = disk.Measured,
            DiskUsageTruncatedReasonKey = disk.TruncatedReasonKey,
            MaxDiskMb = scope.MaxDiskMb
        };
    }

    /// <summary>
    /// Aboneliğin BU TAKVİM AYINDAKİ trafiğini ölçer.
    /// </summary>
    /// <remarks>
    /// <para>
    /// Kaynak, sitelerin IIS erişim günlükleridir (gönderilen bayt). Barındırma sektöründe sayım
    /// takvim ayı üzerinden yapılır ve ayın 1'inde sıfırlanır; panel de öyle yapıyor.
    /// </para>
    /// <para>
    /// <b>Ölçülemeyen site, sıfır SAYILMAZ.</b> Bir sitenin günlüğü okunamıyorsa (IIS günlük
    /// tutmuyor, klasör erişilemez) bunu "trafik yok" saymak, kotayı sessizce devre dışı bırakmak
    /// olurdu. O yüzden ölçüm bayrağı ayrıca döner ve ölçülemeyen abonelikte kota UYGULANMAZ.
    /// </para>
    /// </remarks>
    private async Task<(long Bytes, bool Measured)> TrafikOlcAsync(
        IReadOnlyCollection<string> siteler,
        CancellationToken cancellationToken,
        IWebStatisticsService? kaynak = null)
    {
        var (bayt, olculdu, _) = await TrafikOlcDetayAsync(siteler, cancellationToken, kaynak);
        return (bayt, olculdu);
    }

    private async Task<(long Bytes, bool Measured, IReadOnlyList<string> Reasons)> TrafikOlcDetayAsync(
        IReadOnlyCollection<string> siteler,
        CancellationToken cancellationToken,
        IWebStatisticsService? kaynak = null)
    {
        var istatistik = kaynak ?? webStatistics;
        if (siteler.Count == 0)
        {
            // Sitesi olmayan aboneliğin trafiği gerçekten sıfırdır — bu ölçülmüş bir sıfırdır.
            return (0, true, []);
        }

        // Ayın başından bugüne kaç gün geçti (dahil).
        var bugun = DateTime.UtcNow.Date;
        var gun = bugun.Day;

        long toplam = 0;
        var hepsiOlculdu = true;
        var sebepler = new HashSet<string>(StringComparer.Ordinal);

        foreach (var site in siteler)
        {
            cancellationToken.ThrowIfCancellationRequested();
            try
            {
                // Satır sınırsız, akışla toplam; ölçülemeyen kısım bayrakla gelir (alt sınır).
                var trafik = await istatistik.GetSiteTrafficAsync(site, gun, cancellationToken);
                toplam += trafik.Bytes;
                if (!trafik.Measured)
                {
                    hepsiOlculdu = false;
                    foreach (var sebep in trafik.Reasons) sebepler.Add(sebep);
                    logger.LogWarning("Abonelik trafiği eksik ölçüldü: {Site} ({Reasons})", site, string.Join(',', trafik.Reasons));
                }
            }
            catch (Exception exception) when (exception is not OperationCanceledException)
            {
                hepsiOlculdu = false;
                sebepler.Add(AdaPanel.Core.Dtos.Statistics.SiteTrafficDto.ReasonCodes.FileUnreadable);
                logger.LogWarning(exception, "Abonelik trafiği okunamadı: {Site}", site);
            }
        }

        return (toplam, hepsiOlculdu, sebepler.OrderBy(sebep => sebep, StringComparer.Ordinal).ToArray());
    }

    /// <inheritdoc />
    public async Task<IReadOnlyCollection<SubscriptionEnforcementChangeDto>> EnforceAllAsync(CancellationToken cancellationToken = default)
    {
        var degisenler = new List<SubscriptionEnforcementChangeDto>();

        // Disk aşımı bayrağı ZATEN olan abonelikler: her turda aynı JSON'u yeniden yazmamak için.
        var diskBayrakli = new HashSet<Guid>();
        var trafikBayrakli = new HashSet<Guid>();
        try
        {
            foreach (var durum in await customerScopes.GetAttentionStatesAsync(cancellationToken))
            {
                if (durum.DiskOverage is not null)
                {
                    diskBayrakli.Add(durum.UserId);
                }

                if (durum.TrafficUnmeasured is not null)
                {
                    trafikBayrakli.Add(durum.UserId);
                }
            }
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            logger.LogWarning(exception, "Disk aşımı bayrakları okunamadı.");
        }

        foreach (var userId in await customerScopes.GetSubscriptionUserIdsAsync(cancellationToken))
        {
            cancellationToken.ThrowIfCancellationRequested();
            try
            {
                var degisim = await AboneligiDenetleAsync(userId, trafikBayrakli.Contains(userId), cancellationToken);
                if (degisim is not null)
                {
                    degisenler.Add(degisim);
                }

                await BekleyenAdimlariYenidenDeneAsync(userId, cancellationToken);
                await DiskAsimiBayragiAsync(userId, diskBayrakli.Contains(userId), cancellationToken);
            }
            catch (Exception exception)
            {
                // Tek bir aboneliğin hatası TURU DÜŞÜRMEZ; diğerleri denetlenmeye devam eder.
                logger.LogWarning(exception, "Abonelik denetimi başarısız: {UserId}", userId);
            }
        }

        return degisenler;
    }

    /// <summary>
    /// M2: kapatılamayan (askıda hâlâ açık) ya da açılamayan (askı kalktı, hâlâ kapalı) kaynakları her
    /// turda yeniden dener. Eskiden durdurulamayan site bir daha DENENMİYORDU: abonelik "askıda" görünür,
    /// site yayında kalırdı. Sonuç denetim kaydına yazılır; hâlâ başarısızsa dikkat akışında görünür.
    /// </summary>
    private async Task BekleyenAdimlariYenidenDeneAsync(Guid userId, CancellationToken cancellationToken)
    {
        var scope = await customerScopes.GetScopeAsync(userId, cancellationToken);
        var kullanici = await dbContext.Users.AsNoTracking().FirstOrDefaultAsync(item => item.Id == userId, cancellationToken);

        // Yönetici müşteriyi ELLE pasife aldıysa (IsActive=false) kaynaklar kapalı KALMALIDIR.
        var kapaliOlmali = scope.IsSuspended || kullanici is { IsActive: false };
        var rapor = await suspender.RetryAsync(userId, kapaliOlmali, scope.Sites, cancellationToken);
        if (rapor is null)
        {
            return;
        }

        var (aktor, ip, tetikleyici) = Aktor();
        var cumle = kapaliOlmali
            ? SiteSuspensionReport.Stopped(rapor.SitesRequested, rapor.SitesFailed)
            : SiteSuspensionReport.Started(rapor.SitesRequested, rapor.SitesFailed);
        if (rapor.Extras.Length > 0)
        {
            cumle += " " + rapor.Extras;
        }

        await auditService.WriteForSubscriptionAsync(
            "subscription.retry",
            $"subscription:{userId:N}",
            $"Pending {(kapaliOlmali ? "suspension" : "resume")} steps retried (trigger: {tetikleyici}); {cumle}",
            aktor,
            userId,
            ip,
            cancellationToken);
    }

    /// <summary>
    /// M3: plan disk tavanı aşıldıysa BAYRAK konur (dikkat akışı gösterir), altına inince kalkar. Otomatik
    /// askı YOKTUR: planda böyle bir ayar yok ve yeni bir askı politikası uydurulmadı. Kesilmiş ölçüm bir
    /// ALT SINIRDIR; alt sınır tavanı aşıyorsa gerçek kullanım da aşar, bu yüzden bayrak güvenle konur.
    /// </summary>
    private async Task DiskAsimiBayragiAsync(Guid userId, bool zatenBayrakli, CancellationToken cancellationToken)
    {
        var scope = await customerScopes.GetScopeAsync(userId, cancellationToken);
        if (scope.MaxDiskMb <= 0)
        {
            if (zatenBayrakli)
            {
                await customerScopes.SetDiskOverageAsync(userId, null, cancellationToken);
            }

            return;
        }

        var disk = await customerScopes.GetDiskUsageMbAsync(userId, cancellationToken);
        var asildi = disk.UsageMb > scope.MaxDiskMb;
        if (asildi && !zatenBayrakli)
        {
            await customerScopes.SetDiskOverageAsync(
                userId,
                new DiskOverageState { DetectedAtUtc = DateTime.UtcNow, UsageMb = disk.UsageMb, MaxDiskMb = scope.MaxDiskMb },
                cancellationToken);
        }
        else if (!asildi && zatenBayrakli && disk.Measured)
        {
            // Yalnız TAM ölçümle kaldırılır: eksik ölçüm "sığıyor" demek değildir.
            await customerScopes.SetDiskOverageAsync(userId, null, cancellationToken);
        }
    }

    private async Task<SubscriptionEnforcementChangeDto?> AboneligiDenetleAsync(Guid userId, bool trafikBayrakliydi, CancellationToken cancellationToken)
    {
        var scope = await customerScopes.GetScopeAsync(userId, cancellationToken);

        // 1) SÜRE. Ölçüm gerektirmez, en kesin kural.
        if (scope.IsExpired && !scope.IsSuspended)
        {
            await SuspendAsync(userId, "expired", cancellationToken);
            return await DegisimAsync(userId, "suspended", "expired", cancellationToken);
        }

        // 2) TRAFİK. Yalnız kota tanımlıysa VE ölçebildiysek.
        if (scope.MaxTrafficGbPerMonth > 0)
        {
            var (bayt, olculdu, sebepler) = await TrafikOlcDetayAsync(scope.Sites, cancellationToken);
            // `MaxTrafficGbPerMonth` adı "Gb" der, değeri GiB'dir — bilinçli bir tel uyumu; gerekçesi
            // PanelUnits'te yazılı. Taban oradan gelir, burada yeniden türetilmez.
            var sinir = PanelUnits.GibibytesToBytes(scope.MaxTrafficGbPerMonth);

            // ÖLÇÜLEMEYEN trafik "aşılmadı" DEMEK değildir: toplam bu durumda okunabilen kısmın ALT SINIRIDIR.
            // Alt sınır kotayı zaten aşıyorsa gerçek kullanım da aşar → kota uygulanır. Aşmıyorsa ne askıya
            // alınır ne de "aşılmadı" denir; yönetici dikkat akışında uyarı görür (aşağıdaki bayrak).
            if (!olculdu && bayt < sinir)
            {
                if (!trafikBayrakliydi)
                {
                    await customerScopes.SetTrafficUnmeasuredAsync(
                        userId,
                        new TrafficUnmeasuredState { DetectedAtUtc = DateTime.UtcNow, LowerBoundBytes = bayt, Reasons = string.Join(',', sebepler) },
                        cancellationToken);
                    logger.LogWarning("Abonelik trafiği ÖLÇÜLEMEDİ, kota işlemiyor olabilir: {UserId} ({Reasons})", userId, string.Join(',', sebepler));
                }
            }
            else if (trafikBayrakliydi)
            {
                await customerScopes.SetTrafficUnmeasuredAsync(userId, null, cancellationToken);
            }

            if (bayt >= sinir && !scope.IsSuspended)
            {
                await SuspendAsync(userId, "traffic", cancellationToken);
                return await DegisimAsync(userId, "suspended", "traffic", cancellationToken);
            }

            // TRAFİKTEN askıya alınmış bir abonelik, YENİ AY başlayınca kendiliğinden açılır.
            // Ayın sıfırlanmasını beklemek yerine ölçümün kendisine bakıyoruz: kota altına
            // düşmüşse sebep ortadan kalkmıştır.
            if (scope.IsSuspended && scope.SuspendReason == "traffic" && olculdu && bayt < sinir && !scope.IsExpired)
            {
                await ResumeAsync(userId, cancellationToken);
                return await DegisimAsync(userId, "resumed", "traffic", cancellationToken);
            }
        }
        else
        {
            if (trafikBayrakliydi)
            {
                // Kota kaldırıldı: eski "ölçülemedi" uyarısı yetim kalmasın.
                await customerScopes.SetTrafficUnmeasuredAsync(userId, null, cancellationToken);
            }

            // KOTA KALKTI (plan sınırsız trafiğe çevrildi ya da plan bağı kalkıp özel limit 0 oldu):
            // trafik kotası YÜZÜNDEN askıya alınmış abonelik açılır. Bu dal olmadan kota sınırsız
            // olunca "traffic" askısını açacak hiçbir kural kalmıyordu ve abonelik, artık var olmayan
            // bir sınır yüzünden sonsuza dek kapalı duruyordu. YALNIZ "traffic" sebebi açılır: elle
            // ("manual"), ödeme ya da süre ("expired") yüzünden askıda olan hesaba dokunulmaz.
            if (scope.IsSuspended && scope.SuspendReason == "traffic" && !scope.IsExpired)
            {
                await ResumeAsync(userId, cancellationToken);
                return await DegisimAsync(userId, "resumed", "traffic", cancellationToken);
            }
        }

        // 3) SÜRESİ UZATILMIŞSA geri aç. "expired" ile askıya alınmış ama artık süresi dolu
        //    olmayan abonelik (yönetici tarihi ileri aldı) beklemede kalmamalı.
        if (scope.IsSuspended && scope.SuspendReason == "expired" && !scope.IsExpired)
        {
            await ResumeAsync(userId, cancellationToken);
            return await DegisimAsync(userId, "resumed", "expired", cancellationToken);
        }

        return null;
    }

    private async Task<SubscriptionEnforcementChangeDto> DegisimAsync(Guid userId, string eylem, string sebep, CancellationToken cancellationToken)
    {
        var kullanici = await dbContext.Users.FirstOrDefaultAsync(item => item.Id == userId, cancellationToken);
        return new SubscriptionEnforcementChangeDto
        {
            UserId = userId,
            UserName = kullanici?.UserName ?? string.Empty,
            Action = eylem,
            Reason = sebep
        };
    }

    /// <inheritdoc />
    public async Task SuspendAsync(Guid userId, string reason, CancellationToken cancellationToken = default)
    {
        await customerScopes.SuspendAsync(userId, reason, cancellationToken);

        var scope = await customerScopes.GetScopeAsync(userId, cancellationToken);

        // DURDURULAN sayilir, ISTENEN degil (bkz. SiteSuspensionReport). Siteler + FTP hesaplari +
        // zamanlanmis gorevler kapatilir; her kaynagin ONCEKI hali kaydedilir ve acilista yalniz
        // askidan once acik olanlar geri acilir. Kapatilamayanlar bekleyen adim olarak kalir:
        // her denetim turunda yeniden denenir ve dikkat akisinda gorunur.
        var rapor = await suspender.CloseAsync(userId, scope.Sites, cancellationToken);
        var durdurulamayan = rapor.SitesFailed;

        var (aktor, ip, tetikleyici) = Aktor();

        // Basarisiz siteler ADIYLA yazilir: "3 tanesi durdurulamadi" demek yoneticiye hangi
        // sitenin hâlâ yayinda oldugunu SOYLEMEZ, yani kayit okunabilir ama ise yaramaz olurdu.
        //
        // CUMLE TEK KAYNAKTAN gelir (SiteSuspensionReport): ayni karar yoneticinin musteriyi ELLE
        // askiya aldigi yolda (UserManagementService) da verilir ve orasi kopyalanmadigi icin
        // ISTENEN sayiyi yazmaya devam ediyordu.
        var durum = SiteSuspensionReport.Stopped(scope.Sites.Count, durdurulamayan);
        if (rapor.Extras.Length > 0)
        {
            durum += " " + rapor.Extras;
        }

        await auditService.WriteForSubscriptionAsync(
            "subscription.suspended",
            $"subscription:{userId:N}",
            $"Subscription suspended (rule: {reason}, trigger: {tetikleyici}); {durum}",
            aktor,
            userId,
            ip,
            cancellationToken);
    }

    /// <inheritdoc />
    public async Task ResumeAsync(Guid userId, CancellationToken cancellationToken = default)
    {
        var oncekiKapsam = await customerScopes.GetScopeAsync(userId, cancellationToken);
        await customerScopes.ResumeAsync(userId, cancellationToken);

        // YETKI SIRASI: askiyi kaldirmak kaynagi ACMAZ eger BASKA kaynak hala kapali istiyorsa. Yonetici
        // musteriyi pasife aldiysa (IsActive=false) bayinin/otomatik turun askiyi kaldirmasi siteleri,
        // FTP'yi ve gorevleri acamaz; kayit korunur, pasif etkinlesince acilir.
        var pasifMusteri = await dbContext.Users.AsNoTracking().FirstOrDefaultAsync(item => item.Id == userId, cancellationToken);
        if (pasifMusteri is { IsActive: false })
        {
            var (a0, ip0, t0) = Aktor();
            await auditService.WriteForSubscriptionAsync(
                "subscription.resumed",
                $"subscription:{userId:N}",
                $"Subscription suspension lifted (trigger: {t0}); resources KEPT CLOSED because the customer is deactivated (IsActive=false).",
                a0, userId, ip0, cancellationToken);
            return;
        }

        // KARDES YOL, AYNI HATA: acilmayan kaynak sessiz kalmaz. Yalniz askidan ONCE acik olanlar acilir
        // (musterinin elle durdurdugu site/hesap/gorev kapali kalir); acilamayanlar bekleyen adimdir.
        var rapor = await suspender.RestoreAsync(
            userId, cancellationToken, oncekiKapsam.Sites);
        var baslatilamayan = rapor.SitesFailed;

        var (aktor, ip, tetikleyici) = Aktor();

        var durum = SiteSuspensionReport.Started(rapor.SitesRequested, baslatilamayan);
        if (rapor.Extras.Length > 0)
        {
            durum += " " + rapor.Extras;
        }

        await auditService.WriteForSubscriptionAsync(
            "subscription.resumed",
            $"subscription:{userId:N}",
            $"Subscription resumed (trigger: {tetikleyici}); {durum}",
            aktor,
            userId,
            ip,
            cancellationToken);
    }

    /// <summary>Askı/açma kaydının AKTÖRÜ, IP'si ve tetikleyicisi — ölçülerek.</summary>
    /// <remarks>
    /// <para>
    /// <b>Düzeltilen hata:</b> bu iki kayıt <c>userId</c> olarak ABONELİĞİN SAHİBİNİ yazıyordu ve IP
    /// hiç yoktu. Yani bir yönetici müşteriyi elle askıya aldığında kayıt "müşteri kendini askıya
    /// aldı" diyordu — denetim kaydının cevaplaması gereken tek soru ("kim yaptı") tam tersine
    /// cevaplanıyordu. Üstelik yanlış olduğu biliniyordu: denetleyiciye, doğru aktörü taşıyan İKİNCİ
    /// bir kayıt eklenmişti; yani her elle askı iki satır üretiyor, biri yalan söylüyordu.
    /// </para>
    /// <para>
    /// Ayrım TAHMİN EDİLMEZ, ÖLÇÜLÜR: HTTP bağlamı varsa işlemi bir insan panelden tetiklemiştir
    /// (aktör + IP vardır); yoksa arka plan turudur ve aktörü yoktur. "Kural" (manual/traffic/
    /// expired) ile "tetikleyici" (panel/arka plan) ayrı yazılır çünkü ayrı şeylerdir: yönetici
    /// kota turunu elle de başlatabilir; o zaman kural "traffic", tetikleyici "panel"dir.
    /// </para>
    /// </remarks>
    private (Guid? Aktor, string? Ip, string Tetikleyici) Aktor()
    {
        var context = httpContextAccessor?.HttpContext;
        if (context is null)
        {
            return (null, null, "automatic background enforcement");
        }

        var deger = context.User?.FindFirst(ClaimTypes.NameIdentifier)?.Value;
        return (
            Guid.TryParse(deger, out var aktor) ? aktor : null,
            context.Connection.RemoteIpAddress?.ToString(),
            "panel request");
    }
}
