using System.Reflection;
using AdaPanel.Core.Common;
using AdaPanel.Core.Dtos.Databases;
using AdaPanel.Core.Dtos.Sites;
using AdaPanel.Core.Interfaces;
using AdaPanel.Infrastructure.AppStore;
using AdaPanel.Infrastructure.Iis;
using Xunit;

namespace AdaPanel.Infrastructure.Tests;

/// <summary>45: WordPress ara-değiştir yedeksiz ve parametre kaymasına açık çalışmamalı.</summary>
public sealed class WordPressSearchReplaceTests : IDisposable
{
    private readonly string root = Path.Combine(Path.GetTempPath(), "adapanel-wpsr-" + Guid.NewGuid().ToString("N"), "site");
    private readonly List<string> calls = [];
    private bool exportFails;
    private bool truncatedDump;
    private readonly List<string> engines = [];

    public WordPressSearchReplaceTests()
    {
        Directory.CreateDirectory(root);
        WriteConfig("localhost");
    }

    private void WriteConfig(string? dbHost) =>
        File.WriteAllText(Path.Combine(root, "wp-config.php"), "<?php\ndefine( 'DB_NAME', 'wpdb' );\n" + (dbHost is null ? "" : $"define( 'DB_HOST', '{dbHost}' );\n"));

    public void Dispose() => Directory.Delete(Path.GetDirectoryName(root)!, true);

    private WordPressToolkitService Service()
    {
        var sites = DispatchProxy.Create<IIisSiteService, Proxy>();
        ((Proxy)(object)sites).Handler = (m, _) => m.Name == nameof(IIisSiteService.GetSiteAsync)
            ? Task.FromResult(new SiteDto { Name = "wp.test", PhysicalPath = root })
            : throw new NotSupportedException(m.Name);
        var db = DispatchProxy.Create<IDatabaseService, Proxy>();
        ((Proxy)(object)db).Handler = (m, args) =>
        {
            if (m.Name == nameof(IDatabaseService.GetEnginesAsync))
                return Task.FromResult<IReadOnlyCollection<DatabaseEngineStatusDto>>([new DatabaseEngineStatusDto { Engine = "mariadb", Installed = true, Port = 3306 }, new DatabaseEngineStatusDto { Engine = "mysql", Installed = true, Port = 3307 }]);
            if (m.Name != nameof(IDatabaseService.ExportDumpAsync)) throw new NotSupportedException(m.Name);
            calls.Add("export");
            if (exportFails) throw new AppException("database.dump_failed", 500, 500);
            var request = (DatabaseDumpRequest)args![0]!;
            Assert.Equal("wpdb", request.DatabaseName);
            engines.Add(request.Engine);
            // MariaDB 11.8 başlığı + tablo + kapanış satırı; "truncated" kapanışsız yarım dosya.
            File.WriteAllText(request.FilePath, "/*M!999999\\- enable the sandbox mode */\nCREATE TABLE `wp_options` (id int);\nINSERT INTO `wp_options` VALUES (1);\n"
                + (truncatedDump ? "" : "-- Dump completed on 2026-12-15 10:00:00\n"));
            return Task.FromResult(new DatabaseDumpResultDto { FilePath = request.FilePath });
        };
        var hosting = DispatchProxy.Create<ISiteHostingSettingsService, Proxy>();
        ((Proxy)(object)hosting).Handler = (m, args) =>
        {
            if (m.Name != nameof(ISiteHostingSettingsService.RunWpSearchReplaceAsync)) throw new NotSupportedException(m.Name);
            calls.Add((bool)args![3]! ? "dry" : "run");
            return Task.FromResult(new ComposerRunResultDto { ExitCode = 0, Output = "ok" });
        };
        return new WordPressToolkitService(sites, db, hosting) { SecureBackupDirectory = path => Directory.CreateDirectory(path) };
    }

    [Fact]
    public async Task Real_run_takes_the_database_backup_first()
    {
        var result = await Service().SearchReplaceAsync("wp.test", new WordPressSearchReplaceRequest { Search = "http://a", Replace = "https://b" });

        Assert.Equal(["export", "run"], calls);
        Assert.EndsWith("db.sql", result.BackupPath);
        Assert.StartsWith(Path.GetDirectoryName(root)!, result.BackupPath);
    }

