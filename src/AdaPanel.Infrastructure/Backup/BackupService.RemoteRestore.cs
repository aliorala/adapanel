using System.Net;
using System.Net.Http.Headers;
using System.IO.Compression;
using System.Text;
using AdaPanel.Core.Common;
using AdaPanel.Core.Dtos.Backup;
using AdaPanel.Infrastructure.Support;
using FluentFTP;
using Microsoft.Extensions.Logging;

namespace AdaPanel.Infrastructure.Backup;

public sealed partial class BackupService
{
    // =====================================================================================
    // UZAK KOPYADAN GERİ YÜKLEME + ZİNCİR ÖN DOĞRULAMASI (H1 madde 7 ve 8)
    //
    // ÖLÇÜLEN BOŞLUK 1: yerel dosya yoksa (disk gitti/elle silindi) ve yedek yalnız FTP/S3'te
    // duruyorsa panelden geri yükleme YOKTU (backup.file_missing).
    // ÖLÇÜLEN BOŞLUK 2: zincirin ara halkaları geri yükleme SIRASINDA, canlı dosyalar yana
    // alındıktan SONRA açılıyordu; eksik/bozuk/şifresi çözülemeyen halka siteyi yarım bırakıyordu.
    //
    // Karar: canlı içeriğe dokunmadan ÖNCE zincirin bütün halkaları hazırlanır: eksik yerel dosya
    // uzak kopyadan GEÇİCİ adla indirilir, özeti kayıtla karşılaştırılır (özeti olmayan eski kayıtta
    // arşiv sonuna kadar okunur), şifre çözülür, zip yapısı açılır. Hata varsa canlıya hiç dokunulmaz.
    // =====================================================================================

    /// <summary>Hazırlanmış zincir: halka kimliği -> açılmış (gerekirse indirilmiş/çözülmüş) içerik.</summary>
    private sealed class ChainContents : IDisposable
    {
        private readonly Dictionary<string, BackupContent> _contents = new(StringComparer.Ordinal);
        private readonly List<string> _downloads = [];

        public void Add(string id, BackupContent content) => _contents[id] = content;
        public void AddDownload(string path) => _downloads.Add(path);
        public string PathFor(string id) => _contents[id].FilePath;
        public bool Has(string id) => _contents.ContainsKey(id);

        public void Dispose()
        {
            foreach (var content in _contents.Values) content.Dispose();
            foreach (var file in _downloads) TryDeleteFile(file);
        }
    }

    /// <summary>Kayıt yerelde yok ama indirilebilecek bir uzak kopyası var mı (ve hedef türü indirmeyi destekliyor mu)?</summary>
    private static bool HasRemoteCopy(BackupRecordDto record) =>
        !string.IsNullOrWhiteSpace(record.RemoteUri) && !record.RemoteMissing
        && Uri.TryCreate(record.RemoteUri, UriKind.Absolute, out _);

    /// <summary>İndirmeyi desteklemeyen hedef: anahtarsız (imzalı PUT) S3.</summary>
    private static bool RemoteDownloadSupported(BackupRecordDto record, BackupPruneRemoteOptions? remote) =>
        record.TargetType switch
        {
            "ftp" or "webdav" or "http" or "azure" or "dropbox" or "onedrive" => true,
            "s3" => remote is not null && !string.IsNullOrWhiteSpace(remote.UserName),
            _ => false
        };

