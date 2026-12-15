using AdaPanel.Infrastructure.Database;
using Xunit;

namespace AdaPanel.Infrastructure.Tests;

/// <summary>
/// 47: MSSQL'de LOGIN silinip aynı adla yeniden açılınca veritabanındaki eski (yetim) kullanıcı yeni LOGIN'e
/// bağlanmalı; yoksa yetki yetim kullanıcıya verilir ve giriş yapılamaz. (Gerçek SQL Server ile ÇALIŞTIRILMADI.)
/// </summary>
public sealed class MsSqlOrphanUserGrantTests
{
    [Fact]
    public void Grant_script_remaps_a_user_whose_sid_no_longer_matches_the_login()
    {
        var sql = MsSqlDatabaseProvider.BuildGrantAccessSql("site_user", ["ALL PRIVILEGES"]);

        Assert.Contains("CREATE USER [site_user] FOR LOGIN [site_user]", sql);
        Assert.Contains("dp.sid <> SUSER_SID(N'site_user')", sql);
        Assert.Contains("ALTER USER [site_user] WITH LOGIN = [site_user]", sql);
        Assert.Contains("ALTER ROLE [db_owner] ADD MEMBER [site_user]", sql);
        // Yeniden bağlama, yetki verilmeden ÖNCE olmalı.
        Assert.True(sql.IndexOf("WITH LOGIN", StringComparison.Ordinal) < sql.IndexOf("ALTER ROLE", StringComparison.Ordinal));
    }

    [Fact]
    public void User_name_is_escaped_in_both_the_literal_and_the_identifier()
    {
        var sql = MsSqlDatabaseProvider.BuildGrantAccessSql("a'b]c", []);

        Assert.Contains("N'a''b]c'", sql);
        Assert.Contains("[a'b]]c]", sql);
    }
}
