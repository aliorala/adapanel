using AdaPanel.Core.Dtos.Databases;

namespace AdaPanel.Core.Interfaces;

/// <summary>Review and release of the "partial SQL import" locks. Administrator-only at the API layer.</summary>
public interface IDatabaseRestoreLockService
{
    Task<DatabaseRestoreLocksDto> GetAsync(CancellationToken cancellationToken = default);

    /// <summary>Releases exactly one lock after the administrator confirmed the inspection. Returns the released record.</summary>
    Task<DatabaseRestoreLockDto> ReleaseAsync(ReleaseDatabaseRestoreLockRequest request, CancellationToken cancellationToken = default);
}
