using AdaPanel.Core.Dtos.Firewall;
using AdaPanel.Infrastructure.Firewall;
using Xunit;

namespace AdaPanel.Infrastructure.Tests;

/// <summary>Madde 55: "İzin ver" yalnız panelin yazdığı Block kuralını kaldırır; yabancı kural silinmez, "hâlâ engelli" görünür.</summary>
public sealed class FirewallAllowBlockRuleTests
{
    private static FirewallRuleDto Kural(string ad, string eylem, string port, string protokol = "TCP", string yon = "Inbound") => new()
    {
        DisplayName = ad, Action = eylem, LocalPort = port, Protocol = protokol, Direction = yon, Enabled = true
    };

    [Fact]
    public void Yalniz_ayni_port_ve_protokoldeki_panel_Block_kurali_secilir()
    {
        var kurallar = new[]
        {
            Kural("AdaPanel Block TCP 2222", "Block", "2222"),
            Kural("AdaPanel Block UDP 2222", "Block", "2222", "UDP"),     // farkli protokol
            Kural("AdaPanel Block TCP 3333", "Block", "3333"),            // farkli port
            Kural("AdaPanel Allow TCP 2222", "Allow", "2222"),            // Allow
            Kural("AdaPanel Block TCP 2222 giden", "Block", "2222", "TCP", "Outbound"), // giden
            Kural("Yonetici SSH engeli", "Block", "2222"),                // YABANCI: AdaPanel on eki yok
        };

        var secilen = FirewallService.SelectPanelBlockRules(kurallar, "TCP", 2222);

        Assert.Equal(new[] { "AdaPanel Block TCP 2222" }, secilen);
    }

    [Theory]
    [InlineData(2222, 0, false, 2222, 2222, true)]
    [InlineData(2222, 0, false, 80, 80, false)]
    [InlineData(2222, 0, true, 80, 80, true)]          // her TCP portu engelli
    [InlineData(50000, 51000, false, 50500, 50500, true)] // aralik, Block aralik icine dusuyor
    [InlineData(50000, 51000, false, 52000, 52000, false)]
    public void Engel_kapsami_tek_port_ve_araligi_dogru_olcer(int port, int rangeEnd, bool hepsi, int lo, int hi, bool beklenen)
        => Assert.Equal(beklenen, FirewallService.IsPortBlocked(port, rangeEnd, hepsi, [(lo, hi)]));
}
