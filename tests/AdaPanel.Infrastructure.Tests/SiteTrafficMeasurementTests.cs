using AdaPanel.Core.Dtos.Statistics;
using AdaPanel.Infrastructure.Iis;
using AdaPanel.Infrastructure.Statistics;
using Xunit;

namespace AdaPanel.Infrastructure.Tests;

/// <summary>
/// Madde 15: trafik toplamı satır sınırı olmadan akışla okunur; okunamayan dosya ya da sc-bytes alanı olmayan
/// günlük "ölçülemedi"dir (sıfır değil); yeni sitede sc-bytes açılır.
/// </summary>
public sealed class SiteTrafficMeasurementTests : IDisposable
{
    private readonly string dir = Path.Combine(Path.GetTempPath(), "adapanel-traffic-" + Guid.NewGuid().ToString("N"));

    public SiteTrafficMeasurementTests() => Directory.CreateDirectory(dir);

    public void Dispose() => Directory.Delete(dir, recursive: true);

    private static string Today => DateTime.UtcNow.ToString("yyyy-MM-dd");

    private string Write(string name, params string[] lines)
    {
        var path = Path.Combine(dir, name);
        File.WriteAllLines(path, lines);
        return path;
    }

    private static string[] WithBytes(int rows, int bytesPerRow, string date)
    {
        var lines = new List<string> { "#Fields: date time c-ip cs-uri-stem sc-status sc-bytes" };
        for (var i = 0; i < rows; i++) lines.Add($"{date} 10:00:00 1.2.3.{i % 200} /sayfa 200 {bytesPerRow}");
        return [.. lines];
    }

    [Fact]
    public async Task TrafficSum_IsNotCutAtTheStatisticsLineLimit()
    {
        Write("u_ex1.log", WithBytes(50, 100, Today));

        // Ayrıntılı istatistik sınırda kesilir ve bunu söyler...
        var istatistik = await WebStatisticsService.ReadLogsAsync("site", 31, dir, maxRecords: 10);
        Assert.True(istatistik.ScanLimitReached);
        Assert.Equal(1000, istatistik.TotalBytes);

        // ...kota toplamı ise sınırsız okunur ve tam çıkar.
        var trafik = await WebStatisticsService.ReadTrafficAsync("site", 31, dir);
        Assert.True(trafik.Measured);
        Assert.Equal(5000, trafik.Bytes);
    }

    [Fact]
    public async Task LogWithoutScBytes_IsUnmeasured_NotZeroMeasured()
    {
        Write("u_ex1.log",
            "#Fields: date time c-ip cs-uri-stem sc-status",
            $"{Today} 10:00:00 1.2.3.4 /a 200");

        var trafik = await WebStatisticsService.ReadTrafficAsync("site", 31, dir);

        Assert.False(trafik.Measured);
        Assert.Equal(0, trafik.Bytes);
        Assert.Contains(SiteTrafficDto.ReasonCodes.BytesFieldMissing, trafik.Reasons);
    }

    [Fact]
    public async Task DataBeforeAnyHeader_IsUnmeasured()
    {
        Write("u_ex1.log", $"{Today} 10:00:00 1.2.3.4 /a 200 500");

        var trafik = await WebStatisticsService.ReadTrafficAsync("site", 31, dir);

        Assert.False(trafik.Measured);
        Assert.Contains(SiteTrafficDto.ReasonCodes.HeaderMissing, trafik.Reasons);
    }

    [Fact]
    public async Task UnreadableFile_MakesTheResultAnUnmeasuredLowerBound()
    {
        Write("u_ex1.log", WithBytes(3, 100, Today));
        var kilitli = Write("u_ex2.log", WithBytes(3, 100, Today));
        using var kilit = new FileStream(kilitli, FileMode.Open, FileAccess.ReadWrite, FileShare.None);

        var trafik = await WebStatisticsService.ReadTrafficAsync("site", 31, dir);

        Assert.False(trafik.Measured);
        Assert.Equal(300, trafik.Bytes); // okunabilen kısım = alt sınır
        Assert.Contains(SiteTrafficDto.ReasonCodes.FileUnreadable, trafik.Reasons);
    }

