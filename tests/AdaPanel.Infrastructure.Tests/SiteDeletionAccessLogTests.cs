using AdaPanel.Core.Dtos.Sites;
using AdaPanel.Infrastructure.Iis;
using Xunit;

namespace AdaPanel.Infrastructure.Tests;

/// <summary>
/// 42: silinen sitenin erişim günlüğü yeni siteye (aynı IIS site numarası) geçmemeli, ama otomatik de yok edilmemeli.
/// </summary>
public sealed class SiteDeletionAccessLogTests : IDisposable
{
    private readonly string root = Path.Combine(Path.GetTempPath(), "adapanel-sitelog-" + Guid.NewGuid().ToString("N"));

    public SiteDeletionAccessLogTests() => Directory.CreateDirectory(root);

    public void Dispose() => Directory.Delete(root, true);

    [Fact]
    public void Deleted_site_log_folder_is_renamed_not_destroyed_and_the_original_path_is_free_for_a_new_site()
    {
        var dir = Path.Combine(root, "W3SVC7");
        Directory.CreateDirectory(dir);
        File.WriteAllText(Path.Combine(dir, "u_ex261201.log"), "eski trafik");
        var result = new SiteDeletionResultDto { SiteName = "eski.test" };

        SiteCascadeDeletionService.ArchiveSiteLogs(result, 7, "eski.test", dir, new DateTime(2026, 12, 15, 10, 0, 0, DateTimeKind.Utc));

        Assert.False(Directory.Exists(dir));
        var kept = Path.Combine(root, "W3SVC7.deleted-20261215100000", "u_ex261201.log");
        Assert.Equal("eski trafik", File.ReadAllText(kept));
        Assert.Empty(result.Leftovers);
        Assert.Single(result.Warnings);
    }

    [Fact]
    public void Missing_log_folder_is_not_an_error()
    {
        var result = new SiteDeletionResultDto { SiteName = "x" };
        SiteCascadeDeletionService.ArchiveSiteLogs(result, 9, "x", Path.Combine(root, "W3SVC9"), DateTime.UtcNow);
        Assert.Empty(result.Warnings);
        Assert.Empty(result.Leftovers);
    }

    [Fact]
    public void Rename_failure_is_reported_as_a_leftover_not_hidden()
    {
        var dir = Path.Combine(root, "W3SVC8");
        Directory.CreateDirectory(dir);
        using var held = new FileStream(Path.Combine(dir, "u_ex.log"), FileMode.Create, FileAccess.Write, FileShare.None);
        var result = new SiteDeletionResultDto { SiteName = "k.test" };

        SiteCascadeDeletionService.ArchiveSiteLogs(result, 8, "k.test", dir, DateTime.UtcNow);

        Assert.Contains(result.Leftovers, item => item.Name == "logs:W3SVC8");
    }
}
