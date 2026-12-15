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

    public WordPressSearchReplaceTests()
    {
        Directory.CreateDirectory(root);
        File.WriteAllText(Path.Combine(root, "wp-config.php"), "<?php\ndefine( 'DB_NAME', 'wpdb' );\n");
    }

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
                return Task.FromResult<IReadOnlyCollection<DatabaseEngineStatusDto>>([new DatabaseEngineStatusDto { Engine = "mariadb", Installed = true }]);
            if (m.Name != nameof(IDatabaseService.ExportDumpAsync)) throw new NotSupportedException(m.Name);
            calls.Add("export");
            if (exportFails) throw new AppException("database.dump_failed", 500, 500);
            var request = (DatabaseDumpRequest)args![0]!;
            Assert.Equal("wpdb", request.DatabaseName);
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