    [Fact]
    public async Task RowsBeforeTheCutoffAreNotCounted()
    {
        Write("u_ex1.log", WithBytes(2, 100, Today).Concat(["2001-01-01 10:00:00 1.2.3.4 /eski 200 999999"]).ToArray());

        var trafik = await WebStatisticsService.ReadTrafficAsync("site", 31, dir);

        Assert.True(trafik.Measured);
        Assert.Equal(200, trafik.Bytes);
    }

    [Theory]
    [InlineData("Ok", true)]
    [InlineData("BytesFieldMissing", true)]
    [InlineData("LoggingUnavailable", false)]
    [InlineData("Unknown", false)]
    public async Task MissingLogDirectory_DependsOnTheSitesLoggingSetting(string state, bool measuredZero)
    {
        var trafik = await WebStatisticsService.ReadTrafficAsync(
            "site", 31, Path.Combine(dir, "yok"), CancellationToken.None, _ => Task.FromResult(state));

        Assert.Equal(measuredZero, trafik.Measured);
        Assert.Equal(0, trafik.Bytes);
        if (!measuredZero) Assert.Contains(SiteTrafficDto.ReasonCodes.LoggingUnavailable, trafik.Reasons);
    }

    [Fact]
    public async Task MissingLogDirectory_WithUnreadableSetting_IsUnmeasured()
    {
        var trafik = await WebStatisticsService.ReadTrafficAsync(
            "site", 31, Path.Combine(dir, "yok"), CancellationToken.None, _ => throw new IOException("IIS okunamadı"));
        Assert.False(trafik.Measured);

        // Ayar okuyucusu hiç verilmediyse de "ölçülmüş sıfır" DENMEZ.
        Assert.False((await WebStatisticsService.ReadTrafficAsync("site", 31, Path.Combine(dir, "yok"))).Measured);
    }

    [Theory]
    [InlineData("LoggingUnavailable", false)]
    [InlineData("Ok", true)]
    [InlineData("Unknown", true)]
    public async Task ExistingOldFiles_DoNotMakeATotalMeasured_WhenLoggingWasTurnedOffMidMonth(string state, bool measured)
    {
        Write("u_ex1.log", WithBytes(3, 100, Today));

        var trafik = await WebStatisticsService.ReadTrafficAsync("site", 31, dir, CancellationToken.None, _ => Task.FromResult(state));

        Assert.Equal(300, trafik.Bytes); // eski dosyaların alt sınırı yine de toplanır
        Assert.Equal(measured, trafik.Measured);
        if (!measured) Assert.Contains(SiteTrafficDto.ReasonCodes.LoggingUnavailable, trafik.Reasons);
    }

    [Fact]
    public async Task SameDayCopies_AreCountedOnce_AndOnlyLogExtensionsCount()
    {
        Write("u_ex1.log", WithBytes(3, 100, Today));
        Write("u_ex1.log.gz", "sahte");   // aynı günün sıkıştırılmış kopyası: ikinci kez okunmaz
        Write("u_ex1.log.bak", WithBytes(3, 100, Today));
        Write("u_ex1.log.tmp", WithBytes(3, 100, Today));

        var trafik = await WebStatisticsService.ReadTrafficAsync("site", 31, dir);

        Assert.True(trafik.Measured);
        Assert.Equal(300, trafik.Bytes);
    }

    [Fact]
    public async Task OldRowsWithoutTheField_DoNotMakeTheMeasurementUnmeasured()
    {
        Write("u_ex1.log",
            "#Fields: date time c-ip cs-uri-stem sc-status",
            "2001-01-01 10:00:00 1.2.3.4 /eski 200");

        var trafik = await WebStatisticsService.ReadTrafficAsync("site", 31, dir);

        Assert.True(trafik.Measured);
    }

