using AdaPanel.Infrastructure.Database;
using Xunit;

namespace AdaPanel.Infrastructure.Tests;

public sealed class MySqlDumpScopeTests
{
    private static string[] Dbs(string sql)
    {
        var result = MySqlDumpScope.Scan(sql);
        Assert.False(result.Unknown, "scan unexpectedly gave up");
        return [.. result.Databases.OrderBy(x => x, StringComparer.OrdinalIgnoreCase)];
    }

    [Fact]
    public void MysqldumpDatabasesHeaderListsTheSourceDatabase() =>
        Assert.Equal(["src"], Dbs("/*!40101 SET NAMES utf8 */;\nCREATE DATABASE /*!32312 IF NOT EXISTS*/ `src` /*!40100 DEFAULT CHARACTER SET utf8mb4 */;\nUSE `src`;\nCREATE TABLE `t` (id INT);"));

    [Fact]
    public void UseAndQualifiedNamesAreFound() =>
        Assert.Equal(["a", "b", "c", "d", "x"], Dbs("USE a; INSERT INTO b.t VALUES (1); DROP TABLE IF EXISTS `c`.`t`; RENAME TABLE x.t TO d.t;"));

    [Fact]
    public void StringsAndPlainCommentsNeverCount() =>
        Assert.Empty(Dbs("-- USE hidden;\n# CREATE DATABASE hidden2;\n/* USE hidden3; */ INSERT INTO t VALUES ('USE trap; CREATE DATABASE trap2; x.y', \"b.c\", 'it''s USE q');"));

    [Fact]
    public void ConditionalCommentsAreExecutedSoTheyCount() =>
        Assert.Equal(["hidden"], Dbs("/*!50001 USE hidden */; /*M!100100 SELECT 1 */;"));

    [Fact]
    public void AliasColumnReferencesAreNotDatabases() =>
        Assert.Empty(Dbs("CREATE VIEW v AS SELECT t1.id, t1.name FROM t1 WHERE t1.id > 1.5;"));

    [Fact]
    public void QuotedStringEndingInBackslashIsHandled() =>
        Assert.Equal(["real"], Dbs("INSERT INTO t VALUES ('a\\\\'); USE real;"));

    [Fact]
    public void LockTablesListIsScanned() =>
        Assert.Equal(["a", "b"], Dbs("LOCK TABLES a.t1 WRITE, b.t2 WRITE;"));

    [Theory]
    [InlineData("USE a; SELECT 'unterminated;")]
    [InlineData("USE a; /* never closed")]
    [InlineData("source other.sql\n")]
    [InlineData("\\. other.sql\n")]
    [InlineData("SET @s='USE x'; PREPARE p FROM @s; EXECUTE p;")]
    [InlineData("SET SQL_MODE='NO_BACKSLASH_ESCAPES'; INSERT INTO t VALUES ('a\\');")]
    [InlineData("SET sql_mode='ANSI_QUOTES';")]
    public void UnscopableDumpsGiveUp(string sql)
    {
        var result = MySqlDumpScope.Scan(sql);
        Assert.True(result.Unknown);
        Assert.Equal([string.Empty], MySqlRestoreExecutor.ScopesFor("alarm", result));
    }

    [Fact]
    public void ScopesAlwaysIncludeTheNamedTargetAndFallBackToTheWholeEngine()
    {
        Assert.Equal(["alarm", "other"], MySqlRestoreExecutor.ScopesFor("alarm", MySqlDumpScope.Scan("USE other;")).OrderBy(x => x));
        Assert.Equal([string.Empty], MySqlRestoreExecutor.ScopesFor("", MySqlDumpScope.Scan("INSERT INTO t VALUES (1);")));
    }

    [Fact]
    public async Task LargeDumpIsStreamedAcrossBufferBoundaries()
    {
        var path = Path.GetTempFileName();
        try
        {
            await File.WriteAllTextAsync(path, string.Concat(Enumerable.Repeat("INSERT INTO t VALUES ('padding padding padding');\n", 6000)) + "/*!50001 USE far_away */;\n");
            var result = await MySqlDumpScope.ScanAsync(path, default);
            Assert.Equal(["far_away"], result.Databases);
        }
        finally { File.Delete(path); }
    }
}
