using AdaPanel.Core.Common;
using AdaPanel.Core.Dtos.Backup;

namespace AdaPanel.Infrastructure.Backup;

public sealed partial class BackupService
{
    // Ayni anda YALNIZ BIR test geri yukleme (disk ve G/C korumasi); mesgulse 409.
    private static readonly SemaphoreSlim TestRestoreGate = new(1, 1);

    /// <summary>
    /// Yalitilmis TEST geri yukleme: arsivi veri kokunun altindaki gecici <c>restore-test</c> klasorune
    /// acip dogrular ve klasoru siler. Canli site, IIS, veritabani ve posta'ya DOKUNMAZ (hicbir
    /// geri yukleme kodu cagrilmaz). Yerel kopya yoksa uzak kopya indirilip sinanir; sifreli arsiv parola ister.
    /// </summary>
    public async Task<BackupTestRestoreResultDto> TestRestoreAsync(string backupId, string? encryptionPassword,
        CancellationToken cancellationToken = default)
    {
        var record = (await GetBackupsAsync(cancellationToken))
            .FirstOrDefault(item => string.Equals(item.Id, backupId, StringComparison.Ordinal))
            ?? throw new AppException("backup.not_found", 404, 404);
        var localPresent = !string.IsNullOrWhiteSpace(record.Path) && !IsLocalFileMissing(record);
        if (!localPresent && !HasRemoteCopy(record))
        {
            // Yerel kopya da, indirilebilecek uzak kopya da yok: olculmeyen sey "gecti" denmez.
            return new BackupTestRestoreResultDto
            {
                BackupId = record.Id, Name = record.Name, Outcome = "not_tested",
                NotTestedReason = string.IsNullOrWhiteSpace(record.Path) ? "backup.test_restore.remote_only" : "backup.file_missing",
                CleanedUp = true
            };
        }

        if (!await TestRestoreGate.WaitAsync(0, cancellationToken))
            throw new AppException("backup.test_restore_busy", 409, 409);
        try
        {
            var workRoot = fileStore.EnsureDirectory("restore-test");
            BackupTestRestore.CleanupStale(workRoot);
            if (localPresent)
            {
                using var content = await OpenContentAsync(record, encryptionPassword, cancellationToken);
                return await BackupTestRestore.RunAsync(record, content.FilePath, workRoot,
                    BackupTestRestore.DefaultExtractCapBytes, cancellationToken);
            }

            // Yalniz uzak kopya var (Y1): geri yuklemenin kullandigi yoldan GECICI adla indirilir, ozeti
            // kayitla karsilastirilir, sifresi cozulur; is bitince (hata dahil) gecici dosyalar silinir.
            using var remote = await PrepareChainAsync(
                record,
                new BackupChainDto { Links = [new BackupChainLinkDto { BackupId = record.Id, Name = record.Name }] },
                [record], encryptionPassword, cancellationToken);
            return await BackupTestRestore.RunAsync(record, remote.PathFor(record.Id), workRoot,
                BackupTestRestore.DefaultExtractCapBytes, cancellationToken);
        }
        finally { TestRestoreGate.Release(); }
    }
}
