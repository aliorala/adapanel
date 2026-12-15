using System.Text;
using AdaPanel.Core.Common;
using AdaPanel.Infrastructure.Database;
using AdaPanel.Infrastructure.Options;
using AdaPanel.Infrastructure.Support;
using Xunit;

namespace AdaPanel.Infrastructure.Tests;

// No database server is involved. The fake CLI captures the exact stdin file and supplies real
// mysql-style diagnostics; persistent recovery state is read back through a new journal instance.
public sealed class MySqlRestoreExecutionTests : IDisposable
{
    private readonly string root = Path.Combine(Path.GetTempPath(), "adapanel-sql-execution-" + Guid.NewGuid().ToString("N"));
    private readonly JsonFileStore store;
    private const string Sql = "CREATE TABLE t (id INT);\nINSERT INTO t VALUES (1);\n" +
        "/*!50001 CREATE ALGORITHM=UNDEFINED */\n/*!50013 DEFINER=`rsmc_alarmm`@`%` SQL SECURITY DEFINER */\n" +
        "/*!50001 VIEW `v_incidents_full` AS SELECT id FROM t */;\n";

    public MySqlRestoreExecutionTests()
    {
        Directory.CreateDirectory(root);
        store = new JsonFileStore(Microsoft.Extensions.Options.Options.Create(new PanelRuntimeOptions { DataRoot = root }));
    }

    [Fact]
    public async Task SqlFileOpenForWritingIsRefusedAndNothingRuns()
    {
        var source = Path.Combine(root, "busy.sql");
        await File.WriteAllTextAsync(source, Sql);
        await using var writer = new FileStream(source, FileMode.Open, FileAccess.ReadWrite, FileShare.ReadWrite);
        var calls = 0;
        var error = await Assert.ThrowsAsync<AppException>(() => MySqlRestoreExecutor.ExecuteAsync(
            new(store), "mariadb", "busy", source, false, (_, _) => { calls++; return Task.FromResult(new CommandResult()); }, default));
        Assert.Equal("database.restore_not_started", error.MessageKey);
        Assert.Equal(0, calls);
        await new MySqlRestoreJournal(store).EnsureCanStartAsync("mariadb", "busy", default);
    }

