using System.Text.Json;
using System.Text.RegularExpressions;
using AdaPanel.Core.Entities;
using AdaPanel.Core.Enums;
using AdaPanel.Core.Dtos.Sites;
using AdaPanel.Core.Interfaces;
using AdaPanel.Data.Persistence;
using AdaPanel.Infrastructure.Options;
using AdaPanel.Infrastructure.Services;
using AdaPanel.Infrastructure.Ssl;
using AdaPanel.Infrastructure.Support;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;
using static AdaPanel.Infrastructure.Ssl.SslBindingRepairService;

namespace AdaPanel.Infrastructure.Tests;

/// <summary>
/// Canli ariza (15.12.2026): eski panel surumlerinin kurdugu win-acme kayitlarinda kurulum eklentisi
/// "None"; yenileme basarili, yeni sertifika depoda, IIS baglamasi eski parmak izinde. Duzeltme:
/// yenileme turundan sonra baglama AYNI kaydin gecmisindeki eski parmak izinden yeniye tasinir.
/// Karar <see cref="SslRenewalRebind"/> (saf), uygulama <see cref="SslBindingRepairService.RebindAfterRenewalAsync"/>.
/// </summary>
public sealed class SslYenilemeSonrasiBaglamaTests
{
    private const string OldA = "1111111111111111111111111111111111111111";
    private const string OldA2 = "2222222222222222222222222222222222222222";
    private const string NewA = "aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa";
    private const string OldB = "3333333333333333333333333333333333333333";
    private const string NewB = "bbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbb";
    private const string Foreign = "9999999999999999999999999999999999999999";

    private static BindingSnapshot Bind(string site, string host, string thumb, int flags = 1, string store = "My") =>
        new(site, host, $"*:443:{host}", "*", 443, thumb, store, flags);

    private static CertificateEvidence Evidence(string thumb, bool valid = true, bool matches = true, bool key = true, int days = 80) =>
        new(new(thumb, "CN=x", DateTime.UtcNow.AddDays(days), valid), "My", matches, key);

    private static SslRenewalRebind.RenewalHistory Renewal(string id, string current, params string[] previous) =>
        new(id, true, current, previous);

    /// <summary>Eski sertifika +10 gun, yenisi +80 gun; ayrintilari senaryo ezer.</summary>
    private static Func<string, string, string, CertificateEvidence?> Reader(Func<string, string, CertificateEvidence?>? over = null) =>
        (thumb, host, _) => over?.Invoke(thumb, host)
            ?? Evidence(thumb, days: thumb is NewA or NewB ? 80 : 10);

    private static readonly BindingSnapshot[] Live =
    [
        Bind("videotools.com.tr", "videotools.com.tr", OldA),
        Bind("videotools.com.tr", "www.videotools.com.tr", OldA),
        Bind("videotools.com.tr", "mail.videotools.com.tr", OldA2),
        Bind("travianpanel.xyz", "travianpanel.xyz", OldB),
    ];

    private static readonly SslRenewalRebind.RenewalHistory[] LiveRenewals =
    [
        Renewal("A", NewA, OldA2, OldA),
        Renewal("B", NewB, OldB),
    ];

    [Fact]
    public void Canlidaki_dort_baglama_secilir_ve_dogru_sertifikaya_gider()
    {
        var plan = SslRenewalRebind.Plan(LiveRenewals, Live, Reader());
        Assert.Empty(plan.Skipped);
        Assert.Equal(4, plan.Updates.Count);
        Assert.All(plan.Updates.Where(u => u.Binding.Thumbprint is OldA or OldA2), u => Assert.Equal(NewA, u.NewThumbprint));
        Assert.Equal(NewB, plan.Updates.Single(u => u.Binding.HostName == "travianpanel.xyz").NewThumbprint);
    }

