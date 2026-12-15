using System.Reflection;
using AdaPanel.Core.Common;
using AdaPanel.Core.Dtos.Sites;
using AdaPanel.Core.Interfaces;
using AdaPanel.Infrastructure.Iis;
using AdaPanel.Infrastructure.Options;
using AdaPanel.Infrastructure.Security;
using AdaPanel.Infrastructure.Subscriptions;
using AdaPanel.Infrastructure.Support;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace AdaPanel.Infrastructure.Tests;

/// <summary>H1-11: durdurma/askı IIS'te kalıcı (serverAutoStart), açılışta yalnız önceden açık olanlar açılır.</summary>
public sealed class H1SiteStopPersistenceTests : IDisposable
{
    private readonly string kok = Path.Combine(Path.GetTempPath(), "adapanel-h1-11-" + Guid.NewGuid().ToString("N"));
    public H1SiteStopPersistenceTests() => Directory.CreateDirectory(kok);
    public void Dispose() { try { Directory.Delete(kok, true); } catch { } }

    // ---- IIS sahtesi: ServerAutoStart yalnız CommitChanges ile kalıcı olur ----
    private sealed class State { public bool PersistedAutoStart = true; public string Running = "Started"; public bool FailCommit; public bool FailStop; }
    private sealed class FakeSite(State state)
    {
        public long Id { get; } = 7;
        public string Name { get; } = "s.test";
        public bool ServerAutoStart { get; set; } = state.PersistedAutoStart;
        public string State => state.Running;
        public void Start() => state.Running = "Started";
        public void Stop() { if (state.FailStop) throw new InvalidOperationException("stop failed"); state.Running = "Stopped"; }
    }
    private sealed class FakeManager(State state) : IDisposable
    {
        public List<FakeSite> Sites { get; } = [new FakeSite(state)];
        public void CommitChanges()
        {
            if (state.FailCommit) throw new IOException("commit failed");
            state.PersistedAutoStart = Sites[0].ServerAutoStart;
        }
        public void Dispose() { }
    }
    private sealed class Gate : IConcurrencyLock
    {
        public Task RunExclusiveAsync(Func<Task> a, CancellationToken t = default) => a();
        public Task<T> RunExclusiveAsync<T>(Func<Task<T>> a, CancellationToken t = default) => a();
        public Task RunExclusiveAsync(string k, Func<Task> a, CancellationToken t = default) => a();
        public Task<T> RunExclusiveAsync<T>(string k, Func<Task<T>> a, CancellationToken t = default) => a();
    }
    private static WebAdministrationSiteService Iis(State s)
        => new(new Gate(), NullLogger<WebAdministrationSiteService>.Instance, () => new FakeManager(s));

    [Fact]
    public async Task Durdur_kalici_olarak_serverAutoStart_i_kapatir_Baslat_acar()
    {
        var s = new State();
        var iis = Iis(s);
        await iis.StopSiteAsync("s.test");
        Assert.Equal("Stopped", s.Running);
        Assert.False(s.PersistedAutoStart);
        await iis.StartSiteAsync("s.test");
        Assert.Equal("Started", s.Running);
        Assert.True(s.PersistedAutoStart);
    }

    [Fact]
    public async Task Kalici_ayar_yazilamazsa_site_durdurulmaz_ve_hata_verilir()
    {
        var s = new State { FailCommit = true };
        await Assert.ThrowsAnyAsync<AppException>(() => Iis(s).StopSiteAsync("s.test"));
        Assert.Equal("Started", s.Running); // sessiz yarım başarı yok
    }

    // ---- askı ----
    private sealed class Sites : IIisSiteService
    {
        public Dictionary<string, (string State, bool Auto)> Map = new(StringComparer.OrdinalIgnoreCase);
        public List<string> Calls = [];
        public HashSet<string> GetFails = new(StringComparer.OrdinalIgnoreCase);
        public HashSet<string> StopFails = new(StringComparer.OrdinalIgnoreCase);
        public Task<SiteDto> GetSiteAsync(string n, CancellationToken c = default)
            => GetFails.Contains(n) ? throw new IOException("unreadable") : Task.FromResult(new SiteDto { Name = n, State = Map[n].State, AutoStart = Map[n].Auto });
        public Task<SiteDto> StopSiteAsync(string n, CancellationToken c = default) { if (StopFails.Contains(n)) throw new IOException("stop"); Calls.Add("stop:" + n); Map[n] = ("Stopped", false); return GetSiteAsync(n); }
        public Task<SiteDto> StartSiteAsync(string n, CancellationToken c = default) { Calls.Add("start:" + n); Map[n] = ("Started", true); return GetSiteAsync(n); }
        public Task<SiteDto> SetSiteAutoStartAsync(string n, bool a, CancellationToken c = default) { Calls.Add($"auto:{n}:{a}"); Map[n] = (Map[n].State, a); return GetSiteAsync(n); }
        public Task<IReadOnlyCollection<SiteDto>> GetSitesAsync(CancellationToken c = default) => Task.FromResult<IReadOnlyCollection<SiteDto>>([]);
        public Task<SiteDto> CreateSiteAsync(CreateSiteRequest r, CancellationToken c = default) => throw new NotSupportedException();
        public Task<SiteDto> UpdatePhysicalPathAsync(string n, string p, CancellationToken c = default) => throw new NotSupportedException();
        public Task DeleteSiteAsync(string n, CancellationToken c = default) => throw new NotSupportedException();
        public Task<SiteDto> AddBindingAsync(string n, SiteBindingRequest r, CancellationToken c = default) => throw new NotSupportedException();
        public Task<SiteDto> RemoveBindingAsync(string n, RemoveSiteBindingRequest r, CancellationToken c = default) => throw new NotSupportedException();
        public Task<IReadOnlyCollection<SiteDto>> ImportExistingSitesAsync(CancellationToken c = default) => throw new NotSupportedException();
    }