    /// <summary>
    /// Zincirin BÜTÜN halkalarını canlıya dokunmadan hazırlar. Hata anında hiçbir canlı dosya değişmemiştir.
    /// </summary>
    private async Task<ChainContents> PrepareChainAsync(
        BackupRecordDto target,
        BackupChainDto chain,
        IReadOnlyCollection<BackupRecordDto> allRecords,
        string? password,
        CancellationToken cancellationToken)
    {
        var contents = new ChainContents();
        try
        {
            var links = chain.Links.Select(link => allRecords.First(item => item.Id == link.BackupId)).ToArray();
            var missing = links.Where(link => string.IsNullOrWhiteSpace(link.Path) || !File.Exists(link.Path)).ToArray();

            BackupRemoteCredentialResolver? resolver = null;
            if (missing.Length > 0)
            {
                resolver = await RemoteCredentials.ReadResolverAsync(cancellationToken);
                foreach (var link in missing)
                {
                    if (!HasRemoteCopy(link))
                        throw new AppException("backup.file_missing", 410, 410, $"{link.Name} -> {link.Path}");
                    if (!RemoteDownloadSupported(link, resolver.For(link)))
                        throw new AppException("backup.remote_download_unsupported", 409, 409, $"{link.Name}; target={link.TargetType}");
                }

                EnsureDiskForDownloads(missing);
            }

            foreach (var link in links)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var effective = link;
                var downloaded = false;
                if (missing.Contains(link))
                {
                    var remote = resolver!.For(link);
                    var temp = SecureTempFile.BuildPath("adabk-remote", ".dl");
                    contents.AddDownload(temp);
                    await DownloadRemoteCopyAsync(link, remote, temp, cancellationToken);
                    effective = CloneWithPath(link, temp);
                    downloaded = true;
                }

                // Özet (varsa) burada doğrulanır, şifre çözülür, sıkıştırma açılır (OpenContentAsync tek boğaz).
                var content = await OpenContentAsync(effective, password, cancellationToken);
                contents.Add(link.Id, content);

                if (downloaded && string.IsNullOrWhiteSpace(link.ContentHash))
                {
                    // Özeti olmayan eski kayıt: indirilen dosya sonuna kadar okunur (yarım indirme/bozukluk).
                    var read = await BackupDeepVerifier.VerifyAsync(effective, BackupArchiveProbe.Measure(effective.Path, effective.Format),
                        token => ResolveEncryptionPasswordAsync(password, token), cancellationToken);
                    if (read.Verdict != BackupDeepVerifier.Verdict.Verified)
                        throw new AppException("backup.remote_download_unverified", 409, 409, $"{link.Name}; {read.Detail}");
                }

                if (string.Equals(link.Format, "zip", StringComparison.OrdinalIgnoreCase))
                {
                    try
                    {
                        using var probe = ZipFile.OpenRead(content.FilePath);
                    }
                    catch (InvalidDataException exception)
                    {
                        throw new AppException("backup.archive_corrupt", 400, 400, $"{link.Name}: {exception.Message}");
                    }
                }
            }

            return contents;
        }
        catch
        {
            contents.Dispose();
            throw;
        }

    }

    private static BackupRecordDto CloneWithPath(BackupRecordDto source, string path) => new()
    {
        Id = source.Id, Name = source.Name, Type = source.Type, Source = source.Source, Path = path,
        Format = source.Format, CreatedAtUtc = source.CreatedAtUtc, Size = source.Size, Status = source.Status,
        TargetType = source.TargetType, RemoteUri = source.RemoteUri, Encrypted = source.Encrypted,
        Compressed = source.Compressed, ContentHash = source.ContentHash, ChainId = source.ChainId,
        ChainIndex = source.ChainIndex, BackupMode = source.BackupMode, BaseBackupId = source.BaseBackupId,
        SubscriptionUserId = source.SubscriptionUserId
    };

    /// <summary>
    /// Çözme/açma öncesi geçici klasörün diskinde yer var mı: şifre çözme dosya boyu kadar, sıkıştırma
    /// açma yaklaşık 4 katı yazar. Yer yoksa yarım dosya bırakmadan anlaşılır hata verilir.
    /// </summary>
    internal static void EnsureTempSpace(long sourceBytes, bool compressed)
    {
        var need = sourceBytes * (compressed ? 4 : 1) + 64L * 1024 * 1024;
        try
        {
            var drive = new DriveInfo(Path.GetPathRoot(Path.GetFullPath(Path.GetTempPath()))!);
            if (drive.AvailableFreeSpace < need)
                throw new AppException("backup.restore_insufficient_disk", 507, 507,
                    $"required_bytes={need}; free_bytes={drive.AvailableFreeSpace}");
        }
        catch (Exception exception) when (exception is ArgumentException or IOException or UnauthorizedAccessException)
        {
            // Boş alan ölçülemedi: işlem yine denenir.
        }
    }

    /// <summary>İndirmeden ÖNCE boş disk: indirme + (şifreli/sıkıştırılmışsa) çözülmüş kopya için yer var mı.</summary>
    private static void EnsureDiskForDownloads(IEnumerable<BackupRecordDto> records)
    {
        long need = 0;
        foreach (var record in records)
            need += record.Size * (record.Encrypted || record.Compressed ? 3 : 1);
        need += 64L * 1024 * 1024;
        try
        {
            var drive = new DriveInfo(Path.GetPathRoot(Path.GetFullPath(Path.GetTempPath()))!);
            if (drive.AvailableFreeSpace < need)
                throw new AppException("backup.restore_insufficient_disk", 507, 507,
                    $"required_bytes={need}; free_bytes={drive.AvailableFreeSpace}; path={Path.GetTempPath()}");
        }
        catch (Exception exception) when (exception is ArgumentException or IOException or UnauthorizedAccessException)
        {
            // Boş alan ölçülemedi: indirme yine denenir (ölçülemeyen şey engel sayılmaz).
        }
    }

    /// <summary>
    /// Kaydın YAZILDIĞI hedeften dosyayı indirir. Kimlik, kaydın hedefiyle eşleşen kayıtlı ayardan gelir;
    /// ayar değişmişse (başka sunucu) bilinemeyen kimlikle denenmez, anlaşılır hata verilir.
    /// </summary>
    private async Task DownloadRemoteCopyAsync(
        BackupRecordDto record, BackupPruneRemoteOptions? remote, string destination, CancellationToken cancellationToken)
    {
        if (!Uri.TryCreate(record.RemoteUri, UriKind.Absolute, out var uri) || remote is null)
            throw new AppException("backup.remote_download_target_unknown", 409, 409, record.Name);

        // Şimdiki ayar kaydın hedefiyle aynı sunucuyu mu gösteriyor?
        if (Uri.TryCreate(remote.RemoteUrl, UriKind.Absolute, out var current)
            && !string.Equals(current.Host, uri.Host, StringComparison.OrdinalIgnoreCase))
            throw new AppException("backup.remote_download_target_changed", 409, 409,
                $"record_host={uri.Host}; current_host={current.Host}");
        if (!Uri.TryCreate(remote.RemoteUrl, UriKind.Absolute, out _) && record.TargetType is "ftp" or "webdav" or "http" or "azure" or "s3")
            throw new AppException("backup.remote_download_target_changed", 409, 409, $"record_host={uri.Host}");

        logger?.LogInformation("Yedek uzak kopyadan indiriliyor: {Name} ({Target}, {Size} bayt)", record.Name, record.TargetType, record.Size);
        try
        {
            switch (record.TargetType)
            {
                case "ftp":
                    await DownloadFtpAsync(uri, remote, destination, cancellationToken);
                    break;
                case "webdav" or "http":
                    await DownloadHttpAsync(uri, destination, cancellationToken, request =>
                    {
                        if (!string.IsNullOrWhiteSpace(remote.UserName))
                            request.Headers.Authorization = new AuthenticationHeaderValue("Basic",
                                Convert.ToBase64String(Encoding.UTF8.GetBytes($"{remote.UserName}:{remote.Password}")));
                    });
                    break;
                case "s3":
                    await DownloadHttpAsync(uri, destination, cancellationToken, request =>
                    {
                        var region = string.IsNullOrWhiteSpace(remote.Region) ? "us-east-1" : remote.Region;
                        var (authorization, amzDate, contentSha) = S3RequestSigner.Sign(
                            "GET", uri, remote.UserName, remote.Password, region, DateTimeOffset.UtcNow, S3RequestSigner.EmptyPayloadSha256);
                        request.Headers.TryAddWithoutValidation("Authorization", authorization);
                        request.Headers.TryAddWithoutValidation("x-amz-date", amzDate);
                        request.Headers.TryAddWithoutValidation("x-amz-content-sha256", contentSha);
                    });
                    break;
                case "azure":
                {
                    var requestUri = uri;
                    if (string.IsNullOrWhiteSpace(remote.UserName)
                        && Uri.TryCreate(remote.RemoteUrl, UriKind.Absolute, out var sas) && !string.IsNullOrEmpty(sas.Query))
                        requestUri = new UriBuilder(uri) { Query = sas.Query.TrimStart('?') }.Uri;
                    await DownloadHttpAsync(requestUri, destination, cancellationToken, request =>
                    {
                        if (string.IsNullOrWhiteSpace(remote.UserName)) return;
                        var (authorization, msDate) = AzureBlobRequestSigner.Sign(
                            "GET", requestUri, remote.UserName, remote.Password, DateTimeOffset.UtcNow, 0);
                        request.Headers.TryAddWithoutValidation("x-ms-version", AzureBlobRequestSigner.ApiVersion);
                        request.Headers.TryAddWithoutValidation("x-ms-date", msDate);
                        request.Headers.TryAddWithoutValidation("Authorization", authorization);
                    });
                    break;
                }
                case "dropbox":
                {
                    var token = await ResolveCloudBearerTokenAsync("dropbox", remote, cancellationToken);
                    await DownloadHttpAsync(new Uri($"{DropboxContentHost}/2/files/download"), destination, cancellationToken, request =>
                    {
                        request.Method = HttpMethod.Post;
                        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
                        request.Headers.TryAddWithoutValidation("Dropbox-API-Arg",
                            DropboxArgument(new { path = CloudPathOf(uri) }));
                    }, allowInternalHost: true);
                    break;
                }
                case "onedrive":
                {
                    var token = await ResolveCloudBearerTokenAsync("onedrive", remote, cancellationToken);
                    await DownloadHttpAsync(new Uri(GraphItemUrl(CloudPathOf(uri), ":/content")), destination, cancellationToken,
                        request => request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token),
                        allowInternalHost: true);
                    break;
                }
                default:
                    throw new AppException("backup.remote_download_unsupported", 409, 409, $"{record.Name}; target={record.TargetType}");
            }
        }
        catch (Exception) when (!cancellationToken.IsCancellationRequested)
        {
            TryDeleteFile(destination);
            throw;
        }

        // Yarım indirme: boyut kayıtla uyuşmalı (kayıtta boyut varsa). Özet ayrıca OpenContentAsync'te doğrulanır.
        var length = new FileInfo(destination).Length;
        if (length == 0 || (record.Size > 0 && length != record.Size))
        {
            TryDeleteFile(destination);
            throw new AppException("backup.remote_download_incomplete", 502, 502,
                $"{record.Name}; expected_bytes={record.Size}; actual_bytes={length}");
        }
    }

    private async Task DownloadHttpAsync(
        Uri uri, string destination, CancellationToken cancellationToken,
        Action<HttpRequestMessage> configure, bool allowInternalHost = false)
    {
        if (!allowInternalHost)
            await EnsureRemoteTargetAllowedAsync(new BackupTarget("http", uri, "", "", ""), cancellationToken);
        var client = CreateRemoteHttpClient();
        client.Timeout = RemoteUploadTimeout;
        using var request = new HttpRequestMessage(HttpMethod.Get, uri);
        configure(request);
        using var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken);
        if (!response.IsSuccessStatusCode)
            throw new AppException("backup.remote_download_failed", (int)response.StatusCode, 502,
                $"Url={SanitizeUri(uri)}\r\nStatusCode={(int)response.StatusCode} {response.ReasonPhrase}");
        await using var source = await response.Content.ReadAsStreamAsync(cancellationToken);
        await CopyWithProgressAsync(source, destination, response.Content.Headers.ContentLength, cancellationToken);
    }

    private async Task CopyWithProgressAsync(Stream source, string destination, long? total, CancellationToken cancellationToken)
    {
        await using var target = SecureTempFile.Create(destination);
        var buffer = new byte[81920];
        long done = 0, nextLog = 0;
        int read;
        while ((read = await source.ReadAsync(buffer, cancellationToken)) > 0)
        {
            await target.WriteAsync(buffer.AsMemory(0, read), cancellationToken);
            done += read;
            if (done >= nextLog)
            {
                logger?.LogInformation("Uzak yedek indiriliyor: {Done}/{Total} bayt", done, total?.ToString() ?? "?");
                nextLog = done + 64L * 1024 * 1024;
            }
        }
    }

    private async Task DownloadFtpAsync(Uri uri, BackupPruneRemoteOptions remote, string destination, CancellationToken cancellationToken)
    {
        if (!BackupFtpScheme.Is(uri)) throw new AppException("backup.remote_target_invalid", 400, 400);
        var credential = new NetworkCredential(remote.UserName, remote.Password);
        await EnsureRemoteTargetAllowedAsync(new BackupTarget("ftp", uri, "", "", ""), cancellationToken);
        var address = await ResolveFtpAddressAsync(uri, cancellationToken);

        if (BackupFtpScheme.IsSecure(uri))
        {
            using var total = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            total.CancelAfter(RemoteUploadTimeout);
            await using var client = BackupFtpsClient.Create(uri, address, credential, RemoteUploadStallTimeout);
            try
            {
                await client.Connect(total.Token);
                await using var output = SecureTempFile.Create(destination);
                var ok = await client.DownloadStream(output, BackupFtpsClient.RemotePath(uri), 0, null, total.Token);
                if (!ok)
                    throw new AppException("backup.remote_download_failed", 502, 502, "FTPS download did not complete.");
            }
            catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
            {
                throw new AppException("backup.remote_download_failed", 502, 502, "FTPS transfer timed out.");
            }
            catch (Exception exception) when (exception is not AppException and not OperationCanceledException)
            {
                throw new AppException("backup.remote_download_failed", 502, 502, $"{exception.GetType().Name}: {exception.Message}");
            }

            return;
        }

        var request = (FtpWebRequest)WebRequest.Create(BackupFtpScheme.PinToAddress(uri, address));
        request.Method = WebRequestMethods.Ftp.DownloadFile;
        request.UseBinary = true;
        request.UsePassive = true;
        request.KeepAlive = false;
        request.Credentials = credential;
        request.Timeout = (int)RemoteUploadTimeout.TotalMilliseconds;
        request.ReadWriteTimeout = (int)RemoteUploadStallTimeout.TotalMilliseconds;
        using var deadline = new FtpRequestDeadline(request, RemoteUploadStallTimeout, cancellationToken);
        try
        {
            using var response = (FtpWebResponse)await request.GetResponseAsync();
            await using var source = response.GetResponseStream();
            await CopyWithProgressAsync(source, destination, response.ContentLength > 0 ? response.ContentLength : null, deadline.Token);
        }
        catch (Exception exception) when (exception is WebException or IOException or OperationCanceledException)
        {
            cancellationToken.ThrowIfCancellationRequested();
            throw new AppException("backup.remote_download_failed", 502, 502, $"Url={SanitizeUri(uri)}\r\n{exception.Message}");
        }
    }

    // ---------------------------------------------------------------------------------
    // GERİ ALMA: canlı içerik yana alındıktan sonra geri yükleme patlarsa yana alınan içerik geri konur.
    // ---------------------------------------------------------------------------------

    private void TryRollbackSidelines(RestoreProgress durum)
    {
        if (!durum.MutationStarted || durum.Sidelines.Count == 0) return;
        if (durum.DatabasesTouched)
        {
            // Veritabanına yazılmış içerik dosyalarla birlikte geri alınamaz; yana alınan yer söylenir.
            durum.Warnings.Add(new BackupRestoreWarningDto
            {
                MessageKey = "backup.restore_rollback_failed",
                Target = durum.PreservedPath,
                Detail = "reason=database_import_started; sideline_kept=true"
            });
            return;
        }

        foreach (var (root, sideline) in durum.Sidelines.ToArray())
        {
            try
            {
                var partial = ContentSideline.BuildSiblingPath(root, "restore-partial");
                ContentSideline.MoveAside(root, partial);
                var entries = new DirectoryInfo(sideline).EnumerateFileSystemInfos()
                    .Select(item => new SidelinedEntry(item.Name, item.FullName, item is DirectoryInfo)).ToArray();
                var failures = new List<string>();
                ContentSideline.MoveBack(root, entries, (entry, exception) => failures.Add($"{entry.Name}: {exception.Message}"));
                if (failures.Count > 0)
                    throw new IOException(string.Join("; ", failures));

                ContentSideline.RemoveIfEmpty(sideline);
                try { if (Directory.Exists(partial)) Directory.Delete(partial, recursive: true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
                durum.Preserved.Remove(sideline);
                durum.Sidelines.Remove((root, sideline));
                durum.Warnings.Add(new BackupRestoreWarningDto
                {
                    MessageKey = "backup.restore_rolled_back",
                    Target = root,
                    Detail = "live_content=restored"
                });
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
            {
                // Geri koyma düştü: yana alınan klasör SİLİNMEZ, yeri kullanıcıya söylenir.
                durum.Warnings.Add(new BackupRestoreWarningDto
                {
                    MessageKey = "backup.restore_rollback_failed",
                    Target = sideline,
                    Detail = $"live_root={root}; reason={exception.Message}"
                });
            }
        }
    }
}
