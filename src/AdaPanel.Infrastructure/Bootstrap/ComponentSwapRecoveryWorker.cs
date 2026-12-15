using AdaPanel.Core.Enums;
using AdaPanel.Core.Interfaces;
using AdaPanel.Data.Persistence;
using AdaPanel.Infrastructure.Options;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace AdaPanel.Infrastructure.Bootstrap;

/// <summary>
/// Panel açılırken yarım kalmış bileşen güncellemelerini toparlar: eski klasör ve veri geri gelir; geri gelemeyen
/// durum bileşen kaydına ve denetim günlüğüne AÇIKÇA yazılır (sessizce yarım bırakılmaz).
/// </summary>
internal sealed class ComponentSwapRecoveryWorker(
    IServiceScopeFactory scopeFactory,
    IOptions<PanelRuntimeOptions> runtimeOptions,
    ILogger<ComponentSwapRecoveryWorker> logger) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        try
        {
            await Task.Yield();
            var journalRoot = Path.Combine(
                Environment.ExpandEnvironmentVariables(runtimeOptions.Value.DataRoot), "config", "component-swaps");
            var results = ComponentSwap.RecoverAll(journalRoot);
            if (results.Count == 0) return;

            using var scope = scopeFactory.CreateScope();
            var db = scope.ServiceProvider.GetRequiredService<AdaPanelDbContext>();
            var audit = scope.ServiceProvider.GetRequiredService<IAuditService>();
            foreach (var result in results)
            {
                var failed = result.Outcome == ComponentSwap.RecoveryOutcome.Failed;
                if (failed) logger.LogError("Component {ComponentId}: {Message}", result.ComponentId, result.Message);
                else logger.LogWarning("Component {ComponentId}: {Message}", result.ComponentId, result.Message);

                if (result.Outcome != ComponentSwap.RecoveryOutcome.Finalized || failed)
                {
                    var row = await db.InstalledComponents
                        .FirstOrDefaultAsync(item => item.ComponentId == result.ComponentId, stoppingToken);
                    if (row is not null)
                    {
                        // Dosyalar geri gelse de servis kaydı/görev yarım kalmış olabilir: "çalışıyor" denemez.
                        row.Status = ComponentInstallStatus.Failed;
                        row.LastError = result.RuntimeNeedsRepair
                            ? result.Message + " Reinstall the component from the Software page to re-register its service; your data is kept."
                            : result.Message;
                        row.UpdatedAtUtc = DateTime.UtcNow;
                        await db.SaveChangesAsync(stoppingToken);
                    }
                }

                await audit.WriteAsync(
                    failed ? "software.update.recovery_failed" : "software.update.recovered",
                    "software",
                    $"Component '{result.ComponentId}': {result.Message}",
                    null,
                    null,
                    stoppingToken);
            }
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
        }
        catch (Exception exception)
        {
            logger.LogError(exception, "Component update recovery could not run; interrupted updates stay in config/component-swaps.");
        }
    }
}