    private (SubscriptionResourceSuspender K, CustomerScopeService Scope, Sites S) Kur()
    {
        var siteler = new PlanLimitsW2bTests.DurumluSiteler(Path.Combine(kok, "siteler"));
        var store = new JsonFileStore(Microsoft.Extensions.Options.Options.Create(new PanelRuntimeOptions { DataRoot = kok }));
        var scope = new CustomerScopeService(store, new AskiDenetimKaydiDurustlukTests.PlansizServis(), new AskiDenetimKaydiDurustlukTests.TavansizServis(), siteler);
        var s = new Sites();
        return (new SubscriptionResourceSuspender(scope, s, NullLogger<SubscriptionResourceSuspender>.Instance), scope, s);
    }

    [Fact]
    public async Task Yeniden_baslatmayla_acilan_askidaki_site_tekrar_durdurulur_elle_durdurulan_askida_acilmaz()
    {
        var (k, scope, s) = Kur();
        var user = Guid.NewGuid();
        await scope.SetScopeAsync(user, ["acik.test", "elle.test"], 5, 1024);
        s.Map["acik.test"] = ("Started", true);
        s.Map["elle.test"] = ("Stopped", false);
        await k.CloseAsync(user, ["acik.test", "elle.test"], default);

        // sunucu yeniden başladı: askıdaki site açıldı
        s.Map["acik.test"] = ("Started", true);
        s.Calls.Clear();
        var rapor = await k.RetryAsync(user, true, ["acik.test", "elle.test"], default);
        Assert.NotNull(rapor);
        Assert.Equal("Stopped", s.Map["acik.test"].State);
        Assert.False(s.Map["acik.test"].Auto);
        Assert.DoesNotContain("stop:elle.test", s.Calls);

        // askı kalkınca yalnız önceden açık olan açılır
        await k.RestoreAsync(user, default);
        Assert.Equal("Started", s.Map["acik.test"].State);
        Assert.True(s.Map["acik.test"].Auto);
        Assert.Equal("Stopped", s.Map["elle.test"].State);
        Assert.False(s.Map["elle.test"].Auto);
    }

    [Fact]
    public async Task Eski_surumde_durdurulmus_askidaki_site_kalici_kapatilir_askisiz_siteye_dokunulmaz()
    {
        var (k, scope, s) = Kur();
        var user = Guid.NewGuid();
        await scope.SetScopeAsync(user, ["eski.test"], 5, 1024);
        s.Map["eski.test"] = ("Stopped", true); // eski sürüm: durdurulmuş ama otomatik başlatma açık
        s.Map["baska.test"] = ("Stopped", true); // askıda olmayan abonelik
        await k.CloseAsync(user, ["eski.test"], default);
        Assert.False(s.Map["eski.test"].Auto);
        Assert.True(s.Map["baska.test"].Auto);
        Assert.DoesNotContain(s.Calls, c => c.Contains("baska"));
    }

    [Fact]
    public async Task Askidaki_siteye_dokunulamazsa_bekleyen_adim_olur()
    {
        var (k, scope, s) = Kur();
        var user = Guid.NewGuid();
        await scope.SetScopeAsync(user, ["x.test"], 5, 1024);
        s.Map["x.test"] = ("Started", true);
        await k.CloseAsync(user, ["x.test"], default);
        s.Map["x.test"] = ("Started", true);
        s.Map.Remove("x.test"); // okunamıyor -> hata
        var rapor = await k.RetryAsync(user, true, ["x.test"], default);
        Assert.NotNull(rapor);
        Assert.True(rapor!.HasPending);
        Assert.Contains("x.test", rapor.SitesFailed);
    }

