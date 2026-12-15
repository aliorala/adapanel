using System.Net;
using AdaPanel.Core.Dtos.Backup;
using AdaPanel.Infrastructure.Backup;
using Xunit;

namespace AdaPanel.Infrastructure.Tests;

/// <summary>
/// H1 madde 3 ve 4: tek nesne adresinde yedekler birbirinin üstüne yazılır ve bu SÖYLENİR; ayrı ad
/// mümkünse her yedek kendi adıyla gider; "bağlantıyı test et" yedeğin adına ASLA yazmaz.
/// </summary>
public sealed class BackupRemoteSingleObjectTests
{
    [Theory]
    [InlineData("http", "https://depo.example.test/yukle/{file}", "", false)]
    [InlineData("http", "https://depo.example.test/yukle/", "", false)]
    [InlineData("http", "https://depo.example.test/yukle/yedek", "", true)]
    [InlineData("http", "https://depo.example.test/yukle/yedek.zip", "", true)]
    [InlineData("s3", "https://kova.s3.example.test/yedek.zip?X-Amz-Signature=abc", "", true)]
    [InlineData("s3", "https://s3.example.test/kova/yedekler", "ANAHTAR", false)]
    [InlineData("s3", "https://s3.example.test/kova/yedek.zip", "ANAHTAR", true)]
    [InlineData("webdav", "https://dav.example.test/yedekler", "u", false)]
    [InlineData("webdav", "https://dav.example.test/yedekler/tek.zip", "u", true)]
    [InlineData("ftp", "ftp://ftp.example.test/yedekler", "u", false)]
    public void SingleObjectRule_FollowsTheAddress(string type, string url, string user, bool expected) =>
        Assert.Equal(expected, BackupRemoteAddress.IsSingleObject(type, url, user));

    [Theory]
    [InlineData("https://depo.example.test/yukle/{file}")]
    [InlineData("https://depo.example.test/yukle/")]
    public async Task Http_target_with_placeholder_or_folder_writes_every_backup_under_its_own_name(string url)
    {
        using var alan = new BulutAlani();
        var bulut = new SahteBulut();
        var servis = alan.ServisKur(bulut);

        var first = await servis.BackupSiteAsync(Istek("http", url), alan.Iptal);
        var second = await servis.BackupSiteAsync(Istek("http", url), alan.Iptal);

        var puts = bulut.Istekler.Where(item => item.Method == "PUT").Select(item => item.Url).ToArray();
        Assert.Equal(2, puts.Length);
        Assert.NotEqual(puts[0], puts[1]);
        Assert.Contains(Uri.EscapeDataString(first.Name), puts[0], StringComparison.Ordinal);
        Assert.Contains(Uri.EscapeDataString(second.Name), puts[1], StringComparison.Ordinal);
        Assert.NotEqual(first.RemoteUri, second.RemoteUri);
        var records = await servis.GetBackupsAsync(alan.Iptal);
        Assert.All(records, record => Assert.NotEqual(BackupPresence.Missing, record.RemoteState));
    }

    [Theory]
    [InlineData("http", "https://depo.example.test/yukle/yedek", "")]
    [InlineData("s3", "https://kova.s3.example.test/yedek.zip?X-Amz-Signature=abc", "")]
    public async Task SingleObject_second_backup_overwrites_and_the_first_record_no_longer_claims_a_remote_copy(
        string type, string url, string user)
    {
        using var alan = new BulutAlani();
        var bulut = new SahteBulut();
        var servis = alan.ServisKur(bulut);

        var first = await servis.BackupSiteAsync(Istek(type, url, user), alan.Iptal);
        var second = await servis.BackupSiteAsync(Istek(type, url, user), alan.Iptal);

        Assert.Equal(first.RemoteUri, second.RemoteUri);
        var records = (await servis.GetBackupsAsync(alan.Iptal)).ToDictionary(record => record.Id);
        Assert.Equal(BackupPresence.Missing, records[first.Id].RemoteState);
        Assert.True(records[first.Id].RemoteMissing);
        Assert.Contains(records[first.Id].Warnings, warning => warning.MessageKey == "backup.remote_overwritten");
        Assert.NotEqual(BackupPresence.Missing, records[second.Id].RemoteState);
    }

    [Fact]
    public async Task Deleting_the_overwritten_record_never_deletes_the_newer_backups_remote_object()
    {
        using var alan = new BulutAlani();
        var url = "https://depo.example.test/yukle/yedek";
        await alan.UzakHedefiYazAsync("http", url, "", "");
        var bulut = new SahteBulut();
        var servis = alan.ServisKur(bulut);
        var first = await servis.BackupSiteAsync(Istek("http", url), alan.Iptal);
        await servis.BackupSiteAsync(Istek("http", url), alan.Iptal);

        await servis.DeleteBackupAsync(first.Id, alan.Iptal);

        Assert.DoesNotContain(bulut.Istekler, item => item.Method == "DELETE");
    }

