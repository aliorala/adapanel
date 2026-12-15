using AdaPanel.Infrastructure.Support;
using AdaPanel.Core.Dtos.Statistics;
using AdaPanel.Core.Interfaces;

namespace AdaPanel.Infrastructure.Statistics;

/// <summary>
/// IIS W3C genişletilmiş erişim loglarını ayrıştırarak site trafik istatistikleri
/// üretir. Harici bir bağımlılık (AWStats/GoAccess) gerektirmez; logları doğrudan
/// okur ve <c>#Fields</c> başlığına göre sütunları eşler.
/// </summary>
/// <remarks>
/// Biçim bilgisi (yönerge satırları, sütun eşlemesi, boşluk ayracı) BU DOSYADA DEĞİL,
/// <see cref="W3cLogReader"/> içindedir — SEO günlük analizi de aynı ayrıştırıcıyı kullanır.
/// Buradaki iş yalnız TOPLAMA'dır (hangi alan hangi sayaca gider).
/// </remarks>
public sealed class WebStatisticsService(IIisSiteService iisSiteService) : IWebStatisticsService
{
    private const int MaxLinesScanned = 2_000_000;
    private const int TopCount = 15;

    public async Task<WebStatisticsDto> GetSiteStatisticsAsync(string siteName, int days, CancellationToken cancellationToken = default)
    {
        var site = await iisSiteService.GetSiteAsync(siteName, cancellationToken);
        return await ReadLogsAsync(siteName, days, IisLogPaths.ResolveSiteDirectory(site.Id), MaxLinesScanned, cancellationToken);
    }

    /// <inheritdoc cref="IWebStatisticsService.GetSiteTrafficAsync"/>
    public async Task<SiteTrafficDto> GetSiteTrafficAsync(string siteName, int days, CancellationToken cancellationToken = default)
    {
        var site = await iisSiteService.GetSiteAsync(siteName, cancellationToken);
        return await ReadTrafficAsync(siteName, days, IisLogPaths.ResolveSiteDirectory(site.Id), cancellationToken,
            token => iisSiteService.GetTrafficLogStateAsync(siteName, token));
    }

