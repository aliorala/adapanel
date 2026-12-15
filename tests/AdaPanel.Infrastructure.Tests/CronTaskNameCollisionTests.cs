using AdaPanel.Api.Controllers;
using AdaPanel.Core.Common;
using AdaPanel.Core.Dtos.Scheduler;
using Xunit;

namespace AdaPanel.Infrastructure.Tests;

/// <summary>66: yeni planlı görev, aynı adlı mevcut görevi sessizce ezmemeli.</summary>
public sealed class CronTaskNameCollisionTests
{
    private static readonly ScheduledTaskDto[] Existing = [new() { Name = "Yedek" }, new() { Name = "temizlik" }];

    [Theory]
    [InlineData("Yedek")]
    [InlineData("yedek")]
    [InlineData("TEMIZLIK")]
    public void An_existing_name_is_rejected_regardless_of_letter_case(string name)
    {
        var error = Assert.Throws<AppException>(() => CronController.EnsureNameIsFree(Existing, name));
        Assert.Equal("cron.task_exists", error.MessageKey);
        Assert.Equal(409, error.HttpStatusCode);
    }

    [Fact]
    public void A_new_name_is_accepted()
    {
        CronController.EnsureNameIsFree(Existing, "yeni-gorev");
    }

    [Fact]
    public void An_old_client_that_omits_the_flag_keeps_the_overwrite_behavior()
    {
        Assert.Null(new CreateScheduledTaskRequest().ReplaceExisting);
    }
}
