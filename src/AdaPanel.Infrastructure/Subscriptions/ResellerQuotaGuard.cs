using AdaPanel.Core.Common;
using AdaPanel.Core.Dtos.Users;
using AdaPanel.Core.Interfaces;

namespace AdaPanel.Infrastructure.Subscriptions;

/// <summary>
/// Bayi tavanının ÖLÇÜMÜ ve DAYATILMASI. Tek kaynak: tavanı soran her yol buradan geçer.
/// </summary>
/// <remarks>
/// <para>
/// Statik ve bağımlılıkları parametre: tavan ölçümü hem kapsam servisini hem tavan deposunu
/// gerektiriyor, ikisini tek bir servise enjekte etmek ise DI döngüsü doğururdu
/// (bkz. <see cref="IResellerQuotaService"/>).
/// </para>
/// <para>
/// <b>Denetim DAĞITILANA bakar, kullanılana değil.</b> Bayi tavanının anlamı "bu kadarını
/// satabilirsin"dir; müşteri hakkı verildiği anda satılmıştır. Kullanılana bakılsaydı bayi
/// 50 sitelik tavanla 500 sitelik hak dağıtır, tavan yalnız müşteriler siteyi AÇTIKÇA
/// devreye girer ve fatura ile gerçeklik tutmazdı.
/// </para>
/// </remarks>
public static class ResellerQuotaGuard
{
    /// <summary>
    /// Bayi site tavanı aşıldı.
    /// <para>
    /// Anahtar fırlatma yerlerinde METİN olarak yazılır, bu sabitten okunmaz: çeviri kapsamı testi
    /// (<c>MessageKeyCoverageTests</c>) kaynağı düz metin arayarak tarar ve sabitten okunan anahtar
    /// taramada görünmez — çevirisi unutulduğunda kullanıcı ekranda ham anahtarı görür. Sabit
    /// yalnız okunabilirlik ve testlerin başvurusu için var.
    /// </para>
    /// </summary>
    /// <summary>YÖNETİCİ işleminde tavan aşıldı (iletide hangi bayi ve hangi sınır olduğu yazar).</summary>
    public const string AdminCeilingKey = "reseller.ceiling_exceeded_admin";

    public const string SiteQuotaKey = "reseller.site_quota_exceeded";

    /// <summary>Bayi disk tavanı aşıldı (gerekçe: <see cref="SiteQuotaKey"/>).</summary>
    public const string DiskQuotaKey = "reseller.disk_quota_exceeded";

    /// <summary>
    /// Bayinin tavanı ve o tavanın ne kadarının dağıtıldığı. Tavan yoksa limitler 0 (sınırsız) döner.
    /// </summary>
    public static async Task<ResellerQuotaUsageDto> MeasureAsync(
        IResellerQuotaService quotas,
        ICustomerScopeService scopes,
        Guid resellerId,
        CancellationToken cancellationToken = default)
    {
        var tavan = await quotas.GetQuotaAsync(resellerId, cancellationToken);
        var musteriler = await scopes.GetOwnedUserIdsAsync(resellerId, cancellationToken);

        var kullanim = new ResellerQuotaUsageDto
        {
            ResellerId = resellerId,
            MaxSites = tavan?.MaxSites ?? 0,
            MaxDiskMb = tavan?.MaxDiskMb ?? 0,
            CustomerCount = musteriler.Count
        };

        foreach (var musteriId in musteriler)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var kapsam = await scopes.GetScopeAsync(musteriId, cancellationToken);

            // 0 = SINIRSIZ. Sınırsız bir müşteri, tavanı olan bir bayide tavanı fiilen deler;
            // toplama katılamaz (kaç edeceği bilinmiyor) ama sessizce yok da sayılamaz.
            if (kapsam.MaxSites <= 0 || kapsam.MaxDiskMb <= 0)
            {
                kullanim.HasUnlimitedCustomer = true;
            }

            kullanim.AllocatedSites += Math.Max(0, kapsam.MaxSites);
            kullanim.AllocatedDiskMb += Math.Max(0, kapsam.MaxDiskMb);
        }

