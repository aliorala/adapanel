using System.IO.Compression;
using AdaPanel.Core.Common;
using AdaPanel.Core.Dtos.Backup;
using AdaPanel.Infrastructure.Support;

namespace AdaPanel.Infrastructure.Backup;

/// <summary>
/// "Yedekleri doğrula" düğmesinin YEREL dosya ölçümü: sıkıştırılmış/şifreli yedeğin bozukluğunu da yakalar.
/// </summary>
/// <remarks>
/// <para>
/// <b>ÖLÇÜLEN HATA:</b> doğrulama yalnız zip merkezî dizinini okuyordu (<see cref="BackupArchiveProbe"/>);
/// şifreli ya da sıkıştırılmış sarmalayıcıda "ölçemedim" deyip sessizce geçiyor, kayıttaki özeti
/// (<c>ContentHash</c>) dosyanın şimdiki özetiyle HİÇ karşılaştırmıyordu. Bozulmuş bir yedek
/// "sağlam" kalıyor, bozukluk ancak geri yüklemede ortaya çıkıyordu.
/// </para>
/// <para>
/// <b>Karar:</b> (1) kayıtta özet varsa dosyanın özeti akışla hesaplanıp karşılaştırılır; uyuşmazsa
/// BOZUK. (2) Özeti olmayan eski kayıtta arşiv açılarak sonuna kadar okunur (şifreliyse kayıtlı
/// parolayla çözülerek, sıkıştırılmışsa açılarak); şifreli ve çözülemiyorsa "doğrulanamadı" denir,
/// ASLA "sağlam" denmez. Her şey akıştır (belleğe tam dosya alınmaz) ve iptal edilebilir; geçici
/// çözülmüş kopyalar ve diskte yer tutar, iş bitince silinir.
/// </para>
/// <para>
/// <b>Dürüstlük notu:</b> eski kayıtta zip girdileri sonuna kadar OKUNUR ve açılmış boyutu
/// başlıktaki boyutla karşılaştırılır; girdi başına CRC32 ayrıca denetlenmez (ayrıntıda
/// <c>crc=not_checked</c> yazar). Bit düzeyinde kesinlik yalnız özeti olan kayıtlarda vardır.
/// </para>
/// </remarks>
internal static class BackupDeepVerifier
{
    internal enum Verdict
    {
        /// <summary>Doğrulandı (özet eşleşti ya da arşiv sonuna kadar okundu).</summary>
        Verified,

        /// <summary>BOZUK bulundu.</summary>
        Unsound,

        /// <summary>Doğrulanamadı (parola yok/yanlış, dosya okunamadı). "Sağlam" DEĞİLDİR.</summary>
        Unverifiable
    }

    internal readonly record struct Result(Verdict Verdict, string Detail, bool HashMismatch = false);

    public static async Task<Result> VerifyAsync(
        BackupRecordDto record,
        BackupArchiveProbe.Result structural,
        Func<CancellationToken, Task<string>> passwordProvider,
        CancellationToken cancellationToken)
    {
        // Yapısal ölçüm (sıfır bayt, boş/okunamayan zip) kesin bozukluktur; derin ölçüme gerek yok.
        if (structural.Unsound)
            return new Result(Verdict.Unsound, structural.Detail);

        var hash = await BackupContentHash.VerifyAsync(record.ContentHash, record.Path, cancellationToken);
        if (hash == BackupIntegrityCheck.Mismatch)
            return new Result(Verdict.Unsound, $"content_hash=mismatch; expected={record.ContentHash}", HashMismatch: true);
        if (hash == BackupIntegrityCheck.Match)
            return new Result(Verdict.Verified, "content_hash=match");

        // Özet yok (eski kayıt) ya da dosya okunamadı: arşivi sonuna kadar oku.
        if (hash == BackupIntegrityCheck.Unmeasurable)
            return new Result(Verdict.Unverifiable, "content_hash=unreadable; read=failed");

        return await ReadThroughAsync(record, passwordProvider, cancellationToken);
    }

