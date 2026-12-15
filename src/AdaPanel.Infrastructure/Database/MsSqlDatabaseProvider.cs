using AdaPanel.Core.Common;
using AdaPanel.Core.Dtos.Databases;
using AdaPanel.Core.Enums;
using Microsoft.Data.SqlClient;

namespace AdaPanel.Infrastructure.Database;

internal sealed class MsSqlDatabaseProvider : IDatabaseEngineProvider
{
    public DbEngine Engine => DbEngine.MsSql;

    public async Task<DatabaseWorkspaceDto> GetWorkspaceAsync(
        DatabaseConnectionProfile profile,
        CancellationToken cancellationToken)
    {
        await using var connection = await OpenConnectionAsync(profile, "master", cancellationToken);
        return new DatabaseWorkspaceDto
        {
            Engine = profile.EngineKey,
            DisplayName = profile.DisplayName,
            ComponentId = profile.ComponentId,
            ServiceName = profile.ServiceName,
            Host = profile.Host,
            Port = profile.Port,
            AdminUserName = profile.AdminUserName,
            AdminPassword = string.Empty,
            SupportsHostScopedUsers = false,
            Databases = await GetDatabasesAsync(connection, cancellationToken),
            Users = await GetUsersAsync(connection, cancellationToken)
        };
    }

    public async Task CreateDatabaseAsync(
        DatabaseConnectionProfile profile,
        string databaseName,
        CancellationToken cancellationToken)
    {
        await using var connection = await OpenConnectionAsync(profile, "master", cancellationToken);
        await ExecuteAsync(connection, $"CREATE DATABASE {QuoteIdentifier(databaseName)};", cancellationToken);
    }

    public async Task DeleteDatabaseAsync(
        DatabaseConnectionProfile profile,
        string databaseName,
        CancellationToken cancellationToken)
    {
        await using var connection = await OpenConnectionAsync(profile, "master", cancellationToken);
        await ExecuteAsync(
            connection,
            BuildDeleteDatabaseSql(databaseName),
            cancellationToken,
            deletingDatabase: true);
    }

    internal static string BuildDeleteDatabaseSql(string databaseName) => $"""
        IF DB_ID(N'{EscapeLiteral(databaseName)}') IS NULL
        BEGIN
            IF COALESCE(HAS_PERMS_BY_NAME(NULL, NULL, 'ALTER ANY DATABASE'), 0) <> 1
                THROW 50002, 'Database existence could not be verified.', 1;
            THROW 50001, 'AdaPanel.DatabaseDeletion.AbsenceConfirmed', 173;
        END;
        ALTER DATABASE {QuoteIdentifier(databaseName)} SET SINGLE_USER WITH ROLLBACK IMMEDIATE;
        DROP DATABASE {QuoteIdentifier(databaseName)};
        """;

    public async Task CreateUserAsync(
        DatabaseConnectionProfile profile,
        string userName,
        string password,
        string allowedHost,
        CancellationToken cancellationToken)
    {
        _ = allowedHost;
        await using var connection = await OpenConnectionAsync(profile, "master", cancellationToken);
        await ExecuteAsync(
            connection,
            $"CREATE LOGIN {QuoteIdentifier(userName)} WITH PASSWORD = N'{EscapeLiteral(password)}', CHECK_POLICY = ON;",
            cancellationToken);
    }

    public async Task SetUserPasswordAsync(DatabaseConnectionProfile profile, string userName, string password, string allowedHost, CancellationToken cancellationToken)
    {
        _ = allowedHost;
        await using var connection = await OpenConnectionAsync(profile, "master", cancellationToken);
        await ExecuteAsync(
            connection,
            $"ALTER LOGIN {QuoteIdentifier(userName)} WITH PASSWORD = N'{EscapeLiteral(password)}';",
            cancellationToken);
    }

    public async Task DeleteUserAsync(DatabaseConnectionProfile profile, string userName, string host, CancellationToken cancellationToken)
    {
        _ = host;
        await using var connection = await OpenConnectionAsync(profile, "master", cancellationToken);
        var sql = $"""
            IF EXISTS (SELECT 1 FROM sys.server_principals WHERE name = N'{EscapeLiteral(userName)}')
                DROP LOGIN {QuoteIdentifier(userName)};
            """;
        await ExecuteAsync(connection, sql, cancellationToken);
    }

    public async Task GrantAccessAsync(
        DatabaseConnectionProfile profile,
        string databaseName,
        string userName,
        string allowedHost,
        IReadOnlyCollection<string> privileges,
        CancellationToken cancellationToken)
    {
        _ = allowedHost;
        await using var connection = await OpenConnectionAsync(profile, databaseName, cancellationToken);
        var sql = BuildGrantAccessSql(userName, privileges);

        await ExecuteAsync(connection, sql, cancellationToken);
    }

