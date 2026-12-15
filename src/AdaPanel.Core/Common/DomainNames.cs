namespace AdaPanel.Core.Common;

/// <summary>
/// Alan adı ilişkileri için TEK kaynak.
/// </summary>
/// <remarks>
/// Aynı kural iki yerde kullanılıyor: <b>güvenlik denetimi</b> ("başkasının alanının altına site
/// açılamaz") ve <b>site akışı</b> ("alt alan adına üst bölgede A kaydı düş"). İki ayrı kopya
/// yazılsaydı, biri düzeltilip diğeri unutulduğunda denetimin reddettiği bir adı akışın kabul
/// etmesi ya da tersi mümkün olurdu — sessiz ve bulunması zor bir tutarsızlık.
/// </remarks>
public static class DomainNames
{
    /// <summary>Karşılaştırma için normalleştirir: kırpar, sondaki noktayı atar, küçük harfe çevirir.</summary>
    public static string Normalize(string? domainName)
        => (domainName ?? string.Empty).Trim().TrimEnd('.').ToLowerInvariant();

    /// <summary>
    /// <paramref name="child"/>, <paramref name="parent"/> alan adının ALTINDA mı?
    /// (<c>blog.ornek.com</c> → <c>ornek.com</c> için doğru.)
    /// </summary>
    /// <remarks>
    /// <para>
    /// Karşılaştırma ETİKET SINIRINDA yapılır (baştaki nokta şart). Düz <c>EndsWith</c> ile
    /// "notornek.com" da "ornek.com"un altı sayılırdı; güvenlik denetiminde bu, meşru müşterilerin
    /// kendi alan adlarını bağlayamaması demekti.
    /// </para>
    /// <para>
    /// Tek etiketli (nokta içermeyen) adlar üst alan SAYILMAZ. Aksi halde adı "com" ya da
    /// "localhost" olan tek bir site, o uzantının tamamını kilitlerdi.
    /// </para>
    /// </remarks>
    public static bool IsSubdomainOf(string? child, string? parent)
    {
        var alt = Normalize(child);
        var ust = Normalize(parent);

        if (ust.Length == 0 || !ust.Contains('.'))
        {
            return false;
        }

        return alt.Length > ust.Length + 1
            && alt.EndsWith('.' + ust, StringComparison.Ordinal);
    }

    /// <summary>
    /// <paramref name="child"/>'ın <paramref name="parent"/>'a göre etiketi
    /// (<c>blog.ornek.com</c> + <c>ornek.com</c> → <c>blog</c>). Alt alan değilse boş döner.
    /// </summary>
    public static string LabelUnder(string? child, string? parent)
    {
        if (!IsSubdomainOf(child, parent))
        {
            return string.Empty;
        }

        var alt = Normalize(child);
        var ust = Normalize(parent);
        return alt[..(alt.Length - ust.Length - 1)];
    }

    private static readonly System.Globalization.IdnMapping Idn = new();

    /// <summary>Alanın punycode (xn--) biçimi; dönüştürülemezse olduğu gibi. İki yazım AYNI alandır.</summary>
    public static string ToAscii(string host)
    {
        try { return Idn.GetAscii(host); } catch (ArgumentException) { return host; }
    }

    /// <summary>Alanın Unicode biçimi; dönüştürülemezse olduğu gibi.</summary>
    public static string ToUnicode(string host)
    {
        try { return Idn.GetUnicode(host); } catch (ArgumentException) { return host; }
    }

    /// <summary>Alanın küçük harfli, punycode ve Unicode biçimlerinin ikisi birden (iddia ve izin karşılaştırmaları için tek ortak dönüşüm).</summary>
    public static IEnumerable<string> BothForms(string host)
    {
        var ad = (host ?? string.Empty).Trim().TrimEnd('.').ToLowerInvariant();
        if (ad.Length == 0) yield break;
        yield return ad;
        // IdnMapping U+3002/U+FF0E/U+FF61 noktalarını normal noktaya çevirir; sondaki nokta dönüşümden SONRA da atılmalı.
        var ascii = ToAscii(ad).TrimEnd('.');
        if (ascii.Length > 0 && ascii != ad) yield return ascii;
        var unicode = ToUnicode(ad).TrimEnd('.');
        if (unicode.Length > 0 && unicode != ad) yield return unicode;
    }
}