    private static async Task<Result> ReadThroughAsync(
        BackupRecordDto record, Func<CancellationToken, Task<string>> passwordProvider, CancellationToken cancellationToken)
    {
        var path = record.Path;
        if (string.IsNullOrWhiteSpace(path) || Directory.Exists(path))
            return new Result(Verdict.Unverifiable, "content_hash=missing; target=not_a_file");

        var temporary = new List<string>();
        try
        {
            var current = path;

            // KİLİTLİ/OKUNAMAYAN dosya "şifresiz" ya da "bozuk" DEĞİLDİR: başlık okunamadan hüküm verilmez.
            try
            {
                using var okunabilir = new FileStream(current, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
            {
                return new Result(Verdict.Unverifiable, $"content_hash=missing; read=failed; reason={exception.GetType().Name}");
            }

            // Kayıt "şifreli/sıkıştırılmış" diyor ama dosyada başlık YOKSA bu SAĞLAM değildir: başlık
            // bozulmuş/kesilmiş ya da dosya başka bir şeyle değişmiş olabilir. Şifreyi yalnız başlıktan
            // tanımak, bozuk şifreli dosyayı düz dosya sanıp "sağlam" demek olurdu.
            if (record.Encrypted && !BackupArchiveCipher.IsEncryptedFile(current))
                return new Result(Verdict.Unsound, "content_hash=missing; encrypted_record=true; header=absent");

            if (BackupArchiveCipher.IsEncryptedFile(current))
            {
                var password = await passwordProvider(cancellationToken);
                if (string.IsNullOrEmpty(password))
                    return new Result(Verdict.Unverifiable, "content_hash=missing; encrypted=true; password=unavailable");

                var decrypted = SecureTempFile.BuildPath("adabk-verify", ".tmp");
                if (NoTempSpace(current, compressed: false, out var yerYok)) return yerYok;
                temporary.Add(decrypted);
                try
                {
                    await BackupArchiveCipher.DecryptFileAsync(current, decrypted, password, cancellationToken);
                }
                catch (AppException exception) when (exception.MessageKey == "backup.decrypt_corrupt")
                {
                    // Anahtar doğru (başlık etiketi geçti) ama blok etiketi tutmuyor: dosya bozuk/kesik.
                    return new Result(Verdict.Unsound, $"content_hash=missing; decrypt=corrupt; reason={exception.Details}");
                }
                catch (AppException exception)
                {
                    return new Result(Verdict.Unverifiable, $"content_hash=missing; decrypt=failed; reason={exception.MessageKey}");
                }

                current = decrypted;
            }

            if (record.Compressed && !BackupDumpCompression.IsCompressedFile(current))
                return new Result(Verdict.Unsound, "content_hash=missing; compressed_record=true; header=absent");

            if (BackupDumpCompression.IsCompressedFile(current))
            {
                var decompressed = SecureTempFile.BuildPath("adabk-verify", ".tmp");
                if (NoTempSpace(current, compressed: true, out var yerYok2)) return yerYok2;
                temporary.Add(decompressed);
                try
                {
                    await BackupDumpCompression.DecompressFileAsync(current, decompressed, cancellationToken);
                }
                catch (AppException exception) when (exception.MessageKey == "backup.archive_corrupt")
                {
                    return new Result(Verdict.Unsound, $"content_hash=missing; decompress=corrupt; reason={exception.Details}");
                }

                current = decompressed;
            }

            if (string.Equals(record.Format, "zip", StringComparison.OrdinalIgnoreCase))
                return await ReadZipThroughAsync(current, cancellationToken);

            // sql/bak dökümü: sonuna kadar okunabildiğini ölç.
            await using var stream = new FileStream(current, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete,
                81920, useAsync: true);
            await stream.CopyToAsync(Stream.Null, 81920, cancellationToken);
            return new Result(Verdict.Verified, "content_hash=missing; read_through=ok");
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            // Kilitli/erişilemez dosya "bozuk" DEĞİL, "doğrulanamadı"dır.
            return new Result(Verdict.Unverifiable, $"content_hash=missing; read=failed; reason={exception.GetType().Name}");
        }
        finally
        {
            foreach (var file in temporary)
            {
                try { if (File.Exists(file)) File.Delete(file); } catch (IOException) { } catch (UnauthorizedAccessException) { }
            }
        }
    }

    /// <summary>
    /// Geçici alan yetmiyorsa o kayıt DOĞRULANAMADI sayılır (sağlam da bozuk da denmez); doğrulama döngüsü sürer.
    /// İptal ve diğer hatalar dışarı çıkar.
    /// </summary>
    private static bool NoTempSpace(string path, bool compressed, out Result result)
    {
        try
        {
            BackupService.EnsureTempSpace(new FileInfo(path).Length, compressed);
            result = default;
            return false;
        }
        catch (AppException exception) when (exception.MessageKey == "backup.restore_insufficient_disk")
        {
            result = new Result(Verdict.Unverifiable, $"content_hash=missing; temp_space=insufficient; {exception.Details}");
            return true;
        }
    }

    private static async Task<Result> ReadZipThroughAsync(string path, CancellationToken cancellationToken)
    {
        try
        {
            using var archive = ZipFile.OpenRead(path);
            if (archive.Entries.Count == 0)
                return new Result(Verdict.Unsound, "content_hash=missing; entries=0");

            var buffer = new byte[81920];
            long total = 0;
            foreach (var entry in archive.Entries)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (entry.FullName.EndsWith('/')) continue;
                long read = 0;
                await using var stream = entry.Open();
                int count;
                while ((count = await stream.ReadAsync(buffer, cancellationToken)) > 0)
                    read += count;
                if (read != entry.Length)
                    return new Result(Verdict.Unsound,
                        $"content_hash=missing; entry_size_mismatch={entry.FullName}; expected={entry.Length}; actual={read}");
                total += read;
            }

            return new Result(Verdict.Verified,
                $"content_hash=missing; read_through=ok; entries={archive.Entries.Count}; expanded_bytes={total}; crc=not_checked");
        }
        catch (InvalidDataException exception)
        {
            return new Result(Verdict.Unsound, $"content_hash=missing; archive=unreadable; reason={exception.GetType().Name}");
        }
    }
}
