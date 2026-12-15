using System.Text.Json;
using System.Text.RegularExpressions;
using AdaPanel.Core.Common;
using AdaPanel.Core.Dtos.Databases;
using AdaPanel.Core.Entities;
using AdaPanel.Core.Enums;
using AdaPanel.Core.Interfaces;
using AdaPanel.Data.Persistence;
using AdaPanel.Infrastructure.Support;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Microsoft.Win32;

namespace AdaPanel.Infrastructure.Database;

internal sealed partial class DatabaseService(
    AdaPanelDbContext dbContext,
    ISecretProtector secretProtector,
    DatabaseCredentialStore credentialStore,
    ISiteDatabaseLinkService siteDatabaseLinks,
    IEnumerable<IDatabaseEngineProvider> providers,
    JsonFileStore? restoreFileStore = null) : IDatabaseService
{
    private static readonly JsonSerializerOptions SerializerOptions = new(JsonSerializerDefaults.Web)
    {
        PropertyNameCaseInsensitive = true
    };

    private const string GeneratedPasswordKey = DatabaseProfiles.GeneratedPasswordKey;
    private const string AdminUserKey = DatabaseProfiles.AdminUserKey;
    private const string AdminPortKey = DatabaseProfiles.AdminPortKey;
    private const string SystemDetectedKey = DatabaseProfiles.SystemDetectedKey;

    public async Task<IReadOnlyCollection<DatabaseEngineStatusDto>> GetEnginesAsync(CancellationToken cancellationToken = default)
    {
        var result = new List<DatabaseEngineStatusDto>();

        foreach (var engine in new[] { DbEngine.MariaDb, DbEngine.MySql, DbEngine.PostgreSql })
        {
            var descriptor = ResolveDescriptor(engine);
            var component = await dbContext.InstalledComponents.FirstOrDefaultAsync(
                item => item.ComponentId == descriptor.ComponentId && item.Status == ComponentInstallStatus.Installed,
                cancellationToken);

            if (component is null)
            {
                result.Add(new DatabaseEngineStatusDto
                {
                    Engine = descriptor.EngineKey,
                    DisplayName = descriptor.DisplayName,
                    Installed = false,
                    SupportsHardening = SupportsHardening(descriptor.EngineKey)
                });
                continue;
            }

            var configuration = ReadProtectedConfiguration(component);
            result.Add(BuildEngineStatus(descriptor, component, configuration));
        }

        // Microsoft SQL Server entegre kimlik doğrulamayla yönetildiği için parola gerekmez.
        try
        {
            var mssql = ResolveMsSqlProfile();
            result.Add(new DatabaseEngineStatusDto
            {
                Engine = mssql.EngineKey,
                DisplayName = mssql.DisplayName,
                Installed = true,
                Ready = true,
                SystemDetected = true,
                Host = mssql.Host,
                Port = mssql.Port,
                AdminUserName = mssql.AdminUserName
            });
        }
        catch (AppException)
        {
            // MSSQL kurulu değil; listeye eklemiyoruz.
        }

        return result;
    }

    public async Task<DatabaseEngineStatusDto> RegisterCredentialsAsync(
        RegisterDatabaseCredentialsRequest request,
        CancellationToken cancellationToken = default)
    {
        var engine = ParseEngine(request.Engine);
        if (engine == DbEngine.MsSql)
        {
            // MSSQL entegre güvenlik kullanır; ayrı kimlik bilgisi gerekmez.
            throw new AppException("database.engine_not_supported", 400, 400);
        }

        if (string.IsNullOrWhiteSpace(request.Password))
        {
            throw new AppException("database.admin_password_missing", 400, 400);
        }

        using var mutation = await DatabaseLifecycle.EnterEngineAsync(request.Engine, cancellationToken);

        var descriptor = ResolveDescriptor(engine);
        var component = await dbContext.InstalledComponents.FirstOrDefaultAsync(
            item => item.ComponentId == descriptor.ComponentId && item.Status == ComponentInstallStatus.Installed,
            cancellationToken)
            ?? throw new AppException("database.engine_not_installed", 404, 404);

        var adminUser = string.IsNullOrWhiteSpace(request.AdminUserName)
            ? descriptor.AdminUserName
            : NormalizeUserName(request.AdminUserName, engine);
        var port = request.Port > 0 ? request.Port : DefaultExternalPort(engine);

        var profile = new DatabaseConnectionProfile(
            engine,
            descriptor.EngineKey,
            descriptor.DisplayName,
            descriptor.ComponentId,
            component.ServiceName,
            "127.0.0.1",
            port,
            adminUser,
            request.Password,
            descriptor.SupportsHostScopedUsers,
            component.InstallDir);

        var configuration = ReadProtectedConfiguration(component);

        // Kimlik bilgilerini GERÇEKTEN bağlanarak doğrula; yanlışsa kaydetme.
        try
        {
            if ((engine is DbEngine.MySql or DbEngine.MariaDb) &&
                !await ResolveProvider(engine).VerifyAdminPasswordAsync(profile, cancellationToken))
                throw new AppException("database.credentials_invalid", 400, 400);
            await ResolveProvider(engine).GetWorkspaceAsync(profile, cancellationToken);
        }
        catch (AppException)
        {
            throw;
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            throw new AppException("database.credentials_invalid", 400, 400, exception.Message);
        }

        // Mevcut yapılandırmayı koru (systemDetected vb.), yalnız kimlik bilgilerini ekle/güncelle.
        configuration[GeneratedPasswordKey] = request.Password;
        configuration[AdminUserKey] = adminUser;
        configuration[AdminPortKey] = port.ToString();
        configuration.Remove(DatabaseProfiles.PendingAdminPasswordKey);
        await SaveAdminConfigurationAsync(component, configuration, cancellationToken);

        return BuildEngineStatus(descriptor, component, configuration);
    }

    public async Task<DatabaseWorkspaceDto> GetWorkspaceAsync(string engine, CancellationToken cancellationToken = default)
    {
        var dbEngine = ParseEngine(engine);
        var profile = await ResolveConnectionProfileAsync(dbEngine, cancellationToken);
        return await ResolveProvider(dbEngine).GetWorkspaceAsync(profile, cancellationToken);
    }


    /// <summary>
    /// Tek veritabanının detay kartı.
    /// <para>
    /// Liste ekranı bunu VERİTABANI BAŞINA, kart açıldığında çeker. Boyutu liste sorgusuna
    /// katmak, on veritabanlı bir sunucuda sayfa açılışını information_schema'nın en yavaş
    /// sütunlarına bağlardı — oysa kullanıcı çoğu zaman tek bir veritabanının boyutunu merak eder.
    /// </para>
    /// </summary>
    public async Task<DatabaseDetailDto> GetDetailAsync(string engine, string databaseName, CancellationToken cancellationToken = default)
    {
        var dbEngine = ParseEngine(engine);
        var profile = await ResolveConnectionProfileAsync(dbEngine, cancellationToken);
        var name = NormalizeDatabaseName(databaseName);

        if (dbEngine is not (DbEngine.MariaDb or DbEngine.MySql))
        {
            // Diğer motorlarda ayrıntı okuyucu yok. Uydurma bir kart göstermek yerine bağlantı
            // ucunu verip boyutu BİLİNMİYOR bırakırız — yanlış bilgi, bilgi yokluğundan kötüdür.
            return new DatabaseDetailDto
            {
                Engine = profile.EngineKey,
                Name = name,
                Host = "localhost",
                Port = profile.Port,
                EngineName = profile.DisplayName,
                SiteName = await ResolveLinkedSiteAsync(profile.EngineKey, name, cancellationToken)
            };
        }

        return await MySqlDetailReader.ReadAsync(
            profile,
            name,
            await ResolveLinkedSiteAsync(profile.EngineKey, name, cancellationToken),
            cancellationToken);
    }

    public async Task<DatabaseCheckResultDto> CheckAndRepairAsync(
        string engine,
        string databaseName,
        IReadOnlyCollection<string> repairTables,
        CancellationToken cancellationToken = default)
    {
        var dbEngine = ParseEngine(engine);
        if (dbEngine is not (DbEngine.MariaDb or DbEngine.MySql))
        {
            throw new AppException("database.check_not_supported", 400, 400);
        }

        var profile = await ResolveConnectionProfileAsync(dbEngine, cancellationToken);

        return await MySqlMaintenanceRunner.RunAsync(
            profile,
            profile.EngineKey,
            NormalizeDatabaseName(databaseName),
            repairTables ?? [],
            cancellationToken);
    }

    /// <summary>Bağlı site; yoksa boş, kayıt okunamadıysa bilinmiyor (null).</summary>
    private async Task<string?> ResolveLinkedSiteAsync(string engineKey, string databaseName, CancellationToken cancellationToken)
    {
        try
        {
            var baglar = await siteDatabaseLinks.GetAllAsync(cancellationToken);
            return baglar.FirstOrDefault(bag =>
                DatabaseResourceIdentity.Same(bag.Engine, bag.DatabaseName, engineKey, databaseName))?.SiteName ?? string.Empty;
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            // Keep the size/card usable, but never report a failed read as unlinked.
            return null;
        }
    }

    public async Task<DatabaseHardeningReport> HardenAdminAccountsAsync(string engine, CancellationToken cancellationToken = default)
    {
        var dbEngine = ParseEngine(engine);

        // DESTEKLENMEYEN MOTORDA "BASARILI" DONMEZ.
        //
        // Sertleştirme adımlarının hepsi MySQL/MariaDB'ye özgü (anonim kullanıcılar, uzak root@'%',
        // parolasız root, boş 'test' veritabanı). Diğer motorlarda aşağıdaki blok atlanıyor ve
        // metot BOŞ LİSTE dönüyordu; uç bunu "sertleştirildi" diye raporluyor, denetim günlüğü de
        // "güvensiz yönetici hesabı bulunamadı" yazıyordu. Yani hiçbir şey bakılmamışken kullanıcıya
        // "baktık, temiz" deniyordu — sunucusunu güvende sanmasına yol açan bir yanlış bilgi.
        //
        // Aynı kararın karşılığı CheckAndRepairAsync'te zaten var (database.check_not_supported).
        if (dbEngine is not (DbEngine.MariaDb or DbEngine.MySql))
        {
            throw new AppException("database.harden_not_supported", 400, 400);
        }

        using var mutation = await DatabaseLifecycle.EnterEngineAsync(engine, cancellationToken);
        var provider = ResolveProvider(dbEngine);
        var results = new List<string>();

        // K2 (parolasız-root açığı) — yalnız MySQL/MariaDB. Boş parolaya İZİN VEREREK profil kur (parolasız
        // root'a bağlanabilmek için); root parolasızsa Plesk gibi güçlü parola ATA (atomik). Sonra güvensiz
        // hesapları (anonim + uzak root) ve boş 'test' db'sini temizle (mysql_secure_installation eşi).
        if (dbEngine is DbEngine.MariaDb or DbEngine.MySql)
        {
            var profile = await DatabaseProfiles.ResolveAsync(dbContext, secretProtector, dbEngine,
                cancellationToken, allowEmptyPassword: true, allowPendingPassword: true);
            var component = await dbContext.InstalledComponents.FirstAsync(
                item => item.ComponentId == profile.ComponentId && item.Status == ComponentInstallStatus.Installed, cancellationToken);
            var configuration = ReadProtectedConfiguration(component);
            if (configuration.ContainsKey(DatabaseProfiles.PendingAdminPasswordKey))
                profile = await ReconcileRootPasswordAsync(component, configuration, profile, provider, cancellationToken);
            if (string.IsNullOrWhiteSpace(profile.AdminPassword))
            {
                profile = await SetRootPasswordAtomicAsync(dbEngine, profile, results, cancellationToken);
            }

            var rapor = await provider.HardenAdminAccountsAsync(profile, cancellationToken);

            // Kök parolası atama adımının çıktısı (results) da rapora katılır: o adım gerçekten
            // yapılan bir iştir ve kaydından düşmemeli.
            return new DatabaseHardeningReport
            {
                Applied = [.. results, .. rapor.Applied],
                Failed = rapor.Failed,
                Unverified = rapor.Unverified,
                Measured = rapor.Measured
            };
        }

        var otherProfile = await ResolveConnectionProfileAsync(dbEngine, cancellationToken);
        return await provider.HardenAdminAccountsAsync(otherProfile, cancellationToken);
    }

    // Persist both possibilities before SQL; only a verified result becomes an active profile.
    private async Task<DatabaseConnectionProfile> SetRootPasswordAtomicAsync(
        DbEngine dbEngine,
        DatabaseConnectionProfile oldProfile,
        List<string> results,
        CancellationToken cancellationToken)
    {
        var descriptor = ResolveDescriptor(dbEngine);
        var component = await dbContext.InstalledComponents.FirstOrDefaultAsync(
            item => item.ComponentId == descriptor.ComponentId && item.Status == ComponentInstallStatus.Installed,
            cancellationToken) ?? throw new AppException("database.engine_not_installed", 404, 404);

        var configuration = ReadProtectedConfiguration(component);
        var newPassword = GenerateStrongDbPassword();
        configuration[DatabaseProfiles.PendingAdminPasswordKey] = newPassword;
        await SaveAdminConfigurationAsync(component, configuration, cancellationToken);

        try
        {
            // 2) MariaDB'ye UYGULA (eski/boş parolayla bağlan) + yeni parolayla DOĞRULA.
            await ResolveProvider(dbEngine).SetRootPasswordAsync(oldProfile, newPassword, cancellationToken);
            configuration[GeneratedPasswordKey] = newPassword;
            configuration.Remove(DatabaseProfiles.PendingAdminPasswordKey);
            using (var publication = new CancellationTokenSource(TimeSpan.FromSeconds(30)))
                await SaveAdminConfigurationAsync(component, configuration, publication.Token);
            results.Add("root@localhost: guclu parola ayarlandi (panel uretti; phpMyAdmin/araclar otomatik kullanir)");
            return oldProfile with { AdminPassword = newPassword };
        }
        catch
        {
            // The SQL result may be unknown, including after cancellation. A fresh bounded
            // check can identify a usable credential; otherwise keep durable pending state.
            configuration[GeneratedPasswordKey] = oldProfile.AdminPassword;
            configuration[DatabaseProfiles.PendingAdminPasswordKey] = newPassword;
            try
            {
                using var recovery = new CancellationTokenSource(TimeSpan.FromSeconds(30));
                await ReconcileRootPasswordAsync(component, configuration, oldProfile, ResolveProvider(dbEngine), recovery.Token);
            }
            catch { /* Preserve the original error; persisted pending state blocks ordinary profiles. */ }
            throw;
        }
    }

    private async Task<DatabaseConnectionProfile> ReconcileRootPasswordAsync(InstalledComponent component,
        Dictionary<string, string> configuration, DatabaseConnectionProfile oldProfile,
        IDatabaseEngineProvider provider, CancellationToken cancellationToken)
    {
        var candidate = configuration[DatabaseProfiles.PendingAdminPasswordKey];
        foreach (var password in new[] { candidate, oldProfile.AdminPassword }.Distinct(StringComparer.Ordinal))
        {
            var profile = oldProfile with { AdminPassword = password };
            bool verified;
            try { verified = await provider.VerifyAdminPasswordAsync(profile, cancellationToken); }
            catch (Exception exception) when (exception is not OperationCanceledException) { continue; }
            if (!verified) continue;
            configuration[GeneratedPasswordKey] = password;
            configuration.Remove(DatabaseProfiles.PendingAdminPasswordKey);
            await SaveAdminConfigurationAsync(component, configuration, cancellationToken);
            return profile;
        }
        throw new AppException("database.admin_password_unverified", 409, 409);
    }

    private async Task SaveAdminConfigurationAsync(InstalledComponent component, Dictionary<string, string> configuration,
        CancellationToken cancellationToken)
    {
        var originalJson = component.ProtectedConfigurationJson;
        var originalUpdatedAt = component.UpdatedAtUtc;
        try
        {
            component.ProtectedConfigurationJson = secretProtector.Protect(JsonSerializer.Serialize(configuration, SerializerOptions));
            component.UpdatedAtUtc = DateTime.UtcNow;
            await dbContext.SaveChangesAsync(cancellationToken);
        }
        catch
        {
            // EF's tracked entity must not advertise a confirmation that failed to persist.
            component.ProtectedConfigurationJson = originalJson;
            component.UpdatedAtUtc = originalUpdatedAt;
            throw;
        }
    }

    // K2 root parolası: güçlü, belirsiz karakter içermeyen, bağlantı-dizesi güvenli (özel karakter yok) 28 hane.
    private static string GenerateStrongDbPassword()
    {
        const string alphabet = "ABCDEFGHJKLMNPQRSTUVWXYZabcdefghijkmnopqrstuvwxyz23456789";
        var bytes = System.Security.Cryptography.RandomNumberGenerator.GetBytes(28);
        var chars = new char[28];
        for (var index = 0; index < bytes.Length; index++)
        {
            chars[index] = alphabet[bytes[index] % alphabet.Length];
        }

        return new string(chars);
    }

    public Task<DatabaseWorkspaceDto> CreateDatabaseAsync(
        CreateDatabaseRequest request,
        CancellationToken cancellationToken = default) =>
        CreateDatabaseAsync(request, _ => Task.CompletedTask, _ => Task.CompletedTask, cancellationToken);

    public async Task<DatabaseWorkspaceDto> CreateDatabaseAsync(
        CreateDatabaseRequest request,
        Func<CancellationToken, Task> beforeCreate,
        Func<CancellationToken, Task> afterCreate,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(beforeCreate);
        ArgumentNullException.ThrowIfNull(afterCreate);
        var dbEngine = ParseEngine(request.Engine);
        var databaseName = NormalizeDatabaseName(request.Name);

        // KULLANICI ADI, VERİTABANI OLUŞTURULMADAN ÖNCE DOĞRULANIR.
        //
        // ÖLÇÜLEN HATA: doğrulama CREATE DATABASE'den SONRA yapılıyordu. MySQL'in 32 karakter
        // sınırını aşan bir adda veritabanı oluşuyor, CREATE USER 1470 ile düşüyor ve geri alma
        // olmadığı için sunucuda sahipsiz bir veritabanı kalıyordu. Doğrulamayı öne almak, o
        // durumun DOĞMASINI engeller — telafi etmekten iyidir.
        var newUser = string.IsNullOrWhiteSpace(request.UserName)
            ? string.Empty
            : NormalizeUserName(request.UserName, dbEngine);

        using var mutation = await DatabaseLifecycle.EnterResourceAsync(request.Engine, databaseName, cancellationToken);
        var profile = await ResolveConnectionProfileAsync(dbEngine, cancellationToken);
        var provider = ResolveProvider(dbEngine);

        using var account = newUser.Length == 0 ? null
            : await DatabaseLifecycle.EnterAccountAsync(mutation, request.Engine, newUser, cancellationToken);
        // Account waits can outlive the original authorization or quota snapshot. Invoke
        // once at the final provider boundary: site callers also acquire their pin here.
        await beforeCreate(cancellationToken);
        cancellationToken.ThrowIfCancellationRequested();
        // A failed or uncertain CREATE must never authorize DROP of a pre-existing database.
        await provider.CreateDatabaseAsync(profile, databaseName, cancellationToken);
        var newUserHost = NewUserHost(dbEngine);
        var userCreated = false;
        var linkAttempted = false;
        try
        {
            if (restoreFileStore is not null && dbEngine is (DbEngine.MariaDb or DbEngine.MySql))
                await RestoreJournal().ClearForNewDatabaseAsync(profile.EngineKey, databaseName, cancellationToken);
            if (newUser.Length > 0)
            {
                await provider.CreateUserAsync(profile, newUser, request.Password, newUserHost, cancellationToken);
                userCreated = true;
                await credentialStore.RecordCreatedAsync(profile.EngineKey, newUser, newUserHost, databaseName, request.Password, cancellationToken);
                await GrantWithReferenceAsync(provider, profile, databaseName, newUser, newUserHost,
                    NormalizePrivileges(["ALL PRIVILEGES"], dbEngine), cancellationToken);
            }

            if (!string.IsNullOrWhiteSpace(request.SiteName))
            {
                linkAttempted = true;
                await siteDatabaseLinks.LinkAsync(request.Engine, databaseName, request.SiteName, cancellationToken);
            }
            var workspace = await provider.GetWorkspaceAsync(profile, cancellationToken);
            // Ownership publication belongs to this same lease and compensation boundary.
            await afterCreate(cancellationToken);
            return workspace;
        }
        catch (Exception original)
        {
            var failures = new List<string>();
            var databaseGone = await CleanupDatabaseStepAsync("database",
                token => provider.DeleteDatabaseAsync(profile, databaseName, token), failures);
            if (databaseGone)
            {
                if (linkAttempted)
                    await CleanupDatabaseStepAsync("site-link", token => siteDatabaseLinks.UnlinkAsync(profile.EngineKey, databaseName, token), failures);
                if (userCreated)
                {
                    await CleanupDatabaseStepAsync("credentials", token => credentialStore.RemoveDatabaseAsync(profile.EngineKey, databaseName, token), failures);
                    await CleanupDatabaseStepAsync("user", async token =>
                    {
                        if (!await credentialStore.IsUserReferencedAsync(profile.EngineKey, newUser, newUserHost, token))
                            await provider.DeleteUserAsync(profile, newUser, newUserHost, token);
                    }, failures);
                }
            }
            // If DROP failed, keep any link/login metadata for recovery of the surviving DB.
            if (failures.Count > 0)
                throw new AppException("database.create_cleanup_incomplete", 500, 500,
                    $"engine={profile.EngineKey}; database={databaseName}; cause={FailureCode(original)}; cleanup={string.Join(", ", failures)}");
            throw;
        }
    }

    private static string FailureCode(Exception exception) =>
        exception is AppException app ? app.MessageKey : exception.GetType().Name;

    private static async Task<bool> CleanupDatabaseStepAsync(
        string step, Func<CancellationToken, Task> cleanup, List<string> failures)
    {
        // The request may already be cancelled. Bound each independent recovery step,
        // without allowing one failed step to suppress all remaining cleanup.
        using var cleanupCancellation = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        try { await cleanup(cleanupCancellation.Token); return true; }
        catch (AppException exception) when (exception.ResourceAlreadyGone) { return true; }
        catch (Exception exception) { failures.Add($"{step}:{FailureCode(exception)}"); return false; }
    }

    // Var olan bir veritabanı+kullanıcıyı panele TANIT (import): erişimi garanti et (eksikse GRANT ALL) ve
    // kullanıcının parolasını sakla → phpMyAdmin "bu kullanıcı olarak aç" + panel yönetimi (yedek/şifre/yetki).
    // Harici (uygulama/elle oluşturulmuş) DB'ler panelde LİSTELENİR ama sahibi/credential'ı izlenmez; bu onu bağlar.
    // Kullanıcı zaten var olmalı (yoksa "Kullanıcı ekle" + veritabanı seçimini kullan).
    public async Task<DatabaseWorkspaceDto> ImportDatabaseAsync(ImportDatabaseRequest request, CancellationToken cancellationToken = default)
    {
        var dbEngine = ParseEngine(request.Engine);
        var databaseName = NormalizeDatabaseName(request.DatabaseName);
        using var mutation = await DatabaseLifecycle.EnterResourceAsync(request.Engine, databaseName, cancellationToken);
        var profile = await ResolveConnectionProfileAsync(dbEngine, cancellationToken);
        var provider = ResolveProvider(dbEngine);
        var userName = NormalizeUserName(request.UserName, dbEngine);

        using var account = await DatabaseLifecycle.EnterAccountAsync(mutation, request.Engine, userName, cancellationToken);
        // HOST TAHMİN EDİLMEZ, MOTORDAN OKUNUR.
        //
        // Eskiden burada `NormalizeAllowedHost(request.Host)` vardı ve boş gelen host `%` oluyordu;
        // arayüz de zaten `host: "%"` SABİTİNİ gönderiyordu. Panelin kendi kullanıcıları ise
        // `localhost`'ta duruyor (MySqlAccountHosts.SafeCreationHost) → yetki var olmayan bir
        // hesaba yazılıyor, kimlik kaydına `%` düşüyor ve silme yanlış hesabı hedefliyordu.
        // GrantAccessAsync bu dersi zaten almıştı; içe aktarma yolu atlanmıştı.
        var targetHosts = string.IsNullOrWhiteSpace(request.Host)
            ? await ResolveExistingHostsAsync(provider, profile, userName, cancellationToken)
            : [NormalizeAllowedHost(request.Host)];

        var fullPrivileges = NormalizePrivileges(["ALL PRIVILEGES"], dbEngine);
        foreach (var host in targetHosts)
        {
            await GrantWithReferenceAsync(provider, profile, databaseName, userName, host, fullPrivileges, cancellationToken);
        }

        // Kimlik kaydına YEREL hesap yazılır (varsa). Kayıt phpMyAdmin'in "bu kullanıcı olarak aç"
        // akışı ve DB silinirken sahibi bulmak için kullanılıyor; ikisi de panelin MOTORA YEREL
        // bağlandığı hesabı ister. Yerel hesap yoksa okunan ilk hesap yazılır — uydurulmuş bir
        // değer değil, ÖLÇÜLMÜŞ bir hesap.
        var credentialHost = targetHosts.FirstOrDefault(MySqlAccountHosts.IsLocal) ?? targetHosts[0];
        using (var publication = new CancellationTokenSource(TimeSpan.FromSeconds(30)))
            await credentialStore.UpsertAsync(profile.EngineKey, userName, credentialHost, databaseName, request.Password, publication.Token);
        cancellationToken.ThrowIfCancellationRequested();

        // Site bağı: içe aktarılan DB de bir siteye bağlanabilir → site silinince cascade ile gider.
        if (!string.IsNullOrWhiteSpace(request.SiteName))
        {
            await siteDatabaseLinks.LinkAsync(request.Engine, databaseName, request.SiteName, cancellationToken);
        }

        return await provider.GetWorkspaceAsync(profile, cancellationToken);
    }

    public Task DeleteDatabaseAsync(string engine, string name, CancellationToken cancellationToken = default) =>
        DeleteDatabaseAsync(engine, name, _ => Task.CompletedTask, _ => Task.CompletedTask, cancellationToken);

    public async Task DeleteDatabaseAsync(
        string engine,
        string name,
        Func<CancellationToken, Task> beforeDelete,
        Func<CancellationToken, Task> afterDelete,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(beforeDelete);
        ArgumentNullException.ThrowIfNull(afterDelete);
        var dbEngine = ParseEngine(engine);
        var databaseName = NormalizeDatabaseName(name);
        using var mutation = await DatabaseLifecycle.EnterResourceAsync(engine, databaseName, cancellationToken);
        var profile = await ResolveConnectionProfileAsync(dbEngine, cancellationToken);
        var provider = ResolveProvider(dbEngine);

        // Usage/password records alone cannot authorize DROP USER. Only a confirmed panel
        // CREATE may do so; several such accounts can legitimately share the same database.
        var candidates = await credentialStore.FindCleanupAccountsAsync(profile.EngineKey, databaseName, cancellationToken);
        var accounts = new List<IDisposable>();
        try
        {
            foreach (var candidate in candidates.DistinctBy(item => DatabaseAccountIdentity.FamilyKey(engine, item.UserName))
                         .OrderBy(item => DatabaseAccountIdentity.FamilyKey(engine, item.UserName), StringComparer.Ordinal))
                accounts.Add(await DatabaseLifecycle.EnterAccountAsync(mutation, engine, candidate.UserName, cancellationToken));
            // A standalone account deletion may remove the association while we wait.
            var owners = (await credentialStore.FindCleanupAccountsAsync(profile.EngineKey, databaseName, cancellationToken))
                .Where(current => candidates.Any(previous => DatabaseAccountIdentity.Same(engine, previous.UserName, previous.Host,
                    engine, current.UserName, current.Host))).ToArray();

            // Account cleanup may have waited after the resource lease was acquired. Run
            // the final authority check after every wait and before the irreversible DROP.
            await beforeDelete(cancellationToken);
            try { await provider.DeleteDatabaseAsync(profile, databaseName, cancellationToken); }
            catch (AppException exception) when (exception.ResourceAlreadyGone) { }

            var failures = new List<string>();
            await CleanupDatabaseStepAsync("credentials", token => credentialStore.RemoveDatabaseAsync(profile.EngineKey, databaseName, token), failures);
            await CleanupDatabaseStepAsync("site-link", token => siteDatabaseLinks.UnlinkAsync(engine, databaseName, token), failures);
            foreach (var owner in owners)
            {
                var dropped = false;
                var userStepOk = await CleanupDatabaseStepAsync("user", async token =>
                {
                    if (!await credentialStore.IsUserReferencedAsync(profile.EngineKey, owner.UserName, owner.Host, token))
                    {
                        await provider.DeleteUserAsync(profile, owner.UserName, owner.Host, token);
                        dropped = true;
                    }
                }, failures);
                if (userStepOk && dropped)
                    await CleanupDatabaseStepAsync("remote-access", token => ForgetRemoteAccessAsync(provider, profile, owner.UserName, token), failures);
            }
            // The physical DB is confirmed gone even if another cleanup step failed.
            await CleanupDatabaseStepAsync("ownership", afterDelete, failures);
            if (failures.Count > 0)
                throw new AppException("database.delete_cleanup_incomplete", 500, 500,
                    $"engine={profile.EngineKey}; database={databaseName}; cleanup={string.Join(", ", failures)}");
        }
        finally
        {
            for (var index = accounts.Count - 1; index >= 0; index--) accounts[index].Dispose();
        }
    }

    public async Task DeleteUserAsync(string engine, string userName, string host, CancellationToken cancellationToken = default)
    {
        var dbEngine = ParseEngine(engine);
        var normalizedUser = NormalizeUserName(userName, dbEngine);
        var allowedHost = NormalizeAllowedHost(host);
        using var mutation = await DatabaseLifecycle.EnterSharedEngineAsync(engine, cancellationToken);
        using var account = await DatabaseLifecycle.EnterAccountAsync(mutation, engine, normalizedUser, cancellationToken);
        var profile = await ResolveConnectionProfileAsync(dbEngine, cancellationToken);
        try { await ResolveProvider(dbEngine).DeleteUserAsync(profile, normalizedUser, allowedHost, cancellationToken); }
        catch (AppException exception) when (exception.ResourceAlreadyGone) { }
        // Öksüz kimlik kaydı kalmasın (kullanıcı silinince phpMyAdmin parolası da gitmeli).
        var failures = new List<string>();
        await CleanupDatabaseStepAsync("credentials", token => credentialStore.RemoveUserAsync(profile.EngineKey, normalizedUser, allowedHost, token), failures);
        // The account is really gone: drop its remote access record and recompute the firewall rule.
        await CleanupDatabaseStepAsync("remote-access", token => ForgetRemoteAccessAsync(ResolveProvider(dbEngine), profile, normalizedUser, token), failures);
        if (failures.Count > 0)
            throw new AppException(
                failures.Any(item => item.StartsWith("remote-access:", StringComparison.Ordinal))
                    ? "database.user_delete_remote_cleanup_incomplete" : "database.user_delete_cleanup_incomplete",
                500, 500, $"engine={profile.EngineKey}; user={normalizedUser}; cleanup={string.Join(", ", failures)}");
    }

    public async Task<IReadOnlyCollection<DatabaseUserLockDto>> GetUserLocksAsync(
        string engine, IReadOnlyCollection<string> databaseNames, CancellationToken cancellationToken = default)
    {
        var dbEngine = ParseEngine(engine);
        if (dbEngine is not (DbEngine.MySql or DbEngine.MariaDb))
            throw new NotSupportedException("Database account lock is supported only for MariaDB/MySQL.");
        using var mutation = await DatabaseLifecycle.EnterSharedEngineAsync(engine, cancellationToken);
        var profile = await ResolveConnectionProfileAsync(dbEngine, cancellationToken);
        return await ResolveProvider(dbEngine).GetUserLocksAsync(profile, databaseNames, cancellationToken);
    }

    public async Task SetUserLockedAsync(string engine, string userName, string host, bool locked, CancellationToken cancellationToken = default)
    {
        var dbEngine = ParseEngine(engine);
        if (dbEngine is not (DbEngine.MySql or DbEngine.MariaDb))
            throw new NotSupportedException("Database account lock is supported only for MariaDB/MySQL.");
        using var mutation = await DatabaseLifecycle.EnterSharedEngineAsync(engine, cancellationToken);
        using var account = await DatabaseLifecycle.EnterAccountAsync(mutation, engine, userName, cancellationToken);
        var profile = await ResolveConnectionProfileAsync(dbEngine, cancellationToken);
        await ResolveProvider(dbEngine).SetUserLockedAsync(profile, userName, host, locked, cancellationToken);
    }

    public async Task<DatabaseWorkspaceDto> SetUserPasswordAsync(
        SetDatabaseUserPasswordRequest request,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(request.Password) || request.Password.Trim().Length < 6)
            throw new AppException("database.password_too_short", 400, 400);
        var dbEngine = ParseEngine(request.Engine);
        var userName = NormalizeUserName(request.UserName, dbEngine);
        var allowedHost = NormalizeAllowedHost(request.AllowedHost);
        using var mutation = await DatabaseLifecycle.EnterSharedEngineAsync(request.Engine, cancellationToken);
        using var account = await DatabaseLifecycle.EnterAccountAsync(mutation, request.Engine, userName, cancellationToken);
        var profile = await ResolveConnectionProfileAsync(dbEngine, cancellationToken);
        var provider = ResolveProvider(dbEngine);

        await credentialStore.BeginPasswordChangeAsync(profile.EngineKey, userName, allowedHost, request.Password, cancellationToken);
        await provider.SetUserPasswordAsync(profile, userName, request.Password, allowedHost, cancellationToken);
        using (var publication = new CancellationTokenSource(TimeSpan.FromSeconds(30)))
            await credentialStore.ConfirmPasswordChangeAsync(profile.EngineKey, userName, allowedHost, publication.Token);
        return await provider.GetWorkspaceAsync(profile, cancellationToken);
    }

    public async Task<DatabaseWorkspaceDto> CreateUserAsync(
        CreateDatabaseUserRequest request,
        CancellationToken cancellationToken = default)
    {
        var dbEngine = ParseEngine(request.Engine);
        var userName = NormalizeUserName(request.UserName, dbEngine);
        // OLUŞTURMA yolunda varsayılan YEREL'dir; NormalizeAllowedHost'un '%' varsayılanı ise var
        // olan hesabı adresleyen yollar (parola, silme, yetki) içindir ve orada değiştirilemez.
        var allowedHost = string.IsNullOrWhiteSpace(request.AllowedHost)
            ? NewUserHost(dbEngine)
            : NormalizeAllowedHost(request.AllowedHost);
        var grantedDatabase = string.IsNullOrWhiteSpace(request.DatabaseName) ? string.Empty : NormalizeDatabaseName(request.DatabaseName);
        using var mutation = grantedDatabase.Length == 0
            ? await DatabaseLifecycle.EnterSharedEngineAsync(request.Engine, cancellationToken)
            : await DatabaseLifecycle.EnterResourceAsync(request.Engine, grantedDatabase, cancellationToken);
        using var account = await DatabaseLifecycle.EnterAccountAsync(mutation, request.Engine, userName, cancellationToken);
        var profile = await ResolveConnectionProfileAsync(dbEngine, cancellationToken);
        var provider = ResolveProvider(dbEngine);

        // Only confirmed creation authorizes compensation. An existing/uncertain account
        // must never be dropped because a CREATE call failed.
        await provider.CreateUserAsync(profile, userName, request.Password, allowedHost, cancellationToken);
        try
        {
            await credentialStore.RecordCreatedAsync(profile.EngineKey, userName, allowedHost, grantedDatabase, request.Password, cancellationToken);
            if (grantedDatabase.Length > 0)
            {
                var fullPrivileges = NormalizePrivileges(["ALL PRIVILEGES"], dbEngine);
                await GrantWithReferenceAsync(provider, profile, grantedDatabase, userName, allowedHost, fullPrivileges, cancellationToken);
            }
            return await provider.GetWorkspaceAsync(profile, cancellationToken);
        }
        catch (Exception original)
        {
            await CleanupCreatedUserAsync(provider, profile, userName, allowedHost, original);
            throw;
        }
    }

    private async Task CleanupCreatedUserAsync(IDatabaseEngineProvider provider, DatabaseConnectionProfile profile,
        string userName, string host, Exception original)
    {
        var failures = new List<string>();
        var gone = await CleanupDatabaseStepAsync("user", token => provider.DeleteUserAsync(profile, userName, host, token), failures);
        if (gone)
            await CleanupDatabaseStepAsync("credentials", token => credentialStore.RemoveUserAsync(profile.EngineKey, userName, host, token), failures);
        if (failures.Count > 0)
            throw new AppException("database.user_create_cleanup_incomplete", 500, 500,
                $"engine={profile.EngineKey}; user={userName}; cause={FailureCode(original)}; cleanup={string.Join(", ", failures)}");
    }

    public async Task<DatabaseWorkspaceDto> GrantAccessAsync(
        GrantDatabaseAccessRequest request,
        CancellationToken cancellationToken = default)
    {
        var dbEngine = ParseEngine(request.Engine);
        var databaseName = NormalizeDatabaseName(request.DatabaseName);
        var userName = NormalizeUserName(request.UserName, dbEngine);
        var privileges = NormalizePrivileges(request.Privileges, dbEngine);
        using var mutation = await DatabaseLifecycle.EnterResourceAsync(request.Engine, databaseName, cancellationToken);
        using var account = await DatabaseLifecycle.EnterAccountAsync(mutation, request.Engine, userName, cancellationToken);
        var profile = await ResolveConnectionProfileAsync(dbEngine, cancellationToken);
        var provider = ResolveProvider(dbEngine);

        // Host verilmediyse TAHMİN EDİLMEZ, motordan okunur. Eski varsayılan '%' idi; hesap
        // yerelle sınırlıyken var olmayan bir hesaba yetki yazmaya çalışıyor ya da (GRANT'ın
        // hesap oluşturabildiği yapılandırmalarda) her yerden geçerli yeni bir hesap doğuruyordu.
        // Kullanıcının birden çok hesabı varsa (yerel + uzak) yetki HEPSİNE verilir: panel
        // kullanıcısı için bunlar tek bir kimliktir, birinde olup diğerinde olmayan yetki
        // "bazen çalışan bağlantı" demek olurdu.
        var targetHosts = string.IsNullOrWhiteSpace(request.AllowedHost)
            ? await ResolveExistingHostsAsync(provider, profile, userName, cancellationToken)
            : [NormalizeAllowedHost(request.AllowedHost)];

        foreach (var host in targetHosts)
        {
            await GrantWithReferenceAsync(provider, profile, databaseName, userName, host, privileges, cancellationToken);
        }

        return await provider.GetWorkspaceAsync(profile, cancellationToken);
    }

    private async Task GrantWithReferenceAsync(IDatabaseEngineProvider provider, DatabaseConnectionProfile profile,
        string databaseName, string userName, string host, IReadOnlyCollection<string> privileges, CancellationToken cancellationToken)
    {
        // Intent is durable before SQL runs. If SQL or confirmation fails, retain it:
        // removing an uncertain reference could delete an account already used by this DB.
        await credentialStore.BeginReferenceAsync(profile.EngineKey, userName, host, databaseName, cancellationToken);
        await provider.GrantAccessAsync(profile, databaseName, userName, host, privileges, cancellationToken);
        using var publication = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        await credentialStore.ConfirmReferenceAsync(profile.EngineKey, userName, host, databaseName, publication.Token);
    }

    public async Task<DatabaseDumpResultDto> ExportDumpAsync(
        DatabaseDumpRequest request,
        CancellationToken cancellationToken = default)
    {
        var engine = ParseEngine(request.Engine);
        var profile = await ResolveConnectionProfileAsync(engine, cancellationToken);
        var databaseName = string.IsNullOrWhiteSpace(request.DatabaseName)
            ? string.Empty
            : NormalizeDatabaseName(request.DatabaseName);
        var targetPath = Path.GetFullPath(Environment.ExpandEnvironmentVariables(request.FilePath.Trim()));
        Directory.CreateDirectory(Path.GetDirectoryName(targetPath)!);

        if (request.PortableDefiners && engine is not (DbEngine.MariaDb or DbEngine.MySql))
            throw new AppException("database.definer_mysql_only", 400, 400);

        var result = engine switch
        {
            DbEngine.MariaDb or DbEngine.MySql => await ExportMySqlAsync(profile, databaseName, targetPath, request.SingleDatabase, cancellationToken),
            DbEngine.PostgreSql => await ExportPostgreSqlAsync(profile, databaseName, targetPath, cancellationToken),
            DbEngine.MsSql => await ExportMsSqlAsync(profile, databaseName, targetPath, cancellationToken),
            _ => throw new AppException("database.engine_not_supported", 400, 400)
        };

        if (!result.Success || !File.Exists(targetPath))
        {
            throw new AppException("database.dump_failed", 500, 500);
        }

        if (request.PortableDefiners)
        {
            // This is a NEW export, never an existing backup. Publish only a fully converted copy.
            var portable = targetPath + $".portable-{Guid.NewGuid():N}";
            try
            {
                await MySqlDefinerRewriter.RewriteAsync(targetPath, portable, cancellationToken);
                File.Move(portable, targetPath, overwrite: true);
            }
            catch (Exception error) when (error is InvalidDataException or NotSupportedException or System.Text.DecoderFallbackException)
            {
                throw new AppException("database.definer_conversion_failed", 422, 422, error.Message);
            }
            finally { if (File.Exists(portable)) File.Delete(portable); }
        }

        return new DatabaseDumpResultDto
        {
            Engine = profile.EngineKey,
            DatabaseName = databaseName,
            FilePath = targetPath,
            Size = new FileInfo(targetPath).Length
        };
    }

    public async Task<DatabaseDumpResultDto> ImportDumpAsync(
        DatabaseDumpRequest request,
        CancellationToken cancellationToken = default)
    {
        var engine = ParseEngine(request.Engine);
        var profile = await ResolveConnectionProfileAsync(engine, cancellationToken);
        var sourcePath = Path.GetFullPath(Environment.ExpandEnvironmentVariables(request.FilePath.Trim()));
        if (!File.Exists(sourcePath))
        {
            throw new AppException("backup.not_found", 404, 404);
        }

        var databaseName = string.IsNullOrWhiteSpace(request.DatabaseName)
            ? string.Empty
            : NormalizeDatabaseName(request.DatabaseName);
        // A SQL script can switch databases (USE / \\connect), even when the caller
        // supplies an initial database. Hold the engine lease for its actual scope.
        using var mutation = await DatabaseLifecycle.EnterEngineAsync(request.Engine, cancellationToken);
        if (engine is DbEngine.MariaDb or DbEngine.MySql)
        {
            if (request.RequireTargetOnly) await EnsureDumpWritesOnlyToAsync(sourcePath, databaseName, cancellationToken);
            await MySqlRestoreExecutor.ExecuteAsync(RestoreJournal(), profile.EngineKey, databaseName, sourcePath,
                request.AdaptDefiners, (input, ct) => ImportMySqlAsync(profile, databaseName, input, ct), cancellationToken,
                readInitialSqlMode: ct => MySqlImportSession.ReadSqlModeAsync(profile, ct));
            return DumpResult(profile.EngineKey, databaseName, sourcePath);
        }
        var result = engine switch
        {
            DbEngine.PostgreSql => await ImportPostgreSqlAsync(profile, databaseName, sourcePath, cancellationToken),
            DbEngine.MsSql => await ImportMsSqlAsync(profile, databaseName, sourcePath, cancellationToken),
            _ => throw new AppException("database.engine_not_supported", 400, 400)
        };

        if (!result.Success)
        {
            throw new AppException("database.restore_failed", 500, 500, TrimTransferError(result.StandardError));
        }

        return new DatabaseDumpResultDto
        {
            Engine = profile.EngineKey,
            DatabaseName = databaseName,
            FilePath = sourcePath,
            Size = new FileInfo(sourcePath).Length
        };
    }

    /// <summary>Test seam: tests never touch a real Windows Firewall.</summary>
    internal RemoteFirewall RemoteFirewall { get; init; } = new();

    private Task ForgetRemoteAccessAsync(IDatabaseEngineProvider provider, DatabaseConnectionProfile profile, string userName, CancellationToken token)
    {
        if (provider.RemoteAccessMechanism == "none") return Task.CompletedTask;
        var store = restoreFileStore ?? throw new InvalidOperationException("Persistent state is required to clean up remote access records.");
        return new RemoteAccessCleanup(store, RemoteFirewall).ForgetUserAsync(provider, profile, userName, token);
    }

    /// <summary>
    /// A dump made with <c>--databases</c> contains <c>USE source</c>: restoring it "into" another database
    /// silently rewrites the SOURCE and leaves the target untouched. Nothing runs if the dump can write elsewhere.
    /// </summary>
    internal static async Task EnsureDumpWritesOnlyToAsync(string sourcePath, string targetDatabase, CancellationToken cancellationToken)
    {
        var scan = await MySqlDumpScope.ScanAsync(sourcePath, cancellationToken);
        if (targetDatabase.Length == 0 || scan.Unknown ||
            scan.Databases.Any(name => !string.Equals(name, targetDatabase, StringComparison.OrdinalIgnoreCase)))
        {
            throw new AppException("database.dump_targets_other_database", 422, 422,
                scan.Unknown ? "The dump's write scope could not be determined; nothing was executed."
                    : $"The dump writes to: {string.Join(", ", scan.Databases)}; the requested target is '{targetDatabase}'. Nothing was executed.");
        }
    }

    private MySqlRestoreJournal RestoreJournal() => new(restoreFileStore ??
        throw new InvalidOperationException("Persistent restore state is required before executing a MySQL import."));

    private static DatabaseDumpResultDto DumpResult(string engine, string database, string path) => new()
    {
        Engine = engine, DatabaseName = database, FilePath = path, Size = new FileInfo(path).Length
    };

    public async Task<DatabaseTransferResultDto> TransferDatabaseAsync(
        DatabaseTransferRequest request,
        CancellationToken cancellationToken = default)
    {
        var engine = ParseEngine(request.Engine);
        if (engine is not (DbEngine.MariaDb or DbEngine.MySql))
        {
            // Sunucu taraflı taşıma yalnız MySQL/MariaDB için (mysqldump→mysql).
            throw new AppException("database.engine_not_supported", 400, 400);
        }

        var sourceHost = (request.SourceHost ?? string.Empty).Trim();
        var sourceUser = (request.SourceUserName ?? string.Empty).Trim();
        if (sourceHost.Length == 0 || sourceUser.Length == 0)
        {
            throw new AppException("database.transfer_source_required", 400, 400);
        }

        if (!IsCommandSafeTransferHost(sourceHost))
        {
            throw new AppException("database.invalid_host", 400, 400);
        }

        if (!IsCommandSafeTransferUser(sourceUser))
        {
            throw new AppException("database.invalid_user_name", 400, 400);
        }

        var sourcePort = request.SourcePort > 0 ? request.SourcePort : 3306;
        var sourceDatabase = NormalizeDatabaseName(request.SourceDatabase);
        var targetDatabase = string.IsNullOrWhiteSpace(request.TargetDatabase)
            ? sourceDatabase
            : NormalizeDatabaseName(request.TargetDatabase);

        using var mutation = await DatabaseLifecycle.EnterResourceAsync(request.Engine, targetDatabase, cancellationToken);
        var targetProfile = await ResolveConnectionProfileAsync(engine, cancellationToken);
        var provider = ResolveProvider(engine);
        var journal = RestoreJournal();
        await journal.EnsureCanStartAsync(targetProfile.EngineKey, targetDatabase, cancellationToken);

        // Hedef DB yoksa oluştur; varsa içine aktarmaya devam et.
        try
        {
            await provider.CreateDatabaseAsync(targetProfile, targetDatabase, cancellationToken);
            await journal.ClearForNewDatabaseAsync(targetProfile.EngineKey, targetDatabase, cancellationToken);
        }
        catch (AppException existing) when (existing.MessageKey == "database.database_already_exists")
        {
            // Hedef zaten var; üstüne aktarılır.
        }

        // BAĞLANTI ŞİFRELEMESİ: kaynak uzaksa varsayılan ZORUNLU, loopback'te kapalı, kullanıcı
        // açıkça "şifrelemesiz" dediyse kapalı. Gerekçenin tamamı `MySqlTransferTls`te.
        var sourceTlsMode = MySqlTransferTls.Coz(sourceHost, request.SourceTlsMode);

        var mysqldump = FindExecutable(targetProfile.InstallDir, "mysqldump.exe");
        var mysql = FindExecutable(targetProfile.InstallDir, "mysql.exe");
        var tempFile = Path.Combine(Path.GetTempPath(), $"adapanel-transfer-{Guid.NewGuid():N}.sql");
        // Büyük veritabanları için geniş tavan (kullanıcının yaşadığı timeout sorununu çözer).
        var transferTimeout = TimeSpan.FromHours(2);

        try
        {
            // 1) Kaynaktan (uzak olabilir) tek DB dump → temp .sql.
            //    --databases KULLANMA: CREATE DATABASE/USE eklemesin ki hedef ad farklı olsa bile içine aktarılsın.
            var dumpArguments = BuildTransferDumpArguments(
                sourceHost,
                sourcePort,
                sourceUser,
                sourceDatabase,
                tempFile,
                sourceTlsMode);
            var dump = await ProcessRunner.RunAsync(
                mysqldump,
                dumpArguments,
                cancellationToken: cancellationToken,
                environmentVariables: new Dictionary<string, string> { ["MYSQL_PWD"] = request.SourcePassword ?? string.Empty },
                timeout: transferTimeout);

            if (dump.ExitCode != 0 || !File.Exists(tempFile))
            {
                // ŞİFRELEME KAYNAKLI BAŞARISIZLIK AYRI ANLATILIR. Aksi hâlde "kaynaktan dump
                // alınamadı" diyen tek bir mesaj kalırdı ve kullanıcı, TLS'i biz zorladığımız için
                // düştüğünü ASLA öğrenemezdi — yapabileceği tek şey vazgeçmek olurdu. Anahtar
                // ayrıldığı için arayüz ona ne yapacağını (şifrelemeyi "Kapalı" seçmek) söyler.
                var anahtar = MySqlTransferTls.TlsKaynakliHata(dump.StandardError)
                    ? "database.transfer_source_tls_failed"
                    : "database.transfer_source_failed";
                throw new AppException(anahtar, 502, 502, TrimTransferError(dump.StandardError));
            }

            // 2) Yerel hedef veritabanına import.
            //
            // KARDEŞ YOLLA AYNI DÜZELTME: `--execute="source <dosya>"` istemci tarafı bir komuttur
            // ve dosyanın içindeki ifade hataları çıkış koduna YANSIMAZ (gerekçe: ImportMySqlAsync).
            // Taşımada bedeli daha da ağırdır: yarım taşınmış bir veritabanı "aktarıldı" görünür,
            // kaynak sunucu kapatılır ve eksik veri ancak müşteri fark edince ortaya çıkar.
            //
            // ŞİFRELEME BURADA "auto": hedef panelin KENDİ motorudur ve konağı `DatabaseProfiles`te
            // sabit `127.0.0.1`dir (ölçüldü) — yani karar bugün her zaman "gerekmez"e çıkar,
            // loopback'te araya girecek ağ yoktur. Yine de sabit yazılmıyor: hedef konak bir gün
            // uzağa taşınırsa bu satır kendiliğinden şifrelemeye geçer.
            var importArguments = BuildTransferImportArguments(
                targetProfile.Host,
                targetProfile.Port,
                targetProfile.AdminUserName,
                targetDatabase,
                MySqlTransferTls.Coz(targetProfile.Host, MySqlTransferTls.Auto));
            var createdUser = string.Empty;
            var createdPassword = string.Empty;
            await MySqlRestoreExecutor.ExecuteAsync(journal, targetProfile.EngineKey, targetDatabase, tempFile,
                request.AdaptDefiners,
                (input, ct) => ProcessRunner.RunAsync(mysql, importArguments, cancellationToken: ct,
                    environmentVariables: new Dictionary<string, string> { ["MYSQL_PWD"] = targetProfile.AdminPassword },
                    timeout: transferTimeout, standardInputFilePath: input), cancellationToken,
                afterImport: async ct =>
                {
                    // Keep the recovery intent until the account/GRANT stage succeeds too.
                    // A failure here must not turn retry into a second DROP/INSERT pass.
                    try
                    {
                        var transferUser = string.IsNullOrWhiteSpace(request.TargetUserName)
                            ? DeriveTransferUser(targetDatabase)
                            : NormalizeUserName(request.TargetUserName, engine);
                        var generated = string.IsNullOrWhiteSpace(request.TargetPassword);
                        var password = generated ? GenerateDbPassword() : request.TargetPassword;
                        (createdUser, createdPassword) = await ProvisionTransferUserAsync(mutation, targetProfile, provider,
                            targetDatabase, transferUser, NewUserHost(engine), password, generated, ct);
                    }
                    catch (OperationCanceledException) { throw; }
                    catch (Exception error)
                    {
                        var app = error as AppException;
                        throw new AppException(app?.MessageKey ?? "database.transfer_account_failed", app?.Code ?? 500,
                            app?.HttpStatusCode ?? 500,
                            "SQL data was imported, but target account/GRANT setup failed. Do not replay the dump; repair account access only. " +
                            (app?.Details.Length > 0 ? app.Details : error.Message));
                    }
                }, readInitialSqlMode: ct => MySqlImportSession.ReadSqlModeAsync(targetProfile, ct));

            return new DatabaseTransferResultDto
            {
                Engine = targetProfile.EngineKey,
                SourceDatabase = sourceDatabase,
                TargetDatabase = targetDatabase,
                Size = File.Exists(tempFile) ? new FileInfo(tempFile).Length : 0,
                UserName = createdUser,
                Password = createdPassword
            };
        }
        finally
        {
            try
            {
                if (File.Exists(tempFile))
                {
                    File.Delete(tempFile);
                }
            }
            catch
            {
                // En iyi çaba: geçici dosya silinemezse işlemi başarısız sayma.
            }
        }
    }

    internal async Task<(string UserName, string Password)> ProvisionTransferUserAsync(
        IDisposable mutation, DatabaseConnectionProfile profile, IDatabaseEngineProvider provider,
        string databaseName, string userName, string host, string password, bool passwordGenerated, CancellationToken cancellationToken)
    {
        using var account = await DatabaseLifecycle.EnterAccountAsync(mutation, profile.EngineKey, userName, cancellationToken);
        var created = false;
        try
        {
            await provider.CreateUserAsync(profile, userName, password, host, cancellationToken);
            created = true;
        }
        catch (AppException exception) when (exception.MessageKey == "database.user_already_exists") { }
        try
        {
            if (created)
                await credentialStore.RecordCreatedAsync(profile.EngineKey, userName, host, databaseName, password, cancellationToken);
            await GrantWithReferenceAsync(provider, profile, databaseName, userName, host,
                NormalizePrivileges(["ALL PRIVILEGES"], profile.Engine), cancellationToken);
            cancellationToken.ThrowIfCancellationRequested();
            // CREATE did not change an existing account's password. A generated candidate
            // must never be published as a working secret for that account.
            return (userName, created && passwordGenerated ? password : string.Empty);
        }
        catch (Exception original)
        {
            if (created) await CleanupCreatedUserAsync(provider, profile, userName, host, original);
            throw;
        }
    }

    /// <summary>
    /// Taşımanın KAYNAK <c>mysqldump</c> komut satırını kurar.
    /// </summary>
    /// <remarks>
    /// <b><c>internal</c> olması bilinçli:</b> "uzak kaynağa şifresiz bağlanılmaz" bir GÜVENLİK
    /// KARARIDIR ve ölçülmesi gerekir. Dize <c>RunAsync</c> çağrısının içine gömülü kalsaydı test
    /// ancak kaynakta metin arayabilirdi; burada KURULAN KOMUT SATIRININ KENDİSİ okunur.
    /// <para>
    /// Bayrak sırası önemsiz değildir: <c>--ssl-mode</c> veritabanı adından (pozisyonel argüman)
    /// ÖNCE gelir, aksi hâlde istemci onu tablo adı sanardı.
    /// </para>
    /// </remarks>
    internal static string BuildTransferDumpArguments(
        string host,
        int port,
        string user,
        string database,
        string resultFile,
        string resolvedTlsMode)
    {
        var parcalar = new List<string>
        {
            $"--host={host}",
            $"--port={port}",
            $"--user=\"{user}\""
        };

        var tls = MySqlTransferTls.KomutArgumani(resolvedTlsMode);
        if (tls.Length > 0)
        {
            parcalar.Add(tls);
        }

        parcalar.Add("--single-transaction");
        parcalar.Add("--routines");
        parcalar.Add("--events");
        parcalar.Add("--triggers");
        parcalar.Add("--skip-lock-tables");
        parcalar.Add("--default-character-set=utf8mb4");
        parcalar.Add($"\"{database}\"");
        parcalar.Add($"--result-file=\"{resultFile}\"");

        return string.Join(" ", parcalar);
    }

    /// <summary>Taşımanın HEDEF <c>mysql</c> komut satırını kurar (gerekçe: kardeş metot).</summary>
    internal static string BuildTransferImportArguments(
        string host,
        int port,
        string user,
        string database,
        string resolvedTlsMode)
    {
        var parcalar = new List<string>
        {
            $"--host={host}",
            $"--port={port}",
            $"--user=\"{user}\"",
            // my.ini'deki skip-line-numbers hata satırını gizler; hata sınıflaması ("SQL çalıştı mı") satıra bağlıdır.
            MySqlImportLineNumbers
        };

        var tls = MySqlTransferTls.KomutArgumani(resolvedTlsMode);
        if (tls.Length > 0)
        {
            parcalar.Add(tls);
        }

        parcalar.Add("--default-character-set=utf8mb4");
        parcalar.Add($"\"{database}\"");

        return string.Join(" ", parcalar);
    }

    // Hedef DB kullanıcı adı türetimi (kullanıcı vermediyse): DB adından harf-rakam süzülür, harfle
    // başlatılır, kırpılır, "_usr" eklenir. Kırpma sınırı ELLE yazılmaz, MySQL'in sınırından
    // hesaplanır (32 - "_usr") — taşıma hedefi her zaman yerel MySQL/MariaDB'dir ve ikisinde de
    // geçerli olan dar sınır MySQL'inkidir. Eskiden "27" sabiti duruyordu; sınır tek kaynağa
    // taşınınca burada bayat bir kopya kalmasın diye türetildi.
    private const int TransferUserSuffixLength = 4; // "_usr"

    private static string DeriveTransferUser(string databaseName)
    {
        var cleaned = new string((databaseName ?? string.Empty).Where(char.IsLetterOrDigit).ToArray()).ToLowerInvariant();
        if (cleaned.Length == 0 || !char.IsLetter(cleaned[0]))
        {
            cleaned = "db" + cleaned;
        }

        var maxBase = DatabaseIdentifierLimits.MySqlUserNameLength - TransferUserSuffixLength;
        if (cleaned.Length > maxBase)
        {
            cleaned = cleaned[..maxBase];
        }

        return cleaned + "_usr";
    }

    // Politika dostu (büyük + küçük + rakam + simge) ve SQL string-literal güvenli (tırnak/ters bölü yok) parola.
    private static string GenerateDbPassword()
        => "Ap1!" + System.Convert.ToHexString(System.Security.Cryptography.RandomNumberGenerator.GetBytes(12)).ToLowerInvariant();

    private static string TrimTransferError(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return string.Empty;
        }

        var trimmed = value.Trim();
        return trimmed.Length > 600 ? trimmed[..600] : trimmed;
    }

    private Task<DatabaseConnectionProfile> ResolveConnectionProfileAsync(DbEngine engine, CancellationToken cancellationToken, bool allowEmptyPassword = false)
        => DatabaseProfiles.ResolveAsync(dbContext, secretProtector, engine, cancellationToken, allowEmptyPassword);

    private static int DefaultExternalPort(DbEngine engine) => DatabaseProfiles.DefaultExternalPort(engine);

    /// <summary>
    /// Motorun sertlestirme yetenegi -- MOTORUN KENDI saglayicisindan okunur, elle listelenmez.
    /// </summary>
    /// <remarks>
    /// Saglayici bulunamiyorsa (kurulu olmayan/desteklenmeyen motor) <c>false</c> doner;
    /// yetenegi "var" diye varsaymak, arayuzde calismayan bir dugme demek olurdu.
    /// </remarks>
    private bool SupportsHardening(string engineKey)
    {
        try
        {
            return ResolveProvider(ParseEngine(engineKey)).SupportsHardening;
        }
        catch (AppException)
        {
            return false;
        }
    }

    internal DatabaseEngineStatusDto BuildEngineStatus(
        EngineDescriptor descriptor,
        InstalledComponent component,
        IReadOnlyDictionary<string, string> configuration)
    {
        var hasPassword = configuration.TryGetValue(GeneratedPasswordKey, out var password) && !string.IsNullOrWhiteSpace(password);
        var adminUser = configuration.TryGetValue(AdminUserKey, out var storedUser) && !string.IsNullOrWhiteSpace(storedUser)
            ? storedUser
            : descriptor.AdminUserName;
        var port = configuration.TryGetValue(AdminPortKey, out var storedPort) && int.TryParse(storedPort, out var parsedPort) && parsedPort > 0
            ? parsedPort
            : descriptor.DefaultPort;
        var systemDetected = configuration.TryGetValue(SystemDetectedKey, out var detected) &&
            bool.TryParse(detected, out var detectedFlag) && detectedFlag;

        return new DatabaseEngineStatusDto
        {
            Engine = descriptor.EngineKey,
            DisplayName = descriptor.DisplayName,
            Installed = true,
            Ready = hasPassword && !configuration.ContainsKey(DatabaseProfiles.PendingAdminPasswordKey),
            AdminPasswordPending = configuration.ContainsKey(DatabaseProfiles.PendingAdminPasswordKey),
            SystemDetected = systemDetected,
            Host = "127.0.0.1",
            Port = port,
            AdminUserName = adminUser,
            SupportsHardening = SupportsHardening(descriptor.EngineKey)
        };
    }

    private Dictionary<string, string> ReadProtectedConfiguration(InstalledComponent component)
        => DatabaseProfiles.ReadProtectedConfiguration(secretProtector, component);

    internal static string BuildMySqlExportArguments(DatabaseConnectionProfile profile, string databaseName, string targetPath, bool singleDatabase)
    {
        var databaseArgument = string.IsNullOrWhiteSpace(databaseName)
            ? "--all-databases"
            : singleDatabase ? $"\"{databaseName}\"" : $"--databases \"{databaseName}\"";
        return $"--host={profile.Host} --port={profile.Port} --user=\"{profile.AdminUserName}\" --single-transaction --routines --events --triggers {databaseArgument} --result-file=\"{targetPath}\"";
    }

    private static Task<CommandResult> ExportMySqlAsync(
        DatabaseConnectionProfile profile,
        string databaseName,
        string targetPath,
        bool singleDatabase,
        CancellationToken cancellationToken)
    {
        var executable = FindExecutable(profile.InstallDir, "mysqldump.exe");
        return ProcessRunner.RunAsync(
            executable,
            BuildMySqlExportArguments(profile, databaseName, targetPath, singleDatabase),
            cancellationToken: cancellationToken,
            environmentVariables: new Dictionary<string, string> { ["MYSQL_PWD"] = profile.AdminPassword });
    }

    /// <summary>
    /// Dökümü HEDEF veritabanına geri yükler. Dosya TOPLU (batch) modda STANDART GİRDİDEN verilir.
    /// </summary>
    /// <remarks>
    /// <para>
    /// <b>ESKİDEN <c>--execute="source &lt;dosya&gt;"</c> KULLANILIYORDU.</b> <c>source</c> mysql
    /// istemcisinin KENDİ komutudur, SQL değildir: dosyayı istemci satır satır okur ve içindeki bir
    /// ifade patladığında akışa devam eder. Bu yüzden yarım geri yüklenmiş bir veritabanı sıfır
    /// çıkış koduyla dönebiliyordu; <c>ImportDumpAsync</c> yalnız <c>result.Success</c>'a baktığı
    /// için panel "geri yükleme tamam" diyordu. Yönetici de o cümleye güvenip elindeki yedeği
    /// silerdi. Toplu modda (dosya standart girdiden) istemci ilk hatada durur ve çıkış kodunu
    /// hataya çevirir — <c>--force</c> verilmediği sürece.
    /// </para>
    /// <para>
    /// <b>KARDEŞİYLE AYNI HİZAYA GELDİ.</b> PostgreSQL tarafı bu tuzağı <c>ON_ERROR_STOP=1</c> ile
    /// kapatmış, gerekçesini yazmış ve testle sabitlemişti (<see cref="ImportPostgreSqlAsync"/>);
    /// MySQL tarafında ne bayrak, ne gerekçe, ne test vardı. Aynı hata sınıfının iki motorda iki
    /// farklı sonuç vermesi, korumanın tesadüfen orada olduğunu gösterir.
    /// </para>
    /// <para>
    /// <b>ÖLÇÜLEMEYEN:</b> bu makinede kurulu MariaDB/MySQL YOK; <c>mysql.exe</c>'nin bozuk bir
    /// döküm karşısında gerçekte hangi çıkış kodunu verdiği ÖLÇÜLMEDİ. Ölçülen şey, koşucunun
    /// standart girdiyi gerçekten beslediği ve besleyen bir sürecin sıfır olmayan çıkış kodunun
    /// <c>CommandResult</c>'a doğru yansıdığıdır (gerçek süreçlerle).
    /// </para>
    /// </remarks>
    private static Task<CommandResult> ImportMySqlAsync(
        DatabaseConnectionProfile profile,
        string databaseName,
        string sourcePath,
        CancellationToken cancellationToken)
    {
        var executable = FindExecutable(profile.InstallDir, "mysql.exe");
        var databaseArgument = string.IsNullOrWhiteSpace(databaseName) ? string.Empty : $" \"{databaseName}\"";
        var arguments = BuildMySqlImportArguments(profile, databaseArgument);
        return ProcessRunner.RunAsync(
            executable,
            arguments,
            cancellationToken: cancellationToken,
            environmentVariables: new Dictionary<string, string> { ["MYSQL_PWD"] = profile.AdminPassword },
            standardInputFilePath: sourcePath);
    }

    /// <summary>
    /// <c>mysql.exe</c> geri yükleme argümanları. Testler bu dizeyi doğrudan sınar:
    /// <c>source</c> geri sızarsa ya da <c>--force</c> eklenirse koruma sessizce kalkar.
    /// </summary>
    internal static string BuildMySqlImportArguments(DatabaseConnectionProfile profile, string databaseArgument)
        => $"--host={profile.Host} --port={profile.Port} --user=\"{profile.AdminUserName}\" {MySqlImportLineNumbers}{databaseArgument}";

    /// <summary>
    /// my.ini'de <c>skip-line-numbers</c> varsa mysql hatalara "at line N" eklemez ve içe aktarma
    /// "SQL hiç çalışmadı" ile "bir ifade patladı" ayrımını yapamaz; komut satırı bunu her zaman geçersiz kılar.
    /// </summary>
    internal const string MySqlImportLineNumbers = "--line-numbers";

    /// <summary>
    /// TEK veritabanının dökümünü alır.
    /// <para>
    /// Burada eskiden <c>pg_dumpall</c> kullanılıyordu ve <c>databaseName</c> hiç okunmuyordu: kullanıcı
    /// tek bir veritabanının yedeğini istediğinde SUNUCUNUN TAMAMI (tüm roller ve tüm veritabanları)
    /// dökülüyor, dosya adı ve arayüz ise tek veritabanı gösteriyordu. Geri yükleme de aynı dosyayı
    /// çalıştırdığı için "şu veritabanını geri yükle" demek bütün kümenin üzerine yazmak anlamına
    /// geliyordu — istenmeyen veritabanları ve roller sessizce eziliyordu.
    /// </para>
    /// <para><c>--no-password</c>: parola yanlışsa istem beklemek yerine hemen hata versin.</para>
    /// </summary>
    private static Task<CommandResult> ExportPostgreSqlAsync(
        DatabaseConnectionProfile profile,
        string databaseName,
        string targetPath,
        CancellationToken cancellationToken)
    {
        var executable = FindExecutable(profile.InstallDir, "pg_dump.exe");
        var arguments =
            $"--host={profile.Host} --port={profile.Port} --username=\"{profile.AdminUserName}\" " +
            $"--no-password --dbname=\"{databaseName}\" --file=\"{targetPath}\"";
        return ProcessRunner.RunAsync(
            executable,
            arguments,
            cancellationToken: cancellationToken,
            environmentVariables: new Dictionary<string, string> { ["PGPASSWORD"] = profile.AdminPassword });
    }

    /// <summary>
    /// Dökümü HEDEF veritabanına geri yükler.
    /// <para>
    /// <c>-v ON_ERROR_STOP=1</c> ZORUNLU: psql, tek tek SQL ifadelerinin hataları yüzünden çıkış kodunu
    /// DEĞİŞTİRMEZ — bağlantı kurulabildiği sürece 0 döner. Bu bayrak olmadan bozuk ya da uyumsuz bir
    /// döküm geri yüklenirken her ifade patlasa bile panel "geri yükleme tamam" der; yönetici de buna
    /// güvenip elindeki yedeği siler. (PostgreSQL psql belgeleri, "Exit Status".)
    /// </para>
    /// <para>
    /// <c>--dbname</c> artık <c>postgres</c> değil HEDEF veritabanı: döküm tek veritabanına ait.
    /// </para>
    /// </summary>
    private static Task<CommandResult> ImportPostgreSqlAsync(
        DatabaseConnectionProfile profile,
        string databaseName,
        string sourcePath,
        CancellationToken cancellationToken)
    {
        var executable = FindExecutable(profile.InstallDir, "psql.exe");
        var arguments =
            $"--host={profile.Host} --port={profile.Port} --username=\"{profile.AdminUserName}\" " +
            $"--no-password -v ON_ERROR_STOP=1 --dbname=\"{databaseName}\" --file=\"{sourcePath}\"";
        return ProcessRunner.RunAsync(
            executable,
            arguments,
            cancellationToken: cancellationToken,
            environmentVariables: new Dictionary<string, string> { ["PGPASSWORD"] = profile.AdminPassword });
    }

    private static async Task<CommandResult> ExportMsSqlAsync(
        DatabaseConnectionProfile profile,
        string databaseName,
        string targetPath,
        CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(databaseName))
        {
            throw new AppException("database.name_required", 400, 400);
        }

        try
        {
            await using var connection = new SqlConnection(BuildMsSqlConnectionString(profile, "master"));
            await connection.OpenAsync(cancellationToken);
            await using var command = connection.CreateCommand();
            command.CommandTimeout = 0;
            command.CommandText = $"BACKUP DATABASE [{databaseName}] TO DISK = @path WITH INIT, COMPRESSION, CHECKSUM;";
            command.Parameters.AddWithValue("@path", targetPath);
            await command.ExecuteNonQueryAsync(cancellationToken);
            return new CommandResult { ExitCode = 0 };
        }
        catch (SqlException exception)
        {
            return new CommandResult { ExitCode = exception.Number, StandardError = exception.Message };
        }
    }

    internal static async Task<CommandResult> ImportMsSqlAsync(
        DatabaseConnectionProfile profile,
        string databaseName,
        string sourcePath,
        CancellationToken cancellationToken,
        Func<string, string, IReadOnlyDictionary<string, object>, bool, CancellationToken, Task<object?>>? executeSql = null)
    {
        if (string.IsNullOrWhiteSpace(databaseName))
            throw new AppException("database.name_required", 400, 400);

        // The normal ImportDumpAsync path and isolated tests use this same orchestration.
        // Each command gets a fresh master connection: RESTORE can invalidate its connection.
        executeSql ??= RunSqlAsync;
        var master = BuildMsSqlConnectionString(profile, "master");
        var identifier = new SqlCommandBuilder().QuoteIdentifier(databaseName);
        var parameters = new Dictionary<string, object> { ["@database"] = databaseName };
        const string readState = "SELECT CONCAT(user_access_desc, '|', state_desc) FROM sys.databases WHERE name = @database";
        var accessMode = "";
        var restoreStarted = false;
        Exception? restoreFailure = null;
        Exception? cleanupFailure = null;
        try
        {
            accessMode = (await executeSql(master,
                "SELECT user_access_desc FROM sys.databases WHERE name = @database", parameters, true, cancellationToken)) as string ?? "";
            if (accessMode is not ("" or "MULTI_USER" or "RESTRICTED_USER" or "SINGLE_USER"))
                throw new InvalidDataException("SQL Server returned an unknown database access mode.");

            // Mark before ALTER: it can take effect and then lose its response or be cancelled.
            restoreStarted = true;
            if (accessMode is "MULTI_USER" or "RESTRICTED_USER")
                await executeSql(master, $"ALTER DATABASE {identifier} SET SINGLE_USER WITH ROLLBACK IMMEDIATE",
                    parameters, false, cancellationToken);
            await executeSql(master, $"RESTORE DATABASE {identifier} FROM DISK = @path WITH REPLACE, RECOVERY",
                new Dictionary<string, object> { ["@path"] = sourcePath }, false, cancellationToken);
        }
        catch (Exception exception)
        {
            restoreFailure = exception;
        }

        if (restoreStarted)
        {
            try
            {
                var expected = accessMode.Length == 0 ? "MULTI_USER" : accessMode;
                var actual = (await executeSql(master, readState, parameters, true, CancellationToken.None)) as string;
                if (string.IsNullOrWhiteSpace(actual))
                {
                    if (accessMode.Length > 0 || restoreFailure is null)
                        throw new InvalidDataException("SQL Server database is missing after restore.");
                }
                else
                {
                    if (!actual.StartsWith(expected + "|", StringComparison.Ordinal))
                    {
                        await executeSql(master, $"ALTER DATABASE {identifier} SET {expected} WITH ROLLBACK IMMEDIATE",
                            parameters, false, CancellationToken.None);
                        actual = (await executeSql(master, readState, parameters, true, CancellationToken.None)) as string;
                    }
                    if (!string.Equals(actual, expected + "|ONLINE", StringComparison.Ordinal))
                        throw new InvalidDataException("SQL Server database access mode or ONLINE state could not be verified.");
                }
            }
            catch (Exception exception)
            {
                cleanupFailure = exception;
            }
        }

        if (restoreFailure is not null)
        {
            if (cleanupFailure is not null)
                restoreFailure.Data["MsSqlAccessModeCleanupFailure"] = cleanupFailure.Message;
            if (restoreFailure is SqlException sqlFailure)
                return new CommandResult { ExitCode = sqlFailure.Number == 0 ? 1 : sqlFailure.Number,
                    StandardError = sqlFailure.Message + (cleanupFailure is null ? "" : " Database access mode could not be restored: " + cleanupFailure.Message) };
            // Preserve cancellation and the actual restore error, including its stack/identity.
            System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(restoreFailure).Throw();
        }
        if (cleanupFailure is not null)
            return new CommandResult { ExitCode = 1,
                StandardError = "Database access mode could not be restored: " + cleanupFailure.Message };
        return new CommandResult { ExitCode = 0 };

        static async Task<object?> RunSqlAsync(string connectionString, string sql,
            IReadOnlyDictionary<string, object> values, bool scalar, CancellationToken token)
        {
            await using var connection = new SqlConnection(connectionString);
            await connection.OpenAsync(token);
            await using var command = connection.CreateCommand();
            command.CommandText = sql;
            command.CommandTimeout = sql.StartsWith("RESTORE ", StringComparison.Ordinal) ? 0 : 60;
            foreach (var (name, value) in values) command.Parameters.AddWithValue(name, value);
            if (scalar) return await command.ExecuteScalarAsync(token);
            await command.ExecuteNonQueryAsync(token);
            return null;
        }
    }

    private static string BuildMsSqlConnectionString(DatabaseConnectionProfile profile, string databaseName)
    {
        return new SqlConnectionStringBuilder
        {
            DataSource = profile.Host,
            InitialCatalog = databaseName,
            IntegratedSecurity = string.IsNullOrWhiteSpace(profile.AdminPassword),
            UserID = string.IsNullOrWhiteSpace(profile.AdminPassword) ? string.Empty : profile.AdminUserName,
            Password = profile.AdminPassword,
            Encrypt = false,
            TrustServerCertificate = true,
            ConnectTimeout = 5
        }.ConnectionString;
    }

    private static DatabaseConnectionProfile ResolveMsSqlProfile() => DatabaseProfiles.ResolveMsSqlProfile();

    /// <summary>
    /// Motorun komut satırı aracını (mysqldump, pg_dump vb.) bulur.
    /// </summary>
    /// <remarks>
    /// <para>
    /// Adaylar SABİT SÜRÜM klasörleriyle yazılıydı: "MariaDB 11.4", "MySQL Server 8.4",
    /// "PostgreSQL". Sunucuda zaten kurulu (panelin kurmadığı) bir MariaDB 10.11 ya da
    /// PostgreSQL 15 varsa hiçbiri eşleşmiyordu ve yedekleme, dışa/içe aktarma, veritabanı taşıma
    /// yollarının hepsi "dump aracı bulunamadı" ile düşüyordu.
    /// </para>
    /// <para>
    /// Artık sürüm klasörleri TARANIYOR (en yeni önce) ve son çare olarak PATH'e bakılıyor.
    /// </para>
    /// </remarks>
    private static string FindExecutable(string installDir, string fileName)
    {
        var candidates = new List<string> { installDir, Path.Combine(installDir, "bin") };

        foreach (var kok in new[] { "%ProgramFiles%", "%ProgramFiles(x86)%" })
        {
            var taban = Environment.ExpandEnvironmentVariables(kok);
            if (!Directory.Exists(taban))
            {
                continue;
            }

            // MariaDB doğrudan "MariaDB <sürüm>" klasörüne, MySQL/PostgreSQL bir ara klasörün
            // altına kurulur; ikisi de kapsanıyor.
            candidates.AddRange(SurumKlasorleri(taban, "MariaDB*"));
            candidates.AddRange(SurumKlasorleri(Path.Combine(taban, "MySQL"), "*"));
            candidates.AddRange(SurumKlasorleri(Path.Combine(taban, "PostgreSQL"), "*"));
        }

        // PATH: araç ortamda tanımlıysa sürüm klasörü aramaya gerek yok.
        candidates.AddRange((Environment.GetEnvironmentVariable("PATH") ?? string.Empty)
            .Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries));

        foreach (var directory in candidates.Where(item => !string.IsNullOrWhiteSpace(item) && Directory.Exists(item)))
        {
            var direct = Path.Combine(directory, fileName);
            if (File.Exists(direct))
            {
                return direct;
            }

            var nested = Directory.EnumerateFiles(directory, fileName, SearchOption.AllDirectories).FirstOrDefault();
            if (nested is not null)
            {
                return nested;
            }
        }

        throw new AppException("database.dump_tool_missing", 404, 404);
    }

    /// <summary>
    /// Bir tabanın altındaki sürüm klasörlerini (ve bin alt klasörlerini) EN YENİDEN eskiye döndürür.
    /// </summary>
    private static IEnumerable<string> SurumKlasorleri(string taban, string desen)
    {
        if (!Directory.Exists(taban))
        {
            yield break;
        }

        string[] klasorler;
        try
        {
            klasorler = Directory.GetDirectories(taban, desen, SearchOption.TopDirectoryOnly);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            yield break;
        }

        foreach (var klasor in klasorler.OrderByDescending(item => item, StringComparer.OrdinalIgnoreCase))
        {
            yield return Path.Combine(klasor, "bin");
            yield return klasor;
        }
    }

    private static EngineDescriptor ResolveDescriptor(DbEngine engine) => DatabaseProfiles.ResolveDescriptor(engine);

    private IDatabaseEngineProvider ResolveProvider(DbEngine engine)
    {
        if (engine == DbEngine.MariaDb)
        {
            return providers.First(provider => provider.Engine == DbEngine.MySql);
        }

        var provider = providers.FirstOrDefault(candidate => candidate.Engine == engine);
        return provider ?? throw new AppException("database.engine_not_supported", 400, 400);
    }

    private static DbEngine ParseEngine(string engine) => DatabaseProfiles.ParseEngine(engine);

    private static string NormalizeDatabaseName(string value)
    {
        var normalized = value.Trim();
        if (!DatabaseNamePattern().IsMatch(normalized))
        {
            throw new AppException("database.invalid_name", 400, 400);
        }

        return normalized;
    }

    /// <summary>
    /// Kullanıcı adını biçim VE motorun uzunluk sınırına göre doğrular.
    /// </summary>
    /// <remarks>
    /// <para>
    /// Uzunluk MOTORA göre ölçülür (<see cref="DatabaseIdentifierLimits"/>): MySQL 32'de durur,
    /// MariaDB 80, PostgreSQL 63, SQL Server 128. Eskiden tek bir regex 64 dayatıyordu — hem
    /// MySQL için ÇOK GENİŞ (33 karakterlik ad kabul edilip motorda 1470 ile düşüyordu) hem
    /// SQL Server için gereksiz DAR.
    /// </para>
    /// <para>
    /// Sınırı aşan ad, motora HİÇ GİTMEDEN 400 ile reddedilir. Bu yalnızca daha iyi bir mesaj
    /// değil, bir BÜTÜNLÜK meselesidir: <see cref="CreateDatabaseAsync"/> veritabanını
    /// kullanıcıdan ÖNCE oluşturuyor; adı burada yakalamak, "veritabanı oluştu ama kullanıcı
    /// oluşmadı" durumunun hiç doğmamasını sağlar.
    /// </para>
    /// </remarks>
    private static string NormalizeUserName(string value, DbEngine engine)
    {
        var normalized = value.Trim();
        if (!UserNamePattern().IsMatch(normalized))
        {
            throw new AppException("database.invalid_user_name", 400, 400);
        }

        var limit = DatabaseIdentifierLimits.ForEngine(engine);
        if (normalized.Length > limit)
        {
            throw new AppException(
                "database.user_name_too_long",
                400,
                400,
                $"engine={engine}; length={normalized.Length}; max={limit}");
        }

        return normalized;
    }

    /// <summary>
    /// Kullanıcının motorda VAR OLAN hesap host'ları; hiç yoksa hata.
    /// </summary>
    /// <remarks>
    /// Rol tabanlı motorlarda (PostgreSQL) host kavramı yoktur; orada tek elemanlı bir liste
    /// döner ve sağlayıcı bu değeri zaten yok sayar.
    /// </remarks>
    private static async Task<IReadOnlyList<string>> ResolveExistingHostsAsync(
        IDatabaseEngineProvider provider,
        DatabaseConnectionProfile profile,
        string userName,
        CancellationToken cancellationToken)
    {
        if (!profile.SupportsHostScopedUsers)
        {
            return ["%"];
        }

        var facts = await provider.ReadRemoteAccessAsync(profile, [userName], cancellationToken);
        var hosts = facts.TryGetValue(userName, out var found) ? found.Hosts : [];

        return hosts.Count > 0
            ? [.. hosts]
            : throw new AppException("database.user_not_found", 404, 404);
    }

    /// <summary>
    /// YENİ oluşturulan bir veritabanı kullanıcısının host değeri.
    /// </summary>
    /// <remarks>
    /// <para>
    /// ÖLÇÜLEN DURUM: panel her kullanıcıyı <c>kullanici@'%'</c> olarak açıyordu — veritabanını
    /// oluştururken de (<see cref="CreateDatabaseAsync"/>), kullanıcı eklerken de
    /// (<c>CreateDatabaseUserRequest.AllowedHost</c> varsayılanı), taşımada da. Yani her müşteri
    /// hesabı kimlik doğrulama açısından dünyaya açıktı ve tek engel güvenlik duvarıydı. Bir
    /// güvenlik sınırını tek bir güvenlik duvarı kuralına bağlamak, o kural bir kez açıldığında
    /// (yönetici eli, başka bir bileşen, VPN/NAT) sunucudaki BÜTÜN müşteri hesaplarının aynı anda
    /// dışarıdan denenebilir olması demektir.
    /// </para>
    /// <para>
    /// KARAR: yalnız OLUŞTURMA yolu değişir; var olan hesaplara DOKUNULMAZ. Çalışan kurulumlarda
    /// <c>%</c> ile açılmış hesaplar olduğu gibi kalır — onları toplu değiştirmek, uzaktan bağlanan
    /// bir uygulamayı habersiz koparırdı. Geçiş yolu uzak erişim ekranıdır: orada hesabın MOTORDAN
    /// OKUNAN gerçek host'ları görünür, "her yerden" olanlar işaretlenir ve yönetici tek tek,
    /// bilerek daraltır.
    /// </para>
    /// <para>
    /// <c>localhost</c> seçilir çünkü Windows'ta uygulamalar motora TCP ile 127.0.0.1 üzerinden
    /// bağlanır ve ad çözümü açıkken (varsayılan) sunucu bunu <c>localhost</c> olarak eşler.
    /// Motorda <c>skip-name-resolve</c> açıksa yalnız sayısal karşılık eşleşir; bu durumda uzak
    /// erişim akışının yerel küme tamamlaması (<see cref="MySqlAccountHosts.LocalHosts"/>) devreye
    /// girer ve eksik yerel hesaplar oluşturulur.
    /// </para>
    /// </remarks>
    private static string NewUserHost(DbEngine engine)
        => engine is DbEngine.MariaDb or DbEngine.MySql ? MySqlAccountHosts.SafeCreationHost : "%";

    private static string NormalizeAllowedHost(string? value)
    {
        var normalized = string.IsNullOrWhiteSpace(value) ? "%" : value.Trim();
        if (!HostPattern().IsMatch(normalized))
        {
            throw new AppException("database.invalid_host", 400, 400);
        }

        return normalized;
    }

    private static IReadOnlyCollection<string> NormalizePrivileges(string[] privileges, DbEngine engine)
    {
        if (privileges.Length == 0)
        {
            return ["ALL PRIVILEGES"];
        }

        var allowed = engine switch
        {
            DbEngine.PostgreSql => new HashSet<string>(
                ["ALL PRIVILEGES", "CONNECT", "CREATE", "TEMP", "TEMPORARY"],
                StringComparer.OrdinalIgnoreCase),
            DbEngine.MsSql => new HashSet<string>(
                ["ALL PRIVILEGES", "CONNECT", "SELECT", "INSERT", "UPDATE", "DELETE", "CREATE", "ALTER"],
                StringComparer.OrdinalIgnoreCase),
            _ => new HashSet<string>(
                ["ALL PRIVILEGES", "SELECT", "INSERT", "UPDATE", "DELETE", "CREATE", "ALTER", "DROP", "INDEX"],
                StringComparer.OrdinalIgnoreCase)
        };

        var normalized = privileges
            .Select(item => item.Trim().ToUpperInvariant())
            .Where(item => !string.IsNullOrWhiteSpace(item))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToArray();

        if (normalized.Length == 0)
        {
            return ["ALL PRIVILEGES"];
        }

        if (normalized.Any(item => !allowed.Contains(item)))
        {
            throw new AppException("database.invalid_privileges", 400, 400);
        }

        return normalized.Contains("ALL PRIVILEGES", StringComparer.OrdinalIgnoreCase)
            ? ["ALL PRIVILEGES"]
            : normalized;
    }

    [GeneratedRegex("^[A-Za-z][A-Za-z0-9_]{1,63}$", RegexOptions.Compiled)]
    private static partial Regex DatabaseNamePattern();

    // Yalnız BİÇİM: harfle başlar, harf/rakam/alt çizgi devam eder. UZUNLUK burada DEĞİL,
    // NormalizeUserName içinde motorun sınırına göre ölçülür — tek bir sayı dört motorun hiçbirini
    // doğru temsil etmiyordu. Üst sınır olarak DatabaseIdentifierLimits.RequestCeiling kullanılır
    // ki desen sınırsız bir girdiyle uğraşmasın.
    [GeneratedRegex("^[A-Za-z][A-Za-z0-9_]{1,127}$", RegexOptions.Compiled)]
    private static partial Regex UserNamePattern();

    [GeneratedRegex("^[A-Za-z0-9.%:_-]{1,255}$", RegexOptions.Compiled)]
    private static partial Regex HostPattern();

    /// <summary>
    /// Sunucu taraflı taşımada KAYNAK HOST — <c>mysqldump.exe</c>'nin KOMUT SATIRINA girer.
    /// <para>
    /// Aynı metotta <c>SourceDatabase</c> <c>NormalizeDatabaseName</c>'den geçiyordu; host ve
    /// kullanıcı ATLANMIŞTI, ikisi de yalnız <c>Trim</c> görüyordu. Kabuk yok
    /// (<c>UseShellExecute = false</c>) ama BOŞLUK argüman sınırıdır:
    /// <c>1.2.3.4 --defaults-extra-file=C:\Users\Public\kotu.cnf</c> yazan taraf mysqldump'a kendi
    /// ayar dosyasını okutur. Kullanıcı adı ayrıca <c>--user="…"</c> ile ÇİFT TIRNAK içindeydi ve
    /// <c>"</c> hiç kaçırılmıyordu.
    /// </para>
    /// <para>
    /// Küme meşru kullanımı kapsar: ad, IPv4, köşeli parantezli IPv6. Baştaki tire AYRICA
    /// reddedilir — <c>-</c> karakter sınıfının içindedir, yani kalıp tek başına yetmez; tırnaklamak
    /// da yetmez, çünkü tırnağı hedef süreç görmeden argüman ayrıştırıcısı soyar.
    /// </para>
    /// </summary>
    internal static bool IsCommandSafeTransferHost(string? value)
    {
        var deger = (value ?? string.Empty).Trim();
        return deger.Length > 0 && deger[0] != '-' && TransferHostPattern().IsMatch(deger);
    }

    /// <summary>Aynı gerekçe, taşımanın kaynak kullanıcı adı için.</summary>
    internal static bool IsCommandSafeTransferUser(string? value)
    {
        var deger = (value ?? string.Empty).Trim();
        return deger.Length > 0 && deger[0] != '-' && TransferUserPattern().IsMatch(deger);
    }

    [GeneratedRegex(@"^[A-Za-z0-9._:\[\]-]{1,255}$", RegexOptions.Compiled)]
    private static partial Regex TransferHostPattern();

    [GeneratedRegex("^[A-Za-z0-9._-]{1,128}$", RegexOptions.Compiled)]
    private static partial Regex TransferUserPattern();
}
