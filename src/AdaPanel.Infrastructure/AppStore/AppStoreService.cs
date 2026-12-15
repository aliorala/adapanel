using System.Formats.Tar;
using System.IO.Compression;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Xml.Linq;
using AdaPanel.Core.Common;
using AdaPanel.Core.Dtos.Backup;
using AdaPanel.Core.Dtos.Components;
using AdaPanel.Core.Dtos.Databases;
using AdaPanel.Core.Dtos.Php;
using AdaPanel.Core.Dtos.Scheduler;
using AdaPanel.Core.Dtos.Sites;
using AdaPanel.Core.Dtos.Store;
using AdaPanel.Core.Interfaces;
using AdaPanel.Infrastructure.Bootstrap;
using AdaPanel.Infrastructure.Options;
using AdaPanel.Infrastructure.Security;
using AdaPanel.Infrastructure.Support;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace AdaPanel.Infrastructure.AppStore;

public sealed class AppStoreService(
    IIisSiteService iisSiteService,
    IHttpClientFactory httpClientFactory,
    IComponentBootstrapper componentBootstrapper,
    IPhpService phpService,
    IDatabaseService databaseService,
    ISchedulerService schedulerService,
    IOptions<PanelRuntimeOptions> runtimeOptions,
    ILogger<AppStoreService> logger,
    // H1-12: "üstüne kur" öncesi site dosyası yedeği için. İsteğe bağlı: verilmezse (dar testler) yedek
    // gerektiren kurulum KAPALI BAŞARISIZ olur; sessizce yedeksiz devam etmez.
    IBackupService? backupService = null) : IAppStoreService
{
    internal Func<string, CancellationToken, Task>? PrepareWordPressFiles { get; init; }
    private static readonly SemaphoreSlim LaravelInstallLock = new(1, 1);
    private static readonly HashSet<string> ReplaceableStarterFiles = new(StringComparer.OrdinalIgnoreCase)
    {
        "index.html",
        "index.php",
        "web.config",
        "Default.aspx",
        "default.asp"
    };

    /// <summary>
    /// Uygulama katalogu. <b>Metin alanlari CEVIRI ANAHTARI tasir, cumle TASIMAZ.</b>
    /// </summary>
    /// <remarks>
    /// <para>
    /// OLCULEN HATA: <c>Description</c> ve <c>AutomaticSetup</c> degerleri burada sabit TURKCE
    /// cumlelerdi ve <c>AppStoreView.vue</c> onlari <c>t()</c>'den GECIRMEDEN basiyordu
    /// (satir 119 ve 134: <c>{{ template.description }}</c>, <c>{{ step }}</c>). Yani dili
    /// Ingilizce olan musteri, panelin en cok bakilan katalog ekraninda "Laravel 13
    /// uygulamasini uretim ayarlari... hazirlar." cumlesini goruyordu. Kategori sutunu
    /// (<c>categoryLabel</c>) bu isi ZATEN dogru yapiyordu; acik olan tam da onun yanindaki
    /// iki sutundu.
    /// </para>
    /// <para>
    /// COZUM PANELIN VAR OLAN YOLU: sunucu anahtar doner, arayuz cevirir. Ceviri bulunamazsa
    /// <c>serverText</c> degeri OLDUGU GIBI basar, yani yeni bir sablon eklenip cevirisi
    /// unutulsa bile ekranda bosluk olusmaz.
    /// </para>
    /// <para>
    /// CEVRILMEYENLER BILINCLIDIR: urun/dosya adlari (<c>SQLite</c>, <c>web.config</c>,
    /// <c>PHP 8.3+</c>, <c>Composer</c>) dilden bagimsizdir; onlari anahtara cevirmek iki
    /// sozluge de aynen kopyalanan olu anahtar uretirdi. Yalniz Turkce baglac iceren
    /// gereksinim ("store.requirement.mysql_or_mariadb") anahtara cevrildi.
    /// </para>
    /// <para>
    /// Anahtarlarda tire YOK, alt cizgi var (<c>store.template.plain_php.description</c>):
    /// arayuzun anahtar tanima kurali (<c>utils/apiError.looksLikeMessageKey</c>) yalnizca
    /// <c>[a-z0-9_]</c> kabul eder; <c>plain-php</c> yazilsaydi anahtar sayilmaz, kullanici ham
    /// anahtari gorurdu. Nobetci: <c>AppStoreCatalogLocalizationTests</c>.
    /// </para>
    /// </remarks>
    private static readonly AppTemplateDto[] Templates =
    [
        new()
        {
            Id = "laravel",
            DisplayName = "Laravel",
            Description = "store.template.laravel.description",
            Runtime = "PHP 8.3+",
            Category = "Framework",
            DownloadUrl = "https://packagist.org/packages/laravel/laravel",
            RequiresDatabase = true,
            DefaultRootFolder = "public",
            Requirements = ["PHP 8.3+", "Composer", "IIS URL Rewrite"],
            AutomaticSetup = ["SQLite", "store.setup.app_key", "store.setup.db_migrations", "store.setup.php_binding", "store.setup.scheduler", "store.setup.folder_permissions"],
            Featured = true
        },
        new()
        {
            Id = "wordpress",
            DisplayName = "WordPress",
            Description = "store.template.wordpress.description",
            Runtime = "PHP",
            Category = "CMS",
            DownloadUrl = "https://wordpress.org/latest.zip",
            RequiresDatabase = true,
            DefaultRootFolder = "wordpress",
            Requirements = ["PHP", "store.requirement.mysql_or_mariadb"],
            AutomaticSetup = ["store.setup.download", "store.setup.extract"]
        },
        new()
        {
            Id = "roundcube",
            DisplayName = "Roundcube Webmail",
            Description = "store.template.roundcube.description",
            Runtime = "PHP 8.x",
            Category = "Mail",
            DownloadUrl = "https://github.com/roundcube/roundcubemail/releases/latest",
            RequiresDatabase = false,
            DefaultRootFolder = "webmail",
            Requirements = ["PHP 8.x", "Stalwart Mail Server (IMAP/SMTP)"],
            AutomaticSetup = ["store.setup.download", "SQLite", "store.setup.config_file", "store.setup.imap_smtp", "store.setup.php_binding", "store.setup.folder_permissions"],
            Featured = true
        },
        new()
        {
            Id = "adminer",
            DisplayName = "Adminer",
            Description = "store.template.adminer.description",
            Runtime = "PHP",
            Category = "Database",
            DownloadUrl = "https://github.com/vrana/adminer/releases/download/v5.4.2/adminer-5.4.2.php",
            RequiresDatabase = false,
            DefaultRootFolder = "adminer",
            Requirements = ["PHP"],
            AutomaticSetup = ["store.setup.single_file"]
        },
        new()
        {
            Id = "grav",
            DisplayName = "Grav CMS",
            Description = "store.template.grav.description",
            Runtime = "PHP 8.x",
            Category = "CMS",
            DownloadUrl = "https://github.com/getgrav/grav/releases/download/2.2.33/grav-v2.2.33.zip",
            RequiresDatabase = false,
            DefaultRootFolder = "site koku",
            Requirements = ["PHP 8.x"],
            AutomaticSetup = ["store.setup.download", "store.setup.extract", "store.setup.php_entrypoint"],
            Featured = true
        },
        new()
        {
            Id = "drupal",
            DisplayName = "Drupal",
            Description = "store.template.drupal.description",
            Runtime = "PHP 8.x",
            Category = "CMS",
            DownloadUrl = "https://ftp.drupal.org/files/projects/drupal-11.4.13.zip",
            RequiresDatabase = true,
            DefaultRootFolder = "site koku",
            Requirements = ["PHP 8.x", "store.requirement.mysql_or_mariadb"],
            AutomaticSetup = ["store.setup.download", "store.setup.extract", "store.setup.php_entrypoint"]
        },
        new()
        {
            // Joomla surum-pinli (Adminer emsali): downloads.joomla.org/latest HTML dondugu icin
            // dogrudan zip veren GitHub release asset'i kullanilir (canli dogrulandi: kokte index.php
            // + installation/ sihirbazi, tek-ust-klasor YOK -> flatten no-op).
            Id = "joomla",
            DisplayName = "Joomla",
            Description = "store.template.joomla.description",
            Runtime = "PHP 8.x",
            Category = "CMS",
            DownloadUrl = "https://github.com/joomla/joomla-cms/releases/download/6.1.1/Joomla_6.1.1-Stable-Full_Package.zip",
            RequiresDatabase = true,
            DefaultRootFolder = "site koku",
            Requirements = ["PHP 8.x", "store.requirement.mysql_or_mariadb"],
            AutomaticSetup = ["store.setup.download", "store.setup.extract", "store.setup.php_entrypoint"]
        },
        new()
        {
            // PrestaShop 9.x GitHub'a zip asset koymuyor; son zip'li kararli seri 8.2.x pinlenir
            // (canli dogrulandi: kokte index.php + prestashop.zip -> index.php tarayicida
            // kendini acar ve kurulum sihirbazini baslatir).
            Id = "prestashop",
            DisplayName = "PrestaShop",
            Description = "store.template.prestashop.description",
            Runtime = "PHP 8.x",
            Category = "E-Ticaret",
            DownloadUrl = "https://github.com/PrestaShop/PrestaShop/releases/download/8.2.7/prestashop_8.2.7.zip",
            RequiresDatabase = true,
            DefaultRootFolder = "site koku",
            Requirements = ["PHP 8.x", "store.requirement.mysql_or_mariadb"],
            AutomaticSetup = ["store.setup.download", "store.setup.extract", "store.setup.php_entrypoint"]
        },
        new()
        {
            Id = "plain-php",
            DisplayName = "PHP Starter",
            Description = "store.template.plain_php.description",
            Runtime = "PHP",
            Category = "Starter",
            DownloadUrl = string.Empty,
            RequiresDatabase = false,
            DefaultRootFolder = "public",
            Requirements = ["PHP"],
            AutomaticSetup = ["store.setup.starter_file"]
        },
        new()
        {
            Id = "aspnet-static",
            DisplayName = "ASP.NET Starter",
            Description = "store.template.aspnet_static.description",
            Runtime = "ASP.NET",
            Category = "Starter",
            DownloadUrl = string.Empty,
            RequiresDatabase = false,
            DefaultRootFolder = "site",
            Requirements = ["IIS"],
            AutomaticSetup = ["store.setup.web_config", "store.setup.starter_page"]
        }
    ];

    private readonly string dataRoot = Path.GetFullPath(
        Environment.ExpandEnvironmentVariables(runtimeOptions.Value.DataRoot));

    public Task<IReadOnlyCollection<AppTemplateDto>> GetTemplatesAsync(CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        return Task.FromResult<IReadOnlyCollection<AppTemplateDto>>(Templates);
    }

    public async Task<AppInstallResultDto> InstallAsync(InstallAppTemplateRequest request, CancellationToken cancellationToken = default)
    {
        var templateId = request.TemplateId?.Trim().ToLowerInvariant() ?? string.Empty;
        var template = Templates.FirstOrDefault(item => item.Id == templateId)
            ?? throw new AppException("store.template_not_found", 404, 404);

        if (template.Id == "laravel")
        {
            await LaravelInstallLock.WaitAsync(cancellationToken);
            try
            {
                // Aynı 409 + servis yedeği kapısı (genel yolla AYNI kural); taşıma EnsureLaravelDestinationReady'de.
                var guarded = await GuardExistingSiteContentAsync(request, cancellationToken);
                var moved = await InstallLaravelAsync(request, cancellationToken);
                return ResultWithBackup(template.Id, guarded, moved);
            }
            finally
            {
                LaravelInstallLock.Release();
            }
        }

        if (template.Id == "roundcube")
        {
            var guarded = await GuardExistingSiteContentAsync(request, cancellationToken);
            var moved = await InstallRoundcubeAsync(request, cancellationToken);
            return ResultWithBackup(template.Id, guarded, moved);
        }

        var destination = await ResolveDestinationAsync(request, cancellationToken);
        Directory.CreateDirectory(destination);

        // H1-12: hedef klasörde panelin koyduğu karşılama dosyaları dışında bir şey varsa 409 ile durulur;
        // yalnız açık onayla ("üstüne kur") ve ÖNCE yedek alındıktan sonra devam edilir.
        var existing = ListUserContent(destination);
        AppInstallBackupInfo? backupInfo = null;
        PreservedConfigFiles? preserved = null;
        if (existing.Count > 0)
        {
            if (!request.CleanInstall)
            {
                throw new AppException(
                    "store.site_has_content",
                    409,
                    409,
                    $"Existing file count: {existing.Count}\r\nExisting entries: {string.Join(", ", existing.Take(10))}");
            }
        }

        // SIRA (müşteri içeriğine EN SON dokunulur): 1) indir + özet doğrula + aç, hepsi geçici klasörde;
        // 2) ancak ondan sonra yedek + içeriği yana al; 3) yayımla; 4) kurulum sonrası adımlar.
        // İndirme düşer/iptal edilir/özet tutmazsa site HİÇ değişmemiş kalır.
        var stage = Path.Combine(dataRoot, "temp", "app-installs", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(stage);
        try
        {
            switch (template.Id)
            {
                case "wordpress":
                    if (PrepareWordPressFiles is not null) await PrepareWordPressFiles(stage, cancellationToken);
                    else await PrepareWordPressFilesAsync(stage, cancellationToken);
                    break;
                case "adminer":
                    await InstallVerifiedAdminerAsync(stage, cancellationToken);
                    break;
                case "grav":
                case "drupal":
                case "joomla":
                case "prestashop":
                    await InstallDownloadableAppAsync(template, stage, cancellationToken);
                    break;
            }

            cancellationToken.ThrowIfCancellationRequested();

            // web.config (PHP handler, WAF kuralları) ve .user.ini (PHP limitleri) YERİNDE KALIR; bayt kopyası HER ZAMAN alınır:
            // paketin kökünde web.config varsa kopyalama onu ezer (site "boş" sayılsa bile panelin PHP handler'ı gider).
            preserved = PreservedConfigFiles.Capture(destination);
            if (existing.Count > 0)
            {
                backupInfo = await BackUpExistingContentAsync(request, destination, existing, cancellationToken);
            }

            var keepNames = backupInfo is null
                ? new HashSet<string>(StringComparer.OrdinalIgnoreCase)
                : new HashSet<string>(new DirectoryInfo(destination).EnumerateFileSystemInfos().Select(item => item.Name), StringComparer.OrdinalIgnoreCase);
            (string Url, string User, string Password)? wordpressAdmin = null;
            // Kopyalamadan ÖNCE ölç: sitede PHP handler'ı vardı mı? (paket kök web.config'i yazıp ezebilir)
            var hadPhpHandler = HasPhpHandler(destination);
            var phpNotEnabled = false;
            try
            {
                CopyDirectory(stage, destination);
                AppInstallJournal.MarkPublished(dataRoot, backupInfo?.JournalId);
                switch (template.Id)
                {
                    case "wordpress":
                        wordpressAdmin = await InstallWordPressAsync(request, destination, cancellationToken);
                        break;
                    case "plain-php":
                        // phpinfo() HİÇ bırakılmaz: sürüm, yol ve ortam bilgisini herkese açar. Sıradan başlangıç sayfası.
                        await File.WriteAllTextAsync(Path.Combine(destination, "index.php"), PlainPhpStarterPage, cancellationToken);
                        break;
                    case "aspnet-static":
                        await File.WriteAllTextAsync(Path.Combine(destination, "web.config"), """
                            <?xml version="1.0" encoding="utf-8"?>
                            <configuration>
                              <system.webServer>
                                <defaultDocument>
                                  <files>
                                    <add value="index.html" />
                                  </files>
                                </defaultDocument>
                              </system.webServer>
                            </configuration>
                            """, cancellationToken);
                        await File.WriteAllTextAsync(
                            Path.Combine(destination, "index.html"),
                            "<h1>AdaPanel ASP.NET starter</h1>",
                            cancellationToken);
                        break;
                }

                cancellationToken.ThrowIfCancellationRequested();
                // TÜM PHP app'leriyle ortak güvence: placeholder index.html kaldır + index.php varsayılan
                // belge (yoksa). index.php olmayan kökte (aspnet-static) no-op. Laravel/Roundcube kendi
                // web.config'ini (index.php'li) yazdığından korunur.
                Iis.WebAppPublisher.EnsurePhpEntry(destination);

                preserved?.MergeBack(destination);
                var enforcePhp = template.Runtime.Equals("PHP", StringComparison.OrdinalIgnoreCase) && (backupInfo is not null || hadPhpHandler);
                if (enforcePhp)
                {
                    // Handler'lı (ya da üstüne kurulan) her PHP sitesinin kurulum sonunda ".php çalışır mı" ÖLÇÜLÜR (yoksa PHP yeniden atanır).
                    await EnsurePhpHandlerAsync(request, destination, cancellationToken);
                }
                else if (template.Runtime.Equals("PHP", StringComparison.OrdinalIgnoreCase))
                {
                    // Engelleyici DEĞİL (handler'ı hiç olmayan site eskiden de böyle kurulurdu) ama sessiz de değil:
                    // efektif (applicationHost mirası dahil) yapılandırmada .php işleyicisi YOKSA sonuç ve ekran uyarır.
                    phpNotEnabled = await IsPhpMissingAsync(request, destination, cancellationToken);
                }
            }
            catch (Exception installFailure) when (backupInfo is not null)
            {
                // İçerik taşındıktan sonra kurulum düştü ya da iptal edildi: müşterinin dosyaları YERİNE konur.
                logger.LogWarning(installFailure, "Uygulama kurulumu başarısız; mevcut içerik geri konuluyor: {Destination}", destination);
                RollbackGenericInstall(destination, keepNames, backupInfo, preserved);
                AppInstallJournal.Delete(dataRoot, backupInfo.JournalId);
                throw;
            }

            AppInstallJournal.Delete(dataRoot, backupInfo?.JournalId);
            return new AppInstallResultDto
            {
                TemplateId = template.Id,
                RequiresManualSetup = template.Id == "wordpress" && wordpressAdmin is null,
                AdminUrl = wordpressAdmin?.Url ?? string.Empty,
                AdminUser = wordpressAdmin?.User ?? string.Empty,
                AdminPassword = wordpressAdmin?.Password ?? string.Empty,
                PhpNotEnabled = phpNotEnabled,
                PreviousEntryCount = backupInfo?.EntryCount ?? 0,
                BackupId = backupInfo?.BackupId ?? string.Empty,
                BackupPath = backupInfo?.BackupPath ?? string.Empty,
                PreservedFolder = backupInfo?.PreservedFolder ?? string.Empty
            };
        }
        finally
        {
            TryDeleteDirectory(stage);
        }
    }

    internal const string PlainPhpStarterPage = """
        <?php
        // AdaPanel starter file: replace this file with your own application.
        ?><!doctype html>
        <html lang="en">
        <head><meta charset="utf-8"><title>PHP site is ready</title></head>
        <body><h1>PHP site is ready</h1><p>Replace <code>index.php</code> with your own application.</p></body>
        </html>
        """;

    internal sealed record AppInstallBackupInfo(int EntryCount, string BackupId, string BackupPath, string PreservedFolder,
        IReadOnlyList<SidelinedEntry> Sidelined)
    {
        public string? JournalId { get; init; }
    }

    /// <summary>
    /// Yana alınan içeriğin yeri: panelin veri kökü altı (web'den ERİŞİLEMEZ). Veri kökü başka bir sürücüdeyse klasör
    /// taşıması çalışmaz; yalnız o durumda eski kardeş klasöre düşülür.
    /// </summary>
    private string BuildSidelinePath(string destination)
    {
        var trimmed = Path.GetFullPath(destination).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        var label = Path.GetFileName(trimmed);
        var root = Path.Combine(dataRoot, "app-install-previous");
        if (string.Equals(Path.GetPathRoot(root), Path.GetPathRoot(trimmed), StringComparison.OrdinalIgnoreCase)
            && !trimmed.StartsWith(Path.GetFullPath(root), StringComparison.OrdinalIgnoreCase))
        {
            var path = Path.Combine(root, $"{label}_{DateTime.Now:yyyyMMdd_HHmmss}_{Guid.NewGuid().ToString("N")[..6]}");
            // İçine yazmadan ÖNCE kapalı ACL (SYSTEM/Administrators): kopyada wp-config.php/.env gibi sırlar olabilir.
            DataRootHardeningService.EnsureSecureDirectory(root);
            DataRootHardeningService.EnsureSecureDirectory(path);
            return path;
        }

        var sibling = ContentSideline.BuildSiblingPath(destination, "yedek");
        DataRootHardeningService.EnsureSecureDirectory(sibling);
        return sibling;
    }

    internal static AppInstallResultDto ResultWithBackup(string templateId, AppInstallBackupInfo? info, DestinationPreparation? moved = null) => new()
    {
        TemplateId = templateId,
        PreviousEntryCount = info?.EntryCount ?? moved?.Sidelined.Count ?? 0,
        SkippedRules = moved?.SkippedRules.ToArray() ?? [],
        BackupId = info?.BackupId ?? string.Empty,
        BackupPath = info?.BackupPath ?? string.Empty,
        // Müşterinin taşınan içeriğinin yeri başarı ekranında gösterilir.
        PreservedFolder = info?.PreservedFolder ?? moved?.SidelineDirectory ?? string.Empty
    };

    /// <summary>Taşınmayıp yerinde bırakılan yapılandırma dosyalarının özgün baytları (web.config, .user.ini).</summary>
    internal sealed class PreservedConfigFiles
    {
        private static readonly string[] Names = ["web.config", ".user.ini"];
        private readonly Dictionary<string, byte[]> originals = new(StringComparer.OrdinalIgnoreCase);

        public static PreservedConfigFiles Capture(string root)
        {
            var result = new PreservedConfigFiles();
            foreach (var name in Names)
            {
                var path = Path.Combine(root, name);
                if (File.Exists(path)) result.originals[name] = File.ReadAllBytes(path);
            }

            return result;
        }

        /// <summary>Kurulum sonrası: kurulum web.config'i değiştirdiyse özgün handler/kural/başlık düğümleri geri eklenir; .user.ini silindiyse geri yazılır.</summary>
        public void MergeBack(string root)
        {
            if (originals.TryGetValue(".user.ini", out var ini) && !File.Exists(Path.Combine(root, ".user.ini")))
            {
                File.WriteAllBytes(Path.Combine(root, ".user.ini"), ini);
            }

            if (!originals.TryGetValue("web.config", out var original))
            {
                return;
            }

            var path = Path.Combine(root, "web.config");
            if (!File.Exists(path))
            {
                File.WriteAllBytes(path, original);
                return;
            }

            if (File.ReadAllBytes(path).AsSpan().SequenceEqual(original))
            {
                return;
            }

            MergeXml(original, path, includeHandlers: true);
        }

        /// <summary>Özgün web.config baytlarındaki handler/kural/başlık düğümlerini hedef dosyaya, hedefte olmayanları ekleyerek birleştirir.</summary>
        /// <summary>Kuralın eylemi isteği ENGELLİYOR mu (WAF: AbortRequest/CustomResponse)? Yönlendirme/yeniden yazma kuralları engelleyici değildir.</summary>
        internal static bool IsBlockingRule(XElement rule)
        {
            var type = (string?)rule.Element("action")?.Attribute("type");
            return string.Equals(type, "AbortRequest", StringComparison.OrdinalIgnoreCase)
                   || string.Equals(type, "CustomResponse", StringComparison.OrdinalIgnoreCase);
        }

        public static void MergeXml(byte[] original, string path, bool includeHandlers, bool blockingRulesOnly = false, ICollection<string>? skippedRules = null)
        {
            {
            var before = XDocument.Parse(Encoding.UTF8.GetString(original).TrimStart('\uFEFF'));
            var after = XDocument.Load(path, LoadOptions.PreserveWhitespace);
            var oldServer = before.Root?.Element("system.webServer");
            if (blockingRulesOnly && oldServer?.Element("rewrite")?.Element("rules") is { } oldRules)
            {
                // Eski yönlendirme/yeniden yazma kuralları YENİ uygulamanın önüne eklenmez (uygulamayı bozar); atlananlar bildirilir.
                foreach (var rule in oldRules.Elements("rule").Where(rule => !IsBlockingRule(rule)).ToArray())
                {
                    skippedRules?.Add((string?)rule.Attribute("name") ?? "(unnamed)");
                    rule.Remove();
                }
            }

            var newRoot = after.Root ?? throw new IOException("web.config has no root element.");
            if (oldServer is null) return;
            var newServer = newRoot.Element("system.webServer");
            if (newServer is null) { newServer = new XElement("system.webServer"); newRoot.Add(newServer); }
            foreach (var child in oldServer.Elements().Where(item => includeHandlers || item.Name != "handlers"))
            {
                var counterpart = newServer.Element(child.Name);
                if (counterpart is null)
                {
                    if (child.Name == "rewrite" && blockingRulesOnly && child.Element("rules")?.HasElements != true)
                    {
                        continue; // atlanan kurallardan sonra boş kaldı
                    }

                    newServer.Add(new XElement(child));
                }
                else if (child.Name == "rewrite" || child.Name == "handlers" || child.Name == "httpProtocol")
                {
                    // Koleksiyonlar: yeni dosyada olmayan (ad/anahtar bazında) özgün girdiler eklenir.
                    var oldItems = child.Name == "rewrite" ? child.Element("rules")?.Elements() : child.Name == "httpProtocol" ? child.Element("customHeaders")?.Elements() : child.Elements();
                    var target = child.Name == "rewrite" ? counterpart.Element("rules") : child.Name == "httpProtocol" ? counterpart.Element("customHeaders") : counterpart;
                    if (oldItems is null) continue;
                    if (target is null)
                    {
                        target = new XElement(child.Name == "rewrite" ? "rules" : "customHeaders");
                        counterpart.Add(target);
                    }

                    var present = target.Elements().Select(item => (string?)item.Attribute("name") ?? (string?)item.Attribute("path")).ToHashSet();
                    foreach (var item in oldItems.Where(item => !present.Contains((string?)item.Attribute("name") ?? (string?)item.Attribute("path"))))
                    {
                        target.AddFirst(new XElement(item));
                    }
                }
            }

            after.Save(path);
            }
        }

        public void Restore(string root)
        {
            foreach (var (name, bytes) in originals)
            {
                File.WriteAllBytes(Path.Combine(root, name), bytes);
            }
        }
    }

    private void RollbackGenericInstall(string destination, HashSet<string> keepNames, AppInstallBackupInfo info, PreservedConfigFiles? preserved)
    {
        var failed = new List<string>();
        try
        {
            foreach (var item in new DirectoryInfo(destination).EnumerateFileSystemInfos().ToArray())
            {
                if (keepNames.Contains(item.Name)) continue;
                try
                {
                    if (item is DirectoryInfo directory) ContentSideline.DeleteTreeWithoutFollowingLinks(directory.FullName); else item.Delete();
                }
                catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
                {
                    failed.Add(item.Name);
                }
            }

            ContentSideline.MoveBack(destination, info.Sidelined, (entry, exception) =>
            {
                failed.Add(entry.Name);
                logger.LogError(exception, "'{Entry}' geri konamadı; veri kaybolmadı, şurada duruyor: {Path}", entry.Name, entry.SidelinePath);
            });
            preserved?.Restore(destination);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            failed.Add(exception.Message);
        }

        if (failed.Count > 0)
        {
            // Geri koyma da düştü: veri silinmedi, yeri söylenir.
            throw new AppException("store.restore_failed", 500, 500, $"Folder={info.PreservedFolder}\r\nEntries: {string.Join(", ", failed.Take(10))}");
        }

        ContentSideline.RemoveIfEmpty(info.PreservedFolder);
    }

    /// <summary>PHP şablonu kurulumundan sonra .php'nin açılabildiği yapılandırmayı ÖLÇER; eksikse PHP yeniden atanır, yine yoksa hata verir.</summary>
    private async Task EnsurePhpHandlerAsync(InstallAppTemplateRequest request, string destination, CancellationToken cancellationToken)
    {
        // Hedef klasör verildiyse o klasör sitenin kökü DEĞİLDİR: sitenin handler'ı orada ölçülmez.
        if (HasPhpHandler(destination) || string.IsNullOrWhiteSpace(request.SiteName) || !string.IsNullOrWhiteSpace(request.TargetPath))
        {
            return;
        }

        var php = await EnsurePhpRuntimeAsync(cancellationToken);
        await phpService.SetSitePhpVersionAsync(request.SiteName.Trim(), new SetSitePhpVersionRequest { ComponentId = php.ComponentId }, cancellationToken);
        if (!HasPhpHandler(destination))
        {
            throw new AppException("store.php_handler_missing", 500, 500);
        }
    }

    /// <summary>true = ölçüldü ve ".php" işleyicisi YOK. Dosyada olmayan işleyici sunucu geneli (applicationHost) mirasından gelebilir; ölçüm efektif yapılandırmadandır.</summary>
    private async Task<bool> IsPhpMissingAsync(InstallAppTemplateRequest request, string destination, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(request.SiteName) || !string.IsNullOrWhiteSpace(request.TargetPath) || HasPhpHandler(destination))
        {
            return false;
        }

        try
        {
            return await phpService.SiteHasEffectivePhpHandlerAsync(request.SiteName.Trim(), cancellationToken) == false;
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            logger.LogWarning(exception, "Etkin PHP işleyicisi ölçülemedi, uyarı verilmedi: {Site}", request.SiteName);
            return false;
        }
    }

    internal static bool HasPhpHandler(string root)
    {
        try
        {
            var path = Path.Combine(root, "web.config");
            return File.Exists(path)
                && XDocument.Load(path).Root?.Element("system.webServer")?.Element("handlers")?.Elements("add")
                    .Any(item => ((string?)item.Attribute("path") ?? string.Empty).Equals("*.php", StringComparison.OrdinalIgnoreCase)) == true;
        }
        catch (Exception exception) when (exception is System.Xml.XmlException or IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    /// <summary>Laravel/Roundcube için: dolu siteyi 409 ile durdurur; onay varsa servis yedeğini alır (taşıma ayrıca yapılır).</summary>
    private async Task<AppInstallBackupInfo?> GuardExistingSiteContentAsync(InstallAppTemplateRequest request, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(request.SiteName))
        {
            return null; // kendi hata yolu (store.site_required) devam eder
        }

        var site = await iisSiteService.GetSiteAsync(request.SiteName.Trim(), cancellationToken);
        var existing = ListUserContent(ResolveApplicationRoot(site)).Where(name => !name.Equals("App_Data", StringComparison.OrdinalIgnoreCase)).ToArray();
        if (existing.Length == 0)
        {
            return null;
        }

        if (!request.CleanInstall)
        {
            throw new AppException("store.site_has_content", 409, 409,
                $"Existing file count: {existing.Length}\r\nExisting entries: {string.Join(", ", existing.Take(10))}");
        }

        var (backupId, backupPath) = await TakeSiteBackupAsync(request, cancellationToken);
        return new AppInstallBackupInfo(existing.Length, backupId, backupPath, string.Empty, []);
    }

    /// <summary>
    /// Hedefteki müşteri içeriği: panelin siteye koyduğu karşılama sayfası (işaretli index.html) SAYILMAZ.
    /// Boş klasör de sayılmaz. Okunamayan klasör "dolu" kabul edilir (kapalı başarısız).
    /// </summary>
    internal static IReadOnlyList<string> ListUserContent(string destination)
    {
        if (!Directory.Exists(destination))
        {
            return [];
        }

        var result = new List<string>();
        foreach (var item in new DirectoryInfo(destination).EnumerateFileSystemInfos())
        {
            if (item is FileInfo file && IsPanelOwnedFile(file))
            {
                continue;
            }

            result.Add(item.Name);
        }

        return result;
    }

    /// <summary>
    /// Panelin yeni siteye koyduğu dosyalar (YALNIZ işaretle): index.html/index.php işaret taşır; web.config işaret taşır
    /// ya da yalnız panelin yazdığı öğeleri (PHP handler, varsayılan belge, istek sınırı) içerir. .user.ini yapılandırmadır,
    /// veri sayılmaz (yerinde korunur).
    /// </summary>
    private static bool IsPanelOwnedFile(FileInfo file)
    {
        if (string.Equals(file.Name, ".user.ini", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        var isStarter = file.Name.Equals("index.html", StringComparison.OrdinalIgnoreCase)
                        || file.Name.Equals("index.php", StringComparison.OrdinalIgnoreCase)
                        || file.Name.Equals("web.config", StringComparison.OrdinalIgnoreCase);
        if (!isStarter)
        {
            return false;
        }

        if (IsPanelStarterPage(file))
        {
            return true;
        }

        return file.Name.Equals("web.config", StringComparison.OrdinalIgnoreCase) && IsPanelOnlyWebConfig(file);
    }

    private static bool IsPanelOnlyWebConfig(FileInfo file)
    {
        try
        {
            var root = XDocument.Load(file.FullName).Root;
            if (root is null || root.Name != "configuration" || root.Elements().Any(item => item.Name != "system.webServer"))
            {
                return false;
            }

            var server = root.Element("system.webServer");
            if (server is null) return true;
            foreach (var child in server.Elements())
            {
                var ok = child.Name.LocalName switch
                {
                    "defaultDocument" => true,
                    "handlers" => child.Elements().All(item => ((string?)item.Attribute("name") ?? string.Empty).StartsWith("AdaPanel.Php.", StringComparison.OrdinalIgnoreCase)),
                    "security" => child.Elements().All(item => item.Name == "requestFiltering"),
                    _ => false
                };
                if (!ok) return false;
            }

            return true;
        }
        catch (Exception exception) when (exception is System.Xml.XmlException or IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    private static bool IsPanelStarterPage(FileInfo file)
    {
        try
        {
            return file.Length <= 64 * 1024 && File.ReadAllText(file.FullName).Contains(Iis.StarterPage.Marker, StringComparison.Ordinal);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    /// <summary>
    /// "Üstüne kur" onayı sonrası: (1) varsa siteye bağlı mevcut yedek hizmetiyle dosya yedeği, (2) içeriği kardeş
    /// "_yedek_" klasörüne taşıma. Biri başarısızsa kurulum HİÇ BAŞLAMAZ (hiçbir dosya değişmez).
    /// </summary>
    private async Task<(string BackupId, string BackupPath)> TakeSiteBackupAsync(InstallAppTemplateRequest request, CancellationToken cancellationToken)
    {
        var backupId = string.Empty;
        var backupPath = string.Empty;
        if (!string.IsNullOrWhiteSpace(request.SiteName))
        {
            if (backupService is null)
            {
                throw new AppException("store.backup_unavailable", 500, 500);
            }

            try
            {
                var record = await backupService.BackupSiteAsync(new BackupSiteRequest
                {
                    SiteName = request.SiteName.Trim(),
                    IncludeFiles = true,
                    IncludeConfig = false,
                    IncludeMail = false
                }, cancellationToken);
                if (record is null
                    || string.IsNullOrWhiteSpace(record.Id)
                    || record.Status.Contains("error", StringComparison.OrdinalIgnoreCase)
                    || record.Status.Contains("fail", StringComparison.OrdinalIgnoreCase))
                {
                    throw new AppException("store.backup_failed", 500, 500, $"Status={record?.Status}");
                }

                backupId = record.Id;
                backupPath = string.IsNullOrWhiteSpace(record.RemoteUri) ? record.Path : record.RemoteUri;
            }
            catch (OperationCanceledException) { throw; }
            catch (AppException) { throw; }
            catch (Exception exception)
            {
                logger.LogWarning(exception, "Kurulum öncesi site yedeği alınamadı, kurulum başlatılmadı: {Site}", request.SiteName);
                throw new AppException("store.backup_failed", 500, 500, exception.Message);
            }
        }

        return (backupId, backupPath);
    }

    /// <summary>Klasörü zip'ler; bağlantılara (junction/symlink) GİRMEZ (sitenin dışındaki dosyalar yedeğe girmesin, okunmasın).</summary>
    internal static void ZipWithoutLinks(string source, string zipPath)
    {
        using var stream = File.Create(zipPath);
        using var archive = new ZipArchive(stream, ZipArchiveMode.Create);
        // Listelenemeyen klasör IOException ile durdurur: eksik zip "tam yedek" sayılmasın (çağıran yarım zip'i siler).
        foreach (var item in ContentSideline.WalkWithoutLinks(source, (failedPath, failure) => throw new IOException($"{failedPath}: {failure.Message}", failure)))
        {
            var relative = Path.GetRelativePath(source, item.FullName).Replace('\\', '/');
            if (item is DirectoryInfo)
            {
                archive.CreateEntry(relative + "/");
            }
            else
            {
                archive.CreateEntryFromFile(item.FullName, relative, CompressionLevel.Fastest);
            }
        }
    }

    /// <summary>Test dikişi: verilen yolun bulunduğu sürücünün boş baytı (varsayılan DriveInfo).</summary>
    internal Func<string, long>? FreeSpaceProvider { get; init; }

    /// <summary>Yedek yazılmadan ÖNCE: kaynak klasörün boyutu kadar (+%10, en az 64 MB) boş alan yoksa kurulum BAŞLAMAZ.</summary>
    private void EnsureFreeSpace(string sourceFolder, string targetFolder)
    {
        // Ölçülemeyen klasör hatayı yutmaz: IOException çağıranda store.backup_failed olur, kurulum başlamaz.
        long needed = ContentSideline.WalkWithoutLinks(sourceFolder, (failedPath, failure) => throw new IOException($"{failedPath}: {failure.Message}", failure))
            .OfType<FileInfo>().Sum(file => file.Length);

        needed += Math.Max(64L * 1024 * 1024, needed / 10);
        long free;
        try
        {
            var probe = Path.GetFullPath(targetFolder);
            free = FreeSpaceProvider is not null ? FreeSpaceProvider(probe) : new DriveInfo(Path.GetPathRoot(probe)!).AvailableFreeSpace;
        }
        catch (Exception exception) when (exception is IOException or ArgumentException or UnauthorizedAccessException)
        {
            throw new AppException("store.insufficient_space", 507, 507, $"Cannot measure free space: {exception.Message}");
        }

        if (free < needed)
        {
            throw new AppException("store.insufficient_space", 507, 507, $"Needed={needed}\r\nFree={free}\r\nFolder={targetFolder}");
        }
    }

    private async Task<(string BackupId, string BackupPath)> ZipFolderBackupAsync(string destination, CancellationToken cancellationToken)
    {
        var directory = Path.Combine(dataRoot, "app-install-backups");
        var name = $"{Path.GetFileName(destination.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar))}_{DateTime.Now:yyyyMMdd_HHmmss}_{Guid.NewGuid().ToString("N")[..6]}.zip";
        var path = Path.Combine(directory, name);
        try
        {
            EnsureFreeSpace(destination, directory);
            DataRootHardeningService.EnsureSecureDirectory(directory);
            await Task.Run(() => ZipWithoutLinks(destination, path), cancellationToken);
            return (name, path);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            try { File.Delete(path); } catch (Exception cleanup) when (cleanup is IOException or UnauthorizedAccessException) { }
            logger.LogWarning(exception, "Hedef klasör yedeği alınamadı, kurulum başlatılmadı: {Destination}", destination);
            throw new AppException("store.backup_failed", 500, 500, exception.Message);
        }
    }

    private async Task<AppInstallBackupInfo> BackUpExistingContentAsync(
        InstallAppTemplateRequest request,
        string destination,
        IReadOnlyList<string> existing,
        CancellationToken cancellationToken)
    {
        var (backupId, backupPath) = string.IsNullOrWhiteSpace(request.TargetPath)
            ? await TakeSiteBackupAsync(request, cancellationToken)
            : (string.Empty, string.Empty);
        if (string.IsNullOrWhiteSpace(request.SiteName) || !string.IsNullOrWhiteSpace(request.TargetPath))
        {
            // Hedef klasörlü kurulumda (site adı verilmiş olsa bile) site yedeği YANLIŞ klasörü yedekler; servis yedeği atlanır: klasörün zip'i panel veri kökünde
            // (web'den erişilemez) alınır; alınamazsa kurulum BAŞLAMAZ.
            (backupId, backupPath) = await ZipFolderBackupAsync(destination, cancellationToken);
        }

        var sideline = BuildSidelinePath(destination);
        // web.config ve .user.ini taşınmaz (PHP handler, WAF kuralları, PHP limitleri yerinde kalır).
        var wanted = new HashSet<string>(existing.Where(name => !name.Equals("web.config", StringComparison.OrdinalIgnoreCase)), StringComparer.OrdinalIgnoreCase);
        IReadOnlyList<SidelinedEntry> moved;
        // Taşıma kaydı taşımadan ÖNCE diske yazılır: panel burada ölürse açılışta içerik geri konur.
        var journalId = AppInstallJournal.Begin(dataRoot, destination, sideline, wanted);
        try
        {
            moved = ContentSideline.MoveAside(destination, sideline, item => wanted.Contains(item.Name));
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            // Kayıt yalnız HER ŞEY geri döndüyse silinir (yarım taşımada kayıt kalır, açılışta kurtarma/uyarı çalışır).
            AppInstallJournal.DeleteIfRestored(dataRoot, journalId);
            throw new AppException("store.preserve_failed", 500, 500, $"Destination={destination}\r\n{exception.Message}");
        }
        catch
        {
            AppInstallJournal.DeleteIfRestored(dataRoot, journalId);
            throw;
        }

        return new AppInstallBackupInfo(existing.Count, backupId, backupPath, sideline, moved) { JournalId = journalId };
    }

    // WordPress için gereken/önerilen PHP eklentileri. mysqli OLMADAN WordPress DB'ye HİÇ bağlanamaz (en kritik).
    private static readonly string[] WordPressExtensions =
    {
        "mysqli", "pdo_mysql", "mbstring", "gd", "curl", "exif", "intl", "zip", "openssl", "fileinfo"
    };

    /// <summary>
    /// Surum-pinli katalog paketlerinin SHA256'si (anahtar: sablon kimligi). Pinli adres + pinli ozet:
    /// "latest" suruklenen adres yok, cunku kaynakta degisen bir paketin ozeti onceden bilinemez.
    /// Joomla/PrestaShop/Grav ozetleri GitHub'in release asset 'digest' alaniyla birebir ayni;
    /// Drupal ozeti ftp.drupal.org'dan indirilip hesaplandi (Drupal yalniz MD5 yayinlar).
    /// Surum yukseltirken URL ve ozet BIRLIKTE degisir; ozetsiz sablon kurulmaz (kapali basarisiz).
    /// </summary>
    internal static readonly IReadOnlyDictionary<string, string> PinnedPackageSha256 =
        new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["grav"] = "36f0262d7ad188fd49113bed0b54f7f27d4181c5e9b45d81e00d7eed4878d007",
            ["drupal"] = "fe50038778f70919fb4e3133cbe62207ce5dc6a462f3afe1f642be45884a9ac5",
            ["joomla"] = "bc27840f38687da105dc5f8a00f94f688b46526379f075fc67020c8d1d8d6e7a",
            ["prestashop"] = "0ef5e69fb3d0e37c0993d7ad4f67140c26156f550b1ca91c5b8131b76e17f3ab"
        };

    // Genel indirilebilir PHP uygulaması (Grav, Drupal ...): resmi zip'i geçici alana indir+aç, tek üst
    // klasörü düzleştir, site köküne kopyala. WordPress ile aynı kanıtlanmış akış (workspace→flatten→copy).
    private async Task InstallDownloadableAppAsync(AppTemplateDto template, string destination, CancellationToken cancellationToken)
    {
        var workspace = Path.Combine(dataRoot, "temp", "app-installs", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(workspace);
        try
        {
            if (!PinnedPackageSha256.TryGetValue(template.Id, out var pinnedSha256))
            {
                // KAPALI BASARISIZ: ozeti bilinmeyen paket indirilmez bile.
                throw new AppException("store.integrity_unavailable", 422, 422, $"Template={template.Id}");
            }

            await DownloadAndExtractZipAsync(template.DownloadUrl, pinnedSha256, PackageHashKind.Sha256, workspace, cancellationToken);
            FlattenSingleTopDirectory(workspace);
            CopyDirectory(workspace, destination);
        }
        finally
        {
            TryDeleteDirectory(workspace);
        }
    }

    private async Task<(string Url, string User, string Password)?> InstallWordPressAsync(InstallAppTemplateRequest request, string destination, CancellationToken cancellationToken)
    {
        // Dosyalar bu noktada ZATEN yayımlandı (indirme/özet/açma InstallAsync'te geçici klasörde bitti).
        // Files remain available for WordPress's manual setup if automatic bootstrapping fails.
        // Cancellation is still cancellation, even after package publication.
        try
        {
            var (phpComponentId, phpExecutable) = await EnsurePhpRuntimeAsync(cancellationToken);
            await phpService.EnsureExtensionsAsync(phpComponentId, WordPressExtensions, cancellationToken);
            var (dbName, dbUser, dbPassword) = await ProvisionWordPressDatabaseAsync(request, cancellationToken);
            WriteWordPressConfig(destination, dbName, dbUser, dbPassword);
            logger.LogInformation("WordPress veritabanı sağlandı (site {Site}): db={Db} user={User}", request.SiteName, dbName, dbUser);
            return await TryInstallWordPressCoreAsync(request, destination, phpExecutable, cancellationToken);
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception exception)
        {
            logger.LogWarning(exception, "WordPress DB/wp-config otomatik kurulamadı (dosyalar kuruldu): {Site}", request.SiteName);
            return null;
        }
    }

    private async Task PrepareWordPressFilesAsync(string destination, CancellationToken cancellationToken)
    {
        var package = await ResolveWordPressPackageAsync(cancellationToken);
        var workspace = Path.Combine(dataRoot, "temp", "app-installs", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(workspace);

        try
        {
            await DownloadAndExtractZipAsync(
                package.DownloadUrl,
                package.PackageSha1,
                PackageHashKind.Sha1,
                workspace,
                cancellationToken);
            FlattenSingleTopDirectory(workspace);
            await VerifyWordPressFilesAsync(workspace, package.Version, cancellationToken);
            CopyDirectory(workspace, destination);
        }
        finally
        {
            TryDeleteDirectory(workspace);
        }

    }

    // wp-cli ile WordPress çekirdek kurulumunu tamamlar (admin hesabı + site başlığı). Başarılıysa giriş bilgilerini döner;
    // başarısızsa (ör. zaten kurulu) null → kullanıcı WP'nin "5 dakikalık" ekranını kullanır. PHP CLI + DB + wp-config gerekir.
    private async Task<(string Url, string User, string Password)?> TryInstallWordPressCoreAsync(
        InstallAppTemplateRequest request,
        string destination,
        string phpExecutable,
        CancellationToken cancellationToken)
    {
        try
        {
            var wpCli = await EnsureWpCliAsync(cancellationToken);
            var (url, title) = await ResolveSiteUrlAndTitleAsync(request, cancellationToken);
            var host = new Uri(url).Host;
            const string adminUser = "admin";
            var adminPassword = "Wp!" + Convert.ToHexString(RandomNumberGenerator.GetBytes(8)).ToLowerInvariant();
            var adminEmail = host.Contains('.') ? $"admin@{host}" : "admin@example.com";

            var arguments =
                $"\"{wpCli}\" --path=\"{destination}\" core install " +
                $"--url=\"{url}\" --title=\"{title}\" --admin_user=\"{adminUser}\" " +
                $"--admin_password=\"{adminPassword}\" --admin_email=\"{adminEmail}\" --skip-email";

            var result = await ProcessRunner.RunAsync(
                phpExecutable,
                arguments,
                cancellationToken: cancellationToken,
                timeout: TimeSpan.FromMinutes(5));

            if (result.ExitCode != 0)
            {
                logger.LogWarning("wp core install başarısız ({Site}): {Error}", request.SiteName, result.StandardError);
                return null;
            }

            return ($"{url.TrimEnd('/')}/wp-admin/", adminUser, adminPassword);
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception exception)
        {
            logger.LogWarning(exception, "wp-cli core install hatası ({Site})", request.SiteName);
            return null;
        }
    }

    // wp-cli.phar'ı indirir (yoksa) ve yolunu döner. Tool dizininde önbelleklenir.
    private async Task<string> EnsureWpCliAsync(CancellationToken cancellationToken)
    {
        var directory = Path.Combine(dataRoot, "tools", "wp-cli");
        Directory.CreateDirectory(directory);
        var phar = Path.Combine(directory, "wp-cli.phar");
        if (File.Exists(phar) && new FileInfo(phar).Length > 1_000_000)
        {
            return phar;
        }

        var client = httpClientFactory.CreateClient();
        client.Timeout = TimeSpan.FromMinutes(5);
        var bytes = await client.GetByteArrayAsync(
            "https://raw.githubusercontent.com/wp-cli/builds/gh-pages/phar/wp-cli.phar",
            cancellationToken);
        await File.WriteAllBytesAsync(phar, bytes, cancellationToken);
        return phar;
    }

    // Sitenin URL'sini (ilk host-header binding'inden) ve başlığını çözer. Host yoksa site adına/localhost'a düşer.
    private async Task<(string Url, string Title)> ResolveSiteUrlAndTitleAsync(InstallAppTemplateRequest request, CancellationToken cancellationToken)
    {
        var host = string.Empty;
        try
        {
            var site = await iisSiteService.GetSiteAsync(request.SiteName, cancellationToken);
            host = site.Bindings
                .Select(binding => binding.HostName)
                .FirstOrDefault(name => !string.IsNullOrWhiteSpace(name)) ?? string.Empty;
        }
        catch
        {
            // site okunamazsa aşağıda fallback
        }

        if (string.IsNullOrWhiteSpace(host))
        {
            host = string.IsNullOrWhiteSpace(request.SiteName) ? "localhost" : request.SiteName.Trim();
        }

        return ($"http://{host}", host);
    }

    // WordPress için yerel MySQL/MariaDB veritabanı + kullanıcı oluşturur (kullanıcı bu DB'ye tam yetki alır, site'ye
    // bağlanır → site silinince cascade gider). Ad çakışırsa kısa rastgele son ekle benzersizleştirir.
    private async Task<(string Db, string User, string Password)> ProvisionWordPressDatabaseAsync(
        InstallAppTemplateRequest request,
        CancellationToken cancellationToken)
    {
        var engine = await ResolveWordPressDbEngineAsync(cancellationToken);
        var basis = ResourceNaming.DatabaseNameFromSite(
            string.IsNullOrWhiteSpace(request.SiteName) ? "wordpress" : request.SiteName);
        if (string.IsNullOrWhiteSpace(basis))
        {
            basis = "wordpress";
        }

        var password = "Wp1!" + Convert.ToHexString(RandomNumberGenerator.GetBytes(12)).ToLowerInvariant();
        var dbName = basis;
        var dbUser = (basis.Length > 26 ? basis[..26] : basis) + "_u";

        for (var attempt = 0; ; attempt++)
        {
            try
            {
                await databaseService.CreateDatabaseAsync(
                    new CreateDatabaseRequest
                    {
                        Engine = engine,
                        Name = dbName,
                        UserName = dbUser,
                        Password = password,
                        SiteName = request.SiteName
                    },
                    cancellationToken);
                return (dbName, dbUser, password);
            }
            catch (AppException exception) when (exception.MessageKey == "database.database_already_exists" && attempt < 5)
            {
                var suffix = Convert.ToHexString(RandomNumberGenerator.GetBytes(2)).ToLowerInvariant();
                dbName = (basis.Length > 24 ? basis[..24] : basis) + "_" + suffix;
                dbUser = (basis.Length > 22 ? basis[..22] : basis) + "_" + suffix + "u";
            }
        }
    }

    // Kurulu MySQL/MariaDB motorunu seç (WordPress için). Yoksa "mariadb" (panel varsayılanı; yoksa CreateDatabaseAsync net hata verir).
    private async Task<string> ResolveWordPressDbEngineAsync(CancellationToken cancellationToken)
    {
        try
        {
            var engines = await databaseService.GetEnginesAsync(cancellationToken);
            var installed = engines.Where(item => item.Installed).Select(item => item.Engine).ToList();
            if (installed.Any(item => string.Equals(item, "mariadb", StringComparison.OrdinalIgnoreCase)))
            {
                return "mariadb";
            }
            if (installed.Any(item => string.Equals(item, "mysql", StringComparison.OrdinalIgnoreCase)))
            {
                return "mysql";
            }
        }
        catch
        {
            // motor listesi alınamazsa varsayılana düş
        }
        return "mariadb";
    }

    // wp-config-sample.php'yi temel alıp DB bilgilerini + benzersiz salt'ları doldurur (yoksa sıfırdan minimal config yazar).
    // DB_HOST = 127.0.0.1 (Windows'ta "localhost" named-pipe'a kayabilir → IP daha güvenli).
    private static void WriteWordPressConfig(string destination, string dbName, string dbUser, string dbPassword)
    {
        var configPath = Path.Combine(destination, "wp-config.php");
        if (File.Exists(configPath))
        {
            return; // kullanıcının/önceki kurulumun config'ini ezme
        }

        var samplePath = Path.Combine(destination, "wp-config-sample.php");
        string content;
        if (File.Exists(samplePath))
        {
            content = File.ReadAllText(samplePath);
            content = content
                .Replace("database_name_here", dbName)
                .Replace("username_here", dbUser)
                .Replace("password_here", dbPassword.Replace("'", "\\'"));
            content = Regex.Replace(content, @"(define\(\s*'DB_HOST',\s*')[^']*('\s*\)\s*;)", "${1}127.0.0.1${2}");
            // 8 adet benzersiz salt: sample'daki 'put your unique phrase here' yer tutucularının HER BİRİ ayrı değerle.
            content = Regex.Replace(content, "put your unique phrase here", _ => GenerateWpSalt());
        }
        else
        {
            content =
                "<?php\n" +
                $"define('DB_NAME', '{dbName}');\n" +
                $"define('DB_USER', '{dbUser}');\n" +
                $"define('DB_PASSWORD', '{dbPassword.Replace("'", "\\'")}');\n" +
                "define('DB_HOST', '127.0.0.1');\n" +
                "define('DB_CHARSET', 'utf8mb4');\n" +
                "define('DB_COLLATE', '');\n" +
                $"define('AUTH_KEY', '{GenerateWpSalt()}');\n" +
                $"define('SECURE_AUTH_KEY', '{GenerateWpSalt()}');\n" +
                $"define('LOGGED_IN_KEY', '{GenerateWpSalt()}');\n" +
                $"define('NONCE_KEY', '{GenerateWpSalt()}');\n" +
                $"define('AUTH_SALT', '{GenerateWpSalt()}');\n" +
                $"define('SECURE_AUTH_SALT', '{GenerateWpSalt()}');\n" +
                $"define('LOGGED_IN_SALT', '{GenerateWpSalt()}');\n" +
                $"define('NONCE_SALT', '{GenerateWpSalt()}');\n" +
                "$table_prefix = 'wp_';\n" +
                "if (!defined('ABSPATH')) { define('ABSPATH', __DIR__ . '/'); }\n" +
                "require_once ABSPATH . 'wp-settings.php';\n";
        }

        File.WriteAllText(configPath, content, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));
    }

    // wp-config salt'ı: 64 karakter, SQL/PHP single-quote güvenli (tek tırnak ve ters bölü HARİÇ) alfabe.
    private static string GenerateWpSalt()
    {
        const string alphabet = "abcdefghijklmnopqrstuvwxyzABCDEFGHIJKLMNOPQRSTUVWXYZ0123456789!@#$%^&*()-_=+[]{}<>?,.:;";
        var bytes = RandomNumberGenerator.GetBytes(64);
        var builder = new StringBuilder(64);
        foreach (var value in bytes)
        {
            builder.Append(alphabet[value % alphabet.Length]);
        }
        return builder.ToString();
    }

    private async Task InstallVerifiedAdminerAsync(string destination, CancellationToken cancellationToken)
    {
        var catalog = await componentBootstrapper.GetCatalogAsync(cancellationToken);
        var installed = FindInstalled(catalog, "adminer");
        if (installed is null)
        {
            await componentBootstrapper.InstallAsync("adminer", null, null, force: false, cancellationToken: cancellationToken);
            catalog = await componentBootstrapper.GetCatalogAsync(cancellationToken);
            installed = FindInstalled(catalog, "adminer");
        }

        var source = installed is null
            ? string.Empty
            : Path.Combine(installed.InstallDir, "adminer.php");
        if (string.IsNullOrWhiteSpace(source) || !File.Exists(source))
        {
            throw new AppException("store.dependencies_failed", 500, 500);
        }

        File.Copy(source, Path.Combine(destination, "index.php"), overwrite: true);
    }

    private async Task<DestinationPreparation> InstallRoundcubeAsync(InstallAppTemplateRequest request, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(request.SiteName))
        {
            throw new AppException("store.site_required", 400, 400);
        }

        var site = await iisSiteService.GetSiteAsync(request.SiteName.Trim(), cancellationToken);
        var applicationRoot = ResolveApplicationRoot(site);
        var prepared = DestinationPreparation.None;
        string? journalId = null;
        IReadOnlyList<string> skippedRules = [];

        var php = await EnsurePhpRuntimeAsync(cancellationToken);
        var workspace = Path.Combine(dataRoot, "temp", "app-installs", Guid.NewGuid().ToString("N"));
        var stagingRoot = Path.Combine(workspace, "roundcube");
        Directory.CreateDirectory(stagingRoot);
        DeploymentState? deployment = null;

        try
        {
            var (downloadUrl, downloadSha256) = await ResolveRoundcubeDownloadUrlAsync(cancellationToken);
            await DownloadAndExtractTarGzAsync(downloadUrl, downloadSha256, stagingRoot, cancellationToken);
            FlattenSingleTopDirectory(stagingRoot);
            ValidateRoundcubeProject(stagingRoot);
            await WriteRoundcubeConfigAsync(stagingRoot, cancellationToken);

            // web.config BELGE KÖKÜNE yazılır, uygulama köküne değil: IIS yalnız belge kökündeki
            // (ve altındaki) web.config'i okur. Roundcube'da belge kökü public_html olduğu için
            // uygulama köküne yazılan dosya HİÇ okunmazdı.
            await WriteRoundcubeWebConfigAsync(ResolveRoundcubeDocumentRoot(stagingRoot), cancellationToken);

            // Her indirme/doğrulama BİTTİ; müşteri içeriğine ANCAK şimdi dokunulur.
            (prepared, journalId) = PrepareDestination(applicationRoot, request.CleanInstall);
            deployment = DeployApplication(stagingRoot, applicationRoot, prepared);
            AppInstallJournal.MarkPublished(dataRoot, journalId);
            skippedRules = MergeCustomerWebConfig(prepared, Path.Combine(ResolveRoundcubeDocumentRoot(applicationRoot), "web.config"));
            await InitRoundcubeSqliteAsync(php.PhpExecutable, applicationRoot, cancellationToken);
            await ApplyRoundcubeAclAsync(applicationRoot, site.ApplicationPoolName, cancellationToken);
            await phpService.SetSitePhpVersionAsync(
                site.Name,
                new SetSitePhpVersionRequest { ComponentId = php.ComponentId },
                cancellationToken);

            // SİTEYİ GERÇEK BELGE KÖKÜNE YÖNLENDİR — Laravel yolunda yapılan şeyin aynısı.
            // Yapılmadığında kurulum "başarılı" diyor ama site AÇILMIYORDU (aşağıdaki
            // doğrulamanın gerekçesine bakınız).
            var documentRoot = ResolveRoundcubeDocumentRoot(applicationRoot);
            if (!PathsEqual(documentRoot, applicationRoot))
            {
                await iisSiteService.UpdatePhysicalPathAsync(site.Name, documentRoot, cancellationToken);
            }

            await VerifyRoundcubeIsServedAsync(site.Name, documentRoot, cancellationToken);
            AppInstallJournal.Delete(dataRoot, journalId);
            return prepared with { SkippedRules = skippedRules };
        }
        catch (AppException)
        {
            var failedEntries = await RollbackLaravelDeploymentAsync(site, deployment, prepared, applicationRoot, cancellationToken);
            AppInstallJournal.DeleteIfRestored(dataRoot, journalId);
            ThrowIfNotRestored(failedEntries, prepared);
            throw;
        }
        catch (OperationCanceledException)
        {
            // İptal de başarısızlıktır: taşınan içerik geri konur (iptal belirteciyle değil, yarım bırakmamak için).
            var failedEntries = await RollbackLaravelDeploymentAsync(site, deployment, prepared, applicationRoot, CancellationToken.None);
            AppInstallJournal.DeleteIfRestored(dataRoot, journalId);
            ThrowIfNotRestored(failedEntries, prepared);
            throw;
        }
        catch (Exception exception)
        {
            var failedEntries = await RollbackLaravelDeploymentAsync(site, deployment, prepared, applicationRoot, cancellationToken);
            AppInstallJournal.DeleteIfRestored(dataRoot, journalId);
            ThrowIfNotRestored(failedEntries, prepared);
            throw new AppException("store.install_failed", 500, 500, BuildDiagnosticDetails(exception));
        }
        finally
        {
            TryDeleteDirectory(workspace);
        }
    }

    private async Task<(string ComponentId, string PhpExecutable)> EnsurePhpRuntimeAsync(CancellationToken cancellationToken)
    {
        var catalog = await componentBootstrapper.GetCatalogAsync(cancellationToken);
        var installed = catalog.Installed
            .Where(item =>
                item.ComponentId.StartsWith("php-", StringComparison.OrdinalIgnoreCase) &&
                string.Equals(item.Status, "Installed", StringComparison.OrdinalIgnoreCase))
            .OrderByDescending(item => ParsePhpVersion(item.ComponentId))
            .FirstOrDefault();

        if (installed is null)
        {
            var manifest = catalog.Manifest
                .Where(item => item.Id.StartsWith("php-", StringComparison.OrdinalIgnoreCase))
                .OrderByDescending(item => ParsePhpVersion(item.Id))
                .FirstOrDefault()
                ?? throw new AppException("store.php_unsupported", 409, 409);

            await phpService.InstallVersionAsync(manifest.Id, null, null, cancellationToken);
            catalog = await componentBootstrapper.GetCatalogAsync(cancellationToken);
            installed = FindInstalled(catalog, manifest.Id);
        }
        else
        {
            await phpService.RegisterFastCgiAsync(installed.ComponentId, cancellationToken);
        }

        if (installed is null)
        {
            throw new AppException("store.dependencies_failed", 500, 500);
        }

        await ComponentBootstrapper.EnsurePhpIniAsync(installed.InstallDir, cancellationToken);
        var phpExecutable = Path.Combine(installed.InstallDir, "php.exe");
        if (!File.Exists(phpExecutable))
        {
            throw new AppException("store.dependencies_failed", 500, 500);
        }

        return (installed.ComponentId, phpExecutable);
    }

    private async Task<(string Url, string Sha256)> ResolveRoundcubeDownloadUrlAsync(CancellationToken cancellationToken)
    {
        var client = httpClientFactory.CreateClient();
        // ResponseHeadersRead ile yalnız bağlan+header fazını sınırlar (gövde indirme sınırsız kalır);
        // Infinite'te takılı sunucuya bağlanış sonsuza asılırdı.
        client.Timeout = TimeSpan.FromMinutes(2);
        using var request = new HttpRequestMessage(
            HttpMethod.Get,
            "https://api.github.com/repos/roundcube/roundcubemail/releases/latest");
        request.Headers.UserAgent.ParseAdd("AdaPanel");

        using var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken);
        if (!response.IsSuccessStatusCode)
        {
            throw new AppException("store.download_failed", (int)response.StatusCode, 502);
        }

        await using var stream = await response.Content.ReadAsStreamAsync(cancellationToken);
        using var document = await JsonDocument.ParseAsync(stream, cancellationToken: cancellationToken);
        if (!document.RootElement.TryGetProperty("assets", out var assets))
        {
            throw new AppException("store.download_not_found", 404, 404);
        }

        foreach (var asset in assets.EnumerateArray())
        {
            var name = asset.TryGetProperty("name", out var nameElement) ? nameElement.GetString() : null;
            if (!string.IsNullOrWhiteSpace(name) &&
                name.StartsWith("roundcubemail-", StringComparison.OrdinalIgnoreCase) &&
                name.EndsWith("-complete.tar.gz", StringComparison.OrdinalIgnoreCase) &&
                asset.TryGetProperty("browser_download_url", out var urlElement))
            {
                var url = urlElement.GetString() ?? throw new AppException("store.download_not_found", 404, 404);
                // GitHub asset 'digest' alani ("sha256:<hex>"): ozet yoksa kurulum yapilmaz.
                var digest = asset.TryGetProperty("digest", out var digestElement) && digestElement.ValueKind == JsonValueKind.String
                    ? digestElement.GetString() ?? string.Empty
                    : string.Empty;
                if (!digest.StartsWith("sha256:", StringComparison.OrdinalIgnoreCase))
                {
                    throw new AppException("store.integrity_unavailable", 422, 422, $"Asset={name}");
                }

                return (url, digest["sha256:".Length..].Trim());
            }
        }

        throw new AppException("store.download_not_found", 404, 404);
    }

    private async Task DownloadAndExtractTarGzAsync(string url, string expectedSha256, string destination, CancellationToken cancellationToken)
    {
        var client = httpClientFactory.CreateClient();
        // ResponseHeadersRead ile yalnız bağlan+header fazını sınırlar (gövde indirme sınırsız kalır);
        // Infinite'te takılı sunucuya bağlanış sonsuza asılırdı.
        client.Timeout = TimeSpan.FromMinutes(2);
        using var response = await client.GetAsync(url, HttpCompletionOption.ResponseHeadersRead, cancellationToken);
        EnsureDownloadSuccess(response);

        var tempFile = Path.GetTempFileName();
        try
        {
            await using (var stream = File.Create(tempFile))
            {
                await response.Content.CopyToAsync(stream, cancellationToken);
            }

            await VerifyPackageHashAsync(tempFile, expectedSha256, PackageHashKind.Sha256, cancellationToken);

            await using var archive = File.OpenRead(tempFile);
            await using var gzip = new GZipStream(archive, CompressionMode.Decompress);
            await TarFile.ExtractToDirectoryAsync(gzip, destination, overwriteFiles: true, cancellationToken);
        }
        finally
        {
            File.Delete(tempFile);
        }
    }

    /// <summary>
    /// Roundcube'un GERÇEK belge kökü: <c>public_html</c> varsa o, yoksa uygulama kökü.
    /// </summary>
    /// <remarks>
    /// <para>
    /// Bu bir tercih değil, paketin şartı. Panelin bildirimde sabitlediği sürümün
    /// (<c>roundcubemail-1.7.1-complete</c>) ÜST DÜZEY <c>index.php</c> dosyasının TAMAMI şudur:
    /// <c>exit('Please, configure your HTTP server to point to the /public_html directory …')</c>.
    /// Yani site kökü uygulama köküne bakıyorsa Roundcube HİÇ AÇILMAZ; ziyaretçi yalnız bu
    /// cümleyi görür. (Panelin kendi webmail kurulumu bunu zaten biliyor ve doğru yapıyor.)
    /// </para>
    /// <para>
    /// Klasör VARSAYILMAZ, ölçülür: <c>public_html/index.php</c> yoksa (başka bir sürüm/paket)
    /// uygulama kökü döner. Var olmayan bir klasörü belge kökü yapmak siteyi büsbütün kırardı.
    /// </para>
    /// </remarks>
    internal static string ResolveRoundcubeDocumentRoot(string applicationRoot)
    {
        var aday = Path.Combine(applicationRoot, "public_html");
        return File.Exists(Path.Combine(aday, "index.php")) ? aday : applicationRoot;
    }

    /// <summary>İki dosya yolu aynı yeri mi gösteriyor (Windows: büyük/küçük ve sondaki ayraç önemsiz).</summary>
    internal static bool PathsEqual(string left, string right)
        => string.Equals(
            Path.TrimEndingDirectorySeparator(Path.GetFullPath(left)),
            Path.TrimEndingDirectorySeparator(Path.GetFullPath(right)),
            StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// KURULUMDAN SONRA GERİ OKUMA: site gerçekten Roundcube'u mu sunuyor.
    /// </summary>
    /// <remarks>
    /// <para>
    /// Eskiden bu adım hiç yoktu: kurulum indiriyor, açıyor, kopyalıyor ve "tamam" diyordu.
    /// Sonuç, kullanıcının gördüğü şeyle panelin söylediği şeyin ayrışmasıydı — panel "kuruldu"
    /// diyor, site ise Roundcube'un "HTTP sunucunuzu /public_html'e yönlendirin" uyarısını
    /// gösteriyordu.
    /// </para>
    /// <para>
    /// İki bağımsız gerçek okunur: (1) IIS'in siteye YAZDIĞI fiziksel yol (yazma sessizce
    /// uygulanmamış olabilir), (2) o yoldaki giriş dosyasının Roundcube'un yönlendirme uyarısı
    /// OLMAMASI. İkisi de dosya/IIS düzeyinde ölçülebilir; HTTP isteğine gerek yok — site
    /// bağlaması/host başlığı henüz hazır olmayabilir ve o zaman "ölçemedim"i "bozuk" sanırdık.
    /// </para>
    /// </remarks>
    private async Task VerifyRoundcubeIsServedAsync(string siteName, string documentRoot, CancellationToken cancellationToken)
    {
        var site = await iisSiteService.GetSiteAsync(siteName, cancellationToken);
        if (!PathsEqual(site.PhysicalPath, documentRoot))
        {
            throw new AppException("store.install_failed", 500, 500,
                $"Site fiziksel yolu belge köküne ayarlanamadı. Beklenen='{documentRoot}', okunan='{site.PhysicalPath}'.");
        }

        var girisDosyasi = Path.Combine(documentRoot, "index.php");
        if (!File.Exists(girisDosyasi))
        {
            throw new AppException("store.install_failed", 500, 500,
                $"Belge kökünde index.php yok: '{girisDosyasi}'.");
        }

        var icerik = await File.ReadAllTextAsync(girisDosyasi, cancellationToken);
        if (icerik.Contains(RoundcubeYonlendirmeUyarisi, StringComparison.OrdinalIgnoreCase))
        {
            throw new AppException("store.install_failed", 500, 500,
                "Site hâlâ Roundcube'un 'sunucunuzu /public_html'e yönlendirin' uyarı sayfasını sunuyor.");
        }
    }

    /// <summary>
    /// Roundcube'un üst düzey <c>index.php</c>'sindeki yönlendirme uyarısının değişmeyen parçası.
    /// </summary>
    /// <remarks>
    /// Uydurulmadı: bildirimde sabitlenen sürümün kaynağından okundu
    /// (<c>roundcubemail 1.7.1 · index.php</c>, tek satır <c>exit(...)</c>). Bu metin görünüyorsa
    /// belge kökü YANLIŞ yerdedir — kurulum "başarılı" demeden önce bunu görmek zorundadır.
    /// </remarks>
    private const string RoundcubeYonlendirmeUyarisi = "point to the /public_html";

    private static void ValidateRoundcubeProject(string root)
    {
        if (!File.Exists(Path.Combine(root, "index.php")) ||
            !File.Exists(Path.Combine(root, "config", "config.inc.php.sample")) ||
            !File.Exists(Path.Combine(root, "SQL", "sqlite.initial.sql")))
        {
            throw new AppException("store.invalid_package", 500, 500);
        }
    }

    private static async Task WriteRoundcubeConfigAsync(string root, CancellationToken cancellationToken)
    {
        var desKey = GenerateDesKey();
        var configContent = $$"""
            <?php
            /* AdaPanel tarafindan olusturuldu */
            $config = [];
            $config['db_dsnw'] = 'sqlite:///' . dirname(__DIR__) . '/temp/roundcube.db?mode=0646';
            /* Stalwart duz metin portta LOGIN'i reddeder: STARTTLS (tls://) zorunlu.
               Sertifika kendinden imzali oldugundan dogrulama kapatilir (yerel baglanti). */
            $config['imap_host'] = 'tls://localhost:143';
            $config['imap_conn_options'] = ['ssl' => ['verify_peer' => false, 'verify_peer_name' => false, 'allow_self_signed' => true]];
            $config['smtp_host'] = 'tls://localhost:587';
            $config['smtp_conn_options'] = ['ssl' => ['verify_peer' => false, 'verify_peer_name' => false, 'allow_self_signed' => true]];
            $config['smtp_user'] = '%u';
            $config['smtp_pass'] = '%p';
            $config['support_url'] = '';
            $config['product_name'] = 'AdaPanel Webmail';
            $config['des_key'] = '{{desKey}}';
            $config['plugins'] = ['archive', 'zipdownload'];
            $config['skin'] = 'elastic';
            $config['enable_installer'] = false;
            $config['log_driver'] = 'file';
            $config['temp_dir'] = dirname(__DIR__) . '/temp';
            """;

        var configDirectory = Path.Combine(root, "config");
        Directory.CreateDirectory(configDirectory);
        await File.WriteAllTextAsync(
            Path.Combine(configDirectory, "config.inc.php"),
            configContent,
            new UTF8Encoding(false),
            cancellationToken);
    }

    private static async Task WriteRoundcubeWebConfigAsync(string root, CancellationToken cancellationToken)
    {
        await File.WriteAllTextAsync(Path.Combine(root, "web.config"), """
            <?xml version="1.0" encoding="utf-8"?>
            <configuration>
              <system.webServer>
                <defaultDocument>
                  <files>
                    <clear />
                    <add value="index.php" />
                  </files>
                </defaultDocument>
                <security>
                  <requestFiltering removeServerHeader="true">
                    <hiddenSegments>
                      <add segment="config" />
                      <add segment="temp" />
                      <add segment="logs" />
                      <add segment="SQL" />
                    </hiddenSegments>
                  </requestFiltering>
                </security>
                <httpProtocol>
                  <customHeaders>
                    <remove name="X-Powered-By" />
                    <add name="X-Content-Type-Options" value="nosniff" />
                    <add name="X-Frame-Options" value="SAMEORIGIN" />
                    <add name="Referrer-Policy" value="strict-origin-when-cross-origin" />
                  </customHeaders>
                </httpProtocol>
              </system.webServer>
            </configuration>
            """, new UTF8Encoding(false), cancellationToken);
    }

    private async Task InitRoundcubeSqliteAsync(string phpExecutable, string applicationRoot, CancellationToken cancellationToken)
    {
        var tempDirectory = Path.Combine(applicationRoot, "temp");
        Directory.CreateDirectory(tempDirectory);
        var databasePath = Path.Combine(tempDirectory, "roundcube.db").Replace('\\', '/');
        var schemaPath = Path.Combine(applicationRoot, "SQL", "sqlite.initial.sql").Replace('\\', '/');

        // KİRACI YOLU PHP KAYNAĞINA GİRİYORDU.
        //
        // Eskiden bu iki yol, php.exe'ye `-r` ile verilen PHP KAYNAK METNİNİN içindeki tek tırnaklı
        // dizelere KAÇIŞSIZ gömülüyordu. Yol kiracıdan türüyor: `applicationRoot` sitenin fiziksel yoludur
        // ve `NormalizeSiteName`/`PhysicalPath` doğrulaması karakter kümesini SINIRLAMIYOR
        // (WebAdministrationSiteService.NormalizeSiteName yalnız Trim + aygıt adı denetimi yapar).
        // NTFS'te tek tırnak meşru bir yol karakteridir; yani fiziksel yolunda `'` olan bir site,
        // PHP tek tırnaklı dizesini kapatıp kendi PHP ifadesini ekleyebiliyordu. Bu php.exe
        // LocalSystem olarak koşuyor (LimitedIdentityRunner DEĞİL).
        //
        // Kök neden komut satırında kaçış yapmamak değil, YOLU KOD OLARAK GEÇİRMEKTİ. Betik artık
        // panelin kendi geçici klasörüne yazılıp dosyadan çalıştırılıyor ve yollar PHP'nin kendi
        // tek tırnak kuralına göre kaçırılıyor (aynı kalıp: WordPressToolkitService.TryReplaceDefine).
        var betikYolu = Path.Combine(Path.GetTempPath(), $"ada-rc-init-{Guid.NewGuid():N}.php");
        try
        {
            await File.WriteAllTextAsync(
                betikYolu,
                "<?php\n" +
                $"$pdo = new PDO('sqlite:' . {PhpTekTirnak(databasePath)});\n" +
                $"$pdo->exec(file_get_contents({PhpTekTirnak(schemaPath)}));\n",
                new UTF8Encoding(false),
                cancellationToken);

            var result = await ProcessRunner.RunAsync(
                phpExecutable,
                $"\"{betikYolu}\"",
                applicationRoot,
                cancellationToken);
            if (!result.Success)
            {
                throw new AppException("store.install_failed", result.ExitCode, 500, BuildCommandDetails("roundcube sqlite init", result));
            }
        }
        finally
        {
            try { File.Delete(betikYolu); } catch { /* en iyi çaba */ }
        }
    }

    /// <summary>
    /// Değeri PHP TEK TIRNAKLI dize literaline çevirir. PHP'nin tek tırnaklı dizesinde yalnız iki
    /// kaçış vardır: <c>\\</c> ve <c>\'</c>. Değişken genişlemesi YOKTUR — çift tırnaklı dize
    /// kullanılsaydı yoldaki <c>$</c> de ayrı bir kapı olurdu.
    /// </summary>
    internal static string PhpTekTirnak(string value)
        => "'" + (value ?? string.Empty).Replace("\\", "\\\\").Replace("'", "\\'") + "'";

    private static async Task ApplyRoundcubeAclAsync(string applicationRoot, string applicationPoolName, CancellationToken cancellationToken)
    {
        var principal = $"IIS AppPool\\{applicationPoolName}";
        foreach (var directory in new[]
                 {
                     Path.Combine(applicationRoot, "temp"),
                     Path.Combine(applicationRoot, "logs")
                 })
        {
            Directory.CreateDirectory(directory);
            var result = await ProcessRunner.RunAsync(
                "icacls.exe",
                $"\"{directory}\" /grant \"{principal}:(OI)(CI)M\" /T /C",
                cancellationToken: cancellationToken);
            if (!result.Success)
            {
                throw new AppException("store.acl_failed", 500, 500, BuildCommandDetails("icacls", result));
            }
        }
    }

    private static string GenerateDesKey()
    {
        const string alphabet = "ABCDEFGHIJKLMNOPQRSTUVWXYZabcdefghijklmnopqrstuvwxyz0123456789";
        var bytes = RandomNumberGenerator.GetBytes(24);
        var builder = new StringBuilder(24);
        foreach (var value in bytes)
        {
            builder.Append(alphabet[value % alphabet.Length]);
        }

        return builder.ToString();
    }

    private async Task<DestinationPreparation> InstallLaravelAsync(
        InstallAppTemplateRequest request,
        CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(request.SiteName))
        {
            throw new AppException("store.site_required", 400, 400);
        }

        var site = await iisSiteService.GetSiteAsync(request.SiteName.Trim(), cancellationToken);
        var applicationRoot = ResolveApplicationRoot(site);
        var prepared = DestinationPreparation.None;
        string? journalId = null;
        IReadOnlyList<string> skippedRules = [];

        var dependencies = await EnsureLaravelDependenciesAsync(cancellationToken);
        var workspace = Path.Combine(dataRoot, "temp", "app-installs", Guid.NewGuid().ToString("N"));
        var stagingRoot = Path.Combine(workspace, "application");
        Directory.CreateDirectory(workspace);
        DeploymentState? deployment = null;

        try
        {
            await RunRequiredCommandAsync(
                dependencies.PhpExecutable,
                $"\"{dependencies.ComposerPath}\" create-project laravel/laravel \"{stagingRoot}\" --no-interaction --prefer-dist --no-dev",
                workspace,
                "composer create-project",
                cancellationToken,
                ComposerEnvironment());

            ValidateLaravelProject(stagingRoot);
            await ConfigureLaravelEnvironmentAsync(stagingRoot, BuildSiteUrl(site), cancellationToken);
            await WriteLaravelWebConfigAsync(Path.Combine(stagingRoot, "public"), cancellationToken);
            await RunRequiredCommandAsync(
                dependencies.PhpExecutable,
                $"\"{dependencies.ComposerPath}\" install --no-interaction --prefer-dist --no-dev --optimize-autoloader",
                stagingRoot,
                "composer install",
                cancellationToken,
                ComposerEnvironment());

            await RunArtisanAsync(dependencies.PhpExecutable, stagingRoot, "key:generate --force", cancellationToken);
            await RunArtisanAsync(dependencies.PhpExecutable, stagingRoot, "migrate --force", cancellationToken);
            await RunArtisanAsync(dependencies.PhpExecutable, stagingRoot, "optimize", cancellationToken);

            // Her indirme/derleme/doğrulama BİTTİ; müşteri içeriğine ANCAK şimdi dokunulur.
            (prepared, journalId) = PrepareDestination(applicationRoot, request.CleanInstall);
            deployment = DeployApplication(stagingRoot, applicationRoot, prepared);
            AppInstallJournal.MarkPublished(dataRoot, journalId);
            skippedRules = MergeCustomerWebConfig(prepared, Path.Combine(applicationRoot, "public", "web.config"));
            await ApplyLaravelAclAsync(applicationRoot, site.ApplicationPoolName, cancellationToken);

            await phpService.SetSitePhpVersionAsync(
                site.Name,
                new SetSitePhpVersionRequest { ComponentId = dependencies.PhpComponentId },
                cancellationToken);

            var publicRoot = Path.Combine(applicationRoot, "public");
            await iisSiteService.UpdatePhysicalPathAsync(site.Name, publicRoot, cancellationToken);
            await TryCreateStorageLinkAsync(dependencies.PhpExecutable, applicationRoot, cancellationToken);
            await TryEnsureLaravelSchedulerAsync(
                site,
                dependencies.PhpExecutable,
                applicationRoot,
                cancellationToken);
            AppInstallJournal.Delete(dataRoot, journalId);
            return prepared with { SkippedRules = skippedRules };
        }
        catch (AppException)
        {
            var failedEntries = await RollbackLaravelDeploymentAsync(site, deployment, prepared, applicationRoot, cancellationToken);
            AppInstallJournal.DeleteIfRestored(dataRoot, journalId);
            ThrowIfNotRestored(failedEntries, prepared);
            throw;
        }
        catch (OperationCanceledException)
        {
            // İptal de başarısızlıktır: taşınan içerik geri konur (iptal belirteciyle değil, yarım bırakmamak için).
            var failedEntries = await RollbackLaravelDeploymentAsync(site, deployment, prepared, applicationRoot, CancellationToken.None);
            AppInstallJournal.DeleteIfRestored(dataRoot, journalId);
            ThrowIfNotRestored(failedEntries, prepared);
            throw;
        }
        catch (Exception exception)
        {
            var failedEntries = await RollbackLaravelDeploymentAsync(site, deployment, prepared, applicationRoot, cancellationToken);
            AppInstallJournal.DeleteIfRestored(dataRoot, journalId);
            ThrowIfNotRestored(failedEntries, prepared);
            throw new AppException("store.install_failed", 500, 500, BuildDiagnosticDetails(exception));
        }
        finally
        {
            TryDeleteDirectory(workspace);
        }
    }

    private async Task<LaravelDependencies> EnsureLaravelDependenciesAsync(CancellationToken cancellationToken)
    {
        var catalog = await componentBootstrapper.GetCatalogAsync(cancellationToken);
        var phpManifest = catalog.Manifest
            .Where(item => item.Id.StartsWith("php-", StringComparison.OrdinalIgnoreCase))
            .Select(item => new { Item = item, Version = ParsePhpVersion(item.Id) })
            .Where(item => item.Version >= new Version(8, 3))
            .OrderByDescending(item => item.Version)
            .Select(item => item.Item)
            .FirstOrDefault()
            ?? throw new AppException("store.php_unsupported", 409, 409);

        var php = FindInstalled(catalog, phpManifest.Id);
        if (php is null)
        {
            await phpService.InstallVersionAsync(phpManifest.Id, null, null, cancellationToken);
            catalog = await componentBootstrapper.GetCatalogAsync(cancellationToken);
            php = FindInstalled(catalog, phpManifest.Id);
        }
        else
        {
            await phpService.RegisterFastCgiAsync(phpManifest.Id, cancellationToken);
        }

        if (php is null)
        {
            throw new AppException("store.dependencies_failed", 500, 500);
        }

        await ComponentBootstrapper.EnsurePhpIniAsync(php.InstallDir, cancellationToken);

        var composer = FindInstalled(catalog, "composer");
        if (composer is null)
        {
            await componentBootstrapper.InstallAsync("composer", null, null, force: false, cancellationToken: cancellationToken);
            catalog = await componentBootstrapper.GetCatalogAsync(cancellationToken);
            composer = FindInstalled(catalog, "composer");
        }

        if (FindInstalled(catalog, "url-rewrite") is null)
        {
            await componentBootstrapper.InstallAsync("url-rewrite", null, null, force: false, cancellationToken: cancellationToken);
        }

        if (composer is null)
        {
            throw new AppException("store.dependencies_failed", 500, 500);
        }

        var phpExecutable = Path.Combine(php.InstallDir, "php.exe");
        var composerPath = Path.Combine(composer.InstallDir, "composer.phar");
        if (!File.Exists(phpExecutable) || !File.Exists(composerPath))
        {
            throw new AppException("store.dependencies_failed", 500, 500);
        }

        return new LaravelDependencies(php.ComponentId, phpExecutable, composerPath);
    }

    private async Task ConfigureLaravelEnvironmentAsync(
        string applicationRoot,
        string appUrl,
        CancellationToken cancellationToken)
    {
        var environmentPath = Path.Combine(applicationRoot, ".env");
        var examplePath = Path.Combine(applicationRoot, ".env.example");
        if (!File.Exists(environmentPath) && File.Exists(examplePath))
        {
            File.Copy(examplePath, environmentPath);
        }

        if (!File.Exists(environmentPath))
        {
            throw new AppException("store.invalid_laravel_package", 500, 500);
        }

        var sqlitePath = Path.Combine(applicationRoot, "database", "database.sqlite");
        Directory.CreateDirectory(Path.GetDirectoryName(sqlitePath)!);
        if (!File.Exists(sqlitePath))
        {
            await File.WriteAllBytesAsync(sqlitePath, [], cancellationToken);
        }

        var lines = (await File.ReadAllLinesAsync(environmentPath, cancellationToken)).ToList();
        SetEnvironmentValue(lines, "APP_ENV", "production");
        SetEnvironmentValue(lines, "APP_DEBUG", "false");
        SetEnvironmentValue(lines, "APP_URL", appUrl);
        SetEnvironmentValue(lines, "DB_CONNECTION", "sqlite");
        SetEnvironmentValue(lines, "SESSION_DRIVER", "file");
        SetEnvironmentValue(lines, "CACHE_STORE", "file");
        SetEnvironmentValue(lines, "QUEUE_CONNECTION", "sync");
        await File.WriteAllLinesAsync(environmentPath, lines, new UTF8Encoding(false), cancellationToken);
    }

    private static async Task WriteLaravelWebConfigAsync(string publicRoot, CancellationToken cancellationToken)
    {
        Directory.CreateDirectory(publicRoot);
        await File.WriteAllTextAsync(Path.Combine(publicRoot, "web.config"), """
            <?xml version="1.0" encoding="utf-8"?>
            <configuration>
              <system.webServer>
                <defaultDocument>
                  <files>
                    <clear />
                    <add value="index.php" />
                  </files>
                </defaultDocument>
                <rewrite>
                  <rules>
                    <rule name="Laravel Front Controller" stopProcessing="true">
                      <match url="^(.*)$" ignoreCase="false" />
                      <conditions logicalGrouping="MatchAll">
                        <add input="{REQUEST_FILENAME}" matchType="IsFile" negate="true" />
                        <add input="{REQUEST_FILENAME}" matchType="IsDirectory" negate="true" />
                      </conditions>
                      <action type="Rewrite" url="index.php" appendQueryString="true" />
                    </rule>
                  </rules>
                </rewrite>
                <security>
                  <requestFiltering removeServerHeader="true">
                    <hiddenSegments>
                      <add segment=".env" />
                    </hiddenSegments>
                  </requestFiltering>
                </security>
                <httpProtocol>
                  <customHeaders>
                    <remove name="X-Powered-By" />
                    <add name="X-Content-Type-Options" value="nosniff" />
                    <add name="X-Frame-Options" value="SAMEORIGIN" />
                    <add name="Referrer-Policy" value="strict-origin-when-cross-origin" />
                  </customHeaders>
                </httpProtocol>
              </system.webServer>
            </configuration>
            """, new UTF8Encoding(false), cancellationToken);
    }

    /// <summary>
    /// Hazırlanan uygulamayı sitenin CANLI köküne yerleştirir.
    /// <para>
    /// ÖNCEKİ HÂLDEKİ VERİ KAYBI: yalnızca 5 sabit DOSYA adı (<see cref="ReplaceableStarterFiles"/>)
    /// yedeğe alınıyordu, ama geri alma arşivin HER üst düzey girdisini hedefte siliyordu
    /// (<c>Directory.Delete(recursive: true)</c>) ve geri koyarken yalnızca üst düzey DOSYALARI
    /// kopyalıyordu. Yedekte olmayan bir klasör (müşterinin <c>App_Data</c>'sı ya da adı pakettekiyle
    /// çakışan herhangi bir klasörü) kurulum sonraki adımlardan birinde patladığında kökünden
    /// siliniyor ve GERİ GELMİYORDU.
    /// </para>
    /// <para>
    /// KURAL: üzerine yazılacak HER üst düzey girdi (klasör dahil) önce yana alınır; taşıma
    /// başarısızsa kurulum HİÇ BAŞLAMAZ. Böylece geri alma yalnızca BİZİM oluşturduğumuz girdileri
    /// siler ve yana alınan her şey — dosya ya da klasör — yerine konabilir.
    /// </para>
    /// </summary>
    /// <param name="prepared">
    /// <see cref="EnsureLaravelDestinationReady"/> zaten yana almışsa onun sonucu. Aynı geri alma
    /// adımına ve AYNI kardeş klasöre bağlanır; aksi halde müşterinin içeriği orada ÖKSÜZ kalır
    /// (eski davranış: dönüş değeri iki çağıranda da atılıyordu, kurulum patlayınca site boş kalıyordu).
    /// </param>
    internal static DeploymentState DeployApplication(
        string source,
        string destination,
        DestinationPreparation? prepared = null)
    {
        Directory.CreateDirectory(destination);

        var sourceEntries = new DirectoryInfo(source)
            .EnumerateFileSystemInfos()
            .Select(item => item.Name)
            .ToArray();
        var collisions = new HashSet<string>(sourceEntries, StringComparer.OrdinalIgnoreCase);

        // Yana alma yeri KARDEŞ klasördür, çalışma alanı (workspace) DEĞİL. İki sebep:
        // 1) workspace kurulum sonunda silinir; müşteri içeriğinin ömrü ona bağlanamaz,
        // 2) workspace veri kökünde, site kökü başka bir birimde olabilir — Directory.Move
        //    birimler arasında çalışmaz.
        var sideline = prepared?.SidelineDirectory ?? ContentSideline.BuildSiblingPath(destination, "onceki");
        IReadOnlyList<SidelinedEntry> movedAside;
        try
        {
            movedAside = ContentSideline.MoveAside(
                destination,
                sideline,
                // Paketle çakışan her şey + yerine yenisi gelecek başlangıç dosyaları.
                item => collisions.Contains(item.Name) || ReplaceableStarterFiles.Contains(item.Name));
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            // Veriyi koruyamıyorsak KOPYALAMAYA BAŞLAMAYIZ. Aksi halde müşterinin klasörü hem
            // yerinde kalır hem paket dosyalarıyla karışır; geri alma da onu silmek zorunda kalırdı.
            throw new AppException("store.preserve_failed", 500, 500, $"Destination={destination}\r\n{exception.Message}");
        }

        var state = new DeploymentState(
            destination,
            sideline,
            sourceEntries,
            [.. prepared?.Sidelined ?? [], .. movedAside]);

        try
        {
            CopyDirectory(source, destination);
            return state;
        }
        catch
        {
            RestoreDeployment(state);
            throw;
        }
    }

    /// <summary>
    /// Kurulumu geri alır.
    /// <para>
    /// <paramref name="prepared"/> ayrıca verilir çünkü kurulum <see cref="DeployApplication"/>'a
    /// GELMEDEN de patlayabilir (composer, indirme, doğrulama). O anda müşterinin içeriği çoktan
    /// kardeş klasöre taşınmıştır; yalnızca <paramref name="deployment"/>'a bakan bir geri alma
    /// siteyi BOŞ bırakırdı.
    /// </para>
    /// </summary>
    private async Task<IReadOnlyList<string>> RollbackLaravelDeploymentAsync(
        SiteDto site,
        DeploymentState? deployment,
        DestinationPreparation? prepared,
        string applicationRoot,
        CancellationToken cancellationToken)
    {
        if (deployment is null && (prepared is null || prepared.Sidelined.Count == 0))
        {
            return [];
        }

        try
        {
            await iisSiteService.UpdatePhysicalPathAsync(site.Name, site.PhysicalPath, cancellationToken);
        }
        catch (Exception exception)
        {
            logger.LogWarning(exception, "Laravel rollback could not restore IIS path for {SiteName}.", site.Name);
        }

        try
        {
            // Yerleştirmeye gelindiyse DeploymentState hazırlığı ZATEN kapsar (birleşik liste);
            // gelinmediyse yalnız hazırlık aşamasında yana alınanlar geri konur.
            return RestoreDeployment(
                deployment ?? new DeploymentState(applicationRoot, prepared!.SidelineDirectory, [], prepared.Sidelined),
                logger);
        }
        catch (Exception exception)
        {
            logger.LogError(exception, "Laravel rollback could not restore site files for {SiteName}.", site.Name);
            return [$"(rollback) {exception.Message}"];
        }
    }

    /// <summary>Geri alma bazı girdileri yerine koyamadıysa kullanıcıya KLASÖR YOLUYLA söylenir (veri silinmedi).</summary>
    internal static void ThrowIfNotRestored(IReadOnlyList<string> failedEntries, DestinationPreparation prepared)
    {
        if (failedEntries.Count > 0)
        {
            throw new AppException("store.restore_failed", 500, 500,
                $"Folder={prepared.SidelineDirectory}\r\nEntries: {string.Join(", ", failedEntries.Take(10))}");
        }
    }

    /// <summary>Müşterinin eski web.config'indeki kurallar/başlıklar (WAF) yeni belge kökünün web.config'ine eklenir; PHP handler'ı eklenmez (PHP yeniden atanır).</summary>
    private IReadOnlyList<string> MergeCustomerWebConfig(DestinationPreparation prepared, string targetWebConfig)
    {
        var skipped = new List<string>();
        var entry = prepared.Sidelined.FirstOrDefault(item => !item.IsDirectory && item.Name.Equals("web.config", StringComparison.OrdinalIgnoreCase));
        if (entry is null || !File.Exists(targetWebConfig) || !File.Exists(entry.SidelinePath))
        {
            return skipped;
        }

        try
        {
            PreservedConfigFiles.MergeXml(File.ReadAllBytes(entry.SidelinePath), targetWebConfig, includeHandlers: false, blockingRulesOnly: true, skippedRules: skipped);
        }
        catch (System.Xml.XmlException exception)
        {
            logger.LogWarning(exception, "Müşterinin eski web.config'i okunamadı, kuralları taşınmadı; dosya burada duruyor: {Path}", entry.SidelinePath);
            skipped.Add("(web.config unreadable)");
        }

        return skipped;
    }

    /// <summary>
    /// Kurulumu geri alır: BİZİM kopyaladığımız girdiler silinir, yana alınan müşteri içeriği
    /// (dosya VE klasör) yerine konur. Yerine konamayan bir girdi silinmez; nerede durduğu loglanır.
    /// </summary>
    internal static IReadOnlyList<string> RestoreDeployment(DeploymentState state, ILogger? logger = null)
    {
        var failed = new List<string>();
        // Yalnızca bu kurulumun oluşturduğu girdiler silinir: çakışan her şey zaten yana alındığı
        // için burada müşterinin klasörü kalmış olamaz.
        foreach (var entryName in state.DeployedEntries)
        {
            var path = Path.Combine(state.Destination, entryName);
            try
            {
                if (File.Exists(path))
                {
                    File.Delete(path);
                }
                else if (Directory.Exists(path))
                {
                    Directory.Delete(path, recursive: true);
                }
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
            {
                failed.Add(entryName);
                logger?.LogError(exception, "Kurulum dosyası silinemedi: {Path}", path);
            }
        }

        ContentSideline.MoveBack(
            state.Destination,
            state.Sidelined,
            (entry, exception) =>
            {
                failed.Add(entry.Name);
                logger?.LogError(
                    exception,
                    "'{Entry}' geri konamadi. VERI KAYBOLMADI, surada duruyor: {Path}",
                    entry.Name,
                    entry.SidelinePath);
            },
            (entry, exception) => logger?.LogWarning(exception, "'{Entry}' geri kondu ama miras izinleri yeniden kurulamadi.", entry.Name));

        // Her şey yerine konduysa kardeş klasörü ortalıkta bırakma; bir şey kaldıysa DOKUNMA.
        ContentSideline.RemoveIfEmpty(state.SidelineDirectory);
        return failed;
    }

    private static async Task ApplyLaravelAclAsync(
        string applicationRoot,
        string applicationPoolName,
        CancellationToken cancellationToken)
    {
        var principal = $"IIS AppPool\\{applicationPoolName}";
        foreach (var directory in new[]
                 {
                     Path.Combine(applicationRoot, "storage"),
                     Path.Combine(applicationRoot, "bootstrap", "cache"),
                     Path.Combine(applicationRoot, "database")
                 })
        {
            Directory.CreateDirectory(directory);
            var result = await ProcessRunner.RunAsync(
                "icacls.exe",
                $"\"{directory}\" /grant \"{principal}:(OI)(CI)M\" /T /C",
                cancellationToken: cancellationToken);
            if (!result.Success)
            {
                throw new AppException("store.acl_failed", 500, 500, BuildCommandDetails("icacls", result));
            }
        }
    }

    private async Task TryCreateStorageLinkAsync(
        string phpExecutable,
        string applicationRoot,
        CancellationToken cancellationToken)
    {
        var publicStorage = Path.Combine(applicationRoot, "public", "storage");
        if (Directory.Exists(publicStorage) || File.Exists(publicStorage))
        {
            return;
        }

        var result = await ProcessRunner.RunAsync(
            phpExecutable,
            "artisan storage:link",
            applicationRoot,
            cancellationToken);
        if (!result.Success)
        {
            logger.LogWarning(
                "Laravel storage link could not be created. SiteRoot={SiteRoot}, Error={Error}",
                applicationRoot,
                result.StandardError);
        }
    }

    private async Task TryEnsureLaravelSchedulerAsync(
        SiteDto site,
        string phpExecutable,
        string applicationRoot,
        CancellationToken cancellationToken)
    {
        try
        {
            var safeSiteName = new string(site.Name
                .Select(character => char.IsLetterOrDigit(character) || character is '-' or '_' ? character : '-')
                .ToArray());
            // SINIRLI KİMLİK — bu görev SİTENİN KENDİ KODUNU çalıştırır.
            //
            // `artisan schedule:run` sitenin PHP dosyalarını yürütür ve o dosyaları kiracı FTP
            // ile, dosya yöneticisiyle ya da Git dağıtımıyla zaten yazabiliyor. SYSTEM olarak
            // kaydedilirse kurulum, kiracıya SYSTEM'de keyfi kod çalıştırma imkânı verir.
            // Aynı gerekçe LimitedIdentityRunner üzerinde yazılı: kötü niyetli şey argümanda
            // değil, aracın çalıştırdığı DOSYANIN İÇİNDE.
            //
            // SiteName VERİLİYOR: sınırlı kimliğe site kökü açılsın (aksi hâlde görev kaydolur
            // ama her turda erişim hatasıyla düşerdi).
            await schedulerService.CreateTaskAsync(new CreateScheduledTaskRequest
            {
                Name = $"Laravel-{safeSiteName}-Scheduler",
                Command = phpExecutable,
                Arguments = "artisan schedule:run",
                WorkingDirectory = applicationRoot,
                SiteName = site.Name,
                ScheduleType = "minutely",
                Interval = 1
            }, ScheduledTaskPrivilege.Limited, cancellationToken);
        }
        catch (Exception exception) when (!cancellationToken.IsCancellationRequested)
        {
            logger.LogWarning(
                exception,
                "Laravel scheduler task could not be created for site {SiteName}.",
                site.Name);
        }
    }

    private static Task RunArtisanAsync(
        string phpExecutable,
        string applicationRoot,
        string arguments,
        CancellationToken cancellationToken)
    {
        return RunRequiredCommandAsync(
            phpExecutable,
            $"artisan {arguments}",
            applicationRoot,
            $"php artisan {arguments}",
            cancellationToken);
    }

    private static async Task RunRequiredCommandAsync(
        string fileName,
        string arguments,
        string workingDirectory,
        string operation,
        CancellationToken cancellationToken,
        IReadOnlyDictionary<string, string>? environmentVariables = null)
    {
        var result = await ProcessRunner.RunAsync(
            fileName,
            arguments,
            workingDirectory,
            cancellationToken,
            environmentVariables);
        if (!result.Success)
        {
            throw new AppException("store.install_failed", result.ExitCode, 500, BuildCommandDetails(operation, result));
        }
    }

    /// <summary>
    /// Şablonun kurulacağı klasörü çözer.
    /// </summary>
    /// <remarks>
    /// <para>
    /// <b>ÖLÇÜLEN AÇIK:</b> <c>TargetPath</c> MUTLAK bir yol olabiliyor ve hiçbir kapsam denetimi
    /// yoktu. Panel <c>LocalSystem</c> koştuğu ve <c>cleanInstall=true</c> hedef klasörü BOŞALTTIĞI
    /// için bu uç, "uygulama kur" düğmesini sunucudaki istenen klasörü boşaltıp yerine dosya yazan
    /// bir araca çeviriyordu. Somut sonucu: <c>%ProgramData%\AdaPanel\config</c> hedef verilerek
    /// <c>server-owner.json</c> ezilebiliyor, yani sahip olmayan bir yönetici sahipliği ele
    /// geçirip terminale (SYSTEM kabuğu) girebiliyordu.
    /// </para>
    /// <para>
    /// <b>Sınır neden "site kökü" DEĞİL:</b> yöneticinin panelin bilmediği bir klasöre
    /// (<c>D:\uygulamalar\crm</c>) kurulum yapması meşrudur ve en olağan kullanımlardan biridir;
    /// site köküne hapsetmek özelliği öldürürdü. Reddedilen şey SİSTEM ALANIDIR ve kararın tek
    /// adresi <see cref="PanelWriteTargetGuard"/>'dır — ikinci bir kural kopyası yazılmadı.
    /// </para>
    /// </remarks>
    private async Task<string> ResolveDestinationAsync(InstallAppTemplateRequest request, CancellationToken cancellationToken)
    {
        if (!string.IsNullOrWhiteSpace(request.TargetPath))
        {
            var istenen = Path.GetFullPath(Environment.ExpandEnvironmentVariables(request.TargetPath.Trim()));
            // Panelin veri kökü SINIFIN KENDİ alanından okunur; ikinci bir varsayılan yazılsaydı
            // panel taşındığında koruma ESKİ yolu korumaya devam ederdi.
            var karar = PanelWriteTargetGuard.Evaluate(istenen, dataRoot);
            if (karar != PanelWriteTargetVerdict.Allowed)
            {
                throw new AppException(
                    "store.target_path_forbidden",
                    400,
                    400,
                    $"{istenen}: {PanelWriteTargetGuard.Describe(karar)}");
            }

            return istenen;
        }

        if (string.IsNullOrWhiteSpace(request.SiteName))
        {
            throw new AppException("store.target_required", 400, 400);
        }

        var site = await iisSiteService.GetSiteAsync(request.SiteName, cancellationToken);
        return ResolveApplicationRoot(site);
    }

    private static string ResolveApplicationRoot(SiteDto site)
    {
        return Path.GetFullPath(string.IsNullOrWhiteSpace(site.ApplicationRootPath)
            ? site.PhysicalPath
            : site.ApplicationRootPath);
    }

    /// <summary>
    /// Hedef klasörü kuruluma hazırlar. Boş değilse: cleanInstall=false → 409 (Existing entries...);
    /// cleanInstall=true → panel "yedekle + temizle": mevcut içeriği kardeş "_yedek_&lt;tarih&gt;"
    /// klasörüne taşır, klasörü boşaltır.
    /// <para>
    /// Taşınanların LİSTESİ döner ve <see cref="DeployApplication"/> üzerinden geri alma adımına
    /// bağlanır. Eskiden yalnızca klasör yolu dönüyor, iki çağıran da bunu ATIYORDU: kurulum
    /// sonraki adımlardan birinde patlayınca müşterinin bütün içeriği kardeş klasörde öksüz kalıyor,
    /// site boş kalıyor ve kimse nereye gittiğini söylemiyordu.
    /// </para>
    /// </summary>
    internal static DestinationPreparation EnsureLaravelDestinationReady(string destination, bool cleanInstall, string? sidelineDirectory = null)
    {
        Directory.CreateDirectory(destination);
        // Başlangıç dosyası ayrımı AD'a göre DEĞİL, panel işaretine göre (müşterinin kendi index.php/web.config'i veridir).
        var unexpectedEntries = ListUserContent(destination)
            .Where(name => !name.Equals("App_Data", StringComparison.OrdinalIgnoreCase))
            .ToArray();

        if (unexpectedEntries.Length == 0)
        {
            return DestinationPreparation.None;
        }

        if (!cleanInstall)
        {
            throw new AppException(
                "store.site_has_content",
                409,
                409,
                $"Existing entries: {string.Join(", ", unexpectedEntries.Take(10))}");
        }

        // Yedekle + temizle: kardeş klasör (destination'ın DIŞINDA) → klasör gerçekten boşalır.
        var backup = sidelineDirectory ?? ContentSideline.BuildSiblingPath(destination, "yedek");
        var wanted = new HashSet<string>(unexpectedEntries, StringComparer.OrdinalIgnoreCase);
        try
        {
            var moved = ContentSideline.MoveAside(destination, backup, item => wanted.Contains(item.Name));
            return new DestinationPreparation(backup, moved);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            // Veriyi koruyamıyorsak kuruluma BAŞLAMAYIZ. Yarım taşınmış bir kökün üzerine kurmak,
            // müşterinin dosyalarını kurtarılamaz biçimde karıştırmak demektir.
            throw new AppException("store.preserve_failed", 500, 500, $"Destination={destination}\r\n{exception.Message}");
        }
    }

    /// <summary>Laravel/Roundcube için: içeriği yana almadan ÖNCE taşıma kaydını yazar (panel ölürse açılışta kurtarılır).</summary>
    private (DestinationPreparation Prepared, string? JournalId) PrepareDestination(string root, bool cleanInstall)
    {
        var names = ListUserContent(root).Where(name => !name.Equals("App_Data", StringComparison.OrdinalIgnoreCase)).ToArray();
        if (names.Length == 0 || !cleanInstall)
        {
            return (EnsureLaravelDestinationReady(root, cleanInstall), null);
        }

        var sideline = BuildSidelinePath(root);
        var journalId = AppInstallJournal.Begin(dataRoot, root, sideline, names);
        try
        {
            return (EnsureLaravelDestinationReady(root, cleanInstall, sideline), journalId);
        }
        catch
        {
            AppInstallJournal.DeleteIfRestored(dataRoot, journalId);
            throw;
        }
    }

    private static void ValidateLaravelProject(string applicationRoot)
    {
        if (!File.Exists(Path.Combine(applicationRoot, "artisan")) ||
            !File.Exists(Path.Combine(applicationRoot, "composer.json")) ||
            !File.Exists(Path.Combine(applicationRoot, "public", "index.php")))
        {
            throw new AppException("store.invalid_laravel_package", 500, 500);
        }
    }

    private static Version ParsePhpVersion(string componentId)
    {
        return Version.TryParse(componentId["php-".Length..], out var version)
            ? version
            : new Version(0, 0);
    }

    private static InstalledComponentDto? FindInstalled(SoftwareCatalogDto catalog, string componentId)
    {
        return catalog.Installed.FirstOrDefault(item =>
            string.Equals(item.ComponentId, componentId, StringComparison.OrdinalIgnoreCase) &&
            string.Equals(item.Status, "Installed", StringComparison.OrdinalIgnoreCase));
    }

    private static string BuildSiteUrl(SiteDto site)
    {
        var binding = site.Bindings
            .OrderByDescending(item => string.Equals(item.Protocol, "https", StringComparison.OrdinalIgnoreCase))
            .ThenBy(item => item.Port)
            .FirstOrDefault();
        if (binding is null)
        {
            return "http://localhost";
        }

        var scheme = string.Equals(binding.Protocol, "https", StringComparison.OrdinalIgnoreCase) ? "https" : "http";
        var host = !string.IsNullOrWhiteSpace(binding.HostName)
            ? binding.HostName
            : binding.IpAddress is "*" or "0.0.0.0" ? "localhost" : binding.IpAddress;
        var defaultPort = scheme == "https" ? 443 : 80;
        return binding.Port == defaultPort ? $"{scheme}://{host}" : $"{scheme}://{host}:{binding.Port}";
    }

    private static void SetEnvironmentValue(List<string> lines, string key, string value)
    {
        var index = lines.FindIndex(line =>
            line.TrimStart().StartsWith($"{key}=", StringComparison.OrdinalIgnoreCase));
        var escapedValue = value.Any(character => char.IsWhiteSpace(character) || character is '#' or '"')
            ? $"\"{value.Replace("\\", "\\\\").Replace("\"", "\\\"")}\""
            : value;
        var setting = $"{key}={escapedValue}";
        if (index >= 0)
        {
            lines[index] = setting;
        }
        else
        {
            lines.Add(setting);
        }
    }

    private static IReadOnlyDictionary<string, string> ComposerEnvironment()
    {
        return new Dictionary<string, string>
        {
            ["COMPOSER_ALLOW_SUPERUSER"] = "1",
            ["COMPOSER_MEMORY_LIMIT"] = "-1"
        };
    }

    private async Task<WordPressPackage> ResolveWordPressPackageAsync(CancellationToken cancellationToken)
    {
        var client = httpClientFactory.CreateClient();
        // ResponseHeadersRead ile yalnız bağlan+header fazını sınırlar (gövde indirme sınırsız kalır);
        // Infinite'te takılı sunucuya bağlanış sonsuza asılırdı.
        client.Timeout = TimeSpan.FromMinutes(2);
        using var response = await client.GetAsync(
            "https://api.wordpress.org/core/version-check/1.7/?locale=en_US",
            HttpCompletionOption.ResponseHeadersRead,
            cancellationToken);
        EnsureDownloadSuccess(response);

        await using var stream = await response.Content.ReadAsStreamAsync(cancellationToken);
        using var document = await JsonDocument.ParseAsync(stream, cancellationToken: cancellationToken);
        if (!document.RootElement.TryGetProperty("offers", out var offers))
        {
            throw new AppException("store.checksum_unavailable", 502, 502);
        }

        foreach (var offer in offers.EnumerateArray())
        {
            var responseType = offer.TryGetProperty("response", out var responseElement)
                ? responseElement.GetString()
                : string.Empty;
            if (!string.Equals(responseType, "upgrade", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            var version = offer.TryGetProperty("version", out var versionElement)
                ? versionElement.GetString()
                : string.Empty;
            var downloadUrl = offer.TryGetProperty("packages", out var packages) &&
                              packages.TryGetProperty("full", out var fullPackage)
                ? fullPackage.GetString()
                : null;
            if (string.IsNullOrWhiteSpace(version) || string.IsNullOrWhiteSpace(downloadUrl))
            {
                continue;
            }

            using var checksumResponse = await client.GetAsync(
                $"{downloadUrl}.sha1",
                HttpCompletionOption.ResponseHeadersRead,
                cancellationToken);
            if (!checksumResponse.IsSuccessStatusCode)
            {
                throw new AppException("store.checksum_unavailable", 502, 502);
            }

            var checksumText = await checksumResponse.Content.ReadAsStringAsync(cancellationToken);
            var checksumMatch = Regex.Match(checksumText, @"(?i)(?<![0-9a-f])[0-9a-f]{40}(?![0-9a-f])");
            if (!checksumMatch.Success)
            {
                throw new AppException("store.checksum_unavailable", 502, 502);
            }

            return new WordPressPackage(
                version,
                downloadUrl,
                checksumMatch.Value.ToLowerInvariant());
        }

        throw new AppException("store.checksum_unavailable", 502, 502);
    }

    private async Task VerifyWordPressFilesAsync(
        string applicationRoot,
        string version,
        CancellationToken cancellationToken)
    {
        var client = httpClientFactory.CreateClient();
        // ResponseHeadersRead ile yalnız bağlan+header fazını sınırlar (gövde indirme sınırsız kalır);
        // Infinite'te takılı sunucuya bağlanış sonsuza asılırdı.
        client.Timeout = TimeSpan.FromMinutes(2);
        using var response = await client.GetAsync(
            $"https://api.wordpress.org/core/checksums/1.0/?version={Uri.EscapeDataString(version)}&locale=en_US",
            HttpCompletionOption.ResponseHeadersRead,
            cancellationToken);
        EnsureDownloadSuccess(response);

        await using var stream = await response.Content.ReadAsStreamAsync(cancellationToken);
        using var document = await JsonDocument.ParseAsync(stream, cancellationToken: cancellationToken);
        if (!document.RootElement.TryGetProperty("checksums", out var checksums) ||
            checksums.ValueKind != JsonValueKind.Object)
        {
            throw new AppException("store.checksum_unavailable", 502, 502);
        }

        var root = Path.GetFullPath(applicationRoot);
        foreach (var checksum in checksums.EnumerateObject())
        {
            cancellationToken.ThrowIfCancellationRequested();
            var relativePath = checksum.Name.Replace('/', Path.DirectorySeparatorChar);
            var filePath = Path.GetFullPath(Path.Combine(root, relativePath));
            if (!filePath.StartsWith(root + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase) ||
                !File.Exists(filePath))
            {
                throw new AppException("store.checksum_mismatch", 400, 400, $"File={checksum.Name}");
            }

            await using var file = File.OpenRead(filePath);
            var actual = Convert.ToHexString(await MD5.HashDataAsync(file, cancellationToken)).ToLowerInvariant();
            if (!string.Equals(actual, checksum.Value.GetString(), StringComparison.OrdinalIgnoreCase))
            {
                throw new AppException("store.checksum_mismatch", 400, 400, $"File={checksum.Name}");
            }
        }
    }

    private async Task DownloadAndExtractZipAsync(
        string url,
        string expectedHash,
        PackageHashKind hashKind,
        string destination,
        CancellationToken cancellationToken)
    {
        // Ozet OLMADAN indirme yok (kapali basarisiz); bos ozet eskiden "dogrulamayi atla" demekti.
        if (string.IsNullOrWhiteSpace(expectedHash))
        {
            throw new AppException("store.integrity_unavailable", 422, 422, $"Url={url}");
        }

        var client = httpClientFactory.CreateClient();
        // ResponseHeadersRead ile yalnız bağlan+header fazını sınırlar (gövde indirme sınırsız kalır);
        // Infinite'te takılı sunucuya bağlanış sonsuza asılırdı.
        client.Timeout = TimeSpan.FromMinutes(2);
        using var response = await client.GetAsync(url, HttpCompletionOption.ResponseHeadersRead, cancellationToken);
        EnsureDownloadSuccess(response);

        var tempFile = Path.GetTempFileName();
        try
        {
            await using (var stream = File.Create(tempFile))
            {
                await response.Content.CopyToAsync(stream, cancellationToken);
            }

            await VerifyPackageHashAsync(tempFile, expectedHash, hashKind, cancellationToken);

            ZipFile.ExtractToDirectory(tempFile, destination, overwriteFiles: true);
        }
        finally
        {
            File.Delete(tempFile);
        }
    }

    internal enum PackageHashKind { Sha256, Sha1 }

    /// <summary>
    /// Indirilen paketin ozetini dogrular; uyusmazlik ya da bos/bozuk beklenen ozet = ret. SHA256
    /// varsayilandir; SHA1 YALNIZ WordPress icin kalir, cunku wordpress.org surum ozetini yalniz
    /// SHA1/MD5 yayinlar (SHA256 yayinlanmadigi icin karsilastirilacak bir deger yok).
    /// </summary>
    internal static async Task VerifyPackageHashAsync(
        string filePath, string expectedHash, PackageHashKind kind, CancellationToken cancellationToken)
    {
        var beklenen = (expectedHash ?? string.Empty).Trim();
        var uzunluk = kind == PackageHashKind.Sha256 ? 64 : 40;
        if (beklenen.Length != uzunluk || beklenen.Any(c => !Uri.IsHexDigit(c)))
        {
            throw new AppException("store.integrity_unavailable", 422, 422);
        }

        await using var stream = File.OpenRead(filePath);
        var hash = kind == PackageHashKind.Sha256
            ? await SHA256.HashDataAsync(stream, cancellationToken)
            : await SHA1.HashDataAsync(stream, cancellationToken);
        if (!string.Equals(Convert.ToHexString(hash), beklenen, StringComparison.OrdinalIgnoreCase))
        {
            throw new AppException("store.checksum_mismatch", 400, 400);
        }
    }

    private static void EnsureDownloadSuccess(HttpResponseMessage response)
    {
        if (response.StatusCode == HttpStatusCode.NotFound)
        {
            throw new AppException("store.download_not_found", 404, 404);
        }

        if (!response.IsSuccessStatusCode)
        {
            throw new AppException("store.download_failed", (int)response.StatusCode, 502);
        }
    }

    private static void FlattenSingleTopDirectory(string destination)
    {
        var root = new DirectoryInfo(destination);
        var directories = root.GetDirectories();
        if (directories.Length != 1 || root.GetFiles().Length > 0)
        {
            return;
        }

        var sourceDirectory = directories[0];
        foreach (var file in sourceDirectory.GetFiles("*", SearchOption.AllDirectories))
        {
            var relativePath = Path.GetRelativePath(sourceDirectory.FullName, file.FullName);
            var targetPath = Path.Combine(destination, relativePath);
            Directory.CreateDirectory(Path.GetDirectoryName(targetPath) ?? destination);
            file.MoveTo(targetPath, overwrite: true);
        }

        sourceDirectory.Delete(recursive: true);
    }

    private static void CopyDirectory(string source, string destination)
    {
        Directory.CreateDirectory(destination);
        foreach (var directory in Directory.EnumerateDirectories(source, "*", SearchOption.AllDirectories))
        {
            Directory.CreateDirectory(Path.Combine(destination, Path.GetRelativePath(source, directory)));
        }

        foreach (var file in Directory.EnumerateFiles(source, "*", SearchOption.AllDirectories))
        {
            var target = Path.Combine(destination, Path.GetRelativePath(source, file));
            Directory.CreateDirectory(Path.GetDirectoryName(target)!);
            File.Copy(file, target, overwrite: true);
        }
    }

    private static string BuildCommandDetails(string operation, CommandResult result)
    {
        var details = $"""
            Operation={operation}
            ExitCode={result.ExitCode}
            StandardOutput:
            {result.StandardOutput}
            StandardError:
            {result.StandardError}
            """;
        return details.Length <= 8000 ? details : details[..8000] + "\r\n... (diagnostic output truncated)";
    }

    private static string BuildDiagnosticDetails(Exception exception)
    {
        var details = exception.ToString();
        return details.Length <= 8000 ? details : details[..8000] + "\r\n... (diagnostic output truncated)";
    }

    private static void TryDeleteDirectory(string path)
    {
        try
        {
            if (Directory.Exists(path))
            {
                Directory.Delete(path, recursive: true);
            }
        }
        catch
        {
        }
    }

    private sealed record LaravelDependencies(
        string PhpComponentId,
        string PhpExecutable,
        string ComposerPath);

    /// <summary>Hedef klasör kuruluma hazırlanırken yana alınanlar.</summary>
    /// <param name="SidelineDirectory">Yana alınanların durduğu kardeş klasör (yoksa null).</param>
    /// <param name="Sidelined">Taşınan üst düzey girdiler; geri alma bunları yerine koyar.</param>
    internal sealed record DestinationPreparation(
        string? SidelineDirectory,
        IReadOnlyList<SidelinedEntry> Sidelined)
    {
        /// <summary>Müşterinin eski web.config'inden YENİ uygulamaya taşınmayan (yönlendirme/yeniden yazma) kuralların adları.</summary>
        public IReadOnlyList<string> SkippedRules { get; init; } = [];

        public static DestinationPreparation None { get; } = new(null, []);
    }

    /// <param name="DeployedEntries">Kopyaladığımız üst düzey girdiler; geri alma YALNIZ bunları siler.</param>
    /// <param name="Sidelined">Üzerine yazmadan önce yana alınan müşteri içeriği; geri alma bunları geri taşır.</param>
    internal sealed record DeploymentState(
        string Destination,
        string? SidelineDirectory,
        string[] DeployedEntries,
        IReadOnlyList<SidelinedEntry> Sidelined);

    private sealed record WordPressPackage(
        string Version,
        string DownloadUrl,
        string PackageSha1);
}