    [Theory]
    [InlineData("localhost", "mariadb")]
    [InlineData("localhost:", "mariadb")]
    [InlineData("p:localhost", "mariadb")]
    [InlineData("::1", "mariadb")]
    [InlineData("[::1]:3306", "mariadb")]
    [InlineData("[::1]:3307", "mysql")]
    [InlineData("127.0.0.1:3306", "mariadb")]
    [InlineData("localhost:3307", "mysql")]
    public async Task Backup_is_taken_from_the_engine_that_serves_the_wp_config_host_and_port(string? host, string expectedEngine)
    {
        WriteConfig(host);
        await Service().SearchReplaceAsync("wp.test", new WordPressSearchReplaceRequest { Search = "a", Replace = "b" });
        Assert.Equal([expectedEngine], engines);
    }

    [Theory]
    [InlineData("db.example.com:3306")]
    [InlineData("localhost:3999")]
    [InlineData("localhost:abc")]
    [InlineData(":/tmp/mysql.sock")]
    [InlineData("")]
    [InlineData("p:db.example.com")]
    public async Task Unknown_remote_socket_or_unmapped_port_stops_before_any_backup_or_change(string host)
    {
        WriteConfig(host);
        var error = await Assert.ThrowsAsync<AppException>(() =>
            Service().SearchReplaceAsync("wp.test", new WordPressSearchReplaceRequest { Search = "a", Replace = "b" }));
        Assert.Equal("wp.db_engine_unresolved", error.MessageKey);
        Assert.Empty(calls);
    }

    [Fact]
    public async Task The_machine_name_counts_as_local()
    {
        WriteConfig(Environment.MachineName + ":3307");
        await Service().SearchReplaceAsync("wp.test", new WordPressSearchReplaceRequest { Search = "a", Replace = "b" });
        Assert.Equal(["mysql"], engines);
    }

    [Fact]
    public async Task An_unreadable_or_missing_db_host_stops_instead_of_assuming_localhost_3306()
    {
        foreach (var config in new[] { "<?php\ndefine( 'DB_NAME', 'wpdb' );\n", "<?php\ndefine( 'DB_NAME', 'wpdb' );\ndefine( 'DB_HOST', getenv('DB_HOST') );\n" })
        {
            File.WriteAllText(Path.Combine(root, "wp-config.php"), config);
            var error = await Assert.ThrowsAsync<AppException>(() =>
                Service().SearchReplaceAsync("wp.test", new WordPressSearchReplaceRequest { Search = "a", Replace = "b" }));
            Assert.Equal("wp.db_engine_unresolved", error.MessageKey);
        }

        Assert.Empty(calls);
    }

    [Fact]
    public async Task A_failed_backup_leaves_no_half_written_folder_behind()
    {
        truncatedDump = true;
        await Assert.ThrowsAsync<AppException>(() =>
            Service().SearchReplaceAsync("wp.test", new WordPressSearchReplaceRequest { Search = "a", Replace = "b" }));
        Assert.DoesNotContain(Directory.GetDirectories(Path.GetDirectoryName(root)!), dir => dir.Contains("_aradegistir_yedek_"));
    }

    [Fact]
    public async Task Truncated_dump_is_not_a_backup_and_nothing_starts()
    {
        truncatedDump = true;
        var error = await Assert.ThrowsAsync<AppException>(() =>
            Service().SearchReplaceAsync("wp.test", new WordPressSearchReplaceRequest { Search = "a", Replace = "b" }));
        Assert.Equal("wp.search_replace_backup_failed", error.MessageKey);
        Assert.Equal(["export"], calls);
    }

    [Fact]
    public async Task A_second_concurrent_run_on_the_same_site_is_rejected_and_the_lock_is_released_afterwards()
    {
        Assert.True(WordPressSearchReplaceBackup.TryEnter(root));
        var error = await Assert.ThrowsAsync<AppException>(() =>
            Service().SearchReplaceAsync("wp.test", new WordPressSearchReplaceRequest { Search = "a", Replace = "b" }));
        Assert.Equal("wp.search_replace_busy", error.MessageKey);
        Assert.Empty(calls);
        WordPressSearchReplaceBackup.Leave(root);
        await Service().SearchReplaceAsync("wp.test", new WordPressSearchReplaceRequest { Search = "a", Replace = "b" });
        Assert.Equal(["export", "run"], calls);
    }

