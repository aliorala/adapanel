using System.Diagnostics;
using AdaPanel.Core.Common;
using AdaPanel.Infrastructure.Support;
using Microsoft.Extensions.Logging;

namespace AdaPanel.Infrastructure.Bootstrap;

/// <summary>Bileşenin servisini/zamanlanmış görevini ve kurulum dizinindeki süreçleri durdurur (kurulum, geri alma ve açılış toparlama ortak kullanır).</summary>
internal static class ComponentRuntimeControl
{
    internal static async Task StopAsync(string serviceName, string installDirectory, ILogger logger, CancellationToken cancellationToken, bool deleteTask = true)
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

            // Zamanlanmış görev (Stalwart gibi) varsa durdurulur; yoksa sessizce geçer. Silme yalnız istenirse yapılır:
            // bilerek kapalı bir bileşenin görevi (ve yedek geri yüklemenin "schtasks /Run" yolu) silinmemelidir.
            await ProcessRunner.RunAsync("schtasks.exe", $"/End /TN \"{serviceName}\"", cancellationToken: cancellationToken);
            if (deleteTask)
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

/// <summary>Unknown = durum OKUNAMADI (Missing değildir: yeniden kayıt yapılmaz, hata verilir).</summary>
internal enum RuntimeState { Missing, Stopped, Running, Transitioning, Unknown }

/// <summary>
/// Servis/görev işlemlerinin TEK arayüzü. Kurtarma ve geri alma akışları buradan geçer; testler gerçek sc.exe/schtasks yerine
/// sahte bir uygulama verir ve A-D engellerini gerçek akışla sınar.
/// </summary>
internal interface IComponentRuntimeOps
{
    Task StopAsync(string serviceName, string installDirectory, CancellationToken cancellationToken);
    /// <summary>Servisi/görevi durdurur ama zamanlanmış görev kaydını SİLMEZ (bilerek kapalı tutulan bileşen için).</summary>
    Task StopKeepingRegistrationAsync(string serviceName, string installDirectory, CancellationToken cancellationToken);
    Task<RuntimeState> GetStateAsync(string serviceName, CancellationToken cancellationToken);
    /// <summary>YALNIZ Windows servisinin durumu (görevler dikkate alınmaz): Missing = böyle bir servis yok.</summary>
    Task<RuntimeState> GetServiceStateAsync(string serviceName, CancellationToken cancellationToken);
    /// <summary>Windows SERVİSİ "Stopped" olana kadar bekler (görev tabanlı bileşenler beklenmez). Süre dolarsa false (kayda DOKUNULMAZ).</summary>
    Task<bool> WaitStoppedAsync(string serviceName, TimeSpan timeout, CancellationToken cancellationToken);
    /// <summary>VAR OLAN servis/görev kaydını başlatır (kaydı silmez, yeniden oluşturmaz).</summary>
    Task StartExistingAsync(string serviceName, CancellationToken cancellationToken);
    /// <summary>Kaydı yeniden oluşturur ve başlatır (kurulum sonrası adımlar). Yalnız kayıt gerçekten yoksa kullanılır.</summary>
    Task RegisterAsync(Core.Dtos.Components.ComponentManifestItemDto component, string installDirectory, string password, CancellationToken cancellationToken);
    /// <summary>Sağlığı ölçer; ölçülemezse istisna atar. <paramref name="strict"/>: Stalwart yönetim portu da zorunlu.</summary>
    Task MeasureAsync(Core.Dtos.Components.ComponentManifestItemDto component, string installDirectory, string password, bool strict, CancellationToken cancellationToken);
}

internal sealed class WindowsComponentRuntimeOps(ComponentBootstrapper owner, ILogger logger) : IComponentRuntimeOps
{
    public Task StopAsync(string serviceName, string installDirectory, CancellationToken cancellationToken)
        => ComponentRuntimeControl.StopAsync(serviceName, installDirectory, logger, cancellationToken);

    public Task StopKeepingRegistrationAsync(string serviceName, string installDirectory, CancellationToken cancellationToken)
        => ComponentRuntimeControl.StopAsync(serviceName, installDirectory, logger, cancellationToken, deleteTask: false);

