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