    [Fact]
    public void Only_the_newest_three_backups_of_this_site_are_kept_and_unrelated_folders_are_untouched()
    {
        var parent = Path.GetDirectoryName(root)!;
        const string good = "CREATE TABLE t (id int);\n-- Dump completed on 2026-12-01\n";
        foreach (var stamp in new[] { "20261201_010101", "20261202_010101", "20261203_010101", "20261204_010101", "20261205_010101" })
        {
            var dir = Directory.CreateDirectory(Path.Combine(parent, $"site_aradegistir_yedek_{stamp}_abcdef")).FullName;
            File.WriteAllText(Path.Combine(dir, "db.sql"), good);
        }

        // Yarım kalmış (kapanışsız) YENİ görünen klasör sağlam sayısına girmez ve silinir.
        var broken = Directory.CreateDirectory(Path.Combine(parent, "site_aradegistir_yedek_20261206_010101_abcdef")).FullName;
        File.WriteAllText(Path.Combine(broken, "db.sql"), "CREATE TABLE t (id int);\n");
        Directory.CreateDirectory(Path.Combine(parent, "site_aradegistir_yedek_notes"));
        Directory.CreateDirectory(Path.Combine(parent, "other_aradegistir_yedek_20261201_010101_abcdef"));

        WordPressSearchReplaceBackup.Prune(parent, "site", 3, Path.Combine(parent, "site_aradegistir_yedek_20261205_010101_abcdef"), null);

        var left = Directory.GetDirectories(parent).Select(Path.GetFileName).OrderBy(x => x).ToArray();
        Assert.Equal(["other_aradegistir_yedek_20261201_010101_abcdef", "site", "site_aradegistir_yedek_20261203_010101_abcdef",
            "site_aradegistir_yedek_20261204_010101_abcdef", "site_aradegistir_yedek_20261205_010101_abcdef", "site_aradegistir_yedek_notes"], left);
    }

    [Fact]
    public void Backup_folder_names_never_collide()
    {
        var parent = Path.GetDirectoryName(root)!;
        var now = new DateTime(2026, 12, 15, 10, 0, 0);
        Assert.NotEqual(WordPressSearchReplaceBackup.NewDirectoryPath(parent, "site", now), WordPressSearchReplaceBackup.NewDirectoryPath(parent, "site", now));
    }

    [Fact]
    public async Task Backup_failure_stops_the_operation_before_it_starts()
    {
        exportFails = true;
        var error = await Assert.ThrowsAsync<AppException>(() =>
            Service().SearchReplaceAsync("wp.test", new WordPressSearchReplaceRequest { Search = "a", Replace = "b" }));

        Assert.Equal("wp.search_replace_backup_failed", error.MessageKey);
        Assert.Equal(["export"], calls);
    }

    [Fact]
    public async Task Dry_run_writes_nothing_and_takes_no_backup()
    {
        var result = await Service().SearchReplaceAsync("wp.test", new WordPressSearchReplaceRequest { Search = "a", Replace = "b", DryRun = true });

        Assert.Equal(["dry"], calls);
        Assert.True(result.DryRun);
        Assert.Equal(string.Empty, result.BackupPath);
    }

    [Theory]
    [InlineData("--path=C:\\x", "b")]
    [InlineData("a", "--require=evil.php")]
    [InlineData("", "b")]
    [InlineData("same", "same")]
    [InlineData("a\nb", "c")]
    public async Task Option_looking_empty_or_control_values_are_rejected_before_any_backup(string search, string replace)
    {
        await Assert.ThrowsAsync<AppException>(() =>
            Service().SearchReplaceAsync("wp.test", new WordPressSearchReplaceRequest { Search = search, Replace = replace }));
        Assert.Empty(calls);
    }

    [Fact]
    public void Values_with_spaces_and_shell_characters_stay_single_quoted_arguments()
    {
        var line = SiteHostingSettingsService.BuildSearchReplaceCommandLine("my site & co", "x\"y", dryRun: true);

        Assert.Equal("search-replace \"my site & co\" \"x\\\"y\" --all-tables --report-changes-only --dry-run", line);
    }

    public class Proxy : DispatchProxy
    {
        public Func<MethodInfo, object?[]?, object?> Handler = null!;
        protected override object? Invoke(MethodInfo? method, object?[]? args) => Handler(method!, args);
    }
}
