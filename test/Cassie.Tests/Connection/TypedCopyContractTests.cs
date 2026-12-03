using System.Buffers.Binary;
using Cntryl.Cassie.Commands;
using Cntryl.Cassie.Connection;
using Xunit;

namespace Cntryl.Cassie.Tests.Connection;

public sealed class TypedCopyContractTests
{
    [Fact]
    public void ShouldFoldOnlyAsciiGivenUnquotedCopyDestinationWhenQuotedForCassie()
    {
        // Arrange
        const string table = "Public.Évents";

        // Act
        var quoted = SqlIdentifier.QuoteQualified(table, "Invalid table name.", nameof(table));

        // Assert
        Assert.Equal("\"public\".\"Évents\"", quoted);
    }

    [Fact]
    public async Task ShouldPullOnlyDemandedRowsGivenSmallReadsWhenEncodingBinaryCopy()
    {
        // Arrange
        var cancellationToken = TestContext.Current.CancellationToken;
        var pulled = 0;
        var rows = Enumerable.Range(1, 3).Select(id =>
        {
            pulled++;
            return id;
        });
        await using CassieBinaryCopyStream<int> stream = new(rows.ToAsyncEnumerable(), [23],
            static (row, fields) => fields.Write(row));
        var header = new byte[19];
        var rowBytes = new byte[10];

        // Act
        var headerLength = await stream.ReadAsync(header, cancellationToken);
        var rowsAfterHeader = pulled;
        var firstRowLength = await stream.ReadAsync(rowBytes, cancellationToken);

        // Assert
        Assert.Equal(header.Length, headerLength);
        Assert.Equal(0, rowsAfterHeader);
        Assert.Equal(1, pulled);
        Assert.Equal(rowBytes.Length, firstRowLength);
        Assert.Equal(1, BinaryPrimitives.ReadInt16BigEndian(rowBytes));
        Assert.Equal(4, BinaryPrimitives.ReadInt32BigEndian(rowBytes.AsSpan(2)));
        Assert.Equal(1, BinaryPrimitives.ReadInt32BigEndian(rowBytes.AsSpan(6)));
    }

    [Theory]
    [InlineData(0)]
    [InlineData(2)]
    public void ShouldRejectWrongFieldCountGivenBinaryCopyRowWhenCallbackReturnsOrOverruns(int fields)
    {
        // Arrange
        CassieBinaryCopyRow row = new([23]);

        // Act
        var exception = Assert.Throws<ArgumentException>(() => row.Encode(fields, static (count, writer) =>
        {
            for (var index = 0; index < count; index++)
            {
                writer.Write(index);
            }
        }));

        // Assert
        Assert.Contains("fields", exception.Message, StringComparison.Ordinal);
        _ = Assert.Throws<InvalidOperationException>(() => row.Write(1));
    }
}
