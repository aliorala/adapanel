namespace AdaPanel.Core.Dtos.Databases;

/// <summary>A SQL import that may have left a database half written, and therefore blocks new imports into it.</summary>
public sealed class DatabaseRestoreLockDto
{
    public string Id { get; init; } = string.Empty;

    public string Engine { get; init; } = string.Empty;

    /// <summary>Empty = the import had no named target database, so the whole engine is blocked.</summary>
    public string DatabaseName { get; init; } = string.Empty;

    public DateTime StartedAtUtc { get; init; }

    /// <summary>
    /// running (no outcome recorded: the panel stopped or is still importing) | sql_failed | unconfirmed |
    /// cancelled | post_import_failed | empty (record written by an older version).
    /// </summary>
    public string Reason { get; init; } = string.Empty;

    /// <summary>Error code and line only; never SQL text or data.</summary>
    public string Detail { get; init; } = string.Empty;

    public DateTime? FailedAtUtc { get; init; }
}

public sealed class DatabaseRestoreLocksDto
{
    public IReadOnlyList<DatabaseRestoreLockDto> Locks { get; init; } = [];

    /// <summary>The lock file exists but could not be parsed. It is never overwritten; review it by hand.</summary>
    public bool Unreadable { get; init; }
}

public sealed class ReleaseDatabaseRestoreLockRequest
{
    public string Id { get; init; } = string.Empty;

    /// <summary>The administrator states the database was inspected. Required.</summary>
    public bool Confirmed { get; init; }
}
