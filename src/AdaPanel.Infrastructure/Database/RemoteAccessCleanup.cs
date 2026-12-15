using AdaPanel.Core.Common;
using AdaPanel.Infrastructure.Support;

namespace AdaPanel.Infrastructure.Database;

/// <summary>
/// Removes the remote access record (and the engine-side/firewall leftovers) of a database user that
/// was just deleted, so a later account with the same name cannot inherit the old permission and the
/// firewall rule shrinks to what the remaining users still need.
/// </summary>
/// <remarks>
/// Runs only AFTER the account was really dropped. Any failure is thrown to the caller, which reports
/// it in the delete result: a half-clean state must never look like a clean delete. The remaining
/// remote accounts are read from the engine, so deleting only the local host of a user who still has a
/// remote account keeps that user's record.
/// </remarks>
internal sealed class RemoteAccessCleanup(JsonFileStore store, RemoteFirewall firewall)
{
    // PostgreSQL users share one pg_hba.conf and the state file; deletes hold only a shared engine lease.
    private static readonly SemaphoreSlim Gate = new(1, 1);

    internal async Task ForgetUserAsync(
        IDatabaseEngineProvider provider, DatabaseConnectionProfile profile, string userName, CancellationToken cancellationToken)
    {
        if (provider.RemoteAccessMechanism == "none")
        {
            return; // MSSQL: remote access is not managed by the panel, so no record can exist.
        }

        await Gate.WaitAsync(cancellationToken);
        try
        {
            var facts = await provider.ReadRemoteAccessAsync(profile, [userName], cancellationToken);
            // pg_hba.conf only ever holds the panel's remote lines; MySQL hosts include the local account.
            var remoteLeft = facts.TryGetValue(userName, out var found)
                ? found.Hosts.Where(host => provider.RemoteAccessMechanism == "pgHba" || !MySqlAccountHosts.IsLocal(host)).ToArray()
                : [];

            if (provider.RemoteAccessMechanism == "pgHba")
            {
                // The role is gone but its pg_hba.conf lines are not: a new role with the same name would inherit them.
                if (remoteLeft.Length > 0)
                {
                    await provider.RemoveRemoteAccessAsync(profile, userName, cancellationToken);
                }
            }
            else if (remoteLeft.Length > 0)
            {
                return; // Another remote account of this name still exists; its record is still true.
            }

            var key = DatabaseAccountIdentity.FamilyKey(profile.EngineKey, userName);
            var current = await store.ReadAsync(RemoteDbAccessService.StatePath, new RemoteDbAccessService.RemoteDbState(), cancellationToken);
            if (!current.Users.TryGetValue(key, out var record))
            {
                return;
            }

            // WALL FIRST, record second: if the wall cannot be recomputed the record stays, the delete
            // reports the failure and a retry can finish the job. The other order would leave a stale
            // (too open) wall with no record left to drive its repair.
            if (!string.Equals(record.Mode, "closed", StringComparison.OrdinalIgnoreCase))
            {
                var rule = await firewall.ReadAsync(profile.Port, cancellationToken);
                if (rule.WarningKey.Length > 0)
                {
                    throw new AppException(rule.WarningKey, 500, 500);
                }

                // Recompute only if a rule exists: never create one the administrator did not ask for.
                if (rule.Open)
                {
                    var remaining = new RemoteDbAccessService.RemoteDbState
                    {
                        Users = current.Users.Where(pair => pair.Key != key).ToDictionary(pair => pair.Key, pair => pair.Value, StringComparer.Ordinal)
                    };
                    await firewall.SyncAsync(profile.Port, RemoteDbAccessService.CollectFirewallAddresses(profile.EngineKey, remaining), cancellationToken);
                }
            }

            await store.UpdateAsync(RemoteDbAccessService.StatePath, new RemoteDbAccessService.RemoteDbState(), existing =>
            {
                existing.Users.Remove(key);
                return existing;
            }, cancellationToken);
        }
        finally
        {
            Gate.Release();
        }
    }
}
