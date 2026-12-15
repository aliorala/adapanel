using System.Net;
using System.Net.Sockets;
using AdaPanel.Infrastructure.Scheduler;
using AdaPanel.Infrastructure.Support;
using Xunit;

namespace AdaPanel.Infrastructure.Tests;

/// <summary>
/// Madde 26: URL gorevi yan etkili olabilecek cagriyi otomatik yinelemez; yalniz baglanti HIC
/// kurulamadiysa (istek karsiya ulasmadiysa) yinelenir.
/// </summary>
public sealed class CronUrlRetryTests
{
    [Theory]
    [InlineData(500)]
    [InlineData(503)]
    [InlineData(408)]
    [InlineData(429)]
    public async Task A_server_error_is_called_exactly_once(int status)
    {
        using var sunucu = SahteHttpSunucu.Baslat(_ => (status, null, "HATA"));
        var cikti = new StringWriter();
        var hata = new StringWriter();

        var kod = await UrlTaskRunner.RunAsync(
            $"http://127.0.0.1:{sunucu.Port}/gonder",
            () => OutboundTargetPolicy.Connecting(allowInternalTargets: true),
            cikti, hata);

        Assert.Equal(UrlTaskRunner.HttpHataKod, kod);
        Assert.Equal(1, sunucu.IstekSayisi);   // eskiden 3
    }

    [Fact]
    public async Task A_connection_that_was_never_established_is_retried()
    {
        var gecici = new TcpListener(IPAddress.Loopback, 0);
        gecici.Start();
        var port = ((IPEndPoint)gecici.LocalEndpoint).Port;
        gecici.Stop();   // port kapali: baglanti reddedilir
        var hata = new StringWriter();

        var kod = await UrlTaskRunner.RunAsync(
            $"http://127.0.0.1:{port}/gonder",
            () => OutboundTargetPolicy.Connecting(allowInternalTargets: true),
            new StringWriter(), hata);

        Assert.Equal(UrlTaskRunner.BaglanamadiKod, kod);
        Assert.Equal(3, hata.ToString().Split('\n', StringSplitOptions.RemoveEmptyEntries).Length);   // 1 + 2 yeniden deneme
    }

    [Theory]
    [InlineData(SocketError.ConnectionRefused, true)]
    [InlineData(SocketError.HostNotFound, true)]
    [InlineData(SocketError.NetworkUnreachable, true)]
    [InlineData(SocketError.ConnectionReset, false)]     // baglanti kurulduktan sonra: istek ulasmis olabilir
    [InlineData(SocketError.ConnectionAborted, false)]
    [InlineData(SocketError.TimedOut, false)]
    public void Only_connect_stage_socket_errors_count_as_never_connected(SocketError hata, bool beklenen)
    {
        var istisna = new HttpRequestException("x", new IOException("y", new SocketException((int)hata)));
        Assert.Equal(beklenen, UrlTaskRunner.BaglantiHicKurulamadi(istisna));
    }

    [Fact]
    public void A_name_that_could_not_be_resolved_counts_as_never_connected_but_a_plain_failure_does_not()
    {
        Assert.True(UrlTaskRunner.BaglantiHicKurulamadi(new HttpRequestException("Ad çözülemedi: x")));
        Assert.False(UrlTaskRunner.BaglantiHicKurulamadi(new HttpRequestException("The response ended prematurely.")));
    }
}
