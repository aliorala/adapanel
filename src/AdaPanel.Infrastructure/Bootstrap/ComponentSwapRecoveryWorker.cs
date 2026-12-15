using AdaPanel.Core.Enums;
using AdaPanel.Core.Interfaces;
using AdaPanel.Data.Persistence;
using AdaPanel.Infrastructure.Nginx;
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

    private sealed class Lease(params IDisposable?[] parts) : IDisposable
    {
        public void Dispose() { foreach (var part in parts.Reverse()) part?.Dispose(); }
    }

    internal async Task RecoverAsync(
        CancellationToken stoppingToken,
        Func<string, bool, CancellationToken, Task>? repair = null,
        IComponentRuntimeOps? runtime = null)
    {
        var dataRoot = Environment.ExpandEnvironmentVariables(runtimeOptions.Value.DataRoot);
        var swapRoot = Path.Combine(dataRoot, "config", "component-swaps");

        // Dosyaları geri taşıyan kısım bileşen kilidini (Nginx'te kendi kilidini de) alır: kurulum/kaldırma ile çakışmasın.
        IDisposable? Acquire(string id)
            => new Lease(NginxLifecycle.EnterForComponentAsync(id, stoppingToken).GetAwaiter().GetResult(),
                ComponentBootstrapper.EnterComponentAsync(id, stoppingToken).GetAwaiter().GetResult());

        var removalResults = ComponentStatePreservation.RecoverJournals(Path.Combine(dataRoot, "config", "component-removals"), Acquire);
        var results = ComponentSwap.RecoverAll(
            swapRoot,
            state => (runtime ?? new WindowsComponentRuntimeOps(null!, logger)).StopAsync(state.ServiceName, state.InstallDirectory, stoppingToken).GetAwaiter().GetResult(),
            Acquire);
        if (removalResults.Count == 0 && results.Count == 0) return;

        using var scope = scopeFactory.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AdaPanelDbContext>();
        var audit = scope.ServiceProvider.GetRequiredService<IAuditService>();
        var bootstrapper = repair is null ? scope.ServiceProvider.GetRequiredService<IComponentBootstrapper>() as ComponentBootstrapper : null;

        foreach (var (journal, componentId, restored, message) in removalResults)
        {
            var text = message;
            if (restored)
            {
                // Kaldırma yarıda ölmüştü: veri geri kondu ama servis/program yarım silinmiş olabilir. Kayıt "Kurulu" KALMAZ.
                var removalRow = await db.InstalledComponents.FirstOrDefaultAsync(item => item.ComponentId == componentId, stoppingToken);
                if (removalRow is not null)
                {
                    text += " The removal was interrupted, so the component is marked as needing attention: reinstall it from the Software page (the kept data is reused).";
                    removalRow.Status = ComponentInstallStatus.Failed;
                    removalRow.LastError = text;
                    removalRow.UpdatedAtUtc = DateTime.UtcNow;
                    await db.SaveChangesAsync(stoppingToken);
                }
            }

            if (restored) logger.LogWarning("{Message}", text); else logger.LogError("{Message} ({Journal})", text, journal);
            await audit.WriteAsync(restored ? "software.remove.recovered" : "software.remove.recovery_failed", "software", text, null, null, stoppingToken);
        }

        foreach (var result in results)
        {
            var failed = result.Outcome == ComponentSwap.RecoveryOutcome.Failed;
            var message = result.Message;
            var row = await db.InstalledComponents.FirstOrDefaultAsync(item => item.ComponentId == result.ComponentId, stoppingToken);
            var needsRepair = (result.Outcome == ComponentSwap.RecoveryOutcome.RolledBack && result.RuntimeNeedsRepair) || result.InPlaceRepair;

            if (needsRepair && !result.InPlaceRepair && (row is null || !Directory.Exists(result.InstallDirectory) || !ComponentBootstrapper.HasProgramFiles(result.ComponentId, result.InstallDirectory)))
            {
                // Geri konacak kurulum yok (başarısız ilk kurulum): servis geri getirilecek bir şey de yok.
                ComponentSwap.CompleteRecovery(swapRoot, result.ComponentId);
            }
            else if (needsRepair && row is null)
            {
                // Kayıt yok ve taşıma yarım: günlük ve .previous KALIR (sonraki açılışta yeniden denenir); yalnız raporlanır.
            }
            else if (needsRepair && result.InPlaceRepair && !ComponentBootstrapper.HasProgramFiles(result.ComponentId, result.InstallDirectory))
            {
                // B3: kilit yüzünden geri alma yapılamadı VE yerindeki klasörde program yok: ölçülecek/başlatılacak bir şey yok.
                // Eskiden bu yol kaydı "Installed" yazıyordu; kayıt Failed olur, günlük KALIR (sonraki açılışta yeniden denenir).
                failed = true;
                message += " The folder in place has no program files, so no service could be restored or measured; the record is NOT marked installed.";
                row!.Status = ComponentInstallStatus.Failed;
                row.LastError = message;
                row.UpdatedAtUtc = DateTime.UtcNow;
                await db.SaveChangesAsync(stoppingToken);
            }
            else if (needsRepair)
            {
                try
                {
                    await (repair ?? bootstrapper!.RepairAfterInterruptedUpdateAsync)(result.ComponentId, result.ServiceWasRunning, stoppingToken);
                    if (result.InPlaceRepair)
                    {
                        // Geri alma kilit yüzünden yapılamadı: yerindeki sürüm çalışıyor, günlük sonraki açılışta yeniden dener.
                        message += " The version in place was restarted and measured.";
                        row!.Status = ComponentInstallStatus.Installed;
                        row.LastError = message;
                    }
                    else
                    {
                        ComponentSwap.CompleteRecovery(swapRoot, result.ComponentId);
                        message += result.ServiceWasRunning
                            ? " The previous version was restarted and its health was measured."
                            : " The previous version was left stopped, as it was before the update.";
                        failed = false;
                        row!.Status = ComponentInstallStatus.Installed;
                        row.LastError = string.Empty;
                    }

                    row.UpdatedAtUtc = DateTime.UtcNow;
                    await db.SaveChangesAsync(stoppingToken);
                }
                catch (Exception exception) when (exception is not OperationCanceledException)
                {
                    failed = true;
                    // Günlük KALIR: sonraki açılış dosyaları ikinci kez taşımadan servisi geri getirmeyi sürdürür.
                    message += $" Files were put back, but the service could not be verified: {exception.Message}";
                    row!.Status = ComponentInstallStatus.Failed;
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