    /// <summary>
    /// Veritabanı kullanıcısını oluşturur ve yetkiyi verir.
    /// <para>
    /// <b>YETİM KULLANICI:</b> sunucu LOGIN'i silinince veritabanındaki USER silinmez (eski SID'e bağlı kalır). Aynı adla
    /// LOGIN yeniden açılınca eskiden "kullanıcı zaten var" diye CREATE USER atlanıyor, yetki yeni LOGIN'e DEĞİL yetim
    /// kullanıcıya veriliyordu: panel "yetkili" gösteriyor ama giriş "Cannot open database" ile düşüyordu.
    /// Artık SID'i farklı kullanıcı yeni LOGIN'e yeniden bağlanır (<c>ALTER USER ... WITH LOGIN</c>).
    /// </para>
    /// </summary>
    internal static string BuildGrantAccessSql(string userName, IReadOnlyCollection<string> privileges)
    {
        var userIdentifier = QuoteIdentifier(userName);
        var literal = EscapeLiteral(userName);
        // TEK TRANSACTION: yeniden bağlama + sıfırlama + yeni yetki birlikte uygulanır ya da hiç. Yarıda kalırsa kullanıcı
        // "bağlandı ama eski yetkileri duruyor" ya da "yetkisiz" ara durumunda KALMAZ (XACT_ABORT hata olunca geri alır).
        var sql = $"""
            SET XACT_ABORT ON;
            BEGIN TRANSACTION;
            IF NOT EXISTS (SELECT 1 FROM sys.database_principals WHERE name = N'{literal}')
                CREATE USER {userIdentifier} FOR LOGIN {userIdentifier};
            ELSE IF EXISTS (SELECT 1 FROM sys.database_principals dp
                            WHERE dp.name = N'{literal}' AND dp.sid <> SUSER_SID(N'{literal}'))
            BEGIN
                ALTER USER {userIdentifier} WITH LOGIN = {userIdentifier};
                -- Yetim kullanıcının ESKİ yetkileri istenen yetkiye göre SIFIRLANIR (yalnız bu veritabanında): rol üyelikleri
                -- ve veritabanı/nesne/şema üzerindeki doğrudan izinler. Şema SAHİPLİĞİ ve varsayılan şemaya dokunulmaz;
                -- CONNECT korunur. Kolon düzeyi izinler (minor_id > 0) kapsam dışıdır.
                DECLARE @adaReset nvarchar(max) = N'';
                SELECT @adaReset += ISNULL(N'ALTER ROLE ' + QUOTENAME(rp.name) + N' DROP MEMBER ' + QUOTENAME(mp.name) + N';', N'')
                FROM sys.database_role_members rm
                JOIN sys.database_principals rp ON rp.principal_id = rm.role_principal_id
                JOIN sys.database_principals mp ON mp.principal_id = rm.member_principal_id
                WHERE mp.name = N'{literal}' AND rp.name <> N'public';
                SELECT @adaReset += ISNULL(N'REVOKE ' + p.permission_name
                    + CASE p.class WHEN 1 THEN N' ON OBJECT::' + QUOTENAME(OBJECT_SCHEMA_NAME(p.major_id)) + N'.' + QUOTENAME(OBJECT_NAME(p.major_id))
                                   WHEN 3 THEN N' ON SCHEMA::' + QUOTENAME(SCHEMA_NAME(p.major_id)) ELSE N'' END
                    + N' FROM ' + QUOTENAME(N'{literal}') + N' CASCADE;', N'')
                FROM sys.database_permissions p
                WHERE p.grantee_principal_id = USER_ID(N'{literal}') AND p.class IN (0, 1, 3) AND p.minor_id = 0
                  AND NOT (p.class = 0 AND p.permission_name = N'CONNECT');
                EXEC sys.sp_executesql @adaReset;
            END
            """;

        if (privileges.Count == 0 || privileges.Contains("ALL PRIVILEGES", StringComparer.OrdinalIgnoreCase))
        {
            sql += $"\nALTER ROLE [db_owner] ADD MEMBER {userIdentifier};";
        }
        else
        {
            sql += "\n" + string.Join(
                "\n",
                privileges.Select(privilege => BuildGrant(privilege, userIdentifier)));
        }

        return sql + "\nCOMMIT TRANSACTION;";
    }

