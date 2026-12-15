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
    public void A_remapped_orphan_user_loses_old_role_memberships_and_direct_permissions_before_the_new_grant()
    {
        var sql = MsSqlDatabaseProvider.BuildGrantAccessSql("site_user", ["SELECT"]);

        Assert.Contains("sys.database_role_members", sql);
        Assert.Contains("DROP MEMBER", sql);
        Assert.Contains("sys.database_permissions", sql);
        Assert.Contains("REVOKE", sql);
        // Kullanıcı SİLİNMEZ (şema sahipliği bozulmasın) ve CONNECT korunur.
        Assert.DoesNotContain("DROP USER", sql);
        Assert.Contains("permission_name = N'CONNECT'", sql);
        // Sıfırlama yalnız yeniden bağlama dalında, yeni yetkiden ÖNCE.
        var reset = sql.IndexOf("sp_executesql", StringComparison.Ordinal);
        Assert.True(sql.IndexOf("WITH LOGIN", StringComparison.Ordinal) < reset);
        Assert.True(reset < sql.IndexOf("GRANT SELECT", StringComparison.Ordinal));
    }

    [Fact]
    public void Remap_reset_and_grant_run_in_one_transaction_and_revoke_cascades_grant_option_permissions()
    {
        var sql = MsSqlDatabaseProvider.BuildGrantAccessSql("site_user", ["SELECT"]);

        Assert.StartsWith("SET XACT_ABORT ON;", sql.TrimStart());
        Assert.True(sql.IndexOf("BEGIN TRANSACTION", StringComparison.Ordinal) < sql.IndexOf("WITH LOGIN", StringComparison.Ordinal));
        Assert.True(sql.IndexOf("GRANT SELECT", StringComparison.Ordinal) < sql.IndexOf("COMMIT TRANSACTION", StringComparison.Ordinal));
        Assert.EndsWith("COMMIT TRANSACTION;", sql.TrimEnd());
        Assert.Contains("CASCADE;", sql);
    }

    [Fact]
    public void User_name_is_escaped_in_both_the_literal_and_the_identifier()
    {
        var sql = MsSqlDatabaseProvider.BuildGrantAccessSql("a'b]c", []);

        Assert.Contains("N'a''b]c'", sql);
        Assert.Contains("[a'b]]c]", sql);
    }
}
