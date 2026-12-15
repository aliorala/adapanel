using AdaPanel.Core.Dtos.Backup;
using AdaPanel.Infrastructure.Backup;
using Xunit;

namespace AdaPanel.Infrastructure.Tests;

/// <summary>Madde 24: geri yukleme arsivi bozmaz; kaydin "saglikli yedek" sayilmasi degismemeli.</summary>
public sealed class BackupRestoreHealthTests
{
    [Fact]
    public async Task RestoringARecordKeepsItsArchiveStatusAndItStaysACompleteBackup()
    {
        using var alan = new BulutAlani();
        var servis = alan.ServisKur(new SahteBulut());
        var kayit = await servis.BackupSiteAsync(new BackupSiteRequest
        {
            SiteName = BulutAlani.Site, IncludeFiles = true, IncludeConfig = false, TargetType = "local"
        }, alan.Iptal);
        var onceTam = BackupReplacementPolicy.HasCompleteContent(kayit);
        var onceDurum = kayit.Status;

        var sonuc = await servis.RestoreAsync(new RestoreBackupRequest { BackupId = kayit.Id }, alan.Iptal);

        Assert.Equal("restored", sonuc.Status);
        Assert.Equal(onceDurum, sonuc.StatusBeforeRestore);
        Assert.Equal(onceDurum, BackupReplacementPolicy.ArchiveStatus(sonuc));
        Assert.Equal(onceTam, BackupReplacementPolicy.HasCompleteContent(sonuc));
        // Ikinci geri yukleme arsiv durumunu "restored" ile EZMEZ.
        await Task.Delay(1500, alan.Iptal);
        var ikinci = await servis.RestoreAsync(new RestoreBackupRequest { BackupId = kayit.Id }, alan.Iptal);
        Assert.Equal(onceDurum, ikinci.StatusBeforeRestore);
    }

    [Fact]
    public void ARestoredRecordWithoutTheOldStatusIsStillNotAssumedHealthy()
    {
        var eski = new BackupRecordDto { Id = "x", Status = "restored", IntegrityState = BackupIntegrity.Sound };
        Assert.False(BackupReplacementPolicy.HasCompleteContent(eski));
        var hatali = new BackupRecordDto
        {
            Id = "y", Status = "restored_with_errors", StatusBeforeRestore = "created_with_errors",
            IntegrityState = BackupIntegrity.Sound
        };
        Assert.False(BackupReplacementPolicy.HasCompleteContent(hatali));
    }

    // Denetim 1/4: geri yukleme uyarilari silince UYARILI (eksik) arsiv "tam" gorunmesin.
    [Fact]
    public void ARestoredRecordWhoseArchiveHadWarningsIsNotComplete_AndUnknownWarningsAreNotAssumedEmpty()
    {
        BackupRecordDto Kayit(List<BackupRestoreWarningDto>? once) => new()
        {
            Id = "z", Status = "restored", StatusBeforeRestore = "created", IntegrityState = BackupIntegrity.Sound,
            Warnings = [], WarningsBeforeRestore = once
        };

        Assert.True(BackupReplacementPolicy.HasCompleteContent(Kayit([])));
        Assert.True(BackupReplacementPolicy.HasCompleteContent(Kayit([new BackupRestoreWarningDto { MessageKey = "backup.remote_upload_failed" }])));
        Assert.False(BackupReplacementPolicy.HasCompleteContent(Kayit([new BackupRestoreWarningDto { MessageKey = "backup.site_unavailable" }])));
        Assert.False(BackupReplacementPolicy.HasCompleteContent(Kayit(null)));
    }

    [Fact]
    public async Task RestoringStoresTheArchiveWarningsBeforeTheyAreReset()
    {
        using var alan = new BulutAlani();
        var servis = alan.ServisKur(new SahteBulut());
        var kayit = await servis.BackupSiteAsync(new BackupSiteRequest
        {
            SiteName = BulutAlani.Site, IncludeFiles = true, IncludeConfig = false, TargetType = "local"
        }, alan.Iptal);

        var sonuc = await servis.RestoreAsync(new RestoreBackupRequest { BackupId = kayit.Id }, alan.Iptal);

        Assert.NotNull(sonuc.WarningsBeforeRestore);
    }
}
