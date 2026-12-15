using Xunit;

namespace AdaPanel.Infrastructure.Tests;

/// <summary>Madde 72: tam kaldirma yalniz PANELIN kurdugu docker servisini siler; kanit yoksa dokunmaz. Gercek betik -DefineFunctionsOnly ile yuklenir.</summary>
public sealed class UninstallDockerProofTests
{
    private const string Data = @"C:\ProgramData\AdaPanel";
    private const string Install = @"C:\Program Files\AdaPanel";

    private static bool Proof(string imagePath)
    {
        var script = ScriptTestHost.ScriptPath("scripts", "uninstall-cleanup.ps1");
        Assert.True(File.Exists(script), script);
        var result = ScriptTestHost.Run(
            $". {ScriptTestHost.PowerShellLiteral(script)} -DefineFunctionsOnly\n" +
            $"Write-Output (Test-AdaServisPanelinKurdugu -ImagePath {ScriptTestHost.PowerShellLiteral(imagePath)} " +
            $"-DataRoot {ScriptTestHost.PowerShellLiteral(Data)} -InstallDir {ScriptTestHost.PowerShellLiteral(Install)})");
        Assert.Equal(0, result.ExitCode);
        return result.StdOut.Trim() == "True";
    }

    [Theory]
    [InlineData(@"""C:\ProgramData\AdaPanel\runtimes\docker\docker\dockerd.exe"" --run-service")]
    [InlineData(@"C:\ProgramData\AdaPanel\runtimes\docker\docker\dockerd.exe --run-service")]
    [InlineData(@"""c:\programdata\adapanel\runtimes\docker\dockerd.exe"" --run-service")]
    public void The_panels_own_docker_is_proven_by_its_path_under_the_panel_folders(string imagePath)
        => Assert.True(Proof(imagePath));

    [Theory]
    [InlineData(@"""C:\Program Files\Docker\Docker\resources\dockerd.exe"" --run-service")]
    [InlineData(@"""C:\ProgramData\AdaPanelEvil\dockerd.exe"" --run-service")]
    [InlineData(@"""C:\ProgramData\AdaPanel\..\Docker\dockerd.exe""")]
    [InlineData("")]
    [InlineData("not an executable path")]
    public void A_docker_the_panel_did_not_install_or_an_unreadable_path_is_not_proof(string imagePath)
        => Assert.False(Proof(imagePath));
}
