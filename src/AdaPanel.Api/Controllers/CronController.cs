using System.Net;
using System.Text.RegularExpressions;
using AdaPanel.Api.Extensions;
using AdaPanel.Api.Security;
using AdaPanel.Core.Common;
using AdaPanel.Core.Dtos.Common;
using AdaPanel.Core.Dtos.Scheduler;
using AdaPanel.Core.Interfaces;
using AdaPanel.Infrastructure.Audit;
using AdaPanel.Infrastructure.Support;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace AdaPanel.Api.Controllers;

[ApiController]
[Authorize(Roles = "Administrator,Reseller,Customer")]
[RequireSubUserSection("tasks")]
[Route("api/v1/cron")]
public sealed class CronController(
    ISchedulerService schedulerService,
    ICustomerScopeService customerScopeService,
    IServerOwnerService serverOwnerService,
    IAuditService auditService) : ControllerBase
{
    private bool IsAdmin => User.IsInRole("Administrator");

    /// <summary>
    /// Bu isteğin kurabileceği görev kimliği: SYSTEM mi, sınırlı mı.
    /// </summary>
    /// <remarks>
    /// <para>
    /// <b>ÖLÇÜLEN AÇIK — DÖRDÜNCÜ YOL.</b> Yönetici dalı görev tipini hiç zorlamıyordu:
    /// <c>taskType="command"</c> ile gelen <c>Command</c>/<c>Arguments</c> doğrudan
    /// <c>New-ScheduledTaskAction</c>'a gidiyor ve görev
    /// <c>-UserId 'SYSTEM' -RunLevel Highest</c> ile kaydediliyordu. Terminal sunucu sahibine
    /// kısıtlandıktan, geri yükleme / mağaza kurulumu / site fiziksel yolu kapatıldıktan sonra
    /// bile sahip OLMAYAN bir panel yöneticisi tek bir cron isteğiyle SYSTEM'de kod
    /// çalıştırabiliyordu — yani diğer üç kapı kâğıt üstünde kalıyordu.
    /// </para>
    /// <para>
    /// <b>Neden yetkiyi daraltmak DEĞİL de kimliği düşürmek:</b> "bu tipleri yalnız sahip
    /// kursun" demek, sahip olmayan yöneticiden yedek/bakım/PHP görevlerini tamamen alırdı.
    /// Panelde SINIRLI KİMLİKLE görev çalıştırma altyapısı ZATEN var ve bu makinede canlı
    /// doğrulanmış (<c>ScriptTaskPlanner.LimitedUserId</c>, <c>LimitedIdentityRunner</c>) —
    /// ikinci bir mekanizma icat edilmedi. Özellik yaşar, yükselme ölür.
    /// </para>
    /// <para>
    /// <b>Taklit (impersonate) oturumu ASLA tam yetki almaz</b> — terminal ucundaki kuralın
    /// aynısı: taklitte kimlik hedefin kimliğidir, sahip taklit edilebilse denetim taklit edenin
    /// değil hedefin kimliğini görürdü.
    /// </para>
    /// <para>
    /// <b>Müşteri/bayi dalı etkilenmez:</b> orada tip zaten <c>url</c>'e zorlanıyor ve <c>url</c>
    /// düşürme kapsamının dışında (sabit program + sabit argümanlar — panelin denetlenen
    /// yürütücüsü, bkz. <c>UrlTaskRunner</c>; keyfi kod değil). Kiracının hiçbir görevi bu
    /// değişiklikle kırılmaz.
    /// </para>
    /// </remarks>
    private async Task<ScheduledTaskPrivilege> ResolvePrivilegeAsync(CancellationToken cancellationToken)
    {
        var taklitEdiliyor = User.FindFirst("impersonator_id") is not null;
        if (taklitEdiliyor)
        {
            return ScheduledTaskPrivilege.Limited;
        }

        return await serverOwnerService.IsServerOwnerAsync(User.GetRequiredUserId(), cancellationToken)
            ? ScheduledTaskPrivilege.Full
            : ScheduledTaskPrivilege.Limited;
    }

    // Müşteri/bayi görevleri abonelik ad alanında yaşar (Plesk aboneliğe bağlar): "u<id>--<ad>".
    // Alt-kullanıcıda kimlik PARENT müşteriye çözülür → parent ve tüm alt-kullanıcılar aynı görev
    // listesini ve kotayı paylaşır; admin hepsini görür.
    private async Task<string> GetOwnerPrefixAsync(CancellationToken cancellationToken) =>
        $"u{await CustomerAccess.GetSubscriptionUserIdAsync(customerScopeService, User, cancellationToken):N}--";

    [HttpGet]
    public async Task<ActionResult<ApiResponse<IReadOnlyCollection<ScheduledTaskDto>>>> GetTasksAsync(CancellationToken cancellationToken)
    {
        var tasks = await schedulerService.GetTasksAsync(cancellationToken);
        if (!IsAdmin)
        {
            var prefix = await GetOwnerPrefixAsync(cancellationToken);
            tasks = tasks
                .Where(task => task.Name.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
                .Select(task =>
                {
                    task.Name = task.Name[prefix.Length..];
                    return task;
                })
                .ToList();
        }

        return Ok(ApiResponse<IReadOnlyCollection<ScheduledTaskDto>>.Ok(tasks));
    }

    [HttpPost]
    public async Task<ActionResult<ApiResponse<ScheduledTaskDto>>> CreateTaskAsync([FromBody] CreateScheduledTaskRequest request, CancellationToken cancellationToken)
    {
        var prefix = IsAdmin ? string.Empty : await GetOwnerPrefixAsync(cancellationToken);
        if (!IsAdmin)
        {
            // Müşteri/bayi yalnızca URL görevi kurabilir (komut/PHP/betik = sunucuda kod çalıştırmak,
            // admin yetkisi). "script" tipi de bilinçli olarak BU sınırın dışında: müşteriye planlı
            // betik açmak, kimlik ne olursa olsun yeni bir saldırı yüzeyidir.
            request.TaskType = "url";
            request.Command = string.Empty;
            request.Arguments = string.Empty;
            request.WorkingDirectory = string.Empty;
            request.PhpVersion = string.Empty;
            request.SiteName = string.Empty;
            request.RunAs = "system";
            await EnsureCustomerUrlAllowedAsync(request.Url);

            // Plan kotası (MaxScheduledTasks; 0 = sınırsız): aynı adla güncelleme kotayı doldurmaz.
            // GetScopeAsync alt-kullanıcıda parent'ın kapsamına çözülür; prefix de parent'a çözüldüğünden
            // kota ABONELİK genelinde tektir (alt-kullanıcı sayısıyla çarpılamaz).
            var scope = await customerScopeService.GetScopeAsync(User.GetRequiredUserId(), cancellationToken);
            if (scope.MaxScheduledTasks > 0)
            {
                var requestedName = prefix + (request.Name ?? string.Empty).Trim();
                var ownedCount = (await schedulerService.GetTasksAsync(cancellationToken))
                    .Count(task => task.Name.StartsWith(prefix, StringComparison.OrdinalIgnoreCase) &&
                                   !string.Equals(task.Name, requestedName, StringComparison.OrdinalIgnoreCase));
                if (ownedCount >= scope.MaxScheduledTasks)
                {
                    throw new AppException("cron.quota_exceeded", 409, 409);
                }
            }

            request.Name = prefix + (request.Name ?? string.Empty).Trim();
        }

        if (request.ReplaceExisting == false)
        {
            // YENİ görev kaydı, aynı adlı mevcut görevi sessizce EZMEZ (başka bir görevin komutu/zamanı kaybolurdu).
            EnsureNameIsFree(await schedulerService.GetTasksAsync(cancellationToken), request.Name);
        }

        var task = await schedulerService.CreateTaskAsync(
            request, await ResolvePrivilegeAsync(cancellationToken), cancellationToken);

        // Zamanlayıcıya YAZILAN ad (abonelik önekiyle) korunur: aşağıda kullanıcıya dönerken önek
        // kırpılıyor, oysa kaydın konusu tam da o önekten ölçülüyor. Kırpılmış adı kullansaydık
        // müşteri görevlerinin hepsi sessizce kiracısız kaydedilirdi.
        var kayitliAd = task.Name;
        if (!IsAdmin && task.Name.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
        {
            task.Name = task.Name[prefix.Length..];
        }

        var target = string.IsNullOrWhiteSpace(request.Url) ? request.Command : request.Url;

        // KİMLİK ARTIK HER TİPTE VE ÖLÇÜLEREK YAZILIR.
        //
        // Eskiden yalnız "script" tipinde ve İSTEKTEN (request.RunAs) türetiliyordu. İkisi de
        // yanlıştı: (1) SYSTEM'de kod çalıştıran asıl tip "command"dı ve kaydında kimlik hiç
        // geçmiyordu; (2) istekteki değer artık görevin gerçek kimliği DEĞİL — sahip olmayan
        // yöneticinin "system" isteği sınırlı kimliğe indiriliyor. İstekten yazsaydık denetim
        // kaydı, panelin yaptığının tersini söylerdi.
        //
        // task, Windows'tan GERİ OKUNAN kayıttır (CreateTaskAsync doğrulayarak döner) — yani
        // buradaki kimlik, zamanlayıcıda gerçekten yazılı olan principal'dir.
        var identity = string.Equals(task.RunAs, "limited", StringComparison.OrdinalIgnoreCase)
            ? "LOCAL SERVICE"
            : "SYSTEM";
        var scriptContext = string.Equals(request.TaskType, "script", StringComparison.OrdinalIgnoreCase)
            ? string.IsNullOrWhiteSpace(request.SiteName)
                ? $" [mode=server, identity={identity}]"
                : $" [mode=site:{request.SiteName}, identity={identity}]"
            : $" [identity={identity}]";
        await WriteAuditAsync("cron.created", kayitliAd, $"Scheduled task '{task.Name}' ({request.TaskType}) -> {target}{scriptContext}");
        return Ok(ApiResponse<ScheduledTaskDto>.Ok(task, "cron.saved"));
    }

    /// <summary>Zamanlayıcının görev kimliği harf kasasından bağımsızdır: "Yedek" ile "yedek" aynı görevdir.</summary>
    internal static void EnsureNameIsFree(IEnumerable<ScheduledTaskDto> existing, string requestedName)
    {
        if (existing.Any(task => string.Equals(task.Name, requestedName, StringComparison.OrdinalIgnoreCase)))
        {
            throw new AppException("cron.task_exists", 409, 409);
        }
    }

    [HttpPost("{name}/run")]
    public async Task<ActionResult<ApiResponse<object>>> RunTaskAsync(string name, CancellationToken cancellationToken)
    {
        var kapsamliAd = await ScopeNameAsync(name, cancellationToken);
        await schedulerService.RunTaskAsync(kapsamliAd, cancellationToken);
        await WriteAuditAsync("cron.run", kapsamliAd, $"Scheduled task '{name}' triggered manually.");
        return Ok(ApiResponse<object>.Ok(new { name }, "cron.run_started"));
    }

    /// <summary>
    /// Tek görevin anlık durumu. "Şimdi çalıştır"dan sonra sayfa bunu kısa aralıklarla okuyup
    /// kullanıcıya "çalışıyor / bitti / şu sonuçla bitti" der.
    /// </summary>
    [HttpGet("{name}/status")]
    public async Task<ActionResult<ApiResponse<ScheduledTaskStatusDto>>> GetTaskStatusAsync(string name, CancellationToken cancellationToken)
    {
        var durum = await schedulerService.GetTaskStatusAsync(await ScopeNameAsync(name, cancellationToken), cancellationToken);
        return Ok(ApiResponse<ScheduledTaskStatusDto>.Ok(durum, "cron.status"));
    }

    /// <summary>
    /// Görevlerin çalışacağı ortam: sunucuda hangi Python kurulu, SYSTEM onu görebiliyor mu.
    /// </summary>
    /// <remarks>
    /// <para>
    /// <b>YALNIZCA YÖNETİCİ — ölçülmüş bir sızıntı kapatıldı.</b> Yanıt sunucudaki yorumlayıcıların
    /// TAM YOLLARINI taşır ve bu yollar makinenin iç yapısını ele verir; canlı panelde ölçülen değer
    /// <c>C:\Users\&lt;yönetici&gt;\AppData\Local\Python\…</c> idi, yani sunucu yöneticisinin Windows
    /// kullanıcı adı bir hosting müşterisine düz metin olarak dönüyordu.
    /// </para>
    /// <para>
    /// <b>Kısıt bir yetenek kaybı DEĞİL:</b> müşteri/bayi zaten yalnız <c>url</c> tipi görev
    /// kurabiliyor (<see cref="CreateTaskAsync"/> diğer alanları zorla temizler), dolayısıyla bu
    /// ölçümle yapabileceği hiçbir şey yok. Panel de bu kutuyu yalnız komut/betik formunda
    /// gösteriyor — yani kapsamlı rol veriyi hiç görmüyordu bile, sadece taşıyordu.
    /// </para>
    /// <para>
    /// Kardeş uç (<see cref="AddPythonToPathAsync"/>) aynı gerekçeyle zaten yöneticiye özeldi;
    /// okuma ucunun açık kalması, aynı bilginin ikinci kapısını açık bırakmaktı.
    /// </para>
    /// </remarks>
    [HttpGet("environment")]
    [Authorize(Roles = "Administrator")]
    public async Task<ActionResult<ApiResponse<TaskEnvironmentDto>>> GetEnvironmentAsync(CancellationToken cancellationToken)
    {
        var ortam = await schedulerService.GetEnvironmentAsync(cancellationToken);
        return Ok(ApiResponse<TaskEnvironmentDto>.Ok(ortam, "cron.environment"));
    }

    /// <summary>
    /// Bulunan Python'u makine PATH'ine ekler.
    /// <para>
    /// YALNIZCA YÖNETİCİ: sunucu genelini etkileyen bir değişikliktir; tek bir sitenin sahibi
    /// bunu yapamamalı.
    /// </para>
    /// </summary>
    /// <remarks>
    /// Kısıt gövdedeki bir <c>if</c> ile değil ÖZNİTELİKLE uygulanıyor — kardeş okuma ucuyla
    /// (<see cref="GetEnvironmentAsync"/>) aynı mekanizma. Gerekçe: iki uç aynı kuralı iki farklı
    /// yolla uyguladığında kuralın makineyle denetlenmesi mümkün olmaz ve biri değişince diğeri
    /// sessizce geride kalır. Öznitelik ayrıca eylem gövdesinden ÖNCE çalışır.
    /// </remarks>
    [HttpPost("environment/python-path")]
    [Authorize(Roles = "Administrator")]
    public async Task<ActionResult<ApiResponse<object>>> AddPythonToPathAsync(CancellationToken cancellationToken)
    {
        var olcum = await schedulerService.AddPythonToMachinePathAsync(cancellationToken);

        // SUNUCU GENELİ: makine PATH'i bütün kiracıların görevlerini etkiler, tek bir aboneliğe
        // ait değil — ve ÖLÇÜLMEDEN "eklendi" yazılamaz. Eski satır EKLENMESİ İSTENEN sayıyı
        // "added" diye yazıyordu.
        var durum = olcum.Applied
            ? $"verified ({olcum.Verified}/{olcum.Expected} folder(s) present in machine PATH)"
            : olcum.Unverified
                ? $"UNVERIFIED ({olcum.Detail})"
                : $"INCOMPLETE ({olcum.Verified}/{olcum.Expected} folder(s) present)";
        await WriteServerAuditAsync("cron.python_path", $"Python machine PATH update: {durum}.");

        var mesaj = olcum.NoticeKey.Length > 0 ? olcum.NoticeKey : "cron.python_path_added";
        return Ok(ApiResponse<object>.Ok(
            new
            {
                added = olcum.Requested,
                verified = olcum.Verified,
                expected = olcum.Expected,
                measured = olcum.Measured,
                applied = olcum.Applied,
                detail = olcum.Detail
            },
            mesaj));
    }

    /// <summary>
    /// Görevin son çalışmasında ürettiği çıktı (stdout + stderr).
    /// </summary>
    [HttpGet("{name}/output")]
    public async Task<ActionResult<ApiResponse<ScheduledTaskOutputDto>>> GetTaskOutputAsync(string name, CancellationToken cancellationToken)
    {
        var cikti = await schedulerService.GetTaskOutputAsync(await ScopeNameAsync(name, cancellationToken), cancellationToken);
        return Ok(ApiResponse<ScheduledTaskOutputDto>.Ok(cikti, "cron.output"));
    }

    /// <summary>
    /// Süren bir çalışmayı durdurur. Görev SİLİNMEZ, devre dışı da bırakılmaz; yalnızca sürmekte
    /// olan tur sonlandırılır ve görev bir sonraki zamanında normal çalışmaya döner.
    /// <para>
    /// Sonuç ölçülür ve olduğu gibi bildirilir: kaç süreç ağacı sonlandırıldı, görev hâlâ çalışıyor
    /// mu. Arayüz "durduruldu" derken bu ölçüme dayanır.
    /// </para>
    /// </summary>
    [HttpPost("{name}/stop")]
    public async Task<ActionResult<ApiResponse<StopScheduledTaskResultDto>>> StopTaskAsync(string name, CancellationToken cancellationToken)
    {
        var kapsamliAd = await ScopeNameAsync(name, cancellationToken);
        var sonuc = await schedulerService.StopTaskAsync(kapsamliAd, cancellationToken);
        await WriteAuditAsync(
            "cron.stopped",
            kapsamliAd,
            // killed= artık DENEME değil ÖLÇÜLEN sayı; hayatta kalanlar ADIYLA yazılır. Eskiden
            // taskkill'in çıkış kodu atılıyor ve deneme sayısı "öldürülen" diye kaydediliyordu.
            $"Scheduled task '{name}' run stopped (killed={sonuc.KilledProcesses}/{sonuc.AttemptedProcesses}, "
            + $"stillRunning={sonuc.StillRunning}"
            + (sonuc.SurvivingProcesses.Count == 0
                ? ")."
                : $", COULD NOT KILL: {string.Join(", ", sonuc.SurvivingProcesses)})."));

        // Görev "Running" görünmese bile öldürülemeyen bir süreç varsa iş SÜRÜYOR olabilir —
        // panelin durdurma sözü tam da bu yüzden ölçüme bağlı.
        var mesaj = sonuc.StillRunning
            ? "cron.stop_incomplete"
            : sonuc.AllKilled ? "cron.stopped" : "cron.stop_processes_survived";

        return Ok(ApiResponse<StopScheduledTaskResultDto>.Ok(sonuc, mesaj));
    }

    [HttpPost("{name}/enable")]
    public async Task<ActionResult<ApiResponse<object>>> EnableTaskAsync(string name, CancellationToken cancellationToken)
    {
        var kapsamliAd = await ScopeNameAsync(name, cancellationToken);
        await schedulerService.SetTaskEnabledAsync(kapsamliAd, true, cancellationToken);
        await WriteAuditAsync("cron.enabled", kapsamliAd, $"Scheduled task '{name}' enabled.");
        return Ok(ApiResponse<object>.Ok(new { name }, "cron.enabled"));
    }

    [HttpPost("{name}/disable")]
    public async Task<ActionResult<ApiResponse<object>>> DisableTaskAsync(string name, CancellationToken cancellationToken)
    {
        var kapsamliAd = await ScopeNameAsync(name, cancellationToken);
        await schedulerService.SetTaskEnabledAsync(kapsamliAd, false, cancellationToken);
        await WriteAuditAsync("cron.disabled", kapsamliAd, $"Scheduled task '{name}' suspended.");
        return Ok(ApiResponse<object>.Ok(new { name }, "cron.disabled"));
    }

    [HttpDelete("{name}")]
    public async Task<ActionResult<ApiResponse<object>>> DeleteTaskAsync(string name, CancellationToken cancellationToken)
    {
        // Ad silmeden ÖNCE çözülür: kaydın konusu bu addan ölçülüyor ve görev silindikten sonra
        // sunucuda ona dair hiçbir kanıt kalmaz.
        var kapsamliAd = await ScopeNameAsync(name, cancellationToken);
        await schedulerService.DeleteTaskAsync(kapsamliAd, cancellationToken);
        await WriteAuditAsync("cron.deleted", kapsamliAd, $"Scheduled task '{name}' deleted.");
        return Ok(ApiResponse<object>.Ok(new { name }, "cron.deleted"));
    }

    private async Task<string> ScopeNameAsync(string name, CancellationToken cancellationToken) =>
        IsAdmin ? name : await GetOwnerPrefixAsync(cancellationToken) + name;

    /// <summary>Abonelik ad alanı öneki: <c>u&lt;32 onaltılık&gt;--</c> (bkz. <see cref="GetOwnerPrefixAsync"/>).</summary>
    private static readonly Regex SahipOneki = new(@"^u(?<id>[0-9a-fA-F]{32})--", RegexOptions.Compiled);

    /// <summary>
    /// Görevin sahibi abonelik — GÖREV ADINDAN ÖLÇÜLÜR, çağıranın kimliğinden türetilmez.
    /// </summary>
    /// <remarks>
    /// <para>
    /// <b>Neden addan:</b> müşteri/bayi görevleri Windows Görev Zamanlayıcı'da abonelik ad alanında
    /// yaşar (<c>u&lt;abonelikId&gt;--&lt;ad&gt;</c>) — yani sahiplik zaten kaynağın KENDİ adında
    /// yazılıdır. Çağıranın kimliğini konu yazmak, YÖNETİCİNİN bir kiracının görevini silmesi
    /// durumunda kaydı yöneticinin aboneliğine (yani hiçbir aboneliğe) bağlardı ve kiracı, kendi
    /// zamanlanmış görevinin silindiğini kendi denetim ekranında HİÇ göremezdi — oysa bu kaydın var
    /// olma sebebi tam olarak o.
    /// </para>
    /// <para>
    /// <b>Önek yoksa konu BOŞ kalır:</b> öneksiz ad, yöneticinin sunucu düzeyindeki kendi görevidir
    /// (komut/betik görevleri yalnız yöneticiye açıktır). Onu çağıran yöneticiye bağlamak,
    /// sunucu geneli bir işi bir "abonelik kaydı" gibi göstermek olurdu.
    /// </para>
    /// </remarks>
    private static Guid? TaskOwner(string? scopedName)
    {
        var eslesme = SahipOneki.Match(scopedName ?? string.Empty);

        return eslesme.Success && Guid.TryParseExact(eslesme.Groups["id"].Value, "N", out var sahip)
            ? sahip
            : null;
    }

    /// <summary>Bir GÖREVE ait kayıt: konusu, görevin ad alanındaki abonelik.</summary>
    private Task WriteAuditAsync(string action, string scopedName, string details) =>
        auditService.AuditAsync(HttpContext, action, "cron", details, TaskOwner(scopedName));

    /// <summary>
    /// SUNUCU GENELİ kayıt — hiçbir aboneliğe ait olmayan zamanlayıcı işlemleri.
    /// </summary>
    /// <remarks>
    /// Ayrı bir metot olması bilinçli: konusu olan ve olmayan kaydı tek sarmalayıcıda toplamak,
    /// "bu kaynak kiracıya ait mi" kararını çağrı yerinden gizler ve unutulduğu an kayıt sessizce
    /// kiracısız kalırdı (aynı ayrım DatabasesController'da da var).
    /// </remarks>
    private Task WriteServerAuditAsync(string action, string details) =>
        auditService.AuditAsync(HttpContext, action, "cron:server", details);

    // Müşteri URL görevi yalnızca dış (genel) adresleri hedefleyebilir: görev SUNUCUNUN ağından
    // çıkar, yani denetimsiz bırakılırsa müşteri panelin ağ konumunu ödünç alır.
    //
    // BU DENETİM TEK BAŞINA YETMEZ ve artık yalnız değil: burada ölçülen şey görev KURULURKEN adın
    // nereye çözüldüğüdür. Görevi eskiden `curl.exe -L` çalıştırıyordu ve curl'de adres engel
    // listesi YOKTUR — ölçüldü: 302 ile gösterilen iç adrese gidip iç gövdeyi yazıyordu. Görev artık
    // UrlTaskRunner ile koşuyor; orada denetim HER bağlantıda (yani her yönlendirme adımında)
    // ÇALIŞMA ANINDA tekrarlanır. Buradaki denetim, kullanıcıya hatayı KAYDET anında anlaşılır bir
    // mesajla vermek için duruyor.
    //
    // ARALIK LİSTESİ ARTIK BURADA DEĞİL (OutboundAddressGuard). Burada kendi kopyası vardı ve ÖLÇÜLDÜ:
    // `http://[::ffff:169.254.169.254]/` (bulut meta verisi), `http://[::ffff:10.0.0.5]/` (iç ağ),
    // `http://[::]/` ve `http://100.100.100.200/` (Alibaba meta verisi) kopyanın ÜÇ kontrolünden de
    // "temiz" dönüyordu. Aynı adreslerin hepsi kümenin (Cluster) listesinde zaten engelliydi — yani
    // açık, korumanın yokluğundan değil İKİ KEZ YAZILMASINDAN doğmuştu.
    //
    // DNS çözülemezse GEÇİLİR ve bu, kümedeki kuraldan bilerek farklıdır: cron isteği anonimdir
    // (belirteç taşımaz) ve geçici bir DNS hatasının meşru bir siteyi kalıcı olarak engellemesi,
    // buradaki riskten daha pahalıdır. Literal-IP yolu her hâlükârda kapalıdır.
    private static async Task EnsureCustomerUrlAllowedAsync(string? url)
    {
        if (!Uri.TryCreate(url?.Trim(), UriKind.Absolute, out var uri) ||
            (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps))
        {
            throw new AppException("cron.invalid_url", 400, 400);
        }

        // GÖVDE ARTIK BURADA DEĞİL (OutboundAddressGuard.FindBlockedHostAsync). Bu yolun tek FARKI
        // "çözülemedi" kararıydı ve o artık bir POLİTİKA parametresi: burada BlockUnresolvedHost
        // false, çünkü cron isteği anonimdir ve geçici bir DNS hatasının meşru bir siteyi kalıcı
        // olarak engellemesi buradaki riskten pahalıdır. Literal-IP yolu her hâlükârda kapalıdır.
        //
        // DnsSafeHost: IPv6 literalinde köşeli parantezleri atar ve punycode'a çevrilmiş adı verir.
        var engellenen = await OutboundAddressGuard.FindBlockedHostAsync(
            uri.DnsSafeHost,
            OutboundAddressGuard.SystemResolver,
            new OutboundTargetPolicy(AllowInternalTargets: false, BlockUnresolvedHost: false),
            CancellationToken.None);

        if (engellenen is not null)
        {
            throw new AppException("cron.url_forbidden", 403, 403);
        }
    }
}