    /// <summary>
    /// Kota için trafik toplamı. İstatistikten FARKLARI (hepsi bilinçli):
    /// <list type="bullet">
    /// <item>Satırlar belleğe ALINMAZ ve satır sınırı YOKTUR: dosyalar satır satır akar, yalnız tek bir sayaç tutulur.
    /// (Eski yol 2 milyon satırda kesiyor ve yine de "ölçüldü" sayıyordu; yoğun bir sitede ay ortasında kota sessizce işlemez oldu.)</item>
    /// <item>Okunamayan dosya, başlığı (<c>#Fields</c>) olmayan dosya ve <c>sc-bytes</c> alanı OLMAYAN günlük
    /// "ölçülemedi"dir, sıfır DEĞİLDİR; toplam bu durumda okunabilen kısmın ALT SINIRIDIR.</item>
    /// </list>
    /// Dizin/dosya hiç yoksa sitenin IIS GÜNLÜK AYARINA bakılır: açık + W3C + site başına ise ölçülmüş sıfır
    /// (site istek almamış), kapalı/merkezî/okunamıyorsa "ölçülemedi". Dosya BULUNSA da ayar kapalı ya da merkezî ise
    /// (ay ortasında kapatılmış olabilir) sonuç eksiktir: eski dosyalar ölçümü "tam" göstermez.
    /// </summary>
    internal static async Task<SiteTrafficDto> ReadTrafficAsync(
        string siteName, int days, string logsDirectory, CancellationToken cancellationToken = default,
        Func<CancellationToken, Task<string>>? logState = null)
    {
        // Kesim tarihi TUR BAŞINDA bir kez hesaplanır; dosya ve satır süzgeçleri aynı değeri kullanır.
        var periodDays = Math.Clamp(days, 1, 365);
        var cutoff = DateTime.UtcNow.Date.AddDays(-(periodDays - 1));
        var cutoffText = cutoff.ToString("yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture);
        var result = new SiteTrafficDto { SiteName = siteName };

        FileInfo[] files;
        try
        {
            files = SelectLogFiles(new DirectoryInfo(logsDirectory).GetFiles("*.log*", SearchOption.TopDirectoryOnly), cutoff);
        }
        catch (DirectoryNotFoundException)
        {
            files = [];
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            result.Measured = false;
            result.Reasons = [SiteTrafficDto.ReasonCodes.FileUnreadable];
            return result;
        }

        var state = "Unknown";
        if (logState is not null)
        {
            try { state = await logState(cancellationToken); }
            catch (Exception exception) when (exception is not OperationCanceledException) { state = "Unknown"; }
        }

        if (files.Length == 0)
        {
            if (state is not ("Ok" or "BytesFieldMissing"))
            {
                result.Measured = false;
                result.Reasons = [SiteTrafficDto.ReasonCodes.LoggingUnavailable];
            }

            return result;
        }

        var reasons = new HashSet<string>(StringComparer.Ordinal);
        if (state == "LoggingUnavailable")
        {
            // Dosyalar var ama günlük şu an kapalı/W3C dışı/merkezî: toplam yalnız eski dosyaların ALT SINIRIDIR.
            reasons.Add(SiteTrafficDto.ReasonCodes.LoggingUnavailable);
        }

        long total = 0;
        foreach (var file in files)
        {
            cancellationToken.ThrowIfCancellationRequested();
            try
            {
                total += await SumFileBytesAsync(file.FullName, cutoffText, reasons, cancellationToken);
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch
            {
                reasons.Add(SiteTrafficDto.ReasonCodes.FileUnreadable);
            }
        }

        result.Bytes = total;
        result.Measured = reasons.Count == 0;
        result.Reasons = reasons.OrderBy(reason => reason, StringComparer.Ordinal).ToArray();
        return result;
    }

    /// <summary>
    /// Kesimden yeni günlük dosyaları, GÜN BAŞINA TEK dosya. Yalnız <c>.log</c>, <c>.log.zst</c>, <c>.log.gz</c> sayılır;
    /// <c>.tmp</c>/<c>.bak</c> kopyaları ve aynı günün hem açık hem sıkıştırılmış hâli iki kez toplanmaz
    /// (aynı gövdeli adlarda açık <c>.log</c> tercih edilir).
    /// </summary>
    internal static FileInfo[] SelectLogFiles(IEnumerable<FileInfo> candidates, DateTime cutoff)
    {
        static string? Stem(string name)
        {
            foreach (var suffix in new[] { ".log.zst", ".log.gz", ".log" })
            {
                if (name.EndsWith(suffix, StringComparison.OrdinalIgnoreCase)) return name[..^suffix.Length];
            }

            return null;
        }

        return candidates
            .Where(file => file.LastWriteTimeUtc.Date >= cutoff)
            .Select(file => (File: file, Stem: Stem(file.Name)))
            .Where(item => item.Stem is not null)
            .GroupBy(item => item.Stem!, StringComparer.OrdinalIgnoreCase)
            .Select(group => group.OrderBy(item => item.File.Name.EndsWith(".log", StringComparison.OrdinalIgnoreCase) ? 0 : 1).First().File)
            .ToArray();
    }

    private static async Task<long> SumFileBytesAsync(
        string path, string cutoffText, HashSet<string> reasons, CancellationToken cancellationToken)
    {
        using var reader = Seo.SeoLogFileSet.OpenText(path);
        W3cFieldIndex? fields = null;
        long sum = 0;
        string? line;
        while ((line = await reader.ReadLineAsync(cancellationToken)) is not null)
        {
            if (line.Length == 0)
            {
                continue;
            }

            if (line[0] == '#')
            {
                if (line.StartsWith(W3cLogReader.FieldsDirective, StringComparison.OrdinalIgnoreCase))
                {
                    fields = W3cLogReader.ParseFields(line);
                }

                continue;
            }

            if (fields is null)
            {
                reasons.Add(SiteTrafficDto.ReasonCodes.HeaderMissing);
                continue;
            }

            // Önce TARİH süzgeci, sonra alan denetimi: kesimden ESKİ satırlar sonucu etkilemez, alanı olmasa da ölçüm bozulmaz.
            var columns = line.Split(' ');
            var date = fields.Get(columns, "date");
            if (date.Length > 0 && string.CompareOrdinal(date, cutoffText) < 0)
            {
                continue;
            }

            if (!fields.Has("sc-bytes"))
            {
                reasons.Add(SiteTrafficDto.ReasonCodes.BytesFieldMissing);
                continue;
            }

            // IIS bilinmeyen değeri "-" yazar: bu satır bayt taşımıyor, hata değil.
            if (long.TryParse(fields.Get(columns, "sc-bytes"), out var bytes) && bytes > 0)
            {
                sum += bytes;
            }
        }

        return sum;
    }

    internal static async Task<WebStatisticsDto> ReadLogsAsync(string siteName, int days, string logsDirectory,
        int maxRecords, CancellationToken cancellationToken = default, Func<string, bool>? isProxyHop = null)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(maxRecords);
        var periodDays = Math.Clamp(days, 1, 365);
        var cutoff = DateTime.UtcNow.Date.AddDays(-(periodDays - 1));

        // IIS'in GERÇEK günlük dizini (sabit kodlu değil) — gerekçe: IisLogPaths.

        var result = new WebStatisticsDto
        {
            SiteName = siteName,
            PeriodDays = periodDays,
            GeneratedAtUtc = DateTime.UtcNow,
            LogPath = logsDirectory
        };

        FileInfo[] candidates;
        try
        {
            candidates = new DirectoryInfo(logsDirectory).GetFiles("*.log*", SearchOption.TopDirectoryOnly);
        }
        catch (DirectoryNotFoundException)
        {
            result.LogDirectoryMissing = true;
            return result;
        }

        // SIKISTIRILMIS GUNLER DE SAYILIR.
        //
        // Eskiden yalniz "*.log" toplaniyordu. Log dondurme eklendikten sonra kapanmis gunlukler
        // ZSTD ile arsivleniyor (".log.zst"), yani o gunler istatistik ekranindan SESSIZCE
        // dusuyordu: musteri gecmis trafigini kaybediyor ve sebebini hicbir yerde goremiyordu.
        // Dosya biciminin nasil acilacagina UZANTIYA gore degil ICERIGE gore karar veriliyor
        // (SeoLogFileSet.OpenText -> BackupDumpCompression.DetectFormat), boylece elle ".gz"
        // yapilmis bir gunluk de okunur.
        var files = SelectLogFiles(candidates, cutoff)
            .OrderByDescending(file => file.LastWriteTimeUtc)
            .ToArray();

        var aggregator = new Aggregator(isProxyHop ?? ProxyHopAddress.IsLocal);
        var linesScanned = 0;

        foreach (var file in files)
        {
            cancellationToken.ThrowIfCancellationRequested();
            try
            {
                if (await ParseFileAsync(file.FullName, cutoff, aggregator, () => linesScanned++, () => linesScanned, maxRecords, cancellationToken))
                {
                    result.ScanLimitReached = true;
                    break;
                }
            }
            catch (Exception exception) when (exception is not OperationCanceledException)
            {
                // TEK BOZUK/KİLİTLİ ARŞİV BÜTÜN İSTATİSTİĞİ DÜŞÜRMEZ (eskiden istisna yukarı çıkıyor ve ekran hiç sayı
                // göstermiyordu). Dosya atlanır AMA sessizce değil: sayı DTO'ya yazılır, ekran "eksik" uyarısı gösterir.
                // O dosyadan o ana kadar okunan satırlar sayıma girmiş olabilir; toplam bu yüzden ALT SINIRDIR.
                result.UnreadableFiles++;
            }
        }

        aggregator.Fill(result);
        return result;
    }

    /// <summary>
    /// W3C log satırlarını ayrıştırıp istatistik üretir. Birim testleri tarafından
    /// dosya sistemine bağlı kalmadan kullanılabilir.
    /// </summary>
    public static WebStatisticsDto AnalyzeLines(IEnumerable<string> lines, DateTime cutoff)
    {
        var aggregator = new Aggregator(ProxyHopAddress.IsLocal);

        foreach (var record in W3cLogReader.Read(lines))
        {
            aggregator.Add(record, cutoff);
        }

        var result = new WebStatisticsDto { GeneratedAtUtc = DateTime.UtcNow };
        aggregator.Fill(result);
        return result;
    }

    private static async Task<bool> ParseFileAsync(
        string path,
        DateTime cutoff,
        Aggregator aggregator,
        Action onLine,
        Func<int> currentCount,
        int maxRecords,
        CancellationToken cancellationToken)
    {
        // Sikistirilmis gunlukleri de okur; bicim uzantidan degil ICERIKTEN cozulur. Paylasim
        // kipi (ReadWrite | Delete) orada da korunuyor -- IIS o anda yaziyor olabilir.
        using var reader = Seo.SeoLogFileSet.OpenText(path);

        await foreach (var record in W3cLogReader.ReadAsync(reader, cancellationToken))
        {
            if (currentCount() >= maxRecords)
            {
                return true;
            }

            onLine();
            aggregator.Add(record, cutoff);
        }
        return false;
    }

    /// <summary>
    /// Ayrı ziyaretçi kümesinin üst sınırı. Aşılırsa sayaç doyar ve DTO bunu "yaklaşık" diye
    /// bildirir — 250.000'i "gerçek sayı" gibi göstermek yanlış bilgi olurdu.
    /// </summary>
    private const int MaxUniqueVisitors = 250_000;

    /// <summary>
    /// Sayfa/kaynak sözlüklerinin üst sınırı. Anahtarlar İSTEMCİNİN yazdığı değerlerdir
    /// (URL yolu, Referer başlığı) ve IIS 404'leri de günlüğe yazar; sınırsız bırakılırsa bir
    /// güvenlik tarayıcısı tek istekte yüzlerce MB biriktirir.
    /// </summary>
    private const int MaxDistinctKeys = 50_000;

    private sealed class Aggregator(Func<string, bool> isProxyHop)
    {
        // Günlükteki c-ip, İSTEĞİ GÖNDEREN SOKETİN adresidir. Önde panelin kendi Nginx'i varsa bu hep makinenin
        // kendi adresidir (gerçek ziyaretçi yalnız X-Forwarded-For'dadır ve IIS günlüğüne yazılmaz). Bu adresleri
        // "ziyaretçi" saymak, yüz binlerce isteğe "tekil ziyaretçi 1" dedirtiyordu.
        private long proxyHopRequests;
        private readonly HashSet<string> uniqueVisitors = new(StringComparer.OrdinalIgnoreCase);
        private readonly Dictionary<string, long> pages = new(StringComparer.OrdinalIgnoreCase);
        private readonly Dictionary<string, long> referrers = new(StringComparer.OrdinalIgnoreCase);
        private readonly Dictionary<string, long> daily = new(StringComparer.Ordinal);

        /// <summary>Ziyaretçi kümesi sınıra dayandı mı (sayı artık kesin değil).</summary>
        public bool VisitorsApproximate { get; private set; }

        /// <summary>
        /// Sözlüğü sınır içinde tutar. Dolduğunda EN SEYREK anahtarlar atılır, yenileri değil:
        /// tersi yapılsaydı önce gelen çöp sözlüğü doldurur ve sonradan gelen GERÇEK popüler
        /// sayfalar hiç sayılamazdı. Yalnız ilk 15 gösterildiği için seyrek kuyruğu atmak
        /// cevabı değiştirmez.
        /// </summary>
        private static void Budala(Dictionary<string, long> map)
        {
            if (map.Count <= MaxDistinctKeys)
            {
                return;
            }

            var esik = 1L;
            while (map.Count > MaxDistinctKeys / 2 && esik < 1_000_000)
            {
                foreach (var anahtar in map.Where(item => item.Value <= esik).Select(item => item.Key).ToArray())
                {
                    map.Remove(anahtar);
                }

                esik *= 2;
            }
        }

        private long totalRequests;
        private long totalBytes;
        private long status2xx;
        private long status3xx;
        private long status4xx;
        private long status5xx;

        /// <summary>Veri satırları var ama <c>sc-bytes</c> alanı olmayan başlıkla yazılmış.</summary>
        public bool BytesFieldMissing { get; private set; }

        public void Add(W3cLogRecord record, DateTime cutoff)
        {
            if (!record.Fields.Has("sc-bytes"))
            {
                BytesFieldMissing = true;
            }

            var date = record.Get("date");
            // IIS W3C 'date' alanı ISO yyyy-MM-dd; InvariantCulture ile parse (Türkçe locale'de de doğru, kültür-bağımsız).
            if (!string.IsNullOrEmpty(date) &&
                DateTime.TryParse(date, System.Globalization.CultureInfo.InvariantCulture, System.Globalization.DateTimeStyles.None, out var parsedDate) &&
                parsedDate.Date < cutoff)
            {
                return;
            }

            totalRequests++;

            var clientIp = record.Get("c-ip");
            if (!string.IsNullOrEmpty(clientIp) && clientIp != "-" && isProxyHop(clientIp))
            {
                proxyHopRequests++;
            }
            else if (!string.IsNullOrEmpty(clientIp) && clientIp != "-")
            {
                if (uniqueVisitors.Count < MaxUniqueVisitors)
                {
                    uniqueVisitors.Add(clientIp);
                }
                else
                {
                    VisitorsApproximate = true;
                }
            }

            var uri = record.Get("cs-uri-stem");
            if (!string.IsNullOrEmpty(uri) && uri != "-")
            {
                Increment(pages, uri);
                Budala(pages);
            }

            var referer = record.Get("cs(Referer)");
            if (!string.IsNullOrEmpty(referer) && referer != "-")
            {
                Increment(referrers, NormalizeReferer(referer));
                Budala(referrers);
            }

            if (!string.IsNullOrEmpty(date))
            {
                Increment(daily, date);
            }

            var status = record.Get("sc-status");
            if (int.TryParse(status, out var statusCode))
            {
                switch (statusCode)
                {
                    case >= 200 and < 300: status2xx++; break;
                    case >= 300 and < 400: status3xx++; break;
                    case >= 400 and < 500: status4xx++; break;
                    case >= 500: status5xx++; break;
                }
            }

            var bytes = record.Get("sc-bytes");
            if (long.TryParse(bytes, out var byteCount))
            {
                totalBytes += byteCount;
            }
        }

        public void Fill(WebStatisticsDto result)
        {
            result.HasData = totalRequests > 0;
            result.TotalRequests = totalRequests;
            // Günlükteki adres bu makinenin KENDİ adresiyse (cron'un kendi kendine istekleri de dahil) gerçek ziyaretçi değildir.
            // Dışarıdan HİÇ adres yoksa sayı ölçülemez (0 değil). Dışarıdan adres varsa sayı yalnız onları kapsar: alt sınırdır ("N+").
            // Önde Nginx olup olmadığı burada ölçülmez; metin kesin vekil iddiasında bulunmaz.
            var noExternalVisitor = proxyHopRequests > 0 && uniqueVisitors.Count == 0;
            result.VisitorsBehindProxy = noExternalVisitor;
            result.UniqueVisitors = noExternalVisitor ? 0 : uniqueVisitors.Count;
            result.UniqueVisitorsApproximate = VisitorsApproximate || (!noExternalVisitor && proxyHopRequests > 0);
            result.TotalBytes = totalBytes;
            result.BytesFieldMissing = BytesFieldMissing;
            result.Status2xx = status2xx;
            result.Status3xx = status3xx;
            result.Status4xx = status4xx;
            result.Status5xx = status5xx;
            result.TopPages = Top(pages);
            result.TopReferrers = Top(referrers);
            result.DailyHits = daily
                .OrderBy(pair => pair.Key, StringComparer.Ordinal)
                .Select(pair => new StatBucketDto { Key = pair.Key, Count = pair.Value })
                .ToArray();
        }

        private static IReadOnlyCollection<StatBucketDto> Top(Dictionary<string, long> source) =>
            source
                .OrderByDescending(pair => pair.Value)
                .Take(TopCount)
                .Select(pair => new StatBucketDto { Key = pair.Key, Count = pair.Value })
                .ToArray();

        private static void Increment(Dictionary<string, long> map, string key) =>
            map[key] = map.TryGetValue(key, out var existing) ? existing + 1 : 1;

        private static string NormalizeReferer(string referer)
        {
            if (Uri.TryCreate(referer, UriKind.Absolute, out var uri))
            {
                return uri.Host;
            }

            return referer.Length > 80 ? referer[..80] : referer;
        }
    }
}

/// <summary>
/// Günlükteki istemci adresi bu MAKİNENİN kendi adresi mi (loopback ya da bir ağ arayüzü)? Öyleyse istek önde duran
/// bir vekilden (panelin Nginx'i) gelmiştir ve adres gerçek ziyaretçiyi göstermez.
/// </summary>
internal static class ProxyHopAddress
{
    private static readonly Lazy<HashSet<System.Net.IPAddress>> LocalAddresses = new(() =>
    {
        var set = new HashSet<System.Net.IPAddress>();
        try
        {
            foreach (var nic in System.Net.NetworkInformation.NetworkInterface.GetAllNetworkInterfaces())
            {
                foreach (var unicast in nic.GetIPProperties().UnicastAddresses)
                {
                    set.Add(Normalize(unicast.Address));
                }
            }
        }
        catch (Exception exception) when (exception is System.Net.NetworkInformation.NetworkInformationException or InvalidOperationException)
        {
            // Arayüzler okunamazsa yalnız loopback bilinir: bu "vekil yok" demek değildir ama en kötü hâl bugünkü davranıştır.
        }

        return set;
    });

    public static bool IsLocal(string value)
    {
        if (!System.Net.IPAddress.TryParse(value.Trim(), out var address))
        {
            return false;
        }

        address = Normalize(address);
        return System.Net.IPAddress.IsLoopback(address) || LocalAddresses.Value.Contains(address);
    }

    private static System.Net.IPAddress Normalize(System.Net.IPAddress address) =>
        address.IsIPv4MappedToIPv6 ? address.MapToIPv4() : address;
}
