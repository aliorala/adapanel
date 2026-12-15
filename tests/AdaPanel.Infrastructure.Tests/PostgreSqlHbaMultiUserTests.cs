using AdaPanel.Infrastructure.Database;
using Xunit;

namespace AdaPanel.Infrastructure.Tests;

public sealed class PostgreSqlHbaMultiUserTests
{
    private const string Base = "local all all trust\nhost all all 127.0.0.1/32 scram-sha-256\n";

    [Fact]
    public void OpeningAndClosingTheSecondUserNeverTouchesTheFirstUsersLines()
    {
        var first = PostgreSqlHbaEditor.ReplaceUser(Base, "alice", [new HbaEntry("db_a", "alice", "198.51.100.7/32")], "scram-sha-256");
        var both = PostgreSqlHbaEditor.ReplaceUser(first, "bob", [new HbaEntry("db_b", "bob", "203.0.113.5/32")], "scram-sha-256");
        var lines = PostgreSqlHbaEditor.Read(both);
        Assert.Contains(lines, x => x.User == "alice" && x.Database == "db_a");
        Assert.Contains(lines, x => x.User == "bob" && x.Database == "db_b");

        var bobClosed = PostgreSqlHbaEditor.ReplaceUser(both, "bob", [], "scram-sha-256");
        var left = PostgreSqlHbaEditor.Read(bobClosed);
        Assert.Single(left);
        Assert.Equal("alice", left[0].User);
        Assert.Contains("local all all trust", bobClosed); // hand-written lines kept

        var allClosed = PostgreSqlHbaEditor.ReplaceUser(bobClosed, "alice", [], "scram-sha-256");
        Assert.Empty(PostgreSqlHbaEditor.Read(allClosed));
        Assert.DoesNotContain(PostgreSqlHbaEditor.BeginMarker, allClosed);
    }

    [Fact]
    public void ReapplyingAUserReplacesItsOwnLinesOnly()
    {
        var a = PostgreSqlHbaEditor.ReplaceUser(Base, "alice", [new HbaEntry("db_a", "alice", "198.51.100.7/32")], "scram-sha-256");
        var b = PostgreSqlHbaEditor.ReplaceUser(a, "bob", [new HbaEntry("db_b", "bob", "203.0.113.5/32")], "scram-sha-256");
        var changed = PostgreSqlHbaEditor.ReplaceUser(b, "alice", [new HbaEntry("db_a", "alice", "192.0.2.9/32")], "scram-sha-256");
        var entries = PostgreSqlHbaEditor.Read(changed);
        Assert.Equal(2, entries.Count);
        Assert.Single(entries, x => x.User == "alice" && x.Address.StartsWith("192.0.2.9"));
        Assert.Single(entries, x => x.User == "bob");
    }
}
