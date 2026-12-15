using AdaPanel.Infrastructure.Logs;
using Xunit;

namespace AdaPanel.Infrastructure.Tests;

/// <summary>42: silinen sitenin saklanan günlük klasörü (W3SVC&lt;id&gt;.deleted-*) saklama süresi dolunca temizlenir.</summary>
public sealed class DeletedSiteLogRetentionTests : IDisposable
{
    private readonly string root = Directory.CreateTempSubdirectory("adapanel-deleted-logs-").FullName;

    public void Dispose() => Directory.Delete(root, true);

    private string Dir(string name, DateTime lastWriteUtc, params string[] files)
    {
        var path = Directory.CreateDirectory(Path.Combine(root, name)).FullName;
        foreach (var file in files)
        {
            var full = Path.Combine(path, file);
            File.WriteAllText(full, "x");
            File.SetLastWriteTimeUtc(full, lastWriteUtc);
        }
        return path;
    }

    [Fact]
    public void Only_folders_matching_the_deleted_pattern_are_found()
    {
        var old = DateTime.UtcNow.AddDays(-90);
        Dir("W3SVC5.deleted-20260101000000", old, "u_ex1.log");
        Dir("W3SVC5.deleted-20260101000000-2", old, "u_ex1.log");
        Dir("W3SVC5", old, "u_ex1.log");
        Dir("W3SVC5.deleted-notadate", old, "u_ex1.log");
        Dir("W3SVC5.deleted-20260101000000.bak", old, "u_ex1.log");
        Dir("other.deleted-20260101000000", old, "u_ex1.log");

        var found = LogRotationService.FindDeletedSiteLogDirectories(root).Select(Path.GetFileName).OrderBy(x => x).ToArray();

        Assert.Equal(["W3SVC5.deleted-20260101000000", "W3SVC5.deleted-20260101000000-2"], found);
    }

    [Fact]
    public void An_expired_folder_is_emptied_and_removed_but_a_fresh_one_is_kept()
    {
        var expired = Dir("W3SVC7.deleted-20260101000000", DateTime.UtcNow.AddDays(-90), "u_ex1.log", "u_ex2.log.zst");
        var fresh = Dir("W3SVC8.deleted-20261201000000", DateTime.UtcNow.AddDays(-2), "u_ex1.log");

        Assert.Equal(2, LogRotationService.PurgeExpiredDeletedSiteDirectory(expired, 30, DateTime.UtcNow, null));
        Assert.Equal(0, LogRotationService.PurgeExpiredDeletedSiteDirectory(fresh, 30, DateTime.UtcNow, null));

        Assert.False(Directory.Exists(expired));
        Assert.True(File.Exists(Path.Combine(fresh, "u_ex1.log")));
    }

    [Fact]
    public void Foreign_files_in_an_expired_folder_are_never_deleted()
    {
        var expired = Dir("W3SVC9.deleted-20260101000000", DateTime.UtcNow.AddDays(-90), "u_ex1.log", "notes.txt");

        LogRotationService.PurgeExpiredDeletedSiteDirectory(expired, 30, DateTime.UtcNow, null);

        Assert.True(File.Exists(Path.Combine(expired, "notes.txt")));
        Assert.True(Directory.Exists(expired));
    }

    [Fact]
    public void A_folder_that_does_not_match_the_pattern_is_refused_even_when_old()
    {
        var other = Dir("W3SVC9", DateTime.UtcNow.AddDays(-90), "u_ex1.log");

        Assert.Equal(0, LogRotationService.PurgeExpiredDeletedSiteDirectory(other, 30, DateTime.UtcNow, null));
        Assert.True(File.Exists(Path.Combine(other, "u_ex1.log")));
    }

    [Fact]
    public void A_junction_with_a_matching_name_is_not_followed_or_listed()
    {
        var target = Directory.CreateDirectory(Path.Combine(root, "customer-data")).FullName;
        File.WriteAllText(Path.Combine(target, "u_ex1.log"), "precious");
        var link = Path.Combine(root, "W3SVC4.deleted-20260101000000");
        try { Directory.CreateSymbolicLink(link, target); }
        catch (Exception exception) when (exception is UnauthorizedAccessException or IOException) { return; /* bu makinede sembolik bağ kurulamıyor */ }

        Assert.Empty(LogRotationService.FindDeletedSiteLogDirectories(root));
        Assert.Equal(0, LogRotationService.PurgeExpiredDeletedSiteDirectory(link, 30, DateTime.UtcNow, null));
        Assert.True(File.Exists(Path.Combine(target, "u_ex1.log")));
    }
}