    [Fact]
    public async Task StatisticsFlagsAMissingBytesField_SoZeroBandwidthIsNotShownAsTraffic()
    {
        Write("u_ex1.log",
            "#Fields: date time c-ip cs-uri-stem sc-status",
            $"{Today} 10:00:00 1.2.3.4 /a 200");

        var istatistik = await WebStatisticsService.ReadLogsAsync("site", 31, dir, maxRecords: 100);

        Assert.True(istatistik.BytesFieldMissing);
    }

    // --- IIS günlük alanı (yansıma ile, sahte nesne) ---

    [Flags]
    public enum SahteBayraklar { Date = 1, Time = 2, BytesSent = 4096, UriStem = 256 }

    public sealed class SahteLogFile
    {
        public bool Enabled { get; set; } = true;
        public string LogFormat { get; set; } = "W3C";
        public SahteBayraklar LogExtFileFlags { get; set; } = SahteBayraklar.Date | SahteBayraklar.Time | SahteBayraklar.UriStem;
    }

    public sealed class SahteSite
    {
        public SahteLogFile LogFile { get; } = new();
    }

    [Fact]
    public void NewSiteLogging_GetsScBytes_WithoutDroppingExistingFields()
    {
        var site = new SahteSite();

        Assert.True(SiteLogFields.EnsureBytesSent(site, "Site"));

        Assert.Equal(SahteBayraklar.Date | SahteBayraklar.Time | SahteBayraklar.UriStem | SahteBayraklar.BytesSent, site.LogFile.LogExtFileFlags);
        Assert.Equal(SiteLogFields.State.Ok, SiteLogFields.Read(site, "Site"));
        Assert.False(SiteLogFields.EnsureBytesSent(site, "Site")); // ikinci çağrı değişiklik yapmaz
    }

    [Theory]
    [InlineData(false, "W3C")]
    [InlineData(true, "Iis")]
    public void DisabledOrNonW3cLogging_IsLeftAlone(bool enabled, string format)
    {
        var site = new SahteSite();
        site.LogFile.Enabled = enabled;
        site.LogFile.LogFormat = format;
        var before = site.LogFile.LogExtFileFlags;

        Assert.False(SiteLogFields.EnsureBytesSent(site, "Site"));

        Assert.Equal(before, site.LogFile.LogExtFileFlags);
        Assert.Equal(SiteLogFields.State.LoggingUnavailable, SiteLogFields.Read(site, "Site"));
    }

    // Sunucu geneli kip system.applicationHost/log bölümündedir (sitenin LogFile'ında DEĞİL).
    public sealed class SahteBolum(object? deger, bool patlat = false)
    {
        public object GetAttributeValue(string ad)
        {
            if (patlat) throw new InvalidOperationException("okunamadı");
            Assert.Equal("centralLogFileMode", ad);
            return deger!;
        }
    }

    public sealed class SahteYapilandirma(SahteBolum bolum)
    {
        public SahteBolum GetSection(string yol)
        {
            Assert.Equal("system.applicationHost/log", yol);
            return bolum;
        }
    }

    public sealed class SahteYonetici(SahteBolum bolum)
    {
        public SahteYapilandirma GetApplicationHostConfiguration() => new(bolum);
    }

    [Theory]
    [InlineData("Site", "Ok")]
    [InlineData("CentralW3C", "LoggingUnavailable")]
    [InlineData("CentralBinary", "LoggingUnavailable")]
    public void CentralMode_IsReadFromTheServerWideSection(string mod, string beklenen)
    {
        var yonetici = new SahteYonetici(new SahteBolum(mod));
        var site = new SahteSite();
        site.LogFile.LogExtFileFlags |= SahteBayraklar.BytesSent;

        Assert.Equal(mod, SiteLogFields.ReadCentralMode(yonetici));
        Assert.Equal(beklenen, SiteLogFields.Read(site, SiteLogFields.ReadCentralMode(yonetici)).ToString());
    }

