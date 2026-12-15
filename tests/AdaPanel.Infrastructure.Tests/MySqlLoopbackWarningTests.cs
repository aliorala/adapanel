using AdaPanel.Infrastructure.Database;
using Xunit;

namespace AdaPanel.Infrastructure.Tests;

/// <summary>Madde 49 (B yolu): MySQL yalniz yerel dinliyorsa uzak erisim basari gibi gorunmez; my.ini'ye dokunulmaz.</summary>
public sealed class MySqlLoopbackWarningTests : IDisposable
{
    private readonly string dir = Path.Combine(Path.GetTempPath(), "adapanel-loop-" + Guid.NewGuid().ToString("N"));

    public MySqlLoopbackWarningTests() => Directory.CreateDirectory(dir);

    public void Dispose()
    {
        try { Directory.Delete(dir, recursive: true); } catch { }
    }

    [Theory]
    [InlineData("[mysqld]\nbind-address=127.0.0.1\n", true)]
    [InlineData("[mysqld]\nbind-address = localhost\n", true)]
    [InlineData("[mysqld]\nbind-address=0.0.0.0\n", false)]
    [InlineData("[client]\nbind-address=127.0.0.1\n[mysqld]\nport=3307\n", false)]
    [InlineData("[mysqld]\nport=3307\n", false)]
    public void Loopback_is_detected_only_for_the_mysqld_section(string content, bool expected)
    {
        File.WriteAllText(Path.Combine(dir, "my.ini"), content);
        var before = File.ReadAllText(Path.Combine(dir, "my.ini"));

        Assert.Equal(expected, RemoteDbAccessService.IsMySqlLoopbackOnly(dir));
        Assert.Equal(before, File.ReadAllText(Path.Combine(dir, "my.ini")));
    }

    [Fact]
    public void A_missing_ini_is_not_called_loopback()
        => Assert.False(RemoteDbAccessService.IsMySqlLoopbackOnly(Path.Combine(dir, "yok")));
}
