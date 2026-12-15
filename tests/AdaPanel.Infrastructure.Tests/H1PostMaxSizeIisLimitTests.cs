using System.Xml.Linq;
using AdaPanel.Core.Common;
using AdaPanel.Infrastructure.Iis;
using AdaPanel.Infrastructure.Php;
using Xunit;

namespace AdaPanel.Infrastructure.Tests;

/// <summary>H1-14: post_max_size IIS'in uint tavanını (4294967295) aşıp siteyi 500.19 yapamaz.</summary>
public sealed class H1PostMaxSizeIisLimitTests : IDisposable
{
    private readonly string root = Path.Combine(Path.GetTempPath(), "adapanel-h1-14-" + Guid.NewGuid().ToString("N"));
    public H1PostMaxSizeIisLimitTests() => Directory.CreateDirectory(root);
    public void Dispose() { try { Directory.Delete(root, true); } catch { } }

    [Theory]
    [InlineData("4G")]
    [InlineData("4096M")]
    [InlineData("4294967296")]
    [InlineData("5G")]
    [InlineData("99999999999G")]
    [InlineData("9223372036854775807K")]
    public void IIS_tavanini_asan_deger_reddedilir_ve_mesaj_en_buyugunu_soyler(string value)
    {
        var error = Assert.Throws<AppException>(() => PhpService.EnsurePostMaxSizeFitsIis(value));
        Assert.Equal("php.post_max_size_too_large", error.MessageKey);
        Assert.Equal(400, error.HttpStatusCode);
        Assert.Equal("4095M", error.Details);
    }

    [Theory]
    [InlineData("4095M")]
    [InlineData("4294967295")]
    [InlineData("64M")]
    [InlineData("0")]
    [InlineData("-1")]
    [InlineData("")]
    public void Sigan_degerler_kabul_edilir(string value) => PhpService.EnsurePostMaxSizeFitsIis(value);

    [Fact]
    public void Dusuk_seviye_yazici_uint_tavaninin_ustunu_asla_yazmaz()
    {
        WebAppPublisher.SetMaxAllowedContentLength(root, 4_294_967_296L * 4);
        var written = (string?)XDocument.Load(Path.Combine(root, "web.config"))
            .Descendants("requestLimits").Single().Attribute("maxAllowedContentLength");
        Assert.Equal("4294967295", written);
    }
}
