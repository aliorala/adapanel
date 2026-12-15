using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using AdaPanel.Core.Common;
using AdaPanel.Infrastructure.Support;

namespace AdaPanel.Infrastructure.Database;

/// <summary>
/// A durable intent written before stdin is sent. DDL and nontransactional tables cannot be
/// rolled back as one import. A crash, timeout or failed SQL therefore requires human recovery,
/// never an automatic replay of a dump's DROP TABLE / INSERT statements.
/// Callers hold the database lifecycle lease throughout validation, execution and completion.
/// </summary>
/// <remarks>
/// <para>
/// The lock protects a possibly half-written database. It is therefore scoped to the DATABASE the
/// import targeted (an import without a target database still blocks the whole engine, because its
/// write scope is unknown). An attempt that provably never ran SQL (login or connection failure,
/// process could not start) is removed immediately and leaves no lock.
/// </para>
/// <para>
/// The file is written before the SQL starts, so a panel crash cannot lose the lock. Records written
/// by older versions (no reason fields) stay readable and keep locking; properties this version does
/// not know are preserved on rewrite, and content that cannot be parsed at all fails closed
/// (<see cref="JsonException"/>) instead of being overwritten.
/// </para>
/// </remarks>
internal sealed class MySqlRestoreJournal(JsonFileStore store)
{
    internal const string StatePath = "config/mysql-restore-attempts.json";

    internal const string ReasonRunning = "running";
    internal const string ReasonSqlFailed = "sql_failed";
    internal const string ReasonUnconfirmed = "unconfirmed";
    internal const string ReasonCancelled = "cancelled";
    internal const string ReasonPostImportFailed = "post_import_failed";

    internal sealed class Attempt
    {
        public string Id { get; set; } = string.Empty;
        public string Engine { get; set; } = string.Empty;
        public string DatabaseName { get; set; } = string.Empty;
        public DateTime StartedAtUtc { get; set; }

        /// <summary>Empty on records written by older versions.</summary>
        public string Reason { get; set; } = string.Empty;
        public string Detail { get; set; } = string.Empty;
        public DateTime? FailedAtUtc { get; set; }

        /// <summary>Unknown properties are kept so a rewrite never silently drops them.</summary>
        [JsonExtensionData]
        public Dictionary<string, JsonElement>? Extra { get; set; }
    }

    internal sealed record LockView(
        string Key, string Engine, string DatabaseName, DateTime StartedAtUtc, string Reason, string Detail, DateTime? FailedAtUtc);

    internal Task EnsureCanStartAsync(string engine, string database, CancellationToken ct) =>
        EnsureCanStartAsync(engine, [database], ct);

    internal async Task EnsureCanStartAsync(string engine, IReadOnlyCollection<string> databases, CancellationToken ct)
    {
        var attempts = await store.ReadAsync(StatePath, Array.Empty<Attempt>(), ct);
        foreach (var database in databases) ThrowIfUncertain(attempts, engine, database);
    }

    internal async Task<string> BeginAsync(string engine, string database, CancellationToken ct) =>
        (await BeginManyAsync(engine, [database], ct))[0];

    /// <summary>One durable intent per database the import may write to, published together or not at all.</summary>
    internal async Task<string[]> BeginManyAsync(string engine, IReadOnlyCollection<string> databases, CancellationToken ct)
    {
        var started = DateTime.UtcNow;
        var created = databases.Select(database => new Attempt
        {
            Id = Guid.NewGuid().ToString("N"), Engine = engine, DatabaseName = database,
            StartedAtUtc = started, Reason = ReasonRunning
        }).ToArray();
        await store.UpdateAsync(StatePath, Array.Empty<Attempt>(), attempts =>
        {
            foreach (var database in databases) ThrowIfUncertain(attempts, engine, database);
            return [.. attempts, .. created];
        }, ct);
        return [.. created.Select(x => x.Id)];
    }

    internal Task CompleteAsync(string id, CancellationToken ct) => CompleteManyAsync([id], ct);

    internal Task CompleteManyAsync(IReadOnlyCollection<string> ids, CancellationToken ct) =>
        store.UpdateAsync(StatePath, Array.Empty<Attempt>(), attempts => attempts.Where(x => !ids.Contains(x.Id)).ToArray(), ct);

