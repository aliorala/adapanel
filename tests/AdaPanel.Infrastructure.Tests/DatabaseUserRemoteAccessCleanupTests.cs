using System.Text.Json;
using AdaPanel.Core.Common;
using AdaPanel.Core.Dtos.Databases;
using AdaPanel.Core.Entities;
using AdaPanel.Core.Enums;
using AdaPanel.Core.Interfaces;
using AdaPanel.Data.Persistence;
using AdaPanel.Infrastructure.Database;
using AdaPanel.Infrastructure.Options;
using AdaPanel.Infrastructure.Support;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace AdaPanel.Infrastructure.Tests;

/// <summary>
/// Deleting a database user must also remove its remote access record and recompute the firewall rule
/// (and, on PostgreSQL, its pg_hba.conf lines). Engine and firewall are simulated.
/// </summary>
[Collection("Database account lifecycle")]
public sealed class DatabaseUserRemoteAccessCleanupTests : IDisposable
{
    private readonly string root = Path.Combine(Path.GetTempPath(), "adapanel-remote-cleanup-" + Guid.NewGuid().ToString("N"));
    private readonly SqliteConnection connection = new("Data Source=:memory:");
    private readonly List<AdaPanelDbContext> contexts = [];
    private readonly JsonFileStore files;
    private readonly RemoteDbAccessLegacyEndpointTests.FakeFirewall firewall = new();

    public DatabaseUserRemoteAccessCleanupTests()
    {
        connection.Open();
        files = new JsonFileStore(Microsoft.Extensions.Options.Options.Create(new PanelRuntimeOptions { DataRoot = root }));
    }

    private (DatabaseService Service, Provider Provider, string EngineKey) Setup(DbEngine engine, string mechanism)
    {
        var descriptor = DatabaseProfiles.ResolveDescriptor(engine);
        var db = Context();
        db.Database.EnsureCreated();
        db.InstalledComponents.Add(new InstalledComponent
        {
            ComponentId = descriptor.ComponentId, Status = ComponentInstallStatus.Installed,
            ProtectedConfigurationJson = JsonSerializer.Serialize(new Dictionary<string, string> { [DatabaseProfiles.GeneratedPasswordKey] = "fixture-admin" })
        });
        db.SaveChanges();
        var provider = new Provider(engine == DbEngine.MariaDb ? DbEngine.MySql : engine, mechanism);
        var protector = new Protector();
        var service = new DatabaseService(Context(), protector, new DatabaseCredentialStore(files, protector),
            new SiteDatabaseLinkService(files), [provider], files) { RemoteFirewall = new RemoteFirewall(firewall.Run) };
        return (service, provider, descriptor.EngineKey);
    }

    private AdaPanelDbContext Context()
    {
        var db = new AdaPanelDbContext(new DbContextOptionsBuilder<AdaPanelDbContext>().UseSqlite(connection).Options);
        contexts.Add(db);
        return db;
    }

    private Task Seed(string engineKey, params (string User, string Mode, string[] Origins)[] users) =>
        files.WriteAsync("config/remote-db.json", new RemoteDbAccessService.RemoteDbState
        {
            Users = users.ToDictionary(x => $"{engineKey}|{x.User}",
                x => new RemoteDbAccessService.RemoteUserAccessState { Mode = x.Mode, Origins = [.. x.Origins] })
        });

    private Task<RemoteDbAccessService.RemoteDbState> State() =>
        files.ReadAsync("config/remote-db.json", new RemoteDbAccessService.RemoteDbState());

    [Fact]
    public async Task DeletingAUserDropsItsRecordAndShrinksTheWallToTheRemainingUsers()
    {
        var (service, provider, engine) = Setup(DbEngine.MariaDb, "mysqlHost");
        provider.Hosts["gone"] = ["localhost", "198.51.100.7"];
        await Seed(engine, ("gone", "allowlist", ["198.51.100.7"]), ("stays", "allowlist", ["203.0.113.5"]));
        firewall.Rule = ["198.51.100.7", "203.0.113.5"];

        await service.DeleteUserAsync(engine, "gone", "localhost");
        // MySQL: the remote account of the same name still exists, so its record is still true.
        Assert.True((await State()).Users.ContainsKey($"{engine}|gone"));
        await service.DeleteUserAsync(engine, "gone", "198.51.100.7");

        var state = await State();
        Assert.False(state.Users.ContainsKey($"{engine}|gone"));
        Assert.True(state.Users.ContainsKey($"{engine}|stays"));
        Assert.Equal(["203.0.113.5"], firewall.Rule);
    }

