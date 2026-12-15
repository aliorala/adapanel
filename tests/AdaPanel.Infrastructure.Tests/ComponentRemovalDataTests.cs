using System.Reflection;
using AdaPanel.Core.Common;
using AdaPanel.Core.Dtos.Components;
using AdaPanel.Core.Entities;
using AdaPanel.Core.Enums;
using AdaPanel.Core.Interfaces;
using AdaPanel.Data.Persistence;
using AdaPanel.Infrastructure.Bootstrap;
using AdaPanel.Infrastructure.Options;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace AdaPanel.Infrastructure.Tests;

/// <summary>
/// Madde 1: bileşen kaldırma veriyi (veritabanı, posta, Redis) VARSAYILAN olarak korur; silmek ayrı bir istek ve
/// sunucuda doğrulanan bileşen adı ister. Gerçek servis komutu çalışmaz: kayıtlı ServiceName boş bırakılır.
/// </summary>
public sealed class ComponentRemovalDataTests : IDisposable
{
    private readonly string root = Path.Combine(Path.GetTempPath(), "adapanel-removal-" + Guid.NewGuid().ToString("N"));
    private readonly SqliteConnection connection = new("Data Source=:memory:");
    private readonly AdaPanelDbContext db;
    private readonly List<string> audits = [];
    private readonly PlainProtector protector = new();

    public ComponentRemovalDataTests()
    {
        connection.Open();
        db = new AdaPanelDbContext(new DbContextOptionsBuilder<AdaPanelDbContext>().UseSqlite(connection).Options);
        db.Database.EnsureCreated();
    }

    private ComponentBootstrapper Create()
    {
        var audit = DispatchProxy.Create<IAuditService, AuditProxy>();
        ((AuditProxy)(object)audit).Sink = audits;
        return new ComponentBootstrapper(db, null!, protector, audit,
            Microsoft.Extensions.Options.Options.Create(new PanelRuntimeOptions { DataRoot = root }), null!, null!,
            NullLogger<ComponentBootstrapper>.Instance);
    }

    private string Install(string componentId, string displayName, string relativeDir, params (string Path, string Content)[] files)
    {
        var dir = Path.Combine(root, "runtimes", relativeDir);
        foreach (var (path, content) in files)
        {
            var full = Path.Combine(dir, path);
            Directory.CreateDirectory(Path.GetDirectoryName(full)!);
            File.WriteAllText(full, content);
        }
        db.InstalledComponents.Add(new InstalledComponent
        {
            ComponentId = componentId, DisplayName = displayName, Version = "11.4.2", InstallDir = dir,
            ServiceName = string.Empty, Status = ComponentInstallStatus.Installed,
            ProtectedConfigurationJson = protector.Protect("{\"generatedPassword\":\"keep-me-secret\"}")
        });
        db.SaveChanges();
        return dir;
    }

    [Theory]
    [InlineData("mariadb-11", "MariaDB 11", "mariadb/11", "data/customer.ibd")]
    [InlineData("mysql-8", "MySQL 8", "mysql/8", "data/customer.ibd")]
    [InlineData("postgresql-16", "PostgreSQL 16", "postgresql/16", "data/base/1/customer")]
    [InlineData("stalwart-mail", "Stalwart Mail Server", "stalwart", "data/stalwart.db")]
    [InlineData("stalwart-mail", "Stalwart Mail Server", "stalwart", "etc/config.json")]
    [InlineData("redis", "Redis", "redis", "data/dump.rdb")]
    public async Task Removal_keeps_customer_data_by_default_and_removes_only_the_program(
        string id, string name, string relative, string dataFile)
    {
        var dir = Install(id, name, relative, ("bin/server.exe", "program"), (dataFile, "customer data"));

        var warnings = await Create().RemoveAsync(id, null, null);

        Assert.Empty(warnings);
        Assert.Equal("customer data", File.ReadAllText(Path.Combine(dir, dataFile)));
        Assert.False(File.Exists(Path.Combine(dir, "bin", "server.exe")));
        Assert.Null(await db.InstalledComponents.FirstOrDefaultAsync(item => item.ComponentId == id));
        Assert.Contains(audits, line => line.Contains("PRESERVED") && line.Contains(Path.GetFileName(dataFile.Split('/')[0])));
        Assert.Empty(Directory.GetDirectories(Path.GetDirectoryName(dir)!, ".*-preserved-*"));
    }

