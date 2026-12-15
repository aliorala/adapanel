using AdaPanel.Infrastructure.Scheduler;
using Xunit;

namespace AdaPanel.Infrastructure.Tests;

/// <summary>
/// Denetim 7 (madde 26'nin ikizi): panelin ESKI surumlerinin urettigi `curl.exe ... --retry 2` URL gorevleri
/// acilis onarimiyla yeni (yeniden denemeyen, denetlenen) tasiyiciya cevrilir; baska hicbir goreve dokunulmaz.
/// DURUSTLUK NOTU: Gorev Zamanlayici'ya karsi calistirilmadi (gercek zamanlayiciya dokunulmaz); donusum karari
/// ve betik metni olculur.
/// </summary>
public sealed class SchedulerLegacyCurlConversionTests
{
    private const string Panel = @"C:\AdaPanel\AdaPanel.Api.exe";
    private const string Eski1 = "-fsSL --max-time 300 --retry 2 \"https://example.com/cron.php?x=1\"";
    private const string Eski2 = "-fsSL --proto \"=http,https\" --proto-redir \"=http,https\" --max-redirs 5 --max-time 300 --retry 2 \"https://example.com/cron.php?x=1\"";

    [Theory]
    [InlineData(Eski1)]
    [InlineData(Eski2)]
    public void BothPanelGeneratedLegacyPatternsAreConvertedToTheCheckedRunner(string arguments)
    {
        var action = SchedulerService.TryConvertLegacyCurlAction("curl.exe", arguments, Panel);

        Assert.NotNull(action);
        Assert.Equal(Panel, action!.Value.Execute);
        Assert.Contains("\"https://example.com/cron.php?x=1\"", action.Value.Arguments, StringComparison.Ordinal);
        Assert.DoesNotContain("curl", action.Value.Arguments, StringComparison.OrdinalIgnoreCase);
        Assert.True(UrlTaskRunner.IsUrlAction(action.Value.Execute, action.Value.Arguments));
    }

    [Theory]
    [InlineData("curl.exe", "-fsSL --max-time 300 --retry 5 \"https://example.com/\"")]                    // elle degistirilmis
    [InlineData("curl.exe", "-fsSL --max-time 300 --retry 2 -H \"X-Key: 1\" \"https://example.com/\"")]    // ek bayrak
    [InlineData("curl.exe", "-fsSL --max-time 300 --retry 2 \"https://example.com/\" --output nul")]      // sonrasinda ek
    [InlineData(@"C:\tools\curl.exe", "-fsSL --max-time 300 --retry 2 \"https://example.com/\"")]          // baska program yolu
    [InlineData("curl.exe", "-fsSL --max-time 300 --retry 2 \"ftp://example.com/\"")]                      // http(s) degil
    [InlineData("cmd.exe", "-fsSL --max-time 300 --retry 2 \"https://example.com/\"")]
    [InlineData("curl.exe", "")]
    public void AnythingThatIsNotExactlyThePanelsOwnPatternIsLeftAlone(string execute, string arguments)
    {
        Assert.Null(SchedulerService.TryConvertLegacyCurlAction(execute, arguments, Panel));
    }

    [Fact]
    public void TheReplaceScriptChangesOnlyTheActionAndOnlyWhenItIsStillTheExpectedOldOne()
    {
        var script = SchedulerService.BuildReplaceActionScript("gorev-1", "curl.exe", Eski1, Panel, "--cron-url \"https://example.com/\"");

        Assert.Contains("Set-ScheduledTask", script, StringComparison.Ordinal);
        Assert.Contains("-Action $yeni", script, StringComparison.Ordinal);
        Assert.DoesNotContain("Register-ScheduledTask", script, StringComparison.Ordinal);       // tetikleyici/hesap/ayar yeniden yazilmaz
        Assert.DoesNotContain("Unregister-ScheduledTask", script, StringComparison.Ordinal);
        Assert.DoesNotContain("-Settings", script, StringComparison.Ordinal);
        Assert.DoesNotContain("-Trigger", script, StringComparison.Ordinal);
        Assert.DoesNotContain("-Principal", script, StringComparison.Ordinal);
        Assert.Contains("-TaskPath '\\AdaPanel\\'", script, StringComparison.Ordinal);            // yalniz panelin klasoru
        Assert.Contains("$a[0].Arguments -ne $eskiArg", script, StringComparison.Ordinal);        // arada degistiyse dokunmaz
    }