    [Fact]
    public async Task LastRemoteUserRemovalRemovesTheRuleButNeverCreatesOne()
    {
        var (service, provider, engine) = Setup(DbEngine.MariaDb, "mysqlHost");
        provider.Hosts["only"] = ["%"];
        await Seed(engine, ("only", "anywhere", ["%"]));
        firewall.Rule = ["Any"];
        await service.DeleteUserAsync(engine, "only", "%");
        Assert.Null(firewall.Rule);
        Assert.Empty((await State()).Users);

        // A user whose record is open but whose wall rule was never created: nothing is created on delete.
        provider.Hosts["other"] = ["198.51.100.7"];
        await Seed(engine, ("other", "allowlist", ["198.51.100.7"]), ("third", "allowlist", ["203.0.113.5"]));
        firewall.Scripts.Clear();
        await service.DeleteUserAsync(engine, "other", "198.51.100.7");
        Assert.Null(firewall.Rule);
        Assert.DoesNotContain(firewall.Scripts, x => x.Contains("New-NetFirewallRule"));
        Assert.False((await State()).Users.ContainsKey($"{engine}|other"));
    }

    [Fact]
    public async Task PostgreSqlHbaLinesAreRemovedWithTheRoleAndOtherRolesAreKept()
    {
        var (service, provider, engine) = Setup(DbEngine.PostgreSql, "pgHba");
        provider.Hosts["gone"] = ["198.51.100.7"];
        provider.Hosts["stays"] = ["203.0.113.5"];
        await Seed(engine, ("gone", "allowlist", ["198.51.100.7"]), ("stays", "allowlist", ["203.0.113.5"]));
        firewall.Rule = ["198.51.100.7", "203.0.113.5"];

        await service.DeleteUserAsync(engine, "gone", "%");

        Assert.Equal(1, provider.RemoveRemoteCalls);
        Assert.False(provider.Hosts.ContainsKey("gone"));
        Assert.Equal(["203.0.113.5"], provider.Hosts["stays"]);
        Assert.Equal(["203.0.113.5"], firewall.Rule);
        Assert.False((await State()).Users.ContainsKey($"{engine}|gone"));
    }

    [Fact]
    public async Task FailedWallRecomputeIsReportedAndAnotherAttemptFinishesTheJob()
    {
        var (service, provider, engine) = Setup(DbEngine.MariaDb, "mysqlHost");
        provider.Hosts["gone"] = ["198.51.100.7"];
        await Seed(engine, ("gone", "allowlist", ["198.51.100.7"]), ("stays", "allowlist", ["203.0.113.5"]));
        firewall.Rule = ["198.51.100.7", "203.0.113.5"];
        firewall.FailWrites = true;

        var error = await Assert.ThrowsAsync<AppException>(() => service.DeleteUserAsync(engine, "gone", "198.51.100.7"));
        Assert.Equal("database.user_delete_remote_cleanup_incomplete", error.MessageKey);
        Assert.Contains("remote-access", error.Details);
        // The record is kept so the repair can be retried; the account itself is already gone.
        Assert.True((await State()).Users.ContainsKey($"{engine}|gone"));
        Assert.False(provider.Hosts.ContainsKey("gone"));

        firewall.FailWrites = false;
        await service.DeleteUserAsync(engine, "gone", "198.51.100.7");
        Assert.False((await State()).Users.ContainsKey($"{engine}|gone"));
        Assert.Equal(["203.0.113.5"], firewall.Rule);
    }

    [Fact]
    public async Task UnreadableFirewallStateIsReportedNotTreatedAsClean()
    {
        var (service, provider, engine) = Setup(DbEngine.MariaDb, "mysqlHost");
        provider.Hosts["gone"] = ["198.51.100.7"];
        await Seed(engine, ("gone", "allowlist", ["198.51.100.7"]));
        firewall.Garbage = true;
        var error = await Assert.ThrowsAsync<AppException>(() => service.DeleteUserAsync(engine, "gone", "198.51.100.7"));
        Assert.Equal("database.user_delete_remote_cleanup_incomplete", error.MessageKey);
        Assert.True((await State()).Users.ContainsKey($"{engine}|gone"));
    }

