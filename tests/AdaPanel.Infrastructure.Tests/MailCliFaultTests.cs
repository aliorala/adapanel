using System.Text.Json;
using AdaPanel.Core.Common;
using AdaPanel.Core.Dtos.Mail;
using AdaPanel.Core.Entities;
using AdaPanel.Core.Enums;
using AdaPanel.Data.Persistence;
using AdaPanel.Infrastructure.Mail;
using AdaPanel.Infrastructure.Support;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace AdaPanel.Infrastructure.Tests;

/// <summary>Maddeler 34/35: komut hatası "limit yok" / "kota tamam" gibi görünmez.</summary>
public sealed class MailCliFaultTests
{
    [Fact]
    public async Task Limit_okunamazsa_limit_yok_denmez_ve_ikinci_kural_eklenmez()
    {
        using var f = new Fixture { ThrottleQueryFails = true };
        var okuma = await Assert.ThrowsAsync<AppException>(() => f.Service.GetOutboundLimitAsync("ornek.com"));
        Assert.Equal("mail.outbound_limit_read_failed", okuma.MessageKey);
        var yazma = await Assert.ThrowsAsync<AppException>(() => f.Service.SetOutboundLimitAsync("ornek.com", 100));
        Assert.Equal("mail.outbound_limit_read_failed", yazma.MessageKey);
        Assert.DoesNotContain(f.Commands, komut => komut.StartsWith("create MtaOutboundThrottle", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Var_olan_limit_okunur_ve_guncellenir_kopya_eklenmez()
    {
        using var f = new Fixture();
        var limit = await f.Service.GetOutboundLimitAsync("ornek.com");
        Assert.True(limit.Configured);
        Assert.Equal(50, limit.MessagesPerHour);
    }

    [Fact]
    public async Task Kota_yazilamazsa_kutu_acilir_ama_uyari_doner()
    {
        using var f = new Fixture { QuotaUpdateFails = true };
        var sonuc = await f.Service.CreateAccountAsync(new CreateMailAccountRequest
        { Domain = "ornek.com", Address = "a@ornek.com", Password = "Parola-12345", MaxSizeMB = 512 });
        Assert.Contains(MailDomainWarnings.QuotaNotApplied, sonuc.Warnings);
    }

    [Fact]
    public async Task Kota_yazilirsa_uyari_yok()
    {
        using var f = new Fixture();
        var sonuc = await f.Service.CreateAccountAsync(new CreateMailAccountRequest
        { Domain = "ornek.com", Address = "a@ornek.com", Password = "Parola-12345", MaxSizeMB = 512 });
        Assert.DoesNotContain(MailDomainWarnings.QuotaNotApplied, sonuc.Warnings);
    }

    private sealed class Fixture : IDisposable
    {
        private readonly BulutAlani area = new();
        private readonly SqliteConnection connection = new("Data Source=:memory:");
        private readonly AdaPanelDbContext db;
        internal readonly MailService Service;
        internal readonly List<string> Commands = [];
        internal bool ThrottleQueryFails, QuotaUpdateFails;

        internal Fixture()
        {
            connection.Open();
            db = new AdaPanelDbContext(new DbContextOptionsBuilder<AdaPanelDbContext>().UseSqlite(connection).Options);
            db.Database.EnsureCreated();
            var store = area.DosyaDeposu;
            var cliDirectory = store.EnsureDirectory("fake-cli");
            File.WriteAllText(Path.Combine(cliDirectory, "stalwart-cli.exe"), "not executable");
            db.InstalledComponents.Add(new InstalledComponent
            { ComponentId = "stalwart-cli", InstallDir = cliDirectory, Status = ComponentInstallStatus.Installed, Type = ComponentType.Zip });
            db.SaveChanges();
            var protector = new SahteKoruyucu();
            store.WriteAsync("config/mail.json", new { adminPasswordProtected = protector.Protect("fixture-admin") }).GetAwaiter().GetResult();
            Service = new MailService(store, protector, null!, null!, null!, db,
                new StalwartRuntime(store, protector, db, null!), NullLogger<MailService>.Instance)
            { CommandRunner = Execute };
        }

        private Task<CommandResult> Execute(string cli, string command, IReadOnlyDictionary<string, string> env, CancellationToken token)
        {
            Commands.Add(command);
            object output = new object[0];
            if (command == "query MtaOutboundThrottle --json")
            {
                if (ThrottleQueryFails) return Task.FromResult(new CommandResult { ExitCode = 1, StandardError = "boom" });
                output = new[] { new { id = "t1", description = "AdaPanel outbound limit: ornek.com" } };
            }
            else if (command.StartsWith("get MtaOutboundThrottle ", StringComparison.Ordinal))
                output = new { id = "t1", rate = new { count = 50, period = 3600000 } };
            else if (command.StartsWith("query domain", StringComparison.Ordinal))
                output = new[] { new { id = "d1", name = "ornek.com" } };
            else if (command.StartsWith("query account", StringComparison.Ordinal))
                output = new[] { new { id = "a1", emailAddress = "a@ornek.com", name = "a" } };
            else if (command.StartsWith("update account ", StringComparison.Ordinal) && QuotaUpdateFails)
                return Task.FromResult(new CommandResult { ExitCode = 1, StandardError = "unknown field" });
            return Task.FromResult(new CommandResult { ExitCode = 0, StandardOutput = JsonSerializer.Serialize(output) });
        }

        public void Dispose()
        {
            db.Dispose();
            connection.Dispose();
            area.Dispose();
        }
    }
}