        // Bayinin KENDİ doğrudan siteleri de tavandan düşer: aksi hâlde bayi müşteri açmadan
        // sınırsız site kurarak tavanı tamamen atlardı.
        var kendiSiteleri = await scopes.GetAssignedSitesAsync(resellerId, cancellationToken);
        kullanim.AllocatedSites += kendiSiteleri.Count;

        var etkinSiteler = await scopes.GetResellerSitesAsync(resellerId, cancellationToken);
        kullanim.UsedSites = etkinSiteler.Count;

        return kullanim;
    }

    /// <summary>Bir müşterinin YENİ site/disk payı. <c>Guid.Empty</c> / bayiye ait olmayan kimlik = henüz var olmayan müşteri.</summary>
    public sealed record AllocationChange(Guid CustomerId, int NewMaxSites, int NewMaxDiskMb);

    /// <summary>
    /// Bir müşteriye verilecek YENİ limitlerin bayinin tavanına sığdığını doğrular; sığmıyorsa 403.
    /// </summary>
    /// <param name="targetCustomerId">
    /// Limiti değişen müşteri. Toplam hesaplanırken bu müşterinin ESKİ payı çıkarılır, yenisi
    /// eklenir — aksi hâlde bir müşterinin planını AYNI plana yeniden bağlamak bile tavanı
    /// aşıyor görünürdü (payı iki kez sayılırdı).
    /// </param>
    /// <remarks>
    /// Tek hesap <see cref="EnsureChangesFitAsync"/>; müşteri ekranı, plan bağlama, plan güncelleme ve
    /// bayinin kendi site açması hep ondan geçer.
    /// </remarks>
    public static Task EnsureAllocationFitsAsync(
        IResellerQuotaService quotas,
        ICustomerScopeService scopes,
        Guid resellerId,
        Guid targetCustomerId,
        int newMaxSites,
        int newMaxDiskMb,
        CancellationToken cancellationToken = default)
        => EnsureChangesFitAsync(
            quotas, scopes, resellerId, [new AllocationChange(targetCustomerId, newMaxSites, newMaxDiskMb)], 0, cancellationToken);

    /// <summary>
    /// Bayi KENDİ doğrudan sitesini açmadan önce: yeni site, müşterilere dağıtılmış paylarla birlikte
    /// tavanı aşıyorsa 403. Eskiden yalnız bayinin kendi sitelerinin SAYISI tavanla karşılaştırılıyordu;
    /// müşterilere dağıtılan pay hesaba girmediği için bayi tavanı müşterileriyle birlikte aşabiliyordu.
    /// </summary>
    public static Task EnsureOwnSiteFitsAsync(
        IResellerQuotaService quotas,
        ICustomerScopeService scopes,
        Guid resellerId,
        CancellationToken cancellationToken = default)
        => EnsureChangesFitAsync(quotas, scopes, resellerId, [], 1, cancellationToken);

    /// <summary>
    /// Bir PLAN güncellenince ona bağlı müşterilerin yeni payları, sahibi olan her bayinin tavanına
    /// sığmalı. Plan bir kopya değil bağdır: plan büyüyünce bağlı BÜTÜN müşteriler anında büyür, bu
    /// yüzden tavan, plan bağlanırken değil güncellenirken de denetlenir.
    /// </summary>
    public static async Task EnsurePlanChangeFitsAsync(
        IResellerQuotaService quotas,
        ICustomerScopeService scopes,
        string planId,
        int newMaxSites,
        int newMaxDiskMb,
        CancellationToken cancellationToken = default)
    {
        foreach (var bayi in await ResellersUsingPlanAsync(scopes, planId, cancellationToken))
        {
            await EnsurePlanChangeFitsForAsync(quotas, scopes, bayi, planId, newMaxSites, newMaxDiskMb, cancellationToken);
        }
    }

    /// <summary>Plan değişikliğinin TEK bir bayinin tavanına etkisi (yönetici ekranı hangi bayide takıldığını bilsin diye ayrı).</summary>
    public static async Task EnsurePlanChangeFitsForAsync(
        IResellerQuotaService quotas,
        ICustomerScopeService scopes,
        Guid resellerId,
        string planId,
        int newMaxSites,
        int newMaxDiskMb,
        CancellationToken cancellationToken = default)
    {
        var degisiklikler = new List<AllocationChange>();
        foreach (var musteriId in await scopes.GetOwnedUserIdsAsync(resellerId, cancellationToken))
        {
            var kapsam = await scopes.GetScopeAsync(musteriId, cancellationToken);
            if (string.Equals(kapsam.PlanId, planId, StringComparison.OrdinalIgnoreCase))
            {
                degisiklikler.Add(new AllocationChange(musteriId, newMaxSites, newMaxDiskMb));
            }
        }

        await EnsureChangesFitAsync(quotas, scopes, resellerId, degisiklikler, 0, cancellationToken);
    }

    /// <summary>Verilen plana bağlı müşterilerin sahibi olan bayiler.</summary>
    public static async Task<IReadOnlyCollection<Guid>> ResellersUsingPlanAsync(
        ICustomerScopeService scopes,
        string planId,
        CancellationToken cancellationToken = default)
    {
        var bayiler = new HashSet<Guid>();
        foreach (var kullanici in await scopes.GetSubscriptionUserIdsAsync(cancellationToken))
        {
            var kapsam = await scopes.GetScopeAsync(kullanici, cancellationToken);
            if (!string.Equals(kapsam.PlanId, planId, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            if (await scopes.GetOwnerAsync(kullanici, cancellationToken) is { } sahip)
            {
                bayiler.Add(sahip);
            }
        }

        return bayiler;
    }

    /// <summary>
    /// TEK HESAP. Verilen değişiklikler uygulanırsa bayinin dağıttığı toplam (müşteri payları + kendi
    /// siteleri) tavanı aşıyor mu?
    /// </summary>
    /// <remarks>
    /// <para>
    /// <b>Yalnız yeni ARTIŞ reddedilir.</b> Tavanı zaten aşmış (eski sürümden gelen ya da tavanı
    /// sonradan düşürülmüş) bir bayinin mevcut müşterileri bozulmaz: payı artmayan bir değişiklik
    /// (aynı planı yeniden bağlamak, payı küçültmek, e-posta düzenlemek) tavan aşık olsa da geçer.
    /// Reddedilen, bir payı büyüten ya da sınırsıza çeviren değişikliktir.
    /// </para>
    /// <para>
    /// SINIRSIZ (0) pay ölçülemez: tavanı olan bayide sınırsız pay varken yeni artış kabul edilirse
    /// "tavan geçildi mi" sorusu yanıtsız kalır; ölçemediğimizi kabul edip reddediyoruz.
    /// </para>
    /// </remarks>
    public static async Task EnsureChangesFitAsync(
        IResellerQuotaService quotas,
        ICustomerScopeService scopes,
        Guid resellerId,
        IReadOnlyCollection<AllocationChange> changes,
        int extraOwnSites,
        CancellationToken cancellationToken = default)
    {
        var tavan = await quotas.GetQuotaAsync(resellerId, cancellationToken);
        if (tavan is null)
        {
            return; // tavan tanımlı değil → mevcut davranış (sınırsız) korunur
        }

        var degisimler = changes.ToDictionary(change => change.CustomerId);
        var sahip = await scopes.GetOwnedUserIdsAsync(resellerId, cancellationToken);
        var sahipKumesi = sahip.ToHashSet();

        long siteToplam = 0;
        long diskToplam = 0;
        var siteSinirsiz = false;
        var diskSinirsiz = false;
        var siteArtis = extraOwnSites > 0;
        var diskArtis = false;
        // Sınırsızdan sayıya geçiş: SINIRSIZLIĞI azaltır (artış sayılmaz, "sınırsız pay var" gerekçesiyle reddedilmez)
        // ama ölçülen toplamı büyütür; yeni toplam tavanı aşıyorsa yine reddedilir.
        var siteOlcuArtisi = false;
        var diskOlcuArtisi = false;

        foreach (var musteriId in sahip)
        {
            var kapsam = await scopes.GetScopeAsync(musteriId, cancellationToken);
            var site = kapsam.MaxSites;
            var disk = kapsam.MaxDiskMb;

            if (degisimler.TryGetValue(musteriId, out var degisim))
            {
                siteArtis |= Increases(site, isNew: false, degisim.NewMaxSites);
                diskArtis |= Increases(disk, isNew: false, degisim.NewMaxDiskMb);
                siteOlcuArtisi |= site <= 0 && degisim.NewMaxSites > 0;
                diskOlcuArtisi |= disk <= 0 && degisim.NewMaxDiskMb > 0;
                site = degisim.NewMaxSites;
                disk = degisim.NewMaxDiskMb;
            }

            Ekle(site, ref siteToplam, ref siteSinirsiz);
            Ekle(disk, ref diskToplam, ref diskSinirsiz);
        }

        // Henüz bayinin müşterisi olmayan (yeni) müşteriler: payın tamamı yeni artıştır.
        foreach (var degisim in changes.Where(change => !sahipKumesi.Contains(change.CustomerId)))
        {
            siteArtis |= Increases(0, isNew: true, degisim.NewMaxSites);
            diskArtis |= Increases(0, isNew: true, degisim.NewMaxDiskMb);
            Ekle(degisim.NewMaxSites, ref siteToplam, ref siteSinirsiz);
            Ekle(degisim.NewMaxDiskMb, ref diskToplam, ref diskSinirsiz);
        }

        siteToplam += (await scopes.GetAssignedSitesAsync(resellerId, cancellationToken)).Count + extraOwnSites;

        if (tavan.MaxSites > 0
            && ((siteArtis && (siteSinirsiz || siteToplam > tavan.MaxSites)) || (siteOlcuArtisi && siteToplam > tavan.MaxSites)))
        {
            throw new AppException("reseller.site_quota_exceeded", 403, 403);
        }

        if (tavan.MaxDiskMb > 0
            && ((diskArtis && (diskSinirsiz || diskToplam > tavan.MaxDiskMb)) || (diskOlcuArtisi && diskToplam > tavan.MaxDiskMb)))
        {
            throw new AppException("reseller.disk_quota_exceeded", 403, 403);
        }

        static void Ekle(int pay, ref long toplam, ref bool sinirsiz)
        {
            if (pay <= 0)
            {
                sinirsiz = true;
            }
            else
            {
                toplam += pay;
            }
        }
    }

    /// <summary>
    /// Yeni pay eskisinden BÜYÜK mü? Sınırsız (0) pay ölçülürken 0 sayılır (bkz. <see cref="MeasureAsync"/>);
    /// ama sınırsızdan sınırsıza geçiş artış değildir, sınırlıdan sınırsıza geçiş artıştır.
    /// </summary>
    private static bool Increases(int oldMax, bool isNew, int newMax)
    {
        if (isNew)
        {
            return true;
        }

        // Sınırsızdan (0) sayıya geçiş HER ZAMAN azalıştır; sınırsıza geçiş ise (sınırlıdan) artıştır.
        if (oldMax <= 0)
        {
            return false;
        }

        return newMax <= 0 || newMax > oldMax;
    }

    // --- Eşzamanlılık: bayi başına tek yazar ---

    private static readonly System.Collections.Concurrent.ConcurrentDictionary<Guid, SemaphoreSlim> Kilitler = new();

    /// <summary>
    /// Bayinin tavanını DEĞİŞTİREN denetle-sonra-yaz işlemleri bu kilidin içinde yapılır.
    /// </summary>
    /// <remarks>
    /// Denetim (oku) ile kayıt (yaz) arasında kilit yoksa iki eşzamanlı istek tavanın son payını
    /// ikisi de boş görür ve toplam tavanı aşar. Kilit BAYİ başınadır: farklı bayiler birbirini
    /// beklemez. Tek süreç içinde çalışır (panel tek IIS sürecidir).
    /// </remarks>
    public static Task<IDisposable> EnterAsync(Guid resellerId, CancellationToken cancellationToken = default, TimeSpan? timeout = null)
        => AcquireAsync(Kilitler.GetOrAdd(resellerId, _ => new SemaphoreSlim(1, 1)), DateTime.UtcNow + (timeout ?? BeklemeSiniri), cancellationToken);

    /// <summary>
    /// Kilit beklemesinin üst sınırı. Klon/site kurulumu sürerken bekleyen istek sonsuza dek asılı kalmaz:
    /// süre dolunca anlaşılır bir 409 (<c>quota.busy</c>) alır. Testler kısaltabilir.
    /// </summary>
    public static TimeSpan BeklemeSiniri { get; set; } = TimeSpan.FromSeconds(30);

    private static readonly System.Collections.Concurrent.ConcurrentDictionary<string, SemaphoreSlim> PlanKilitleri
        = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// PLAN başına kilit: planı OKUYAN-sonra-yazan işlemler (bağlama, oluştururken bağlama, plan güncelleme/silme)
    /// planın okunduğu andan yazıldığı ana kadar planın değişmediğini bu kilitle garanti eder.
    /// SABİT SIRA: önce plan, sonra bayi (kimlik sırasıyla). Başka sıra kilitlenme doğurur.
    /// </summary>
    public static Task<IDisposable> EnterPlanAsync(string planId, CancellationToken cancellationToken = default, TimeSpan? timeout = null)
        => AcquireAsync(PlanKilitleri.GetOrAdd((planId ?? string.Empty).Trim(), _ => new SemaphoreSlim(1, 1)), DateTime.UtcNow + (timeout ?? BeklemeSiniri), cancellationToken);

    /// <summary>Birden çok plan kilidi (ör. bağ değişirken eski + yeni plan), kimlik sırasıyla.</summary>
    public static async Task<IDisposable> EnterPlansAsync(IEnumerable<string?> planIds, CancellationToken cancellationToken = default)
    {
        var sinir = DateTime.UtcNow + BeklemeSiniri;
        var alinan = new List<IDisposable>();
        try
        {
            foreach (var id in planIds.Where(id => !string.IsNullOrWhiteSpace(id)).Select(id => id!.Trim())
                         .Distinct(StringComparer.OrdinalIgnoreCase).OrderBy(id => id, StringComparer.OrdinalIgnoreCase))
            {
                alinan.Add(await AcquireAsync(PlanKilitleri.GetOrAdd(id, _ => new SemaphoreSlim(1, 1)), sinir, cancellationToken));
            }
        }
        catch
        {
            foreach (var lease in alinan)
            {
                lease.Dispose();
            }

            throw;
        }

        return new Lease(alinan);
    }

    private static async Task<IDisposable> AcquireAsync(SemaphoreSlim kilit, DateTime sinirUtc, CancellationToken cancellationToken)
    {
        var kalan = sinirUtc - DateTime.UtcNow;
        if (kalan < TimeSpan.Zero)
        {
            kalan = TimeSpan.Zero;
        }

        if (!await kilit.WaitAsync(kalan, cancellationToken))
        {
            throw new AppException("quota.busy", 409, 409);
        }

        return new Lease(kilit);
    }

    /// <summary>
    /// Birden çok bayinin kilidi; kimlik sırasıyla alınır (kilitlenme olmasın). Toplam bekleme tek süre sınırına bağlıdır.
    /// </summary>
    /// <remarks>
    /// "Tut ve bekle" YOK: sıradaki kilit kısa sürede alınamazsa o ana dek alınanlar BIRAKILIR, meşgul kilit
    /// hiçbir şey tutmadan beklenir ve baştan denenir. Aksi hâlde uzun süren bir klon yüzünden bu istek, ilgisiz
    /// bir bayinin kilidini tutarak onu da bekletirdi.
    /// </remarks>
    public static async Task<IDisposable> EnterAllAsync(IEnumerable<Guid> resellerIds, CancellationToken cancellationToken = default, TimeSpan? timeout = null)
    {
        var sinir = DateTime.UtcNow + (timeout ?? BeklemeSiniri);
        var kilitler = resellerIds.Distinct().OrderBy(id => id)
            .Select(id => Kilitler.GetOrAdd(id, _ => new SemaphoreSlim(1, 1))).ToList();
        var dilim = TimeSpan.FromMilliseconds(100);

        while (true)
        {
            var alinan = new List<IDisposable>();
            SemaphoreSlim? mesgul = null;
            try
            {
                foreach (var kilit in kilitler)
                {
                    if (alinan.Count == 0)
                    {
                        alinan.Add(await AcquireAsync(kilit, sinir, cancellationToken));
                    }
                    else if (await kilit.WaitAsync(dilim, cancellationToken))
                    {
                        alinan.Add(new Lease(kilit));
                    }
                    else
                    {
                        mesgul = kilit;
                        break;
                    }
                }
            }
            catch
            {
                foreach (var lease in alinan)
                {
                    lease.Dispose();
                }

                throw;
            }

            if (mesgul is null)
            {
                return new Lease(alinan);
            }

            foreach (var lease in alinan)
            {
                lease.Dispose();
            }

            // Hiçbir şey TUTMADAN meşgul kilidin boşalmasını bekle (süre sınırı içinde), sonra baştan dene.
            (await AcquireAsync(mesgul, sinir, cancellationToken)).Dispose();
        }
    }

    private sealed class Lease : IDisposable
    {
        private readonly SemaphoreSlim? kilit;
        private readonly List<IDisposable>? alt;
        private int birakildi;

        public Lease(SemaphoreSlim kilit) => this.kilit = kilit;

        public Lease(List<IDisposable> alt) => this.alt = alt;

        public void Dispose()
        {
            if (Interlocked.Exchange(ref birakildi, 1) != 0)
            {
                return;
            }

            kilit?.Release();
            if (alt is not null)
            {
                foreach (var lease in alt)
                {
                    lease.Dispose();
                }
            }
        }
    }

    /// <summary>
    /// Denetimi YÖNETİCİ için çalıştırır: tavan aşılırsa hata, yöneticiye hangi bayinin hangi sınırının
    /// aşıldığını söyler (bayi adı yalnız bu yoldan çıkar; bayi/kiracı yolları kendi iletisini alır).
    /// </summary>
    public static async Task AdminViewAsync(
        Func<Task> check,
        IResellerQuotaService quotas,
        Guid resellerId,
        Func<Guid, CancellationToken, Task<string?>> nameOf,
        string messageKey,
        CancellationToken cancellationToken = default)
    {
        try
        {
            await check();
        }
        catch (AppException exception) when (exception.MessageKey is SiteQuotaKey or DiskQuotaKey)
        {
            var site = exception.MessageKey == SiteQuotaKey;
            var tavan = await quotas.GetQuotaAsync(resellerId, cancellationToken);
            var ad = await nameOf(resellerId, cancellationToken);
            throw new AppException(
                messageKey, 409, 409,
                $"reseller: {ad ?? "?"} ({resellerId:N}); limit: {(site ? $"sites {tavan?.MaxSites}" : $"disk {tavan?.MaxDiskMb} MB")}");
        }
    }

    /// <summary>
    /// Bayinin TANIMLADIĞI bir planın, kendi tavanının üstünde limit vermediğini doğrular.
    /// </summary>
    /// <remarks>
    /// Tahsis denetimi (yukarıdaki) tek başına yetmez: 10 sitelik tavanı olan bayi 100 sitelik bir
    /// plan tanımlayıp müşteri ekranlarında bunu satabilir, tahsis denetimi ancak plan BAĞLANIRKEN
    /// devreye girerdi. Kullanıcıya satılamayacak bir planı önce tanımlatıp sonra reddetmek,
    /// hatayı en geç ve en pahalı yerde göstermek olurdu.
    /// </remarks>
    public static async Task EnsurePlanFitsAsync(
        IResellerQuotaService quotas,
        Guid resellerId,
        int planMaxSites,
        int planMaxDiskMb,
        CancellationToken cancellationToken = default)
    {
        var tavan = await quotas.GetQuotaAsync(resellerId, cancellationToken);
        if (tavan is null)
        {
            return;
        }

        if (tavan.MaxSites > 0 && (planMaxSites <= 0 || planMaxSites > tavan.MaxSites))
        {
            throw new AppException("reseller.site_quota_exceeded", 403, 403);
        }

        if (tavan.MaxDiskMb > 0 && (planMaxDiskMb <= 0 || planMaxDiskMb > tavan.MaxDiskMb))
        {
            throw new AppException("reseller.disk_quota_exceeded", 403, 403);
        }
    }
}