    [Fact]
    public async Task DeletingTheDatabaseAlsoCleansItsDroppedOwnerUser()
    {
        var (service, provider, engine) = Setup(DbEngine.MariaDb, "mysqlHost");
        await service.CreateDatabaseAsync(new CreateDatabaseRequest { Engine = engine, Name = "db_a", UserName = "owner", Password = "secret" });
        provider.Hosts["owner"] = ["localhost"]; // the remote account is already gone; only the stale record remains
        await Seed(engine, ("owner", "allowlist", ["198.51.100.7"]), ("stays", "allowlist", ["203.0.113.5"]));
        firewall.Rule = ["198.51.100.7", "203.0.113.5"];

        await service.DeleteDatabaseAsync(engine, "db_a");

        Assert.False((await State()).Users.ContainsKey($"{engine}|owner"));
        Assert.Equal(["203.0.113.5"], firewall.Rule);
    }

    [Fact]
    public async Task EnginesWithoutRemoteAccessManagementDoNothing()
    {
        var (service, _, engine) = Setup(DbEngine.MariaDb, "none");
        await service.DeleteUserAsync(engine, "anyone", "%");
        Assert.Empty(firewall.Scripts);
    }

    public void Dispose()
    {
        foreach (var db in contexts) db.Dispose();
        connection.Dispose();
        if (Directory.Exists(root)) Directory.Delete(root, true);
    }

    private sealed class Protector : ISecretProtector
    {
        public string Protect(string value) => value;
        public string Unprotect(string value) => value;
    }

    private sealed class Provider(DbEngine engine, string mechanism) : IDatabaseEngineProvider
    {
        public DbEngine Engine => engine;
        public string RemoteAccessMechanism => mechanism;
        public Dictionary<string, List<string>> Hosts { get; } = new(StringComparer.Ordinal);
        public int RemoveRemoteCalls;

        public Task<DatabaseWorkspaceDto> GetWorkspaceAsync(DatabaseConnectionProfile profile, CancellationToken token) => Task.FromResult(new DatabaseWorkspaceDto());
        public Task CreateDatabaseAsync(DatabaseConnectionProfile profile, string name, CancellationToken token) => Task.CompletedTask;
        public Task DeleteDatabaseAsync(DatabaseConnectionProfile profile, string name, CancellationToken token) => Task.CompletedTask;
        public Task CreateUserAsync(DatabaseConnectionProfile profile, string user, string password, string host, CancellationToken token) => Task.CompletedTask;
        public Task SetUserPasswordAsync(DatabaseConnectionProfile profile, string user, string password, string host, CancellationToken token) => Task.CompletedTask;
        public Task GrantAccessAsync(DatabaseConnectionProfile profile, string database, string user, string host, IReadOnlyCollection<string> privileges, CancellationToken token) => Task.CompletedTask;

        public Task DeleteUserAsync(DatabaseConnectionProfile profile, string user, string host, CancellationToken token)
        {
            if (mechanism == "pgHba") return Task.CompletedTask; // DROP ROLE leaves pg_hba.conf lines behind.
            if (Hosts.TryGetValue(user, out var list)) { list.Remove(host); if (list.Count == 0) Hosts.Remove(user); }
            return Task.CompletedTask;
        }

        public Task<IReadOnlyDictionary<string, RemoteAccessFacts>> ReadRemoteAccessAsync(
            DatabaseConnectionProfile profile, IReadOnlyCollection<string> userNames, CancellationToken token) =>
            Task.FromResult<IReadOnlyDictionary<string, RemoteAccessFacts>>(userNames.ToDictionary(
                name => name, name => new RemoteAccessFacts(Hosts.TryGetValue(name, out var list) ? [.. list] : [], [], string.Empty)));

        public Task RemoveRemoteAccessAsync(DatabaseConnectionProfile profile, string userName, CancellationToken token)
        {
            RemoveRemoteCalls++;
            Hosts.Remove(userName);
            return Task.CompletedTask;
        }
    }
}
