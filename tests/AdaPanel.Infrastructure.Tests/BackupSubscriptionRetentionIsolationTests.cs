using AdaPanel.Core.Dtos.Backup;
using AdaPanel.Infrastructure.Backup;
using Xunit;

namespace AdaPanel.Infrastructure.Tests;

/// <summary>
/// H1 madde 2: sunucu geneli saklama süresi abonelik yedeklerine (sahipsiz olanlar dahil) dokunmaz;
/// abonelik yedeğini yalnız aboneliğin kendi kuralı siler. Elle/site yedeği ve zincir korunur.
/// </summary>
public sealed class BackupSubscriptionRetentionIsolationTests
{
    [Fact]
    public async Task GlobalRetention_NeverDeletesSubscriptionBackups_EvenOrphanedOnes()
    {
        using var area = new BulutAlani();
        var owner = Guid.NewGuid().ToString("N");
        var sub = Record(area, "sub-old", 400, "subscription", owner);
        var orphan = Record(area, "orphan-old", 400, "subscription", Guid.NewGuid().ToString("N"));
        var site = Record(area, "site-old", 400, "site", "");
        await area.KayitlariYazAsync(sub, orphan, site);
        var service = area.ServisKur(new SahteBulut());

        var result = await service.PruneAsync(14, cancellationToken: area.Iptal);

        Assert.Equal(1, result.Removed);
        Assert.True(File.Exists(sub.Path));
        Assert.True(File.Exists(orphan.Path));
        Assert.False(File.Exists(site.Path));
        var left = (await service.GetBackupsAsync(area.Iptal)).Select(item => item.Id).OrderBy(id => id).ToArray();
        Assert.Equal(["orphan-old", "sub-old"], left);
    }

    [Fact]
    public async Task SubscriptionOwnRule_StillDeletesItsExpiredBackup_ZeroMeansForever()
    {
        using var area = new BulutAlani();
        var owner = Guid.NewGuid();
        var sub = Record(area, "sub-old", 400, "subscription", owner.ToString("N"));
        await area.KayitlariYazAsync(sub);
        var service = area.ServisKur(new SahteBulut());

        Assert.Equal(0, (await service.PruneSubscriptionAsync(owner, 0, 0, cancellationToken: area.Iptal)).Removed);
        Assert.True(File.Exists(sub.Path));
        Assert.Equal(1, (await service.PruneSubscriptionAsync(owner, 14, 0, cancellationToken: area.Iptal)).Removed);
        Assert.False(File.Exists(sub.Path));
    }

    [Fact]
    public async Task GlobalRetention_KeepsManualChainWhole_WhenOnlyBaseIsOld()
    {
        using var area = new BulutAlani();
        var full = Record(area, "full", 40, "site", "");
        var delta = Record(area, "delta", 1, "site", "");
        full.ChainId = delta.ChainId = "chain";
        delta.ChainIndex = 1;
        delta.BackupMode = "incremental";
        delta.BaseBackupId = full.Id;
        await area.KayitlariYazAsync(full, delta);
        var service = area.ServisKur(new SahteBulut());

        Assert.Equal(0, (await service.PruneAsync(14, cancellationToken: area.Iptal)).Removed);
        Assert.True(File.Exists(full.Path));
        Assert.True(File.Exists(delta.Path));
    }

    private static BackupRecordDto Record(BulutAlani area, string id, int daysOld, string type, string owner)
    {
        var path = Path.Combine(area.Kok, id + ".zip");
        File.WriteAllText(path, "owned backup");
        return new BackupRecordDto
        {
            Id = id, Name = id + ".zip", Path = path, Format = "zip", Type = type,
            Source = type == "subscription" ? owner : "site", SubscriptionUserId = owner,
            Status = "created", IntegrityState = BackupIntegrity.Sound, CreatedAtUtc = DateTime.UtcNow.AddDays(-daysOld),
            IncludedComponents = [new() { Kind = "files", Source = "site" }],
            IncludedDatabases = [new() { Engine = "mysql", DatabaseName = "shop" }]
        };
    }
}
