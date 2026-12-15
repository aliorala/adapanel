using System.Text.Json;
using Microsoft.Extensions.Logging;

namespace AdaPanel.Infrastructure.AppStore;

/// <summary>
/// "Üstüne kur" taşıma kaydı. Müşteri içeriği yana alınmadan ÖNCE diske yazılır; panel taşıma ile kurulum
/// sonu arasında ölürse açılışta bu kayıttan içerik geri konur. Güvenle geri konamıyorsa (aynı adlı yeni
/// dosya varsa ya da kurulum zaten yayımlandıysa) HİÇBİR ŞEY silinmez, klasör yolları yöneticiye bildirilir.
/// </summary>
internal static class AppInstallJournal
{
    internal const string Moved = "moved";
    internal const string Published = "published";

    internal sealed class Entry
    {
        public string Id { get; set; } = string.Empty;
        public string Destination { get; set; } = string.Empty;
        public string SidelineDirectory { get; set; } = string.Empty;
        public string[] Names { get; set; } = [];
        public string State { get; set; } = Moved;
        public bool AdminNotified { get; set; }
        /// <summary>Çakışma/geri koyma hatası yüzünden bekleyen kayıt: sonraki açılışlarda KENDİLİĞİNDEN geri koymaz, yalnız uyarır.</summary>
        public bool Blocked { get; set; }
        /// <summary>Yönetici dikkati gerekiyor (AttentionService bu kayıtları listeler).</summary>
        public bool Attention { get; set; }
        public DateTime StartedUtc { get; set; } = DateTime.UtcNow;
    }

    internal sealed record Outcome(Entry Entry, bool Restored, bool NeedsAdmin, string Message);

    private static readonly JsonSerializerOptions Json = new() { WriteIndented = true };

    internal static string Directory_(string dataRoot) => Path.Combine(dataRoot, "app-install-journal");

    private static string FileOf(string dataRoot, string id) => Path.Combine(Directory_(dataRoot), id + ".json");

    public static string Begin(string dataRoot, string destination, string sidelineDirectory, IEnumerable<string> names)
    {
        var entry = new Entry
        {
            Id = Guid.NewGuid().ToString("N"),
            Destination = Path.GetFullPath(destination),
            SidelineDirectory = Path.GetFullPath(sidelineDirectory),
            Names = names.ToArray()
        };
        Save(dataRoot, entry);
        return entry.Id;
    }

    public static void MarkPublished(string dataRoot, string? id)
    {
        var entry = id is null ? null : Load(FileOf(dataRoot, id));
        if (entry is null) return;
        entry.State = Published;
        Save(dataRoot, entry);
    }

