namespace AdaPanel.Core.Dtos.Databases;

public sealed class DatabaseDumpRequest
{
    public string Engine { get; set; } = string.Empty;

    public string DatabaseName { get; set; } = string.Empty;

    public string FilePath { get; set; } = string.Empty;

    /// <summary>Opt-in: bind stored objects to the authenticated import account, without changing SQL SECURITY.</summary>
    public bool AdaptDefiners { get; set; }

    /// <summary>Export a separate portable dump whose explicit DEFINER accounts are CURRENT_USER.</summary>
    public bool PortableDefiners { get; set; }

    /// <summary>
    /// Export only: dump ONE database WITHOUT <c>CREATE DATABASE</c>/<c>USE</c> (MySQL/MariaDB), so the dump can be
    /// restored into a database with a DIFFERENT name. The default (<c>--databases</c>) dump switches back to the
    /// source database and would overwrite it instead of the intended target.
    /// </summary>
    public bool SingleDatabase { get; set; }

    /// <summary>
    /// Import only: refuse (before running anything) a dump that can write to any database other than
    /// <see cref="DatabaseName"/> or whose write scope cannot be determined (MySQL/MariaDB).
    /// </summary>
    public bool RequireTargetOnly { get; set; }
}