    [Fact]
    public async Task Durum_okunamayan_ve_durdurulamayan_site_askidan_cikinca_yine_baslatilir()
    {
        var (k, scope, s) = Kur();
        var user = Guid.NewGuid();
        await scope.SetScopeAsync(user, ["x.test"], 5, 1024);
        s.Map["x.test"] = ("Started", true);
        s.GetFails.Add("x.test");
        s.StopFails.Add("x.test");
        await k.CloseAsync(user, ["x.test"], default);
        s.GetFails.Clear(); s.StopFails.Clear();
        s.Map["x.test"] = ("Stopped", false); // arada durmuş olabilir
        await k.RestoreAsync(user, default);
        Assert.Contains("start:x.test", s.Calls);
        Assert.Equal("Started", s.Map["x.test"].State);
    }

    [Fact]
    public async Task Askidayken_acilan_site_durdurulur_ve_askiyi_kaldirinca_acilir()
    {
        var (k, scope, s) = Kur();
        var user = Guid.NewGuid();
        await scope.SetScopeAsync(user, ["a.test", "new.test"], 5, 1024);
        s.Map["a.test"] = ("Started", true);
        await k.CloseAsync(user, ["a.test"], default);
        s.Map["new.test"] = ("Started", true); // askıdayken atanan site
        await k.RetryAsync(user, true, ["a.test", "new.test"], default);
        Assert.Equal("Stopped", s.Map["new.test"].State);
        await k.RestoreAsync(user, default);
        Assert.Equal("Started", s.Map["new.test"].State);
    }

    [Fact]
    public async Task Stop_dusunce_onceki_serverAutoStart_geri_yazilir()
    {
        var s = new State { FailStop = true };
        await Assert.ThrowsAnyAsync<Exception>(() => Iis(s).StopSiteAsync("s.test"));
        Assert.True(s.PersistedAutoStart);
        Assert.Equal("Started", s.Running);
    }

    [Fact]
    public async Task Askidayken_baska_musteriye_gecen_site_eski_sahibin_aski_kalkinca_baslatilmaz()
    {
        var (k, scope, s) = Kur();
        var eski = Guid.NewGuid();
        var yeni = Guid.NewGuid();
        await scope.SetScopeAsync(eski, ["a.test", "devir.test"], 5, 1024);
        s.Map["a.test"] = ("Started", true);
        s.Map["devir.test"] = ("Started", true);
        await k.CloseAsync(eski, ["a.test", "devir.test"], default);
        await scope.SetScopeAsync(eski, ["a.test"], 5, 1024); // site eski sahibin kapsamından çıktı
        await scope.SetScopeAsync(yeni, ["devir.test"], 5, 1024);
        s.Calls.Clear();
        await k.RestoreAsync(eski, default);
        Assert.Contains("start:a.test", s.Calls);
        Assert.DoesNotContain("start:devir.test", s.Calls);
    }

    [Fact]
    public async Task Site_hem_bayinin_hem_musterinin_kapsamindaysa_musterinin_aski_kalkinca_baslatilir()
    {
        var (k, scope, s) = Kur();
        var bayi = Guid.NewGuid();
        var musteri = Guid.NewGuid();
        await scope.SetScopeAsync(bayi, ["ortak.test"], 5, 1024); // İLK kayıt bayide
        await scope.SetScopeAsync(musteri, ["ortak.test"], 5, 1024);
        s.Map["ortak.test"] = ("Started", true);
        await k.CloseAsync(musteri, ["ortak.test"], default);
        Assert.Equal("Stopped", s.Map["ortak.test"].State);
        await k.RestoreAsync(musteri, default);
        Assert.Equal("Started", s.Map["ortak.test"].State);
    }

    public class Okunamayan : DispatchProxy
    {
        public ICustomerScopeService Inner { get; set; } = null!;
        protected override object? Invoke(MethodInfo? method, object?[]? args)
        {
            if (method!.Name is nameof(ICustomerScopeService.GetAssignedSitesAsync) or nameof(ICustomerScopeService.GetSiteOwnerUserIdAsync))
            {
                throw new IOException("kapsam okunamadi");
            }

            return method.Invoke(Inner, args);
        }
    }

    [Fact]
    public async Task Sahip_okunamazsa_site_yine_baslatilir_odeyen_musteri_kapali_kalmaz()
    {
        var (_, scope, s) = Kur();
        var proxy = DispatchProxy.Create<ICustomerScopeService, Okunamayan>();
        ((Okunamayan)(object)proxy).Inner = scope;
        var k = new SubscriptionResourceSuspender(proxy, s, NullLogger<SubscriptionResourceSuspender>.Instance);
        var user = Guid.NewGuid();
        await scope.SetScopeAsync(user, ["x.test"], 5, 1024);
        s.Map["x.test"] = ("Started", true);
        await scope.SetSuspensionStateAsync(user, new SubscriptionSuspensionState { OpenBefore = { "site:x.test" } }, default);
        s.Map["x.test"] = ("Stopped", false);
        await k.RestoreAsync(user, default);
        Assert.Equal("Started", s.Map["x.test"].State);
    }
}
