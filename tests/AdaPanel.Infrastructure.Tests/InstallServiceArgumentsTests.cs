using Xunit;

namespace AdaPanel.Infrastructure.Tests;

/// <summary>
/// Madde 71: panel yukseltmesi servisin adres/argumanlarini sifirlamamali. Depodaki GERCEK install-service.ps1
/// <c>-DefineFunctionsOnly</c> ile dot-source edilir; gercek servise, registry'ye ya da kuruluma dokunulmaz.
/// </summary>
public sealed class InstallServiceArgumentsTests
{
    private const string Exe = @"C:\Program Files\AdaPanel\AdaPanel.Api.exe";

    private static string Merge(string existingImagePath, string urls = "https://0.0.0.0:8890", int port = 8890)
    {
        var script = ScriptTestHost.ScriptPath("scripts", "install-service.ps1");
        Assert.True(File.Exists(script), script);
        var result = ScriptTestHost.Run(
            $". {ScriptTestHost.PowerShellLiteral(script)} -DefineFunctionsOnly\n" +
            $"Write-Output (Get-PanelServiceBinaryPath -ResolvedExecutable {ScriptTestHost.PowerShellLiteral(Exe)} " +
            $"-Urls {ScriptTestHost.PowerShellLiteral(urls)} -PreferredHttpsPort {port} " +
            $"-ExistingImagePath {ScriptTestHost.PowerShellLiteral(existingImagePath)})");
        Assert.Equal(0, result.ExitCode);
        return result.StdOut.Trim();
    }

    [Fact]
    public void A_fresh_install_gets_the_default_urls_and_port()
    {
        Assert.Equal($"\"{Exe}\" --urls \"https://0.0.0.0:8890\" --Panel:PreferredHttpsPort \"8890\"", Merge(""));
    }

    [Fact]
    public void An_upgrade_keeps_the_address_scheme_and_extra_arguments_the_administrator_set()
    {
        var existing = $"\"{Exe}\" --urls \"http://127.0.0.1:9100;https://0.0.0.0:9101\" --Panel:PreferredHttpsPort \"9101\" --Panel:Extra \"x\"";

        var merged = Merge(existing);

        Assert.Contains("--urls \"http://127.0.0.1:9100;https://0.0.0.0:9101\"", merged);
        Assert.Contains("--Panel:PreferredHttpsPort \"9101\"", merged);
        Assert.Contains("--Panel:Extra \"x\"", merged);
        Assert.DoesNotContain("0.0.0.0:8890", merged);
        Assert.DoesNotContain("PreferredHttpsPort \"8890\"", merged);
    }

    [Fact]
    public void An_upgrade_of_the_live_shape_8890_https_stays_exactly_as_it_was()
    {
        var existing = $"\"{Exe}\" --urls \"https://0.0.0.0:8890\" --Panel:PreferredHttpsPort \"8890\"";
        Assert.Equal(existing, Merge(existing));
    }

    [Fact]
    public void Missing_required_arguments_are_filled_in_and_an_unquoted_old_path_is_parsed()
    {
        var merged = Merge($"{Exe} --Panel:Extra \"x\"");
        Assert.Contains("--urls \"https://0.0.0.0:8890\"", merged);
        Assert.Contains("--Panel:Extra \"x\"", merged);
        Assert.Contains("--Panel:PreferredHttpsPort \"8890\"", merged);
        Assert.StartsWith($"\"{Exe}\"", merged);
    }
}
