using AdaPanel.Infrastructure.Statistics;
using Xunit;

namespace AdaPanel.Infrastructure.Tests;

public sealed class StatisticsScanLimitTests
{
    [Theory]
    [InlineData(2, false)]
    [InlineData(3, false)]
    [InlineData(4, true)]
    public async Task Reports_partial_only_when_records_are_left_unread(int records, bool partial)
    {
        var directory = Directory.CreateTempSubdirectory("adapanel-stats-limit-");
        try
        {
            await WriteLog(directory.FullName, "new.log", records);
            var result = await WebStatisticsService.ReadLogsAsync("example.test", 7, directory.FullName, 3);
            Assert.Equal(Math.Min(3, records), result.TotalRequests);
            Assert.Equal(partial, result.ScanLimitReached);
            Assert.Equal(Math.Min(3, records) * 10, result.TotalBytes);
        }
        finally { directory.Delete(true); }
    }

    [Theory]
    [InlineData(0, false)]
    [InlineData(1, true)]
    public async Task Shared_budget_detects_unread_records_in_another_file(int olderRecords, bool partial)
    {
        var directory = Directory.CreateTempSubdirectory("adapanel-stats-limit-");
        try
        {
            var older = await WriteLog(directory.FullName, "old.log", olderRecords);
            File.SetLastWriteTimeUtc(older, DateTime.UtcNow.AddHours(-1));
            await WriteLog(directory.FullName, "new.log", 3);
            var result = await WebStatisticsService.ReadLogsAsync("example.test", 7, directory.FullName, 3);
            Assert.Equal(3, result.TotalRequests);
            Assert.Equal(partial, result.ScanLimitReached);
        }
        finally { directory.Delete(true); }
    }

    [Fact]
    public async Task One_corrupt_archive_does_not_discard_the_readable_days_and_is_reported()
    {
        var directory = Directory.CreateTempSubdirectory("adapanel-stats-corrupt-");
        try
        {
            await WriteLog(directory.FullName, "good.log", 3);
            // gzip başlığı geçerli, gövde çöp: açılırken/okunurken InvalidDataException.
            await File.WriteAllBytesAsync(Path.Combine(directory.FullName, "bad.log.gz"),
                [0x1F, 0x8B, 0x08, 0x00, 0, 0, 0, 0, 0, 0xFF, 0xDE, 0xAD, 0xBE, 0xEF, 0xDE, 0xAD, 0xBE, 0xEF]);
            var result = await WebStatisticsService.ReadLogsAsync("example.test", 7, directory.FullName, 100);
            Assert.Equal(3, result.TotalRequests);
            Assert.Equal(1, result.UnreadableFiles);
        }
        finally { directory.Delete(true); }
    }

    [Fact]
    public async Task Requests_from_the_proxy_address_do_not_count_as_one_visitor()
    {
        var directory = Directory.CreateTempSubdirectory("adapanel-stats-proxy-");
        try
        {
            await WriteLog(directory.FullName, "proxy.log", 10, "127.0.0.1");
            var behind = await WebStatisticsService.ReadLogsAsync("example.test", 7, directory.FullName, 100);
            Assert.True(behind.VisitorsBehindProxy);
            Assert.Equal(0, behind.UniqueVisitors);
            Assert.Equal(10, behind.TotalRequests);

            // Az sayıda yerel istek: sayı doğrudan gelenleri kapsar ve alt sınır diye işaretlenir.
            await WriteLog(directory.FullName, "proxy.log", 1, "127.0.0.1");
            await WriteLog(directory.FullName, "direct.log", 4, "203.0.113.9");
            var mixed = await WebStatisticsService.ReadLogsAsync("example.test", 7, directory.FullName, 100);
            Assert.False(mixed.VisitorsBehindProxy);
            Assert.Equal(1, mixed.UniqueVisitors);
            Assert.True(mixed.UniqueVisitorsApproximate);

            // Vekil yoksa: bugünkü davranış.
            File.Delete(Path.Combine(directory.FullName, "proxy.log"));
            var plain = await WebStatisticsService.ReadLogsAsync("example.test", 7, directory.FullName, 100);
            Assert.False(plain.VisitorsBehindProxy);
            Assert.False(plain.UniqueVisitorsApproximate);
            Assert.Equal(1, plain.UniqueVisitors);
        }
        finally { directory.Delete(true); }
    }

    [Fact]
    public async Task Many_local_requests_with_some_external_visitors_still_count_the_external_ones_as_a_lower_bound()
    {
        // Nginx olmayan makinede wp-cron kendi kendine istek atar: 288 yerel + 200 gerçek adres.
        var directory = Directory.CreateTempSubdirectory("adapanel-stats-cron-");
        try
        {
            await WriteLog(directory.FullName, "cron.log", 288, "127.0.0.1");
            await WriteLog(directory.FullName, "real.log", 200, "203.0.113.9");
            var result = await WebStatisticsService.ReadLogsAsync("example.test", 7, directory.FullName, 10_000);
            Assert.False(result.VisitorsBehindProxy);
            Assert.Equal(1, result.UniqueVisitors);
            Assert.True(result.UniqueVisitorsApproximate);
        }
        finally { directory.Delete(true); }
    }

    private static async Task<string> WriteLog(string root, string name, int records, string ip = "192.0.2.1")
    {
        var path = Path.Combine(root, name);
        var row = $"{DateTime.UtcNow:yyyy-MM-dd} 12:00:00 {ip} GET / 200 10\n";
        await File.WriteAllTextAsync(path, "#Fields: date time c-ip cs-method cs-uri-stem sc-status sc-bytes\n" + string.Concat(Enumerable.Repeat(row, records)));
        return path;
    }
}
