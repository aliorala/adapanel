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
            // Yeni kurulum yayımlanmış; eski dosyaları üstüne karıştırmak siteyi bozar. Silmeden bildir.
            return Report(dataRoot, entry, $"The install had finished; previous content stays in '{entry.SidelineDirectory}'.", logger, needsAdmin: false, delete: true);
        }

        var conflicts = pending.Where(name => Exists(Path.Combine(entry.Destination, name))).ToArray();
        if (conflicts.Length > 0)
        {
            return Report(dataRoot, entry,
                $"Interrupted install. Previous content could not be put back safely (same names exist in '{entry.Destination}': {string.Join(", ", conflicts.Take(5))}). Nothing was deleted; it is in '{entry.SidelineDirectory}'.",
                logger, needsAdmin: true, delete: false);
        }

        try
        {
            Directory.CreateDirectory(entry.Destination);
            foreach (var name in pending)
            {
                var from = Path.Combine(entry.SidelineDirectory, name);
                var to = Path.Combine(entry.Destination, name);
                if (Directory.Exists(from)) Directory.Move(from, to); else File.Move(from, to);
            }
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            return Report(dataRoot, entry,
                $"Interrupted install. Restore failed ({exception.Message}). Nothing was deleted; previous content is in '{entry.SidelineDirectory}'.",
                logger, needsAdmin: true, delete: false);
        }

        Delete(dataRoot, entry.Id);
        try { if (!Directory.EnumerateFileSystemEntries(entry.SidelineDirectory).Any()) Directory.Delete(entry.SidelineDirectory); }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException) { }
        logger?.LogWarning("Interrupted app install recovered: previous content of '{Destination}' was put back.", entry.Destination);
        return new Outcome(entry, true, false, "Previous content was put back.");
    }

    private static Outcome Report(string dataRoot, Entry entry, string message, ILogger? logger, bool needsAdmin, bool delete)
    {
        logger?.LogError("{Message}", message);
        if (delete) Delete(dataRoot, entry.Id);
        return new Outcome(entry, false, needsAdmin, message);
    }

    public static void MarkNotified(string dataRoot, Entry entry)
    {
        entry.AdminNotified = true;
        Save(dataRoot, entry);
    }

    private static bool Exists(string path) => File.Exists(path) || Directory.Exists(path);

    private static void Save(string dataRoot, Entry entry)
    {
        Directory.CreateDirectory(Directory_(dataRoot));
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