    [Theory]
    [InlineData(0, "Site")]
    [InlineData(1, "CentralBinary")]
    [InlineData(2, "CentralW3C")]
    [InlineData(0L, "Site")]
    [InlineData(2L, "CentralW3C")]
    [InlineData("0", "Site")]
    [InlineData("2", "CentralW3C")]
    [InlineData("Site", "Site")]
    [InlineData("centralw3c", "CentralW3C")]
    [InlineData(7, null)]
    [InlineData("bilinmeyen", null)]
    [InlineData(null, null)]
    public void CentralMode_AcceptsIisNumbersAndNames(object? deger, string? beklenen)
    {
        // IIS GetAttributeValue numaralandırmayı SAYI döndürür: sıradan (Site) bir sunucu "LoggingUnavailable" olmamalı.
        Assert.Equal(beklenen, SiteLogFields.NormalizeCentralMode(deger));
    }

    [Fact]
    public void RealisticIisNumericValue_DoesNotMakeNormalSitesUnavailable()
    {
        var yonetici = new SahteYonetici(new SahteBolum(0));
        var site = new SahteSite();
        site.LogFile.LogExtFileFlags |= SahteBayraklar.BytesSent;
        Assert.Equal(SiteLogFields.State.Ok, SiteLogFields.Read(site, SiteLogFields.ReadCentralMode(yonetici)));
    }

    // Canlı sunucuda ölçülen biçim: centralLogFileMode Int32 0; LogFormat özelliği numaralandırma adı "W3c"
    // (küçük c), W3C = 2; Enabled true; BytesSent açık.
    public enum CanliLogFormat { Iis = 0, Ncsa = 1, W3c = 2, Binary = 3 }

    public sealed class CanliLogFile
    {
        public bool Enabled { get; set; } = true;
        public CanliLogFormat LogFormat { get; set; } = CanliLogFormat.W3c;
        public SahteBayraklar LogExtFileFlags { get; set; } = SahteBayraklar.Date | SahteBayraklar.Time | SahteBayraklar.BytesSent;
    }

    public sealed class CanliSite
    {
        public CanliLogFile LogFile { get; } = new();
    }

    [Fact]
    public void LiveShapedIis_Int32Zero_W3c_BytesSent_IsOk()
    {
        var yonetici = new SahteYonetici(new SahteBolum(0));       // Int32 0
        Assert.IsType<int>(0);
        Assert.Equal("Site", SiteLogFields.ReadCentralMode(yonetici));
        Assert.Equal(SiteLogFields.State.Ok, SiteLogFields.Read(new CanliSite(), SiteLogFields.ReadCentralMode(yonetici)));
    }

    [Fact]
    public void LiveShapedIis_NonW3cFormat_IsUnavailable()
    {
        var site = new CanliSite();
        site.LogFile.LogFormat = CanliLogFormat.Iis;
        Assert.Equal(SiteLogFields.State.LoggingUnavailable, SiteLogFields.Read(site, "Site"));
    }

    [Fact]
    public void UnreadableCentralMode_IsUnknown_NotOk()
    {
        var yonetici = new SahteYonetici(new SahteBolum(null, patlat: true));
        Assert.Null(SiteLogFields.ReadCentralMode(yonetici));
        Assert.Null(SiteLogFields.ReadCentralMode(new object()));
        Assert.Equal(SiteLogFields.State.Unknown, SiteLogFields.Read(new SahteSite(), SiteLogFields.ReadCentralMode(yonetici)));
    }

    [Fact]
    public void UnexpectedIisObject_IsReportedUnknown_NotOk()
    {
        Assert.Equal(SiteLogFields.State.Unknown, SiteLogFields.Read(new object(), "Site"));
    }
}
