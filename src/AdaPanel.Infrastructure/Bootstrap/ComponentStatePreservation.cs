using System.Text.Json;
using AdaPanel.Core.Common;
using AdaPanel.Infrastructure.SiteBuilder;

namespace AdaPanel.Infrastructure.Bootstrap;

/// <summary>Kurulum dizini yenilenirken kullanıcı verisi ve yapılandırmasını korur.</summary>
internal sealed class ComponentStatePreservation
{
    private readonly string root;
    private readonly List<(string Saved, string Target, bool Directory)> entries = [];
    private string? journalPath;

    private sealed class JournalFile
    {
        public string Root { get; set; } = string.Empty;
        public List<JournalEntry> Entries { get; set; } = [];
    }

    private sealed class JournalEntry
    {
        public string Saved { get; set; } = string.Empty;
        public string Target { get; set; } = string.Empty;
        public bool Directory { get; set; }
    }

    /// <summary>Kenara alınan veri günlüğe yazılır: süreç ölse bile sonraki açılışta <see cref="RecoverJournals"/> yerine koyar.</summary>
    private void SaveJournal()
    {
        if (journalPath is null) return;
        if (entries.Count == 0) { if (File.Exists(journalPath)) File.Delete(journalPath); return; }
        System.IO.Directory.CreateDirectory(Path.GetDirectoryName(journalPath)!);
        var file = new JournalFile { Root = root, Entries = entries.Select(e => new JournalEntry { Saved = e.Saved, Target = e.Target, Directory = e.Directory }).ToList() };
        JournalIo.WriteAtomic(journalPath, JsonSerializer.Serialize(file));
    }

    /// <summary>Açılışta: yarım kalmış kaldırma/kurulumun kenara aldığı veriyi yerine koyar. Koyamazsa günlüğü ve veriyi BIRAKIR.</summary>
    internal static IReadOnlyList<(string Journal, string ComponentId, bool Restored, string Message)> RecoverJournals(string journalRoot, Func<string, IDisposable?>? acquire = null)
    {
        var results = new List<(string, string, bool, string)>();
        if (!System.IO.Directory.Exists(journalRoot)) return results;
        foreach (var path in System.IO.Directory.EnumerateFiles(journalRoot, "*.json"))
        {
            // Dosya adı "{bileşen}-{guid}.json": bileşen kilidi alınır (güncelleme/kaldırma ile çakışmasın).
            var name = Path.GetFileNameWithoutExtension(path);
            var id = name.Length > 33 ? name[..^33] : name;
            using var lease = acquire?.Invoke(id);
            try
            {
                var file = JsonSerializer.Deserialize<JournalFile>(File.ReadAllText(path)) ?? new JournalFile();
                var state = new ComponentStatePreservation(file.Root) { journalPath = path };
                foreach (var entry in file.Entries)
                {
                    // Taşıma hiç yapılmadıysa (kayıt niyet günlüğüdür) yapacak bir şey yok.
                    if (System.IO.Directory.Exists(entry.Saved) || File.Exists(entry.Saved))
                        state.entries.Add((entry.Saved, entry.Target, entry.Directory));
                }
                state.Restore();
                if (File.Exists(path)) File.Delete(path);
                results.Add((path, id, true, $"Data set aside by an interrupted operation was put back under '{file.Root}'."));
            }
            catch (Exception exception)
            {
                results.Add((path, id, false, "Data set aside by an interrupted operation could not be put back; it was NOT deleted. " + exception.Message));
            }
        }
        return results;
    }

    private ComponentStatePreservation(string root) => this.root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(root));

    internal static ComponentStatePreservation Capture(string root, IEnumerable<string> relativePaths, string? journalPath = null)
    {
        var state = new ComponentStatePreservation(root) { journalPath = journalPath };
        var paths = relativePaths.Select(relative => Path.GetFullPath(Path.Combine(state.root, relative))).ToArray();
        // Bütün hedefleri taşımadan önce doğrula; bir bozuk yol diğerlerini yerinden etmesin.
        foreach (var path in paths) state.Check(path);
        try
        {
            foreach (var path in paths)
            {
                var directory = Directory.Exists(path);
                if (!directory && !File.Exists(path)) continue;
                var saved = Path.Combine(Path.GetDirectoryName(state.root)!,
                    $".{Path.GetFileName(state.root)}-preserved-{Guid.NewGuid():N}");
                // Günlük TAŞIMADAN ÖNCE yazılır; süreç taşımanın ortasında ölse bile veri "günlüksüz" kalmaz.
                state.entries.Add((saved, path, directory));
                state.SaveJournal();
                try
                {
                    if (directory) Directory.Move(path, saved);
                    else File.Move(path, saved);
                }
                catch
                {
                    // Bu taşıma yapılamadı: kayıt silinir ki geri koyma olmayan bir şeyi aramasın.
                    state.entries.RemoveAll(e => e.Saved == saved);
                    state.SaveJournal();
                    throw;
                }
            }
            return state;
        }
        catch
        {
            state.Restore();
            throw;
        }
    }

    internal void Restore()
    {
        List<Exception> errors = [];
        foreach (var entry in entries.ToArray())
        {
            try
            {
                Check(entry.Target);
                SiteBuilderPathGuard.EnsureNoReparsePointOnPath(Path.GetPathRoot(entry.Saved)!, entry.Saved);
                Directory.CreateDirectory(Path.GetDirectoryName(entry.Target)!);
                // Paket aynı yolda varsayılan dosya/dizin açabilir. Kullanıcının durumu esastır;
                // paket kopyasını da silmeden kenara al. Özellikle config/ içindeki .dist dosyaları
                // eski kullanıcı ayarı yerine geçmemeli.
                if (Directory.Exists(entry.Target)) Directory.Move(entry.Target, entry.Saved + ".package");
                else if (File.Exists(entry.Target)) File.Move(entry.Target, entry.Saved + ".package");
                if (entry.Directory) Directory.Move(entry.Saved, entry.Target);
                else File.Move(entry.Saved, entry.Target);
                entries.Remove(entry);
                SaveJournal();
            }
            catch (Exception exception)
            {
                errors.Add(new IOException($"Preserved state could not be restored. Recovery path: {entry.Saved}", exception));
            }
        }
        // Sessizce devam etmek postInstall'ın boş veritabanı üretmesine neden olabilir.
        if (errors.Count > 0) throw new AggregateException("Component state restoration failed; preserved paths must not be deleted.", errors);
    }

    private void Check(string path)
    {
        if (!path.StartsWith(root.TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
            throw new AppException("software.data_preserve_failed", 500, 500, "Preservation path is outside the installation directory.");
        SiteBuilderPathGuard.EnsureNoReparsePointOnPath(Path.GetPathRoot(root)!, path);
    }
}