    [Fact]
    public void ValuesAreEmbeddedAsBase64SoNoUserTextCanBreakOutOfTheScript()
    {
        var script = SchedulerService.BuildReplaceActionScript("a'; Remove-Item C:\\ -Recurse; '", "curl.exe", Eski1, Panel, "x");

        Assert.DoesNotContain("Remove-Item", script, StringComparison.Ordinal);
    }

    // ---- Denetim 2/2: yeni tasiyicinin reddedecegi gorev cevrilmez ----
    private static Task<System.Net.IPAddress[]> Cozumle(string host, CancellationToken _) => host switch
    {
        "site.example.com" => Task.FromResult(new[] { System.Net.IPAddress.Parse("93.184.216.34") }),
        "intranet.example.com" => Task.FromResult(new[] { System.Net.IPAddress.Parse("192.168.1.20") }),
        _ => throw new System.Net.Sockets.SocketException(11001)
    };

    private static string Eski(string url) => $"-fsSL --max-time 300 --retry 2 \"{url}\"";

    [Theory]
    [InlineData("http://localhost/cron.php")]
    [InlineData("http://127.0.0.1:8080/cron.php")]
    [InlineData("http://192.168.1.5/cron.php")]
    [InlineData("http://intranet.example.com/cron.php")]   // ada gore ic adrese cozulur
    [InlineData("http://yok.example.invalid/cron.php")]    // cozulemiyor
    public async Task ATaskTheNewRunnerWouldRefuseOrCannotResolveIsNotConverted(string url)
    {
        var action = await SchedulerService.TryConvertLegacyCurlActionAsync("curl.exe", Eski(url),
            AdaPanel.Infrastructure.Support.OutboundTargetPolicy.Connecting(false), Cozumle, Panel, CancellationToken.None);

        Assert.Null(action);
    }

    [Fact]
    public async Task APublicTaskIsConvertedAndAnInternalOneIsToo_WhenTheOperatorOpenedTheInternalDoor()
    {
        var acik = AdaPanel.Infrastructure.Support.OutboundTargetPolicy.Connecting(true);
        Assert.NotNull(await SchedulerService.TryConvertLegacyCurlActionAsync("curl.exe", Eski("https://site.example.com/c"),
            AdaPanel.Infrastructure.Support.OutboundTargetPolicy.Connecting(false), Cozumle, Panel, CancellationToken.None));
        Assert.NotNull(await SchedulerService.TryConvertLegacyCurlActionAsync("curl.exe", Eski("http://192.168.1.5/c"),
            acik, Cozumle, Panel, CancellationToken.None));
    }

    [Theory]
    [InlineData("curl.exe", "-fsSL --max-time 300 --retry 2 \"https://x.test/\"", true)]
    [InlineData("curl.exe", "-fsSL --max-time 300 --retry 0 \"https://x.test/\"", false)]
    [InlineData("curl.exe", "-fsSL \"https://x.test/\"", false)]
    [InlineData(@"C:\AdaPanel\AdaPanel.Api.exe", "--cron-url \"https://x.test/\"", false)]
    public void TheCronScreenFlagsOnlyTasksThatStillRetryWithCurl(string command, string arguments, bool beklenen)
    {
        Assert.Equal(beklenen, SchedulerService.IsLegacyCurlRetry(command, arguments));
    }

    [Fact]
    public void ACmdWrappedLegacyPatternIsFlaggedAfterUnwrappingButNeverConverted()
    {
        var sarili = "/c \"\"curl.exe\" " + Eski("https://x.test/") + " > \"C:\\log\\x.txt\" 2>&1\"";
        Assert.True(SchedulerService.TryUnwrapLoggedAction(@"C:\Windows\System32\cmd.exe", sarili, out var exe, out var args));

        Assert.True(SchedulerService.IsLegacyCurlRetry(exe, args));
        Assert.Null(SchedulerService.TryConvertLegacyCurlAction(@"C:\Windows\System32\cmd.exe", sarili, Panel));   // sarili olan cevrilmez
    }
}
