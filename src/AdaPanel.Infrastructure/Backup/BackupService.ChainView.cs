using System.IO.Compression;
using System.Text.Json;
using AdaPanel.Core.Common;
using AdaPanel.Core.Dtos.Backup;

namespace AdaPanel.Infrastructure.Backup;

public sealed partial class BackupService
{
    // =====================================================================================
    // ARTIMLI ZINCIRIN "GECERLI GORUNUMU" (madde 25) + UZAK KOPYADAN GOZATMA (Y1)
    //
    // OLCULEN HATA (25): artimli bir yedeginin icinde gezme ve secerek geri yukleme/indirme yalniz SON
    // halkanin arsivini aciyordu. Artimli halka yalniz DEGISEN dosyalari tasir; yani kullanici son
    // halkada degismemis dosyalari goremiyor, secemiyor ve geri yukleyemiyordu. Tam geri yukleme
    // (RestoreAsync) ise zinciri tam yedekten baslayip sirayla uyguluyordu: iki yol birbirini yalanliyordu.
    //
    // Karar: gozatma, secerek geri yukleme ve secili indirme AYNI tek kaynaktan okur: zincirin halkalari
    // tam yedekten hedefe dogru sirayla birlestirilir; sonraki halka ayni adi ezer, halkanin
    // deleted.json listesi o ana kadarki dosyalari duser (RestoreAsync'in uyguladigi kuralin aynisi).
    //
    // Y1: yerel dosyasi olmayan ama uzak kopyasi duran yedek de ayni yoldan acilir (PrepareChainAsync:
    // ozet dogrulamasi + gecici dosya temizligi). Gozatmada her klasor tiklamasinda GB'larca dosya
    // yeniden inmesin diye indirilen kopya KISA OMURLU bir onbellekte (RemoteBrowseCache) tutulur.
    // =====================================================================================

    /// <summary>Gozatma/secili indirme icin uzaktan indirilecek toplam boyut tavani (asilirsa boyut soylenir).</summary>
    internal const long RemoteBrowseMaxBytes = 2L * 1024 * 1024 * 1024;

    /// <summary>
    /// TEK KURAL (denetim 3): zincirde halkalar boyunca BIRLESEN yollar yalniz dosya onekleridir
    /// (<c>files/</c> ve abonelikte <c>sites/&lt;site&gt;/files/</c>). Veritabani dokumu, posta ve diger her sey
    /// SON halkadan gelir (her halka tam tasir). Tam geri yukleme (RestoreSiteChainAsync/RestoreSubscriptionChainAsync)
    /// ve birlesik gorunum ayni yardimcilari kullanir; ikisi bir daha ayrismasin.
    /// </summary>
    internal const string ChainMergedFilesPrefix = "files/";

    internal static string SiteChainFilesPrefix(string siteName) => $"sites/{siteName}/files/";