    public static void Delete(string dataRoot, string? id)
    {
        if (id is null) return;
        try { File.Delete(FileOf(dataRoot, id)); }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException) { }
    }

    /// <summary>Kurulum geri alındıktan sonra: her ad yerine döndüyse kayıt silinir, aksi halde KALIR (kurtarma/uyarı için).</summary>
    public static void DeleteIfRestored(string dataRoot, string? id)
    {
        var entry = id is null ? null : Load(FileOf(dataRoot, id));
        if (entry is null) return;
        if (entry.Names.All(name => !Exists(Path.Combine(entry.SidelineDirectory, name))))
        {
            Delete(dataRoot, id);
        }
    }

    public static IReadOnlyList<Outcome> RecoverAll(string dataRoot, ILogger? logger = null)
    {
        var results = new List<Outcome>();
        var directory = Directory_(dataRoot);
        if (!Directory.Exists(directory)) return results;
        foreach (var file in Directory.EnumerateFiles(directory, "*.json").ToArray())
        {
            var entry = Load(file);
            if (entry is null) continue;
            results.Add(Recover(dataRoot, entry, logger));
        }

        return results;
    }

    private static Outcome Recover(string dataRoot, Entry entry, ILogger? logger)
    {
        var pending = entry.Names.Where(name => Exists(Path.Combine(entry.SidelineDirectory, name))).ToArray();
        if (pending.Length == 0)
        {
            Delete(dataRoot, entry.Id); // her şey zaten yerinde
            return new Outcome(entry, true, false, "Nothing left in the sideline folder.");
        }

        if (entry.State == Published)
        {
            // Yeni kurulum yayımlandı ama bitiş işareti (kaydın silinmesi) gelmedi: PHP/veritabanı/wp-cli adımında süreç öldü.
            // Eski dosyaları üstüne karıştırmak siteyi bozar; site YARIM olabilir. Yönetici bilgilendirilene kadar kayıt durur.
            if (entry.AdminNotified)
            {
                Delete(dataRoot, entry.Id);
                return new Outcome(entry, false, false, $"Already reported; previous content stays in '{entry.SidelineDirectory}'.");
            }

            return Report(dataRoot, entry,
                $"Interrupted install: the new files were copied but the setup steps did not finish. The site may be incomplete. Previous content is in '{entry.SidelineDirectory}'.",
                logger, blocked: false);
        }

        if (entry.Blocked)
        {
            // Daha önce çakışma/geri koyma hatası bildirildi: kendiliğinden geri koymayı TEKRAR denemeyiz, yalnız uyarırız.
            return Report(dataRoot, entry,
                $"Interrupted install is still waiting for the administrator: previous content is in '{entry.SidelineDirectory}', target '{entry.Destination}'.",
                logger, blocked: true);
        }

        var conflicts = pending.Where(name => Exists(Path.Combine(entry.Destination, name))).ToArray();
        if (conflicts.Length > 0)
        {
            return Report(dataRoot, entry,
                $"Interrupted install. Previous content could not be put back safely (same names exist in '{entry.Destination}': {string.Join(", ", conflicts.Take(5))}). Nothing was deleted; it is in '{entry.SidelineDirectory}'.",
                logger, blocked: true);
        }

        // Tek bir girdinin hatası KALANLARIN geri konmasını durdurmaz; hatalı girdiler adıyla bildirilir.
        var failed = new List<string>();
        try
        {
            Directory.CreateDirectory(entry.Destination);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            return Report(dataRoot, entry,
                $"Interrupted install. Restore failed ({exception.Message}). Nothing was deleted; previous content is in '{entry.SidelineDirectory}'.",
                logger, blocked: true);
        }

        foreach (var name in pending)
        {
            var from = Path.Combine(entry.SidelineDirectory, name);
            var to = Path.Combine(entry.Destination, name);
            try
            {
                if (Directory.Exists(from)) Directory.Move(from, to); else File.Move(from, to);
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
            {
                failed.Add($"{name} ({exception.Message})");
                continue;
            }

            // Sertleşmiş yana alma klasöründen gelen miras ACE'leri hedefe göre yeniden kurulur (bağlantılara girilmez).
            foreach (var (failedPath, failure) in Support.ContentSideline.RestoreInheritance(to))
            {
                logger?.LogWarning(failure, "Restored item kept stale inherited permissions: {Path}", failedPath);
            }
        }

        if (failed.Count > 0)
        {
            return Report(dataRoot, entry,
                $"Interrupted install. {pending.Length - failed.Count} item(s) were put back; these could not be restored: {string.Join("; ", failed.Take(5))}. Nothing was deleted; they are in '{entry.SidelineDirectory}'.",
                logger, blocked: true);
        }

        Delete(dataRoot, entry.Id);
        try { if (!Directory.EnumerateFileSystemEntries(entry.SidelineDirectory).Any()) Directory.Delete(entry.SidelineDirectory); }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException) { }
        logger?.LogWarning("Interrupted app install recovered: previous content of '{Destination}' was put back.", entry.Destination);
        return new Outcome(entry, true, false, "Previous content was put back.");
    }

    /// <summary>Yönetici dikkati gereken kayıt: günlüğe yazılır, kayıt "Attention" olarak saklanır (silinmez).</summary>
    private static Outcome Report(string dataRoot, Entry entry, string message, ILogger? logger, bool blocked)
    {
        logger?.LogError("{Message}", message);
        entry.Attention = true;
        entry.Blocked |= blocked;
        Save(dataRoot, entry);
        return new Outcome(entry, false, true, message);
    }

    /// <summary>AttentionService için: yönetici dikkati bekleyen kayıtlar (yarım kalmış kurulumlar).</summary>
    public static IReadOnlyList<Entry> AttentionEntries(string dataRoot)
    {
        var directory = Directory_(dataRoot);
        if (!Directory.Exists(directory)) return [];
        return Directory.EnumerateFiles(directory, "*.json").Select(Load).Where(item => item is { Attention: true }).Select(item => item!).ToArray();
    }

    /// <summary>
    /// Yana alma/yedek klasörlerinde saklama: <paramref name="days"/> günden eski kopyalar silinir, ama her klasörün en yeni kopyası
    /// kalır ve taşıma kaydına (yönetici uyarısı bekleyen dahil) bağlı hiçbir şey silinmez.
    /// </summary>
    public static int CleanOld(string dataRoot, DateTime nowUtc, int days = 30, ILogger? logger = null)
    {
        var protectedPaths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var journalDirectory = Directory_(dataRoot);
        if (Directory.Exists(journalDirectory))
        {
            foreach (var entry in Directory.EnumerateFiles(journalDirectory, "*.json").Select(Load).Where(item => item is not null))
            {
                protectedPaths.Add(Path.GetFullPath(entry!.SidelineDirectory).TrimEnd(Path.DirectorySeparatorChar));
            }
        }

        var removed = 0;
        foreach (var name in new[] { "app-install-previous", "app-install-backups" })
        {
            var root = Path.Combine(dataRoot, name);
            if (!Directory.Exists(root)) continue;
            var items = new DirectoryInfo(root).EnumerateFileSystemInfos().OrderByDescending(item => item.LastWriteTimeUtc).ToArray();
            foreach (var item in items.Skip(1))
            {
                if (nowUtc - item.LastWriteTimeUtc < TimeSpan.FromDays(days)) continue;
                if (protectedPaths.Contains(item.FullName.TrimEnd(Path.DirectorySeparatorChar))) continue;
                try
                {
                    if (item is DirectoryInfo directory) Support.ContentSideline.DeleteTreeWithoutFollowingLinks(directory.FullName); else item.Delete();
                    removed++;
                }
                catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
                {
                    logger?.LogWarning(exception, "Old app-install copy could not be removed: {Path}", item.FullName);
                }
            }
        }

        return removed;
    }

    public static void MarkNotified(string dataRoot, Entry entry)
    {
        entry.AdminNotified = true;
        Save(dataRoot, entry);
    }

    private static bool Exists(string path) => File.Exists(path) || Directory.Exists(path);

    private static void Save(string dataRoot, Entry entry)
    {
        // Kayıt klasörü içine yazmadan ÖNCE kapalı ACL ile yaratılır (yollar ve adlar kiracıya açılmasın).
        Bootstrap.DataRootHardeningService.EnsureSecureDirectoryIfMissing(Directory_(dataRoot));
        var path = FileOf(dataRoot, entry.Id);
        var temp = path + ".tmp";
        File.WriteAllText(temp, JsonSerializer.Serialize(entry, Json));
        File.Move(temp, path, overwrite: true);
    }

    private static Entry? Load(string path)
    {
        try { return JsonSerializer.Deserialize<Entry>(File.ReadAllText(path)); }
        catch (Exception exception) when (exception is IOException or JsonException or UnauthorizedAccessException) { return null; }
    }
}
