using AdaPanel.Core.Dtos.Users;
using AdaPanel.Core.Common;
using AdaPanel.Core.Interfaces;
using AdaPanel.Infrastructure.Files;
using AdaPanel.Infrastructure.Support;
using Microsoft.Extensions.Logging;

namespace AdaPanel.Infrastructure.Security;

/// <summary>
/// Customer kullanıcı → site atamaları ve kaynak limitleri. DB migration'a gerek
/// kalmaması için JSON dosyasında tutulur (config/customer-scopes.json).
/// </summary>
public sealed class CustomerScopeService(
    JsonFileStore fileStore,
    IServicePlanService servicePlans,
    IResellerQuotaService resellerQuotas,
    IIisSiteService iisSiteService,
    Microsoft.Extensions.Logging.ILogger<CustomerScopeService>? logger = null) : ICustomerScopeService
{
    private const string StatePath = "config/customer-scopes.json";

    public async Task<IReadOnlyCollection<string>> GetAssignedSitesAsync(Guid userId, CancellationToken cancellationToken = default)
    {
        var state = await LoadAsync(cancellationToken);
        return ResolveEffective(state, userId)?.Sites ?? [];
    }

    public async Task<CustomerScope> GetScopeAsync(Guid userId, CancellationToken cancellationToken = default)
    {
        var state = await LoadAsync(cancellationToken);
        var entry = ResolveEffective(state, userId);

        // BAYİ TAVANI. Bayinin kapsam kaydı olmayabilir (UserManagementService müşteri olmayan
        // kullanıcının kaydını siler) — bu yüzden tavan, kayıt yokken bile okunur. Tavan yalnız
        // bayiye atanabilir (IResellerQuotaService rolü doğrular), dolayısıyla müşteri limitlerini
        // sessizce ezmesi mümkün değildir.
        //
        // Buraya konmasının sebebi: "bu kullanıcının site/disk limiti nedir" sorusunun panelde TEK
        // adresi burasıdır. Örneğin SitesController.EnsureSiteQuotaAsync bu yanıta bakar; tavan
        // burada çözülmeseydi bayi kotası her çağrı yerine ayrı ayrı eklenmek zorunda kalır ve
        // eklenmediği yerde sessizce sınırsız kalırdı.
        var bayiTavani = await resellerQuotas.GetQuotaAsync(userId, cancellationToken);

        if (entry is null)
        {
            return bayiTavani is null
                ? new CustomerScope([], 0, 0, 0, 0, 0)
                : new CustomerScope([], bayiTavani.MaxSites, bayiTavani.MaxDiskMb, 0, 0, 0);
        }

        // LİMİTLER PLANDAN ÇÖZÜLÜR. Kayıttaki değerler yalnız plana bağlı OLMAYAN abonelikler
        // (özel limit) içindir. Bu sıralama sayesinde bir planı düzenlemek, ona bağlı bütün
        // müşterileri anında etkiler — plan bir kopya değil bağdır.
        ServicePlanDto? plan = null;
        if (!string.IsNullOrWhiteSpace(entry.PlanId))
        {
            plan = await servicePlans.GetPlanAsync(entry.PlanId!, cancellationToken);
            // Plan SİLİNMİŞSE kayıttaki son değerlerle devam edilir: limitleri birden sıfırlamak
            // (yani "sınırsız" yapmak) sessiz bir kota kaybı olurdu.
        }

        return new CustomerScope(
            entry.Sites,
            bayiTavani?.MaxSites ?? plan?.MaxSites ?? entry.MaxSites,
            bayiTavani?.MaxDiskMb ?? plan?.MaxDiskMb ?? entry.MaxDiskMb,
            plan?.MaxDatabases ?? entry.MaxDatabases,
            plan?.MaxMailboxes ?? entry.MaxMailboxes,
            plan?.MaxScheduledTasks ?? entry.MaxScheduledTasks,
            plan?.MaxFtpUsers ?? entry.MaxFtpUsers,
            plan?.MaxTrafficGbPerMonth ?? entry.MaxTrafficGbPerMonth,
            entry.PlanId ?? string.Empty,
            plan?.Name ?? string.Empty,
            entry.ExpiresAtUtc,
            entry.SuspendedAtUtc,
            entry.SuspendReason ?? string.Empty);
    }

    // Alt-kullanıcı (ParentUserId set) parent'ın kaydını miras alır. TEK sıçrama: parent'ın kendisi
    // alt-kullanıcı OLAMAZ (oluşturmada engellenir) → döngü/sonsuz zincir yok.
    private static ScopeEntry? ResolveEffective(Dictionary<string, ScopeEntry> state, Guid userId)
    {
        if (!state.TryGetValue(userId.ToString("N"), out var entry))
        {
            return null;
        }

        if (!string.IsNullOrEmpty(entry.ParentUserId) && state.TryGetValue(entry.ParentUserId, out var parent))
        {
            return parent;
        }

        return entry;
    }

    /// <summary>
    /// Sitelerin ve iki temel kotanın yazıldığı yol.
    /// </summary>
    /// <remarks>
    /// <para>
    /// <b>ÖLÇÜLEN AÇIK — bu metot ABONELİĞİ SİLİYORDU.</b> Eski hâli, korunacak alanları TEK TEK
    /// sayıp <c>new ScopeEntry { … }</c> ile SIFIRDAN bir kayıt kuruyordu. Listede olmayan her alan
    /// sessizce varsayılana düşüyordu: <see cref="ScopeEntry.PlanId"/>,
    /// <see cref="ScopeEntry.ExpiresAtUtc"/>, <see cref="ScopeEntry.SuspendedAtUtc"/>,
    /// <see cref="ScopeEntry.SuspendReason"/>, <see cref="ScopeEntry.MaxFtpUsers"/>,
    /// <see cref="ScopeEntry.MaxTrafficGbPerMonth"/>.
    /// </para>
    /// <para>
    /// Bu, panelin "yapamadığı şeye başardım demesi" sınıfının en pahalı hâliydi çünkü YÖN TERSİYDİ:
    /// panel askıyı UYGULADIĞINI söylemiş ve kaydı da yazmıştı, sonra ALAKASIZ bir çağrı
    /// (müşteri/bayi bir site oluşturuyor → <c>SitesController.AssignSiteToActorAsync</c>; yönetici
    /// müşterinin posta kutusu sayısını düzenliyor → <c>UserManagementService.ApplyScopeAsync</c>)
    /// askıyı SESSİZCE KALDIRIYORDU. Ekranda "askıda" yazan bir abonelik, bir sonraki site
    /// oluşturmadan sonra etkin oluyordu ve bunu söyleyen hiçbir kayıt yoktu — silinen kota
    /// (<c>MaxTrafficGbPerMonth = 0</c>) arayüzde "sınırsız" ile AYNI görünüyor.
    /// </para>
    /// <para>
    /// <b>Düzeltme, alan listesini uzatmak DEĞİLDİR</b> — o liste bir sonraki alan eklendiğinde
    /// yine eksik kalırdı; bu hatanın kök nedeni "koru" listesinin varlığıdır. Kayıt artık YERİNDE
    /// güncelleniyor (<see cref="SetExtraLimitsAsync"/>, <see cref="SetOwnerAsync"/> ve
    /// <see cref="SetParentSubscriptionAsync"/> zaten öyle yapıyordu); bu metodun yazdığı alanların
    /// DIŞINDAKİ her şey tanım gereği korunur.
    /// </para>
    /// </remarks>
    public async Task SetScopeAsync(Guid userId, IEnumerable<string> siteNames, int maxSites, int maxDiskMb, CancellationToken cancellationToken = default)
    {
        var normalized = siteNames
            .Select(site => site?.Trim() ?? string.Empty)
            .Where(site => site.Length > 0)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();

        // Atomik oku-değiştir-yaz (eşzamanlı scope değişikliklerinde kayıp güncelleme olmasın).
        await fileStore.UpdateAsync(StatePath, NewState(), existing =>
        {
            var state = Wrap(existing);
            var key = userId.ToString("N");
            if (!state.TryGetValue(key, out var entry))
            {
                entry = new ScopeEntry();
            }

            // YALNIZ bu metodun sahip olduğu alanlar yazılır; gerisi nesnede olduğu gibi kalır.
            entry.Sites = normalized;
            entry.MaxSites = Math.Max(0, maxSites);
            entry.MaxDiskMb = Math.Max(0, maxDiskMb);

            if (IsEmpty(entry))
            {
                state.Remove(key);
            }
            else
            {
                state[key] = entry;
            }

            return state;
        }, cancellationToken);
    }

    /// <summary>
    /// Kayıt tamamen boş mu — yani silinmesi HİÇBİR bilgi kaybettirmez mi?
    /// </summary>
    /// <remarks>
    /// <para>
    /// TEK KAYNAK. Bu soru dört ayrı yerde elle yazılmıştı ve hiçbiri abonelik alanlarına
    /// bakmıyordu: askıya alınmış ama sitesi olmayan bir müşterinin kaydı, sırf "sites boş ve
    /// kotalar sıfır" diye SİLİNEBİLİYORDU — silinen kayıt <c>IsSuspended</c> için de
    /// yok demektir, yani askı yine sessizce kalkardı.
    /// </para>
    /// <para>
    /// Koşul bilerek GENİŞTİR (daha az silme): fazladan kalan boş bir kayıt zararsızdır,
    /// yanlışlıkla silinen bir askı/plan bağı değildir.
    /// </para>
    /// </remarks>
    private static bool IsEmpty(ScopeEntry entry) =>
        entry.Sites.Count == 0
        && entry.MaxSites <= 0
        && entry.MaxDiskMb <= 0
        && entry.MaxDatabases <= 0
        && entry.MaxMailboxes <= 0
        && entry.MaxScheduledTasks <= 0
        && entry.MaxFtpUsers <= 0
        && entry.MaxTrafficGbPerMonth <= 0
        && string.IsNullOrEmpty(entry.OwnerId)
        && string.IsNullOrEmpty(entry.ParentUserId)
        && string.IsNullOrEmpty(entry.PlanId)
        && entry.ExpiresAtUtc is null
        && entry.SuspendedAtUtc is null
        && string.IsNullOrEmpty(entry.SuspendReason)
        && string.IsNullOrEmpty(entry.InactiveSource)
        && entry.SubUserSections is null;

    public async Task SetExtraLimitsAsync(Guid userId, int maxDatabases, int maxMailboxes, int maxScheduledTasks, CancellationToken cancellationToken = default)
    {
        await fileStore.UpdateAsync(StatePath, NewState(), existing =>
        {
            var state = Wrap(existing);
            var key = userId.ToString("N");
            if (!state.TryGetValue(key, out var entry))
            {
                entry = new ScopeEntry();
                state[key] = entry;
            }

            entry.MaxDatabases = Math.Max(0, maxDatabases);
            entry.MaxMailboxes = Math.Max(0, maxMailboxes);
            entry.MaxScheduledTasks = Math.Max(0, maxScheduledTasks);

            if (IsEmpty(entry))
            {
                state.Remove(key);
            }

            return state;
        }, cancellationToken);
    }

    public async Task RemoveUserAsync(Guid userId, CancellationToken cancellationToken = default)
    {
        await fileStore.UpdateAsync(StatePath, NewState(), existing =>
        {
            var state = Wrap(existing);
            state.Remove(userId.ToString("N"));
            return state;
        }, cancellationToken);
    }

    public async Task RemoveSiteFromAllScopesAsync(string siteName, CancellationToken cancellationToken = default)
    {
        var name = (siteName ?? string.Empty).Trim();
        if (name.Length == 0)
        {
            return;
        }

        await fileStore.UpdateAsync(StatePath, NewState(), existing =>
        {
            var state = Wrap(existing);
            foreach (var entry in state.Values)
            {
                entry.Sites.RemoveAll(site => string.Equals(site, name, StringComparison.OrdinalIgnoreCase));
            }

            return state;
        }, cancellationToken);
    }

    private static string ToAscii(string host) => DomainNames.ToAscii(host);

    /// <summary>Alanı hem punycode hem Unicode biçimiyle ekler (ortak dönüşüm: <see cref="DomainNames.BothForms"/>).</summary>
    private static void AddBothForms(ISet<string> domains, string host)
    {
        domains.Add(host);
        foreach (var form in DomainNames.BothForms(host)) domains.Add(form);
    }

    public async Task<IReadOnlyCollection<string>> GetAllowedMailDomainsAsync(Guid userId, CancellationToken cancellationToken = default)
    {
        var assigned = await GetAssignedSitesAsync(userId, cancellationToken);
        var domains = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var siteName in assigned)
        {
            // SİTE ADI da bir mail domaini sayılır — ve bu BİLİNÇLİ bir karar, denetimde tartışıldı.
            //
            // Denetimin haklı itirazı şuydu: atanan site adı doğrudan izinli mail domaini oluyordu ve
            // site adı hiçbir yerde sahiplik açısından doğrulanmıyordu. Yani "kurban.com" adlı bir
            // site açan kiracı, kurbanın posta kutularını devralıyordu.
            //
            // KÖK NEDEN ADIN KULLANILMASI DEĞİL, DOĞRULANMAMASIYDI. Artık site adı, tıpkı bağlama
            // host adı gibi, oluşturma anında CustomerAccess.EnsureDomainClaimAsync'ten geçiyor
            // (SitesController.CreateSiteAsync) — yani ikisi de aynı ağırlıkta ve aynı kuralla
            // doğrulanmış iddialar.
            //
            // Satırı kaldırmak ise MEŞRU kullanıcıları kırardı: host adı verilmeden (IP tabanlı)
            // kurulmuş bir sitenin bağlamasında host adı BOŞTUR; o abonelikte site adı, mail
            // sahipliğinin tek kaynağıdır. Kaldırsaydık o müşteriler kendi posta kutularına
            // erişimini kaybederdi.
            //
            // Ayrıca EnsureDomainClaimAsync de BAŞKA sitelerin ADINI bir sahiplik kaynağı sayıyor;
            // buradan çıkarmak, kontrol ile koruduğu şeyi farklı kurallara bağlamak olurdu — bu
            // dosyada ve DomainClaimTests'te tam olarak bundan kaçınılıyor.
            // SİTE ADI ARTIK YALNIZ GERÇEK ALAN ADI KAYDINA UYUYORSA sayılır (madde 32): IIS adı "web-adapanel.host",
            // bağlaması "adapanel.host" ise posta alanı "adapanel.host"tur; "web-adapanel.host" değil. Kural
            // SiteDomainSelection.WebDomain ile aynıdır (ikinci bir kural yok): ad, bağlamasız (IP tabanlı) sitede ya da
            // bağlamalardan biriyle (tam/www.) örtüşüyorsa alan adıdır. Bağlamalar OKUNAMADIYSA ad korunur: "ölçülemedi"
            // "alan adı değil" demek değildir, müşteri erişimini kaybetmesin.
            var name = ToAscii(siteName.Trim().TrimEnd('.').ToLowerInvariant());
            var measured = false;
            var realHosts = new HashSet<string>(StringComparer.Ordinal);
            try
            {
                var site = await iisSiteService.GetSiteAsync(siteName, cancellationToken);
                measured = true;
                foreach (var binding in site.Bindings)
                {
                    var host = (binding.HostName ?? string.Empty).Trim().ToLowerInvariant();
                    if (host.Length == 0)
                    {
                        continue;
                    }

                    AddBothForms(domains, host);
                    var ascii = ToAscii(host.TrimEnd('.'));
                    if (SiteDomainSelection.IsRealDomain(ascii)) realHosts.Add(ascii);
                    if (host.StartsWith("www.", StringComparison.Ordinal))
                    {
                        AddBothForms(domains, host[4..]);
                    }
                }
            }
            catch
            {
                // Site IIS'te bulunamadıysa yalnızca adıyla devam edilir.
            }

            // Ad korunur: bağlamasız/okunamayan site, adı bağlamayla (tam/www.) örtüşen site VE bağlamalarının TAMAMI adın
            // alt alanı olan site (alan.com adlı site yalnız mail.alan.com/blog.alan.com'a bağlı: o alanda posta kutusu olan
            // müşteri erişimini yitirmesin; ad zaten oluşturmada EnsureDomainClaim'den geçti, başka kiracı iddiası yoktur).
            if (!measured || realHosts.Count == 0 || realHosts.Contains(name) || realHosts.Contains("www." + name)
                || realHosts.All(host => host.EndsWith("." + name, StringComparison.Ordinal)))
            {
                AddBothForms(domains, siteName.ToLowerInvariant());
            }
        }

        return domains;
    }

    /// <summary>Öge (dosya + klasör) bütçesi — bir aboneliğin BÜTÜN siteleri için TOPLAM.</summary>
    /// <remarks>
    /// <para>
    /// <b>Neden dosya yöneticisininkinden FARKLI olmak zorunda (ÇAĞRI SIKLIĞI ÖLÇÜLDÜ, koddan):</b>
    /// <c>GetDiskUsageMbAsync</c> seyrek çağrılan bir rapor DEĞİL, sıcak yolda bir yan hesaptır.
    /// Çağıranlar:
    /// <list type="bullet">
    /// <item><c>FilesController.UploadAsync</c> — <b>HER dosya yüklemesinde</b>, kota tanımlıysa;
    /// yani kiracının kendi isteğiyle, istediği sıklıkta tetiklenir ve yükleme bu hesap bitmeden
    /// başlamaz.</item>
    /// <item><c>UserManagementService.GetUsersAsync</c> — kullanıcı listesindeki <b>HER Customer
    /// satırı için ayrı ayrı</b>; tek bir sayfa açılışında N kez.</item>
    /// <item><c>UserManagementService</c> güncelleme ve kilit açma yollarında birer kez.</item>
    /// <item><c>SubscriptionEnforcementService.GetUsageAsync</c> — abonelik ve fatura ekranları.</item>
    /// </list>
    /// Dosya yöneticisinin bütçesi (200.000 öge / 15 s) TEK bir klasör için, kullanıcının AÇIKÇA
    /// sorduğu ve cevabını beklediği tek bir soruya aittir. Buradaki hesap ise başka bir işlemin
    /// içinde, aboneliğin bütün siteleri üzerinde ve satır satır tekrarlanarak çalışır. Bu yüzden:
    /// </para>
    /// <para>
    /// (1) Bütçe SİTE BAŞINA DEĞİL, ABONELİK BAŞINA verilir — tek <see cref="SafeDirectoryWalkBudget"/>
    /// nesnesi bütün sitelerde paylaşılır. Site başına verilseydi tavan site sayısıyla ÇARPILIR,
    /// yani 20 siteli abonelik 20 kat daha uzun bir isteğe hak kazanır ve bütçe fiilen kalkardı.
    /// Öge sayısı dosya yöneticisiyle aynı (200.000) ama kapsamı daha dar olduğu için sonuç KATI
    /// bir şekilde daha sıkıdır.
    /// </para>
    /// <para>
    /// (2) Süre tavanı 15 s değil 5 s. Gerekçe ölçülen çağrı sıklığından çıkar: 20 müşterili bir
    /// kullanıcı listesi, site başına değil abonelik başına 15 s tavanla bile 300 s'lik bir isteğe
    /// izin verirdi — tarayıcı da araya giren vekil sunucu da o bağlantıyı çoktan düşürmüş olurdu.
    /// 5 s, tek aboneliği sınırlar. (Listedeki N kat çoğalma AYRI bir sorundur ve bu turda
    /// kapatılmadı; raporlandı.)
    /// </para>
    /// </remarks>
    private const int KotaOgeButcesi = 200_000;

    /// <inheritdoc cref="KotaOgeButcesi" />
    private const int KotaSureButcesiMs = 5_000;

    /// <inheritdoc />
    public Task<DiskUsage> GetDiskUsageMbAsync(Guid userId, CancellationToken cancellationToken = default)
        => GetDiskUsageMbAsync(userId, KotaOgeButcesi, KotaSureButcesiMs, cancellationToken);

    /// <summary>Yukarıdakinin BÜTÇESİ DIŞARIDAN verilen hâli — tek uygulama budur.</summary>
    /// <remarks>
    /// Bütçe korumasının GERÇEKTEN çalıştığı ancak bütçe doldurularak kanıtlanabilir; üretim
    /// değerleriyle bu, testte 200.000 dosya yaratmak demekti. Aynı gerekçe ve aynı kalıp
    /// <c>FileService.CalculateSizeAsync</c>'te de var. Aşırı yükleme <c>internal</c>'dır: dışarıya
    /// bütçesi kaldırılabilir bir uç AÇMAZ.
    /// </remarks>
    internal async Task<DiskUsage> GetDiskUsageMbAsync(
        Guid userId,
        int ogeButcesi,
        int sureButcesiMs,
        CancellationToken cancellationToken)
    {
        var assigned = await GetAssignedSitesAsync(userId, cancellationToken);
        long totalBytes = 0;

        // TEK BÜTÇE, BÜTÜN SİTELER: gerekçe KotaOgeButcesi'nde yazılı.
        var butce = new SafeDirectoryWalkBudget(ogeButcesi, sureButcesiMs);

        // Sitesi olmayan aboneliğin kullanımı gerçekten sıfırdır — bu ÖLÇÜLMÜŞ bir sıfırdır.
        // (Trafik kotasındaki "siteler.Count == 0" dalıyla aynı gerekçe.)
        var olculdu = true;
        var kesilmeSebebi = string.Empty;

        foreach (var siteName in assigned)
        {
            string root;
            try
            {
                var site = await iisSiteService.GetSiteAsync(siteName, cancellationToken);
                root = string.IsNullOrWhiteSpace(site.ApplicationRootPath) ? site.PhysicalPath : site.ApplicationRootPath;
            }
            catch (OperationCanceledException)
            {
                // İPTAL YUTULMAZ. Eski kod TEK bir `catch { }` ile hem IIS hatasını hem de iptali
                // yakalıyordu; ortak yürüyüş iptali istisnayla bildirdiği için o hâliyle bırakmak,
                // isteği iptal edilmiş bir hesabın KALAN SİTELERİ gezmeye devam etmesi olurdu —
                // yani iptalin hiç işlemediği bir yol. Kapsam bilerek daraltıldı.
                throw;
            }
            catch
            {
                // Erişilemeyen site ATLANIR ama "0 BAYT" SAYILMAZ. Atlamanın gerekçesi eskisiyle
                // aynı (tek bozuk site, aboneliğin geri kalanının hesabını düşürmemeli); değişen
                // şey, atlananın artık SESSİZ olmaması: sitesi okunamayan bir aboneliğin toplamı
                // eksiktir ve bunu "ölçtüm" diye döndürmek, trafik kotasının ölçülemeyen siteyi
                // sıfır saymasıyla aynı hata olurdu (bkz. TrafikOlcAsync). Sebep anahtarı YOK:
                // bu durumun çevrilmiş bir anahtarı yok ve olmayan bir anahtar uydurmak,
                // kullanıcının ekranda ham anahtar görmesi demekti (MessageKeyCoverageTests).
                olculdu = false;
                continue;
            }

            var sonuc = SafeDirectoryWalk.Yuru(root, butce, cancellationToken);
            totalBytes += sonuc.TotalBytes;

            if (sonuc.Truncated)
            {
                olculdu = false;
                kesilmeSebebi = SebepSec(kesilmeSebebi, sonuc.TruncatedReasonKey);
            }
        }

        // KESİLMİŞ (Truncated) HESAP KOTADA NE DEMEK — KARAR: sonuç bir ALT SINIR olarak KULLANILIR,
        // işlem BLOKE EDİLMEZ; ama ARTIK bu bir bilgi kaybı değil, çağıranın GÖREBİLDİĞİ bir karar.
        //
        // İki seçeneğin bedeli tartıldı:
        //
        // (a) BLOKE ET (kesilme = "ölçemedim" = kotayı aşmış say). Güvenlik tarafı çekici: kiracı
        //     ağacını yeterince şişirerek bütçeyi doldurabilir ve o noktadan sonraki baytları
        //     saydırmaz. AMA kesilmenin ÜÇ sebebi var ve ikisi kiracının elinde DEĞİL: süre bütçesi
        //     (yavaş/ağ diski) ve erişim reddi (ACL). Yani bloke etmek, sunucunun yavaşlığı
        //     yüzünden meşru müşterinin HİÇBİR dosya yükleyememesi demekti — üstelik yaptırım
        //     noktası yükleme olduğu için müşterinin çalışması tümden durur. Öge bütçesi de
        //     patolojik değil: eklentileriyle şişmiş bir site + node_modules/vendor ağaçları
        //     200.000 ögeye gerçekten ulaşır. Bu, kesin ve sık bir kilitlenme maliyetidir.
        //
        // (b) ALT SINIR OLARAK KULLAN (seçilen). Kotanın ASIL işi — "bu abonelik sınırı geçti mi" —
        //     ölçülebilen kısımda ÇALIŞMAYA DEVAM EDER: kesilmiş toplam bile sınırı aşıyorsa
        //     yükleme reddedilir. Kaybedilen tek şey, bütçeyi BİLEREK doldurup kalan baytlarını
        //     gizleyen kiracıya karşı kesinliktir.
        //
        // ESKİDEN BURADA YAZILI OLAN AÇIK KAPANDI: dönüş tipi artık "ölçüldü mü" bilgisini TAŞIYOR.
        // Yani (b) hâlâ seçili ama sonuçları artık sessiz değil — zorlama yolu belirsizliği bilerek
        // ve YAZILI gerekçesiyle yutuyor (FileQuotaGuard.EnsureRoom), gösterim yolları ise sayının eksik
        // olabileceğini KULLANICIYA SÖYLÜYOR (UserSummaryDto/SubscriptionUsageDto.DiskMeasured).
        // Ölçek tabanı PanelUnits'ten: burada `1024 * 1024` yazmak, tabanı panelde BEŞİNCİ kez
        // elle tekrarlamaktı ve birini 1000'e çeviren düzenleme hiçbir yerde kırmızı yakmazdı.
        return new DiskUsage(PanelUnits.BytesToMebibytes(totalBytes), olculdu, kesilmeSebebi)
        { UsageBytes = totalBytes };
    }

    /// <summary>Birden çok sitenin kesilme sebebinden RAPOR EDİLECEK olanı seçer.</summary>
    /// <remarks>
    /// Öncelik, ortak yürüyüşün KENDİ kuralıyla birebir aynıdır (<c>SafeDirectoryWalk.Kirp</c>):
    /// hesabı DURDURAN sebep (öge/süre bütçesi), yalnızca bir klasörün atlandığını söyleyen erişim
    /// reddinin ÖNÜNE geçer — bütçe dolduğunda ağacın büyük kısmına hiç bakılmamıştır ve orada
    /// "bir klasör okunamadı" demek yanıltıcı olurdu. İkinci bir öncelik kuralı yazmak, aynı
    /// kesilmenin site sırasına göre farklı sebep göstermesi demekti.
    /// </remarks>
    /// <remarks>
    /// <para>
    /// <b><c>internal</c> — SEBEBİ:</b> bu kural bir SAF FONKSİYONDUR ve doğrudan ölçülebilir.
    /// Önceki turda "davranışsal test edilemedi, gerçek ACL manipülasyonu gerekiyor" diye
    /// bırakılmıştı; o gerekçe yürüyüşün TAMAMI için doğru, kuralın KENDİSİ için değil. İki farklı
    /// sitede aynı anda bütçe dolması + erişim reddi kurmak makineye bağımlı ve kırılgan bir test
    /// üretirdi — oysa öncelik kararı burada, tek satırda yaşıyor.
    /// </para>
    /// </remarks>
    internal static string SebepSec(string mevcut, string yeni)
        => mevcut.Length == 0 || mevcut == SafeDirectoryWalk.SebepErisimReddi ? yeni : mevcut;

    private async Task<Dictionary<string, ScopeEntry>> LoadAsync(CancellationToken cancellationToken)
    {
        var state = await fileStore.ReadAsync<Dictionary<string, ScopeEntry>>(StatePath, [], cancellationToken);
        return Wrap(state);
    }

    // UpdateAsync mutasyonunda kullanılan yardımcılar: boş başlangıç ve ordinal-insensitive sarma
    // (LoadAsync ile aynı davranış; anahtarlar zaten normalize GUID ama tutarlılık için korunur).
    private static Dictionary<string, ScopeEntry> NewState() => new(StringComparer.OrdinalIgnoreCase);

    private static Dictionary<string, ScopeEntry> Wrap(Dictionary<string, ScopeEntry> state) =>
        new(state, StringComparer.OrdinalIgnoreCase);

    private sealed class ScopeEntry
    {
        public List<string> Sites { get; set; } = [];
        public int MaxSites { get; set; }
        public int MaxDiskMb { get; set; }
        public int MaxDatabases { get; set; }
        public int MaxMailboxes { get; set; }
        public int MaxScheduledTasks { get; set; }

        /// <summary>Bu müşteriyi yöneten bayinin kimliği ("N" formatı); admin oluşturduysa null.</summary>
        public string? OwnerId { get; set; }

        /// <summary>Bu kullanıcı bir alt-kullanıcıysa, aboneliğini paylaştığı parent müşterinin kimliği ("N"); değilse null.</summary>
        public string? ParentUserId { get; set; }

        /// <summary>
        /// Alt-kullanıcının erişebildiği panel bölümleri (Plesk "additional user" izinleri).
        /// null = kısıtsız. Yalnız ParentUserId doluyken anlamlıdır.
        /// </summary>
        public List<string>? SubUserSections { get; set; }

        /// <summary>
        /// Bağlı servis planının kimliği; boş ise limitler bu kayıttaki değerlerden okunur.
        /// <para>
        /// Plan bir KOPYA değil BAĞ: doluyken limitler okuma anında plandan çözülür, dolayısıyla
        /// planı değiştirmek bağlı bütün abonelikleri aynı anda etkiler. Önceden plan yalnızca
        /// oluşturma formuna kopyalanıyordu ve sonradan yapılan plan değişikliği hiçbir müşteriye
        /// yansımıyordu.
        /// </para>
        /// </summary>
        public string? PlanId { get; set; }

        /// <summary>Aboneliğin bitiş tarihi; null = süresiz.</summary>
        public DateTime? ExpiresAtUtc { get; set; }

        /// <summary>Askıya alındıysa ne zaman; null = etkin.</summary>
        public DateTime? SuspendedAtUtc { get; set; }

        /// <summary>Askı sebebi (sabit anahtar: "traffic" | "expired" | "manual").</summary>
        public string? SuspendReason { get; set; }

        /// <summary>Kullanıcıyı pasife alan taraf: "reseller" | "admin" (askıdan ayrı; bkz. ICustomerScopeService).</summary>
        public string? InactiveSource { get; set; }

        public int MaxFtpUsers { get; set; }

        public int MaxTrafficGbPerMonth { get; set; }

        /// <summary>Askıda kapatılan kaynakların önceki hali (M2); yok = null.</summary>
        public SubscriptionSuspensionState? Suspension { get; set; }

        /// <summary>Disk tavanı aşımı tespiti (yalnız bildirim); yok = null.</summary>
        public DiskOverageState? DiskOverage { get; set; }

        /// <summary>Trafik ölçülemedi bildirimi (kota tanımlı, günlük okunamadı); yok = null.</summary>
        public TrafficUnmeasuredState? TrafficUnmeasured { get; set; }
    }

    public async Task SetOwnerAsync(Guid userId, Guid? ownerId, CancellationToken cancellationToken = default)
    {
        await fileStore.UpdateAsync(StatePath, NewState(), existing =>
        {
            var state = Wrap(existing);
            var key = userId.ToString("N");
            if (!state.TryGetValue(key, out var entry))
            {
                entry = new ScopeEntry();
                state[key] = entry;
            }

            entry.OwnerId = ownerId?.ToString("N");

            // Sahiplik kaldırıldı ve başka veri yoksa kaydı temizle (yetim kalmasın).
            if (IsEmpty(entry))
            {
                state.Remove(key);
            }

            return state;
        }, cancellationToken);
    }

    public async Task<Guid?> GetOwnerAsync(Guid userId, CancellationToken cancellationToken = default)
    {
        var state = await LoadAsync(cancellationToken);
        return state.TryGetValue(userId.ToString("N"), out var entry) && Guid.TryParse(entry.OwnerId, out var owner)
            ? owner
            : null;
    }

    public async Task SetParentSubscriptionAsync(Guid userId, Guid? parentUserId, CancellationToken cancellationToken = default)
    {
        await fileStore.UpdateAsync(StatePath, NewState(), existing =>
        {
            var state = Wrap(existing);
            var key = userId.ToString("N");
            if (!state.TryGetValue(key, out var entry))
            {
                entry = new ScopeEntry();
                state[key] = entry;
            }

            // Alt-kullanıcının KENDI kaynağı olmaz (parent'ınkini miras alır) → varsa kendi site/limitlerini temizle.
            entry.ParentUserId = parentUserId?.ToString("N");
            if (entry.ParentUserId is not null)
            {
                entry.Sites = [];
                entry.MaxSites = 0;
                entry.MaxDiskMb = 0;
                entry.MaxDatabases = 0;
                entry.MaxMailboxes = 0;
                entry.MaxScheduledTasks = 0;
            }
            else
            {
                // Bağ kaldırıldı → bölüm izinleri anlamını yitirir, sızıntı kalmasın.
                entry.SubUserSections = null;
            }

            if (IsEmpty(entry))
            {
                state.Remove(key);
            }

            return state;
        }, cancellationToken);
    }

    public async Task<Guid?> GetParentSubscriptionAsync(Guid userId, CancellationToken cancellationToken = default)
    {
        var state = await LoadAsync(cancellationToken);
        return state.TryGetValue(userId.ToString("N"), out var entry) && Guid.TryParse(entry.ParentUserId, out var parent)
            ? parent
            : null;
    }

    public async Task<IReadOnlyCollection<Guid>> GetSubUserIdsAsync(Guid parentUserId, CancellationToken cancellationToken = default)
    {
        var state = await LoadAsync(cancellationToken);
        var parent = parentUserId.ToString("N");
        return state
            .Where(pair => string.Equals(pair.Value.ParentUserId, parent, StringComparison.OrdinalIgnoreCase))
            .Select(pair => Guid.TryParse(pair.Key, out var id) ? id : Guid.Empty)
            .Where(id => id != Guid.Empty)
            .ToArray();
    }

    public async Task SetSubUserSectionsAsync(Guid userId, IReadOnlyCollection<string>? sections, CancellationToken cancellationToken = default)
    {
        // Bilinmeyen anahtarlar elenir; TÜM bölümler seçiliyse null (kısıtsız) olarak saklanır
        // (yeni bölüm eklendiğinde "her şeye izinli" kullanıcı otomatik kapsar).
        List<string>? normalized = null;
        if (sections is not null)
        {
            normalized = sections
                .Select(section => (section ?? string.Empty).Trim().ToLowerInvariant())
                .Where(CustomerPanelSections.IsKnown)
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToList();

            if (normalized.Count >= CustomerPanelSections.All.Count)
            {
                normalized = null;
            }
        }

        await fileStore.UpdateAsync(StatePath, NewState(), existing =>
        {
            var state = Wrap(existing);
            var key = userId.ToString("N");
            if (!state.TryGetValue(key, out var entry))
            {
                entry = new ScopeEntry();
                state[key] = entry;
            }

            entry.SubUserSections = normalized;
            return state;
        }, cancellationToken);
    }

    public async Task<IReadOnlyCollection<string>?> GetSubUserSectionsAsync(Guid userId, CancellationToken cancellationToken = default)
    {
        var state = await LoadAsync(cancellationToken);
        return state.TryGetValue(userId.ToString("N"), out var entry) ? entry.SubUserSections : null;
    }

    public async Task<IReadOnlyCollection<Guid>> GetOwnedUserIdsAsync(Guid ownerId, CancellationToken cancellationToken = default)
    {
        var state = await LoadAsync(cancellationToken);
        var owner = ownerId.ToString("N");
        return state
            .Where(pair => string.Equals(pair.Value.OwnerId, owner, StringComparison.OrdinalIgnoreCase))
            .Select(pair => Guid.TryParse(pair.Key, out var id) ? id : Guid.Empty)
            .Where(id => id != Guid.Empty)
            .ToArray();
    }

    public async Task<IReadOnlyCollection<string>> GetResellerSitesAsync(Guid resellerId, CancellationToken cancellationToken = default)
    {
        var sites = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        // Bayinin KENDİ doğrudan oluşturduğu/atanmış siteleri. AssignSiteToActor bayinin kendi kapsamına ekler;
        // bunlar dahil edilmezse bayi kendi açtığı siteyi göremez/yönetemez (EnsureSiteAsync 403).
        foreach (var site in await GetAssignedSitesAsync(resellerId, cancellationToken))
        {
            sites.Add(site);
        }

        // + sahip olduğu TÜM müşterilerin siteleri.
        foreach (var customerId in await GetOwnedUserIdsAsync(resellerId, cancellationToken))
        {
            foreach (var site in await GetAssignedSitesAsync(customerId, cancellationToken))
            {
                sites.Add(site);
            }
        }

        return sites;
    }

    public async Task<IReadOnlyCollection<string>> GetResellerMailDomainsAsync(Guid resellerId, CancellationToken cancellationToken = default)
    {
        var domains = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        // Bayinin kendi sitelerinin mail domainleri.
        foreach (var domain in await GetAllowedMailDomainsAsync(resellerId, cancellationToken))
        {
            domains.Add(domain);
        }

        // + sahip olduğu müşterilerin mail domainleri.
        foreach (var customerId in await GetOwnedUserIdsAsync(resellerId, cancellationToken))
        {
            foreach (var domain in await GetAllowedMailDomainsAsync(customerId, cancellationToken))
            {
                domains.Add(domain);
            }
        }

        return domains;
    }

    public async Task<Guid?> GetSiteOwnerUserIdAsync(string siteName, CancellationToken cancellationToken = default)
    {
        var name = (siteName ?? string.Empty).Trim();
        if (name.Length == 0)
        {
            return null;
        }

        var state = await LoadAsync(cancellationToken);
        var adaylar = state
            .Where(pair => pair.Value.Sites.Any(site => string.Equals(site, name, StringComparison.OrdinalIgnoreCase))
                && Guid.TryParse(pair.Key, out _))
            .ToList();

        if (adaylar.Count == 0)
        {
            return null;
        }

        // SİTE BİRDEN ÇOK KAPSAMDA olabilir: bayi siteyi kendi açıp müşterisine atadığında hem bayinin
        // hem müşterinin kaydında durur. Eskiden sözlükte İLK görülen dönüyordu; sıra dosya sırasıydı,
        // yani kota (disk, FTP, posta) bazen müşteriye bazen bayiye yazılıyordu.
        //
        // Kural: bir aday, listedeki başka bir adayın SAHİBİ (bayisi) ise o aday sahip DEĞİLDİR; site
        // bayi → müşteri hiyerarşisinde en alttaki (müşteri) kayıttadır. Geriye tek aday kalırsa o sahiptir.
        var yapraklar = adaylar
            .Where(aday => !adaylar.Any(diger =>
                !string.Equals(diger.Key, aday.Key, StringComparison.OrdinalIgnoreCase)
                && string.Equals(diger.Value.OwnerId, aday.Key, StringComparison.OrdinalIgnoreCase)))
            .ToList();

        if (yapraklar.Count == 1)
        {
            return Guid.Parse(yapraklar[0].Key);
        }

        // BELİRSİZ (iki ilgisiz müşteri / iki bayinin müşterisi aynı siteyi taşıyor): tahmin EDİLMEZ.
        // Sahipsiz (yönetici sitesi) saymak kota ve yalıtım denetimlerini ATLATIRDI; yanlış kiracıyı
        // seçmek başkasının kotasını harcatırdı. Erişimi KAPATAN taraf seçilir: çağıran hata alır
        // (409, görünür) ve yönetici siteyi tek kapsama indirir.
        logger?.LogWarning(
            "Site sahibi belirsiz ({Site}): site {Count} ilgisiz hesabın kapsamında. Kiracı işlemleri durduruldu; yönetici siteyi tek hesaba atamalı.",
            name, yapraklar.Count);
        throw new AppException("sites.owner_ambiguous", 409, 409, name);
    }

    // --- Abonelik iş modeli ---

    /// <inheritdoc />
    public async Task SetPlanAsync(Guid userId, string? planId, CancellationToken cancellationToken = default)
    {
        var kirpilmis = (planId ?? string.Empty).Trim();

        // Plan ÖNCE okunur: geçerlilik süresini buradan hesaplayacağız ve olmayan bir plana
        // bağlanmak sessizce "limitsiz"e düşmek olurdu.
        ServicePlanDto? plan = null;
        if (kirpilmis.Length > 0)
        {
            plan = await servicePlans.GetPlanAsync(kirpilmis, cancellationToken)
                   ?? throw new AppException("plans.not_found", 404, 404);
        }

        // BAĞI ÇÖZERKEN o an GEÇERLİ olan (plandan gelen) limitler kayda yazılır: kayıttaki değer bağlama
        // anından kalmadır ve plan sonradan değiştiyse eskidir; onu geçerli kılmak toplamı sessizce değiştirirdi
        // (tavan delinir ya da müşteri küçülürdü). Plan silinmişse kayıttaki son değer zaten geçerlidir.
        ServicePlanDto? eskiPlan = null;
        if (plan is null)
        {
            var onceki = ResolveEffective(await LoadAsync(cancellationToken), userId);
            if (!string.IsNullOrWhiteSpace(onceki?.PlanId))
            {
                eskiPlan = await servicePlans.GetPlanAsync(onceki!.PlanId!, cancellationToken);
            }
        }

        await fileStore.UpdateAsync(StatePath, NewState(), existing =>
        {
            var state = Wrap(existing);
            var key = userId.ToString("N");
            if (!state.TryGetValue(key, out var entry))
            {
                entry = new ScopeEntry();
                state[key] = entry;
            }

            if (eskiPlan is not null && string.Equals(entry.PlanId, eskiPlan.Id, StringComparison.OrdinalIgnoreCase))
            {
                KopyalaLimitler(entry, eskiPlan);
            }

            entry.PlanId = plan is null ? null : plan.Id;

            if (plan is not null)
            {
                // Bağ kurulurken kayda da yazıyoruz: plan sonradan SİLİNİRSE limitler sıfırlanıp
                // abonelik sessizce "sınırsız" hâle gelmesin (bkz. GetScopeAsync).
                KopyalaLimitler(entry, plan);

                // Süre YALNIZCA daha önce belirlenmemişse hesaplanır. Aksi hâlde plan her
                // güncellendiğinde müşterinin bitiş tarihi ileri kayar ve süre fiilen işlemezdi.
                if (plan.ValidityDays > 0 && entry.ExpiresAtUtc is null)
                {
                    entry.ExpiresAtUtc = SubscriptionExpiry.AddDaysClamped(SubscriptionExpiry.TodayStoredValue(DateTime.UtcNow), plan.ValidityDays);
                }
            }

            return state;
        }, cancellationToken);
    }

    private static void KopyalaLimitler(ScopeEntry entry, ServicePlanDto plan)
    {
        entry.MaxSites = plan.MaxSites;
        entry.MaxDiskMb = plan.MaxDiskMb;
        entry.MaxDatabases = plan.MaxDatabases;
        entry.MaxMailboxes = plan.MaxMailboxes;
        entry.MaxScheduledTasks = plan.MaxScheduledTasks;
        entry.MaxFtpUsers = plan.MaxFtpUsers;
        entry.MaxTrafficGbPerMonth = plan.MaxTrafficGbPerMonth;
    }

    /// <inheritdoc />
    public async Task FreezePlanLimitsAsync(string planId, CancellationToken cancellationToken = default)
    {
        var plan = await servicePlans.GetPlanAsync(planId, cancellationToken);
        if (plan is null)
        {
            return;
        }

        await fileStore.UpdateAsync(StatePath, NewState(), existing =>
        {
            var state = Wrap(existing);
            foreach (var entry in state.Values.Where(item => string.Equals(item.PlanId, planId, StringComparison.OrdinalIgnoreCase)))
            {
                KopyalaLimitler(entry, plan);
            }

            return state;
        }, cancellationToken);
    }

    /// <inheritdoc />
    public Task SetExpiryAsync(Guid userId, DateTime? expiresAtUtc, CancellationToken cancellationToken = default)
        => DuzenleAsync(userId, entry => entry.ExpiresAtUtc = expiresAtUtc, cancellationToken);

    /// <inheritdoc />
    public Task SuspendAsync(Guid userId, string reason, CancellationToken cancellationToken = default)
        => DuzenleAsync(userId, entry =>
        {
            // ZATEN ASKIDAYSA tarih GÜNCELLENMEZ: her denetim turunda tazelemek, "ne zamandır
            // askıda" bilgisini yok ederdi.
            if (entry.SuspendedAtUtc is null)
            {
                entry.SuspendedAtUtc = DateTime.UtcNow;
            }

            entry.SuspendReason = string.IsNullOrWhiteSpace(reason) ? "manual" : reason.Trim();
        }, cancellationToken);

    /// <inheritdoc />
    public async Task<string?> GetInactiveSourceAsync(Guid userId, CancellationToken cancellationToken = default)
    {
        var state = await LoadAsync(cancellationToken);
        return state.TryGetValue(userId.ToString("N"), out var entry) ? entry.InactiveSource : null;
    }

    /// <inheritdoc />
    public Task SetInactiveSourceAsync(Guid userId, string? source, CancellationToken cancellationToken = default)
        => DuzenleAsync(userId, entry => entry.InactiveSource = string.IsNullOrWhiteSpace(source) ? null : source.Trim(), cancellationToken);

    /// <inheritdoc />
    public async Task<SubscriptionSuspensionState?> GetSuspensionStateAsync(Guid userId, CancellationToken cancellationToken = default)
    {
        var state = await LoadAsync(cancellationToken);
        return state.TryGetValue(userId.ToString("N"), out var entry) ? entry.Suspension : null;
    }

    /// <inheritdoc />
    public Task SetSuspensionStateAsync(Guid userId, SubscriptionSuspensionState? suspension, CancellationToken cancellationToken = default)
        => DuzenleAsync(userId, entry => entry.Suspension = suspension, cancellationToken);

    /// <inheritdoc />
    public Task SetDiskOverageAsync(Guid userId, DiskOverageState? overage, CancellationToken cancellationToken = default)
        => DuzenleAsync(userId, entry => entry.DiskOverage = overage, cancellationToken);

    /// <inheritdoc />
    public Task SetTrafficUnmeasuredAsync(Guid userId, TrafficUnmeasuredState? state, CancellationToken cancellationToken = default)
        => DuzenleAsync(userId, entry => entry.TrafficUnmeasured = state, cancellationToken);

    /// <inheritdoc />
    public async Task<IReadOnlyCollection<SubscriptionAttentionState>> GetAttentionStatesAsync(CancellationToken cancellationToken = default)
    {
        var state = await LoadAsync(cancellationToken);
        return state
            .Where(item => Guid.TryParseExact(item.Key, "N", out _) &&
                (item.Value.DiskOverage is not null || item.Value.TrafficUnmeasured is not null ||
                 item.Value.Suspension is { PendingClose.Count: > 0 } or { PendingRestore.Count: > 0 } or { Unsupported.Count: > 0 }))
            .Select(item => new SubscriptionAttentionState(
                Guid.ParseExact(item.Key, "N"),
                item.Value.Suspension?.PendingClose.ToArray() ?? [],
                item.Value.Suspension?.PendingRestore.ToArray() ?? [],
                item.Value.Suspension?.Unsupported.ToArray() ?? [],
                item.Value.DiskOverage,
                item.Value.TrafficUnmeasured))
            .ToArray();
    }

    /// <inheritdoc />
    public Task ResumeAsync(Guid userId, CancellationToken cancellationToken = default)
        => DuzenleAsync(userId, entry =>
        {
            entry.SuspendedAtUtc = null;
            entry.SuspendReason = null;
        }, cancellationToken);

    /// <inheritdoc />
    public async Task<IReadOnlyCollection<Guid>> GetSuspendedUserIdsAsync(CancellationToken cancellationToken = default)
    {
        var state = await LoadAsync(cancellationToken);
        return state
            .Where(item => item.Value.SuspendedAtUtc is not null && Guid.TryParseExact(item.Key, "N", out _))
            .Select(item => Guid.ParseExact(item.Key, "N"))
            .ToArray();
    }

    /// <inheritdoc />
    public async Task<IReadOnlyCollection<Guid>> GetSubscriptionUserIdsAsync(CancellationToken cancellationToken = default)
    {
        var state = await LoadAsync(cancellationToken);
        return state
            // Alt-kullanıcının kendi aboneliği yoktur; parent'ınkini miras alır.
            .Where(item => string.IsNullOrEmpty(item.Value.ParentUserId) && Guid.TryParseExact(item.Key, "N", out _))
            .Select(item => Guid.ParseExact(item.Key, "N"))
            .ToArray();
    }

    /// <summary>Tek bir abonelik kaydını atomik olarak düzenler (yol başına kilit).</summary>
    private Task DuzenleAsync(Guid userId, Action<ScopeEntry> duzenle, CancellationToken cancellationToken)
        => fileStore.UpdateAsync(StatePath, NewState(), existing =>
        {
            var state = Wrap(existing);
            var key = userId.ToString("N");
            if (!state.TryGetValue(key, out var entry))
            {
                entry = new ScopeEntry();
                state[key] = entry;
            }

            duzenle(entry);
            return state;
        }, cancellationToken);

}
