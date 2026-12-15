using System.Xml.Linq;

namespace AdaPanel.Infrastructure.Waf;

/// <summary>Sitenin web.config'ine <c>dynamicIpSecurity</c> yazmanın IIS'te ŞİMDİ güvenli olup olmadığı.</summary>
public enum DynamicIpSecurityState
{
    /// <summary>Rol kurulu ve bölüm site düzeyinde yazılabilir.</summary>
    Writable,

    /// <summary>IIS "IP ve Etki Alanı Kısıtlamaları" rolü yok: yazılırsa site 500.19 verir.</summary>
    RoleMissing,

    /// <summary>Bölüm applicationHost.config'te kilitli (overrideMode Deny): yazılırsa site 500.19 verir.</summary>
    Locked,

    /// <summary>applicationHost.config okunamadı ya da anlaşılamadı. "Güvenli" DEĞİLDİR.</summary>
    Unknown
}

/// <summary>
/// <c>SetRateLimitAsync</c> yazmadan ÖNCE sorulur. Eski kod hiç sormuyordu: rol kurulu değilken ya da
/// bölüm kilitliyken web.config'e yazılan <c>dynamicIpSecurity</c> sitenin TÜMÜNÜ 500.19'a düşürüyordu.
/// Ölçülemeyen durum ("Unknown") yazma izni DEĞİLDİR; yıkıcı işleme ölçülemeyenle gidilmez.
/// </summary>
internal static class DynamicIpSecurityGate
{
    private const string ModuleName = "DynamicIpRestrictionModule";
    private const string SectionName = "dynamicIpSecurity";

    internal static string DefaultApplicationHostPath()
        => Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.Windows),
            "System32", "inetsrv", "config", "applicationHost.config");

    internal static DynamicIpSecurityState Measure(string applicationHostPath, string siteName)
    {
        try
        {
            if (!File.Exists(applicationHostPath))
            {
                // IIS hiç kurulu değil: bölüm da yok.
                return DynamicIpSecurityState.RoleMissing;
            }

            return Evaluate(XDocument.Load(applicationHostPath), siteName);
        }
        catch (Exception exception) when (
            exception is IOException
                or UnauthorizedAccessException
                or System.Xml.XmlException
                or ArgumentException
                or NotSupportedException)
        {
            return DynamicIpSecurityState.Unknown;
        }
    }

    internal static DynamicIpSecurityState Evaluate(XDocument applicationHost, string siteName)
    {
        var configuration = applicationHost.Element("configuration");
        if (configuration is null)
        {
            return DynamicIpSecurityState.Unknown;
        }

        var section = configuration.Element("configSections")?
            .Descendants("section")
            .FirstOrDefault(item => string.Equals((string?)item.Attribute("name"), SectionName, StringComparison.OrdinalIgnoreCase));
        var moduleInstalled = configuration
            .Element("system.webServer")?
            .Element("globalModules")?
            .Elements("add")
            .Any(item => string.Equals((string?)item.Attribute("name"), ModuleName, StringComparison.OrdinalIgnoreCase)) == true;
        if (section is null || !moduleInstalled)
        {
            return DynamicIpSecurityState.RoleMissing;
        }

        // overrideModeDefault yoksa IIS varsayılanı Allow'dur; kurulu IIS'te ise "Deny" gelir.
        var allowed = !string.Equals((string?)section.Attribute("overrideModeDefault"), "Deny", StringComparison.OrdinalIgnoreCase);

        // <location path="" | path="Site"> ... overrideMode: genel olan önce, site'ye özel olan son (kazanır).
        foreach (var rank in new[] { 0, 1 })
        {
            foreach (var location in configuration.Elements("location"))
            {
                var path = ((string?)location.Attribute("path") ?? string.Empty).Trim();
                var isSite = string.Equals(path, siteName, StringComparison.OrdinalIgnoreCase);
                var isRoot = path.Length == 0;
                if ((rank == 0 && !isRoot) || (rank == 1 && !isSite))
                {
                    continue;
                }

                var scoped = location.Element("system.webServer")?.Element("security")?.Element(SectionName);
                if (scoped is null)
                {
                    continue;
                }

                var mode = (string?)location.Attribute("overrideMode");
                if (string.Equals(mode, "Allow", StringComparison.OrdinalIgnoreCase)) allowed = true;
                else if (string.Equals(mode, "Deny", StringComparison.OrdinalIgnoreCase)) allowed = false;
            }
        }

        return allowed ? DynamicIpSecurityState.Writable : DynamicIpSecurityState.Locked;
    }
}
