using AdaPanel.Core.Dtos.Databases;
using AdaPanel.Core.Enums;

namespace AdaPanel.Infrastructure.Database;

internal interface IDatabaseEngineProvider
{
    DbEngine Engine { get; }

    Task<DatabaseWorkspaceDto> GetWorkspaceAsync(DatabaseConnectionProfile profile, CancellationToken cancellationToken);

    Task CreateDatabaseAsync(DatabaseConnectionProfile profile, string databaseName, CancellationToken cancellationToken);

    Task DeleteDatabaseAsync(DatabaseConnectionProfile profile, string databaseName, CancellationToken cancellationToken);

    Task CreateUserAsync(DatabaseConnectionProfile profile, string userName, string password, string allowedHost, CancellationToken cancellationToken);

    Task SetUserPasswordAsync(DatabaseConnectionProfile profile, string userName, string password, string allowedHost, CancellationToken cancellationToken);

    Task DeleteUserAsync(DatabaseConnectionProfile profile, string userName, string host, CancellationToken cancellationToken);

    Task GrantAccessAsync(
        DatabaseConnectionProfile profile,
        string databaseName,
        string userName,
        string allowedHost,
        IReadOnlyCollection<string> privileges,
        CancellationToken cancellationToken);

    /// <summary>Verilen veritabanlarına yetkili hesaplar + kilit durumu. Varsayılan: desteklenmiyor.</summary>
    Task<IReadOnlyCollection<DatabaseUserLockDto>> GetUserLocksAsync(
        DatabaseConnectionProfile profile, IReadOnlyCollection<string> databaseNames, CancellationToken cancellationToken)
        => throw new NotSupportedException("Account lock is not supported for this engine.");

    Task SetUserLockedAsync(DatabaseConnectionProfile profile, string userName, string host, bool locked, CancellationToken cancellationToken)
        => throw new NotSupportedException("Account lock is not supported for this engine.");

    // K2: güvensiz yönetici hesaplarını (anonim kullanıcılar + uzak root@'%') kaldırır; root@localhost'a
    // DOKUNMAZ (panel onunla bağlanır). Yalnız MySQL/MariaDB anlamlı uygular; diğer motorlar no-op.
    // Dönüş tipi liste DEĞİL rapor: yalnız BAŞARILANLARIN listesi, başarısızları görünmez kılıyordu
    // ve uç "güvensiz hesap bulunamadı" yazıyordu (gerekçe: DatabaseHardeningReport).
    // Varsayılan gerçekleştirim hiçbir şey yapmaz VE hiçbir şey ölçmez: Measured=false, yani
    // "temiz" DEĞİL "bilinmiyor" der.
    Task<DatabaseHardeningReport> HardenAdminAccountsAsync(DatabaseConnectionProfile profile, CancellationToken cancellationToken)
        => Task.FromResult(DatabaseHardeningReport.Bos());

    /// <summary>
    /// <see cref="HardenAdminAccountsAsync"/> bu motorda anlamli bir is yapiyor mu.
    /// </summary>
    /// <remarks>
    /// Varsayilan <c>false</c>: uygulamayan motor "sertlestirdim" demez. Arayuzun dugmeyi hangi
    /// motorlarda gosterecegi buradan okunur -- orada sabit bir motor listesi tutmak, yazilan
    /// bir sertlestirmenin cagrilamadan olu kalmasina yol acmisti (bkz. DatabaseEngineStatusDto).
    /// </remarks>
    bool SupportsHardening => false;

    // K2 (parolasız-root açığı): yerel root hesaplarına (localhost/127.0.0.1/::1) güçlü parola koyar, tam
    // yetki verir ve yeni parolayı DOĞRULAR. Atomik akışın "uygula" adımı (saklama/rollback servis katmanında).
    // Yalnız MySQL/MariaDB anlamlı uygular; diğer motorlar no-op (parolasız-root onlara özgü değil).
    Task SetRootPasswordAsync(DatabaseConnectionProfile profile, string newPassword, CancellationToken cancellationToken)
        => Task.CompletedTask;