    [Theory]
    [InlineData("already-new")]
    [InlineData("foreign-cert")]
    [InlineData("no-sni")]
    [InlineData("ccs")]
    [InlineData("san-mismatch")]
    [InlineData("no-private-key")]
    [InlineData("expired-new")]
    [InlineData("staging")]
    [InlineData("single-history")]
    [InlineData("not-newer")]
    [InlineData("shared-binding")]
    [InlineData("wildcard-host")]
    [InlineData("empty-host")]
    [InlineData("old-unreadable")]
    public void Kosul_saglanmazsa_baglamaya_dokunulmaz(string senaryo)
    {
        var binding = Bind("site", "example.test", OldA);
        var renewals = new[] { Renewal("A", NewA, OldA) };
        var inventory = new List<BindingSnapshot> { binding };
        Func<string, string, CertificateEvidence?>? over = null;
        switch (senaryo)
        {
            case "already-new": inventory[0] = binding with { Thumbprint = NewA }; break;
            case "foreign-cert": inventory[0] = binding with { Thumbprint = Foreign }; break;
            case "no-sni": inventory[0] = binding with { Flags = 0 }; break;
            case "ccs": inventory[0] = binding with { Flags = 3 }; break;
            case "san-mismatch": over = (t, _) => t == NewA ? Evidence(t, matches: false) : null; break;
            case "no-private-key": over = (t, _) => t == NewA ? Evidence(t, key: false) : null; break;
            case "expired-new": over = (t, _) => t == NewA ? Evidence(t, valid: false) : null; break;
            case "staging": renewals = [renewals[0] with { Production = false }]; break;
            case "single-history": renewals = [Renewal("A", NewA)]; break;
            case "not-newer": over = (t, _) => Evidence(t, days: t == NewA ? 5 : 10); break;
            case "shared-binding": inventory.Add(binding with { Information = "10.0.0.1:443:example.test", Ip = "10.0.0.1" }); break;
            case "wildcard-host": inventory[0] = Bind("site", "*.example.test", OldA); break;
            case "empty-host": inventory[0] = Bind("site", "", OldA, flags: 0); break;
        }
        var reader = senaryo == "old-unreadable"
            ? (Func<string, string, string, CertificateEvidence?>)((t, _, _) => t == OldA ? null : Evidence(t, days: 80))
            : Reader(over);
        var plan = SslRenewalRebind.Plan(renewals, inventory, reader);
        Assert.Empty(plan.Updates);
    }

    [Fact]
    public void Iki_kayit_ayni_baglama_icin_farkli_yeni_sertifika_onerirse_dokunulmaz_ve_raporlanir()
    {
        var plan = SslRenewalRebind.Plan([Renewal("A", NewA, OldA), Renewal("B", NewB, OldA)],
            [Bind("site", "example.test", OldA)], Reader());
        Assert.Empty(plan.Updates);
        Assert.Equal("ambiguous_renewals", Assert.Single(plan.Skipped).Reason);
    }

    [Fact]
    public void Gecmis_okuyucu_son_basarili_N_ve_onceki_E_cikarir_hatali_girisleri_saymaz()
    {
        using var doc = JsonDocument.Parse("""
            [{"Id":"A","History":[
              {"Success":true,"OrderResults":[{"Success":true,"Thumbprint":"1111111111111111111111111111111111111111"}]},
              {"Success":false,"OrderResults":[{"Success":false,"Thumbprint":"4444444444444444444444444444444444444444"}]},
              {"Success":true,"OrderResults":[{"Success":true,"Thumbprint":"AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA"}]}]},
             {"Id":"B","History":[]},{"Id":"C"}]
            """);
        var list = SslRenewalRebind.ReadHistories(doc.RootElement.EnumerateArray(), production: true);
        var a = list.Single(r => r.RenewalId == "A");
        Assert.Equal("AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA", a.Current);
        Assert.Equal(["1111111111111111111111111111111111111111"], a.Previous);
        Assert.Equal("", list.Single(r => r.RenewalId == "B").Current);
        Assert.DoesNotContain(list, r => r.RenewalId == "C");
    }

    // ---- AKIS: RenewAllAsync gercekten cagiriyor mu? ----