    [Theory]
    [InlineData("http", "https://depo.example.test/yukle/yedek", "")]
    [InlineData("s3", "https://kova.s3.example.test/yedek.zip?X-Amz-Signature=abc", "")]
    [InlineData("webdav", "https://dav.example.test/yedekler/tek.zip", "u")]
    public async Task Connection_test_never_writes_to_a_single_object_address(string type, string url, string user)
    {
        using var alan = new BulutAlani();
        var bulut = new SahteBulut { VarsayilanDurum = HttpStatusCode.Forbidden };

        var result = await alan.ServisKur(bulut).TestRemoteTargetAsync(new BackupRemoteTestRequest
        {
            TargetType = type, RemoteUrl = url, RemoteUserName = user, RemotePassword = "p"
        }, alan.Iptal);

        Assert.DoesNotContain(bulut.Istekler, item => item.Method is "PUT" or "POST" or "DELETE");
        Assert.NotEqual("backup.remote_test.ok", result.Message);
        Assert.Contains("write=not_attempted", result.Details, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("http", "https://depo.example.test/yukle/", "")]
    [InlineData("webdav", "https://dav.example.test/yedekler", "u")]
    [InlineData("s3", "https://s3.example.test/kova/yedekler", "ANAHTAR")]
    public async Task Connection_test_uses_a_unique_name_and_deletes_it_afterwards(string type, string url, string user)
    {
        using var alan = new BulutAlani();
        var bulut = new SahteBulut { VarsayilanDurum = HttpStatusCode.OK };

        var result = await alan.ServisKur(bulut).TestRemoteTargetAsync(new BackupRemoteTestRequest
        {
            TargetType = type, RemoteUrl = url, RemoteUserName = user, RemotePassword = "gizli-anahtar-1234567890"
        }, alan.Iptal);

        Assert.True(result.Success, result.Details);
        Assert.Equal("backup.remote_test.ok", result.Message);
        var put = Assert.Single(bulut.Istekler, item => item.Method == "PUT");
        var delete = Assert.Single(bulut.Istekler, item => item.Method == "DELETE");
        Assert.Equal(put.Url, delete.Url);
        Assert.Contains("adapanel-connection-test-", put.Url, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Connection_test_reports_a_left_over_test_file_instead_of_plain_success()
    {
        using var alan = new BulutAlani();
        var bulut = new SahteBulut().Yanit("DELETE", "adapanel-connection-test-", HttpStatusCode.Forbidden);

        var result = await alan.ServisKur(bulut).TestRemoteTargetAsync(new BackupRemoteTestRequest
        {
            TargetType = "webdav", RemoteUrl = "https://dav.example.test/yedekler", RemoteUserName = "u", RemotePassword = "p"
        }, alan.Iptal);

        Assert.True(result.Success);
        Assert.Equal("backup.remote_test.ok_cleanup_failed", result.Message);
        Assert.Contains("cleanup=failed", result.Details, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Same_path_with_different_query_is_not_reported_as_overwritten()
    {
        using var alan = new BulutAlani();
        var bulut = new SahteBulut();
        var servis = alan.ServisKur(bulut);

        var a = await servis.BackupSiteAsync(Istek("http", "https://depo.example.test/yukle/yedek?user=a"), alan.Iptal);
        var b = await servis.BackupSiteAsync(Istek("http", "https://depo.example.test/yukle/yedek?user=b"), alan.Iptal);

        var records = (await servis.GetBackupsAsync(alan.Iptal)).ToDictionary(record => record.Id);
        Assert.NotEqual(BackupPresence.Missing, records[a.Id].RemoteState);
        Assert.DoesNotContain(records[a.Id].Warnings, warning => warning.MessageKey == "backup.remote_overwritten");
        Assert.NotEqual(records[a.Id].RemoteObjectKey, records[b.Id].RemoteObjectKey);
        Assert.DoesNotContain("user=", records[a.Id].RemoteObjectKey, StringComparison.Ordinal);
        Assert.DoesNotContain("user=", records[a.Id].RemoteUri, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Same_query_still_reports_overwrite_and_legacy_record_without_key_is_not_called_overwritten()
    {
        using var alan = new BulutAlani();
        var servis = alan.ServisKur(new SahteBulut());
        var url = "https://depo.example.test/yukle/yedek?user=a";
        var first = await servis.BackupSiteAsync(Istek("http", url), alan.Iptal);
        await servis.BackupSiteAsync(Istek("http", url), alan.Iptal);
        var records = (await servis.GetBackupsAsync(alan.Iptal)).ToDictionary(record => record.Id);
        Assert.Equal(BackupPresence.Missing, records[first.Id].RemoteState);

        // Parmak izi olmayan (eski) kayıt: aynı sorgusuz adres olsa da "üstüne yazıldı" denmez.
        using var alan2 = new BulutAlani();
        var servis2 = alan2.ServisKur(new SahteBulut());
        var eski = await servis2.BackupSiteAsync(Istek("http", url), alan2.Iptal);
        await alan2.KayitlariYazAsync(KeyiSil(eski));
        await servis2.BackupSiteAsync(Istek("http", url), alan2.Iptal);
        var kayitlar = (await servis2.GetBackupsAsync(alan2.Iptal)).ToDictionary(record => record.Id);
        Assert.DoesNotContain(kayitlar[eski.Id].Warnings, warning => warning.MessageKey == "backup.remote_overwritten");
    }

    [Fact]
    public async Task File_placeholder_is_honoured_in_the_path_only_and_the_query_is_kept()
    {
        using var alan = new BulutAlani();
        var bulut = new SahteBulut();
        var servis = alan.ServisKur(bulut);

        // {file} yalnız sorguda: yol sabit kalır, tek nesne sayılır.
        Assert.True(BackupRemoteAddress.IsSingleObject("http", "https://depo.example.test/yukle/yedek?name={file}", ""));
        var uri = BackupRemoteAddress.ResolveHttpObject(new Uri("https://depo.example.test/yukle/{file}?user=a"), "x y.zip");
        Assert.Equal("/yukle/x%20y.zip", uri.AbsolutePath);
        Assert.Equal("?user=a", uri.Query);
        await servis.BackupSiteAsync(Istek("http", "https://depo.example.test/yukle/yedek?name={file}"), alan.Iptal);
        Assert.Contains(bulut.Istekler, item => item.Method == "PUT" && item.Url.Contains("{file}", StringComparison.Ordinal) | item.Url.Contains("%7Bfile%7D", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public async Task Connection_test_delete_carries_the_same_query_as_the_upload()
    {
        using var alan = new BulutAlani();
        var bulut = new SahteBulut { VarsayilanDurum = HttpStatusCode.OK };

        var result = await alan.ServisKur(bulut).TestRemoteTargetAsync(new BackupRemoteTestRequest
        {
            TargetType = "http", RemoteUrl = "https://depo.example.test/yukle/?user=a", RemoteUserName = "", RemotePassword = "p"
        }, alan.Iptal);

        Assert.True(result.Success, result.Details);
        var put = Assert.Single(bulut.Istekler, item => item.Method == "PUT");
        var delete = Assert.Single(bulut.Istekler, item => item.Method == "DELETE");
        Assert.Equal(put.Url, delete.Url);
        Assert.EndsWith("?user=a", delete.Url, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Renewed_signature_on_the_same_object_still_protects_the_newer_backups_only_remote_copy()
    {
        using var alan = new BulutAlani();
        var bulut = new SahteBulut();
        var servis = alan.ServisKur(bulut);
        // Presigned S3: imza her yenilemede değişir ama nesne aynıdır.
        var ilk = await servis.BackupSiteAsync(Istek("s3", "https://kova.s3.example.test/yedek.zip?X-Amz-Signature=aaa"), alan.Iptal);
        var yeni = await servis.BackupSiteAsync(Istek("s3", "https://kova.s3.example.test/yedek.zip?X-Amz-Signature=bbb"), alan.Iptal);

        var kayitlar = (await servis.GetBackupsAsync(alan.Iptal)).ToDictionary(item => item.Id);
        Assert.Equal(kayitlar[ilk.Id].RemoteObjectKey, kayitlar[yeni.Id].RemoteObjectKey);
        Assert.Equal(BackupPresence.Missing, kayitlar[ilk.Id].RemoteState);

        await servis.DeleteBackupAsync(ilk.Id, alan.Iptal);
        Assert.DoesNotContain(bulut.Istekler, item => item.Method == "DELETE");
    }

    [Fact]
    public async Task Pruning_never_deletes_the_newer_backups_object_when_only_the_query_differs()
    {
        using var alan = new BulutAlani();
        var bulut = new SahteBulut();
        var servis = alan.ServisKur(bulut);
        var eski = await servis.BackupSiteAsync(Istek("http", "https://depo.example.test/yukle/yedek?user=a"), alan.Iptal);
        await servis.BackupSiteAsync(Istek("http", "https://depo.example.test/yukle/yedek?user=b"), alan.Iptal);

        await servis.DeleteBackupAsync(eski.Id, alan.Iptal);

        // Sorgulu http kaydında DELETE hiç atılmaz (yeni yedeğin nesnesi de korunur).
        Assert.DoesNotContain(bulut.Istekler, item => item.Method == "DELETE");
    }

    [Fact]
    public async Task Query_bearing_http_record_is_never_deleted_remotely_and_the_user_is_told()
    {
        using var alan = new BulutAlani();
        var bulut = new SahteBulut();
        var servis = alan.ServisKur(bulut);
        await alan.UzakHedefiYazAsync("http", "https://depo.example.test/yukle/{file}?user=a", "", "");
        var kayit = await servis.BackupSiteAsync(Istek("http", "https://depo.example.test/yukle/{file}?user=a"), alan.Iptal);
        Assert.True((await servis.GetBackupsAsync(alan.Iptal)).Single().RemoteUriHadQuery);

        var hata = await Assert.ThrowsAsync<AdaPanel.Core.Common.AppException>(() => servis.DeleteBackupAsync(kayit.Id, alan.Iptal));

        Assert.Equal("backup.remote_delete_failed", hata.MessageKey);
        Assert.DoesNotContain(bulut.Istekler, item => item.Method == "DELETE");
        // Sessiz başarı yok: kayıt "uzak silme başarısız" olarak KALIR.
        Assert.Equal("deleted_remote_failed", Assert.Single(await servis.GetBackupsAsync(alan.Iptal)).Status);
    }

    [Fact]
    public async Task Old_record_without_query_marker_is_not_deleted_when_the_current_setting_address_has_a_query()
    {
        using var alan = new BulutAlani();
        var bulut = new SahteBulut();
        var servis = alan.ServisKur(bulut);
        await alan.UzakHedefiYazAsync("http", "https://depo.example.test/yukle/{file}", "", "");
        var kayit = await servis.BackupSiteAsync(Istek("http", "https://depo.example.test/yukle/{file}"), alan.Iptal);
        var eski = KeyiSil((await servis.GetBackupsAsync(alan.Iptal)).Single());
        eski.RemoteUriHadQuery = false;
        await alan.KayitlariYazAsync(eski);
        // Ayar sonradan sorgulu adrese cevrildi: eski kaydin gercek adresi artik BILINMIYOR.
        await alan.UzakHedefiYazAsync("http", "https://depo.example.test/yukle/{file}?user=a", "", "");

        await Assert.ThrowsAsync<AdaPanel.Core.Common.AppException>(() => servis.DeleteBackupAsync(kayit.Id, alan.Iptal));

        Assert.DoesNotContain(bulut.Istekler, item => item.Method == "DELETE");
        Assert.Equal("deleted_remote_failed", Assert.Single(await servis.GetBackupsAsync(alan.Iptal)).Status);
    }

    [Fact]
    public async Task Pruning_continues_with_the_next_expired_record_after_a_remote_delete_failure()
    {
        using var alan = new BulutAlani();
        var bulut = new SahteBulut().Yanit("DELETE", "/e2.zip", HttpStatusCode.InternalServerError);
        await alan.UzakHedefiYazAsync("http", "https://depo.example.test/yukle/{file}", "u", SahteKoruyucu.Onek + "p");
        BackupRecordDto Kayit(string id, int gun)
        {
            var yol = Path.Combine(alan.Kok, id + ".zip");
            File.WriteAllText(yol, "x");
            return new BackupRecordDto
            {
                Id = id, Name = id + ".zip", Type = "site", Source = BulutAlani.Site, Path = yol, Format = "zip",
                CreatedAtUtc = DateTime.UtcNow.AddDays(-gun), TargetType = "http",
                RemoteUri = "https://depo.example.test/yukle/" + id + ".zip", Status = "created_remote_synced",
                IntegrityState = BackupIntegrity.Sound
            };
        }

        await alan.KayitlariYazAsync(Kayit("taze", 0), Kayit("e1", 40), Kayit("e2", 41), Kayit("e3", 42));
        var servis = alan.ServisKur(bulut);

        var sonuc = await servis.PruneAsync(14,
            new BackupPruneRemoteOptions { RemoteUrl = "https://depo.example.test/yukle/{file}", UserName = "u", Password = "p" }, alan.Iptal);

        Assert.True(sonuc.RemoteDeleteFailed == 1, string.Join(" | ", sonuc.Failures));
        Assert.Equal(2, sonuc.Removed);
        var kalan = (await servis.GetBackupsAsync(alan.Iptal)).Select(item => item.Id).ToHashSet();
        Assert.Contains("e2", kalan);
        Assert.DoesNotContain("e1", kalan);
        Assert.DoesNotContain("e3", kalan);
    }

    private static BackupRecordDto KeyiSil(BackupRecordDto record)
    {
        record.RemoteObjectKey = string.Empty;
        return record;
    }

    private static BackupSiteRequest Istek(string type, string url, string user = "") => new()
    {
        SiteName = BulutAlani.Site,
        IncludeFiles = true,
        IncludeConfig = false,
        TargetType = type,
        RemoteUrl = url,
        RemoteUserName = user,
        RemotePassword = "p"
    };
}
