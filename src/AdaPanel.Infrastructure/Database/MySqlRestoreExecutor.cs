using System.Text.RegularExpressions;
using AdaPanel.Core.Common;
using AdaPanel.Infrastructure.Support;

namespace AdaPanel.Infrastructure.Database;

/// <summary>Shared restore/transfer execution; conversion finishes before the first SQL is sent.</summary>
internal static partial class MySqlRestoreExecutor
{
    internal static async Task ExecuteAsync(
        MySqlRestoreJournal journal, string engine, string database, string source, bool adaptDefiners,
        Func<string, CancellationToken, Task<CommandResult>> execute,
        CancellationToken ct, Func<CancellationToken, Task>? afterImport = null,
        Func<CancellationToken, Task<string>>? readInitialSqlMode = null)
    {
        // Cheap early refusal for the named target; the full write scope is computed from the SQL below.
        await journal.EnsureCanStartAsync(engine, database, ct);
        var converted = adaptDefiners ? Path.Combine(Path.GetTempPath(), $"adapanel-definer-{Guid.NewGuid():N}.sql") : null;
        try
        {
            if (converted is not null)
            {
                try
                {
                    var mode = readInitialSqlMode is null ? null : await readInitialSqlMode(ct);
                    await MySqlDefinerRewriter.RewriteAsync(source, converted, ct, mode);
                }
                catch (OperationCanceledException) { throw; }
                catch (Exception error) when (error is InvalidDataException or NotSupportedException or System.Text.DecoderFallbackException)
                {
                    throw new AppException("database.definer_conversion_failed", 422, 422,
                        "No SQL was executed. " + error.Message);
                }
            }

            var input = converted ?? source;
            // Cancelled before anything was started: no intent, no lock.
            ct.ThrowIfCancellationRequested();
            // Every database the dump can write to is locked (USE, CREATE DATABASE, db.table names), plus the
            // named target. If the scope cannot be derived safely the whole engine is locked.
            // The file is held closed to writers from the scan until the import ends, so what was scanned is what runs.
            FileStream guard;
            try { guard = new FileStream(input, FileMode.Open, FileAccess.Read, FileShare.Read, 1, FileOptions.None); }
            catch (IOException error)
            {
                throw new AppException("database.restore_not_started", 503, 503,
                    "No SQL was executed; the SQL file is open for writing by another program. " + error.Message);
            }

            using var guardLifetime = guard;
            var scan = await MySqlDumpScope.ScanAsync(input, ct);
            var scopes = ScopesFor(database, scan);
            await journal.EnsureCanStartAsync(engine, scopes, ct);
            var attemptId = await journal.BeginManyAsync(engine, scopes, ct);
            // The intent stays unless the attempt provably never ran SQL. Process termination or a
            // failed publication keeps it (the record is durable before stdin is sent).
            CommandResult result;
            try { result = await execute(input, ct); }
            catch (OperationCanceledException)
            {
                await MarkBestEffortAsync(journal, attemptId, MySqlRestoreJournal.ReasonCancelled, "Cancelled while the import may have been running.");
                throw;
            }
            catch (System.ComponentModel.Win32Exception error)
            {
                // The client process could not even be started: no SQL ran.
                await ReleaseNeverRanAsync(journal, attemptId);
                throw new AppException("database.restore_not_started", 503, 503,
                    "No SQL was executed; the import client could not be started. " + error.Message);
            }
            catch (Exception error)
            {
                await MarkBestEffortAsync(journal, attemptId, MySqlRestoreJournal.ReasonUnconfirmed, "Import completion unconfirmed: " + error.GetType().Name);
                throw new AppException("database.restore_failed", 500, 500,
                    "Import completion is unconfirmed; partial changes may remain. " + error.Message +
                    " Do not replay the full dump; inspect the database before recovering only the failed object.");
            }
            if (!result.Success)
            {
                if (FailedBeforeAnySql(result.StandardError))
                {
                    var released = await ReleaseNeverRanAsync(journal, attemptId);
                    throw new AppException("database.restore_not_started", 503, 503,
                        "No SQL was executed; the server rejected the connection or login. " +
                        (released ? string.Empty : "The recovery record could not be cleared and still blocks this database until reviewed. ") +
                        Truncate(result.StandardError));
                }
                await MarkBestEffortAsync(journal, attemptId, MySqlRestoreJournal.ReasonSqlFailed, FailureSummary(result));
                throw new AppException("database.restore_failed", 500, 500, await DescribeFailureAsync(input, result, ct));
            }
            try
            {
                if (afterImport is not null) await afterImport(ct);
                ct.ThrowIfCancellationRequested();
            }
            catch (Exception)
            {
                await MarkBestEffortAsync(journal, attemptId, MySqlRestoreJournal.ReasonPostImportFailed,
                    "SQL finished, but the account/GRANT step after it did not complete.");
                throw;
            }
            using var publication = new CancellationTokenSource(TimeSpan.FromSeconds(30));
            await journal.CompleteManyAsync(attemptId, publication.Token);
        }
        finally
        {
            if (converted is not null)
            {
                try { File.Delete(converted); }
                catch (IOException) { /* Do not hide the original SQL failure. */ }
                catch (UnauthorizedAccessException) { }
            }
        }
    }