    // Verify a fresh authenticated connection, never an already authenticated pooled session.
    // False means authentication was rejected; unavailable/unknown results must throw.
    Task<bool> VerifyAdminPasswordAsync(DatabaseConnectionProfile profile, CancellationToken cancellationToken)
        => throw new NotSupportedException("Administrative password verification is not supported.");

    /// <summary>
    /// Uzak erişimin bu motordaki mekanizması: <c>mysqlHost</c>, <c>pgHba</c> ya da <c>none</c>.
    /// </summary>
    /// <remarks>
    /// Motor listesi HİÇBİR YERDE elle yazılmaz; hangi motorun neyi desteklediği motorun kendi
    /// sağlayıcısında durur. Desteklemeyen motor <c>none</c> döner ve üst katman onu "desteklenmiyor"
    /// diye gösterir — sessizce başarılı saymaz.
    /// </remarks>
    string RemoteAccessMechanism => "none";

    /// <summary>
    /// Veritabanı kullanıcılarının uzak erişim GERÇEĞİNİ motordan okur (kullanıcı → gerçek).
    /// </summary>
    /// <remarks>
    /// Toplu okur: liste ekranı kullanıcı başına ayrı bağlantı açsaydı, elli hesaplı bir sunucuda
    /// sayfa açılışı elli bağlantı demek olurdu. Sorgu tek seferde çalışır, süzme bellekte yapılır.
    /// </remarks>
    Task<IReadOnlyDictionary<string, RemoteAccessFacts>> ReadRemoteAccessAsync(
        DatabaseConnectionProfile profile,
        IReadOnlyCollection<string> userNames,
        CancellationToken cancellationToken)
        => Task.FromResult<IReadOnlyDictionary<string, RemoteAccessFacts>>(
            new Dictionary<string, RemoteAccessFacts>(StringComparer.OrdinalIgnoreCase));

    /// <summary>
    /// Bir veritabanı kullanıcısının uzak erişimini <paramref name="origins"/> ile EŞİTLER.
    /// </summary>
    /// <param name="password">
    /// Yeni bir hesap kaydı oluşturmak gerekirse kullanılır (MySQL'de her host ayrı hesaptır).
    /// Gerekmiyorsa boş olabilir.
    /// </param>
    /// <remarks>
    /// Boş <paramref name="origins"/> = KAPAT. Eşitleme mantığı: listede olmayan uzak kayıt kalmaz.
    /// </remarks>
    Task ApplyRemoteAccessAsync(
        DatabaseConnectionProfile profile,
        string userName,
        IReadOnlyCollection<string> databaseNames,
        IReadOnlyCollection<RemoteAccessOrigin> origins,
        string password,
        CancellationToken cancellationToken)
        => throw new AdaPanel.Core.Common.AppException("database.remote_not_supported", 400, 400);

    /// <summary>
    /// Silinmiş bir kullanıcıdan kalan uzak erişim kayıtlarını motor tarafında temizler (PostgreSQL:
    /// pg_hba.conf satırları; aynı adla açılacak yeni rol eskisinin iznini devralmasın). Diğer
    /// kullanıcıların satırlarına dokunmaz. MySQL'de hesapla birlikte gittiği için işlem yok.
    /// </summary>
    Task RemoveRemoteAccessAsync(DatabaseConnectionProfile profile, string userName, CancellationToken cancellationToken)
        => Task.CompletedTask;
}

/// <summary>Motordan OKUNAN uzak erişim gerçeği (panelin kaydı değil).</summary>
/// <param name="Hosts">Kullanıcının motorda geçerli host/adres kayıtları.</param>
/// <param name="Databases">Kullanıcının yetkili olduğu veritabanları (kapsam denetimi buradan beslenir).</param>
/// <param name="WarningKey">Motor düzeyinde ek engel varsa i18n anahtarı; yoksa boş.</param>
internal sealed record RemoteAccessFacts(
    IReadOnlyCollection<string> Hosts,
    IReadOnlyCollection<string> Databases,
    string WarningKey)
{
    public static readonly RemoteAccessFacts Empty = new([], [], string.Empty);
}
