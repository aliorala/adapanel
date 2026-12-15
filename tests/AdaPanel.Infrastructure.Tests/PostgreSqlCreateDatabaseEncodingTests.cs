using AdaPanel.Infrastructure.Database;
using Xunit;

namespace AdaPanel.Infrastructure.Tests;

/// <summary>48: yeni PostgreSQL veritabanları UTF8 açılır; WIN1254 şablonda template0 kullanılır. (Gerçek PostgreSQL ile ÇALIŞTIRILMADI.)</summary>
public sealed class PostgreSqlCreateDatabaseEncodingTests
{
    [Theory]
    [InlineData("WIN1254", "CREATE DATABASE \"site_db\" ENCODING 'UTF8' TEMPLATE template0;")]
    [InlineData("LATIN5", "CREATE DATABASE \"site_db\" ENCODING 'UTF8' TEMPLATE template0;")]
    [InlineData("UTF8", "CREATE DATABASE \"site_db\" ENCODING 'UTF8';")]
    [InlineData("utf8", "CREATE DATABASE \"site_db\" ENCODING 'UTF8';")]
    [InlineData(null, "CREATE DATABASE \"site_db\" ENCODING 'UTF8';")]
    public void Template_is_replaced_only_when_template1_is_not_already_utf8(string? templateEncoding, string expected)
    {
        Assert.Equal(expected, PostgreSqlDatabaseProvider.BuildCreateDatabaseSql("site_db", templateEncoding));
    }

    [Fact]
    public void Database_name_is_quoted_as_an_identifier()
    {
        Assert.Contains("\"a\"\"b\"", PostgreSqlDatabaseProvider.BuildCreateDatabaseSql("a\"b", "UTF8"));
    }
}
