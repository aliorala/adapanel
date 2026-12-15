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
/// remote accounts are read from the engine: deleting only ONE remote host of a multi-host MySQL user
/// removes just that address from the record and the rule. The firewall can only be NARROWED here: the
/// new rule is the current rule minus the addresses nobody needs any more, so records that were never
/// applied to the wall (ApplyFirewall was off) can never widen it.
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
            var wallSnapshot = RemoteFirewall.Snapshot(profile.Port);
            var facts = await provider.ReadRemoteAccessAsync(profile, [userName], cancellationToken);
            var isPg = provider.RemoteAccessMechanism == "pgHba";
            // pg_hba.conf only ever holds the panel's remote lines; MySQL hosts include the local account.
            var remoteLeft = facts.TryGetValue(userName, out var found)
                ? found.Hosts.Where(host => isPg || !MySqlAccountHosts.IsLocal(host)).ToArray()
                : [];

            if (isPg && remoteLeft.Length > 0)
            {
                // The role is gone but its pg_hba.conf lines are not: a new role with the same name would inherit them.
                await provider.RemoveRemoteAccessAsync(profile, userName, cancellationToken);
            }

            var fullRemoval = isPg || remoteLeft.Length == 0;
            var key = DatabaseAccountIdentity.FamilyKey(profile.EngineKey, userName);
            var current = await store.ReadAsync(RemoteDbAccessService.StatePath, new RemoteDbAccessService.RemoteDbState(), cancellationToken);
            if (!current.Users.TryGetValue(key, out var record))
            {
                return;
            }

            // Origins whose engine account is gone (all of them on a full removal).
            var removedOrigins = fullRemoval
                ? record.Origins.ToList()
                : record.Origins.Where(origin => !remoteLeft.Contains(HostOf(origin), StringComparer.OrdinalIgnoreCase)).ToList();
            if (removedOrigins.Count == 0 && !fullRemoval)
            {
                return; // Another remote account of this name still exists; its record is still true.
            }

            var keptOrigins = record.Origins.Where(origin => !removedOrigins.Contains(origin)).ToList();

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

                // Only if a rule exists: never create one the administrator did not ask for.
                if (rule.Open)
                {
                    var remaining = ExpandRecords(current.Users.Where(pair => pair.Key != key && pair.Key.StartsWith(profile.EngineKey.Trim().ToLowerInvariant() + "|", StringComparison.OrdinalIgnoreCase)).Select(pair => pair.Value))
                        .Concat(Expand(keptOrigins)).ToList();
                    var narrowed = Narrow(rule.Addresses, Expand(removedOrigins), remaining);
                    if (!narrowed.SequenceEqual(rule.Addresses, StringComparer.OrdinalIgnoreCase))
                    {
                        await firewall.SyncAsync(profile.Port, narrowed, cancellationToken, wallSnapshot);
                    }
                }
            }

            await store.UpdateAsync(RemoteDbAccessService.StatePath, new RemoteDbAccessService.RemoteDbState(), existing =>
            {
                if (fullRemoval)
                {
                    existing.Users.Remove(key);
                }
                else if (existing.Users.TryGetValue(key, out var stored))
                {
                    stored.Origins = [.. stored.Origins.Where(origin => !removedOrigins.Contains(origin))];
                }

                return existing;
            }, cancellationToken);
        }
        finally
        {
            Gate.Release();
        }
    }

    /// <summary>
    /// The new rule: the current rule minus addresses only the removed origins needed. Never adds an
    /// address the current rule does not already contain (an "Any" rule may be replaced by the
    /// addresses still needed, which is a subset of it).
    /// </summary>
    internal static IReadOnlyList<string> Narrow(
        IReadOnlyList<string> current, IReadOnlyCollection<string> removed, IReadOnlyCollection<string> remaining)
    {
        var remainingKeys = remaining.Select(Normalize).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var removedOnly = removed.Where(address => !remainingKeys.Contains(Normalize(address))).ToList();
        var removedKeys = removedOnly.Select(Normalize).ToHashSet(StringComparer.OrdinalIgnoreCase);
        if (current.Any(IsAny))
        {
            return removedOnly.Any(IsAny)
                ? [.. remaining.Where(address => !IsAny(address)).Distinct(StringComparer.OrdinalIgnoreCase)]
                : current;
        }

        return [.. current.Where(address => !removedKeys.Contains(Normalize(address)))];
    }

    /// <summary>Get-NetFirewallAddressFilter reports subnets as "10.0.0.0/255.0.0.0" and hosts as "1.2.3.4"; compare in one form.</summary>
    private static string Normalize(string address)
    {
        var slash = address.IndexOf('/');
        if (slash < 0 || address.IndexOf('.', slash) < 0)
        {
            return address.Trim();
        }

        var mask = address[(slash + 1)..].Split('.');
        if (mask.Length != 4 || !mask.All(part => byte.TryParse(part, out _)))
        {
            return address.Trim();
        }

        var bits = mask.Sum(part => System.Numerics.BitOperations.PopCount(byte.Parse(part)));
        var host = address[..slash];
        return bits == 32 ? host : $"{host}/{bits}";
    }

    private static bool IsAny(string address) => address.Equals("Any", StringComparison.OrdinalIgnoreCase);

    private static string HostOf(string origin)
    {
        try { return RemoteAccessOrigin.Parse(origin).ToMySqlHost(); }
        catch (AppException) { return origin; }
    }

    private static List<string> Expand(IEnumerable<string> origins)
    {
        var result = new List<string>();
        foreach (var origin in origins)
        {
            try
            {
                var parsed = RemoteAccessOrigin.Parse(origin);
                result.Add(parsed.IsAnywhere ? "Any" : parsed.ToFirewallRemoteAddress());
            }
            catch (AppException)
            {
                // A corrupt entry never reaches the rule (see CollectFirewallAddresses).
            }
        }

        return result;
    }

    private static List<string> ExpandRecords(IEnumerable<RemoteDbAccessService.RemoteUserAccessState> records) =>
        [.. records.Where(record => !string.Equals(record.Mode, "closed", StringComparison.OrdinalIgnoreCase)).SelectMany(record => Expand(record.Origins))];
}