    [Fact]
    public async Task Data_deletion_needs_the_component_name_and_is_refused_by_the_server_before_anything_is_touched()
    {
        var dir = Install("mariadb-11", "MariaDB 11", "mariadb/11", ("bin/server.exe", "program"), ("data/customer.ibd", "customer data"));
        var service = Create();

        foreach (var attempt in new ComponentRemovalOptions?[]
        {
            new() { DeleteData = true },
            new() { DeleteData = true, ConfirmationName = "" },
            new() { DeleteData = true, ConfirmationName = "mysql-8" },
            new() { DeleteData = true, ConfirmationName = "yes" }
        })
        {
            var error = await Assert.ThrowsAsync<AppException>(() => service.RemoveAsync("mariadb-11", null, null, default, attempt));
            Assert.Equal("software.remove.data_confirmation_required", error.MessageKey);
        }

        Assert.Equal("customer data", File.ReadAllText(Path.Combine(dir, "data", "customer.ibd")));
        Assert.Equal("program", File.ReadAllText(Path.Combine(dir, "bin", "server.exe")));
        Assert.NotNull(await db.InstalledComponents.FirstOrDefaultAsync(item => item.ComponentId == "mariadb-11"));
        Assert.Empty(audits);
    }

    [Theory]
    [InlineData("MariaDB 11")]
    [InlineData("  mariadb 11 ")]
    [InlineData("mariadb-11")]
    public async Task Typing_the_component_name_deletes_the_data_and_the_audit_record_says_so(string typed)
    {
        var dir = Install("mariadb-11", "MariaDB 11", "mariadb/11", ("bin/server.exe", "program"), ("data/customer.ibd", "customer data"));

        await Create().RemoveAsync("mariadb-11", null, null, default,
            new ComponentRemovalOptions { DeleteData = true, ConfirmationName = typed });

        Assert.False(Directory.Exists(dir));
        Assert.Contains(audits, line => line.Contains("DELETED"));
        Assert.DoesNotContain(audits, line => line.Contains("PRESERVED"));
    }

    [Fact]
    public async Task Data_that_cannot_be_set_aside_stops_the_removal_with_nothing_deleted()
    {
        var dir = Install("redis", "Redis", "redis", ("bin/redis-server.exe", "program"), ("data/dump.rdb", "customer data"));
        using var held = new FileStream(Path.Combine(dir, "data", "dump.rdb"), FileMode.Open, FileAccess.Read, FileShare.None);

        var error = await Assert.ThrowsAsync<AppException>(() => Create().RemoveAsync("redis", null, null));

        Assert.Equal("software.remove.data_preserve_failed", error.MessageKey);
        Assert.Equal("program", File.ReadAllText(Path.Combine(dir, "bin", "redis-server.exe")));
        Assert.NotNull(await db.InstalledComponents.FirstOrDefaultAsync(item => item.ComponentId == "redis"));
        Assert.Contains(audits, line => line.Contains("NOT removed"));
    }