    private static async Task<SqlConnection> OpenConnectionAsync(
        DatabaseConnectionProfile profile,
        string databaseName,
        CancellationToken cancellationToken)
    {
        try
        {
            var builder = new SqlConnectionStringBuilder
            {
                DataSource = profile.Host,
                InitialCatalog = databaseName,
                IntegratedSecurity = string.IsNullOrWhiteSpace(profile.AdminPassword),
                UserID = string.IsNullOrWhiteSpace(profile.AdminPassword) ? string.Empty : profile.AdminUserName,
                Password = profile.AdminPassword,
                Encrypt = false,
                TrustServerCertificate = true,
                ConnectTimeout = 5
            };
            var connection = new SqlConnection(builder.ConnectionString);
            await connection.OpenAsync(cancellationToken);
            return connection;
        }
        catch (SqlException)
        {
            throw new AppException("database.connection_failed", 503, 503);
        }
    }

    private static async Task<IReadOnlyCollection<DatabaseRecordDto>> GetDatabasesAsync(
        SqlConnection connection,
        CancellationToken cancellationToken)
    {
        const string sql = """
            SELECT d.name, SUSER_SNAME(d.owner_sid), d.collation_name
            FROM sys.databases d
            WHERE d.database_id > 4 AND d.state_desc = 'ONLINE'
            ORDER BY d.name;
            """;
        var results = new List<DatabaseRecordDto>();
        await using var command = new SqlCommand(sql, connection);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            results.Add(new DatabaseRecordDto
            {
                Engine = "mssql",
                Name = reader.GetString(0),
                Owner = reader.IsDBNull(1) ? string.Empty : reader.GetString(1),
                Encoding = "UTF-16",
                Collation = reader.IsDBNull(2) ? string.Empty : reader.GetString(2)
            });
        }

        return results;
    }

    private static async Task<IReadOnlyCollection<DatabaseUserDto>> GetUsersAsync(
        SqlConnection connection,
        CancellationToken cancellationToken)
    {
        // Sistem/yerleşik principal'ları GİZLE: 'sa' (sysadmin — motor admin), guest/dbo/sys/INFORMATION_SCHEMA,
        // sertifika (##), Windows servis/otorite hesapları. Kullanıcıya yalnız gerçek, yönetilebilir login'ler gösterilir.
        const string sql = """
            SELECT name, is_disabled
            FROM sys.server_principals
            WHERE type IN ('S', 'U', 'G')
              AND name NOT LIKE '##%'
              AND name NOT LIKE 'NT SERVICE\%'
              AND name NOT LIKE 'NT AUTHORITY\%'
              AND name NOT IN ('sa', 'guest', 'dbo', 'sys', 'INFORMATION_SCHEMA', 'public')
            ORDER BY name;
            """;
        var results = new List<DatabaseUserDto>();
        await using var command = new SqlCommand(sql, connection);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            results.Add(new DatabaseUserDto
            {
                Engine = "mssql",
                UserName = reader.GetString(0),
                Host = "Windows / SQL Login",
                CanLogin = !reader.GetBoolean(1)
            });
        }

        return results;
    }

    private static async Task ExecuteAsync(
        SqlConnection connection,
        string sql,
        CancellationToken cancellationToken,
        bool deletingDatabase = false)
    {
        try
        {
            await using var command = new SqlCommand(sql, connection);
            await command.ExecuteNonQueryAsync(cancellationToken);
        }
        catch (SqlException exception)
        {
            throw MapCommandException(exception.Number, deletingDatabase, exception.State, exception.Message);
        }
    }

    internal static AppException MapCommandException(int number, bool deletingDatabase = false, byte state = 0, string message = "") => number switch
    {
        // DDL triggers can also throw 50001. Only our visibility-checked signal can
        // complete cleanup; unrelated or combined SQL errors must remain failures.
        50001 when deletingDatabase && state == 173 &&
                   string.Equals(message, "AdaPanel.DatabaseDeletion.AbsenceConfirmed", StringComparison.Ordinal)
            => AppException.Gone("database.database_not_found"),
        1801 => new AppException("database.database_already_exists", 409, 409),
        15025 => new AppException("database.user_already_exists", 409, 409),
        4060 or 911 or 50001 => new AppException("database.database_not_found", 404, 404),
        _ => new AppException("database.configuration_failed", 500, 500)
    };

    private static string BuildGrant(string privilege, string userIdentifier)
    {
        return privilege.ToUpperInvariant() switch
        {
            "CREATE" => $"GRANT CREATE TABLE TO {userIdentifier};",
            "ALTER" => $"GRANT ALTER TO {userIdentifier};",
            _ => $"GRANT {privilege.ToUpperInvariant()} TO {userIdentifier};"
        };
    }

    private static string QuoteIdentifier(string value) => $"[{value.Replace("]", "]]")}]";

    private static string EscapeLiteral(string value) => value.Replace("'", "''");
}
