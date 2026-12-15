using System.Collections.Concurrent;
using System.Text;
using System.Text.RegularExpressions;
using Microsoft.Extensions.Logging;

namespace AdaPanel.Infrastructure.AppStore;

/// <summary>Ara-değiştir öncesi veritabanı yedeğinin yardımcıları: ad, sağlamlık, saklama sınırı, eşzamanlılık.</summary>
internal static class WordPressSearchReplaceBackup
{
    private const string Marker = "_aradegistir_yedek_";
    private static readonly ConcurrentDictionary<string, byte> Running = new(StringComparer.OrdinalIgnoreCase);
    private static readonly Regex Suffix = new(@"^\d{8}_\d{6}_[0-9a-f]{6}$", RegexOptions.Compiled);

    public static bool TryEnter(string siteRoot) => Running.TryAdd(Path.GetFullPath(siteRoot).TrimEnd('\\', '/'), 0);

    public static void Leave(string siteRoot) => Running.TryRemove(Path.GetFullPath(siteRoot).TrimEnd('\\', '/'), out _);

    /// <summary>Saniyede iki çalışma bile çakışmasın diye rastgele ek taşır.</summary>
    public static string NewDirectoryPath(string parent, string leaf, DateTime now)
    {
        string path;
        do
        {
            path = Path.Combine(parent, $"{leaf}{Marker}{now:yyyyMMdd_HHmmss}_{Guid.NewGuid().ToString("N")[..6]}");
        }
        while (Directory.Exists(path));
        return path;
    }

    /// <summary>
    /// Döküm boş değil, en az bir tablo içeriyor ve SON satırlarında "-- Dump completed" kapanışı var. MariaDB 11.8 başlığı
    /// (<c>/*M!999999\- enable the sandbox mode */</c>) bir yorum satırı olarak geçer, kontrolü etkilemez.
    /// </summary>
    public static bool IsDumpComplete(string path)
    {
        try
        {
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
            if (stream.Length == 0)
            {
                return false;
            }

            var head = new byte[(int)Math.Min(stream.Length, 262_144)];
            stream.ReadExactly(head);
            if (!Encoding.UTF8.GetString(head).Contains("CREATE TABLE", StringComparison.OrdinalIgnoreCase))
            {
                return false;
            }

            var tailLength = (int)Math.Min(stream.Length, 8192);
            stream.Seek(-tailLength, SeekOrigin.End);
            var tail = new byte[tailLength];
            stream.ReadExactly(tail);
            return Encoding.UTF8.GetString(tail).Split('\n')
                .Any(line => line.StartsWith("-- Dump completed", StringComparison.OrdinalIgnoreCase));
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    /// <summary>Yarım kalmış (yedek alınamayan/bozuk) KENDİ klasörümüz hemen silinir; müşteri verisi diskte artık kalmasın.</summary>
    public static void DiscardIncomplete(string backupDir, ILogger? logger)
    {
        try
        {
            var info = new DirectoryInfo(backupDir);
            if (info.Exists && !info.Attributes.HasFlag(FileAttributes.ReparsePoint))
            {
                info.Delete(recursive: true);
            }
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            logger?.LogWarning(exception, "Yarim kalan ara-degistir yedek klasoru silinemedi: {Klasor}", backupDir);
        }
    }

    /// <summary>
    /// Bu sitenin yedek klasörlerinden en yeni <paramref name="keep"/> tanesi kalır (şimdiki dahil). YALNIZ ad kalıbına tam uyan,
    /// üst klasörün doğrudan çocuğu olan, bağlantı (junction/symlink) OLMAYAN klasörler silinir.
    /// </summary>
    public static void Prune(string parent, string leaf, int keep, string current, ILogger? logger)
    {
        try
        {
            var prefix = leaf + Marker;
            var candidates = new DirectoryInfo(parent).GetDirectories(prefix + "*", SearchOption.TopDirectoryOnly)
                .Where(dir => Suffix.IsMatch(dir.Name[prefix.Length..]) && !dir.Attributes.HasFlag(FileAttributes.ReparsePoint))
                .OrderByDescending(dir => dir.Name, StringComparer.Ordinal)
                .ToList();
            // "Son N" yalnız SAĞLAM yedekleri sayar; sağlam olmayan (yarım kalmış) eski klasörler sayıya girmez ve silinir.
            var sound = candidates.Where(dir => IsDumpComplete(Path.Combine(dir.FullName, "db.sql"))).ToList();
            var unsound = candidates.Except(sound);
            foreach (var old in sound.Skip(keep).Concat(unsound).Where(dir => !string.Equals(dir.FullName.TrimEnd('\\'), current.TrimEnd('\\'), StringComparison.OrdinalIgnoreCase)))
            {
                old.Delete(recursive: true);
            }
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            logger?.LogWarning(exception, "Eski ara-degistir yedekleri temizlenemedi ({Ust}).", parent);
        }
    }
}
