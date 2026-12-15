using AdaPanel.Infrastructure.Database;
using Xunit;

namespace AdaPanel.Infrastructure.Tests;

/// <summary>mysqldump/mariadb-dump 11.x output shape (no MariaDB binary is available on the build machine, so it is written out by hand).</summary>
public sealed class MySqlDumpScopeRealDumpTests : IDisposable
{
    private readonly string dir = Directory.CreateTempSubdirectory("dumpscope").FullName;

    private const string RealDump =
        "/*M!999999\\- enable the sandbox mode */\n" +
        "-- MariaDB dump 10.19  Distrib 11.8.2-MariaDB, for Win64 (AMD64)\n" +
        "/*!40101 SET @OLD_CHARACTER_SET_CLIENT=@@CHARACTER_SET_CLIENT */;\n" +
        "/*!40101 SET NAMES utf8mb4 */;\n" +
        "/*M!100616 SET @OLD_NOTE_VERBOSITY=@@NOTE_VERBOSITY, NOTE_VERBOSITY=0 */;\n" +
        "DROP TABLE IF EXISTS `wp_posts`;\n" +
        "CREATE TABLE `wp_posts` (`id` int(11) NOT NULL, `body` text DEFAULT NULL COMMENT 'ANSI note', PRIMARY KEY (`id`)) ENGINE=InnoDB;\n" +
        "LOCK TABLES `wp_posts` WRITE;\n" +
        "/*!40000 ALTER TABLE `wp_posts` DISABLE KEYS */;\n" +
        "INSERT INTO `wp_posts` VALUES (1,'ANSI_QUOTES and NO_BACKSLASH_ESCAPES in data'),(2,0x41424344);\n" +
        "INSERT wp_posts VALUES (3,'x');\n" +
        "/*!40000 ALTER TABLE `wp_posts` ENABLE KEYS */;\n" +
        "UNLOCK TABLES;\n" +
        "DELIMITER ;;\n" +
        "/*!50003 CREATE*/ /*!50017 DEFINER=`u`@`%`*/ /*!50003 TRIGGER `trg` BEFORE INSERT ON `wp_posts` FOR EACH ROW BEGIN SET NEW.body = 'x'; END */;;\n" +
        "/*!50003 CREATE*/ /*!50020 DEFINER=`u`@`%`*/ /*!50003 PROCEDURE `p`(IN a INT) BEGIN SELECT a; END */;;\n" +
        "DELIMITER ;\n" +
        "/*!50001 CREATE VIEW `v` AS select `wp_posts`.`id` AS `id` from `wp_posts` */;\n" +
        "/*M!100616 SET NOTE_VERBOSITY=@OLD_NOTE_VERBOSITY */;\n" +
        "-- Dump completed on 2026-12-15\n";

    [Fact]
    public void RealMariaDb118DumpIsScopedNotUnknown()
    {
        var result = MySqlDumpScope.Scan(RealDump);
        Assert.False(result.Unknown);
        Assert.Empty(result.Databases);
        Assert.Equal(["wp_target"], MySqlRestoreExecutor.ScopesFor("wp_target", result));
    }

    [Fact]
    public async Task RealDumpIsAcceptedByRequireTargetOnly()
    {
        var path = Path.Combine(dir, "real.sql");
        await File.WriteAllTextAsync(path, RealDump);
        await DatabaseService.EnsureDumpWritesOnlyToAsync(path, "wp_target", default);
    }

    [Theory]
    [InlineData("/*M!999999\\- enable the sandbox mode */\n\\. other.sql\n")]
    [InlineData("/*!999999\\- something else */\nUSE a;")]
    [InlineData("/*M!999999\\- enable the sandbox mode BROKEN */\nUSE a;")]
    [InlineData("USE a;\n\\u b\n")]
    [InlineData("DELIMITER ;;\nsource other.sql;;\n")]
    public void AnyOtherBackslashOrSourceAfterDelimiterStaysUnknown(string sql) =>
        Assert.True(MySqlDumpScope.Scan(sql).Unknown);

    [Fact]
    public void SandboxHeaderOnlyCountsAsAHeaderNotAsASkippedClientCommand() =>
        Assert.Equal(["other"], MySqlDumpScope.Scan("/*!999999\\- enable the sandbox mode */\nUSE other;").Databases);

    [Theory]
    [InlineData("CREATE TRIGGER t1 AFTER INSERT ON w.x FOR EACH ROW UPDATE y SET c=1 WHERE y.id=NEW.id;")]
    [InlineData("SELECT * FROM a JOIN b ON a.id=b.id;")]
    [InlineData("SELECT * FROM a JOIN b ON a.id = b.id AND a.k = 1;")]
    public void JoinConditionAliasIsNotADatabase(string sql)
    {
        var result = MySqlDumpScope.Scan(sql);
        Assert.False(result.Unknown);
        Assert.DoesNotContain("a", result.Databases, StringComparer.OrdinalIgnoreCase);
    }

    [Theory]
    [InlineData("CREATE INDEX i ON other.t (c);")]
    [InlineData("GRANT ALL ON other.* TO u;")]
    [InlineData("CREATE TRIGGER g BEFORE INSERT ON other.t FOR EACH ROW SET NEW.a=1;")]
    public void OnQualifiedObjectIsStillADatabase(string sql) =>
        Assert.Contains("other", MySqlDumpScope.Scan(sql).Databases);

    [Theory]
    [InlineData("INSERT other.t VALUES (1);")]
    [InlineData("REPLACE other.t VALUES (1);")]
    public void InsertAndReplaceWithoutIntoAreCaught(string sql) =>
        Assert.Contains("other", MySqlDumpScope.Scan(sql).Databases);

    [Fact]
    public void AnsiWordsInDataAreNotUnknownButInSqlModeAre()
    {
        Assert.False(MySqlDumpScope.Scan("INSERT INTO t VALUES ('ANSI', 'ANSI_QUOTES');").Unknown);
        Assert.True(MySqlDumpScope.Scan("SET sql_mode='ANSI';").Unknown);
        Assert.True(MySqlDumpScope.Scan("/*!40101 SET SQL_MODE='NO_BACKSLASH_ESCAPES' */;").Unknown);
    }

    [Fact]
    public void HugeUnquotedHexBlobIsNotBufferedWhole()
    {
        var sql = "INSERT INTO t VALUES (0x" + new string('A', 5_000_000) + "); USE real;";
        var before = GC.GetAllocatedBytesForCurrentThread();
        var result = MySqlDumpScope.Scan(sql);
        var allocated = GC.GetAllocatedBytesForCurrentThread() - before;
        Assert.Equal(["real"], result.Databases);
        Assert.True(allocated < 4_000_000, "allocated " + allocated);
    }

    public void Dispose() => Directory.Delete(dir, true);
}
