using AdaPanel.Core.Interfaces;
using AdaPanel.Infrastructure.Options;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace AdaPanel.Infrastructure.AppStore;

/// <summary>Açılışta yarım kalmış "üstüne kur" işlerini bulur: içerik geri konur ya da yöneticiye klasör yolu bildirilir.</summary>
public sealed class AppInstallRecoveryWorker(
    IOptions<PanelRuntimeOptions> options,
    IServiceScopeFactory scopes,
    ILogger<AppInstallRecoveryWorker> logger) : IHostedService
{
    public async Task StartAsync(CancellationToken cancellationToken)
    {
        try
        {
            var dataRoot = Path.GetFullPath(Environment.ExpandEnvironmentVariables(options.Value.DataRoot));
            foreach (var outcome in AppInstallJournal.RecoverAll(dataRoot, logger).Where(item => item.NeedsAdmin && !item.Entry.AdminNotified))
            {
                try
                {
                    using var scope = scopes.CreateScope();
                    var notifications = scope.ServiceProvider.GetService<INotificationService>();
                    if (notifications is not null)
                    {
                        await notifications.SendEmailAsync("AdaPanel: interrupted app install", outcome.Message, cancellationToken);
                        AppInstallJournal.MarkNotified(dataRoot, outcome.Entry);
                    }
                }
                catch (Exception exception) when (exception is not OperationCanceledException)
                {
                    logger.LogWarning(exception, "Admin warning for an interrupted app install could not be sent; it is in the log and will be retried at next start.");
                }
            }
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            logger.LogError(exception, "Interrupted app install recovery failed.");
        }

        try
        {
            var root = Path.GetFullPath(Environment.ExpandEnvironmentVariables(options.Value.DataRoot));
            AppInstallJournal.CleanOld(root, DateTime.UtcNow, 30, logger);
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            logger.LogWarning(exception, "App install copy retention failed.");
        }
    }

    public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;
}
