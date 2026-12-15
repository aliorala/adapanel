using System.Collections;
using System.Net;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Runtime.ExceptionServices;
using System.Text;
using System.Text.RegularExpressions;
using AdaPanel.Core.Common;
using AdaPanel.Core.Dtos.Sites;
using AdaPanel.Core.Interfaces;
using AdaPanel.Infrastructure.Support;
using Microsoft.Extensions.Logging;

namespace AdaPanel.Infrastructure.Iis;

public sealed partial class WebAdministrationSiteService(
    IConcurrencyLock concurrencyLock,
    ILogger<WebAdministrationSiteService> logger) : IIisSiteService
{
    private readonly Func<IDisposable> managerFactory = CreateServerManager;
    private readonly Func<CancellationToken, Task>? ensureManagement;
    private readonly Func<string, string, CancellationToken, Task<CommandResult>> runCommand =
        (file, arguments, token) => ProcessRunner.RunAsync(file, arguments, cancellationToken: token);
    // Tests exercise the actual write/commit/read boundary with in-memory managers.
    internal WebAdministrationSiteService(IConcurrencyLock gates, ILogger<WebAdministrationSiteService> log,
        Func<IDisposable> managerFactory, Func<CancellationToken, Task>? ensureManagement = null,
        Func<string, string, CancellationToken, Task<CommandResult>>? runCommand = null) : this(gates, log)
    {
        this.managerFactory = managerFactory;
        this.ensureManagement = ensureManagement;
        if (runCommand is not null) this.runCommand = runCommand;
    }
    private const string WebAdministrationAssemblyPath = "%windir%\\System32\\inetsrv\\Microsoft.Web.Administration.dll";
    private const string ServerManagerTypeName = "Microsoft.Web.Administration.ServerManager";

    public Task<IReadOnlyCollection<SiteDto>> GetMigrationTargetSitesAsync(CancellationToken cancellationToken = default)
        => ExecuteReadAsync<IReadOnlyCollection<SiteDto>>(manager => EnumerateSites(GetSitesCollection(manager))
            .Where(site => Enumerate(GetPropertyObject(site, "Bindings")).Any(binding =>
                GetStringProperty(binding, "Protocol") is "http" or "https"))
            .Select(MapSite).ToArray(), "sites.read_failed", cancellationToken);
    // Onek ManagedAppPoolName.Prefix'ten gelir; burada IKINCI bir kopyasi TUTULMAZ. Iki dosyada
    // ayri yazilmis olmasi, WafService'in adi temizlemeden uretmesini kimseye fark ettirmemisti.

    public Task<IReadOnlyCollection<SiteDto>> GetSitesAsync(CancellationToken cancellationToken = default)
    {
        return ExecuteReadAsync<IReadOnlyCollection<SiteDto>>(serverManager =>
        {
            var sites = GetSitesCollection(serverManager);
            return MapCustomerSites(EnumerateSites(sites));
        }, "sites.read_failed", cancellationToken);
    }

    public Task<SiteDto> GetSiteAsync(string siteName, CancellationToken cancellationToken = default)
    {
        return ExecuteReadAsync(serverManager =>
        {
            var site = FindSite(GetSitesCollection(serverManager), siteName);
            return MapSite(site);
        }, "sites.read_failed", cancellationToken);
    }

    public Task<SiteDto> CreateSiteAsync(CreateSiteRequest request, CancellationToken cancellationToken = default) =>
        CreateSiteCoreAsync(request, null, cancellationToken);

    // This callback belongs to one invocation; another same-name create cannot publish its outcome to it.
    internal Task<SiteDto> CreateSiteAsync(CreateSiteRequest request, Action<SiteDto> committed,
        CancellationToken cancellationToken) => CreateSiteCoreAsync(request, committed, cancellationToken);

    private async Task<SiteDto> CreateSiteCoreAsync(CreateSiteRequest request, Action<SiteDto>? committed,
        CancellationToken cancellationToken)
    {
        await EnsureIisManagementAvailableAsync(cancellationToken);

        var site = await ExecuteWriteAsync(serverManager =>
        {
            var sites = GetSitesCollection(serverManager);
            // yeniAd: true -> ayrılmış aygıt adı ("CON", "NUL", "COM1"...) burada reddedilir.
            // Silme/okuma yollarında AYNI kontrol yapılmaz; gerekçesi NormalizeSiteName'de.
            var normalizedName = NormalizeSiteName(request.Name, yeniAd: true);

            EnsureSiteNameIsNotReserved(normalizedName, request.IsManagedInfrastructure);

            // The native commit boundary requires explicit replacement intent. Controller name
            // claims still enforce ownership; callers cannot obtain replacement by omitting them.
            var existingSite = EnumerateSites(sites).FirstOrDefault(site =>
                string.Equals(GetStringProperty(site, "Name"), normalizedName, StringComparison.OrdinalIgnoreCase));
            if (existingSite is not null)
            {
                if (request.MigrationFreshOnly) throw new AppException("migration.target_site_exists", 409, 409);
                if (!request.ReplaceExisting) throw new AppException("sites.name_exists", 409, 409);
                InvokeMethod(sites, "Remove", existingSite);
            }

            var protocol = NormalizeProtocol(request.Protocol);
            EnsureSupportedBindingProtocol(protocol);
            var ipAddress = NormalizeIpAddress(request.IpAddress);
            var hostName = NormalizeHostName(request.HostName);
            var selectedPort = ResolveAvailableBindingPort(sites, protocol, ipAddress, request.Port, hostName);
            if (request.MigrationFreshOnly && selectedPort != request.Port)
                throw new AppException("migration.target_binding_conflict", 409, 409);
            var migrationAliases = request.MigrationFreshOnly
                ? request.MigrationHostNames.Select(NormalizeHostName).Where(host => !host.Equals(hostName, StringComparison.OrdinalIgnoreCase))
                    .Distinct(StringComparer.OrdinalIgnoreCase).ToArray() : [];
            foreach (var alias in migrationAliases)
                if (string.IsNullOrWhiteSpace(alias) || ResolveAvailableBindingPort(sites, protocol, ipAddress, request.Port, alias) != request.Port)
                    throw new AppException("migration.target_binding_conflict", 409, 409);
            var bindingInformation = BuildBindingInformation(ipAddress, selectedPort, hostName);
            var physicalPath = ResolvePhysicalPath(request.PhysicalPath);
            Directory.CreateDirectory(physicalPath);
            if (!request.MigrationFreshOnly) EnsureStarterContent(physicalPath, normalizedName, hostName, selectedPort);

            var site = InvokeMethod(
                sites,
                "Add",
                normalizedName,
                protocol,
                bindingInformation,
                physicalPath);

            foreach (var alias in migrationAliases)
                InvokeMethod(GetPropertyObject(site, "Bindings"), "Add", BuildBindingInformation(ipAddress, selectedPort, alias), protocol);

            var appPoolName = string.IsNullOrWhiteSpace(request.ApplicationPoolName)
                ? BuildManagedPoolName(normalizedName)
                : request.ApplicationPoolName.Trim();

            EnsureApplicationPool(serverManager, appPoolName);
            SetSiteDefaults(site, request.AutoStart, appPoolName);
            EnsureTrafficLogField(site, normalizedName, SiteLogFields.ReadCentralMode(serverManager));

            return new SiteDto
            {
                Id = 0, // Assigned by IIS when the configuration is committed; measured below.
                Name = normalizedName,
                State = request.AutoStart ? "Started" : "Stopped",
                AutoStart = request.AutoStart,
                PhysicalPath = physicalPath,
                ApplicationRootPath = ResolveApplicationRootPath(physicalPath),
                ApplicationPoolName = appPoolName,
                Bindings =
                [
                    new SiteBindingDto
                    {
                        Protocol = protocol,
                        HostName = hostName,
                        IpAddress = ipAddress,
                        Port = selectedPort,
                        BindingInformation = bindingInformation
                    }
                ]
            };
        }, "sites.write_failed", cancellationToken, request.Name, SiteMutationGuard.MutationKind.Create, afterCommit: draft =>
        {
            var measured = ReadCreatedSite(draft);
            committed?.Invoke(measured);
            return measured;
        });

        var firewallPort = site.Bindings.FirstOrDefault()?.Port is > 0
            ? site.Bindings.First().Port
            : request.Port;
        await EnsureFirewallRuleAsync(site.Name, firewallPort, cancellationToken);
        return site;
    }

    public Task<string> GetTrafficLogStateAsync(string siteName, CancellationToken cancellationToken = default)
    {
        return ExecuteReadAsync(
            serverManager => SiteLogFields.Read(FindSite(GetSitesCollection(serverManager), siteName), SiteLogFields.ReadCentralMode(serverManager)).ToString(),
            "sites.read_failed", cancellationToken);
    }

    /// <summary>
    /// YENİ sitede günlüğe <c>sc-bytes</c> eklenir; yoksa trafik kotası bu siteyi hiç ölçemez. Sitenin
    /// OLUŞMASINI engellemez (alan sonradan açılabilir) ama başarısızlık günlüğe yazılır ve ölçüm
    /// "ölçülemedi" olarak yüzeye çıkar. VAR OLAN sitelere bu yoldan dokunulmaz (bkz. EnableTrafficLogFieldAsync).
    /// </summary>
    private void EnsureTrafficLogField(object site, string siteName, string? centralMode)
    {
        try
        {
            SiteLogFields.EnsureBytesSent(site, centralMode);
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            logger.LogWarning(exception, "Yeni sitede günlük alanı (sc-bytes) açılamadı: {Site}. Trafik ölçümü 'ölçülemedi' olabilir.", siteName);
        }
    }

    /// <summary>
    /// VAR OLAN sitenin günlüğüne <c>sc-bytes</c> ekler (yönetici onarım düğmesi). Kendiliğinden ÇAĞRILMAZ.
    /// Günlük kapalıysa ya da W3C değilse değişiklik yapılmaz ve sebebi sonuçta söylenir.
    /// </summary>
    public Task<SiteLogFieldRepairResult> EnableTrafficLogFieldAsync(string siteName, CancellationToken cancellationToken = default)
    {
        return ExecuteWriteAsync(serverManager =>
        {
            var site = FindSite(GetSitesCollection(serverManager), siteName);
            var central = SiteLogFields.ReadCentralMode(serverManager);
            var before = SiteLogFields.Read(site, central);
            var changed = SiteLogFields.EnsureBytesSent(site, central);
            return new SiteLogFieldRepairResult(siteName, before.ToString(), changed);
        }, "sites.write_failed", cancellationToken);
    }

    private SiteDto ReadCreatedSite(SiteDto created)
    {
        // ExecuteWriteAsync still owns IIS here. A fresh manager measures the committed
        // automatic ID and paths without admitting a same-name replacement between them.
        using var manager = managerFactory();
        return MapSite(FindSite(GetSitesCollection(manager), created.Name));
    }

    public Task<SiteDto> UpdatePhysicalPathAsync(
        string siteName,
        string physicalPath,
        CancellationToken cancellationToken = default)
    {
        return ExecuteWriteAsync(manager => WritePhysicalPath(manager, siteName, physicalPath),
            "sites.write_failed", cancellationToken, siteName, SiteMutationGuard.MutationKind.IdentityChange,
            ReadCreatedSite);
    }

    internal Task<SiteMutationGuard.PinnedSite> UpdatePhysicalPathAndReserveAsync(
        SiteMutationGuard.Target target, string physicalPath,
        Func<SiteDto, CancellationToken, Task> beforeMutation, CancellationToken token) =>
        target.ChangeIdentityAsync(current => ExecuteWriteCore(
            manager => WritePhysicalPath(manager, current.Name, physicalPath), "sites.write_failed", token,
            ReadCreatedSite), beforeMutation, token);

    private SiteDto WritePhysicalPath(object manager, string siteName, string physicalPath)
    {
        var site = FindSite(GetSitesCollection(manager), siteName);
        var resolvedPath = ResolvePhysicalPath(physicalPath);
        Directory.CreateDirectory(resolvedPath);
        var rootApplication = GetRootApplication(site);
        var rootVirtualDirectory = GetRootVirtualDirectory(rootApplication);
        SetPropertyValue(rootVirtualDirectory, "PhysicalPath", resolvedPath);
        return MapSite(site);
    }

    public async Task DeleteSiteAsync(string siteName, CancellationToken cancellationToken = default)
    {
        // Portlar site KALDIRILMADAN ÖNCE okunur: sonrasında bağlama bilgisi kaybolur ve hangi
        // kuralın silineceği bilinemez. Kuralın kendisi yazma işleminden SONRA kaldırılır --
        // netsh bir dış süreçtir, IIS yazma bloğunun içine sokmak kilidi gereksiz uzatırdı.
        var kuralPortlari = new List<int>();

        await ExecuteWriteAsync<object?>(serverManager =>
        {
            var sites = GetSitesCollection(serverManager);
            // Silme idempotent: site zaten yoksa (önceki silme/uninstall kalıntısı) hata
            // fırlatma, başarı say.
            var normalizedName = NormalizeSiteName(siteName);
            var site = EnumerateSites(sites).FirstOrDefault(s =>
                string.Equals(GetStringProperty(s, "Name"), normalizedName, StringComparison.OrdinalIgnoreCase));
            if (site is null)
            {
                return null;
            }
            var rootApplication = GetRootApplication(site);
            var appPoolName = GetStringProperty(rootApplication, "ApplicationPoolName");

            kuralPortlari.AddRange(MapSite(site).Bindings.Select(binding => binding.Port));

            InvokeMethod(sites, "Remove", site);

            if (IsManagedAppPool(appPoolName) && CountSitesUsingApplicationPool(sites, appPoolName) == 0)
            {
                var pools = GetPropertyObject(serverManager, "ApplicationPools");
                var pool = FindByName(pools, appPoolName);
                if (pool is not null)
                {
                    InvokeMethod(pools, "Remove", pool);
                }
            }

            return null;
        }, "sites.write_failed", cancellationToken, siteName);

        await RemoveFirewallRulesAsync(siteName, kuralPortlari, cancellationToken);
    }

    // H1-11: IIS'te "Start"/"Stop" yalnız çalışma anındaki durumu değiştirir; sunucu yeniden başlayınca
    // serverAutoStart=true olan durdurulmuş site (ödemeyen müşterinin askıdaki sitesi dahil) yeniden açılırdı.
    // Bu yüzden önce kalıcı ayar yazılır (yazılamazsa hata verir, başlat/durdur denenmez), sonra çalışma durumu değişir.
    public async Task<SiteDto> StartSiteAsync(string siteName, CancellationToken cancellationToken = default)
    {
        await SetSiteAutoStartAsync(siteName, true, cancellationToken);
        return await ExecuteWriteAsync(serverManager =>
        {
            var site = FindSite(GetSitesCollection(serverManager), siteName);
            InvokeMethod(site, "Start");
            return MapSite(site);
        }, "sites.write_failed", cancellationToken);
    }

    public Task<SiteDto> SetSiteAutoStartAsync(string siteName, bool autoStart, CancellationToken cancellationToken = default)
    {
        return ExecuteWriteAsync(serverManager =>
        {
            var site = FindSite(GetSitesCollection(serverManager), siteName);
            SetPropertyValue(site, "ServerAutoStart", autoStart);
            return MapSite(site);
        }, "sites.write_failed", cancellationToken);
    }

    public async Task<SiteDto> StopSiteAsync(string siteName, CancellationToken cancellationToken = default)
    {
        var previousAutoStart = (await ExecuteReadAsync(manager => MapSite(FindSite(GetSitesCollection(manager), siteName)),
            "sites.read_failed", cancellationToken)).AutoStart;
        await SetSiteAutoStartAsync(siteName, false, cancellationToken);
        try
        {
            return await ExecuteWriteAsync(serverManager =>
            {
                var site = FindSite(GetSitesCollection(serverManager), siteName);
                InvokeMethod(site, "Stop");
                return MapSite(site);
            }, "sites.write_failed", cancellationToken);
        }
        catch
        {
            // Durdurma düştü: site hâlâ çalışıyor; kalıcı ayar "kapalı" kalırsa yeniden başlatmada sessizce kapanırdı.
            try { await SetSiteAutoStartAsync(siteName, previousAutoStart, CancellationToken.None); }
            catch (Exception restoreFailure) { logger.LogError(restoreFailure, "Stop failed and previous serverAutoStart could not be restored for {Site}.", siteName); }
            throw;
        }
    }

    public Task<SiteDto> AddBindingAsync(string siteName, SiteBindingRequest request, CancellationToken cancellationToken = default)
    {
        return ExecuteWriteAsync(serverManager =>
        {
            var site = FindSite(GetSitesCollection(serverManager), siteName);
            var protocol = NormalizeProtocol(request.Protocol);
            EnsureSupportedBindingProtocol(protocol);
            var bindingInformation = BuildBindingInformation(
                NormalizeIpAddress(request.IpAddress),
                request.Port,
                NormalizeHostName(request.HostName));

            var bindings = GetPropertyObject(site, "Bindings");
            var bindingExists = Enumerate(bindings).Any(binding =>
                string.Equals(GetStringProperty(binding, "Protocol"), protocol, StringComparison.OrdinalIgnoreCase) &&
                string.Equals(GetStringProperty(binding, "BindingInformation"), bindingInformation, StringComparison.OrdinalIgnoreCase));

            if (bindingExists)
            {
                throw new AppException("sites.binding_already_exists", 409, 409);
            }

            // BAŞKA SİTENİN bağlamasıyla çakışma (aynı protokol + port + host + adres): IIS yapılandırmaya iki kez
            // yazılmasına izin verir ama ikinci site BAŞLAMAZ. Eskiden yalnız aynı sitenin kendi bağlamaları bakılıyordu.
            EnsureNoForeignBindingConflict(GetSitesCollection(serverManager), GetStringProperty(site, "Name"), protocol,
                NormalizeIpAddress(request.IpAddress), request.Port, NormalizeHostName(request.HostName));

            InvokeMethod(bindings, "Add", bindingInformation, protocol);
            return MapSite(site);
        }, "sites.write_failed", cancellationToken);
    }

    public Task<SiteDto> RemoveBindingAsync(string siteName, RemoveSiteBindingRequest request, CancellationToken cancellationToken = default)
    {
        return ExecuteWriteAsync(serverManager =>
        {
            var site = FindSite(GetSitesCollection(serverManager), siteName);
            var protocol = NormalizeProtocol(request.Protocol);
            var bindingInformation = BuildBindingInformation(
                NormalizeIpAddress(request.IpAddress),
                request.Port,
                NormalizeHostName(request.HostName));

            var bindings = GetPropertyObject(site, "Bindings");
            var binding = Enumerate(bindings).FirstOrDefault(item =>
                string.Equals(GetStringProperty(item, "Protocol"), protocol, StringComparison.OrdinalIgnoreCase) &&
                string.Equals(GetStringProperty(item, "BindingInformation"), bindingInformation, StringComparison.OrdinalIgnoreCase));

            if (binding is null)
            {
                throw new AppException("sites.binding_not_found", 404, 404);
            }

            InvokeMethod(bindings, "Remove", binding);
            return MapSite(site);
        }, "sites.write_failed", cancellationToken);
    }

    public Task<IReadOnlyCollection<SiteDto>> ImportExistingSitesAsync(CancellationToken cancellationToken = default)
    {
        return GetSitesAsync(cancellationToken);
    }

    private Task<T> ExecuteReadAsync<T>(Func<object, T> operation, string fallbackMessageKey, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();

        for (var attempt = 0; attempt < 2; attempt += 1)
        {
            try
            {
                using var serverManager = managerFactory();
                return Task.FromResult(operation(serverManager));
            }
            catch (AppException)
            {
                throw;
            }
            catch (Exception exception) when (attempt == 0 && IsStaleIisObjectException(exception))
            {
                logger.LogWarning(
                    exception,
                    "IIS returned a stale configuration object. Retrying the read with a fresh ServerManager.");
            }
            catch (Exception exception)
            {
                var mappedException = MapIisException(exception, fallbackMessageKey);
                logger.LogError(
                    exception,
                    "IIS read operation failed. MappedMessageKey={MessageKey}",
                    mappedException.MessageKey);
                throw mappedException;
            }
        }

        throw new AppException(fallbackMessageKey, 500, 500);
    }

    private Task<T> ExecuteWriteAsync<T>(Func<object, T> operation, string fallbackMessageKey, CancellationToken cancellationToken,
        string? mutationName = null, SiteMutationGuard.MutationKind mutation = SiteMutationGuard.MutationKind.Delete,
        Func<T, T>? afterCommit = null)
    {
        Task<T> Write() => ExecuteWriteCore(operation, fallbackMessageKey, cancellationToken, afterCommit);
        return mutationName is null
            ? concurrencyLock.RunExclusiveAsync(Write, cancellationToken)
            : SiteMutationGuard.RunMutationAsync(concurrencyLock, mutationName, mutation, Write, cancellationToken);
    }

    private Task<T> ExecuteWriteCore<T>(Func<object, T> operation, string fallbackMessageKey,
        CancellationToken cancellationToken, Func<T, T>? afterCommit)
    {
        cancellationToken.ThrowIfCancellationRequested();
        try
        {
            using var serverManager = managerFactory();
            var result = operation(serverManager);
            InvokeMethod(serverManager, "CommitChanges");
            return Task.FromResult(afterCommit is null ? result : afterCommit(result));
        }
        catch (OperationCanceledException) { throw; }
        catch (AppException) { throw; }
        catch (Exception exception)
        {
            var mappedException = MapIisException(exception, fallbackMessageKey);
            logger.LogError(exception, "IIS write operation failed. MappedMessageKey={MessageKey}", mappedException.MessageKey);
            throw mappedException;
        }
    }

    private static IDisposable CreateServerManager()
    {
        var assemblyPath = Environment.ExpandEnvironmentVariables(WebAdministrationAssemblyPath);
        if (!File.Exists(assemblyPath))
        {
            throw new AppException("sites.iis_not_available", 503, 503);
        }

        var assembly = Assembly.LoadFrom(assemblyPath);
        var serverManagerType = assembly.GetType(ServerManagerTypeName)
            ?? throw new AppException("sites.iis_not_available", 503, 503);

        return Activator.CreateInstance(serverManagerType) as IDisposable
            ?? throw new AppException("sites.iis_not_available", 503, 503);
    }

    private async Task EnsureIisManagementAvailableAsync(CancellationToken cancellationToken)
    {
        if (ensureManagement is not null)
        {
            await ensureManagement(cancellationToken);
            return;
        }
        var assemblyPath = Environment.ExpandEnvironmentVariables(WebAdministrationAssemblyPath);
        if (File.Exists(assemblyPath))
        {
            return;
        }

        var scriptPath = Path.Combine(AppContext.BaseDirectory, "scripts", "enable-iis-features.ps1");
        if (!File.Exists(scriptPath))
        {
            logger.LogWarning("IIS management assembly is missing and setup script was not found at {ScriptPath}.", scriptPath);
            throw new AppException("sites.iis_install_required", 503, 503);
        }

        logger.LogInformation("IIS management features are missing. Running the bundled IIS preparation script.");
        var result = await runCommand(
            "powershell.exe",
            $"-NoProfile -ExecutionPolicy Bypass -File \"{scriptPath}\"",
            cancellationToken);

        if (!result.Success || !File.Exists(assemblyPath))
        {
            logger.LogError(
                "IIS feature preparation failed. Exit code {ExitCode}. Error: {Error}",
                result.ExitCode,
                result.StandardError);
            throw new AppException("sites.iis_install_required", 503, 503);
        }
    }

    private static void EnsureStarterContent(string physicalPath, string siteName, string hostName, int port)
    {
        // Klasörde zaten içerik varsa (örn. phpMyAdmin/Adminer veya kullanıcı dosyaları)
        // başlangıç sayfası YAZMA; aksi halde index.html, uygulamanın gerçek index.php'sini
        // gölgeler ve site placeholder gösterir.
        if (Directory.Exists(physicalPath) && Directory.EnumerateFileSystemEntries(physicalPath).Any())
        {
            return;
        }

        var indexPath = Path.Combine(physicalPath, "index.html");
        if (File.Exists(indexPath))
        {
            return;
        }

        // ICERIK AYRI BIR SINIFTA: sayfa HERKESE ACIKTIR ve icinde ne oldugu bir guvenlik
        // kararidir (sunucudaki fiziksel yol yazilmaz, dis kaynak kullanilmaz). Gerekce ve
        // sinirlar StarterPage'de yazili; orada IIS olmadan sinanabiliyor.
        var html = StarterPage.Render(siteName, hostName, port);
        File.WriteAllText(indexPath, html, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));
    }

    /// <summary>
    /// Sitenin gelen bağlantı kuralını var eder. ADI GEREĞİ İDEMPOTENTTİR — ve eskiden değildi.
    /// </summary>
    /// <remarks>
    /// <para>
    /// <b>ÖLÇÜLDÜ (canlı kurulumda):</b> eski hâli doğrudan <c>netsh ... add rule</c> çağırıyordu.
    /// <c>netsh add</c>, aynı adlı bir kural zaten varsa onu güncellemez — <b>yenisini ekler</b>.
    /// Yani her çağrıda bir kopya birikiyordu; kurulu panelde
    /// <c>AdaPanel Site AdaPanel.WebDb.PhpMyAdmin TCP 8896</c> Windows'ta İKİ KEZ kayıtlıydı.
    /// Metodun adı "ensure" diyordu, davranışı "append"ti.
    /// </para>
    /// <para>
    /// Doğru kalıp deponun kendi <c>FirewallService</c>'inde ZATEN vardı (önce
    /// <c>Remove-NetFirewallRule</c>, sonra <c>New-NetFirewallRule</c>) — bu kardeş yola
    /// uygulanmamıştı. Bu depoda tekrar eden sınıf: düzeltme bir yola konur, kardeşi sessizce
    /// eski hâlde kalır.
    /// </para>
    /// <para>
    /// Silme başarısızlığı YOK SAYILIR: eşleşen kural yoksa <c>netsh delete</c> sıfırdan farklı
    /// döner ve bu BEKLENEN durumdur (ilk kurulum). Sonucu hata saymak, ilk kurulumu gürültüye
    /// boğardı.
    /// </para>
    /// </remarks>
    private async Task EnsureFirewallRuleAsync(string siteName, int port, CancellationToken cancellationToken)
    {
        var ruleName = SiteFirewallRuleName.For(siteName, port);

        await runCommand(
            "netsh.exe",
            $"advfirewall firewall delete rule name=\"{ruleName}\"",
            cancellationToken);

        var result = await runCommand(
            "netsh.exe",
            $"advfirewall firewall add rule name=\"{ruleName}\" dir=in action=allow protocol=TCP localport={port}",
            cancellationToken);

        if (!result.Success)
        {
            logger.LogWarning(
                "Site {SiteName} was created, but its firewall rule could not be added. Error: {Error}",
                siteName,
                result.StandardError);
        }
    }

    /// <summary>
    /// Sitenin güvenlik duvarı kurallarını kaldırır (site silinirken).
    /// </summary>
    /// <remarks>
    /// <b>ÖLÇÜLDÜ:</b> silme yolu güvenlik duvarına HİÇ dokunmuyordu. Kurulu panelde, aylar önce
    /// silinmiş <c>alioral.xyz</c> sitesinin <c>TCP 80</c> kuralı hâlâ duruyordu — yani panel
    /// "site silindi" derken sunucuda o portu açık bırakan bir kural kalıyordu.
    /// <para>
    /// EN İYİ ÇABA: kural kaldırılamazsa silme geri alınmaz (site zaten gitti), ama SESSİZ de
    /// geçilmez — hangi kuralın kaldığı günlüğe yazılır.
    /// </para>
    /// </remarks>
    private async Task RemoveFirewallRulesAsync(string siteName, IEnumerable<int> ports, CancellationToken cancellationToken)
    {
        foreach (var port in ports.Distinct())
        {
            var ruleName = SiteFirewallRuleName.For(siteName, port);
            var result = await runCommand(
                "netsh.exe",
                $"advfirewall firewall delete rule name=\"{ruleName}\"",
                cancellationToken);

            if (!result.Success)
            {
                logger.LogWarning(
                    "Site {SiteName} was deleted, but its firewall rule '{RuleName}' could not be removed; the port may stay open.",
                    siteName,
                    ruleName);
            }
        }
    }

    private static object GetSitesCollection(object serverManager)
    {
        return GetPropertyObject(serverManager, "Sites");
    }

    private static IEnumerable<object> EnumerateSites(object sitesCollection)
    {
        return Enumerate(sitesCollection);
    }

    internal SiteDto MapSite(object site)
    {
        var id = ReadSiteValue(site, "Id", () => GetLongProperty(site, "Id"), 0L);
        var name = ReadSiteValue(site, "Name", () => GetStringProperty(site, "Name"), string.Empty);
        if (string.IsNullOrWhiteSpace(name))
        {
            name = id > 0 ? $"IIS Site {id}" : "Unknown IIS Site";
        }

        var autoStart = ReadSiteValue(
            site,
            "ServerAutoStart",
            () => GetBoolProperty(site, "ServerAutoStart"),
            false);
        var state = ReadSiteValue(
            site,
            "State",
            () => GetPropertyObject(site, "State").ToString() ?? "Unknown",
            "Unknown");

        var bindings = ReadSiteValue(
                site,
                "Bindings",
                () => Enumerate(GetPropertyObject(site, "Bindings"))
                    .Select(binding => ReadBinding(binding, name))
                    .Where(binding => binding is not null)
                    .Cast<SiteBindingDto>()
                    .ToArray(),
                [])
            .OrderBy(binding => binding.Protocol, StringComparer.OrdinalIgnoreCase)
            .ThenBy(binding => binding.Port)
            .ThenBy(binding => binding.HostName, StringComparer.OrdinalIgnoreCase)
            .ToArray();

        var rootApplication = ReadSiteValue<object?>(
            site,
            "Applications",
            () => GetRootApplication(site),
            null);
        var rootVirtualDirectory = rootApplication is null
            ? null
            : ReadSiteValue<object?>(
                site,
                "VirtualDirectories",
                () => GetRootVirtualDirectory(rootApplication),
                null);

        var physicalPath = rootVirtualDirectory is null
            ? string.Empty
            : ReadSiteValue(
                site,
                "PhysicalPath",
                () => GetStringProperty(rootVirtualDirectory, "PhysicalPath"),
                string.Empty);
        var applicationPoolName = rootApplication is null
            ? string.Empty
            : ReadSiteValue(
                site,
                "ApplicationPoolName",
                () => GetStringProperty(rootApplication, "ApplicationPoolName"),
                string.Empty);
        return new SiteDto
        {
            Id = id,
            Name = name,
            State = state,
            AutoStart = autoStart,
            PhysicalPath = physicalPath,
            ApplicationRootPath = string.IsNullOrWhiteSpace(physicalPath)
                ? string.Empty
                : ReadSiteValue(
                    site,
                    "ApplicationRootPath",
                    () => ResolveApplicationRootPath(physicalPath),
                    physicalPath),
            ApplicationPoolName = applicationPoolName,
            Bindings = bindings
        };
    }

    private SiteBindingDto? ReadBinding(object binding, string siteName)
    {
        try
        {
            return MapBinding(binding);
        }
        catch (Exception exception) when (IsRecoverableIisReadException(exception))
        {
            logger.LogWarning(
                exception,
                "An IIS binding for site {SiteName} could not be read and was skipped.",
                siteName);
            return null;
        }
    }

    private T ReadSiteValue<T>(object site, string propertyName, Func<T> reader, T fallback)
    {
        try
        {
            return reader();
        }
        catch (Exception exception) when (IsRecoverableIisReadException(exception))
        {
            logger.LogWarning(
                exception,
                "IIS site property {PropertyName} could not be read from {SiteType}; using a safe fallback.",
                propertyName,
                site.GetType().FullName);
            return fallback;
        }
    }

    /// <summary>
    /// Belge kökü <c>...\public</c> ise gerçek uygulama kökü bir seviye YUKARIDADIR (Laravel kalıbı).
    /// </summary>
    /// <remarks>
    /// <para>
    /// <b>DİKKAT — bu değer YIKICI bir işlemde kullanılıyor:</b> cascade silme önce uygulama kökünü
    /// siler. Yani buradaki "bir seviye yukarı" kararı, bir klasörün TAMAMININ silinmesi anlamına
    /// gelir. Denetimde (Y8) tam olarak bu ölçüldü: kanıt yalnızca "klasörün adı <c>public</c>"tı.
    /// </para>
    /// <para>
    /// İki kanıt zaten aranıyordu (<c>artisan</c> + <c>composer.json</c>) ama bir üçüncüsü eksikti:
    /// üst klasörün BİR SİTE KÖKÜ olmaması. Belge kökü <c>C:\inetpub\wwwroot\public</c> olan bir
    /// sitede (kimse engellemiyordu) üst klasör <c>C:\inetpub\wwwroot</c> çıkıyor — yani bütün
    /// sitelerin kökü — ve cascade onu silmeye çalışıyordu. Artık üst klasör
    /// <see cref="SiteDeletionPathGuard.IsUsableApplicationRoot"/> kapısından geçmek zorunda:
    /// sistem klasörü, ağ paylaşımı ya da bilinen bir site kökü ise YÜKSELME YAPILMAZ ve belge kökü
    /// olduğu gibi kalır (güvenli varsayılan: eksik silmek, fazla silmekten iyidir).
    /// </para>
    /// </remarks>
    internal static string ResolveApplicationRootPath(string physicalPath)
    {
        var resolvedPath = Path.GetFullPath(Environment.ExpandEnvironmentVariables(physicalPath));
        if (!string.Equals(Path.GetFileName(resolvedPath), "public", StringComparison.OrdinalIgnoreCase))
        {
            return resolvedPath;
        }

        var parent = Directory.GetParent(resolvedPath)?.FullName;
        if (string.IsNullOrWhiteSpace(parent) ||
            !File.Exists(Path.Combine(parent, "artisan")) ||
            !File.Exists(Path.Combine(parent, "composer.json")))
        {
            return resolvedPath;
        }

        return SiteDeletionPathGuard.IsUsableApplicationRoot(parent, ApplicationRootPolicy)
            ? parent
            : resolvedPath;
    }

    /// <summary>
    /// Uygulama kökü yükseltmesinin yasak listesi. Panel tercihleri burada okunamaz (bu sınıf IIS'in
    /// salt-okuma yolu ve her site eşlemesinde çalışır), bu yüzden İŞLETİM SİSTEMİNDEN ölçülen
    /// yollar kullanılır; IIS'in kendi site kökü de bilinen kök olarak eklenir.
    /// </summary>
    private static readonly SiteDeletionPathPolicy ApplicationRootPolicy = new()
    {
        ForbiddenSubtrees = SiteDeletionPathGuard.SystemForbiddenSubtrees(),
        ForbiddenContainers = SiteDeletionPathGuard.SystemForbiddenContainers(),
        KnownSiteRoots = [SiteDeletionPathGuard.DefaultIisSiteRoot()]
    };

    private static SiteBindingDto MapBinding(object binding)
    {
        var bindingInformation = GetStringProperty(binding, "BindingInformation");
        var (ipAddress, port, hostName) = ParseBindingInformation(bindingInformation);

        return new SiteBindingDto
        {
            Protocol = GetStringProperty(binding, "Protocol"),
            HostName = hostName,
            IpAddress = ipAddress,
            Port = port,
            BindingInformation = bindingInformation
        };
    }

    private static object GetRootApplication(object site)
    {
        var applications = GetPropertyObject(site, "Applications");
        return Enumerate(applications).FirstOrDefault(application =>
                   string.Equals(GetStringProperty(application, "Path"), "/", StringComparison.OrdinalIgnoreCase))
               ?? Enumerate(applications).First();
    }

    private static object GetRootVirtualDirectory(object application)
    {
        var virtualDirectories = GetPropertyObject(application, "VirtualDirectories");
        return Enumerate(virtualDirectories).FirstOrDefault(directory =>
                   string.Equals(GetStringProperty(directory, "Path"), "/", StringComparison.OrdinalIgnoreCase))
               ?? Enumerate(virtualDirectories).First();
    }

    // AdaPanel'in iç/altyapı IIS siteleri (FTP, phpMyAdmin/Adminer, MailEnable web arayüzleri,
    // IIS varsayılan sitesi). profesyonel paneller gibi: bunlar kullanıcının web sitesi listesinde GÖRÜNMEZ.
    private static readonly HashSet<string> SystemSiteNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "Default Web Site",
        "AdaPanel FTP",
        "AdaPanel.Webmail",
        "AdaPanel.WebDb.PhpMyAdmin",
        "AdaPanel.WebDb.Adminer"
    };

    // DİKKAT: burada bir alan adıyla ÇAKIŞABİLEN önek KULLANMA. Eskiden "AdaPanel." öneki vardı ve
    // "adapanel.host" gibi gerçek bir müşteri sitesini de dahili sayıp site listesinden GİZLİYORDU.
    // Bu yüzden önekler ya boşluk içerir (alan adında olamaz) ya da tam ad kümesine taşındı.
    private static readonly string[] SystemSitePrefixes =
    {
        "AdaPanel.WebDb.",  // AdaPanel.WebDb.PhpMyAdmin, AdaPanel.WebDb.Adminer (gelecek varyantlar)
        "AdaPanel FTP",     // boşluklu: alan adı olamaz
        "MailEnable "       // MailEnable WebAdmin, MailEnable WebMail (boşluklu)
    };

    private const string InternalSiteNamePrefix = "AdaPanel.";

    private static bool IsKnownSystemSiteName(string name) => SystemSiteNames.Contains(name) ||
        SystemSitePrefixes.Any(prefix => name.StartsWith(prefix, StringComparison.OrdinalIgnoreCase));

    // FTP siteleri HTTP State sorgusunu desteklemez; dahili siteleri eşlemeden önce ayır.
    internal IReadOnlyCollection<SiteDto> MapCustomerSites(IEnumerable<object> sites) => sites
        .Where(site => !IsKnownSystemSiteName(ReadSiteValue(site, "Name", () => GetStringProperty(site, "Name"), string.Empty)))
        .Select(MapSite)
        .Where(site => !IsSystemSite(site))
        .OrderBy(site => site.Name, StringComparer.OrdinalIgnoreCase)
        .ToArray();

    internal static bool IsSystemSite(SiteDto site)
    {
        var name = site.Name;
        if (string.IsNullOrWhiteSpace(name))
        {
            return false;
        }

        if (IsKnownSystemSiteName(name))
        {
            return true;
        }

        // Geleceğe dönük: panelin sonradan ekleyeceği "AdaPanel.<Bileşen>" siteleri de gizlenmeli,
        // ama bu ASLA "adapanel.host" gibi gerçek bir müşteri alan adını yakalamamalı. Ayırt edici
        // ölçüt binding'dir: müşteri sitesi kendi adına (ya da alt alan adına) bağlıdır; dahili
        // servis siteleri kendi adına bağlanmaz (AdaPanel.Webmail -> *:8899 ve webmail.<alan>).
        if (name.StartsWith(InternalSiteNamePrefix, StringComparison.OrdinalIgnoreCase) &&
            !site.Bindings.Any(binding =>
                string.Equals(binding.HostName, name, StringComparison.OrdinalIgnoreCase) ||
                binding.HostName.EndsWith("." + name, StringComparison.OrdinalIgnoreCase)))
        {
            return true;
        }

        // Gerçek bir alan adına (public binding) sahip OLMAYAN, yalnızca
        // loopback'e bağlı siteler dahili servislerdir (yönetim panelleri, webmail, db araçları).
        // Kullanıcının eklediği siteler her zaman bir hostname binding'i taşır.
        if (site.Bindings.Count > 0 && site.Bindings.All(IsLoopbackBinding))
        {
            return true;
        }

        return false;
    }

    private static bool IsLoopbackBinding(SiteBindingDto binding)
    {
        if (string.Equals(binding.HostName, "localhost", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        var ip = binding.BindingInformation.Split(':').FirstOrDefault() ?? string.Empty;
        return ip is "127.0.0.1" or "::1";
    }

    private static object FindSite(object sitesCollection, string siteName)
    {
        var normalizedName = NormalizeSiteName(siteName);
        return EnumerateSites(sitesCollection).FirstOrDefault(site =>
                   string.Equals(GetStringProperty(site, "Name"), normalizedName, StringComparison.OrdinalIgnoreCase))
               ?? throw new AppException("sites.site_not_found", 404, 404);
    }

    private static object? FindByName(object collection, string name)
    {
        return Enumerate(collection).FirstOrDefault(item =>
            string.Equals(GetStringProperty(item, "Name"), name, StringComparison.OrdinalIgnoreCase));
    }

    private static void SetSiteDefaults(object site, bool autoStart, string applicationPoolName)
    {
        SetPropertyValue(site, "ServerAutoStart", autoStart);
        var rootApplication = GetRootApplication(site);
        SetPropertyValue(rootApplication, "ApplicationPoolName", applicationPoolName);
    }

    private static void EnsureApplicationPool(object serverManager, string applicationPoolName)
    {
        var pools = GetPropertyObject(serverManager, "ApplicationPools");
        if (FindByName(pools, applicationPoolName) is not null)
        {
            return;
        }

        var pool = InvokeMethod(pools, "Add", applicationPoolName);
        SetPropertyValue(pool, "AutoStart", true);
        SetPropertyValue(pool, "ManagedRuntimeVersion", string.Empty);
    }

    private static int CountSitesUsingApplicationPool(object sitesCollection, string applicationPoolName)
    {
        return EnumerateSites(sitesCollection)
            .Count(site =>
            {
                var rootApplication = GetRootApplication(site);
                return string.Equals(
                    GetStringProperty(rootApplication, "ApplicationPoolName"),
                    applicationPoolName,
                    StringComparison.OrdinalIgnoreCase);
            });
    }

    private static string ResolvePhysicalPath(string physicalPath)
    {
        var expandedPath = Environment.ExpandEnvironmentVariables(physicalPath.Trim());
        if (string.IsNullOrWhiteSpace(expandedPath))
        {
            throw new AppException("sites.invalid_physical_path", 400, 400);
        }

        return Path.GetFullPath(expandedPath);
    }

    /// <summary>
    /// Site adını kırpar ve doğrular.
    /// </summary>
    /// <param name="yeniAd">
    /// İstek YENİ bir ad koyuyor mu? Yalnız o durumda Windows'un AYRILMIŞ AYGIT ADLARI reddedilir.
    /// </param>
    /// <remarks>
    /// <para>
    /// <b>Neden aygıt adı reddediliyor:</b> "CON", "NUL", "COM1" gibi adlar IIS'te site adı olarak
    /// kabul edilir ama diskte klasör/dosya adı OLAMAZ. Panelin site adından yol türeten her
    /// özelliği (yedek klasörü, zamanlanmış görev günlüğü, SEO raporu, Git ayar dosyası) o siteyi
    /// sert hatayla düşürüyordu. Kullanıcıya "bu ad kullanılamaz" demek, siteyi açtırıp sonra dört
    /// ayrı yerde açıklanamayan hata göstermekten iyidir.
    /// </para>
    /// <para>
    /// <b>Neden yalnız YENİ adda, neden okuma/silmede DEĞİL:</b> bu kural konmadan önce açılmış
    /// "CON" adlı bir site sunucularda GERÇEKTEN olabilir. Kontrol her yolda çalışsaydı o site
    /// panelden görüntülenemez ve — asıl kötüsü — SİLİNEMEZ olurdu: kullanıcı, kurtulmak istediği
    /// bozuk siteye kilitlenirdi. Bu yüzden kapı yalnızca yeni ad üretilen yerde (site oluşturma)
    /// kapanır; var olan artığın temizlenme yolu açık kalır.
    /// </para>
    /// <para>
    /// internal: kuralın İKİ kipi (yeni ad / var olan ad) IIS olmadan da doğrulanabilsin diye.
    /// </para>
    /// </remarks>
    internal static string NormalizeSiteName(string siteName, bool yeniAd = false)
    {
        var normalized = siteName.Trim();
        if (string.IsNullOrWhiteSpace(normalized))
        {
            throw new AppException("sites.invalid_name", 400, 400);
        }

        if (yeniAd && WindowsReservedNames.IsReserved(normalized))
        {
            throw new AppException("sites.reserved_device_name", 400, 400);
        }

        return normalized;
    }

    /// <summary>"AdaPanel." öneki panelin kendi altyapısına ayrılmıştır.</summary>
    private const string ManagedSitePrefix = "AdaPanel.";

    /// <summary>
    /// Panelin kendi altyapı sitelerinin adlarını kullanıcı isteklerine kapatır.
    /// <para>
    /// Site oluşturma, aynı adlı IIS sitesini onay sormadan kaldırır. Bu davranış artık siteleri
    /// devralmak için bilinçli konmuştur — ama panelin araçları da birer IIS sitesidir
    /// (<c>AdaPanel.Webmail</c>, <c>AdaPanel.WebDb.PhpMyAdmin</c>, <c>AdaPanel.WebDb.Adminer</c>).
    /// Kullanıcı o adlardan birini yazdığında çalışan araç ve yönetilen uygulama havuzu sessizce
    /// yok oluyordu; kullanıcı da neden phpMyAdmin'in kaybolduğunu anlayamazdı.
    /// </para>
    /// <para>
    /// <c>Default Web Site</c> de korunur: panel onu yönetmez, dolayısıyla silme kararı da panelin
    /// değildir.
    /// </para>
    /// </summary>
    private static void EnsureSiteNameIsNotReserved(string siteName, bool isManagedInfrastructure)
    {
        if (isManagedInfrastructure)
        {
            return;
        }

        if (siteName.StartsWith(ManagedSitePrefix, StringComparison.OrdinalIgnoreCase) ||
            string.Equals(siteName, "Default Web Site", StringComparison.OrdinalIgnoreCase))
        {
            throw new AppException("sites.reserved_name", 409, 409);
        }
    }

    private static string NormalizeProtocol(string protocol)
    {
        var normalized = protocol.Trim().ToLowerInvariant();
        return normalized is "http" or "https"
            ? normalized
            : throw new AppException("sites.invalid_protocol", 400, 400);
    }

    private static void EnsureSupportedBindingProtocol(string protocol)
    {
        if (string.Equals(protocol, "https", StringComparison.OrdinalIgnoreCase))
        {
            throw new AppException("sites.https_binding_requires_ssl", 400, 400);
        }
    }

    private static string NormalizeIpAddress(string ipAddress)
    {
        var normalized = string.IsNullOrWhiteSpace(ipAddress) ? "*" : ipAddress.Trim();
        if (normalized == "*" || string.Equals(normalized, "localhost", StringComparison.OrdinalIgnoreCase))
        {
            return normalized;
        }

        return IPAddress.TryParse(normalized, out _)
            ? normalized
            : throw new AppException("sites.invalid_ip_address", 400, 400);
    }

    private static string NormalizeHostName(string hostName)
    {
        var normalized = hostName.Trim();
        if (string.IsNullOrWhiteSpace(normalized))
        {
            return string.Empty;
        }

        if (!HostNamePattern().IsMatch(normalized))
        {
            throw new AppException("sites.invalid_host_name", 400, 400);
        }

        return normalized;
    }

    private static string BuildBindingInformation(string ipAddress, int port, string hostName)
    {
        return $"{ipAddress}:{port}:{hostName}";
    }

    private static int ResolveAvailableBindingPort(
        object sitesCollection,
        string protocol,
        string ipAddress,
        int requestedPort,
        string hostName)
    {
        if (!IsBindingInUse(sitesCollection, protocol, ipAddress, requestedPort, hostName))
        {
            return requestedPort;
        }

        if (!string.IsNullOrWhiteSpace(hostName))
        {
            throw new AppException("sites.binding_conflict", 409, 409);
        }

        var firstFallbackPort = requestedPort is 80 or 443 ? 8080 : requestedPort + 1;
        for (var candidatePort = firstFallbackPort; candidatePort <= 65535 && candidatePort < firstFallbackPort + 500; candidatePort += 1)
        {
            if (!IsBindingInUse(sitesCollection, protocol, ipAddress, candidatePort, hostName))
            {
                return candidatePort;
            }
        }

        throw new AppException("sites.binding_conflict", 409, 409);
    }

    /// <summary>
    /// İstenen bağlama BAŞKA bir sitede varsa reddeder. Hata iletisi sahibin adını ya da hangi site olduğunu İÇERMEZ:
    /// müşteri (kiracı) bu uçtan başka müşterinin site/alan adını öğrenmemeli.
    /// </summary>
    internal static void EnsureNoForeignBindingConflict(
        object sitesCollection, string ownSiteName, string protocol, string ipAddress, int port, string hostName)
    {
        var conflict = EnumerateSites(sitesCollection)
            .Where(other => !string.Equals(GetStringProperty(other, "Name"), ownSiteName, StringComparison.OrdinalIgnoreCase))
            .SelectMany(other => Enumerate(GetPropertyObject(other, "Bindings")))
            .Where(binding => string.Equals(GetStringProperty(binding, "Protocol"), protocol, StringComparison.OrdinalIgnoreCase))
            .Select(binding => ParseBindingInformation(GetStringProperty(binding, "BindingInformation")))
            .Any(binding => BindingConflicts(binding.IpAddress, binding.Port, binding.HostName, ipAddress, port, hostName));
        if (conflict)
        {
            throw new AppException("sites.binding_conflict", 409, 409);
        }
    }

    private static bool IsBindingInUse(
        object sitesCollection,
        string protocol,
        string ipAddress,
        int port,
        string hostName)
    {
        return EnumerateSites(sitesCollection)
            .SelectMany(site => Enumerate(GetPropertyObject(site, "Bindings")))
            .Where(binding => string.Equals(GetStringProperty(binding, "Protocol"), protocol, StringComparison.OrdinalIgnoreCase))
            .Select(binding => ParseBindingInformation(GetStringProperty(binding, "BindingInformation")))
            .Any(binding => BindingConflicts(binding.IpAddress, binding.Port, binding.HostName, ipAddress, port, hostName));
    }

    private static bool BindingConflicts(
        string existingIpAddress,
        int existingPort,
        string existingHostName,
        string requestedIpAddress,
        int requestedPort,
        string requestedHostName)
    {
        if (existingPort != requestedPort)
        {
            return false;
        }

        var hostNamesConflict =
            string.IsNullOrWhiteSpace(existingHostName) && string.IsNullOrWhiteSpace(requestedHostName) ||
            !string.IsNullOrWhiteSpace(existingHostName) &&
            !string.IsNullOrWhiteSpace(requestedHostName) &&
            string.Equals(existingHostName, requestedHostName, StringComparison.OrdinalIgnoreCase);

        if (!hostNamesConflict)
        {
            return false;
        }

        return string.Equals(existingIpAddress, "*", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(requestedIpAddress, "*", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(existingIpAddress, requestedIpAddress, StringComparison.OrdinalIgnoreCase);
    }

    private static (string IpAddress, int Port, string HostName) ParseBindingInformation(string bindingInformation)
    {
        var segments = bindingInformation.Split(':');
        if (segments.Length < 2)
        {
            return (bindingInformation, 0, string.Empty);
        }

        var hostName = segments.Length > 2 ? string.Join(':', segments.Skip(2)) : string.Empty;
        return (
            segments[0],
            int.TryParse(segments[1], out var port) ? port : 0,
            hostName);
    }

    private static string BuildManagedPoolName(string siteName)
    {
        // Tek kaynak: WafService de AYNI fonksiyonu cagirir. Ikisi ayri ad uretince
        // izolasyon ikinci bir havuz aciyordu (bkz. ManagedAppPoolName).
        return ManagedAppPoolName.Build(siteName);
    }

    private static bool IsManagedAppPool(string applicationPoolName)
    {
        return ManagedAppPoolName.IsManaged(applicationPoolName);
    }

    private static IEnumerable<object> Enumerate(object collection)
    {
        return collection is IEnumerable enumerable
            ? enumerable.Cast<object>()
            : [];
    }

    private static object GetPropertyObject(object target, string propertyName)
    {
        var property = target.GetType().GetProperty(propertyName)
            ?? throw new MissingMemberException(target.GetType().FullName, propertyName);

        try
        {
            return property.GetValue(target)
                ?? throw new AppException("sites.iis_not_available", 503, 503);
        }
        catch (TargetInvocationException exception) when (exception.InnerException is not null)
        {
            ExceptionDispatchInfo.Capture(exception.InnerException).Throw();
            throw;
        }
    }

    private static string GetStringProperty(object target, string propertyName)
    {
        return GetPropertyObject(target, propertyName).ToString() ?? string.Empty;
    }

    private static long GetLongProperty(object target, string propertyName)
    {
        return Convert.ToInt64(GetPropertyObject(target, propertyName));
    }

    private static bool GetBoolProperty(object target, string propertyName)
    {
        return Convert.ToBoolean(GetPropertyObject(target, propertyName));
    }

    private static void SetPropertyValue(object target, string propertyName, object? value)
    {
        var property = target.GetType().GetProperty(propertyName)
            ?? throw new MissingMemberException(target.GetType().FullName, propertyName);

        try
        {
            property.SetValue(target, value);
        }
        catch (TargetInvocationException exception) when (exception.InnerException is not null)
        {
            ExceptionDispatchInfo.Capture(exception.InnerException).Throw();
        }
    }

    private static object InvokeMethod(object target, string methodName, params object?[] arguments)
    {
        var method = target.GetType()
            .GetMethods(BindingFlags.Instance | BindingFlags.Public)
            .FirstOrDefault(candidate =>
                candidate.Name == methodName &&
                candidate.GetParameters().Length == arguments.Length &&
                AreParametersCompatible(candidate.GetParameters(), arguments));

        if (method is null)
        {
            throw new MissingMethodException(target.GetType().FullName, methodName);
        }

        try
        {
            return method.Invoke(target, arguments)
                ?? new object();
        }
        catch (TargetInvocationException exception) when (exception.InnerException is not null)
        {
            ExceptionDispatchInfo.Capture(exception.InnerException).Throw();
            throw;
        }
    }

    private static AppException MapIisException(Exception exception, string fallbackMessageKey)
    {
        var message = FlattenExceptionMessage(exception);

        // Dilden bağımsız HRESULT eşleştirmesi (Türkçe Windows'ta İngilizce metin
        // eşleşmeleri tutmadığı için önce bunlara bakıyoruz):
        // 0x80070020 = ERROR_SHARING_VIOLATION → port/dosya başka işlemde (ör. 443'ü
        // tutan bir posta sunucusu yüzünden site başlatılamıyor).
        if (message.Contains("0x80070020", StringComparison.OrdinalIgnoreCase))
        {
            return CreateDiagnosticException("sites.port_in_use", 409, exception);
        }

        // 0x80070005 = E_ACCESSDENIED, 0x80070522 = ERROR_PRIVILEGE_NOT_HELD → yetki.
        if (message.Contains("0x80070005", StringComparison.OrdinalIgnoreCase) ||
            message.Contains("0x80070522", StringComparison.OrdinalIgnoreCase))
        {
            return CreateDiagnosticException("sites.iis_permission_denied", 403, exception);
        }

        // 0x800700B7 = ERROR_ALREADY_EXISTS → binding/kayıt çakışması.
        if (message.Contains("0x800700B7", StringComparison.OrdinalIgnoreCase))
        {
            return CreateDiagnosticException("sites.binding_conflict", 409, exception);
        }

        if (message.Contains("already exists", StringComparison.OrdinalIgnoreCase) ||
            message.Contains("already been added", StringComparison.OrdinalIgnoreCase) ||
            message.Contains("Cannot create a file when that file already exists", StringComparison.OrdinalIgnoreCase) ||
            message.Contains("Cannot add duplicate collection entry", StringComparison.OrdinalIgnoreCase) ||
            message.Contains("unique key attribute", StringComparison.OrdinalIgnoreCase) ||
            message.Contains("binding", StringComparison.OrdinalIgnoreCase) && message.Contains("assigned", StringComparison.OrdinalIgnoreCase))
        {
            return CreateDiagnosticException("sites.binding_conflict", 409, exception);
        }

        if (message.Contains("access is denied", StringComparison.OrdinalIgnoreCase) ||
            message.Contains("permission", StringComparison.OrdinalIgnoreCase) ||
            message.Contains("unauthorized", StringComparison.OrdinalIgnoreCase) ||
            message.Contains("insufficient privileges", StringComparison.OrdinalIgnoreCase) ||
            message.Contains("cannot write configuration file", StringComparison.OrdinalIgnoreCase) ||
            message.Contains("applicationhost.config", StringComparison.OrdinalIgnoreCase) &&
            message.Contains("write", StringComparison.OrdinalIgnoreCase))
        {
            return CreateDiagnosticException("sites.iis_permission_denied", 403, exception);
        }

        // 0x80070020 = ERROR_SHARING_VIOLATION → dosya başka işlemde. HRESULT dile bağımsız; Türkçe Windows'ta
        // İngilizce metin ("being used by another process") yerelleşir ve tutmaz → HRESULT'ı da kontrol et.
        if (message.Contains("0x80070020", StringComparison.OrdinalIgnoreCase) ||
            message.Contains("being used by another process", StringComparison.OrdinalIgnoreCase) ||
            message.Contains("The process cannot access the file", StringComparison.OrdinalIgnoreCase) ||
            message.Contains("configuration file is locked", StringComparison.OrdinalIgnoreCase))
        {
            return CreateDiagnosticException("sites.iis_configuration_locked", 409, exception);
        }

        if (message.Contains("section", StringComparison.OrdinalIgnoreCase) &&
            message.Contains("cannot be read", StringComparison.OrdinalIgnoreCase))
        {
            return CreateDiagnosticException("sites.iis_install_required", 503, exception);
        }

        return CreateDiagnosticException(fallbackMessageKey, 500, exception);
    }

    private static AppException CreateDiagnosticException(string messageKey, int statusCode, Exception exception)
    {
        return new AppException(messageKey, statusCode, statusCode, BuildDiagnosticDetails(exception));
    }

    private static string BuildDiagnosticDetails(Exception exception)
    {
        var details = exception.ToString();
        const int maxLength = 8000;
        return details.Length <= maxLength
            ? details
            : details[..maxLength] + "\r\n... (diagnostic output truncated)";
    }

    private static string FlattenExceptionMessage(Exception exception)
    {
        // Mesajın yanına her seviyenin HRESULT hex kodunu da ekliyoruz. Sunucu Türkçe
        // (veya başka dilde) Windows olduğunda Win32/COM hata METİNLERİ yerelleşir ve
        // İngilizce substring eşleşmeleri tutmaz; HRESULT kodu ise dilden bağımsızdır.
        // Böylece "0x80070020" (paylaşım ihlali / port kullanımda) gibi durumları
        // dile bakmadan yakalayabiliriz.
        var builder = new StringBuilder();
        var current = exception;
        while (current is not null)
        {
            if (builder.Length > 0)
            {
                builder.Append(' ');
            }

            builder.Append(current.Message);
            builder.Append(" (HRESULT=0x").Append(current.HResult.ToString("X8")).Append(')');
            current = current.InnerException;
        }

        return builder.ToString();
    }

    private static bool IsStaleIisObjectException(Exception exception)
    {
        var current = exception;
        while (current is not null)
        {
            if (current is COMException comException &&
                comException.HResult == unchecked((int)0x800710D8))
            {
                return true;
            }

            current = current.InnerException;
        }

        return false;
    }

    private static bool IsRecoverableIisReadException(Exception exception)
    {
        return exception is COMException or InvalidOperationException or ObjectDisposedException or MissingMemberException ||
               IsStaleIisObjectException(exception);
    }

    private static bool AreParametersCompatible(ParameterInfo[] parameters, object?[] arguments)
    {
        for (var index = 0; index < parameters.Length; index += 1)
        {
            var parameterType = parameters[index].ParameterType;
            var argument = arguments[index];

            if (argument is null)
            {
                if (parameterType.IsValueType && Nullable.GetUnderlyingType(parameterType) is null)
                {
                    return false;
                }

                continue;
            }

            if (parameterType.IsInstanceOfType(argument))
            {
                continue;
            }

            if (parameterType.IsEnum && argument is IConvertible)
            {
                continue;
            }

            if (typeof(IConvertible).IsAssignableFrom(parameterType) && argument is IConvertible)
            {
                continue;
            }

            return false;
        }

        return true;
    }

    [GeneratedRegex("[^A-Za-z0-9._-]+", RegexOptions.Compiled)]
    private static partial Regex AppPoolNamePattern();

    [GeneratedRegex("^[A-Za-z0-9*._:-]+$", RegexOptions.Compiled)]
    private static partial Regex HostNamePattern();
}
