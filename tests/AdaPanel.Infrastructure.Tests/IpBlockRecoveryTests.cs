using System.Text.Json.Nodes;
using AdaPanel.Infrastructure.Firewall;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace AdaPanel.Infrastructure.Tests;

/// <summary>Madde 56: erişim kurtarma bayrağı PANELİN IP engellerini kaldırır; yabancı kurala dokunmaz, kalan kayıtta kalır.</summary>
public sealed class IpBlockRecoveryTests : IDisposable
{
    private readonly string kok = Path.Combine(Path.GetTempPath(), "ipblock-rec-" + Guid.NewGuid().ToString("N"));

    public IpBlockRecoveryTests() => Directory.CreateDirectory(kok);

    public void Dispose()
    {
        try { Directory.Delete(kok, true); } catch (IOException) { }
    }

    private string Dosya(string json)
    {
        var yol = Path.Combine(kok, "ip-blocklist.json");
        File.WriteAllText(yol, json);
        return yol;
    }

    [Fact]
    public async Task Panelin_kurallari_kaldirilir_yabanci_ad_ve_kaldirilamayan_kayitta_kalir()
    {
        var yol = Dosya("""
            [
              {"id":"a","ruleName":"AdaPanel IpBlock a","target":"203.0.113.0/24"},
              {"id":"b","ruleName":"AdaPanel IpBlock b","target":"198.51.100.7/32"},
              {"id":"c","ruleName":"Baska Yonetici Kurali","target":"192.0.2.1/32"}
            ]
            """);
        var yazici = new SahteYazici { Basarisiz = { "AdaPanel IpBlock b" } };

        var rapor = await IpBlockRecovery.ClearAsync(yol, yazici, NullLogger.Instance);

        Assert.True(rapor.Measured);
        Assert.Equal(new[] { "AdaPanel IpBlock a" }, rapor.Removed);
        Assert.Equal(new[] { "AdaPanel IpBlock b" }, rapor.Remaining);
        // Yabanci ad icin firewall'a HIC dokunulmadi.
        Assert.DoesNotContain("Baska Yonetici Kurali", yazici.Denenen);
        var kalan = (JsonArray)JsonNode.Parse(File.ReadAllText(yol))!;
        Assert.Equal(new[] { "AdaPanel IpBlock b", "Baska Yonetici Kurali" }, kalan.Select(n => (string)n!["ruleName"]!));
    }

    [Fact]
    public async Task Dosya_yoksa_Bos_bozuksa_Olculemedi_ve_dosya_degismez()
    {
        Assert.Equal(AdaPanel.Core.Dtos.Firewall.FirewallBlockCleanupReport.Bos,
            await IpBlockRecovery.ClearAsync(Path.Combine(kok, "yok.json"), new SahteYazici(), NullLogger.Instance));

        var yol = Dosya("{bozuk");
        var rapor = await IpBlockRecovery.ClearAsync(yol, new SahteYazici(), NullLogger.Instance);

        Assert.False(rapor.Measured);
        Assert.Equal("{bozuk", File.ReadAllText(yol));
    }

    [Fact]
    public void Bayrak_yalniz_IP_engellerinin_hepsi_kalktiysa_silinir()
    {
        var F = typeof(AdaPanel.Core.Dtos.Firewall.FirewallBlockCleanupReport);
        Assert.True(IpBlockRecovery.ShouldDeleteFlag(AdaPanel.Core.Dtos.Firewall.FirewallBlockCleanupReport.Bos));
        Assert.True(IpBlockRecovery.ShouldDeleteFlag(new AdaPanel.Core.Dtos.Firewall.FirewallBlockCleanupReport(true, ["a"], [])));
        // Silinemeyen kural kaldi: bayrak KALIR, sonraki acilista yeniden denenir.
        Assert.False(IpBlockRecovery.ShouldDeleteFlag(new AdaPanel.Core.Dtos.Firewall.FirewallBlockCleanupReport(true, ["a"], ["b"])));
        // Olculemedi: "temiz" denemez.
        Assert.False(IpBlockRecovery.ShouldDeleteFlag(AdaPanel.Core.Dtos.Firewall.FirewallBlockCleanupReport.Olculemedi));
        Assert.NotNull(F);
    }

    [Fact]
    public void Yalniz_IP_engelleri_isareti_okunur_ve_bos_ya_da_eksik_bayrak_isaret_sayilmaz()
    {
        var yol = Path.Combine(kok, "recover-access.flag");
        File.WriteAllText(yol, IpBlockRecovery.IpBlocksOnlyMarker);
        Assert.True(IpBlockRecovery.IsIpBlocksOnlyFlag(yol));
        File.WriteAllText(yol, "");
        Assert.False(IpBlockRecovery.IsIpBlocksOnlyFlag(yol));
        Assert.False(IpBlockRecovery.IsIpBlocksOnlyFlag(Path.Combine(kok, "yok.flag")));
    }

    [Fact]
    public void Alt_kullanici_parola_sayaci_kayit_BASARIYLA_bittikten_sonra_temizlenir()
    {
        var kaynak = File.ReadAllText(ScriptTestHost.ScriptPath("src", "AdaPanel.Infrastructure", "Services", "UserManagementService.cs"));
        var govdeBasi = kaynak.IndexOf("\"users.sub_updated\"", StringComparison.Ordinal);
        var commit = kaynak.IndexOf("CommitAsync", govdeBasi, StringComparison.Ordinal);
        var reset = kaynak.IndexOf("AccountAttemptThrottle.Reset", govdeBasi, StringComparison.Ordinal);
        Assert.True(govdeBasi > 0 && commit > 0 && reset > commit, "Sayac, kayit tamamlanmadan temizlenmemeli.");
    }

    private sealed class SahteYazici : IIpBlockRuleWriter
    {
        public HashSet<string> Basarisiz { get; } = new(StringComparer.Ordinal);
        public List<string> Denenen { get; } = [];

        public Task<(bool Applied, string Error)> ApplyAsync(string ruleName, string network, CancellationToken cancellationToken)
            => throw new NotSupportedException();

        public Task<(bool Removed, string Error)> RemoveAsync(string ruleName, CancellationToken cancellationToken)
        {
            Denenen.Add(ruleName);
            return Task.FromResult(Basarisiz.Contains(ruleName) ? (false, "rule still present") : (true, string.Empty));
        }
    }
}