    [Fact]
    public async Task SqlFileCannotBeWrittenWhileTheImportRuns()
    {
        var source = Path.Combine(root, "guarded.sql");
        await File.WriteAllTextAsync(source, Sql);
        Exception? writeError = null;
        await MySqlRestoreExecutor.ExecuteAsync(new(store), "mariadb", "guarded", source, false, (_, _) =>
        {
            writeError = Record.Exception(() => { using var w = new FileStream(source, FileMode.Open, FileAccess.Write, FileShare.ReadWrite); });
            return Task.FromResult(new CommandResult());
        }, default);
        Assert.IsType<IOException>(writeError);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task SuccessfulImportUsesChosenOwnershipWithoutChangingSourceAndCleansTemporaryCopy(bool adapt)
    {
        var source = Path.Combine(root, "backup.sql");
        await File.WriteAllTextAsync(source, Sql, new UTF8Encoding(true));
        var bytes = await File.ReadAllBytesAsync(source);
        string? supplied = null;
        await MySqlRestoreExecutor.ExecuteAsync(new(store), "mariadb", "alarm", source, adapt, async (path, _) =>
        {
            supplied = path;
            Assert.Equal(adapt ? Sql.Replace("`rsmc_alarmm`@`%`", "CURRENT_USER", StringComparison.Ordinal) : Sql,
                await File.ReadAllTextAsync(path));
            return new CommandResult { ExitCode = 0 };
        }, default);
        Assert.Equal(bytes, await File.ReadAllBytesAsync(source));
        Assert.Equal(!adapt, supplied == source);
        if (adapt) Assert.False(File.Exists(supplied));
        await new MySqlRestoreJournal(store).EnsureCanStartAsync("mariadb", "alarm", default);
    }

    [Fact]
    public async Task PartialImportReportsActualErrorAndFailedViewThenBlocksReplayAcrossNewInstances()
    {
        var source = Path.Combine(root, "backup.sql");
        await File.WriteAllTextAsync(source, Sql);
        string? converted = null;
        var failure = await Assert.ThrowsAsync<AppException>(() => MySqlRestoreExecutor.ExecuteAsync(
            new(store), "mariadb", "alarm", source, true, (path, _) =>
            {
                converted = path;
                return Task.FromResult(new CommandResult { ExitCode = 1, StandardError =
                    "ERROR 1227 (42000) at line 3: Access denied; you need (at least one of) the SET USER privilege(s) for this operation" });
            }, default));
        Assert.Equal("database.restore_failed", failure.MessageKey);
        Assert.Contains("1227", failure.Details);
        Assert.Contains("SET USER", failure.Details);
        Assert.Contains("CREATE VIEW `v_incidents_full`", failure.Details);
        Assert.Contains("may already be committed", failure.Details);
        Assert.False(File.Exists(converted));
        Assert.Equal(Sql, await File.ReadAllTextAsync(source));

        var calls = 0;
        var replay = await Assert.ThrowsAsync<AppException>(() => MySqlRestoreExecutor.ExecuteAsync(
            new(store), "mariadb", "alarm", source, false, (_, _) =>
            { calls++; return Task.FromResult(new CommandResult()); }, default));
        Assert.Equal("database.restore_partial_retry_blocked", replay.MessageKey);
        Assert.Equal(0, calls);
        // A different target is available; no automatic clearing or destructive cleanup is done.
        await new MySqlRestoreJournal(store).EnsureCanStartAsync("mariadb", "new_alarm", default);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ProcessExceptionOrCancellationRetainsUncertainIntent(bool cancel)
    {
        var source = Path.Combine(root, "backup.sql");
        await File.WriteAllTextAsync(source, Sql);
        var error = await Record.ExceptionAsync(() => MySqlRestoreExecutor.ExecuteAsync(new(store), "mysql", "alarm",
            source, false, (_, _) => cancel ? throw new OperationCanceledException() : throw new IOException("pipe closed"), default));
        if (cancel) Assert.IsType<OperationCanceledException>(error);
        else Assert.Contains("pipe closed", Assert.IsType<AppException>(error).Details);
        await Assert.ThrowsAsync<AppException>(() => new MySqlRestoreJournal(store).EnsureCanStartAsync("mysql", "alarm", default));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task FailureAfterSuccessfulSqlDoesNotReleaseReplayGuard(bool cancelled)
    {
        var source = Path.Combine(root, "backup.sql");
        await File.WriteAllTextAsync(source, Sql);
        var error = await Record.ExceptionAsync(() => MySqlRestoreExecutor.ExecuteAsync(new(store), "mysql", "alarm",
            source, false, (_, _) => Task.FromResult(new CommandResult()), default,
            afterImport: _ => cancelled ? throw new OperationCanceledException() : throw new AppException("database.user_create_cleanup_incomplete")));
        Assert.NotNull(error);
        if (cancelled) Assert.IsType<OperationCanceledException>(error);
        else Assert.Equal("database.user_create_cleanup_incomplete", Assert.IsType<AppException>(error).MessageKey);
        await Assert.ThrowsAsync<AppException>(() => new MySqlRestoreJournal(store).EnsureCanStartAsync("mysql", "alarm", default));
    }

    [Fact]
    public async Task FailedConversionExecutesNothingAndLeavesNoPartialImportIntent()
    {
        var source = Path.Combine(root, "unsupported.sql");
        await File.WriteAllTextAsync(source, "SET sql_mode='NO_BACKSLASH_ESCAPES'; CREATE DEFINER=x@y VIEW v AS SELECT 1;");
        var calls = 0;
        var error = await Assert.ThrowsAsync<AppException>(() => MySqlRestoreExecutor.ExecuteAsync(new(store), "mysql", "alarm",
            source, true, (_, _) => { calls++; return Task.FromResult(new CommandResult()); }, default));
        Assert.Equal("database.definer_conversion_failed", error.MessageKey);
        Assert.Contains("No SQL was executed", error.Details);
        Assert.Equal(0, calls);
        await new MySqlRestoreJournal(store).EnsureCanStartAsync("mysql", "alarm", default);
    }

    [Fact]
    public async Task UnsupportedTargetSessionModeFailsBeforeAnyImportOrJournalIntent()
    {
        var source = Path.Combine(root, "backup.sql");
        await File.WriteAllTextAsync(source, Sql);
        var calls = 0;
        var error = await Assert.ThrowsAsync<AppException>(() => MySqlRestoreExecutor.ExecuteAsync(new(store), "mysql", "alarm",
            source, true, (_, _) => { calls++; return Task.FromResult(new CommandResult()); }, default,
            readInitialSqlMode: _ => Task.FromResult("STRICT_TRANS_TABLES,ANSI_QUOTES")));
        Assert.Equal("database.definer_conversion_failed", error.MessageKey);
        Assert.Equal(0, calls);
        Assert.Equal(Sql, await File.ReadAllTextAsync(source));
        await new MySqlRestoreJournal(store).EnsureCanStartAsync("mysql", "alarm", default);
    }

    [Fact]
    public async Task PreserveOwnersDoesNotNeedSessionInspectionOrConversion()
    {
        var source = Path.Combine(root, "backup.sql");
        await File.WriteAllTextAsync(source, Sql);
        await MySqlRestoreExecutor.ExecuteAsync(new(store), "mysql", "alarm", source, false,
            (path, _) => { Assert.Equal(source, path); return Task.FromResult(new CommandResult()); }, default,
            readInitialSqlMode: _ => throw new InvalidOperationException("Must not inspect modes in preserve mode."));
    }

    [Fact]
    public async Task PendingWholeEngineAndNamedAttemptsCannotBypassEachOther()
    {
        var journal = new MySqlRestoreJournal(store);
        var id = await journal.BeginAsync("mysql", "Alarm", default);
        await Assert.ThrowsAsync<AppException>(() => journal.BeginAsync("MYSQL", "alarm", default));
        await Assert.ThrowsAsync<AppException>(() => journal.BeginAsync("mysql", "", default));
        await journal.CompleteAsync(id, default);
        await journal.BeginAsync("mysql", "", default);
        await Assert.ThrowsAsync<AppException>(() => journal.BeginAsync("mysql", "other", default));
    }

    [Fact]
    public async Task PartialImportLocksOnlyItsOwnDatabaseNotTheWholeEngine()
    {
        var source = Path.Combine(root, "partial.sql");
        await File.WriteAllTextAsync(source, "INSERT INTO t VALUES (1); SELECT broken;");
        await Assert.ThrowsAsync<AppException>(() => MySqlRestoreExecutor.ExecuteAsync(new(store), "mysql", "alarm", source,
            false, (_, _) => Task.FromResult(new CommandResult { ExitCode = 1, StandardError = "ERROR 1064 (42000) at line 1: syntax" }), default));
        var calls = 0;
        // Another database of the same engine keeps working.
        await MySqlRestoreExecutor.ExecuteAsync(new(store), "mysql", "different", source,
            false, (_, _) => { calls++; return Task.FromResult(new CommandResult()); }, default);
        Assert.Equal(1, calls);
        // The partially written database stays locked, and an import with no named database (unknown scope) too.
        await Assert.ThrowsAsync<AppException>(() => MySqlRestoreExecutor.ExecuteAsync(new(store), "mysql", "alarm", source,
            false, (_, _) => { calls++; return Task.FromResult(new CommandResult()); }, default));
        await Assert.ThrowsAsync<AppException>(() => MySqlRestoreExecutor.ExecuteAsync(new(store), "mysql", "", source,
            false, (_, _) => { calls++; return Task.FromResult(new CommandResult()); }, default));
        Assert.Equal(1, calls);
        // Another engine is never affected.
        await new MySqlRestoreJournal(store).EnsureCanStartAsync("mariadb", "alarm", default);
    }

    [Fact]
    public async Task ArbitraryDumpCannotBypassPartialGuardByChangingInitialTargetDatabase()
    {
        var source = Path.Combine(root, "switches-database.sql");
        await File.WriteAllTextAsync(source, "USE alarm; INSERT INTO t VALUES (1); SELECT broken;");
        // The named target is "other", but the dump writes to "alarm": that is the database left half written.
        await Assert.ThrowsAsync<AppException>(() => MySqlRestoreExecutor.ExecuteAsync(new(store), "mysql", "other", source,
            false, (_, _) => Task.FromResult(new CommandResult { ExitCode = 1, StandardError = "ERROR 1064 at line 1" }), default));
        var held = (await new MySqlRestoreJournal(store).ListAsync(default)).Select(x => x.DatabaseName).OrderBy(x => x).ToArray();
        Assert.Equal(["alarm", "other"], held);
        var calls = 0;
        // A later import that names a different database but still switches to "alarm" stays blocked.
        await Assert.ThrowsAsync<AppException>(() => MySqlRestoreExecutor.ExecuteAsync(new(store), "mysql", "different", source,
            true, (_, _) => { calls++; return Task.FromResult(new CommandResult()); }, default));
        Assert.Equal(0, calls);
    }

    [Fact]
    public async Task UnscopableDumpLocksTheWholeEngineAndIsBlockedByAnyEarlierLock()
    {
        var source = Path.Combine(root, "client-command.sql");
        await File.WriteAllTextAsync(source, "source other.sql\n");
        await Assert.ThrowsAsync<AppException>(() => MySqlRestoreExecutor.ExecuteAsync(new(store), "mysql", "alarm", source,
            false, (_, _) => Task.FromResult(new CommandResult { ExitCode = 1, StandardError = "ERROR 1064 at line 1" }), default));
        var held = Assert.Single(await new MySqlRestoreJournal(store).ListAsync(default));
        Assert.Equal(string.Empty, held.DatabaseName);
        await Assert.ThrowsAsync<AppException>(() => new MySqlRestoreJournal(store).EnsureCanStartAsync("mysql", "anything", default));
    }

    [Fact]
    public void ImportCommandLineAlwaysRequestsLineNumbersWhateverMyIniSays()
    {
        var profile = new DatabaseConnectionProfile(AdaPanel.Core.Enums.DbEngine.MariaDb, "mariadb", "MariaDB", "mariadb-11", "MariaDB", "127.0.0.1", 3306, "root", "gizli", true, @"C:\MariaDB");
        Assert.Contains("--line-numbers", DatabaseService.BuildMySqlImportArguments(profile, " \"db\""));
        Assert.Contains("--line-numbers", DatabaseService.BuildTransferImportArguments("127.0.0.1", 3306, "root", "db", ""));
    }

    [Theory]
    [InlineData("ERROR 1045 (28000): Access denied for user 'root'@'localhost' (using password: YES)")]
    [InlineData("mysql: [Warning] Using a password on the command line interface can be insecure.\r\nERROR 2003 (HY000): Can't connect to MySQL server on '127.0.0.1:3306' (10061)")]
    [InlineData("ERROR 1049 (42000): Unknown database 'alarm'")]
    public async Task LoginOrConnectionFailureLeavesNoLockAndSaysNoSqlRan(string stderr)
    {
        var source = Path.Combine(root, "backup.sql");
        await File.WriteAllTextAsync(source, Sql);
        var error = await Assert.ThrowsAsync<AppException>(() => MySqlRestoreExecutor.ExecuteAsync(new(store), "mysql", "alarm", source,
            false, (_, _) => Task.FromResult(new CommandResult { ExitCode = 1, StandardError = stderr }), default));
        Assert.Equal("database.restore_not_started", error.MessageKey);
        Assert.Contains("No SQL was executed", error.Details);
        Assert.Empty(await new MySqlRestoreJournal(store).ListAsync(default));
        var calls = 0;
        await MySqlRestoreExecutor.ExecuteAsync(new(store), "mysql", "alarm", source,
            false, (_, _) => { calls++; return Task.FromResult(new CommandResult()); }, default);
        Assert.Equal(1, calls);
    }

    [Fact]
    public async Task ClientThatCouldNotBeStartedLeavesNoLock()
    {
        var source = Path.Combine(root, "backup.sql");
        await File.WriteAllTextAsync(source, Sql);
        var error = await Assert.ThrowsAsync<AppException>(() => MySqlRestoreExecutor.ExecuteAsync(new(store), "mysql", "alarm", source,
            false, (_, _) => throw new System.ComponentModel.Win32Exception("not found"), default));
        Assert.Equal("database.restore_not_started", error.MessageKey);
        Assert.Empty(await new MySqlRestoreJournal(store).ListAsync(default));
    }

    [Fact]
    public async Task CancelledBeforeStartLeavesNoLock()
    {
        var source = Path.Combine(root, "backup.sql");
        await File.WriteAllTextAsync(source, Sql);
        using var cancelled = new CancellationTokenSource(); cancelled.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => MySqlRestoreExecutor.ExecuteAsync(new(store), "mysql", "alarm", source,
            false, (_, _) => Task.FromResult(new CommandResult()), cancelled.Token));
        Assert.Empty(await new MySqlRestoreJournal(store).ListAsync(default));
    }

    [Theory]
    [InlineData("ERROR 1049 (42000) at line 2: Unknown database 'other'")]
    [InlineData("ERROR 1045 (28000) at line 9: Access denied for a statement")]
    [InlineData("ERROR 2013 (HY000): Lost connection to MySQL server during query")]
    [InlineData("")]
    public async Task FailureAfterSqlMayHaveStartedKeepsLockWithReasonAndNoDataValues(string stderr)
    {
        var source = Path.Combine(root, "backup.sql");
        await File.WriteAllTextAsync(source, Sql);
        await Assert.ThrowsAsync<AppException>(() => MySqlRestoreExecutor.ExecuteAsync(new(store), "mysql", "alarm", source,
            false, (_, _) => Task.FromResult(new CommandResult { ExitCode = 1, StandardError = stderr + " secret-value-42" }), default));
        var held = Assert.Single(await new MySqlRestoreJournal(store).ListAsync(default));
        Assert.Equal("alarm", held.DatabaseName);
        Assert.Equal(MySqlRestoreJournal.ReasonSqlFailed, held.Reason);
        Assert.NotNull(held.FailedAtUtc);
        Assert.DoesNotContain("secret-value-42", held.Detail);
    }

    [Fact]
    public async Task CancellationAndPostImportFailureRecordTheirReason()
    {
        var source = Path.Combine(root, "backup.sql");
        await File.WriteAllTextAsync(source, Sql);
        await Assert.ThrowsAsync<OperationCanceledException>(() => MySqlRestoreExecutor.ExecuteAsync(new(store), "mysql", "a", source,
            false, (_, _) => throw new OperationCanceledException(), default));
        await Assert.ThrowsAsync<AppException>(() => MySqlRestoreExecutor.ExecuteAsync(new(store), "mysql", "b", source,
            false, (_, _) => Task.FromResult(new CommandResult()), default,
            afterImport: _ => throw new AppException("database.user_create_cleanup_incomplete")));
        var list = await new MySqlRestoreJournal(store).ListAsync(default);
        Assert.Equal(MySqlRestoreJournal.ReasonCancelled, list.Single(x => x.DatabaseName == "a").Reason);
        Assert.Equal(MySqlRestoreJournal.ReasonPostImportFailed, list.Single(x => x.DatabaseName == "b").Reason);
    }

    [Fact]
    public async Task OldFormatFileIsReadableKeepsLockingAndPreservesUnknownProperties()
    {
        var path = store.ResolvePath(MySqlRestoreJournal.StatePath);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        await File.WriteAllTextAsync(path, """
            [ { "id": "abc", "engine": "mariadb", "databaseName": "old_db", "startedAtUtc": "2026-10-01T10:00:00Z", "futureField": { "x": 1 } },
              { "engine": "mariadb", "databaseName": null, "startedAtUtc": "2026-09-01T10:00:00Z" } ]
            """);
        var journal = new MySqlRestoreJournal(store);
        var list = await journal.ListAsync(default);
        Assert.Equal(2, list.Count);
        Assert.Equal("", list[0].Reason);
        Assert.StartsWith("legacy-", list[1].Key);
        // The second record has no database: it still blocks the whole engine, as it always did.
        await Assert.ThrowsAsync<AppException>(() => journal.EnsureCanStartAsync("mariadb", "anything", default));
        await journal.EnsureCanStartAsync("mysql", "anything", default);
        // Rewriting the file (another lock released) must not drop the unknown property.
        await journal.ReleaseAsync(list[1].Key, default);
        Assert.Contains("futureField", await File.ReadAllTextAsync(path));
        var remaining = Assert.Single(await journal.ListAsync(default));
        Assert.Equal("old_db", remaining.DatabaseName);
    }

    [Theory]
    [InlineData("{\"attempts\": []}")]
    [InlineData("[\"just a string\"]")]
    [InlineData("not json at all")]
    public async Task UnrecognizedContentIsNeverSilentlyDeletedAndBlocksStarting(string content)
    {
        var path = store.ResolvePath(MySqlRestoreJournal.StatePath);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        await File.WriteAllTextAsync(path, content);
        var journal = new MySqlRestoreJournal(store);
        await Assert.ThrowsAsync<System.Text.Json.JsonException>(() => journal.BeginAsync("mysql", "alarm", default));
        await Assert.ThrowsAsync<System.Text.Json.JsonException>(() => journal.ReleaseAsync("x", default));
        await Assert.ThrowsAsync<System.Text.Json.JsonException>(() => journal.CompleteAsync("x", default));
        Assert.Equal(content, await File.ReadAllTextAsync(path));
        var view = await new DatabaseRestoreLockService(store).GetAsync();
        Assert.True(view.Unreadable);
        Assert.Equal(content, await File.ReadAllTextAsync(path));
    }

    [Fact]
    public async Task ReleaseNeedsConfirmationRemovesOnlyThatLockAndReportsWhatWasRemoved()
    {
        var journal = new MySqlRestoreJournal(store);
        var a = await journal.BeginAsync("mysql", "a", default);
        await journal.BeginAsync("mysql", "b", default);
        var service = new DatabaseRestoreLockService(store);
        var unconfirmed = await Assert.ThrowsAsync<AppException>(() => service.ReleaseAsync(new() { Id = a, Confirmed = false }));
        Assert.Equal("database.restore_lock_not_confirmed", unconfirmed.MessageKey);
        var missing = await Assert.ThrowsAsync<AppException>(() => service.ReleaseAsync(new() { Id = "nope", Confirmed = true }));
        Assert.Equal(404, missing.HttpStatusCode);
        var released = await service.ReleaseAsync(new() { Id = a, Confirmed = true });
        Assert.Equal("a", released.DatabaseName);
        await journal.EnsureCanStartAsync("mysql", "a", default);
        await Assert.ThrowsAsync<AppException>(() => journal.EnsureCanStartAsync("mysql", "b", default));
    }

    [Fact]
    public async Task ReleaseIsRefusedWhileAnImportHoldsTheEngine()
    {
        var journal = new MySqlRestoreJournal(store);
        var id = await journal.BeginAsync("mysql", "a", default);
        using var running = await DatabaseLifecycle.EnterSharedEngineAsync("mysql");
        var busy = await Assert.ThrowsAsync<AppException>(() => new DatabaseRestoreLockService(store).ReleaseAsync(new() { Id = id, Confirmed = true }));
        Assert.Equal("database.restore_lock_busy", busy.MessageKey);
        Assert.Single(await journal.ListAsync(default));
    }

    [Fact]
    public async Task OnlyVerifiedNewDatabaseClearsThatTargetAndNotOtherUncertainImports()
    {
        var journal = new MySqlRestoreJournal(store);
        await journal.BeginAsync("mysql", "alarm", default);
        await journal.BeginAsync("mysql", "other", default);
        await journal.ClearForNewDatabaseAsync("mysql", "alarm", default);
        await journal.EnsureCanStartAsync("mysql", "alarm", default);
        await Assert.ThrowsAsync<AppException>(() => journal.EnsureCanStartAsync("mysql", "other", default));
    }

    [Fact]
    public async Task UnreadableRecoveryStateFailsBeforeExecution()
    {
        await File.WriteAllTextAsync(store.ResolvePath("broken.json"), "{");
        Directory.CreateDirectory(Path.GetDirectoryName(store.ResolvePath(MySqlRestoreJournal.StatePath))!);
        File.Move(store.ResolvePath("broken.json"), store.ResolvePath(MySqlRestoreJournal.StatePath));
        var source = Path.Combine(root, "backup.sql");
        await File.WriteAllTextAsync(source, Sql);
        var calls = 0;
        await Assert.ThrowsAsync<System.Text.Json.JsonException>(() => MySqlRestoreExecutor.ExecuteAsync(new(store), "mysql", "alarm",
            source, false, (_, _) => { calls++; return Task.FromResult(new CommandResult()); }, default));
        Assert.Equal(0, calls);
    }

    public void Dispose()
    {
        var resolved = Path.GetFullPath(root);
        Assert.StartsWith(Path.Combine(Path.GetTempPath(), "adapanel-sql-execution-"), resolved, StringComparison.OrdinalIgnoreCase);
        Directory.Delete(resolved, recursive: true);
    }
}
