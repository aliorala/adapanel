namespace AdaPanel.Infrastructure.Backup;

/// <summary>
/// Uzak hedef adresinin TEK NESNEYİ mi yoksa bir KLASÖRÜ mü gösterdiğinin tek kaynağı.
/// </summary>
/// <remarks>
/// <para>
/// <b>ÖLÇÜLEN HATA:</b> http hedefi ve presigned (erişim anahtarsız) S3 adresi, kullanıcının verdiği
/// adrese OLDUĞU GİBİ tek bir PUT atar. Her yedek aynı adrese yazılınca uzakta yalnız en son yedek
/// kalıyor, ama bütün eski kayıtlar "uzak kopya var" diye duruyordu; bağlantı testi de aynı adrese
/// yazıp gerçek yedeğin üstünü bozuyordu.
/// </para>
/// <para>
/// <b>Karar:</b> adres tek nesneyi gösteriyorsa ayrı ad ÜRETİLEMEZ (presigned adreste imza yolun
/// tamamını kapsar). Tek nesne olmayan adreslerde her yedek KENDİ adıyla yazılır:
/// adreste <c>{file}</c> yer tutucusu varsa yedek adı oraya konur; http adresi <c>/</c> ile bitiyorsa
/// (klasör) yedek adı sona eklenir. Var olan ayarlar bozulmaz ve hiçbir şey sessizce başka bir
/// adrese yazılmaz.
/// </para>
/// </remarks>
internal static class BackupRemoteAddress
{
    internal const string FilePlaceholder = "{file}";
    private const string EncodedPlaceholder = "%7Bfile%7D";

    /// <summary>Adreste <c>{file}</c> (ya da yüzde kodlu karşılığı) var mı?</summary>
    public static bool HasFilePlaceholder(Uri uri) =>
        uri.OriginalString.Contains(FilePlaceholder, StringComparison.OrdinalIgnoreCase)
        || uri.OriginalString.Contains(EncodedPlaceholder, StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// http hedefinde bu yedeğin yazılacağı adres: yer tutucu doldurulur, klasör ise ad eklenir,
    /// aksi hâlde adres aynen döner (tek nesne).
    /// </summary>
    public static Uri ResolveHttpObject(Uri uri, string fileName)
    {
        if (HasFilePlaceholder(uri))
        {
            var text = uri.OriginalString
                .Replace(FilePlaceholder, Uri.EscapeDataString(fileName), StringComparison.OrdinalIgnoreCase)
                .Replace(EncodedPlaceholder, Uri.EscapeDataString(fileName), StringComparison.OrdinalIgnoreCase);
            return new Uri(text, UriKind.Absolute);
        }

        if (uri.AbsolutePath.EndsWith('/'))
        {
            var builder = new UriBuilder(uri) { Path = uri.AbsolutePath + Uri.EscapeDataString(fileName) };
            return builder.Uri;
        }

        return uri;
    }

    /// <summary>Ham ayar değerlerinden (kaydetme anında) karar verir; çözülemeyen adres "tek nesne" sayılmaz.</summary>
    public static bool IsSingleObject(string? targetType, string? remoteUrl, string? userName)
    {
        var type = (targetType ?? string.Empty).Trim().ToLowerInvariant();
        if (type == "s3-compatible") type = "s3";
        if (type is not ("s3" or "http" or "ftp" or "webdav" or "azure")) return false;
        if (!Uri.TryCreate((remoteUrl ?? string.Empty).Trim(), UriKind.Absolute, out var uri)) return false;
        return IsSingleObject(type, uri, userName);
    }

    public static bool IsSingleObject(string targetType, Uri uri, string? userName)
    {
        // Presigned S3: imza tek nesne ve tek yöntem için atılmıştır; çoklu saklama MÜMKÜN DEĞİL.
        if (targetType == "s3" && string.IsNullOrWhiteSpace(userName)) return true;

        if (targetType == "http")
            return !HasFilePlaceholder(uri) && !uri.AbsolutePath.EndsWith('/');

        // Kullanıcının bilerek tek bir yedek dosyasına sabitlediği adres (".../yedek.zip").
        var last = Uri.UnescapeDataString(uri.AbsolutePath)
            .Split('/', StringSplitOptions.RemoveEmptyEntries).LastOrDefault() ?? string.Empty;
        return last.Length > 0 && BackupService.IsPinnedArchiveTarget(last);
    }
}
