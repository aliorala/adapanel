using AdaPanel.Core.Common;
using AdaPanel.Api.Security;
using AdaPanel.Core.Dtos.Common;
using AdaPanel.Core.Dtos.Sites;
using AdaPanel.Core.Interfaces;
using AdaPanel.Infrastructure.Audit;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace AdaPanel.Api.Controllers;

// Müşteri KENDİ sitesinin hosting ayarlarını (varsayılan belge, hata sayfası, MIME, HSTS, yönlendirme)
// görür/değiştirir; bayi kendi müşterilerinin sitelerinde yönetir. Sınıf düzeyi rol listesi müşteriyi
// de kapsar; DİĞER BÜTÜN uçlar (komut çalıştırma, arşiv/dosya göçü, kuyruk, zamanlayıcı)
// eylem düzeyinde "Administrator,Reseller" ile kilitli — sınıf ve eylem rolleri VE ile birleştiği
// için bu uçlar müşteriye AÇILMAZ (keyfi komut ve dış adrese istek = sunucu düzeyi yetki).
[ApiController]
[Authorize(Roles = "Administrator,Reseller,Customer")]
[RequireSubUserSection("sites")]
[Route("api/v1/sites/{siteName}/hosting-settings")]
public sealed class SiteHostingSettingsController(
    ISiteHostingSettingsService service,
    ICustomerScopeService customerScopes,
    IFileMigrationService migrationService,
    IAuditService auditService) : ControllerBase
{
    [HttpGet]
    public async Task<ActionResult<ApiResponse<SiteHostingSettingsDto>>> GetAsync(string siteName, CancellationToken cancellationToken)
    {
        await CustomerAccess.EnsureSiteAsync(customerScopes, User, siteName, cancellationToken);
        return Ok(ApiResponse<SiteHostingSettingsDto>.Ok(await service.GetAsync(siteName, cancellationToken)));
    }

    [HttpPut]
    public async Task<ActionResult<ApiResponse<SiteHostingSettingsDto>>> UpdateAsync(
        string siteName,
        [FromBody] UpdateSiteHostingSettingsRequest request,
        CancellationToken cancellationToken)
    {
        await CustomerAccess.EnsureSiteAsync(customerScopes, User, siteName, cancellationToken);

        // Bant genişliği / bağlantı sınırı yöneticinin kiracıya koyduğu KAPASİTE kısıtıdır; müşteri
        // kendi sınırını kaldırabilseydi plan anlamsızlaşırdı. Müşteri çağrısında bu iki alan istek
        // gövdesinden DEĞİL mevcut ayardan alınır (gövdedeki değer sessizce yok sayılır).
        var limitsIgnored = false;
        if (User.IsInRole("Customer"))
        {
            var mevcut = await service.GetAsync(siteName, cancellationToken);
            limitsIgnored = request.MaximumBandwidthBytesPerSecond != mevcut.MaximumBandwidthBytesPerSecond
                || request.MaximumConnections != mevcut.MaximumConnections;
            request.MaximumBandwidthBytesPerSecond = mevcut.MaximumBandwidthBytesPerSecond;
            request.MaximumConnections = mevcut.MaximumConnections;
        }

        var settings = await service.UpdateAsync(siteName, request, cancellationToken);
        // Yok sayilan alan bayragi DTO icinde: web.config uyarisiyla BIRLIKTE gorunur (biri otekini gizlemez).
        settings.TenantLimitsIgnored = limitsIgnored;

        // Bu uç siteyi düşürebilecek ayarları (özel hata sayfaları, MIME eşlemeleri, HSTS) yazar.
        // HSTS özellikle geri alınması ZOR bir karardır: tarayıcı max-age boyunca siteyi zorla
        // HTTPS'e çevirir. "Kim, ne zaman açtı" sorusu cevapsız kalmamalı.
        await WriteAuditAsync(
            "sites.hosting_settings.updated",
            siteName,
            $"Hosting settings for '{siteName}' were updated "
            + $"(custom error pages: {settings.CustomErrorPages.Length}, MIME maps: {settings.MimeTypes.Length}, "
            + $"HSTS: {(settings.HstsEnabled ? $"on/max-age={settings.HstsMaxAgeSeconds}" : "off")}, "
            // ÖLÇÜLEN GERÇEK: web.config diske indi mi, IIS onu okuyabiliyor mu. Bu satırdaki
            // sayılar servisin BELLEKTE kurduğu DTO'dan geliyordu; artık yanında ölçüm de var.
            + $"web.config: {(settings.WebConfigWrite.Verified ? "written+reread" : "UNVERIFIED")}"
            + $"/{(settings.WebConfigWrite.IisProbed ? settings.WebConfigWrite.IisAccepted ? "iis-accepted" : "IIS-REJECTED" : "iis-unverified")}).",
            cancellationToken);

        // IIS'e sorulamadıysa panel sade "kaydedildi" DEMEZ.
        var notice = settings.WebConfigWrite.NoticeKey;
        return Ok(ApiResponse<SiteHostingSettingsDto>.Ok(
            settings,
            notice.Length > 0 ? notice : "sites.hosting_settings_saved"));
    }

    [HttpPost("composer-install")]
    [Authorize(Roles = "Administrator,Reseller")]
    public async Task<ActionResult<ApiResponse<ComposerRunResultDto>>> ComposerInstallAsync(string siteName, CancellationToken cancellationToken)
    {
        await CustomerAccess.EnsureSiteAsync(customerScopes, User, siteName, cancellationToken);
        var result = await service.RunComposerInstallAsync(siteName, cancellationToken);
        await WriteAuditAsync("sites.composer.install", siteName, $"composer install was run for '{siteName}' (exit code {result.ExitCode}).", cancellationToken);
        return Ok(ApiResponse<ComposerRunResultDto>.Ok(result, "composer.completed"));
    }

    // profesyonel paneller gibi keyfi Composer komutu (update, require, dump-autoload, vb.).
    [HttpPost("composer-command")]
    [Authorize(Roles = "Administrator,Reseller")]
    public async Task<ActionResult<ApiResponse<ComposerRunResultDto>>> ComposerCommandAsync(
        string siteName,
        [FromBody] ComposerCommandRequest request,
        CancellationToken cancellationToken)
    {
        await CustomerAccess.EnsureSiteAsync(customerScopes, User, siteName, cancellationToken);
        var result = await service.RunComposerCommandAsync(siteName, request.Command, cancellationToken);
        // ÇALIŞTIRILAN KOMUT kayda girer: yalnız çıkış kodunu yazmak, olay sonrası "sitede ne
        // yapıldı" sorusunu cevapsız bırakır (aynı gerekçe TerminalController'da da geçerli).
        await WriteAuditAsync("sites.composer.command", siteName, $"composer '{request.Command}' was run for '{siteName}' (exit code {result.ExitCode}).", cancellationToken);
        return Ok(ApiResponse<ComposerRunResultDto>.Ok(result, "composer.completed"));
    }

    // panel Laravel Toolkit gibi: keyfi Artisan komutu (migrate, cache:clear, key:generate, config:cache, vb.).
    [HttpPost("artisan-command")]
    [Authorize(Roles = "Administrator,Reseller")]
    public async Task<ActionResult<ApiResponse<ComposerRunResultDto>>> ArtisanCommandAsync(
        string siteName,
        [FromBody] ComposerCommandRequest request,
        CancellationToken cancellationToken)
    {
        await CustomerAccess.EnsureSiteAsync(customerScopes, User, siteName, cancellationToken);
        var result = await service.RunArtisanCommandAsync(siteName, request.Command, cancellationToken);
        await WriteAuditAsync("sites.artisan.command", siteName, $"artisan '{request.Command}' was run for '{siteName}' (exit code {result.ExitCode}).", cancellationToken);
        return Ok(ApiResponse<ComposerRunResultDto>.Ok(result, "artisan.completed"));
    }

    // panel Node.js sekmesi gibi: npm install / npm run <script> vb.
    [HttpPost("node-command")]
    [Authorize(Roles = "Administrator,Reseller")]
    public async Task<ActionResult<ApiResponse<ComposerRunResultDto>>> NodeCommandAsync(
        string siteName,
        [FromBody] ComposerCommandRequest request,
        CancellationToken cancellationToken)
    {
        await CustomerAccess.EnsureSiteAsync(customerScopes, User, siteName, cancellationToken);
        var result = await service.RunNodeCommandAsync(siteName, request.Command, cancellationToken);
        await WriteAuditAsync("sites.node.command", siteName, $"npm '{request.Command}' was run for '{siteName}' (exit code {result.ExitCode}).", cancellationToken);
        return Ok(ApiResponse<ComposerRunResultDto>.Ok(result, "node.completed"));
    }

    /// <summary>
    /// Genel WP-CLI ucundan YEDEKSİZ <c>search-replace</c> çalıştırılamaz (tüm tabloları yeniden yazar): yedek alan ve onay
    /// isteyen <c>POST wordpress/{site}/search-replace</c> ucuna yönlendiren açık hata verilir. <c>--dry-run</c> serbesttir.
    /// </summary>
    /// <summary>Tam olarak BİR <c>--dry-run</c>; <c>--no-dry-run</c>, <c>--dry-run=...</c> ya da yineleme/çelişki kabul edilmez.</summary>
    private static bool IsSingleCleanDryRun(string[] tokens) =>
        tokens.Count(token => token.Equals("--dry-run", StringComparison.OrdinalIgnoreCase)) == 1
        && !tokens.Any(token => token.StartsWith("--no-dry-run", StringComparison.OrdinalIgnoreCase)
                             || token.StartsWith("--dry-run=", StringComparison.OrdinalIgnoreCase));

    internal static void EnsureSearchReplaceIsDryRun(string? command)
    {
        var tokens = (command ?? string.Empty).Trim().Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
        var first = tokens.Length > 0 && tokens[0].Equals("wp", StringComparison.OrdinalIgnoreCase) ? 1 : 0;
        if (tokens.Length > first && tokens[first].Equals("search-replace", StringComparison.OrdinalIgnoreCase)
            && !IsSingleCleanDryRun(tokens))
        {
            throw new AppException("wpcli.search_replace_use_toolkit", 400, 400);
        }
    }

    // panel WP Toolkit gibi: WP-CLI komutu (plugin/tema/çekirdek, search-replace, cache flush, user…).
    [HttpPost("wpcli-command")]
    [Authorize(Roles = "Administrator,Reseller")]
    public async Task<ActionResult<ApiResponse<ComposerRunResultDto>>> WpCliCommandAsync(
        string siteName,
        [FromBody] ComposerCommandRequest request,
        CancellationToken cancellationToken)
    {
        await CustomerAccess.EnsureSiteAsync(customerScopes, User, siteName, cancellationToken);
        EnsureSearchReplaceIsDryRun(request.Command);
        var result = await service.RunWpCliCommandAsync(siteName, request.Command, cancellationToken);
        await WriteAuditAsync("sites.wpcli.command", siteName, $"wp '{request.Command}' was run for '{siteName}' (exit code {result.ExitCode}).", cancellationToken);
        return Ok(ApiResponse<ComposerRunResultDto>.Ok(result, "wpcli.completed"));
    }

    // H1-16: WordPress otomatik güncelleme aç/kapat. Genel wpcli-command ekranında "config" yasak KALIR; bu uç yalnız
    // bu işi yapan sabit komutları çalıştırır (kullanıcı metni komuta girmez). Yetki ve site/askı denetimi
    // wpcli-command ile AYNI.
    [HttpGet("wp-auto-updates")]
    [Authorize(Roles = "Administrator,Reseller")]
    public async Task<ActionResult<ApiResponse<WordPressAutoUpdateStatusDto>>> WpAutoUpdatesStatusAsync(
        string siteName,
        CancellationToken cancellationToken)
    {
        await CustomerAccess.EnsureSiteAsync(customerScopes, User, siteName, cancellationToken);
        return Ok(ApiResponse<WordPressAutoUpdateStatusDto>.Ok(await service.GetWordPressAutoUpdatesAsync(siteName, cancellationToken)));
    }

    [HttpPost("wp-auto-updates")]
    [Authorize(Roles = "Administrator,Reseller")]
    public async Task<ActionResult<ApiResponse<WordPressAutoUpdateResultDto>>> SetWpAutoUpdatesAsync(
        string siteName,
        [FromBody] WordPressAutoUpdateRequest request,
        CancellationToken cancellationToken)
    {
        await CustomerAccess.EnsureSiteAsync(customerScopes, User, siteName, cancellationToken);
        var result = await service.SetWordPressAutoUpdatesAsync(siteName, request.Enabled, cancellationToken);
        await WriteAuditAsync(
            "sites.wp.autoupdates",
            siteName,
            $"WordPress automatic updates were set to {(request.Enabled ? "on" : "off")} for '{siteName}' "
            + $"(steps: {string.Join(", ", result.Steps.Select(step => $"{step.Name}={(step.Succeeded ? "ok" : "failed")}"))}).",
            cancellationToken);
        return Ok(ApiResponse<WordPressAutoUpdateResultDto>.Ok(result, result.MessageKey));
    }

    // profesyonel goc araci gibi: kaynak sitenin dosya arşivini (http/https/ftp .zip) indirip hedef siteye açar.
    [HttpPost("import-archive")]
    [Authorize(Roles = "Administrator,Reseller")]
    public async Task<ActionResult<ApiResponse<SiteImportResultDto>>> ImportArchiveAsync(
        string siteName,
        [FromBody] ImportSiteArchiveRequest request,
        CancellationToken cancellationToken)
    {
        await CustomerAccess.EnsureSiteAsync(customerScopes, User, siteName, cancellationToken);
        var result = await service.ImportSiteArchiveAsync(siteName, request.ArchiveUrl, request.CleanFirst, cancellationToken);
        await WriteAuditAsync(
            "sites.archive.imported",
            siteName,
            $"An archive was imported into '{siteName}' ({result.FilesCopied} files, clean first: {request.CleanFirst}).",
            cancellationToken);
        return Ok(ApiResponse<SiteImportResultDto>.Ok(result, "migration.completed"));
    }

    // profesyonel goc araci gibi (dosya tarafı): kaynak sunucudan FTP/FTPS/SFTP ile site dosyalarını hedef sitenin köküne indirir.
    [HttpPost("migrate-files")]
    [Authorize(Roles = "Administrator,Reseller")]
    public async Task<ActionResult<ApiResponse<RemoteFileMigrationResult>>> MigrateFilesAsync(
        string siteName,
        [FromBody] RemoteFileMigrationRequest request,
        CancellationToken cancellationToken)
    {
        await CustomerAccess.EnsureSiteAsync(customerScopes, User, siteName, cancellationToken);
        request.SiteName = siteName;
        var result = await migrationService.PullAsync(request, cancellationToken);
        // İstek nesnesi uzak sunucunun PAROLASINI taşır; kayda yalnız protokol/host ve sonuç girer.
        await WriteAuditAsync(
            "sites.files.migrated",
            siteName,
            $"Files were pulled into '{siteName}' over {result.Protocol} from '{request.Host}' ({result.FilesDownloaded} files).",
            cancellationToken);
        return Ok(ApiResponse<RemoteFileMigrationResult>.Ok(result, "migration.completed"));
    }

    // panel Kuyruk sekmesi gibi: Laravel queue worker durum / başlat / durdur.
    [HttpGet("queue")]
    [Authorize(Roles = "Administrator,Reseller")]
    public async Task<ActionResult<ApiResponse<QueueWorkerStatusDto>>> GetQueueAsync(string siteName, CancellationToken cancellationToken)
    {
        await CustomerAccess.EnsureSiteAsync(customerScopes, User, siteName, cancellationToken);
        return Ok(ApiResponse<QueueWorkerStatusDto>.Ok(await service.GetQueueWorkerAsync(siteName, cancellationToken)));
    }

    [HttpPost("queue/start")]
    [Authorize(Roles = "Administrator,Reseller")]
    public async Task<ActionResult<ApiResponse<QueueWorkerStatusDto>>> StartQueueAsync(string siteName, CancellationToken cancellationToken)
    {
        await CustomerAccess.EnsureSiteAsync(customerScopes, User, siteName, cancellationToken);
        var status = await service.StartQueueWorkerAsync(siteName, cancellationToken);
        await WriteAuditAsync("sites.queue.started", siteName, $"The queue worker for '{siteName}' was started (task '{status.TaskName}').", cancellationToken);
        return Ok(ApiResponse<QueueWorkerStatusDto>.Ok(status, "queue.started"));
    }

    [HttpPost("queue/stop")]
    [Authorize(Roles = "Administrator,Reseller")]
    public async Task<ActionResult<ApiResponse<QueueWorkerStatusDto>>> StopQueueAsync(string siteName, CancellationToken cancellationToken)
    {
        await CustomerAccess.EnsureSiteAsync(customerScopes, User, siteName, cancellationToken);
        var status = await service.StopQueueWorkerAsync(siteName, cancellationToken);
        await WriteAuditAsync("sites.queue.stopped", siteName, $"The queue worker for '{siteName}' was stopped (task '{status.TaskName}').", cancellationToken);
        return Ok(ApiResponse<QueueWorkerStatusDto>.Ok(status, "queue.stopped"));
    }

    // panel Laravel Toolkit "Scheduler": dakikalık `php artisan schedule:run` (Laravel'in tek cron girdisi).
    [HttpGet("scheduler")]
    [Authorize(Roles = "Administrator,Reseller")]
    public async Task<ActionResult<ApiResponse<QueueWorkerStatusDto>>> GetSchedulerAsync(string siteName, CancellationToken cancellationToken)
    {
        await CustomerAccess.EnsureSiteAsync(customerScopes, User, siteName, cancellationToken);
        return Ok(ApiResponse<QueueWorkerStatusDto>.Ok(await service.GetLaravelSchedulerAsync(siteName, cancellationToken)));
    }

    [HttpPost("scheduler/start")]
    [Authorize(Roles = "Administrator,Reseller")]
    public async Task<ActionResult<ApiResponse<QueueWorkerStatusDto>>> StartSchedulerAsync(string siteName, CancellationToken cancellationToken)
    {
        await CustomerAccess.EnsureSiteAsync(customerScopes, User, siteName, cancellationToken);
        var status = await service.StartLaravelSchedulerAsync(siteName, cancellationToken);
        await WriteAuditAsync("sites.scheduler.started", siteName, $"The Laravel scheduler for '{siteName}' was started (task '{status.TaskName}').", cancellationToken);
        return Ok(ApiResponse<QueueWorkerStatusDto>.Ok(status, "scheduler.started"));
    }

    [HttpPost("scheduler/stop")]
    [Authorize(Roles = "Administrator,Reseller")]
    public async Task<ActionResult<ApiResponse<QueueWorkerStatusDto>>> StopSchedulerAsync(string siteName, CancellationToken cancellationToken)
    {
        await CustomerAccess.EnsureSiteAsync(customerScopes, User, siteName, cancellationToken);
        var status = await service.StopLaravelSchedulerAsync(siteName, cancellationToken);
        await WriteAuditAsync("sites.scheduler.stopped", siteName, $"The Laravel scheduler for '{siteName}' was stopped (task '{status.TaskName}').", cancellationToken);
        return Ok(ApiResponse<QueueWorkerStatusDto>.Ok(status, "scheduler.stopped"));
    }

    /// <summary>
    /// Komşu denetleyicilerle (AspController, PhpController) AYNI kalıp: kim / nereden / neye / ne
    /// yaptı — ve <b>kimin</b> sitesinde.
    /// </summary>
    /// <remarks>
    /// <para>
    /// <b>Neden site adını ZORUNLU alıyor:</b> bu denetleyicinin her ucu bir SİTE üzerinde çalışır
    /// (yol şablonu <c>sites/{siteName}/hosting-settings</c>) ve site kiracıya aittir. Sarmalayıcı
    /// eskiden yalnız açıklama metni alıyordu, dolayısıyla kaydın konusu boş kalıyordu: bir
    /// yöneticinin ya da bayinin kiracının sitesinde HSTS açması, Composer komutu çalıştırması,
    /// dosya göçü başlatması kiracının kendi denetim ekranında HİÇ görünmüyordu (kaydın
    /// <c>UserId</c>'si yönetici, konusu boş → <c>ApplyVisibility</c> iki koşulda da eleme yapar).
    /// Bu uçlar panelin kiracıya en çok dokunan uçlarındandır; "benim siteme kim dokundu" sorusu
    /// tam da burada cevapsız kalıyordu.
    /// </para>
    /// <para>
    /// <b>Sahip ÖLÇÜLÜR, tahmin edilmez:</b> çağıranın kimliği KULLANILMAZ. Yöneticinin kendi
    /// sitesi hiçbir aboneliğe atanmamıştır ve <see cref="AuditSubject.SiteOwnerAsync"/> orada
    /// <c>null</c> döner; çağıranın kimliğini konu yazmak, panelin kendi sitesindeki bir değişikliği
    /// bir "abonelik kaydı" gibi göstermek olurdu.
    /// </para>
    /// </remarks>
    private async Task WriteAuditAsync(string action, string siteName, string description, CancellationToken cancellationToken)
    {
        await auditService.AuditAsync(
            HttpContext,
            action,
            "sites",
            description,
            await AuditSubject.SiteOwnerAsync(customerScopes, siteName, cancellationToken));
    }
}