    /// <summary>Records why the lock stays. Never contains SQL text or data values.</summary>
    internal Task MarkAsync(string id, string reason, string detail, CancellationToken ct) =>
        MarkManyAsync([id], reason, detail, ct);

    internal Task MarkManyAsync(IReadOnlyCollection<string> ids, string reason, string detail, CancellationToken ct) =>
        store.UpdateAsync(StatePath, Array.Empty<Attempt>(), attempts =>
        {
            foreach (var attempt in attempts.Where(x => ids.Contains(x.Id)))
            {
                attempt.Reason = reason;
                attempt.Detail = detail.Length > 300 ? detail[..300] : detail;
                attempt.FailedAtUtc = DateTime.UtcNow;
            }
            return attempts;
        }, ct);

    /// <summary>Only after CREATE DATABASE actually succeeds: existing data is never deleted here.</summary>
    internal Task ClearForNewDatabaseAsync(string engine, string database, CancellationToken ct) =>
        store.UpdateAsync(StatePath, Array.Empty<Attempt>(), attempts => attempts.Where(x =>
            !DatabaseResourceIdentity.Same(x.Engine ?? string.Empty, x.DatabaseName ?? string.Empty, engine, database)).ToArray(), ct);

    internal async Task<IReadOnlyList<LockView>> ListAsync(CancellationToken ct)
    {
        var attempts = await store.ReadAsync(StatePath, Array.Empty<Attempt>(), ct);
        return [.. attempts.Select(x => new LockView(KeyOf(x), x.Engine ?? string.Empty, x.DatabaseName ?? string.Empty,
            x.StartedAtUtc, x.Reason ?? string.Empty, x.Detail ?? string.Empty, x.FailedAtUtc))];
    }

    /// <summary>Removes exactly one reviewed lock. Returns what was removed, or null when it is already gone.</summary>
    internal async Task<LockView?> ReleaseAsync(string key, CancellationToken ct)
    {
        LockView? removed = null;
        await store.UpdateAsync(StatePath, Array.Empty<Attempt>(), attempts =>
        {
            var match = attempts.FirstOrDefault(x => KeyOf(x) == key);
            if (match is null) return attempts;
            removed = new LockView(KeyOf(match), match.Engine ?? string.Empty, match.DatabaseName ?? string.Empty,
                match.StartedAtUtc, match.Reason ?? string.Empty, match.Detail ?? string.Empty, match.FailedAtUtc);
            return attempts.Where(x => !ReferenceEquals(x, match)).ToArray();
        }, ct);
        return removed;
    }

    /// <summary>Records from very old versions may have no Id; derive a stable key so they can still be reviewed.</summary>
    internal static string KeyOf(Attempt attempt)
    {
        if (!string.IsNullOrEmpty(attempt.Id)) return attempt.Id;
        var text = $"{attempt.Engine}|{attempt.DatabaseName}|{attempt.StartedAtUtc:O}";
        return "legacy-" + Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(text)))[..16].ToLowerInvariant();
    }

    private static void ThrowIfUncertain(IEnumerable<Attempt> attempts, string engine, string database)
    {
        var previous = attempts.FirstOrDefault(x =>
            DatabaseResourceIdentity.NormalizeEngine(x.Engine) == DatabaseResourceIdentity.NormalizeEngine(engine) &&
            (string.IsNullOrEmpty(x.DatabaseName) || database.Length == 0 ||
             DatabaseResourceIdentity.Same(x.Engine ?? string.Empty, x.DatabaseName, engine, database)));
        if (previous is null) return;
        var wholeEngine = string.IsNullOrEmpty(previous.DatabaseName);
        throw new AppException("database.restore_partial_retry_blocked", 409, 409,
            $"{previous.Engine}/{(wholeEngine ? "(target database unknown: whole engine)" : previous.DatabaseName)}; {previous.StartedAtUtc:O}. " +
            (wholeEngine
                ? "An earlier import whose write scope could not be determined failed or is unconfirmed, so every database of this engine stays blocked. "
                : "An earlier import that could write to this database failed or is unconfirmed. ") +
            "No SQL was replayed. Keep the imported tables/data and apply only the failed object manually. " +
            "Review it on the database page and release the lock once inspected. " +
            "Changing DEFINER does not make replaying DROP TABLE or INSERT safe.");
    }
}