    [Fact]
    public async Task Yenileme_sonrasi_eski_baglamalar_tasinir_ve_ikinci_tur_dokunmaz()
    {
        using var f = new Flow();
        var first = await f.Service.RenewAllAsync();
        Assert.True(first.BindingUpdateMeasured);
        Assert.Equal(2, first.BindingsUpdatedCount);
        Assert.Equal(0, first.BindingUpdateFailedCount);
        Assert.Equal(2, f.Writes);
        Assert.All(f.State, b => Assert.Equal(NewA, b.Thumbprint, ignoreCase: true));
        Assert.Equal(2, first.BindingUpdates.Length);
        Assert.Contains(first.BindingUpdates, l => l.Contains(OldA) && l.Contains(NewA));
        Assert.Contains(OldA2, first.Output);
        Assert.Equal("", first.FailureReason);

        var second = await f.Service.RenewAllAsync();
        Assert.Equal(2, f.Writes);
        Assert.Equal(0, second.BindingsUpdatedCount);
        Assert.True(second.BindingUpdateMeasured);
    }

    [Fact]
    public async Task Bir_baglama_dusurse_digeri_surer_ve_hata_raporlanir()
    {
        using var f = new Flow { FailHost = "www.example.test" };
        var result = await f.Service.RenewAllAsync();
        Assert.Equal(1, result.BindingsUpdatedCount);
        Assert.Equal(1, result.BindingUpdateFailedCount);
        Assert.Contains("www.example.test", result.FailureReason);
        Assert.Contains("www.example.test", result.Output);
        Assert.Equal(OldA2, f.State.Single(b => b.HostName == "www.example.test").Thumbprint, ignoreCase: true);
        Assert.Equal(NewA, f.State.Single(b => b.HostName == "example.test").Thumbprint, ignoreCase: true);
    }

