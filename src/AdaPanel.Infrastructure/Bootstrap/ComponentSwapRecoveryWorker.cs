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
/// Panel açılırken yarım kalmış bileşen işlemlerini toparlar: kenara alınan veri yerine konur; yarım güncellemede
/// eski klasör geri gelir, SERVİS yeniden kaydedilip başlatılır ve sağlığı ölçülür. Toparlanamayan durum bileşen
/// kaydına ve denetim günlüğüne AÇIKÇA yazılır. Sağlam bileşen "Failed" yapılmaz.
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
            await RecoverAsync(stoppingToken);
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
        }
        catch (Exception exception)
        {
            logger.LogError(exception, "Component recovery could not run; interrupted operations stay in config/component-swaps and config/component-removals.");
        }
    }

    internal async Task RecoverAsync(
        CancellationToken stoppingToken,
        Func<string, CancellationToken, Task>? repair = null,
        Action<ComponentSwap.JournalState>? stopRuntime = null)
    {
        var dataRoot = Environment.ExpandEnvironmentVariables(runtimeOptions.Value.DataRoot);
        var removalResults = ComponentStatePreservation.RecoverJournals(Path.Combine(dataRoot, "config", "component-removals"));
        var results = ComponentSwap.RecoverAll(
            Path.Combine(dataRoot, "config", "component-swaps"),
            stopRuntime ?? (state => ComponentRuntimeControl.StopAsync(state.ServiceName, state.InstallDirectory, logger, stoppingToken).GetAwaiter().GetResult()));
        if (removalResults.Count == 0 && results.Count == 0) return;

        using var scope = scopeFactory.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AdaPanelDbContext>();
        var audit = scope.ServiceProvider.GetRequiredService<IAuditService>();
        var bootstrapper = repair is null ? scope.ServiceProvider.GetRequiredService<IComponentBootstrapper>() as ComponentBootstrapper : null;

        foreach (var (journal, restored, message) in removalResults)
        {
            if (restored) logger.LogWarning("{Message}", message); else logger.LogError("{Message} ({Journal})", message, journal);
            await audit.WriteAsync(restored ? "software.remove.recovered" : "software.remove.recovery_failed", "software", message, null, null, stoppingToken);
        }

        foreach (var result in results)
        {
            var failed = result.Outcome == ComponentSwap.RecoveryOutcome.Failed;
            var message = result.Message;
            var row = await db.InstalledComponents.FirstOrDefaultAsync(item => item.ComponentId == result.ComponentId, stoppingToken);

            if (result.Outcome == ComponentSwap.RecoveryOutcome.RolledBack && result.RuntimeNeedsRepair &&
                row is not null && (repair is not null || bootstrapper is not null) && Directory.Exists(result.InstallDirectory))
            {
                // Eski klasör geri geldi; servis/görev yeni sürüm için silinmiş ya da yeniden yazılmış olabilir.
                try
                {
                    await (repair ?? bootstrapper!.RepairAfterInterruptedUpdateAsync)(result.ComponentId, stoppingToken);
                    message += " The previous version was restarted and its health was measured.";
                    if (row.Status != ComponentInstallStatus.Installed || row.LastError.Length > 0)
                    {
                        row.Status = ComponentInstallStatus.Installed;
                        row.LastError = string.Empty;
                        row.UpdatedAtUtc = DateTime.UtcNow;
                        await db.SaveChangesAsync(stoppingToken);
                    }
                }
                catch (Exception exception) when (exception is not OperationCanceledException)
                {
                    failed = true;
                    message += $" The previous version could not be restarted or measured: {exception.Message}";
                    row.Status = ComponentInstallStatus.Failed;
                    row.LastError = message;
                    row.UpdatedAtUtc = DateTime.UtcNow;
                    await db.SaveChangesAsync(stoppingToken);
                }
            }
            else if (failed && row is not null)
            {
                row.Status = ComponentInstallStatus.Failed;
                row.LastError = message;
                row.UpdatedAtUtc = DateTime.UtcNow;
                await db.SaveChangesAsync(stoppingToken);
            }

            if (failed) logger.LogError("Component {ComponentId}: {Message}", result.ComponentId, message);
            else logger.LogWarning("Component {ComponentId}: {Message}", result.ComponentId, message);
            await audit.WriteAsync(
                failed ? "software.update.recovery_failed" : "software.update.recovered",
                "software", $"Component '{result.ComponentId}': {message}", null, null, stoppingToken);
        }
    }
}
