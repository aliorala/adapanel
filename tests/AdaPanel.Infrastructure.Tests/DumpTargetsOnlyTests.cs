using AdaPanel.Core.Common;
using AdaPanel.Core.Enums;
using AdaPanel.Infrastructure.Database;
using Xunit;

namespace AdaPanel.Infrastructure.Tests;

/// <summary>
/// WordPress "copy data": the dump taken with --databases contains USE source, so importing it "into" the
/// target rewrote the SOURCE and left the target untouched while the panel said "copied".
/// </summary>
public sealed class DumpTargetsOnlyTests : IDisposable
{
    private readonly string dir = Directory.CreateTempSubdirectory("adapanel-dumptarget-").FullName;

    private static DatabaseConnectionProfile Profile() =>
        new(DbEngine.MariaDb, "mariadb", "MariaDB", "mariadb-11", "MariaDB", "127.0.0.1", 3306, "root", "x", true, @"C:\MariaDB");

    [Fact]
    public void DefaultExportContainsTheSwitchBackButSingleDatabaseExportDoesNot()
    {
        Assert.Contains("--databases \"src\"", DatabaseService.BuildMySqlExportArguments(Profile(), "src", "x.sql", false));
        var single = DatabaseService.BuildMySqlExportArguments(Profile(), "src", "x.sql", true);
        Assert.DoesNotContain("--databases", single);
        Assert.Contains(" \"src\" --result-file", single);
    }

    [Fact]
    public async Task DumpThatSwitchesToTheSourceIsRefusedBeforeAnythingRuns()
    {
        var path = Path.Combine(dir, "source-db.sql");
        await File.WriteAllTextAsync(path, "CREATE DATABASE /*!32312 IF NOT EXISTS*/ `wp_source`;\nUSE `wp_source`;\nCREATE TABLE t (id INT);\n");
        var error = await Assert.ThrowsAsync<AppException>(() => DatabaseService.EnsureDumpWritesOnlyToAsync(path, "wp_target", default));
        Assert.Equal("database.dump_targets_other_database", error.MessageKey);
        Assert.Contains("wp_source", error.Details);
    }

    [Fact]
    public async Task SingleDatabaseDumpAndAUseOfTheTargetItselfAreAccepted()
    {
        var plain = Path.Combine(dir, "plain.sql");
        await File.WriteAllTextAsync(plain, "DROP TABLE IF EXISTS `wp_posts`;\nCREATE TABLE `wp_posts` (id INT);\nINSERT INTO `wp_posts` VALUES (1);\n");
        await DatabaseService.EnsureDumpWritesOnlyToAsync(plain, "wp_target", default);
        var own = Path.Combine(dir, "own.sql");
        await File.WriteAllTextAsync(own, "USE `WP_TARGET`;\nCREATE TABLE t (id INT);\n");
        await DatabaseService.EnsureDumpWritesOnlyToAsync(own, "wp_target", default);
    }

    [Theory]
    [InlineData("source other.sql\n", "wp_target")]
    [InlineData("CREATE TABLE t (id INT);", "")]
    public async Task UnscopableDumpOrMissingTargetIsRefused(string sql, string target)
    {
        var path = Path.Combine(dir, "odd.sql");
        await File.WriteAllTextAsync(path, sql);
        await Assert.ThrowsAsync<AppException>(() => DatabaseService.EnsureDumpWritesOnlyToAsync(path, target, default));
    }

    public void Dispose() => Directory.Delete(dir, true);
}
