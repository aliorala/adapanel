using AdaPanel.Core.Common;
using AdaPanel.Core.Dtos.Licensing;
using AdaPanel.Core.Dtos.Sites;
using AdaPanel.Core.Dtos.Users;
using AdaPanel.Core.Entities;
using AdaPanel.Core.Enums;
using AdaPanel.Core.Interfaces;
using AdaPanel.Data.Persistence;
using AdaPanel.Infrastructure.Security;
using AdaPanel.Infrastructure.Subscriptions;
using AdaPanel.Infrastructure.Database;
using AdaPanel.Infrastructure.Support;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace AdaPanel.Infrastructure.Services;

public sealed class UserManagementService(
    AdaPanelDbContext dbContext,
    IPasswordHasher<PanelUser> passwordHasher,
    ICustomerScopeService customerScopeService,
    INotificationService notificationService,
    IPanelPreferencesService preferencesService,
    IPanelSecurityService securityService,
    ILogger<UserManagementService> logger,
    IAuditService auditService,
    IIisSiteService iisSiteService,
    IDatabaseOwnershipService databaseOwnership,
    ISchedulerService schedulerService,
    ISiteCascadeDeletionService siteCascadeDeletion,
    IApiTokenService apiTokenService,
    IServerOwnerService serverOwnerService,
    IResellerQuotaService resellerQuotas,
    ILicenseService? licenseService = null,
    SubscriptionResourceSuspender? resourceSuspender = null,
    IServicePlanService? servicePlans = null,
    ISubscriptionBackupScheduleService? subscriptionBackupSchedules = null) : IUserManagementService
{
    /// <summary>
    /// Kullanıcı satırı + denetim kaydı TEK İŞLEMDE (G4 bakiyesi).
    /// </summary>
    /// <remarks>
    /// Önceden kullanıcı satırı hiçbir yerde AÇIKÇA kaydedilmiyordu: denetim yazıcısının
    /// <c>SaveChanges</c>'i satırı da kalıcı kılıyordu. Yani denetim yazımının sırası/hatası
    /// kullanıcı değişikliğinin kaderini belirliyordu. Şimdi satır açıkça kaydedilir ve denetim
    /// başarısız olursa işlem GERİ ALINIR (rol/IsActive/e-posta değişmez, istek hata döner).
    /// Dışarıda zaten bir işlem varsa (ya da bellek sağlayıcısında) iç içe işlem açılmaz.
    /// </remarks>
    private async Task<Microsoft.EntityFrameworkCore.Storage.IDbContextTransaction?> BeginAtomicAsync(CancellationToken cancellationToken)
    {
        if (dbContext.Database.CurrentTransaction is not null ||
            dbContext.Database.ProviderName?.Contains("InMemory", StringComparison.OrdinalIgnoreCase) == true)
        {
            return null;
        }

        return await dbContext.Database.BeginTransactionAsync(cancellationToken);
    }

    /// <summary>Müşteri OLMAYAN satırların diski: ÖLÇÜLMÜŞ sıfır.</summary>
    /// <remarks>
    /// "Ölçemedim" ile "ölçülecek bir şey yok" AYNI ŞEY DEĞİL. Yöneticinin/bayinin kendi
    /// aboneliği (ve dolayısıyla disk kapsamı) yoktur; bu sıfırı <c>Measured = false</c> ile
    /// işaretlemek, listedeki her yönetici satırına hak edilmemiş bir "bu sayı eksik olabilir"
    /// uyarısı astırır ve uyarıyı GERÇEKTEN eksik olan satırlarda anlamsızlaştırırdı. Aynı ayrım
    /// trafik kotasında da var: sitesi olmayan aboneliğin sıfırı ölçülmüş bir sıfırdır
    /// (<c>SubscriptionEnforcementService.TrafikOlcAsync</c>).
    /// </remarks>
    private static readonly DiskUsage AboneliksizKullanim = new(0, true, string.Empty);

    public async Task<IReadOnlyCollection<UserSummaryDto>> GetUsersAsync(Guid actorUserId, CancellationToken cancellationToken = default)
    {
        var users = await dbContext.Users
            .OrderBy(user => user.UserName)
            .ToListAsync(cancellationToken);

        // Sahip (bayi) adlarını çözmek için TÜM kullanıcılardan ad haritası (filtreden önce).
        var nameById = users.ToDictionary(user => user.Id, user => user.UserName);

        // Bayi (Reseller) yalnızca KENDI sahip olduğu müşterileri + o müşterilerin alt-kullanıcılarını görür
        // (alt-kullanıcının OwnerId'si yoktur; parent bağı üzerinden dahil edilir). Admin herkesi görür.
        var actor = await dbContext.Users.FirstOrDefaultAsync(candidate => candidate.Id == actorUserId, cancellationToken);
        if (actor?.Role == UserRole.Reseller)
        {
            var visible = new HashSet<Guid>(await customerScopeService.GetOwnedUserIdsAsync(actorUserId, cancellationToken));
            foreach (var ownedId in visible.ToArray())
            {
                foreach (var subUserId in await customerScopeService.GetSubUserIdsAsync(ownedId, cancellationToken))
                {
                    visible.Add(subUserId);
                }
            }

            users = users.Where(user => visible.Contains(user.Id)).ToList();
        }

        var summaries = new List<UserSummaryDto>(users.Count);
        foreach (var user in users)
        {
            if (user.Role == UserRole.Customer)
            {
                var scope = await customerScopeService.GetScopeAsync(user.Id, cancellationToken);

                // SATIR BAŞINA ölçüm, SATIR BAŞINA "ölçüldü mü": ağaç yürüyüşünün bütçesi abonelik
                // başınadır, yani bu müşterinin sayısı kesilirken bir sonraki satırınki tam
                // olabilir. Listeye tek bir "eksik olabilir" damgası vurmak, hangi satıra
                // güvenileceğini söylemezdi.
                var diskKullanimi = await customerScopeService.GetDiskUsageMbAsync(user.Id, cancellationToken);
                var ownerId = await customerScopeService.GetOwnerAsync(user.Id, cancellationToken);
                var dbCount = await databaseOwnership.CountForOwnerAsync(user.Id, cancellationToken);
                var parentId = await customerScopeService.GetParentSubscriptionAsync(user.Id, cancellationToken);
                summaries.Add(MapUser(user, scope, diskKullanimi, ownerId, ResolveOwnerName(ownerId, nameById), dbCount,
                    parentId, ResolveOwnerName(parentId, nameById)));
            }
            else
            {
                summaries.Add(MapUser(user, new CustomerScope([], 0, 0, 0, 0, 0), AboneliksizKullanim, null, string.Empty));
            }
        }

        return summaries;
    }

    public async Task<UserSummaryDto> CreateUserAsync(CreateUserRequest request, Guid actorUserId, string? ipAddress, CancellationToken cancellationToken = default)
    {
        // Parola kuralı TEK kaynaktan. İstek nesnesindeki veri açıklaması yalnız MVC yolunda çalışır;
        // bu servis MCP araçlarından ve iç akışlardan da çağrılıyor (bkz. PasswordPolicy).
        PasswordPolicy.Ensure(request.Password);

        var normalizedUserName = request.UserName.Trim();
        var normalizedEmail = request.Email.Trim();
        var normalizedUserNameLookup = normalizedUserName.ToLowerInvariant();
        var normalizedEmailLookup = normalizedEmail.ToLowerInvariant();

        // G37: giriş "kullanıcı adı VEYA e-posta" ile aranır; bir kullanıcı adı başkasının e-postasına
        // (ya da tersi) eşitse o hesabın girişini gölgeleyebilir. İki alan tek ad alanı sayılır.
        if (await dbContext.Users.AnyAsync(user => user.UserName.ToLower() == normalizedUserNameLookup || user.Email.ToLower() == normalizedUserNameLookup, cancellationToken))
        {
            throw new InvalidOperationException("users.duplicate_username");
        }

        if (await dbContext.Users.AnyAsync(user => user.Email.ToLower() == normalizedEmailLookup || user.UserName.ToLower() == normalizedEmailLookup, cancellationToken))
        {
            throw new InvalidOperationException("users.duplicate_email");
        }

        // Bayi (Reseller) yalnızca KENDISINE ait müşteri oluşturabilir: rol Customer'a, sahip
        // bayinin kendisine zorlanır (istek gövdesindeki role/ownerId yok sayılır).
        var actor = await dbContext.Users.FirstOrDefaultAsync(candidate => candidate.Id == actorUserId, cancellationToken);
        var actorIsReseller = actor?.Role == UserRole.Reseller;
        var role = actorIsReseller ? UserRole.Customer : Enum.Parse<UserRole>(request.Role, ignoreCase: true);
        var ownerId = actorIsReseller ? actorUserId : request.OwnerId;

        // Abonelik altı ek kullanıcı (Plesk "additional user"): yalnız Admin, mevcut TOP-LEVEL bir müşteriyi
        // parent seçerek oluşturur. Parent bir müşteri olmalı ve KENDISI alt-kullanıcı OLMAMALI (iç içe yok).
        Guid? parentUserId = null;
        if (!actorIsReseller && role == UserRole.Customer && request.ParentUserId is { } requestedParent)
        {
            var parent = await dbContext.Users.FirstOrDefaultAsync(candidate => candidate.Id == requestedParent, cancellationToken);
            if (parent is null || parent.Role != UserRole.Customer)
            {
                throw new InvalidOperationException("users.invalid_parent");
            }

            if (await customerScopeService.GetParentSubscriptionAsync(requestedParent, cancellationToken) is not null)
            {
                throw new InvalidOperationException("users.parent_is_subuser");
            }

            parentUserId = requestedParent;
        }

        // PLAN BAĞI: plan seçildiyse limitlerin kaynağı plandır. Plan, kullanıcı satırı yazılmadan ÖNCE
        // çözülür (olmayan/başkasının planı burada reddedilir; yarım müşteri kalmaz).
        var requestedPlanId = (request.PlanId ?? string.Empty).Trim();
        ServicePlanDto? plan = null;
        // SABİT SIRA: önce PLAN kilidi, sonra bayi kilidi. Plan bu kilit İÇİNDE okunur: okuma ile müşteri payının
        // yazılması arasında plan büyüyemez (plan güncelleme aynı kilidi alır).
        using var planKilidi = requestedPlanId.Length > 0 && role == UserRole.Customer && parentUserId is null
            ? await ResellerQuotaGuard.EnterPlanAsync(requestedPlanId, cancellationToken)
            : null;
        if (requestedPlanId.Length > 0)
        {
            if (role != UserRole.Customer || parentUserId is not null)
            {
                throw new AppException("users.plan_not_applicable", 400, 400);
            }

            plan = await ResolvePlanAsync(requestedPlanId, actorIsReseller ? actorUserId : null, cancellationToken);
        }

        var maxSites = plan?.MaxSites ?? request.MaxSites;
        var maxDiskMb = plan?.MaxDiskMb ?? request.MaxDiskMb;
        var maxDatabases = plan?.MaxDatabases ?? request.MaxDatabases;
        var maxMailboxes = plan?.MaxMailboxes ?? request.MaxMailboxes;
        var maxScheduledTasks = plan?.MaxScheduledTasks ?? request.MaxScheduledTasks;

        // DENETLE + YAZ TEK KİLİTTE (bayi başına): eşzamanlı iki müşteri oluşturma tavanın son payını
        // birlikte alamaz. Pay, SetOwnerAsync ile görünür olana kadar tutulur.
        // YÖNETİCİ de bayinin müşterisini oluştururken (ownerId = bayi) AYNI kilit ve AYNI tavan denetimine tabidir.
        var tavanBayisi = role == UserRole.Customer && parentUserId is null ? ownerId : null;
        using var tavanKilidi = tavanBayisi is { } kilitBayi
            ? await ResellerQuotaGuard.EnterAsync(kilitBayi, cancellationToken)
            : null;

        if (parentUserId is null)
        {
            await ValidateScopeAsync(role, request.AssignedSites, maxSites,
                actorIsReseller ? actorUserId : null, cancellationToken);
            await EnsureResellerQuotaAsync(actorIsReseller, role, tavanBayisi, Guid.Empty, maxSites, maxDiskMb, cancellationToken);
        }

        // M4: YENİ abonelik (müşteri) lisans kapısından geçer. "Kısıtlı" durumda ya da SKU'nun
        // abonelik sınırı doluysa 402 + license.* anahtarı. Alt-kullanıcı yeni abonelik DEĞİLDİR.
        if (licenseService is not null && role == UserRole.Customer && parentUserId is null)
        {
            var mevcutAbonelik = (await customerScopeService.GetSubscriptionUserIdsAsync(cancellationToken)).Count;
            await licenseService.EnsureCanCreateAsync(LicensedResource.Subscription, mevcutAbonelik, cancellationToken);
        }

        var user = new PanelUser
        {
            UserName = normalizedUserName,
            Email = normalizedEmail,
            Role = role,
            PreferredLanguage = request.PreferredLanguage.Trim(),
            IsActive = true,
            CreatedAtUtc = DateTime.UtcNow,
            UpdatedAtUtc = DateTime.UtcNow
        };

        user.PasswordHash = passwordHasher.HashPassword(user, request.Password);
        dbContext.Users.Add(user);

        await using var atomic = await BeginAtomicAsync(cancellationToken);
        await dbContext.SaveChangesAsync(cancellationToken);
        await auditService.WriteAsync(
            "users.created",
            "users",
            $"User '{user.UserName}' created with role '{user.Role}'.",
            actorUserId,
            ipAddress,
            cancellationToken);

        CustomerScope scope;
        if (parentUserId is { } resolvedParent)
        {
            // Alt-kullanıcı: kendi kaynağı yok; parent'ın aboneliğini (site/kotalar) miras alır.
            await customerScopeService.SetParentSubscriptionAsync(user.Id, resolvedParent, cancellationToken);
            scope = await customerScopeService.GetScopeAsync(user.Id, cancellationToken);
        }
        else
        {
            scope = await ApplyScopeAsync(user, request.AssignedSites, maxSites, maxDiskMb, maxDatabases, maxMailboxes, maxScheduledTasks, cancellationToken);
            if (role == UserRole.Customer)
            {
                await customerScopeService.SetOwnerAsync(user.Id, ownerId, cancellationToken);
            }

            if (plan is not null)
            {
                // Plan BAĞI kurulur: FTP, aylık trafik, geçerlilik süresi kayda yazılır; günlük yedek
                // sınırı ve ileride plana yapılan değişiklikler bağ üzerinden okunur.
                await customerScopeService.SetPlanAsync(user.Id, plan.Id, cancellationToken);
                scope = await customerScopeService.GetScopeAsync(user.Id, cancellationToken);
            }
        }

        if (atomic is not null)
        {
            await atomic.CommitAsync(cancellationToken);
        }

        tavanKilidi?.Dispose();
        planKilidi?.Dispose();

        if (request.SendWelcomeEmail)
        {
            await TrySendWelcomeEmailAsync(user, request.Password, cancellationToken);
        }

        // YENİ MÜŞTERİNİN DİSKİ ÖLÇÜLEREK YAZILIR, "0" DİYE VARSAYILMAZ. Eskiden buraya sabit 0
        // geçiliyordu ve bu, dönüş tipi düz bir sayıyken görülmesi imkânsız bir yalandı: oluşturma
        // isteğinde site ATANABİLİR (bayi mevcut, DOLU bir siteyi yeni müşteriye verir), yani hesap
        // daha doğarken kotasının bir kısmı harcanmış olabilir. Güncelleme ve kilit açma yolları
        // aynı DTO'yu ölçerek dolduruyor; üçünün aynı alanı farklı dürüstlükte doldurması,
        // "kullanıcıyı kaydet" ekranında 0 GB, listeye dönünce 40 GB görmek demekti.
        var diskKullanimi = role == UserRole.Customer
            ? await customerScopeService.GetDiskUsageMbAsync(user.Id, cancellationToken)
            : AboneliksizKullanim;

        return MapUser(user, scope, diskKullanimi, ownerId, await ResolveOwnerNameAsync(ownerId, cancellationToken), 0,
            parentUserId, await ResolveOwnerNameAsync(parentUserId, cancellationToken));
    }

    /// <summary>
    /// Yeni kullanıcıya giriş bilgilerini içeren hoş geldin e-postası gönderir.
    /// SMTP yapılandırılmamışsa veya gönderim başarısızsa kullanıcı oluşturma akışı
    /// bozulmaz; durum yalnızca loglanır.
    /// </summary>
    private async Task TrySendWelcomeEmailAsync(PanelUser user, string password, CancellationToken cancellationToken)
    {
        try
        {
            if (!await notificationService.IsEmailConfiguredAsync(cancellationToken))
            {
                logger.LogInformation("Welcome email skipped for {UserName}: SMTP not configured.", user.UserName);
                return;
            }

            var preferences = await preferencesService.GetAsync(cancellationToken);
            var securePath = await securityService.GetSecureEntryPathAsync(cancellationToken);
            var panelName = string.IsNullOrWhiteSpace(preferences.PanelName) ? "AdaPanel" : preferences.PanelName;
            // Adres kurgusu TEK yerde (PanelAddress): aynı satırlar parola sıfırlama e-postasında da vardı.
            var loginUrl = PanelAddress.BuildEntryUrl(preferences.LinkServerAddress, preferences.LinkPort, securePath);
            var isTurkish = user.PreferredLanguage.StartsWith("tr", StringComparison.OrdinalIgnoreCase);

            var subject = isTurkish
                ? $"{panelName} hesabınız oluşturuldu"
                : $"Your {panelName} account is ready";
            var body = isTurkish
                ? $"""
                  Merhaba {user.UserName},

                  {panelName} kontrol paneli hesabınız oluşturuldu.

                  Kullanıcı adı: {user.UserName}
                  Geçici parola: {password}
                  Panel adresi: {loginUrl}

                  Güvenliğiniz için ilk girişten sonra parolanızı değiştirmeniz önerilir.
                  """
                : $"""
                  Hello {user.UserName},

                  Your {panelName} control panel account has been created.

                  Username: {user.UserName}
                  Temporary password: {password}
                  Panel address: {loginUrl}

                  For your security, please change your password after the first sign-in.
                  """;

            await notificationService.SendEmailToAsync(user.Email, subject, body, cancellationToken);
            logger.LogInformation("Welcome email sent to {Email}.", user.Email);
        }
        catch (Exception exception)
        {
            logger.LogWarning(exception, "Welcome email could not be sent to {Email}.", user.Email);
        }
    }

    public async Task<UserSummaryDto> UpdateUserAsync(Guid userId, UpdateUserRequest request, Guid actorUserId, string? ipAddress, CancellationToken cancellationToken = default)
    {
        using var subscriptionLease = await EnterUserSubscriptionAsync(userId, cancellationToken);
        await ReloadTrackedUserAsync(actorUserId, cancellationToken);
        // Kapsam denetimi TEK kaynaktan (ManagedUserGuard): bayi yalnız KENDI müşterisini güncelleyebilir.
        var erisim = await ManagedUserGuard.EnsureManagedAsync(
            dbContext, customerScopeService, actorUserId, userId, cancellationToken, serverOwnerService);
        var user = erisim.Target;
        var actorIsReseller = erisim.ActorIsReseller;

        var normalizedEmail = request.Email.Trim();
        var normalizedEmailLookup = normalizedEmail.ToLowerInvariant();
        if (!string.Equals(user.Email, normalizedEmail, StringComparison.OrdinalIgnoreCase) &&
            await dbContext.Users.AnyAsync(candidate => (candidate.Email.ToLower() == normalizedEmailLookup || candidate.UserName.ToLower() == normalizedEmailLookup) && candidate.Id != userId, cancellationToken))
        {
            throw new InvalidOperationException("users.duplicate_email");
        }

        // Başka bir yöneticinin e-postasını değiştirmek (ardından "parolamı unuttum") hesabı devralmaktır.
        if (user.Role == UserRole.Administrator && user.Id != actorUserId &&
            !string.Equals(user.Email, normalizedEmail, StringComparison.OrdinalIgnoreCase))
        {
            throw new AppException("users.forbidden", 403, 403);
        }

        var newRole = actorIsReseller ? UserRole.Customer : Enum.Parse<UserRole>(request.Role, ignoreCase: true);

        // M4: baska bir rolden MUSTERIYE donusmek de YENI abonelik acmaktir (lisans kapisi).
        if (licenseService is not null && newRole == UserRole.Customer && user.Role != UserRole.Customer)
        {
            var mevcutAbonelik = (await customerScopeService.GetSubscriptionUserIdsAsync(cancellationToken)).Count;
            await licenseService.EnsureCanCreateAsync(LicensedResource.Subscription, mevcutAbonelik, cancellationToken);
        }
        var ownerId = actorIsReseller ? actorUserId : request.OwnerId;
        var willRemoveActiveAdmin = user.Role == UserRole.Administrator &&
            (newRole != UserRole.Administrator || !request.IsActive);

        if (willRemoveActiveAdmin)
        {
            var otherActiveAdmins = await dbContext.Users.CountAsync(candidate =>
                candidate.Id != userId &&
                candidate.Role == UserRole.Administrator &&
                candidate.IsActive, cancellationToken);

            if (otherActiveAdmins == 0)
            {
                throw new InvalidOperationException("users.last_admin_protected");
            }

            // SUNUCU SAHİBİ PASİFE ALINAMAZ / ROLÜ DÜŞÜRÜLEMEZ.
            //
            // Bu, "son yönetici" korumasının kapatmadığı AYRI bir delik: ikinci bir yönetici,
            // sahibi pasife alarak sahiplik sırasının (en eski etkin yönetici) başına geçebilir ve
            // böylece terminalin SYSTEM kabuğunu ele geçirebilirdi. Sahiplik kaydının diske
            // sabitlenmesi (ServerOwnerService) aynı deliğin diğer ucudur; ikisi birbirinin yerine
            // geçmez, biri kalkarsa diğeri hâlâ tutar.
            //
            // KAPI AÇIK KALIYOR: sahipliği devretmenin yolu sunucudaki config/server-owner.json
            // dosyasıdır — yani panelin HTTP yüzeyinden DEĞİL, makineye erişimi olan kişinin
            // bilinçli bir eylemiyle.
            if (await serverOwnerService.IsServerOwnerAsync(userId, cancellationToken))
            {
                throw new InvalidOperationException("users.server_owner_protected");
            }
        }

        // Validate the requested scope before changing tracked SQL fields or writing a success audit.
        // Additional users inherit their parent's scope; their independent quotas remain ignored.
        var existingParent = newRole == UserRole.Customer
            ? await customerScopeService.GetParentSubscriptionAsync(user.Id, cancellationToken)
            : null;
        // Denetle + yaz tek kilitte (bayi başına); pay SetOwnerAsync/ApplyScopeAsync ile yazılana kadar tutulur.
        // YÖNETİCİ de bayinin müşterisine limit verirken / müşteriyi bayiye devrederken (ownerId = yeni sahip) aynı kilidi alır.
        var tavanBayisi = newRole == UserRole.Customer && existingParent is null ? ownerId : null;
        using var tavanKilidi = tavanBayisi is { } kilitBayi
            ? await ResellerQuotaGuard.EnterAsync(kilitBayi, cancellationToken)
            : null;

        // GÖNDERİLMEYEN limit alanı "0" DEĞİLDİR: mevcut değer korunur (eskiden eksik alan 0 = sınırsız sayılıyordu).
        var mevcutLimitler = user.Role == UserRole.Customer && existingParent is null
            ? await customerScopeService.GetScopeAsync(userId, cancellationToken)
            : null;
        var maxSites = request.MaxSites ?? mevcutLimitler?.MaxSites ?? 0;
        var maxDiskMb = request.MaxDiskMb ?? mevcutLimitler?.MaxDiskMb ?? 0;
        var maxDatabases = request.MaxDatabases ?? mevcutLimitler?.MaxDatabases ?? 0;
        var maxMailboxes = request.MaxMailboxes ?? mevcutLimitler?.MaxMailboxes ?? 0;
        var maxScheduledTasks = request.MaxScheduledTasks ?? mevcutLimitler?.MaxScheduledTasks ?? 0;

        if (existingParent is null)
        {
            // PLANA BAĞLI müşterinin limitlerinin kaynağı plandır. Formdaki değer farklıysa kayıt YAZILMAZ:
            // eskiden değer kayda yazılıyor ama okuma planı öncelediği için hiçbir etkisi olmuyor, ekran
            // yine de "kaydedildi" diyordu.
            if (newRole == UserRole.Customer && user.Role == UserRole.Customer)
            {
                var mevcutKapsam = await customerScopeService.GetScopeAsync(userId, cancellationToken);
                // Yalnız GÖNDERİLEN alanlar karşılaştırılır (gönderilmeyen = değiştirme isteği yok).
                if (mevcutKapsam.IsPlanManaged &&
                    ((request.MaxSites is { } s && s != mevcutKapsam.MaxSites) ||
                     (request.MaxDiskMb is { } d && d != mevcutKapsam.MaxDiskMb) ||
                     (request.MaxDatabases is { } db && db != mevcutKapsam.MaxDatabases) ||
                     (request.MaxMailboxes is { } mb && mb != mevcutKapsam.MaxMailboxes) ||
                     (request.MaxScheduledTasks is { } st && st != mevcutKapsam.MaxScheduledTasks)))
                {
                    throw new AppException("users.limits_plan_managed", 409, 409, mevcutKapsam.PlanName);
                }
            }

            await ValidateScopeAsync(newRole, request.AssignedSites, maxSites,
                actorIsReseller ? actorUserId : null, cancellationToken);
            await EnsureResellerQuotaAsync(actorIsReseller, newRole, tavanBayisi, userId, maxSites, maxDiskMb, cancellationToken);
        }

        // profesyonel paneller gibi abonelik askıya alma: aktiflik değişimini yakala (sonra sitelerini durdur/başlat).
        var wasActive = user.IsActive;

        // Bayi yalnız KENDİ pasife aldığı müşteriyi açabilir (G22 ile aynı kural). Pasifin KAYNAĞI,
        // müşterinin AYRI pasif-kaynak alanında tutulur (askıdan bağımsız). Kaydı olmayan (eski) ya da
        // yöneticinin pasifini bayi açamaz — kapalı tarafta hata.
        var isTopLevelCustomer = user.Role == UserRole.Customer && existingParent is null;
        var trackSuspensionSource = isTopLevelCustomer && wasActive != request.IsActive;
        // Yönetici, zaten pasif olan müşteriyi yeniden "pasif" kaydederse de sahipliği alır.
        var adminClaimsInactive = isTopLevelCustomer && !actorIsReseller && !request.IsActive;
        if (trackSuspensionSource && actorIsReseller && request.IsActive)
        {
            var pasifKaynak = await customerScopeService.GetInactiveSourceAsync(user.Id, cancellationToken);
            if (!string.Equals(pasifKaynak, "reseller", StringComparison.Ordinal))
            {
                throw new AppException("users.forbidden", 403, 403);
            }
        }

        user.Email = normalizedEmail;
        user.PreferredLanguage = request.PreferredLanguage.Trim();
        var previousRole = user.Role;
        user.Role = newRole;
        user.IsActive = request.IsActive;
        user.UpdatedAtUtc = DateTime.UtcNow;

        // G4 BAKİYESİ. Sıra ve atomiklik:
        //  1) Pasif KAYNAĞI (JSON) kullanıcı satırından ÖNCE yazılır. Eskiden satır önce kalıcı oluyor,
        //     kayıt sonra yazılıyordu: ikinci adım düşerse müşteri kaynaksız pasif kalıyor ve bayi
        //     açamıyordu (G22'nin kapattığı sınıf).
        //  2) Satır AÇIKÇA kaydedilir ve denetim aynı işlemdedir: denetim yazılamazsa işlem geri
        //     alınır, IsActive/rol/e-posta değişmez ve istek hata döner.
        //  3) Kapsam (JSON) yazımları işlem içindedir; biri düşerse satır da geri alınır.
        // Kaynak kaydı sonraki adımlar düşerse önceki değerine DÖNDÜRÜLÜR.
        var writeInactiveSource = trackSuspensionSource || adminClaimsInactive;
        string? previousInactiveSource = null;
        var inactiveSourceWritten = false;
        await using var atomic = await BeginAtomicAsync(cancellationToken);
        CustomerScope scope;
        try
        {
            if (writeInactiveSource)
            {
                previousInactiveSource = await customerScopeService.GetInactiveSourceAsync(user.Id, cancellationToken);
                await customerScopeService.SetInactiveSourceAsync(
                    user.Id, request.IsActive ? null : (actorIsReseller ? "reseller" : "admin"), cancellationToken);
                inactiveSourceWritten = true;
            }

            await dbContext.SaveChangesAsync(cancellationToken);
            await auditService.WriteAsync(
                "users.updated",
                "users",
                $"User '{user.UserName}' updated. Role='{user.Role}', Active='{user.IsActive}'.",
                actorUserId,
                ipAddress,
                cancellationToken);

            if (existingParent is not null)
            {
                scope = await customerScopeService.GetScopeAsync(user.Id, cancellationToken);
            }
            else
            {
                scope = await ApplyScopeAsync(user, request.AssignedSites, maxSites, maxDiskMb, maxDatabases, maxMailboxes, maxScheduledTasks, cancellationToken, preserveOwnScope: previousRole == UserRole.Reseller);
                if (user.Role == UserRole.Customer)
                {
                    await customerScopeService.SetOwnerAsync(user.Id, ownerId, cancellationToken);
                }
            }

            if (atomic is not null)
            {
                await atomic.CommitAsync(cancellationToken);
            }

            tavanKilidi?.Dispose();
        }
        catch
        {
            if (inactiveSourceWritten)
            {
                try
                {
                    await customerScopeService.SetInactiveSourceAsync(user.Id, previousInactiveSource, CancellationToken.None);
                }
                catch (Exception restoreError)
                {
                    logger.LogError(restoreError, "Pasif kaynağı geri alınamadı: {User}", user.UserName);
                }
            }

            throw;
        }

        // Aktiflik değiştiyse (askıya al / sürdür) müşterinin atanan sitelerini durdur/başlat.
        // ALT-KULLANICI: PAYLAŞILAN siteleri DURDURMA (yalnız o login IsActive=false ile engellenir) → boş kapsam geç.
        var suspensionScope = existingParent is not null ? new CustomerScope([], 0, 0, 0, 0, 0) : scope;
        try
        {
            await ApplySuspensionStateAsync(user, suspensionScope, wasActive, actorUserId, ipAddress, existingParent is not null, cancellationToken);
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            // Satir ZATEN kaydedildi (commit sonrasi): sessiz gecmek, pasif musterinin kaynaklarinin acik
            // kaldigini gizlerdi. Hata yukari cikar; zorlama turu IsActive=false gorup kapatmayi yeniden dener.
            logger.LogError(exception, "Aski durumu uygulanamadi (kullanici kaydedildi): {User}", user.UserName);
            throw new AppException("users.suspension_apply_failed", 500, 500);
        }

        // Pasifin KAYNAĞI askıdan ayrı alanda tutulur (bkz. yukarıdaki atomik blok): bayi PUT ile pasife
        // alırsa "reseller", yönetici alırsa "admin". /subscriptions/suspend bu alanı ASLA yazmaz.

        var diskKullanimi = user.Role == UserRole.Customer
            ? await customerScopeService.GetDiskUsageMbAsync(user.Id, cancellationToken)
            : AboneliksizKullanim;
        var dbCount = user.Role == UserRole.Customer
            ? await databaseOwnership.CountForOwnerAsync(user.Id, cancellationToken)
            : 0;
        var resolvedOwner = user.Role == UserRole.Customer ? ownerId : null;
        var parentId = user.Role == UserRole.Customer
            ? await customerScopeService.GetParentSubscriptionAsync(user.Id, cancellationToken)
            : null;
        return MapUser(user, scope, diskKullanimi, resolvedOwner, await ResolveOwnerNameAsync(resolvedOwner, cancellationToken), dbCount,
            parentId, await ResolveOwnerNameAsync(parentId, cancellationToken));
    }

    /// <summary>
    /// G13: bayi müşteri açarken/güncellerken yeni limitler bayinin tavanına sığmalı. Daha önce yalnız
    /// abonelik/plan ucu (SubscriptionsController) denetliyordu; kullanıcı ucu tavanı deliyordu.
    /// </summary>
    /// <summary>
    /// Müşteri oluştururken seçilen planı çözer. Olmayan plan 404; bayi başkasının planını kullanamaz (403)
    /// — abonelik ucundaki (<c>SubscriptionsController.EnsurePlanUsableAsync</c>) kuralla aynı.
    /// </summary>
    private async Task<ServicePlanDto> ResolvePlanAsync(string planId, Guid? resellerId, CancellationToken cancellationToken)
    {
        if (servicePlans is null)
        {
            throw new InvalidOperationException("Service plan service is not available.");
        }

        var plan = await servicePlans.GetPlanAsync(planId, cancellationToken)
            ?? throw new AppException("plans.not_found", 404, 404);

        if (resellerId is { } bayi && plan.OwnerId.Length > 0 &&
            !string.Equals(plan.OwnerId, bayi.ToString("N"), StringComparison.OrdinalIgnoreCase))
        {
            throw new AppException("users.forbidden", 403, 403);
        }

        return plan;
    }

    private async Task EnsureResellerQuotaAsync(bool actorIsReseller, UserRole role, Guid? resellerId, Guid targetCustomerId,
        int maxSites, int maxDiskMb, CancellationToken cancellationToken)
    {
        if (role != UserRole.Customer || resellerId is not { } bayi)
        {
            return;
        }

        Task Kontrol() => ResellerQuotaGuard.EnsureAllocationFitsAsync(
            resellerQuotas, customerScopeService, bayi, targetCustomerId, maxSites, maxDiskMb, cancellationToken);

        if (actorIsReseller)
        {
            await Kontrol();
            return;
        }

        // YÖNETİCİ: aynı hesap, ileti yöneticiye (hangi bayi, hangi sınır; önce bayinin tavanını yükseltmeli).
        await ResellerQuotaGuard.AdminViewAsync(
            Kontrol, resellerQuotas, bayi,
            async (id, ct) => await dbContext.Users.Where(item => item.Id == id).Select(item => item.UserName).FirstOrDefaultAsync(ct),
            ResellerQuotaGuard.AdminCeilingKey, cancellationToken);
    }

    private async Task ValidateScopeAsync(UserRole role, string[] assignedSites, int maxSites,
        Guid? resellerActorId, CancellationToken cancellationToken)
    {
        if (role == UserRole.Customer)
        {
            // maxSites > 0 ise atanan site sayısı sınırı aşamaz.
            if (maxSites > 0 && assignedSites.Length > maxSites)
            {
                throw new InvalidOperationException("users.too_many_sites");
            }

            // GÜVENLİK (çapraz-kiracı): bayi YALNIZ kendi kapsamındaki siteleri atayabilir.
            //
            // Burada eskiden sadece SAYI denetleniyordu; sitelerin KİME ait olduğu hiç
            // sorulmuyordu. Bu, bayi için tam bir kiracı kaçışıydı: müşterisine başkasının
            // sitesini atayan bayi, o siteyi kendi etkin kapsamına da sokuyordu
            // (GetResellerSitesAsync = kendi siteleri + sahip olduğu müşterilerin siteleri).
            // Ardından EnsureSiteAsync geçiyor ve dosyalar, veritabanı, mail, hatta silme
            // açılıyordu.
            //
            // Yönetici kısıtsızdır (mevcut davranış). Bayinin kendi sitelerini ve mevcut
            // müşterilerinin sitelerini atamaya devam etmesi de bozulmaz: kontrol tam olarak
            // o kümeye bakıyor.
            if (resellerActorId is { } bayiId)
            {
                var izinli = await customerScopeService.GetResellerSitesAsync(bayiId, cancellationToken);
                var yabanci = assignedSites.FirstOrDefault(site =>
                    !izinli.Contains(site, StringComparer.OrdinalIgnoreCase));
                if (yabanci is not null)
                {
                    throw new AppException("users.site_forbidden", 403, 403);
                }
            }
        }
    }

    /// <summary>Customer rolünde kapsamı (siteler + limitler) kaydeder; diğer rollerde varsa temizler.</summary>
    private async Task<CustomerScope> ApplyScopeAsync(PanelUser user, string[] assignedSites, int maxSites, int maxDiskMb, int maxDatabases, int maxMailboxes, int maxScheduledTasks, CancellationToken cancellationToken, bool preserveOwnScope = false)
    {
        // Bayi hesabını DÜZENLEMEK bayinin KENDİ site kaydını (kapsam girdisi) silmemeli: müşteri olmayan hesabın
        // kapsamı temizlenir, ama zaten bayi olan hesabın kendi siteleri o kayıttadır.
        if (user.Role == UserRole.Reseller && preserveOwnScope)
        {
            return await customerScopeService.GetScopeAsync(user.Id, cancellationToken);
        }

        if (user.Role == UserRole.Customer)
        {
            await customerScopeService.SetScopeAsync(user.Id, assignedSites, maxSites, maxDiskMb, cancellationToken);
            await customerScopeService.SetExtraLimitsAsync(user.Id, maxDatabases, maxMailboxes, maxScheduledTasks, cancellationToken);
            return await customerScopeService.GetScopeAsync(user.Id, cancellationToken);
        }

        await customerScopeService.RemoveUserAsync(user.Id, cancellationToken);
        return new CustomerScope([], 0, 0, 0, 0, 0);
    }

    /// <summary>
    /// profesyonel paneller gibi abonelik yaşam döngüsü: Customer'ın aktifliği true→false olunca (askıya alma)
    /// atanan sitelerini durdur (web siteleri 503 döner), false→true olunca (sürdürme) başlat.
    /// En iyi çaba; tek bir sitenin hatası kullanıcı güncelleme akışını bozmaz. (Mail/FTP askıya
    /// alma sonraki adım; panel girişi zaten IsActive=false ile engellenir.)
    /// </summary>
    private async Task ApplySuspensionStateAsync(
        PanelUser user,
        CustomerScope scope,
        bool wasActive,
        Guid actorUserId,
        string? ipAddress,
        bool subUser,
        CancellationToken cancellationToken)
    {
        // Alt-kullanıcı paylaşılan kaynakları ETKİLEMEZ. Ortak askı mantığı (M2) varsa site sayısı 0 olsa
        // da çalışır (FTP/cron/posta durumu da kaydedilir); yoksa eski davranış: sitesiz müşteri atlanır.
        if (user.Role != UserRole.Customer || wasActive == user.IsActive || subUser ||
            (resourceSuspender is null && scope.Sites.Count == 0))
        {
            return;
        }

        var suspended = !user.IsActive;

        if (resourceSuspender is not null)
        {
            // YETKI SIRASI: pasifi kaldirmak kaynagi ACMAZ eger abonelik hala askidaysa (sure/trafik/yonetici
            // askisi). Kayit korunur; askiyi kaldiran taraf (ResumeAsync) pasif olmadigini gorup acar.
            if (!suspended && scope.IsSuspended)
            {
                await auditService.WriteAsync(
                    "users.resumed",
                    "users",
                    $"Customer '{user.UserName}' reactivated; resources KEPT CLOSED because the subscription is still suspended ({scope.SuspendReason}).",
                    actorUserId,
                    ipAddress,
                    cancellationToken);
                return;
            }

            // TEK MANTIK (SubscriptionResourceSuspender): otomatik zorlama ile AYNI karar — önceki hal
            // kaydedilir, açılışta yalnız askıdan önce açık olanlar açılır, başarısızlar yeniden denenir.
            var rapor = suspended
                ? await resourceSuspender.CloseAsync(user.Id, scope.Sites, cancellationToken)
                : await resourceSuspender.RestoreAsync(user.Id, cancellationToken, scope.Sites);
            var cumle = suspended
                ? SiteSuspensionReport.Stopped(scope.Sites.Count, rapor.SitesFailed)
                : SiteSuspensionReport.Started(rapor.SitesRequested, rapor.SitesFailed);
            if (rapor.Extras.Length > 0)
            {
                cumle += " " + rapor.Extras;
            }

            await auditService.WriteAsync(
                suspended ? "users.suspended" : "users.resumed",
                "users",
                $"Customer '{user.UserName}' {(suspended ? "suspended" : "resumed")}; {cumle}",
                actorUserId,
                ipAddress,
                cancellationToken);
            return;
        }

        // YAPILAN sayilir, ISTENEN degil.
        //
        // OLCULEN ARIZA: kayit kosulsuz `scope.Sites.Count` yaziyordu. Asagidaki catch tek tek
        // hatalari yutup devam ediyor -- DOGRUSU DA BUDUR, bir site yuzunden aski yarim
        // kalmamali -- ama bes siteden ucu durdurulamasa bile kayit "5 site(s) stopped" diyordu.
        //
        // BU YOL, ZATEN DUZELTILMIS OLANIN KARDESIDIR. Otomatik uygulama
        // (SubscriptionEnforcementService.Suspend/ResumeAsync) bir tur once duzeltildi; YONETICININ
        // MUSTERIYI ELLE ASKIYA ALDIGI bu yol atlanmisti. Yani panelin en cok kullanilan askiya
        // alma yolu hâlâ yaniltiyordu: odeme yapmayan musterinin siteleri YAYINDA kalir ve kayit
        // aksini soyler; parasini odemis musterininki KAPALI kalir ve kayit acildigini soyler.
        //
        // Cumle TEK KAYNAKTAN gelir (SiteSuspensionReport): ucuncu kez kopyalamak, dorduncu yolun
        // da geride kalmasini garanti ederdi.
        var uygulanamayan = new List<string>();

        foreach (var site in scope.Sites)
        {
            try
            {
                if (suspended)
                {
                    await iisSiteService.StopSiteAsync(site, cancellationToken);
                }
                else
                {
                    await iisSiteService.StartSiteAsync(site, cancellationToken);
                }
            }
            catch (Exception exception)
            {
                uygulanamayan.Add(site);
                logger.LogWarning(
                    exception,
                    "Abonelik {State} site '{Site}' üzerinde uygulanamadı (kullanıcı: {User}).",
                    suspended ? "durdurma" : "başlatma",
                    site,
                    user.UserName);
            }
        }

        var durum = suspended
            ? SiteSuspensionReport.Stopped(scope.Sites.Count, uygulanamayan)
            : SiteSuspensionReport.Started(scope.Sites.Count, uygulanamayan);

        await auditService.WriteAsync(
            suspended ? "users.suspended" : "users.resumed",
            "users",
            $"Customer '{user.UserName}' {(suspended ? "suspended" : "resumed")}; {durum}",
            actorUserId,
            ipAddress,
            cancellationToken);
    }

    public async Task<UserSummaryDto> UnlockUserAsync(Guid userId, Guid actorUserId, string? ipAddress, CancellationToken cancellationToken = default)
    {
        // Bayi yalnız KENDİ müşterisinin kilidini açabilir (silme/güncellemeyle AYNI kapsam kuralı,
        // tek kaynak: ManagedUserGuard).
        var user = (await ManagedUserGuard.EnsureManagedAsync(
            dbContext, customerScopeService, actorUserId, userId, cancellationToken, serverOwnerService)).Target;

        user.LockedUntilUtc = null;
        user.FailedLoginCount = 0;
        user.UpdatedAtUtc = DateTime.UtcNow;
        await using (var atomic = await BeginAtomicAsync(cancellationToken))
        {
            await dbContext.SaveChangesAsync(cancellationToken);
            await auditService.WriteAsync(
                "users.unlocked",
                "users",
                $"Login lock cleared for '{user.UserName}'.",
                actorUserId,
                ipAddress,
                cancellationToken);
            if (atomic is not null)
            {
                await atomic.CommitAsync(cancellationToken);
            }
        }

        // "Kilit aç" bellekteki hesap deneme tavanını da temizler (madde 53); yalnız bu hesap, IP koruması kalır.
        AccountAttemptThrottle.Reset(user.Id);

        var scope = user.Role == UserRole.Customer
            ? await customerScopeService.GetScopeAsync(user.Id, cancellationToken)
            : new CustomerScope([], 0, 0, 0, 0, 0);
        var diskKullanimi = user.Role == UserRole.Customer
            ? await customerScopeService.GetDiskUsageMbAsync(user.Id, cancellationToken)
            : AboneliksizKullanim;
        var dbCount = user.Role == UserRole.Customer
            ? await databaseOwnership.CountForOwnerAsync(user.Id, cancellationToken)
            : 0;
        var ownerId = user.Role == UserRole.Customer
            ? await customerScopeService.GetOwnerAsync(user.Id, cancellationToken)
            : null;
        var parentId = user.Role == UserRole.Customer
            ? await customerScopeService.GetParentSubscriptionAsync(user.Id, cancellationToken)
            : null;

        return MapUser(
            user,
            scope,
            diskKullanimi,
            ownerId,
            await ResolveOwnerNameAsync(ownerId, cancellationToken),
            dbCount,
            parentId,
            await ResolveOwnerNameAsync(parentId, cancellationToken));
    }

    public async Task<UserDeletionResultDto> DeleteUserAsync(Guid userId, Guid actorUserId, bool removeSites, string? ipAddress, CancellationToken cancellationToken = default)
    {
        // Kendini silme denetimi kapsam denetiminden ÖNCE: bayi kendi hesabını silmeye çalıştığında
        // "yetkiniz yok" değil, gerçek sebebi ("kendinizi silemezsiniz") görsün.
        if (userId == actorUserId)
        {
            throw new InvalidOperationException("users.cannot_delete_self");
        }

        // Database create/quota commits for this subscription finish before ownership cleanup.
        // Resource leases below are always acquired after this subscription lease.
        using var subscriptionLease = await EnterUserSubscriptionAsync(userId, cancellationToken);
        await ReloadTrackedUserAsync(actorUserId, cancellationToken);

        // Bayi yalnız KENDİ müşterisini silebilir (tek kaynak: ManagedUserGuard); yıkıcı mod
        // (site silme) admin'e özeldir.
        var erisim = await ManagedUserGuard.EnsureManagedAsync(
            dbContext, customerScopeService, actorUserId, userId, cancellationToken, serverOwnerService);
        var user = erisim.Target;

        if (erisim.ActorIsReseller)
        {
            removeSites = false;
        }

        if (user.Role == UserRole.Administrator)
        {
            var otherActiveAdmins = await dbContext.Users.CountAsync(candidate =>
                candidate.Id != userId &&
                candidate.Role == UserRole.Administrator &&
                candidate.IsActive, cancellationToken);
            if (otherActiveAdmins == 0)
            {
                throw new InvalidOperationException("users.last_admin_protected");
            }

            // SUNUCU SAHİBİ SİLİNEMEZ — gerekçe UpdateUserAsync'te yazılı: sahibi silmek,
            // sahiplik sırasını değiştirerek terminalin SYSTEM kabuğunu devralmanın en kısa yoluydu.
            if (await serverOwnerService.IsServerOwnerAsync(userId, cancellationToken))
            {
                throw new InvalidOperationException("users.server_owner_protected");
            }
        }

        var isSubUser = user.Role == UserRole.Customer
            && await customerScopeService.GetParentSubscriptionAsync(userId, cancellationToken) is not null;
        var scope = user.Role == UserRole.Customer && !isSubUser
            ? await customerScopeService.GetScopeAsync(userId, cancellationToken)
            : new CustomerScope([], 0, 0, 0, 0, 0);

        // 1) Top-level müşteri: altındaki ek kullanıcı login'leri de silinir (Plesk aboneliği kaldırma davranışı).
        if (user.Role == UserRole.Customer && !isSubUser)
        {
            foreach (var subUserId in await customerScopeService.GetSubUserIdsAsync(userId, cancellationToken))
            {
                var subUser = await dbContext.Users.FirstOrDefaultAsync(candidate => candidate.Id == subUserId, cancellationToken);
                if (subUser is not null)
                {
                    dbContext.Users.Remove(subUser);
                }

                await customerScopeService.RemoveUserAsync(subUserId, cancellationToken);
                await TryDeleteOwnedCronTasksAsync(subUserId, cancellationToken);
            }
        }

        // 2) Aboneliğin cron görevleri (u<id>-- ad alanı) Görev Zamanlayıcı'dan temizlenir (best-effort).
        await TryDeleteOwnedCronTasksAsync(userId, cancellationToken);

        // Sonuç nesnesi BAŞTAN kurulur: aşağıdaki her adım "ne kaldı"yı buraya yazar ve nesne
        // çağırana döner. Eskiden bu bilgi hiçbir yere yazılmıyordu (denetim Y7).
        var rapor = new UserDeletionResultDto
        {
            UserId = userId,
            UserName = user.UserName,
            SiteRemovalRequested = removeSites
        };

        // 3) Siteler: removeSites=true → dosyalar + eşleşen DB'lerle cascade silinir. false → siteler
        //    SUNUCUDA KALIR (yönetime devir); yalnız panel kayıtları temizlenir.
        //
        // CASCADE'İN SONUCU ARTIK ATILMIYOR (denetim Y7).
        //
        // Buradaki çağrı `SiteDeletionResultDto` döner ve o nesnenin tamamı — "site dosyaları
        // silinemedi", "veritabanı düşürülemedi", "klasör başka bir siteye ait" — sonucu hiç
        // okunmadan çöpe gidiyordu. Hemen ardından kullanıcı satırı siliniyor ve uç `200 OK`
        // dönüyordu: yarım silinmiş site SAHİPSİZ kalıyor, kimin olduğu bilgisi yok oluyor ve
        // WHMCS bu çağrıya "başarılı" diyordu. Sunucuda ne kaldığını kimse öğrenemiyordu.
        //
        // Sonuç artık ÜÇ yere birden gidiyor: çağırana (yanıt gövdesi + 2xx OLMAYAN durum kodu),
        // DENETİM KAYDINA (kalıcı, sorgulanabilir — kullanıcı satırı silindikten sonra "bu klasör
        // kimindi" sorusunun tek cevabı) ve loglara.
        var cascadeUyarilari = new List<string>();
        if (removeSites)
        {
            foreach (var siteName in scope.Sites)
            {
                try
                {
                    var sonuc = await siteCascadeDeletion.DeleteAsync(siteName, deleteFiles: true, deleteDatabases: true, cancellationToken);
                    foreach (var uyari in sonuc.Warnings)
                    {
                        cascadeUyarilari.Add($"{siteName}: {uyari}");
                    }

                    foreach (var kalinti in sonuc.Leftovers)
                    {
                        rapor.Leftovers.Add(new UserDeletionLeftoverDto
                        {
                            SiteName = siteName,
                            Kind = kalinti.Kind,
                            Name = kalinti.Name,
                            Reason = kalinti.Reason,
                            Deliberate = kalinti.Deliberate
                        });
                    }

                    if (sonuc.FullyDeleted)
                    {
                        rapor.DeletedSites.Add(siteName);
                    }
                }
                catch (Exception exception)
                {
                    logger.LogWarning(exception, "Kullanıcı silme: site cascade silinemedi: {Site}", siteName);
                    cascadeUyarilari.Add($"{siteName}: cascade silme çalıştırılamadı — {exception.Message}");

                    // Cascade HİÇ çalışamadı: site olduğu gibi duruyor. En ağır kalıntı budur.
                    rapor.Leftovers.Add(new UserDeletionLeftoverDto
                    {
                        SiteName = siteName,
                        Kind = SiteLeftoverKinds.Site,
                        Name = siteName,
                        Reason = $"cascade silme çalıştırılamadı — {exception.Message}"
                    });
                }
            }

            await RecordCascadeLeftoversAsync(user.UserName, cascadeUyarilari, actorUserId, ipAddress, cancellationToken);
        }
        else
        {
            // BİLİNÇLİ: siteler yönetime devrediliyor. Yine de ADIYLA bildirilir — kullanıcı
            // silindikten sonra bu sitelerin kime ait olduğunu gösteren hiçbir kayıt kalmıyor.
            foreach (var siteName in scope.Sites)
            {
                rapor.Leftovers.Add(new UserDeletionLeftoverDto
                {
                    SiteName = siteName,
                    Kind = SiteLeftoverKinds.Site,
                    Name = siteName,
                    Reason = "siteleri silme seçilmedi — site sunucuda kaldı ve artık sahibi yok",
                    Deliberate = true
                });
            }
        }

        // 4) DB sahiplik KAYITLARI temizlenir (removeSites=false ise veritabanlarının kendisi durur).
        //
        // BURADA HÂLÂ KAYIT VARSA O VERİTABANI MOTORDA DURUYOR demektir: cascade sildiklerinin
        // kaydını zaten düşürdü. Kaydı silmek onu panelden GÖRÜNMEZ yapar — sahipsiz bir
        // veritabanına panelden sahip atayan hiçbir uç yok. Bu yüzden silmeden ÖNCE adları rapora
        // yazılır; aksi hâlde veritabanı motorda kalır ve varlığından kimsenin haberi olmaz.
        try
        {
            foreach (var owned in await databaseOwnership.GetOwnedAsync(userId, cancellationToken))
            {
                using var resourceLease = await DatabaseLifecycle.EnterResourceAsync(owned.Engine, owned.DatabaseName, cancellationToken);
                if (await databaseOwnership.GetOwnerAsync(owned.Engine, owned.DatabaseName, cancellationToken) != userId)
                    continue;
                rapor.Leftovers.Add(new UserDeletionLeftoverDto
                {
                    Kind = SiteLeftoverKinds.Database,
                    Name = $"{owned.Engine}:{owned.DatabaseName}",
                    Reason = removeSites
                        ? "kullanıcının veritabanı hiçbir siteye bağlı değildi, cascade kapsamına girmedi — motorda duruyor"
                        : "siteleri silme seçilmedi — veritabanı motorda duruyor, panel kaydı kaldırıldı",
                    // removeSites=true "her şey gitsin" demekti; giden bir şey kaldıysa bu bir arızadır.
                    Deliberate = !removeSites
                });

                await databaseOwnership.RemoveAsync(owned.Engine, owned.DatabaseName, cancellationToken);
            }
        }
        catch (Exception exception)
        {
            logger.LogWarning(exception, "Kullanıcı silme: DB sahiplik kayıtları temizlenemedi.");
            rapor.Leftovers.Add(new UserDeletionLeftoverDto
            {
                Kind = SiteLeftoverKinds.Database,
                Name = user.UserName,
                Reason = $"kullanıcının veritabanı sahiplik kayıtları okunamadı/temizlenemedi — {exception.Message}"
            });
        }

        // 5) Kapsam kaydı + kullanıcı satırı. Audit yazımı SaveChanges'ı tetikler (mevcut desen).
        //
        // KULLANICI SATIRI KALINTI VARSA DA SİLİNİR — bilerek. Alternatifi ("kalıntı varsa
        // kullanıcıyı silme, önce temizlensin") ÖLÇÜLDÜ ve daha kötü: cascade siteyi dosyaları
        // silmeden ÖNCE kapsamdan düşürüyor (SiteCascadeDeletionService, 8. adım), dolayısıyla
        // ikinci deneme boş bir kapsam görüp HİÇBİR uyarı üretmeden "başarılı" derdi — yalan
        // aynı yerden geri gelirdi. Ayrıca iptal edilmiş bir müşterinin panel girişi açık kalırdı.
        // Dürüstlük panel kaydında değil YANITTA sağlanıyor: kalıntı varsa uç 2xx dönmez.
        //
        // SIRA (G4 bakiyesi): önce satır silinir+kaydedilir ve denetim yazılır, kapsam kaydı EN SON
        // kaldırılır; hepsi tek işlemde. Eskiden kapsam JSON'u önce siliniyordu: denetim düşerse satır
        // kalıyor ama kapsamı (siteleri/limitleri) yok oluyordu.
        dbContext.Users.Remove(user);
        await using (var atomic = await BeginAtomicAsync(cancellationToken))
        {
            await dbContext.SaveChangesAsync(cancellationToken);
            await auditService.WriteAsync(
                "users.deleted",
                "users",
                $"User '{user.UserName}' ({user.Role}) deleted. removeSites={removeSites}; {scope.Sites.Count} site(s) in scope; " +
                $"{cascadeUyarilari.Count} cascade warning(s); {rapor.Leftovers.Count(kalinti => !kalinti.Deliberate)} unresolved leftover(s).",
                actorUserId,
                ipAddress,
                cancellationToken);
            if (atomic is not null)
            {
                await atomic.CommitAsync(cancellationToken);
            }
        }

        // Kapsam kaydi COMMIT'ten SONRA kaldirilir: commit dusseydi satir kalir ve kapsami da kalirdi.
        // Bu adim dusse bile kullanici silindi; yetim kapsam kaydi zararsizdir ve rapora yazilir.
        try
        {
            await customerScopeService.RemoveUserAsync(userId, cancellationToken);
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            logger.LogError(exception, "Kullanici silindi ama kapsam kaydi kaldirilamadi: {UserId}", userId);
            rapor.Leftovers.Add(new UserDeletionLeftoverDto
            {
                Kind = SiteLeftoverKinds.ScopeRecord,
                Name = user.UserName,
                Reason = $"kullanici silindi ama kapsam kaydi kaldirilamadi (yetim kayit) - {exception.Message}"
            });
        }

        // ABONELİĞİN YEDEK PROGRAMI (uzak hedef parolası dahil) kullanıcıyla birlikte kalkar. Eskiden hiçbir
        // yer silmiyordu: program ve KORUNMUŞ UZAK PAROLA config/subscription-backups.json'da sahipsiz
        // duruyor (arayüzde görünmüyor, işçi kapsamı bulamayıp hata yazıyordu). VAR OLAN YEDEK DOSYALARINA
        // DOKUNULMAZ: onlar kayıt altında kalır, silmek ayrı ve bilinçli bir karardır.
        // Kullanıcı satırı commit edildikten SONRA: commit düşseydi kullanıcı kalır, programı da kalırdı.
        if (user.Role == UserRole.Customer && subscriptionBackupSchedules is not null)
        {
            try
            {
                await subscriptionBackupSchedules.RemoveScheduleAsync(userId, cancellationToken);
            }
            catch (Exception exception) when (exception is not OperationCanceledException)
            {
                logger.LogError(exception, "Kullanici silindi ama abonelik yedek programi kaldirilamadi: {UserId}", userId);
                rapor.Leftovers.Add(new UserDeletionLeftoverDto
                {
                    Kind = SiteLeftoverKinds.Other,
                    Name = $"subscription-backup-schedule:{user.UserName}",
                    Reason = $"kullanici silindi ama abonelik yedek programi (uzak hedef parolasi dahil) kaldirilamadi - {exception.Message}"
                });
            }
        }

        rapor.UserDeleted = true;
        return rapor;
    }

    /// <summary>
    /// Cascade'in geride bıraktıklarını KALICI olarak kaydeder.
    /// </summary>
    /// <remarks>
    /// <para>
    /// Kullanıcı kaydı birazdan silinecek; silindikten sonra "bu klasör kimindi, neden yarım kaldı"
    /// sorusuna cevap verebilecek TEK yer denetim kaydıdır. Uyarı yoksa satır yazılmaz — her silmede
    /// anlamsız bir kayıt üretmek, denetim kaydını okunmaz hâle getirirdi.
    /// </para>
    /// <para>
    /// Denetim yazımı ASIL İŞİN yan ürünüdür: yazılamaması silmeyi geri almaz, bu yüzden hata
    /// yutulur ama log'a KRİTİK olarak düşer (kaybolan tek kanıt odur).
    /// </para>
    /// </remarks>
    private async Task RecordCascadeLeftoversAsync(
        string userName,
        IReadOnlyCollection<string> warnings,
        Guid actorUserId,
        string? ipAddress,
        CancellationToken cancellationToken)
    {
        if (warnings.Count == 0)
        {
            return;
        }

        // Denetim kaydı sınırsız büyümesin: ilk 20 uyarı + kaç tane olduğu.
        var gosterilen = warnings.Take(20).ToArray();
        var detay =
            $"User '{userName}' deleted with removeSites=true, but the site cascade reported " +
            $"{warnings.Count} warning(s); leftovers may remain on disk and are now UNOWNED. " +
            string.Join(" | ", gosterilen) +
            (warnings.Count > gosterilen.Length ? $" | (+{warnings.Count - gosterilen.Length} more)" : string.Empty);

        logger.LogError(
            "Kullanici silme: cascade {Count} uyari birakti ({User}). Sunucuda artik SAHIPSIZ kalinti olabilir: {Detay}",
            warnings.Count,
            userName,
            detay);

        try
        {
            await auditService.WriteAsync(
                "users.delete.site_leftover",
                "users",
                detay,
                actorUserId,
                ipAddress,
                cancellationToken);
        }
        catch (Exception exception)
        {
            logger.LogError(exception, "Kullanici silme: cascade kalinti denetim kaydi yazilamadi.");
        }
    }

    /// <summary>Kullanıcının ad alanındaki (u&lt;id&gt;--) planlı görevleri siler; hata silmeyi durdurmaz.</summary>
    private async Task TryDeleteOwnedCronTasksAsync(Guid userId, CancellationToken cancellationToken)
    {
        try
        {
            var prefix = $"u{userId:N}--";
            foreach (var task in (await schedulerService.GetTasksAsync(cancellationToken))
                .Where(task => task.Name.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)))
            {
                try
                {
                    await schedulerService.DeleteTaskAsync(task.Name, cancellationToken);
                }
                catch (Exception exception)
                {
                    logger.LogWarning(exception, "Kullanıcı silme: cron görevi silinemedi: {Task}", task.Name);
                }
            }
        }
        catch (Exception exception)
        {
            logger.LogWarning(exception, "Kullanıcı silme: cron görevleri listelenemedi.");
        }
    }

    // --- Abonelik altı ek kullanıcılar (Plesk "additional user"): top-level müşteri kendi altındaki
    // login'leri yönetir. Alt-kullanıcının kendi kaynağı yoktur; site/kota/cron/DB parent'tan miras. ---

    // Account changes share the actual subscription gate with authorized database creates.
    // In particular, changing/deleting an additional login must not lock only its own GUID.
    private async Task<IDisposable> EnterUserSubscriptionAsync(Guid userId, CancellationToken cancellationToken)
    {
        async Task<Guid> ReadSubscriptionAsync()
        {
            var user = await dbContext.Users.AsNoTracking().SingleOrDefaultAsync(item => item.Id == userId, cancellationToken)
                ?? throw new InvalidOperationException("users.not_found");
            return user.Role == UserRole.Customer
                ? await customerScopeService.GetParentSubscriptionAsync(userId, cancellationToken) ?? userId
                : userId;
        }

        var subscription = await ReadSubscriptionAsync();
        var lease = await DatabaseLifecycle.EnterSubscriptionAsync(subscription, cancellationToken);
        try
        {
            if (await ReadSubscriptionAsync() != subscription)
                throw new AppException("users.forbidden", 403, 403);
            await ReloadTrackedUserAsync(userId, cancellationToken);
            return lease;
        }
        catch { lease.Dispose(); throw; }
    }

    private async Task ReloadTrackedUserAsync(Guid userId, CancellationToken cancellationToken)
    {
        var entry = dbContext.ChangeTracker.Entries<PanelUser>().FirstOrDefault(item => item.Entity.Id == userId);
        if (entry is not null) await entry.ReloadAsync(cancellationToken);
    }

    /// <summary>Aktörün top-level (alt-kullanıcı olmayan) bir Customer olduğunu doğrular ve kaydını döner.</summary>
    private async Task<PanelUser> EnsureTopLevelCustomerAsync(Guid parentUserId, CancellationToken cancellationToken)
    {
        var parent = await dbContext.Users.FirstOrDefaultAsync(candidate => candidate.Id == parentUserId, cancellationToken);
        if (parent is null || parent.Role != UserRole.Customer ||
            await customerScopeService.GetParentSubscriptionAsync(parentUserId, cancellationToken) is not null)
        {
            throw new AppException("users.sub_forbidden", 403, 403);
        }

        return parent;
    }

    private async Task<SubUserDto> MapSubUserAsync(PanelUser user, CancellationToken cancellationToken)
    {
        var sections = await customerScopeService.GetSubUserSectionsAsync(user.Id, cancellationToken);
        return new SubUserDto
        {
            Id = user.Id,
            UserName = user.UserName,
            Email = user.Email,
            IsActive = user.IsActive,
            LastLoginAtUtc = user.LastLoginAtUtc,
            CreatedAtUtc = user.CreatedAtUtc,
            AllowedSections = sections?.ToArray()
        };
    }

    public async Task<IReadOnlyCollection<SubUserDto>> GetSubUsersAsync(Guid parentUserId, CancellationToken cancellationToken = default)
    {
        await EnsureTopLevelCustomerAsync(parentUserId, cancellationToken);

        var subIds = await customerScopeService.GetSubUserIdsAsync(parentUserId, cancellationToken);
        var idSet = subIds.ToHashSet();
        var users = await dbContext.Users
            .Where(user => idSet.Contains(user.Id))
            .OrderBy(user => user.UserName)
            .ToListAsync(cancellationToken);

        var result = new List<SubUserDto>(users.Count);
        foreach (var user in users)
        {
            result.Add(await MapSubUserAsync(user, cancellationToken));
        }

        return result;
    }

    public async Task<SubUserDto> CreateSubUserAsync(Guid parentUserId, CreateSubUserRequest request, string? ipAddress, CancellationToken cancellationToken = default)
    {
        var parent = await EnsureTopLevelCustomerAsync(parentUserId, cancellationToken);

        // ÖLÇÜLEN ASİMETRİ KAPATILDI: burada uzunluk HİÇ denetlenmiyordu (yalnız UpdateSubUserAsync
        // denetliyordu), yani abonelik altı ek kullanıcı tek karakterlik parolayla AÇILABİLİYORDU.
        // Kural artık tek kaynakta (PasswordPolicy) ve parolayı yazan her yol oradan geçiyor.
        PasswordPolicy.Ensure(request.Password);

        var normalizedUserName = request.UserName.Trim();
        var normalizedEmail = request.Email.Trim();
        var userNameLookup = normalizedUserName.ToLowerInvariant();
        var emailLookup = normalizedEmail.ToLowerInvariant();

        // G37: giriş "kullanıcı adı VEYA e-posta" ile aranır; bir kullanıcı adı başkasının e-postasına
        // (ya da tersi) eşitse o hesabın girişini gölgeleyebilir. İki alan tek ad alanı sayılır.
        if (await dbContext.Users.AnyAsync(user => user.UserName.ToLower() == userNameLookup || user.Email.ToLower() == userNameLookup, cancellationToken))
        {
            throw new InvalidOperationException("users.duplicate_username");
        }

        if (await dbContext.Users.AnyAsync(user => user.Email.ToLower() == emailLookup || user.UserName.ToLower() == emailLookup, cancellationToken))
        {
            throw new InvalidOperationException("users.duplicate_email");
        }

        var user = new PanelUser
        {
            UserName = normalizedUserName,
            Email = normalizedEmail,
            Role = UserRole.Customer,
            PreferredLanguage = parent.PreferredLanguage,
            IsActive = true,
            CreatedAtUtc = DateTime.UtcNow,
            UpdatedAtUtc = DateTime.UtcNow
        };

        user.PasswordHash = passwordHasher.HashPassword(user, request.Password);
        dbContext.Users.Add(user);

        await using (var atomic = await BeginAtomicAsync(cancellationToken))
        {
            await dbContext.SaveChangesAsync(cancellationToken);
            await auditService.WriteAsync(
                "users.sub_created",
                "users",
                $"Additional user '{user.UserName}' created under subscription '{parent.UserName}'.",
                parentUserId,
                ipAddress,
                cancellationToken);

            await customerScopeService.SetParentSubscriptionAsync(user.Id, parentUserId, cancellationToken);
            await customerScopeService.SetSubUserSectionsAsync(user.Id, request.AllowedSections, cancellationToken);
            if (atomic is not null)
            {
                await atomic.CommitAsync(cancellationToken);
            }
        }

        return await MapSubUserAsync(user, cancellationToken);
    }

    public async Task<SubUserDto> UpdateSubUserAsync(Guid parentUserId, Guid subUserId, UpdateSubUserRequest request, string? ipAddress, CancellationToken cancellationToken = default)
    {
        using var subscriptionLease = await DatabaseLifecycle.EnterSubscriptionAsync(parentUserId, cancellationToken);
        await ReloadTrackedUserAsync(parentUserId, cancellationToken);
        await ReloadTrackedUserAsync(subUserId, cancellationToken);
        var parent = await EnsureTopLevelCustomerAsync(parentUserId, cancellationToken);
        var user = await GetOwnedSubUserAsync(parentUserId, subUserId, cancellationToken);

        var normalizedEmail = request.Email.Trim();
        var emailLookup = normalizedEmail.ToLowerInvariant();
        if (!string.Equals(user.Email, normalizedEmail, StringComparison.OrdinalIgnoreCase) &&
            await dbContext.Users.AnyAsync(candidate => (candidate.Email.ToLower() == emailLookup || candidate.UserName.ToLower() == emailLookup) && candidate.Id != subUserId, cancellationToken))
        {
            throw new InvalidOperationException("users.duplicate_email");
        }

        var passwordChanged = false;
        if (!string.IsNullOrWhiteSpace(request.Password))
        {
            // Aynı kural, aynı kaynak (PasswordPolicy) — sayının kopyası burada duruyordu.
            PasswordPolicy.Ensure(request.Password);

            user.PasswordHash = passwordHasher.HashPassword(user, request.Password);
            passwordChanged = true;

            // Parolayi BASKASI degistirdi: alt kullanicinin urettigi API anahtarlari da dusurulur.
            // Aksi halde erisimi kesilen kisi anahtariyla MCP uzerinden calismaya devam edebilirdi.
            await apiTokenService.RevokeAllForUserAsync(user.Id, cancellationToken);
        }

        user.Email = normalizedEmail;
        // Askıya alma yalnız BU login'i kapatır; paylaşılan abonelik siteleri etkilenmez (kendi kaynağı yok).
        user.IsActive = request.IsActive;
        user.UpdatedAtUtc = DateTime.UtcNow;

        await using (var atomic = await BeginAtomicAsync(cancellationToken))
        {
            await dbContext.SaveChangesAsync(cancellationToken);
            await auditService.WriteAsync(
                "users.sub_updated",
                "users",
                $"Additional user '{user.UserName}' updated under subscription '{parent.UserName}'. Active='{user.IsActive}'.",
                parentUserId,
                ipAddress,
                cancellationToken);

            await customerScopeService.SetSubUserSectionsAsync(user.Id, request.AllowedSections, cancellationToken);
            if (atomic is not null)
            {
                await atomic.CommitAsync(cancellationToken);
            }
        }

        // Parola değişikliği KAYDEDİLDİKTEN sonra bu hesabın deneme sayacı temizlenir (madde 53): kayıt başarısızsa parola
        // değişmemiştir ve sayaç korunur.
        if (passwordChanged) AccountAttemptThrottle.Reset(user.Id);

        return await MapSubUserAsync(user, cancellationToken);
    }

    public async Task DeleteSubUserAsync(Guid parentUserId, Guid subUserId, string? ipAddress, CancellationToken cancellationToken = default)
    {
        using var subscriptionLease = await DatabaseLifecycle.EnterSubscriptionAsync(parentUserId, cancellationToken);
        await ReloadTrackedUserAsync(parentUserId, cancellationToken);
        await ReloadTrackedUserAsync(subUserId, cancellationToken);
        var parent = await EnsureTopLevelCustomerAsync(parentUserId, cancellationToken);
        var user = await GetOwnedSubUserAsync(parentUserId, subUserId, cancellationToken);

        // Alt-kullanıcının kendi kaynağı yoktur (cron/DB abonelik kimliğine yazılır) → silmek güvenlidir.
        dbContext.Users.Remove(user);
        await using (var atomic = await BeginAtomicAsync(cancellationToken))
        {
            await dbContext.SaveChangesAsync(cancellationToken);
            await auditService.WriteAsync(
                "users.sub_deleted",
                "users",
                $"Additional user '{user.UserName}' deleted from subscription '{parent.UserName}'.",
                parentUserId,
                ipAddress,
                cancellationToken);
            await customerScopeService.RemoveUserAsync(subUserId, cancellationToken);
            if (atomic is not null)
            {
                await atomic.CommitAsync(cancellationToken);
            }
        }
    }

    /// <summary>Hedefin GERÇEKTEN aktörün alt-kullanıcısı olduğunu doğrular (başka aboneliğinkine dokunulamaz).</summary>
    private async Task<PanelUser> GetOwnedSubUserAsync(Guid parentUserId, Guid subUserId, CancellationToken cancellationToken)
    {
        var user = await dbContext.Users.FirstOrDefaultAsync(candidate => candidate.Id == subUserId, cancellationToken);
        if (user is null || user.Role != UserRole.Customer ||
            await customerScopeService.GetParentSubscriptionAsync(subUserId, cancellationToken) != parentUserId)
        {
            throw new InvalidOperationException("users.not_found");
        }

        return user;
    }

    private string ResolveOwnerName(Guid? ownerId, IReadOnlyDictionary<Guid, string> nameById)
        => ownerId is { } id && nameById.TryGetValue(id, out var name) ? name : string.Empty;

    private async Task<string> ResolveOwnerNameAsync(Guid? ownerId, CancellationToken cancellationToken)
    {
        if (ownerId is not { } id)
        {
            return string.Empty;
        }

        var owner = await dbContext.Users.FirstOrDefaultAsync(candidate => candidate.Id == id, cancellationToken);
        return owner?.UserName ?? string.Empty;
    }

    /// <param name="diskUsage">
    /// Kullanım VE ölçülüp ölçülemediği. Düz bir <c>long</c> DEĞİL: bu metot listedeki her satırı
    /// üreten TEK yerdir, yani "ölçüldü mü" bilgisi burada düşerse panelin bütün kullanıcı
    /// görünümünde düşer. Tipin kendisi çağıranı bu bilgiyi taşımaya ZORLAR.
    /// </param>
    private static UserSummaryDto MapUser(PanelUser user, CustomerScope scope, DiskUsage diskUsage, Guid? ownerId = null, string ownerName = "", int databaseCount = 0, Guid? parentId = null, string parentName = "")
    {
        return new UserSummaryDto
        {
            ParentUserId = parentId,
            ParentName = parentName,
            DatabaseCount = databaseCount,
            Id = user.Id,
            UserName = user.UserName,
            Email = user.Email,
            Role = user.Role.ToString(),
            PreferredLanguage = user.PreferredLanguage,
            IsActive = user.IsActive,
            IsTwoFactorEnabled = user.IsTwoFactorEnabled,
            LastLoginAtUtc = user.LastLoginAtUtc,
            // Süresi geçmiş kilidi "kilitli" göstermeyiz (AuthService de geçmiş kilide takılmaz).
            LockedUntilUtc = user.LockedUntilUtc > DateTime.UtcNow ? user.LockedUntilUtc : null,
            CreatedAtUtc = user.CreatedAtUtc,
            AssignedSites = scope.Sites.ToArray(),
            PlanId = scope.IsPlanManaged ? scope.PlanId : string.Empty,
            PlanName = scope.IsPlanManaged ? scope.PlanName : string.Empty,
            MaxSites = scope.MaxSites,
            MaxDiskMb = scope.MaxDiskMb,
            MaxDatabases = scope.MaxDatabases,
            MaxMailboxes = scope.MaxMailboxes,
            MaxScheduledTasks = scope.MaxScheduledTasks,
            DiskUsageMb = diskUsage.UsageMb,
            DiskMeasured = diskUsage.Measured,
            DiskUsageTruncatedReasonKey = diskUsage.TruncatedReasonKey,
            OwnerId = ownerId,
            OwnerName = ownerName
        };
    }
}