    /// <summary>
    /// True only when the client reported a connection/login error and no statement had a line number.
    /// mysql prefixes every error raised by a statement with "at line N"; errors before the first
    /// statement (connect, login, unknown initial database) never have it.
    /// </summary>
    internal static bool FailedBeforeAnySql(string? stderr)
    {
        if (string.IsNullOrWhiteSpace(stderr)) return false;
        var sawConnectionError = false;
        foreach (Match match in ErrorHeader().Matches(stderr))
        {
            if (match.Groups[2].Success) return false; // "at line N": a statement already ran.
            if (!ConnectionErrorCodes.Contains(match.Groups[1].Value)) return false;
            sawConnectionError = true;
        }
        return sawConnectionError;
    }

    // Access denied / host not allowed / unknown initial database / cannot connect / too many connections / TLS handshake.
    private static readonly HashSet<string> ConnectionErrorCodes = new(StringComparer.Ordinal)
    { "1040", "1044", "1045", "1049", "1129", "1130", "2002", "2003", "2005", "2026", "2059" };

    private static async Task<bool> ReleaseNeverRanAsync(MySqlRestoreJournal journal, string[] ids)
    {
        try
        {
            using var publication = new CancellationTokenSource(TimeSpan.FromSeconds(30));
            await journal.CompleteManyAsync(ids, publication.Token);
            return true;
        }
        catch (Exception) { return false; }
    }

    private static async Task MarkBestEffortAsync(MySqlRestoreJournal journal, string[] ids, string reason, string detail)
    {
        // A failure to annotate keeps the (still durable) lock; the reason then simply stays "running".
        try
        {
            using var publication = new CancellationTokenSource(TimeSpan.FromSeconds(30));
            await journal.MarkManyAsync(ids, reason, detail, publication.Token);
        }
        catch (Exception) { }
    }

    internal static IReadOnlyCollection<string> ScopesFor(string database, MySqlDumpScope.Result scan)
    {
        if (scan.Unknown) return [string.Empty];
        var set = new HashSet<string>(scan.Databases, StringComparer.OrdinalIgnoreCase);
        if (database.Length > 0) set.Add(database);
        return set.Count == 0 ? [string.Empty] : [.. set];
    }

    private static string Truncate(string? text) => text is { Length: > 1024 } ? text[..1024] + " [truncated]" : text ?? string.Empty;

    private static string FailureSummary(CommandResult result)
    {
        // Code and line only: the client's message can quote a data value.
        var match = ErrorHeader().Match(result.StandardError ?? string.Empty);
        return match.Success
            ? $"ExitCode={result.ExitCode}; ERROR {match.Groups[1].Value}" + (match.Groups[2].Success ? $" at line {match.Groups[2].Value}" : string.Empty)
            : $"ExitCode={result.ExitCode}";
    }

    internal static async Task<string> DescribeFailureAsync(string input, CommandResult result, CancellationToken ct)
    {
        // mysql --batch stops on the first SQL error. It reports that statement's starting line.
        var error = result.StandardError ?? string.Empty;
        var match = ErrorLine().Match(error);
        var context = string.Empty;
        if (match.Success && long.TryParse(match.Groups[1].Value, out var line))
        {
            try { context = await MySqlDefinerRewriter.FindObjectAtLineAsync(input, line, ct) ?? "SQL object unknown"; }
            catch (Exception exception) when (exception is not OperationCanceledException)
            { context = "Object could not be identified; use the SQL line reported below."; }
        }
        // Diagnostics can contain a quoted data value. Central AppException redaction still applies.
        if (error.Length > 8192) error = error[..8192] + " [truncated]";
        return $"Import incomplete; changes before the error may already be committed. ExitCode={result.ExitCode}. " +
            $"{context}\n{error}\nDo not replay the full dump: it may DROP existing tables or repeat INSERT data. " +
            "Inspect the indicated object and restore that definition only. " +
            "A dump containing USE may affect multiple databases; full replay remains blocked pending recovery review.";
    }

    [System.Text.RegularExpressions.GeneratedRegex(@"^ERROR\s+(\d+)\b(?:[^\r\n]*?\bat line\s+(\d+)\b)?", System.Text.RegularExpressions.RegexOptions.Multiline | System.Text.RegularExpressions.RegexOptions.CultureInvariant)]
    private static partial System.Text.RegularExpressions.Regex ErrorHeader();

    [System.Text.RegularExpressions.GeneratedRegex(@"\bat line\s+(\d+)\b", System.Text.RegularExpressions.RegexOptions.IgnoreCase | System.Text.RegularExpressions.RegexOptions.CultureInvariant)]
    private static partial System.Text.RegularExpressions.Regex ErrorLine();
}
