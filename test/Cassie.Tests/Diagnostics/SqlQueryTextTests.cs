using Cntryl.Cassie.Diagnostics;
using Xunit;

namespace Cntryl.Cassie.Tests.Diagnostics;

public sealed class SqlQueryTextTests
{
    [Theory]
    [InlineData("SELECT 1 FROM orders", null)]
    [InlineData("SELECT $1; SELECT secret FROM orders", null)]
    [InlineData("SELECT $1, E'private\\'value' FROM orders", null)]
    [InlineData("SELECT $1, .742e+62, 0xdead, B'0100', '2026-04-01', TRUE, NULL;",
        "SELECT ? , ? , ? , B ? , ? , ? , ?")]
    [InlineData("SELECT $1 FROM \"private.table\" WHERE comment = 'it''s private'; -- hidden",
        "SELECT ? FROM \"?\" WHERE comment = ?")]
    public void ShouldRedactLiteralsAndOmitAmbiguousTextGivenSqlWhenSanitized(string sql, string? expected)
    {
        // Arrange

        // Act
        var text = SqlQueryText.Sanitize(sql);

        // Assert
        Assert.Equal(expected, text);
    }
}
