using AdaPanel.Api.Extensions;
using AdaPanel.Core.Dtos.Common;
using AdaPanel.Core.Dtos.Databases;
using AdaPanel.Core.Interfaces;
using AdaPanel.Infrastructure.Audit;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace AdaPanel.Api.Controllers;

/// <summary>
/// Review and release of the "partial SQL import" locks. A lock protects a database that may be half
/// written; only an administrator who inspected it can release it, and every release is audited.
/// </summary>
[ApiController]
[Authorize(Roles = "Administrator")]
[Route("api/v1/db/restore-locks")]
public sealed class DatabaseRestoreLocksController(
    IDatabaseRestoreLockService locks,
    IAuditService auditService) : ControllerBase
{
    [HttpGet]
    public async Task<ActionResult<ApiResponse<DatabaseRestoreLocksDto>>> GetAsync(CancellationToken cancellationToken) =>
        Ok(ApiResponse<DatabaseRestoreLocksDto>.Ok(await locks.GetAsync(cancellationToken)));

    [HttpPost("release")]
    public async Task<ActionResult<ApiResponse<DatabaseRestoreLockDto>>> ReleaseAsync(
        [FromBody] ReleaseDatabaseRestoreLockRequest request,
        CancellationToken cancellationToken)
    {
        var released = await locks.ReleaseAsync(request, cancellationToken);
        await auditService.AuditAsync(
            HttpContext,
            "database.restore_lock.released",
            string.IsNullOrEmpty(released.DatabaseName) ? released.Engine : released.DatabaseName,
            $"[{released.Engine}] Import lock released after manual review: database='{released.DatabaseName}', "
            + $"started={released.StartedAtUtc:O}, reason={(released.Reason.Length == 0 ? "(older record)" : released.Reason)}"
            + (released.Detail.Length == 0 ? "." : $", detail={released.Detail}."));
        return Ok(ApiResponse<DatabaseRestoreLockDto>.Ok(released, "database.restore_lock_released"));
    }
}
