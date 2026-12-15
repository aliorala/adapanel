using System.Reflection;

namespace AdaPanel.Infrastructure.Iis;

/// <summary>
/// IIS site günlüğünün <c>sc-bytes</c> (gönderilen bayt) alanı.
/// <para>
/// Trafik kotası bu alanın toplamıdır. IIS 10'un varsayılan alan kümesi <c>sc-bytes</c> içermez; alan
/// açılmadıkça günlükten trafik ölçülemez (ölçüm "ölçülemedi" olur, sıfır değil). Bu sınıf
/// <c>Site.LogFile</c> nesnesini yansıma ile okur/yazar (<c>Microsoft.Web.Administration</c> derleme
/// zamanında bağlı değildir). <c>cs-bytes</c> (alınan bayt) kotaya GİRMEZ, bu yüzden açılmaz.
/// </para>
/// </summary>
internal static class SiteLogFields
{
    private const string BytesSentFlag = "BytesSent";

    public enum State
    {
        /// <summary>Günlük W3C, açık ve <c>sc-bytes</c> alanı var.</summary>
        Ok,

        /// <summary>Günlük açık ve W3C ama <c>sc-bytes</c> alanı YOK: trafik ölçülemez.</summary>
        BytesFieldMissing,

        /// <summary>Günlük kapalı ya da W3C dışı bir biçimde: trafik ölçülemez ve alan bayrağı anlamsızdır.</summary>
        LoggingUnavailable,

        /// <summary>Okunamadı (IIS nesnesi beklenen biçimde değil).</summary>
        Unknown
    }

    /// <summary>
    /// Sunucu geneli günlük kipi: <c>system.applicationHost/log</c> bölümünün <c>centralLogFileMode</c> değeri
    /// (<c>Site</c>, <c>CentralW3C</c>, <c>CentralBinary</c>). Sitenin kendi LogFile nesnesinde BULUNMAZ.
    /// Okunamazsa null döner ve çağıran "ölçülemedi" (Unknown) sonucu alır.
    /// </summary>
    public static string? ReadCentralMode(object serverManager)
    {
        try
        {
            var configuration = serverManager.GetType().GetMethod("GetApplicationHostConfiguration", Type.EmptyTypes)?.Invoke(serverManager, null);
            var section = configuration?.GetType().GetMethod("GetSection", [typeof(string)])?.Invoke(configuration, ["system.applicationHost/log"]);
            var value = section?.GetType().GetMethod("GetAttributeValue", [typeof(string)])?.Invoke(section, ["centralLogFileMode"]);
            return value?.ToString();
        }
        catch (Exception exception) when (exception is TargetInvocationException or MissingMemberException or InvalidCastException or ArgumentException or AmbiguousMatchException)
        {
            return null;
        }
    }

    /// <param name="site">IIS site nesnesi.</param>
    /// <param name="centralMode"><see cref="ReadCentralMode"/> sonucu; null (okunamadı) ise durum Unknown olur.</param>
    public static State Read(object site, string? centralMode)
    {
        if (centralMode is null)
        {
            return State.Unknown;
        }

        try
        {
            var logFile = Get(site, "LogFile");
            var enabled = GetOrNull(logFile, "Enabled");
            if (enabled is bool isEnabled && !isEnabled)
            {
                return State.LoggingUnavailable;
            }

            // Merkezî günlük (tüm siteler tek dosyada): site klasöründe satır yoktur, site başına ölçüm yapılamaz.
            if (!string.Equals(centralMode, "Site", StringComparison.OrdinalIgnoreCase))
            {
                return State.LoggingUnavailable;
            }

            var format = GetOrNull(logFile, "LogFormat")?.ToString();
            if (format is not null && !string.Equals(format, "W3C", StringComparison.OrdinalIgnoreCase))
            {
                return State.LoggingUnavailable;
            }

            var flags = Get(logFile, "LogExtFileFlags");
            return HasFlag(flags) ? State.Ok : State.BytesFieldMissing;
        }
        catch (Exception exception) when (exception is MissingMemberException or TargetInvocationException or InvalidCastException or ArgumentException)
        {
            return State.Unknown;
        }
    }

    /// <summary>
    /// <c>sc-bytes</c> bayrağını EKLER (var olan alanlara dokunmaz). Değişiklik yapıldıysa true döner.
    /// Günlük kapalı/W3C dışıysa dokunmaz ve false döner: orada bir alan eklemek sonucu değiştirmez ve
    /// kullanıcının bilerek kapattığı günlüğü açmak panelin kararı değildir.
    /// </summary>
    public static bool EnsureBytesSent(object site, string? centralMode)
    {
        if (Read(site, centralMode) != State.BytesFieldMissing)
        {
            return false;
        }

        var logFile = Get(site, "LogFile");
        var property = logFile.GetType().GetProperty("LogExtFileFlags")
            ?? throw new MissingMemberException(logFile.GetType().FullName, "LogExtFileFlags");
        var current = property.GetValue(logFile)!;
        var enumType = property.PropertyType;
        var bytesSent = Convert.ToInt64(Enum.Parse(enumType, BytesSentFlag), System.Globalization.CultureInfo.InvariantCulture);
        var merged = Convert.ToInt64(current, System.Globalization.CultureInfo.InvariantCulture) | bytesSent;
        property.SetValue(logFile, Enum.ToObject(enumType, merged));
        return true;
    }

    private static bool HasFlag(object flags)
    {
        var bytesSent = Convert.ToInt64(Enum.Parse(flags.GetType(), BytesSentFlag), System.Globalization.CultureInfo.InvariantCulture);
        return (Convert.ToInt64(flags, System.Globalization.CultureInfo.InvariantCulture) & bytesSent) != 0;
    }

    private static object Get(object target, string name) =>
        GetOrNull(target, name) ?? throw new MissingMemberException(target.GetType().FullName, name);

    private static object? GetOrNull(object target, string name) =>
        target.GetType().GetProperty(name)?.GetValue(target);
}
