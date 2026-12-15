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

    private static AdaPanel.Core.Dtos.Firewall.FirewallBlockCleanupReport Rapor(bool olculdu, string[] kalan)
        => new(olculdu, [], kalan);

    [Fact]
    public void Bayrak_yalniz_silinemeyen_kurallarin_adiyla_ve_en_cok_3_acilis_kalir()
    {
        Assert.Null(IpBlockRecovery.NextFlag(AdaPanel.Core.Dtos.Firewall.FirewallBlockCleanupReport.Bos, 0));
        // Olculemedi (liste okunamadi): adi bilinmeyen kurali sonsuza dek aramayiz.
        Assert.Null(IpBlockRecovery.NextFlag(AdaPanel.Core.Dtos.Firewall.FirewallBlockCleanupReport.Olculemedi, 0));

        var ilk = IpBlockRecovery.NextFlag(Rapor(true, ["AdaPanel IpBlock 1"]), 0);
        Assert.Equal(1, ilk!.Attempt);
        Assert.Equal(["AdaPanel IpBlock 1"], ilk.Rules);
        var ikinci = IpBlockRecovery.NextFlag(Rapor(true, ["AdaPanel IpBlock 1"]), ilk.Attempt);
        Assert.Equal(2, ikinci!.Attempt);
        Assert.Null(IpBlockRecovery.NextFlag(Rapor(true, ["AdaPanel IpBlock 1"]), ikinci.Attempt));   // 3. acilista birakilir
    }

    [Fact]
    public void Yeniden_deneme_bayragi_yazilir_okunur_ve_olagan_bayrak_yeniden_deneme_sayilmaz()
    {
        var yol = Path.Combine(kok, "recover-access.flag");
        File.WriteAllText(yol, IpBlockRecovery.SerializeRetryFlag(new IpBlockRecovery.RetryFlag(2, ["AdaPanel IpBlock 7", "baska ad"])));
        var okunan = IpBlockRecovery.TryReadRetryFlag(yol);
        Assert.Equal(2, okunan!.Attempt);
        Assert.Equal(["AdaPanel IpBlock 7"], okunan.Rules);   // panelin olmayan ad elenir
        File.WriteAllText(yol, "");
        Assert.Null(IpBlockRecovery.TryReadRetryFlag(yol));
        Assert.Null(IpBlockRecovery.TryReadRetryFlag(Path.Combine(kok, "yok.flag")));
    }

    [Fact]
    public async Task Yeniden_denemede_kurtarmadan_sonra_eklenen_yeni_engele_dokunulmaz()
    {
        var yol = Dosya("[{\"ruleName\":\"AdaPanel IpBlock eski\"},{\"ruleName\":\"AdaPanel IpBlock yeni\"}]");
        var yazici = new SahteYazici();

        var rapor = await IpBlockRecovery.ClearAsync(yol, yazici, NullLogger.Instance, onlyRules: ["AdaPanel IpBlock eski"]);

        Assert.Equal(["AdaPanel IpBlock eski"], yazici.Denenen);
        Assert.Contains("AdaPanel IpBlock yeni", File.ReadAllText(yol));
        Assert.Equal(["AdaPanel IpBlock eski"], rapor.Removed);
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
