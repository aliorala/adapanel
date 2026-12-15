using AdaPanel.Core.Dtos.Advisor;
using AdaPanel.Core.Interfaces;
using System.Diagnostics;
using Microsoft.Extensions.Logging;

namespace AdaPanel.Infrastructure.Advisor;

/// <summary>
/// "Dikkat" toplayıcı: menü rozetleri ve bildirim çekmecesi için TEK kaynak.
/// <para>
/// Mevcut servislerin sağlık denetimlerini çağırır ve sinyalleri (Danışman, bekleyen bileşen güncellemeleri,
/// panel güncellemesi, DNS bind sağlığı, durmuş servisler) tek listede birleştirir. Sebebi:
/// 2026-07-23'te sorun panelde ÖLÇÜLÜYORDU ama kimsenin baktığı ekranda görünmüyordu; rozet bunun
/// tekrarlanmasını engeller.
/// </para>
/// Her kaynak ayrı try/catch: bir servis (ör. GitHub'a çıkan güncelleme kontrolü) patlarsa rozet
/// boş kalmaz, yalnız o kaynak <see cref="AttentionSummaryDto.FailedSources"/>'a yazılır.
/// </summary>
public sealed class AttentionService(
    IAdvisorService advisorService,
    IComponentBootstrapper componentBootstrapper,
    ISelfUpdateService selfUpdateService,
    IDnsService dnsService,
    IDomainRefreshService domainRefreshService,
    IHealthService healthService,
    ILogger<AttentionService>? logger = null,
    Automation.IAlertDeliveryFailureStore? alertFailures = null,
    ICustomerScopeService? customerScopes = null,
    Microsoft.Extensions.Options.IOptions<Options.PanelRuntimeOptions>? runtimeOptions = null) : IAttentionService
{
    public async Task<AttentionSummaryDto> GetSummaryAsync(CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var items = new List<AttentionItemDto>();
        var failed = new List<string>();
        var stage = Stopwatch.StartNew();
        var durations = new List<string>();
        void RecordDuration(string source)
        {
            durations.Add($"{source}={stage.ElapsedMilliseconds}");
            stage.Restart();
        }

        // 1) Danışman raporu: SSL bitişi, disk/bellek, güvenlik ayarları... Zaten önceliklendirilmiş
        // maddeler olduğu gibi aktarılır (tekrar yorumlamıyoruz).
        try
        {
            var report = await advisorService.GetReportAsync(cancellationToken);
            failed.AddRange(report.FailedChecks);
            foreach (var item in report.Items)
            {
                items.Add(new AttentionItemDto
                {
                    Id = item.Id,
                    Severity = item.Severity,
                    TitleKey = item.TitleKey,
                    // Danisman ACIKLAMAYI zaten uretiyor; eskiden burada dusuruluyordu ve
                    // kullanici yalnizca sorunun adini goruyordu.
                    DescriptionKey = item.DetailKey,
                    Detail = item.Detail,
                    SslRepair = item.SslRepair,
                    AffectedCount = item.AffectedCount,
                    Section = string.IsNullOrWhiteSpace(item.ActionSection) ? "advisor" : item.ActionSection
                });
            }
        }
        catch (Exception exception) when (exception is not OperationCanceledException || !cancellationToken.IsCancellationRequested) { failed.Add("advisor"); }
        RecordDuration("advisor");

        // 2) Kurulu bileşen güncellemeleri (önbellekten okunur, ağa çıkılmaz).
        // NOT: Danışman da aynı id'yi ("component-updates") üretebilir → Deduplicate tekilleştirir.
        try
        {
            // Sayacı CANLI önbellekten al: otomasyon durumu günde bir yazılır, dolayısıyla kullanıcı
            // güncellemeyi kurduktan sonra da "1 güncelleme bekliyor" demeye devam ederdi.
            var pendingUpdates = await componentBootstrapper.GetPendingUpdateCountAsync(cancellationToken);
            if (pendingUpdates > 0)
            {
                items.Add(new AttentionItemDto
                {
                    Id = "component-updates",
                    Severity = "warning",
                    TitleKey = "attention.software.updates",
                    DescriptionKey = "attention.software.updates.desc",
                    Detail = pendingUpdates.ToString(System.Globalization.CultureInfo.InvariantCulture),
                    AffectedCount = pendingUpdates,
                    Section = "software"
                });
            }
        }
        catch (Exception exception) when (exception is not OperationCanceledException || !cancellationToken.IsCancellationRequested) { failed.Add("components"); }
        RecordDuration("components");

        // 3) Panel güncellemesi (GitHub Releases; ağ hatası tüm raporu bozmasın).
        try
        {
            var update = await selfUpdateService.CheckForUpdateAsync(forceRefresh: false, cancellationToken);
            if (update.IsUpdateAvailable)
            {
                items.Add(new AttentionItemDto
                {
                    Id = "panel-update",
                    Severity = "warning",
                    TitleKey = "attention.update.panel",
                    DescriptionKey = "attention.update.panel.desc",
                    Detail = update.LatestVersion,
                    Section = "updates"
                });
            }
        }
        catch (Exception exception) when (exception is not OperationCanceledException || !cancellationToken.IsCancellationRequested) { failed.Add("panelUpdate"); }
        RecordDuration("panelUpdate");

        // 4) DNS'in DIŞARIYA yanıt verebilirliği. Bu, 2026-07-23 kesintisinin ta kendisidir:
        // servis "Running" iken yalnız loopback'e bind kalmıştı → KRİTİK + tek-tık onarım.
        try
        {
            var dns = await dnsService.GetServerHealthAsync(cancellationToken);
            if (string.Equals(dns.ServiceStatus, "Unknown", StringComparison.OrdinalIgnoreCase))
                failed.Add("dns");
            if (dns.NeedsRepair)
            {
                items.Add(new AttentionItemDto
                {
                    Id = "dns-not-publicly-bound",
                    Severity = "critical",
                    TitleKey = "attention.dns.notPubliclyBound",
                    DescriptionKey = "attention.dns.notPubliclyBound.desc",
                    Detail = dns.Details,
                    Section = "dns",
                    ActionEndpoint = "/api/v1/dns/server/repair",
                    ActionMethod = "POST"
                });
            }
        }
        catch (Exception exception) when (exception is not OperationCanceledException || !cancellationToken.IsCancellationRequested) { failed.Add("dns"); }
        RecordDuration("dns");

        // 4b) Panel güncellendiğinde YENİ varsayılanlar yalnız yeni alan adlarına uygulanır; eskiden
        // eklenmiş alan adları DMARC/DKIM/MX gibi kayıtlardan habersiz kalır. Bu eksiklik kendini
        // ancak "giden postalarım spam'e düşüyor" olarak, aylar sonra belli eder. Panel bunu KENDİSİ
        // fark etmeli: durumu değiştirmeden ölç, tek-tık tazeleme sun (onay kullanıcıda kalsın).
        try
        {
            var stale = await domainRefreshService.InspectAllAsync(cancellationToken);
            if (stale.FailedSites > 0 || stale.Results.Any(result => !string.IsNullOrWhiteSpace(result.Error)))
                failed.Add("domains");
            if (stale.UpdatedSites > 0)
            {
                var names = stale.Results
                    .Where(item => item.Error.Length == 0 && !item.AlreadyCurrent)
                    .Select(item => item.SiteName)
                    .Take(5)
                    .ToArray();

                items.Add(new AttentionItemDto
                {
                    Id = "domains-stale-defaults",
                    Severity = "warning",
                    TitleKey = "attention.domains.staleDefaults",
                    DescriptionKey = "attention.domains.staleDefaults.desc",
                    Detail = $"{stale.UpdatedSites}/{stale.TotalSites}: {string.Join(", ", names)}" +
                             (stale.UpdatedSites > names.Length ? " …" : string.Empty),
                    Section = "dns",
                    ActionEndpoint = "/api/v1/server-health/refresh-domains",
                    ActionMethod = "POST"
                });
            }

            // SUNUCU GENELI bulgular da rozete girmeli.
            //
            // Bunlar bir alan adina degil sunucuya aittir (posta karsilama adi, kapali guvenlik
            // duvari portu), dolayisiyla UpdatedSites'a hic yansimazlar. Yansimayinca rozet
            // cikmiyor, dugme gorunmuyor ve onarma hic calismiyordu -- kisir dongu. Canlida tam
            // olarak bu oldu: karsilama adi yanlisti, onarma bunu duzeltebiliyordu ama panel
            // eksigi hic gostermedi.
            foreach (var finding in stale.ServerFindings.Where(item => !item.Repaired))
            {
                items.Add(new AttentionItemDto
                {
                    // Ayrinti kimlige giriyor: uc kapali port ayni Key'i tasiyor ve Id'ye
                    // girmezse tekillestirme ucunu tek maddeye indiriyordu.
                    Id = $"server-finding:{finding.Key}:{finding.Detail}",
                    Severity = string.Equals(finding.Severity, "fail", StringComparison.OrdinalIgnoreCase) ? "critical" : "warning",
                    TitleKey = finding.Key,
                    Detail = finding.Detail,
                    Section = "health",
                    ActionEndpoint = finding.NeedsConfirmation ? string.Empty : "/api/v1/server-health/refresh-domains",
                    ActionMethod = finding.NeedsConfirmation ? string.Empty : "POST"
                });
            }
        }
        catch (Exception exception) when (exception is not OperationCanceledException || !cancellationToken.IsCancellationRequested) { failed.Add("domains"); }
        RecordDuration("domains");

        // 4c) Uyarı teslimi: e-posta VE webhook başarısızsa uyarı kimseye ulaşmıyordur. Eskiden bu
        // yalnız günlüğe düşüyordu; yönetici "uyarı gelmiyor" diye sorunu aylarca bilmezdi.
        if (alertFailures is not null)
        {
            try
            {
                var undelivered = ((await alertFailures.ReadAsync(cancellationToken)) ?? []).Values
                    .OrderByDescending(item => item.LastAttemptUtc).ToList();
                if (undelivered.Count > 0)
                {
                    items.Add(new AttentionItemDto
                    {
                        Id = "alert-delivery-failed",
                        Severity = "warning",
                        TitleKey = "attention.alerts.deliveryFailed",
                        DescriptionKey = "attention.alerts.deliveryFailed.desc",
                        Detail = undelivered[0].Detail,
                        AffectedCount = undelivered.Count,
                        Section = "settings"
                    });
                }
            }
            catch (Exception exception) when (exception is not OperationCanceledException || !cancellationToken.IsCancellationRequested) { failed.Add("alertDelivery"); }
            RecordDuration("alertDelivery");
        }

        // 4d) ABONELİK askısı/kotası (M2/M3): askıda kapatılamayan ya da açılamayan kaynaklar, panelin
        // kapatamadığı kaynak türleri ve disk tavanını aşan abonelikler. Bunlar zorlama turunda tespit
        // edilip kaydedilir; burada yalnız OKUNUR (ağır ölçüm yapılmaz). Sessiz başarı yok: askı
        // "uygulandı" görünür ama FTP/site açık kalıyorsa yöneticinin görebileceği tek yer burasıdır.
        if (customerScopes is not null)
        {
            try
            {
                var states = await customerScopes.GetAttentionStatesAsync(cancellationToken);
                var pending = states.Where(item => item.PendingClose.Count + item.PendingRestore.Count > 0).ToArray();
                if (pending.Length > 0)
                {
                    var names = pending
                        .SelectMany(item => item.PendingClose.Concat(item.PendingRestore))
                        .Distinct(StringComparer.OrdinalIgnoreCase)
                        .Take(8)
                        .ToArray();
                    items.Add(new AttentionItemDto
                    {
                        Id = "subscription-suspension-pending",
                        Severity = "critical",
                        TitleKey = "attention.subscription.suspensionPending",
                        DescriptionKey = "attention.subscription.suspensionPending.desc",
                        Detail = string.Join(", ", names),
                        AffectedCount = pending.Length,
                        Section = "accounts"
                    });
                }

                var unsupported = states.Where(item => item.Unsupported.Count > 0).ToArray();
                if (unsupported.Length > 0)
                {
                    items.Add(new AttentionItemDto
                    {
                        Id = "subscription-suspension-unsupported",
                        Severity = "warning",
                        TitleKey = "attention.subscription.suspensionUnsupported",
                        DescriptionKey = "attention.subscription.suspensionUnsupported.desc",
                        Detail = string.Join(", ", unsupported.SelectMany(item => item.Unsupported).Distinct(StringComparer.OrdinalIgnoreCase)),
                        AffectedCount = unsupported.Length,
                        Section = "accounts"
                    });
                }

                var overage = states.Where(item => item.DiskOverage is not null).ToArray();
                if (overage.Length > 0)
                {
                    var worst = overage.OrderByDescending(item => item.DiskOverage!.UsageMb - item.DiskOverage.MaxDiskMb).First().DiskOverage!;
                    items.Add(new AttentionItemDto
                    {
                        Id = "subscription-disk-over-quota",
                        Severity = "warning",
                        TitleKey = "attention.subscription.diskOverQuota",
                        DescriptionKey = "attention.subscription.diskOverQuota.desc",
                        Detail = $"{worst.UsageMb}/{worst.MaxDiskMb} MB",
                        AffectedCount = overage.Length,
                        Section = "accounts"
                    });
                }

                // Trafik kotası olan ama günlüğü ÖLÇÜLEMEYEN abonelikler: "kota aşılmadı" denemez, kota işlemiyor olabilir.
                var unmeasured = states.Where(item => item.TrafficUnmeasured is not null).ToArray();
                if (unmeasured.Length > 0)
                {
                    items.Add(new AttentionItemDto
                    {
                        Id = "subscription-traffic-unmeasured",
                        Severity = "warning",
                        TitleKey = "attention.subscription.trafficUnmeasured",
                        DescriptionKey = "attention.subscription.trafficUnmeasured.desc",
                        Detail = string.Join(", ", unmeasured.SelectMany(item => item.TrafficUnmeasured!.Reasons.Split(',', StringSplitOptions.RemoveEmptyEntries)).Distinct(StringComparer.Ordinal).Select(DescribeTrafficReason)),
                        AffectedCount = unmeasured.Length,
                        Section = "accounts"
                    });
                }
            }
            catch (Exception exception) when (exception is not OperationCanceledException || !cancellationToken.IsCancellationRequested) { failed.Add("subscriptions"); }
            RecordDuration("subscriptions");
        }

        // 4e) Yarım kalmış "üstüne kur" işleri: müşterinin eski içeriği yana alınmış ama kurulum bitmemiş (süreç öldü ya da
        // geri koyma çakıştı). Hiçbir şey silinmedi; klasör yolu burada ve e-postada.
        if (runtimeOptions is not null)
        {
            try
            {
                var dataRoot = Path.GetFullPath(Environment.ExpandEnvironmentVariables(runtimeOptions.Value.DataRoot));
                var interrupted = AppStore.AppInstallJournal.AttentionEntries(dataRoot);
                if (interrupted.Count > 0)
                {
                    items.Add(new AttentionItemDto
                    {
                        Id = "app-install-interrupted",
                        Severity = "critical",
                        TitleKey = "attention.appInstall.interrupted",
                        DescriptionKey = "attention.appInstall.interrupted.desc",
                        Detail = string.Join(" | ", interrupted.Select(item => $"{item.Destination} <- {item.SidelineDirectory}")),
                        AffectedCount = interrupted.Count,
                        Section = "health"
                    });
                }
            }
            catch (Exception exception) when (exception is not OperationCanceledException || !cancellationToken.IsCancellationRequested) { failed.Add("appInstall"); }
            RecordDuration("appInstall");
        }

        // 5) Durmuş Windows servisleri → tek-tık yeniden başlat.
        try
        {
            foreach (var service in await healthService.GetHealthAsync(cancellationToken))
            {
                if (string.Equals(service.Status, "Unknown", StringComparison.OrdinalIgnoreCase))
                    failed.Add("services");
                if (!string.Equals(service.Status, "Stopped", StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                items.Add(new AttentionItemDto
                {
                    Id = $"service-stopped:{service.Name}",
                    Severity = ServiceSeverity(service.Name),
                    TitleKey = "attention.service.stopped",
                    DescriptionKey = "attention.service.stopped.desc",
                    Detail = string.IsNullOrWhiteSpace(service.Label) ? service.Name : service.Label,
                    Section = "health",
                    ActionEndpoint = "/api/v1/server-health/restart",
                    ActionMethod = "POST",
                    ActionPayload = new Dictionary<string, string> { ["name"] = service.Name }
                });
            }
        }
        catch (Exception exception) when (exception is not OperationCanceledException || !cancellationToken.IsCancellationRequested) { failed.Add("services"); }
        RecordDuration("services");
        logger?.LogInformation("Attention probe durations (ms): {Durations}", string.Join(", ", durations));

        var ordered = Prioritize(items);
        return new AttentionSummaryDto
        {
            CriticalCount = ordered.Count(item => item.Severity == "critical"),
            WarningCount = ordered.Count(item => item.Severity == "warning"),
            InfoCount = ordered.Count(item => item.Severity == "info"),
            TotalCount = ordered.Count,
            CheckedAtUtc = DateTime.UtcNow,
            SectionCounts = CountBySection(ordered),
            FailedSources = failed.Distinct(StringComparer.OrdinalIgnoreCase).ToList(),
            Items = ordered
        };
    }

    /// <summary>
    /// Tekilleştirir (aynı sorunu iki kaynak da bildirebilir; ÖNEMİ YÜKSEK olan kazanır) ve
    /// önceliğe göre sıralar. Aynı önem içinde bölüm adına göre sıralanır → liste her taramada
    /// aynı sırada gelir, kullanıcı "yeni madde" ile "yer değiştirmiş madde"yi karıştırmaz.
    /// </summary>
    internal static List<AttentionItemDto> Prioritize(IEnumerable<AttentionItemDto> items)
    {
        var byId = new Dictionary<string, AttentionItemDto>(StringComparer.OrdinalIgnoreCase);
        foreach (var item in items)
        {
            var key = string.IsNullOrWhiteSpace(item.Id) ? Guid.NewGuid().ToString("n") : item.Id;
            if (!byId.TryGetValue(key, out var existing) || SeverityRank(item.Severity) < SeverityRank(existing.Severity))
            {
                byId[key] = item;
            }
        }

        return byId.Values
            .OrderBy(item => SeverityRank(item.Severity))
            .ThenBy(item => item.Section, StringComparer.OrdinalIgnoreCase)
            .ThenBy(item => item.Id, StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    /// <summary>Menü rozetleri için bölüm başına sayaç.</summary>
    internal static Dictionary<string, int> CountBySection(IEnumerable<AttentionItemDto> items)
    {
        var counts = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        foreach (var item in items)
        {
            var section = string.IsNullOrWhiteSpace(item.Section) ? "advisor" : item.Section;
            counts[section] = counts.TryGetValue(section, out var current) ? current + 1 : 1;
        }

        return counts;
    }

    /// <summary>
    /// Web/DNS çekirdek servisleri durduğunda SİTELER YAYINDA DEĞİLDİR → kritik. Diğerleri
    /// (veritabanı, mail, FTP) tek bir hizmeti etkiler → uyarı.
    /// </summary>
    internal static string ServiceSeverity(string serviceName) =>
        serviceName.ToUpperInvariant() switch
        {
            "W3SVC" or "WAS" or "DNS" => "critical",
            _ => "warning"
        };

    private static int SeverityRank(string severity) => severity switch
    {
        "critical" => 0,
        "warning" => 1,
        _ => 2
    };

    /// <summary>Trafik ölçülemedi sebep kodunu okunur metne çevirir (ham kod kullanıcıya gösterilmez).</summary>
    internal static string DescribeTrafficReason(string code) => code switch
    {
        "file_unreadable" => "günlük dosyası okunamadı",
        "bytes_field_missing" => "günlükte sc-bytes alanı yok",
        "header_missing" => "günlük başlığı (#Fields) yok",
        "scan_limit" => "okuma sınırına ulaşıldı",
        "logging_unavailable" => "site günlüğü kapalı, W3C değil ya da merkezî",
        _ => "bilinmeyen sebep"
    };
}