    [Fact]
    public async Task Reinstall_finds_the_kept_password_and_version_so_the_kept_data_can_be_opened()
    {
        Install("mariadb-11", "MariaDB 11", "mariadb/11", ("bin/server.exe", "program"), ("data/customer.ibd", "customer data"));
        var service = Create();
        await service.RemoveAsync("mariadb-11", null, null);

        var state = service.ReadPreservedState("mariadb-11");

        Assert.NotNull(state);
        Assert.Equal("keep-me-secret", state!.GeneratedPassword);
        Assert.Equal("11.4.2", state.Version);
        // Aynı sürüm ya da daha yeni sürüm kurulabilir.
        ComponentBootstrapper.EnsurePreservedDataUsable(new() { Id = "mariadb-11", Version = "11.8.1" }, state);
        // Veriyi yazandan ESKİ ana sürüm veriye dokunmadan anlaşılır hatayla reddedilir.
        var older = Assert.Throws<AppException>(() =>
            ComponentBootstrapper.EnsurePreservedDataUsable(new() { Id = "mariadb-11", Version = "10.6.0" }, state));
        Assert.Equal("software.preserved_data_unusable", older.MessageKey);
    }

    [Fact]
    public async Task Deleting_the_data_also_forgets_the_kept_password()
    {
        Install("mariadb-11", "MariaDB 11", "mariadb/11", ("data/customer.ibd", "customer data"));
        var service = Create();
        await service.RemoveAsync("mariadb-11", null, null);
        Assert.NotNull(service.ReadPreservedState("mariadb-11"));
        Install("mariadb-11", "MariaDB 11", "mariadb/11", ("bin/server.exe", "program"));

        await service.RemoveAsync("mariadb-11", null, null, default,
            new ComponentRemovalOptions { DeleteData = true, ConfirmationName = "MariaDB 11" });

        Assert.Null(service.ReadPreservedState("mariadb-11"));
    }

    [Fact]
    public async Task Impact_lists_where_the_data_stays_and_the_name_to_type()
    {
        var dir = Install("stalwart-mail", "Stalwart Mail Server", "stalwart", ("data/stalwart.db", "mail"), ("etc/config.json", "{}"));

        var impact = await Create().GetRemovalImpactAsync("stalwart-mail");

        Assert.True(impact.HoldsData);
        Assert.Equal("mail", impact.DataKind);
        Assert.Equal("Stalwart Mail Server", impact.ConfirmationName);
        Assert.Contains(Path.Combine(dir, "data"), impact.DataPaths);
        Assert.Contains(Path.Combine(dir, "etc"), impact.DataPaths);
    }

    [Theory]
    [InlineData("mariadb-11")]
    [InlineData("mysql-8")]
    [InlineData("postgresql-16")]
    [InlineData("stalwart-mail")]
    [InlineData("redis")]
    [InlineData("mailenable-standard")]
    [InlineData("roundcube")]
    [InlineData("docker-engine")]
    public void Every_component_that_holds_customer_data_is_known_to_the_policy(string id)
        => Assert.True(ComponentDataPolicy.HoldsData(id));

    [Theory]
    [InlineData("php-8.3")]
    [InlineData("nginx")]
    [InlineData("memcached")]
    [InlineData("composer")]
    public void Stateless_components_hold_no_data(string id)
        => Assert.False(ComponentDataPolicy.HoldsData(id));

    [Fact]
    public async Task Redis_data_survives_a_replacement_of_its_installation_directory()
    {
        // Madde 102: redis veriyi kurulum dizininin İÇİNDE (data/dump.rdb) tutar; güncelleme dizini silerken veriyi de siliyordu.
        Assert.Contains("data", ComponentBootstrapper.DataDirectoriesToPreserve("redis"));
        await Task.CompletedTask;
    }

    public class AuditProxy : DispatchProxy
    {
        public List<string> Sink { get; set; } = [];

        protected override object? Invoke(MethodInfo? targetMethod, object?[]? args)
        {
            if (targetMethod?.Name != nameof(IAuditService.WriteAsync)) throw new NotSupportedException();
            Sink.Add((string)args![2]!);
            return Task.CompletedTask;
        }
    }

    private sealed class PlainProtector : ISecretProtector
    {
        public string Protect(string plaintext) => "protected:" + plaintext;
        public string Unprotect(string protectedValue) => protectedValue["protected:".Length..];
    }

    public void Dispose()
    {
        db.Dispose();
        connection.Dispose();
        if (Directory.Exists(root)) Directory.Delete(root, recursive: true);
    }
}
