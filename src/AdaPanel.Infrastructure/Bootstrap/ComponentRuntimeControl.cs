using System.Diagnostics;
using AdaPanel.Core.Common;
using AdaPanel.Infrastructure.Support;
using Microsoft.Extensions.Logging;

namespace AdaPanel.Infrastructure.Bootstrap;

/// <summary>Bileşenin servisini/zamanlanmış görevini ve kurulum dizinindeki süreçleri durdurur (kurulum, geri alma ve açılış toparlama ortak kullanır).</summary>
internal static class ComponentRuntimeControl
{
    internal static async Task StopAsync(string serviceName, string installDirectory, ILogger logger, CancellationToken cancellationToken)
    {
        if (!string.IsNullOrWhiteSpace(serviceName))
        {
            // Veritabanı servisleri dosyalar taşınmadan önce verisini yazsın. Durdurma hatası güncellemeyi
            // İPTAL ETMELİ, sürece öldürmeye düşmemeli.
            var stopped = await ProcessRunner.RunPowerShellAsync($$"""
                $ErrorActionPreference = 'Stop'
                $service = Get-Service -Name '{{PowerShellQuoting.Escape(serviceName)}}' -ErrorAction SilentlyContinue
                if ($null -ne $service -and $service.Status -ne 'Stopped') {
                    $service.Stop()
                    $service.WaitForStatus([System.ServiceProcess.ServiceControllerStatus]::Stopped, [TimeSpan]::FromSeconds(30))
                }
                # Görev tabanlı bileşenin Windows servisi yoktur; Get-Service'in bastırılmış "bulunamadı" sonucu
                # powershell.exe'nin çıkış kodu olmamalı.
                exit 0
                """, cancellationToken);
            if (stopped.ExitCode != 0)
                throw new AppException("software.process_failed", 500, 500, "Could not stop component service before replacing its files: " + serviceName);

            // Zamanlanmış görev (Stalwart gibi) varsa durdur ve sil; yoksa sessizce geçer.
            await ProcessRunner.RunAsync("schtasks.exe", $"/End /TN \"{serviceName}\"", cancellationToken: cancellationToken);
            await ProcessRunner.RunAsync("schtasks.exe", $"/Delete /TN \"{serviceName}\" /F", cancellationToken: cancellationToken);
        }

        TryKillProcessesUnder(installDirectory, logger);
    }

    internal static void TryKillProcessesUnder(string directory, ILogger logger)
    {
        if (string.IsNullOrWhiteSpace(directory) || !Directory.Exists(directory)) return;

        var prefix = Path.GetFullPath(directory).TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar;
        foreach (var process in Process.GetProcesses())
        {
            try
            {
                var path = process.MainModule?.FileName;
                if (!string.IsNullOrEmpty(path) && path.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
                {
                    process.Kill(entireProcessTree: true);
                    process.WaitForExit(5000);
                    logger.LogInformation("Stopped process {ProcessName} ({Path}) locking the component directory.", process.ProcessName, path);
                }
            }
            catch
            {
                // Sistem süreçleri / erişim reddi / zaten çıkmış süreçler atlanır.
            }
            finally
            {
                process.Dispose();
            }
        }
    }
}