    internal static bool IsChainMergedPath(string normalizedPath)
    {
        if (normalizedPath.StartsWith(ChainMergedFilesPrefix, StringComparison.OrdinalIgnoreCase)) return true;
        if (!normalizedPath.StartsWith("sites/", StringComparison.OrdinalIgnoreCase)) return false;
        var slash = normalizedPath.IndexOf('/', "sites/".Length);
        return slash > "sites/".Length && normalizedPath.AsSpan(slash).StartsWith("/files/", StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>Yalniz testler: onbellekteki gecici kopya sayisi.</summary>
    internal static int RemoteBrowseCachedCount => RemoteBrowseCache.Count;

    /// <summary>Yalniz testler: bosta/omur sinirlari (varsayilan 5 dk / 20 dk).</summary>
    internal static void SetRemoteBrowseLimitsForTests(TimeSpan idle, TimeSpan maxAge)
    {
        RemoteBrowseCache.IdleTtl = idle;
        RemoteBrowseCache.MaxAge = maxAge;
    }

    /// <summary>Yalniz testler/bakim: suresi dolan kopyalari simdi sil.</summary>
    internal static void SweepRemoteBrowseCache() => RemoteBrowseCache.Sweep();

    /// <summary>Servis kapanirken: onbellekteki butun gecici kopyalari at (kullanimdakiler birakilinca silinir).</summary>
    internal static void ShutdownRemoteBrowseCache() => RemoteBrowseCache.Shutdown();

    /// <summary>Yalniz testler: ayni anda indirme sinirlari ve bekleme suresi.</summary>
    internal static void SetRemoteBrowseDownloadLimitsForTests(int concurrent, TimeSpan globalWait, TimeSpan sameBackupWait) =>
        RemoteBrowseCache.SetDownloadLimits(concurrent, globalWait, sameBackupWait);

    /// <summary>Acik zincir gorunumu: sirali arsivler + birlestirilmis girdi listesi. Dispose hepsini kapatir.</summary>
    private sealed class ChainView(IReadOnlyList<ZipArchive> archives, IReadOnlyList<ZipArchiveEntry> entries, IDisposable owner) : IDisposable
    {
        public IReadOnlyList<ZipArchive> Archives { get; } = archives;

        /// <summary>Zincirin birlesmis hali: sonraki halka ayni adi ezmis, silinenler dusmus.</summary>
        public IReadOnlyList<ZipArchiveEntry> Entries { get; } = entries;

        public void Dispose()
        {
            foreach (var archive in Archives) archive.Dispose();
            owner.Dispose();
        }
    }

    /// <summary>Halkanin dosyasi yerelde duruyor ya da indirilebilecek uzak kopyasi var mi (bütünlük bayragina bakmaz).</summary>
    private static bool LinkReachable(BackupRecordDto record) =>
        (!string.IsNullOrWhiteSpace(record.Path) && File.Exists(record.Path)) || HasRemoteCopy(record);

    /// <summary>Kaydin zincirini canli icerige dokunmadan cozer. Zinciri olmayan kayit kendi basina tek halkadir.</summary>
    private static BackupChainDto ResolveViewChain(BackupRecordDto record, IReadOnlyCollection<BackupRecordDto> backups)
    {
        if (string.IsNullOrWhiteSpace(record.ChainId))
            return new BackupChainDto
            {
                Links = [new BackupChainLinkDto { BackupId = record.Id, Name = record.Name }]
            };
        var chain = BackupChainPlanner.Resolve(backups, record.Id, LinkReachable);
        if (chain.Broken)
            throw new AppException("backup.chain_broken", 409, 409, $"Eksik halkalar: {string.Join(", ", chain.MissingLinks)}");
        return chain;
    }

    /// <summary>
    /// Zincirin gorunumunu acar. <paramref name="useCache"/>: indirilen uzak kopya kisa omurlu onbellekten
    /// gelir/oraya konur (yalniz kayitli parola kullanilirken; kullanicinin yazdigi parolayla cozulen kopya
    /// onbellege girmez). <paramref name="enforceRemoteLimit"/>: uzaktan inecek toplam boyut tavani asilirsa
    /// indirmeye BASLANMADAN boyut soylenir.
    /// </summary>
    private async Task<ChainView> OpenChainViewAsync(
        BackupRecordDto record,
        IReadOnlyCollection<BackupRecordDto> backups,
        string? password,
        bool useCache,
        bool enforceRemoteLimit,
        CancellationToken cancellationToken)
    {
        var chain = ResolveViewChain(record, backups);
        var links = chain.Links.Select(link => backups.FirstOrDefault(item => item.Id == link.BackupId) ?? record).ToArray();
        var missing = links.Where(link => string.IsNullOrWhiteSpace(link.Path) || !File.Exists(link.Path)).ToArray();

        if (missing.Length > 0 && enforceRemoteLimit)
        {
            var total = missing.Sum(link => Math.Max(0, link.Size));
            if (total > RemoteBrowseMaxBytes)
                throw new AppException("backup.remote_browse_too_large", 413, 413,
                    $"size_bytes={total}; limit_bytes={RemoteBrowseMaxBytes}; remote_links={missing.Length}");
        }

        var cacheable = useCache && missing.Length > 0 && string.IsNullOrWhiteSpace(password);
        var acquired = cacheable
            ? await RemoteBrowseCache.AcquireAsync(
                RemoteBrowseCache.KeyFor(record.Id, links),
                () => PrepareChainAsync(record, chain, backups, password, cancellationToken),
                cancellationToken)
            : new RemoteBrowseCache.Lease(await PrepareChainAsync(record, chain, backups, password, cancellationToken), null);

        var archives = new List<ZipArchive>();
        try
        {
            foreach (var link in chain.Links)
                archives.Add(ZipFile.OpenRead(acquired.Contents.PathFor(link.BackupId)));
            return new ChainView(archives, MergeChainEntries(archives, cancellationToken), acquired);
        }
        catch (InvalidDataException exception)
        {
            foreach (var archive in archives) archive.Dispose();
            acquired.Dispose();
            throw new AppException("backup.archive_corrupt", 400, 400, exception.Message);
        }
        catch
        {
            foreach (var archive in archives) archive.Dispose();
            acquired.Dispose();
            throw;
        }
    }

    /// <summary>
    /// Halkalari tam yedekten hedefe dogru birlestirir: bir halkanin <c>deleted.json</c> listesi o ana kadarki
    /// girdileri duser, sonra halkanin kendi girdileri ayni adi ezer. Ayni halka icindeki tekrarlar KORUNUR
    /// (secili indirme "ayni ada iki girdi" denetimini yapabilsin). YALNIZ dosya onekleri halkalar boyunca
    /// birlesir (<see cref="IsChainMergedPath"/>); dokum/posta/diger girdiler yalniz SON halkadan gelir: eski
    /// halkada olup son halkada OLMAYAN bir dokum bu yedegin icindeymis gibi gosterilmez.
    /// </summary>
    internal static IReadOnlyList<ZipArchiveEntry> MergeChainEntries(IReadOnlyList<ZipArchive> ordered, CancellationToken cancellationToken)
    {
        var current = new Dictionary<string, List<ZipArchiveEntry>>(StringComparer.OrdinalIgnoreCase);
        var lastOnly = new Dictionary<string, List<ZipArchiveEntry>>(StringComparer.OrdinalIgnoreCase);
        for (var index = 0; index < ordered.Count; index++)
        {
            var archive = ordered[index];
            var isLast = index == ordered.Count - 1;
            foreach (var deleted in ReadDeletedList(archive))
                current.Remove(NormalizeArchivePath(deleted));

            var own = new Dictionary<string, List<ZipArchiveEntry>>(StringComparer.OrdinalIgnoreCase);
            foreach (var entry in archive.Entries)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var key = NormalizeArchivePath(entry.FullName);
                if (!own.TryGetValue(key, out var list)) own[key] = list = [];
                list.Add(entry);
            }

            foreach (var (key, list) in own)
            {
                if (IsChainMergedPath(key)) current[key] = list;
                else if (isLast) lastOnly[key] = list;
            }
        }

        return current.Values.Concat(lastOnly.Values).SelectMany(list => list).ToArray();
    }

    private static string[] ReadDeletedList(ZipArchive archive)
    {
        var entry = archive.GetEntry(ArchiveDeletedEntry);
        if (entry is null) return [];
        // OLCULEMEYEN liste "silinen yok" DEGILDIR: gozatma silinmis dosyalari gosterir, secerek geri
        // yukleme onlari geri getirirdi. Sessizce atlamak yerine anlasilir hata.
        if (BackupArchiveLimits.ExceedsMetadataLimit(entry))
            throw new AppException("backup.deleted_list_unreadable", 400, 400, BackupArchiveLimits.DescribeTooLarge(entry));
        try
        {
            using var stream = entry.Open();
            return JsonSerializer.Deserialize<string[]>(stream,
                new JsonSerializerOptions { PropertyNameCaseInsensitive = true }) ?? [];
        }
        catch (Exception exception) when (exception is JsonException or InvalidDataException or IOException)
        {
            throw new AppException("backup.deleted_list_unreadable", 400, 400, exception.Message);
        }
    }

    /// <summary>
    /// Uzaktan indirilen zincir kopyalarini KISA SURELI tutar: ayni yedekte klasor klasor gezerken GB'larca
    /// dosya yeniden inmesin. Kopya <c>SecureTempFile</c> altinda (kiracıya kapali) durur; bosta
    /// <see cref="IdleTtl"/> sonra ya da en cok <see cref="MaxAge"/> sonra SILINIR. Anahtar yedek
    /// kimligidir; cagiran denetleyici her istekte kiraci sahipligini ONCE denetler, onbellek buna ek
    /// bir yetki vermez. En cok <see cref="MaxItems"/> kopya; yer yoksa kopya onbellege girmez, tek
    /// kullanimlik olur. Indirmeler tek tek yapilir (bant genisligi/disk korumasi).
    /// </summary>
    private static class RemoteBrowseCache
    {
        internal static TimeSpan IdleTtl { get; set; } = TimeSpan.FromMinutes(5);
        internal static TimeSpan MaxAge { get; set; } = TimeSpan.FromMinutes(20);
        internal const int MaxItems = 2;

        private sealed class Item(string key, ChainContents contents)
        {
            public string Key { get; } = key;
            public ChainContents Contents { get; } = contents;
            public DateTime CreatedUtc { get; } = DateTime.UtcNow;
            public DateTime LastUsedUtc { get; set; } = DateTime.UtcNow;
            public int Users { get; set; }
            public bool Evicted { get; set; }
        }

        /// <summary>Kopyanin sahipligi: onbellekteyse sayaci dusurur, degilse (tek kullanimlik) icerigi siler.</summary>
        internal sealed class Lease : IDisposable
        {
            private readonly Item? _item;
            private ChainContents? _ownedContents;
            private int _disposed;

            internal Lease(ChainContents contents, object? item)
            {
                Contents = contents;
                _item = item as Item;
                if (_item is null) _ownedContents = contents;
            }

            public ChainContents Contents { get; }

            public void Dispose()
            {
                if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
                if (_item is not null) Release(_item);
                else _ownedContents?.Dispose();
            }
        }

        private static readonly object Sync = new();
        private static readonly Dictionary<string, Item> Items = new(StringComparer.Ordinal);

        // INDIRME KAPILARI (denetim 8): eskiden sunucu geneli TEK kilit vardi; bir musterinin yavas indirmesi
        // herkesi bekletirdi. Simdi: ayni yedegin indirmesi tek (bekleyen hazir kopyayi kullanir), farkli
        // yedekler en cok MaxConcurrentDownloads kadar paralel (disk/bant genisligi), bekleme SURELI.
        private static readonly System.Collections.Concurrent.ConcurrentDictionary<string, SemaphoreSlim> KeyGates = new(StringComparer.Ordinal);
        private static SemaphoreSlim _globalGate = new(2, 2);
        private static TimeSpan _globalWait = TimeSpan.FromSeconds(30);
        private static TimeSpan _sameBackupWait = TimeSpan.FromMinutes(10);
        private static Timer? _sweeper;

        internal static void SetDownloadLimits(int concurrent, TimeSpan globalWait, TimeSpan sameBackupWait)
        {
            _globalGate = new SemaphoreSlim(concurrent, concurrent);
            _globalWait = globalWait;
            _sameBackupWait = sameBackupWait;
        }

        private static void DisposeAll(IEnumerable<ChainContents> contents)
        {
            foreach (var item in contents) item.Dispose();
        }

        internal static string KeyFor(string backupId, IEnumerable<BackupRecordDto> links) =>
            backupId + "|" + string.Join(",", links.Select(link => link.Id));

        internal static int Count { get { lock (Sync) return Items.Count; } }

        internal static async Task<Lease> AcquireAsync(string key, Func<Task<ChainContents>> download, CancellationToken cancellationToken)
        {
            var hit = TryAcquire(key);
            if (hit is not null) return hit;

            var keyGate = KeyGates.GetOrAdd(key, _ => new SemaphoreSlim(1, 1));
            if (!await keyGate.WaitAsync(_sameBackupWait, cancellationToken))
                throw new AppException("backup.remote_browse_busy", 503, 503, "same_backup_download_in_progress");
            try
            {
                hit = TryAcquire(key);
                if (hit is not null) return hit;

                var gate = _globalGate;
                if (!await gate.WaitAsync(_globalWait, cancellationToken))
                    throw new AppException("backup.remote_browse_busy", 503, 503, "too_many_remote_downloads");
                ChainContents contents;
                try { contents = await download(); }
                finally { gate.Release(); }

                List<ChainContents> toDispose;
                Lease lease;
                lock (Sync)
                {
                    toDispose = SweepLocked();
                    if (Items.Count >= MaxItems && EvictOldestIdleLocked() is { } evicted) toDispose.Add(evicted);
                    if (Items.Count >= MaxItems)
                    {
                        lease = new Lease(contents, null); // yer yok: tek kullanimlik
                    }
                    else
                    {
                        var item = new Item(key, contents) { Users = 1 };
                        Items[key] = item;
                        EnsureSweeperLocked();
                        lease = new Lease(contents, item);
                    }
                }

                // Kilidin DISINDA: dusen kayitlarin acik kopyasi diskte KALMASIN (denetim 1: liste eskiden atiliyordu).
                DisposeAll(toDispose);
                return lease;
            }
            finally { keyGate.Release(); }
        }

        private static Lease? TryAcquire(string key)
        {
            List<ChainContents> expired;
            Lease? lease = null;
            lock (Sync)
            {
                expired = SweepLocked();
                if (Items.TryGetValue(key, out var item))
                {
                    item.Users++;
                    item.LastUsedUtc = DateTime.UtcNow;
                    lease = new Lease(item.Contents, item);
                }
            }

            DisposeAll(expired);
            return lease;
        }

        /// <summary>Servis kapanirken butun kopyalar atilir; kullanimdakiler birakilinca silinir.</summary>
        internal static void Shutdown()
        {
            List<ChainContents> dispose = [];
            lock (Sync)
            {
                foreach (var item in Items.Values.ToArray())
                {
                    Items.Remove(item.Key);
                    item.Evicted = true;
                    if (item.Users <= 0) dispose.Add(item.Contents);
                }

                _sweeper?.Dispose();
                _sweeper = null;
            }

            DisposeAll(dispose);
        }

        private static void Release(Item item)
        {
            ChainContents? toDispose = null;
            lock (Sync)
            {
                item.Users--;
                item.LastUsedUtc = DateTime.UtcNow;
                if (item.Evicted && item.Users <= 0) toDispose = item.Contents;
            }
            toDispose?.Dispose();
        }

        /// <summary>Suresi dolan kopyalari siler; kullanimda olan, kullanici birakinca silinir.</summary>
        internal static void Sweep()
        {
            List<ChainContents> dispose;
            lock (Sync) dispose = SweepLocked();
            DisposeAll(dispose);
        }

        /// <summary>Bir yedegin onbellekteki kopyalarini hemen atar (yedek silindi/degisti).</summary>
        internal static void Evict(string backupId)
        {
            List<ChainContents> dispose = [];
            lock (Sync)
            {
                foreach (var item in Items.Values.Where(item => item.Key.Split('|')[0] == backupId
                    || item.Key.Split('|')[1].Split(',').Contains(backupId)).ToArray())
                {
                    Items.Remove(item.Key);
                    item.Evicted = true;
                    if (item.Users <= 0) dispose.Add(item.Contents);
                }
            }
            foreach (var contents in dispose) contents.Dispose();
        }

        private static List<ChainContents> SweepLocked()
        {
            var dispose = new List<ChainContents>();
            var now = DateTime.UtcNow;
            foreach (var item in Items.Values.ToArray())
            {
                if (now - item.LastUsedUtc <= IdleTtl && now - item.CreatedUtc <= MaxAge) continue;
                // Kullanimdaki kopya suresi dolsa da elinden alinmaz; birakilinca silinir.
                if (item.Users > 0 && now - item.CreatedUtc <= MaxAge + IdleTtl) continue;
                Items.Remove(item.Key);
                item.Evicted = true;
                if (item.Users <= 0) dispose.Add(item.Contents);
            }
            return dispose;
        }

        /// <summary>En eski bosta kaydi listeden alir; kopyasini CAGIRAN kilidin disinda siler.</summary>
        private static ChainContents? EvictOldestIdleLocked()
        {
            var oldest = Items.Values.Where(item => item.Users <= 0).OrderBy(item => item.LastUsedUtc).FirstOrDefault();
            if (oldest is null) return null;
            Items.Remove(oldest.Key);
            oldest.Evicted = true;
            return oldest.Contents;
        }

        private static void EnsureSweeperLocked()
        {
            // Birakilan kopya yeni istek GELMESE de silinsin: dakikada bir tur.
            _sweeper ??= new Timer(_ => Sweep(), null, TimeSpan.FromMinutes(1), TimeSpan.FromMinutes(1));
        }
    }
}
