using AdaPanel.Core.Dtos.Mail;
using AdaPanel.Infrastructure.Mail;
using Xunit;

namespace AdaPanel.Infrastructure.Tests;

/// <summary>Madde 36: röle açıkken teşhis "SPF sağlam" demez; özel SPF'ye dokunulmaz, önerilen kayıt gösterilir.</summary>
public sealed class MailRelaySpfDiagnosticsTests
{
    private static MailDiagnosticsDto Teshis(string found, string expected = "v=spf1 mx a ip4:203.0.113.5 ~all") => new()
    {
        Domain = "ornek.com",
        Checks = [new MailDiagnosticCheckDto { Key = "spf", Status = "ok", Expected = expected, Found = found }]
    };

    private static MailRelayDto Role(bool acik) => new() { Installed = true, Configured = true, Enabled = acik, Host = "smtp.saglayici.com", Port = 587 };

    [Fact]
    public void Role_kapaliysa_denetim_eklenmez()
        => Assert.Null(MailDiagnosticsRunner.BuildRelaySpfCheck(Role(false), false, Teshis("v=spf1 mx a ip4:203.0.113.5 ~all")));

    [Fact]
    public void Role_acik_ve_spf_yalniz_sunucuyu_sayiyorsa_FAIL_ve_onerilen_kayit_gosterilir()
    {
        var denetim = MailDiagnosticsRunner.BuildRelaySpfCheck(Role(true), false, Teshis("v=spf1 mx a ip4:203.0.113.5 ~all"));
        Assert.NotNull(denetim);
        Assert.Equal("spf_relay", denetim!.Key);
        Assert.Equal("fail", denetim.Status);
        Assert.Equal("v=spf1 mx a ip4:203.0.113.5 include:<role-saglayicisinin-spf-alani> ~all", denetim.Expected);
        Assert.Equal("v=spf1 mx a ip4:203.0.113.5 ~all", denetim.Found);
    }

    [Fact]
    public void Kullanicinin_ozel_SPF_include_tasiyorsa_FAIL_denmez_olculemedi_denir()
    {
        var denetim = MailDiagnosticsRunner.BuildRelaySpfCheck(Role(true), false, Teshis("v=spf1 mx include:_spf.saglayici.com ~all"));
        Assert.Equal("unknown", denetim!.Status);
        Assert.Equal("v=spf1 mx include:_spf.saglayici.com ~all", denetim.Found);   // kayıt olduğu gibi gösterilir, ezilmez
    }

    [Fact]
    public void Role_durumu_okunamadiysa_unknown()
    {
        Assert.Equal("unknown", MailDiagnosticsRunner.BuildRelaySpfCheck(null, true, Teshis(""))!.Status);
        Assert.Equal("unknown", MailDiagnosticsRunner.BuildRelaySpfCheck(
            new MailRelayDto { Installed = true, Configured = false }, false, Teshis(""))!.Status);
    }

    [Fact]
    public void Posta_sunucusu_kurulu_degilse_denetim_yok()
        => Assert.Null(MailDiagnosticsRunner.BuildRelaySpfCheck(new MailRelayDto { Installed = false }, false, Teshis("")));
}