    [Fact]
    public async Task Yetki_reddi_mutasyonu_durdurur_ve_yutulmaz()
    {
        using var f = new Flow();
        f.RevokeAfterRenewal = true;
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => f.Service.RenewAllAsync(f.Approve, default));
        Assert.Equal(0, f.Writes);
    }

    [Fact]
    public async Task Yetki_ilk_mutasyondan_sonra_giderse_ikincisi_yapilmaz()
    {
        using var f = new Flow();
        f.RevokeAfterWrites = 1;
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => f.Service.RenewAllAsync(f.Approve, default));
        Assert.Equal(1, f.Writes);
    }

    [Fact]
    public async Task Iptal_mutasyonu_durdurur()
    {
        using var f = new Flow();
        using var cts = new CancellationTokenSource();
        f.OnRenewal = () => cts.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => f.Service.RenewAllAsync(cts.Token));
        Assert.Equal(0, f.Writes);
    }

    [Fact]
    public async Task Kayitlar_okunamazsa_adim_olculemedi_der_basari_demez()
    {
        using var f = new Flow { RecordsThrow = true };
        var result = await f.Service.RenewAllAsync();
        Assert.False(result.BindingUpdateMeasured);
        Assert.Equal(0, f.Writes);
        Assert.Contains("olculemedi", result.FailureReason);
    }

    [Fact]
    public async Task Duraklatilmis_kayit_da_dahildir_cunku_yeni_sertifika_zaten_yenilenmistir()
    {
        using var f = new Flow();
        await f.Files.WriteAsync("config/ssl.json", new[] { new AdaPanel.Core.Dtos.Ssl.SslCertificateDto
        {
            HostName = "example.test", SiteName = "site", Thumbprint = NewA, Port = 443, NotAfterUtc = DateTime.UtcNow.AddDays(80),
            ManagedRenewalId = "A", ManagedRenewalSiteId = 7, RenewalPaused = true
        } });
        var result = await f.Service.RenewAllAsync();
        Assert.Equal(2, result.BindingsUpdatedCount);
    }

    [Fact]
    public async Task Duraklatma_varken_kimliksiz_kayitlar_da_yenilenir_duraklatilan_haric()
    {
        using var f = new Flow();
        await f.Files.WriteAsync("config/ssl.json", new[] { new AdaPanel.Core.Dtos.Ssl.SslCertificateDto
        {
            HostName = "p.test", SiteName = "site", Thumbprint = NewA, Port = 443, NotAfterUtc = DateTime.UtcNow.AddDays(80),
            ManagedRenewalId = "PAUSED", ManagedRenewalSiteId = 7, RenewalPaused = true
        } });
        var result = await f.Service.RenewAllAsync();
        Assert.Contains(f.Commands, c => c.Contains("--id \"legacy\""));
        Assert.Contains(f.Commands, c => c.Contains("--id \"A\""));
        Assert.DoesNotContain(f.Commands, c => c.Contains("PAUSED"));
        Assert.DoesNotContain(f.Commands, c => c == "--renew --baseuri https://acme-v02.api.letsencrypt.org/");
        Assert.True(result.Measured);
    }

    [Fact]
    public async Task Duraklatma_varken_kayitlar_okunamazsa_tur_basari_demez()
    {
        using var f = new Flow { RecordsThrow = true };
        await f.Files.WriteAsync("config/ssl.json", new[] { new AdaPanel.Core.Dtos.Ssl.SslCertificateDto
        {
            HostName = "p.test", SiteName = "site", Thumbprint = NewA, Port = 443, NotAfterUtc = DateTime.UtcNow.AddDays(80),
            ManagedRenewalId = "PAUSED", ManagedRenewalSiteId = 7, RenewalPaused = true
        } });
        var result = await f.Service.RenewAllAsync();
        Assert.False(result.Measured);
        Assert.Empty(f.Commands);
    }

    private sealed class Flow : IDisposable
    {
        private readonly string root = Path.Combine(Path.GetTempPath(), "AdaPanelSslRebind-" + Guid.NewGuid().ToString("N"));
        private readonly SqliteConnection connection = new("Data Source=:memory:");
        private readonly AdaPanelDbContext db;
        public JsonFileStore Files { get; }
        public WinAcmeSslService Service { get; }
        public List<BindingSnapshot> State { get; } = [Bind("site", "example.test", OldA), Bind("site", "www.example.test", OldA2)];
        public int Writes;
        public string FailHost = "";
        public bool RecordsThrow, RevokeAfterRenewal;
        public int RevokeAfterWrites = -1;
        public Action? OnRenewal;
        public List<string> Commands { get; } = [];
        private bool renewed;

        public Flow()
        {
            Files = new(Microsoft.Extensions.Options.Options.Create(new PanelRuntimeOptions { DataRoot = root }));
            connection.Open();
            db = new AdaPanelDbContext(new DbContextOptionsBuilder<AdaPanelDbContext>().UseSqlite(connection).Options);
            db.Database.EnsureCreated();
            var directory = Files.EnsureDirectory("fake-acme");
            File.WriteAllText(Path.Combine(directory, "wacs.exe"), "never executed");
            db.InstalledComponents.Add(new InstalledComponent { ComponentId = "win-acme", Status = ComponentInstallStatus.Installed, InstallDir = directory });
            db.SaveChanges();
            var json = new JsonSerializerOptions(JsonSerializerDefaults.Web);
            var repair = new SslBindingRepairService(Files, new Sites(), new ConcurrencyLock(), new EphemeralDataProtectionProvider())
            {
                Command = (script, ct) =>
                {
                    ct.ThrowIfCancellationRequested();
                    if (script == SslBindingRepairService.InventoryScript)
                        return Task.FromResult(new CommandResult { StandardOutput = JsonSerializer.Serialize(State, json) });
                    var m = Regex.Match(script, @"\$dn = '([^']*)'; \$port = (\d+); \$thumb = '([^']*)'");
                    var host = m.Groups[1].Value;
                    if (host == FailHost)
                        return Task.FromResult(new CommandResult { ExitCode = 1, StandardError = "SSL_BINDING_FAILED_ROLLED_BACK" });
                    Writes++;
                    var i = State.FindIndex(b => b.HostName == host);
                    State[i] = State[i] with { Thumbprint = m.Groups[3].Value };
                    return Task.FromResult(new CommandResult { StandardOutput = "OK" });
                },
                CertificateReader = (thumb, host, store) => new(new(thumb, "CN=" + host, DateTime.UtcNow.AddDays(thumb.Equals(NewA, StringComparison.OrdinalIgnoreCase) ? 80 : 10), true),
                    store.Length > 0 ? store : "My", host.EndsWith("example.test"), true)
            };
            Service = new WinAcmeSslService(db, null!, null!, Files, null!, NullLogger<WinAcmeSslService>.Instance,
                bindingReader: _ => Task.FromResult<IReadOnlyCollection<IisHttpsBinding>?>(State.Select(b => new IisHttpsBinding
                { SiteName = b.SiteName, BindingInformation = b.Information, Thumbprint = b.Thumbprint.ToLowerInvariant(), CertificateReadable = true, StoreName = b.StoreName }).ToArray()),
                bindingRepair: repair)
            {
                RenewalCommand = (_, args, _) => { Commands.Add(args); renewed = true; OnRenewal?.Invoke(); return Task.FromResult(new CommandResult { ExitCode = 0 }); },
                RenewalRecordsAsync = (_, _, _) => RecordsThrow ? throw new IOException("unreadable") : Task.FromResult<IReadOnlyList<JsonElement>>(Records())
            };
        }

        public Task Approve(CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            if ((RevokeAfterRenewal && renewed) || (RevokeAfterWrites >= 0 && Writes >= RevokeAfterWrites)) throw new UnauthorizedAccessException();
            return Task.CompletedTask;
        }

        private static IReadOnlyList<JsonElement> Records()
        {
            using var doc = JsonDocument.Parse($$"""
                [{"Id":"A","History":[
                  {"Success":true,"OrderResults":[{"Success":true,"Thumbprint":"{{OldA2.ToUpperInvariant()}}"}]},
                  {"Success":true,"OrderResults":[{"Success":true,"Thumbprint":"{{OldA.ToUpperInvariant()}}"}]},
                  {"Success":true,"OrderResults":[{"Success":true,"Thumbprint":"{{NewA.ToUpperInvariant()}}"}]}]},
                 {"Id":"legacy","History":[]},{"Id":"PAUSED","History":[]}]
                """);
            return doc.RootElement.EnumerateArray().Select(e => e.Clone()).ToArray();
        }

        public void Dispose() { db.Dispose(); connection.Dispose(); if (Directory.Exists(root)) Directory.Delete(root, true); }
    }

    private sealed class Sites : IIisSiteService
    {
        private readonly SiteDto site = new() { Id = 7, Name = "site", PhysicalPath = "C:\\site", ApplicationRootPath = "/", ApplicationPoolName = "pool" };
        public Task<SiteDto> GetSiteAsync(string name, CancellationToken ct = default) { ct.ThrowIfCancellationRequested(); return Task.FromResult(site); }
        public Task<IReadOnlyCollection<SiteDto>> GetSitesAsync(CancellationToken ct = default) => Task.FromResult<IReadOnlyCollection<SiteDto>>([site]);
        public Task<SiteDto> CreateSiteAsync(CreateSiteRequest r, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<SiteDto> UpdatePhysicalPathAsync(string s, string p, CancellationToken ct = default) => throw new NotSupportedException();
        public Task DeleteSiteAsync(string s, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<SiteDto> StartSiteAsync(string s, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<SiteDto> StopSiteAsync(string s, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<SiteDto> AddBindingAsync(string s, SiteBindingRequest r, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<SiteDto> RemoveBindingAsync(string s, RemoveSiteBindingRequest r, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<IReadOnlyCollection<SiteDto>> ImportExistingSitesAsync(CancellationToken ct = default) => throw new NotSupportedException();
    }
}

/// <summary>Onarim envanteri, ozeti bos BASKA baglar yuzunden tum sitelerde 502 vermemeli.</summary>
public sealed class SslOnarimEnvanteriBosOzetTests
{
    private static async Task<(bool Success, string Out)> RunInventory(string bindings)
    {
        var script = SslBindingRepairService.InventoryScript.Replace("Import-Module WebAdministration -ErrorAction Stop", "");
        var mock = "function Get-Website { @([pscustomobject]@{Name='s'; Bindings=[pscustomobject]@{Collection=@(" + bindings + ")}}) }\n";
        var result = await ProcessRunner.RunPowerShellAsync(mock + script, default);
        return (result.Success, result.StandardOutput);
    }

    private static string B(string info, string hash, string flags) =>
        $"[pscustomobject]@{{protocol='https'; bindingInformation='{info}'; certificateHash={hash}; certificateStoreName='My'; sslFlags={flags}}}";

    [Theory]
    [InlineData("$null")]
    [InlineData("''")]
    public async Task Ozeti_bos_baska_bag_envanteri_durdurmaz_ve_sertifika_yok_olarak_gelir(string bosOzet)
    {
        var (ok, output) = await RunInventory(
            B("*:443:ok.test", "'aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa'", "1") + "," + B("*:443:bos.test", bosOzet, "1") + "," + B("*:444:ccs.test", bosOzet, "3"));
        Assert.True(ok, output);
        var rows = JsonSerializer.Deserialize<BindingSnapshot[]>(output, new JsonSerializerOptions(JsonSerializerDefaults.Web))!;
        Assert.Equal(3, rows.Length);
        Assert.Equal("", rows.Single(r => r.HostName == "bos.test").Thumbprint);
        Assert.Equal("aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa", rows.Single(r => r.HostName == "ok.test").Thumbprint);
    }

    [Theory]
    [InlineData("'zz'", "1")]
    [InlineData("'aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa'", "$null")]
    public async Task Bozuk_ozet_ya_da_okunamayan_bayrak_hala_durdurur(string hash, string flags)
    {
        var (ok, _) = await RunInventory(B("*:443:bozuk.test", hash, flags));
        Assert.False(ok);
    }

    [Fact]
    public void Hedef_bagin_kendisi_sertifikasizsa_onarim_engellenir()
    {
        var target = new BindingSnapshot("s", "bos.test", "*:443:bos.test", "*", 443, "", "", 1);
        var candidate = new CertificateEvidence(new("n", "CN=x", DateTime.UtcNow.AddDays(50), true), "My", true, true);
        Assert.NotEqual("", BlockReason(target, [target], candidate, null));
    }
}

public sealed class SslUyariVeDuraklatmaTests
{
    private static AdaPanel.Core.Dtos.Ssl.SslCertificateDto Cert(bool? bound, DateTime? stamp) => new()
    { HostName = "h.test", SiteName = "s", Thumbprint = new string('a', 40), NotAfterUtc = DateTime.UtcNow.AddDays(60), IsCertificateBound = bound, BindingCheckedAtUtc = stamp };

    [Fact]
    public void Taze_olculmus_sapma_uyari_uretir()
    {
        var now = DateTime.UtcNow;
        var alert = Assert.Single(AdaPanel.Infrastructure.Automation.AutomationService.SslHealthAlerts([Cert(false, now.AddHours(-1))], "completed", now, "", now));
        Assert.Equal("cert-binding:s:h.test", alert.Key);
        Assert.Contains("Nginx", alert.Body);
    }

    [Theory]
    [InlineData(true, 1)]      // bag dogru (otomatik tasima basarili)
    [InlineData(null, 1)]      // olculemedi
    [InlineData(false, 24 * 40)] // bayat olcum
    public void Dogru_olculemedi_ya_da_bayat_baglama_uyari_uretmez(bool? bound, int ageHours)
    {
        var now = DateTime.UtcNow;
        Assert.Empty(AdaPanel.Infrastructure.Automation.AutomationService.SslHealthAlerts([Cert(bound, now.AddHours(-ageHours))], "completed", now, "", now));
    }

    [Theory]
    [InlineData("failed", true)]
    [InlineData("completed_with_errors", true)]
    [InlineData("completed", false)]
    public void Yenileme_turu_hatasi_uyari_uretir_basari_uretmez(string status, bool expected)
    {
        var now = DateTime.UtcNow;
        var alerts = AdaPanel.Infrastructure.Automation.AutomationService.SslHealthAlerts([], status, now.AddHours(-2), "x", now);
        Assert.Equal(expected, alerts.Any(a => a.Key == "ssl-renewal-run"));
    }

    [Fact]
    public void Eski_hata_durumu_artik_uyari_uretmez()
    {
        var now = DateTime.UtcNow;
        Assert.Empty(AdaPanel.Infrastructure.Automation.AutomationService.SslHealthAlerts([], "failed", now.AddDays(-5), "x", now));
    }
}
