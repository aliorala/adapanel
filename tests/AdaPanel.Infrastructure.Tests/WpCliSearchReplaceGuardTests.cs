using AdaPanel.Api.Controllers;
using AdaPanel.Core.Common;
using Xunit;

namespace AdaPanel.Infrastructure.Tests;

/// <summary>Genel WP-CLI ucu yedeksiz <c>search-replace</c> çalıştırmaz; <c>--dry-run</c> serbesttir.</summary>
public sealed class WpCliSearchReplaceGuardTests
{
    [Theory]
    [InlineData("search-replace a b")]
    [InlineData("wp search-replace a b --all-tables")]
    [InlineData("  SEARCH-REPLACE   a b")]
    [InlineData("search-replace a b --no-dry-run")]
    [InlineData("search-replace a b --dry-run --no-dry-run")]
    [InlineData("search-replace a b --dry-run --dry-run")]
    [InlineData("search-replace a b --dry-run=false")]
    public void Real_search_replace_is_refused_with_a_pointer_to_the_toolkit(string command)
    {
        var error = Assert.Throws<AppException>(() => SiteHostingSettingsController.EnsureSearchReplaceIsDryRun(command));
        Assert.Equal("wpcli.search_replace_use_toolkit", error.MessageKey);
    }

    [Theory]
    [InlineData("search-replace a b --dry-run")]
    [InlineData("core version")]
    [InlineData("plugin list")]
    [InlineData("")]
    public void Dry_runs_and_other_commands_pass(string command) =>
        SiteHostingSettingsController.EnsureSearchReplaceIsDryRun(command);
}
