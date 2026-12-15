using System.Text.Json;
using AdaPanel.Core.Common;
using AdaPanel.Core.Dtos.Databases;
using AdaPanel.Core.Interfaces;
using AdaPanel.Infrastructure.Support;

namespace AdaPanel.Infrastructure.Database;

internal sealed class DatabaseRestoreLockService(JsonFileStore store) : IDatabaseRestoreLockService
{
    public async Task<DatabaseRestoreLocksDto> GetAsync(CancellationToken cancellationToken = default)
    {
        try
        {
            var locks = await new MySqlRestoreJournal(store).ListAsync(cancellationToken);
            return new DatabaseRestoreLocksDto { Locks = [.. locks.OrderBy(x => x.StartedAtUtc).Select(ToDto)] };
        }
        catch (JsonException)
        {
            // Unknown content: say so. Never present it as "no locks", never rewrite it.
            return new DatabaseRestoreLocksDto { Unreadable = true };
        }
    }

    public async Task<DatabaseRestoreLockDto> ReleaseAsync(ReleaseDatabaseRestoreLockRequest request, CancellationToken cancellationToken = default)
    {
        if (!request.Confirmed) throw new AppException("database.restore_lock_not_confirmed", 400, 400);
        var key = (request.Id ?? string.Empty).Trim();
        var journal = new MySqlRestoreJournal(store);
        var current = (await journal.ListAsync(cancellationToken)).FirstOrDefault(x => x.Key == key)
            ?? throw new AppException("database.restore_lock_not_found", 404, 404);

        // An import that is still running holds the engine lease: do not release its lock under it.
        using var wait = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        wait.CancelAfter(TimeSpan.FromSeconds(3));
        IDisposable lease;
        try { lease = await DatabaseLifecycle.EnterEngineAsync(current.Engine, wait.Token); }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            throw new AppException("database.restore_lock_busy", 409, 409);
        }
        using (lease)
        {
            var removed = await journal.ReleaseAsync(key, cancellationToken)
                ?? throw new AppException("database.restore_lock_not_found", 404, 404);
            return ToDto(removed);
        }
    }

    private static DatabaseRestoreLockDto ToDto(MySqlRestoreJournal.LockView view) => new()
    {
        Id = view.Key, Engine = view.Engine, DatabaseName = view.DatabaseName, StartedAtUtc = view.StartedAtUtc,
        Reason = view.Reason, Detail = view.Detail, FailedAtUtc = view.FailedAtUtc
    };
}
