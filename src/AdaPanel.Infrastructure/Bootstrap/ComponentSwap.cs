using System.Text.Json;
using AdaPanel.Core.Common;
using AdaPanel.Infrastructure.SiteBuilder;

namespace AdaPanel.Infrastructure.Bootstrap;

/// <summary>
/// Bileşen güncellemesinde KLASÖR DEĞİŞİMİ. Yeni sürüm ayrı bir klasörde açılıp doğrulandıktan sonra
/// eski klasör yeniden adlandırılır, yenisi yerine geçer; kullanıcı verisi eski klasörden yenisine
/// taşınır. Her taşıma ÖNCE günlüğe yazılır, sonra yapılır: süreç ortada ölürse ya da bir adım düşerse
/// günlük tersine okunup eski hâl geri getirilir.
/// </summary>
/// <remarks>
/// Eski klasör ancak <see cref="Commit"/> ile (sağlık ölçümü geçtikten sonra) silinir. Geri alma
/// düşerse eski klasöre ve veriye DOKUNULMAZ; günlük kalır, sonraki açılışta <see cref="RecoverAll"/> yeniden dener.
/// </remarks>
internal sealed class ComponentSwap
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web) { WriteIndented = true };

    internal sealed class JournalState
    {
        public string ComponentId { get; set; } = string.Empty;
        public string InstallDirectory { get; set; } = string.Empty;
        public string PreviousDirectory { get; set; } = string.Empty;
        public string StagingDirectory { get; set; } = string.Empty;
        public string ServiceName { get; set; } = string.Empty;
        /// <summary>staging, stopping (servis durdurulmaya başladı), swapping, activated, committed.</summary>
        public string Phase { get; set; } = "staging";
        public List<JournalMove> Moves { get; set; } = [];
    }

    internal sealed class JournalMove
    {
        public string From { get; set; } = string.Empty;
        public string To { get; set; } = string.Empty;
    }

    internal enum RecoveryOutcome { Nothing, RolledBack, Finalized, Failed }

    internal sealed record RecoveryResult(string ComponentId, RecoveryOutcome Outcome, string Message, bool RuntimeNeedsRepair, string InstallDirectory = "");

    private readonly string journalPath;
    private readonly JournalState state;

    private ComponentSwap(string journalPath, JournalState state)
    {
        this.journalPath = journalPath;
        this.state = state;
    }

    internal string InstallDirectory => state.InstallDirectory;
    internal string StagingDirectory => state.StagingDirectory;
    internal string PreviousDirectory => state.PreviousDirectory;

    internal static string StagingPathFor(string installDirectory)
        => SiblingPath(installDirectory, "staging");

    internal static string PreviousPathFor(string installDirectory)
        => SiblingPath(installDirectory, "previous");

    private static string SiblingPath(string installDirectory, string kind)
    {
        var full = Path.TrimEndingDirectorySeparator(Path.GetFullPath(installDirectory));
        return Path.Combine(Path.GetDirectoryName(full)!, $".{Path.GetFileName(full)}-{kind}");
    }

    internal static string JournalPathFor(string journalRoot, string componentId)
        => Path.Combine(journalRoot, componentId.Trim().ToLowerInvariant() + ".json");

    /// <summary>Günlüğü açar ve boş bir hazırlık klasörü ayırır. Yarım kalmış bir günlük varsa REDDEDER.</summary>
    internal static ComponentSwap Begin(string journalRoot, string componentId, string installDirectory, string serviceName = "")
    {
        Directory.CreateDirectory(journalRoot);
        var path = JournalPathFor(journalRoot, componentId);
        if (File.Exists(path))
            throw new AppException("software.update_pending_recovery", 409, 409,
                $"Component={componentId}\r\nJournal={path}");

        var swap = new ComponentSwap(path, new JournalState
        {
            ComponentId = componentId,
            ServiceName = serviceName,
            InstallDirectory = Path.TrimEndingDirectorySeparator(Path.GetFullPath(installDirectory)),
            PreviousDirectory = PreviousPathFor(installDirectory),
            StagingDirectory = StagingPathFor(installDirectory),
            Phase = "staging"
        });

        // Önceki bir işlemden kalan artık klasörler günlüksüz geldiyse (günlük yoksa yeni sürümün
        // yarım kopyasıdır) temizlenir. ÖNCEKİ klasör ise eski sürümün tek kopyası olabilir: dokunma.
        if (Directory.Exists(swap.state.PreviousDirectory))
            throw new AppException("software.update_pending_recovery", 409, 409,
                $"Component={componentId}\r\nPreviousFolder={swap.state.PreviousDirectory}");
        if (Directory.Exists(swap.state.StagingDirectory)) Directory.Delete(swap.state.StagingDirectory, recursive: true);

        swap.Save();
        return swap;
    }

    /// <summary>Servis durdurulmaya BAŞLANIYOR: bundan sonra bir ölüm, açılışta servisin yeniden kurulmasını gerektirir.</summary>
    internal void MarkRuntimeStopping()
    {
        state.Phase = "stopping";
        Save();
    }

    /// <summary>Hazırlık aşaması bitmeden vazgeçildi: eski sürüm hiç değişmedi.</summary>
    internal void Abandon()
    {
        if (Directory.Exists(state.StagingDirectory)) Directory.Delete(state.StagingDirectory, recursive: true);
        File.Delete(journalPath);
    }

    /// <summary>
    /// Eski klasörü yeniden adlandırır, hazırlık klasörünü yerine koyar, korunacak yolları eski
    /// klasörden yenisine taşır. Her adım günlüğe yazılır.
    /// </summary>
    internal void Activate(IEnumerable<string> preservedRelativePaths)
    {
        state.Phase = "swapping";
        Save();

        var install = state.InstallDirectory;
        if (Directory.Exists(install)) MoveEntry(install, state.PreviousDirectory);
        MoveEntry(state.StagingDirectory, install);

        foreach (var relative in preservedRelativePaths.Distinct(StringComparer.OrdinalIgnoreCase))
        {
            var source = Resolve(state.PreviousDirectory, relative);
            var target = Resolve(install, relative);
            if (!Directory.Exists(source) && !File.Exists(source)) continue;
            // Paketin varsayılan kopyası silinmez, kenara alınır (kullanıcının durumu esastır).
            if (Directory.Exists(target) || File.Exists(target))
                MoveEntry(target, target + ".package-" + Guid.NewGuid().ToString("N")[..8]);
            Directory.CreateDirectory(Path.GetDirectoryName(target)!);
            MoveEntry(source, target);
        }

        state.Phase = "activated";
        Save();
    }

    /// <summary>Sağlık ölçümü geçti: günlük "tamamlandı" olur, eski klasör silinir. Silinemezse uyarı döner.</summary>
    internal string? Commit()
    {
        state.Phase = "committed";
        Save();
        return FinalizeCommitted(state, journalPath);
    }

    /// <summary>Taşımaları tersine çevirir; eski klasör ve veri yerine döner. Düşerse İSTİSNA atar, günlük kalır.</summary>
    internal void Rollback()
    {
        ReverseMoves(state, journalPath);
        if (Directory.Exists(state.StagingDirectory)) Directory.Delete(state.StagingDirectory, recursive: true);
        File.Delete(journalPath);
    }

    private void MoveEntry(string from, string to)
    {
        state.Moves.Add(new JournalMove { From = from, To = to });
        Save();
        if (Directory.Exists(from)) Directory.Move(from, to);
        else File.Move(from, to);
    }

    private void Save() => Persist(state, journalPath);

    private static void Persist(JournalState state, string journalPath)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(journalPath)!);
        var temp = journalPath + ".tmp";
        File.WriteAllText(temp, JsonSerializer.Serialize(state, JsonOptions));
        File.Move(temp, journalPath, overwrite: true);
    }

    private static string Resolve(string root, string relative)
    {
        var rootFull = Path.TrimEndingDirectorySeparator(Path.GetFullPath(root));
        var full = Path.GetFullPath(Path.Combine(rootFull, relative));
        if (!full.StartsWith(rootFull + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
            throw new AppException("software.data_preserve_failed", 500, 500,
                "Preservation path is outside the installation directory.");
        SiteBuilderPathGuard.EnsureNoReparsePointOnPath(Path.GetPathRoot(rootFull)!, full);
        return full;
    }

    /// <summary>
    /// Taşımaları tersine çevirir. Her başarılı adım günlükten DÜŞÜLÜR: yarıda kalan bir geri alma
    /// ikinci kez çalıştırıldığında yapılmış adımı tekrar denemez (yoksa "ikisi de var" çatışması çıkardı).
    /// </summary>
    private static void ReverseMoves(JournalState state, string journalPath)
    {
        // HEPSİ YA DA HİÇBİRİ: geri taşınacak her yol önce kilit için sınanır; biri kilitliyse hiçbirine dokunulmaz.
        ProbeLocks(state);
        var errors = new List<Exception>();
        foreach (var move in Enumerable.Reverse(state.Moves).ToArray())
        {
            try
            {
                var toExists = Directory.Exists(move.To) || File.Exists(move.To);
                var fromExists = Directory.Exists(move.From) || File.Exists(move.From);
                if (!toExists && !fromExists)
                    throw new IOException($"Neither '{move.From}' nor '{move.To}' exists; the entry could not be located.");
                if (toExists && fromExists)
                    throw new IOException($"Both '{move.From}' and '{move.To}' exist; refusing to overwrite either.");
                if (toExists)
                {
                    Directory.CreateDirectory(Path.GetDirectoryName(move.From)!);
                    if (Directory.Exists(move.To)) Directory.Move(move.To, move.From);
                    else File.Move(move.To, move.From);
                }

                state.Moves.Remove(move);
                Persist(state, journalPath);
            }
            catch (Exception exception)
            {
                errors.Add(exception);
                // Sıradaki (daha eski) adımlar bu adıma dayanır; sırayı bozmadan dur.
                break;
            }
        }

        if (errors.Count > 0)
            throw new AggregateException(
                $"Component folders could not be restored. The previous version and data remain at '{state.PreviousDirectory}' " +
                $"(and the journal is kept for recovery).", errors);
    }

    private static void ProbeLocks(JournalState state)
    {
        var locked = new List<string>();
        static bool InUse(string file)
        {
            try { using var stream = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.None); return false; }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException) { return true; }
        }

        foreach (var move in state.Moves)
        {
            if (File.Exists(move.To)) { if (InUse(move.To)) locked.Add(move.To); }
            else if (Directory.Exists(move.To))
            {
                foreach (var file in Directory.EnumerateFiles(move.To, "*", SearchOption.AllDirectories))
                    if (InUse(file)) { locked.Add(file); if (locked.Count >= 5) break; }
            }
            if (locked.Count >= 5) break;
        }

        if (locked.Count > 0)
            throw new IOException("Files are in use, so nothing was moved. Close what uses them and recovery is retried: " + string.Join("; ", locked));
    }

    private static string? FinalizeCommitted(JournalState state, string journalPath)
    {
        try
        {
            if (Directory.Exists(state.PreviousDirectory)) Directory.Delete(state.PreviousDirectory, recursive: true);
            if (Directory.Exists(state.StagingDirectory)) Directory.Delete(state.StagingDirectory, recursive: true);
            File.Delete(journalPath);
            return null;
        }
        catch (Exception exception)
        {
            return $"The previous version folder could not be deleted and remains at '{state.PreviousDirectory}': {exception.Message}";
        }
    }

    /// <summary>
    /// Açılışta çağrılır: yarım kalmış her değişimi toparlar (eski sürüm geri gelir) ya da başarısızsa AÇIKÇA raporlar.
    /// </summary>
    internal static IReadOnlyList<RecoveryResult> RecoverAll(string journalRoot, Action<JournalState>? stopRuntime = null)
    {
        var results = new List<RecoveryResult>();
        if (!Directory.Exists(journalRoot)) return results;

        foreach (var path in Directory.EnumerateFiles(journalRoot, "*.json"))
        {
            JournalState? state;
            try { state = JsonSerializer.Deserialize<JournalState>(File.ReadAllText(path), JsonOptions); }
            catch (Exception exception)
            {
                results.Add(new RecoveryResult(Path.GetFileNameWithoutExtension(path), RecoveryOutcome.Failed,
                    $"The component update journal '{path}' is unreadable and was left in place: {exception.Message}", true));
                continue;
            }
            if (state is null) continue;

            try
            {
                if (state.Phase == "committed")
                {
                    var warning = FinalizeCommitted(state, path);
                    results.Add(warning is null
                        ? new RecoveryResult(state.ComponentId, RecoveryOutcome.Finalized, "Update finished earlier; the old folder was removed.", false)
                        : new RecoveryResult(state.ComponentId, RecoveryOutcome.Failed, warning, false));
                    continue;
                }

                // Önce servis/görev durdurulur: çalışan süreç dosyaları kilitler ve eski servis yeni klasörden çalışıyor olabilir.
                if (state.Phase != "staging") stopRuntime?.Invoke(state);
                ReverseMoves(state, path);
                if (Directory.Exists(state.StagingDirectory)) Directory.Delete(state.StagingDirectory, recursive: true);
                File.Delete(path);
                results.Add(new RecoveryResult(state.ComponentId, RecoveryOutcome.RolledBack,
                    $"The component update was interrupted; the previous version and its data were put back at '{state.InstallDirectory}'.",
                    state.Phase != "staging", state.InstallDirectory));
            }
            catch (Exception exception)
            {
                results.Add(new RecoveryResult(state.ComponentId, RecoveryOutcome.Failed,
                    $"The component update was interrupted and could not be undone automatically. The previous version and data are " +
                    $"at '{state.PreviousDirectory}' (journal: '{path}'). Nothing was deleted. {exception.Message}", state.Phase != "staging", state.InstallDirectory));
            }
        }

        return results;
    }
}