    public Task<RuntimeState> GetStateAsync(string serviceName, CancellationToken cancellationToken)
        => ReadStateAsync(serviceName, includeTask: true, cancellationToken);

    public Task<RuntimeState> GetServiceStateAsync(string serviceName, CancellationToken cancellationToken)
        => ReadStateAsync(serviceName, includeTask: false, cancellationToken);

    /// <summary>YALNIZ OKUR. "Bulunamadı" (ObjectNotFound) Missing'dir; okunamayan her şey Unknown'dur.</summary>
    private static async Task<RuntimeState> ReadStateAsync(string serviceName, bool includeTask, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(serviceName)) return RuntimeState.Missing;
        var name = PowerShellQuoting.Escape(serviceName);
        var taskPart = includeTask ? $$"""
            try {
                $t = Get-ScheduledTask -TaskName '{{name}}' -ErrorAction Stop
                if ($t.State -eq 'Running') { 'STATE:Running' } else { 'STATE:Stopped' }
                exit 0
            } catch {
                if ($_.CategoryInfo.Category -ne 'ObjectNotFound') { 'STATE:Unknown'; exit 0 }
            }
            """ : string.Empty;
        var result = await ProcessRunner.RunPowerShellAsync($$"""
            $ErrorActionPreference = 'Stop'
            try {
                $s = Get-Service -Name '{{name}}' -ErrorAction Stop
                if ($s.Status -eq 'Running') { 'STATE:Running' } elseif ($s.Status -eq 'Stopped') { 'STATE:Stopped' } else { 'STATE:Transitioning' }
                exit 0
            } catch {
                if ($_.CategoryInfo.Category -ne 'ObjectNotFound') { 'STATE:Unknown'; exit 0 }
            }
            {{taskPart}}
            'STATE:Missing'
            exit 0
            """, cancellationToken);
        if (!result.Success) return RuntimeState.Unknown;
        var text = result.StandardOutput;
        return text.Contains("STATE:Running", StringComparison.Ordinal) ? RuntimeState.Running
            : text.Contains("STATE:Transitioning", StringComparison.Ordinal) ? RuntimeState.Transitioning
            : text.Contains("STATE:Stopped", StringComparison.Ordinal) ? RuntimeState.Stopped
            : text.Contains("STATE:Missing", StringComparison.Ordinal) ? RuntimeState.Missing
            : RuntimeState.Unknown;
    }

    public async Task<bool> WaitStoppedAsync(string serviceName, TimeSpan timeout, CancellationToken cancellationToken)
    {
        var until = DateTime.UtcNow + timeout;
        while (true)
        {
            var state = await GetServiceStateAsync(serviceName, cancellationToken);
            if (state is RuntimeState.Stopped or RuntimeState.Missing) return true;
            if (DateTime.UtcNow >= until) return false;
            await Task.Delay(TimeSpan.FromSeconds(2), cancellationToken);
        }
    }

    public async Task StartExistingAsync(string serviceName, CancellationToken cancellationToken)
    {
        var service = await ProcessRunner.RunAsync("sc.exe", $"start \"{serviceName}\"", cancellationToken: cancellationToken);
        if (service.Success) return;
        var task = await ProcessRunner.RunAsync("schtasks.exe", $"/Run /TN \"{serviceName}\"", cancellationToken: cancellationToken);
        if (!task.Success)
            throw new AppException("software.process_failed", 500, 500, $"Could not start the existing registration of '{serviceName}'.");
    }

    public Task RegisterAsync(Core.Dtos.Components.ComponentManifestItemDto component, string installDirectory, string password, CancellationToken cancellationToken)
        => owner.RegisterPostInstallAsync(component, installDirectory, password, cancellationToken);

    public Task MeasureAsync(Core.Dtos.Components.ComponentManifestItemDto component, string installDirectory, string password, bool strict, CancellationToken cancellationToken)
        => owner.MeasureRuntimeAsync(component, installDirectory, password, strict, cancellationToken);
}
