using System.Buffers.Binary;
using System.Globalization;
using System.Text;
using Cntryl.Cassie.Commands;
using Cntryl.Cassie.Connection;
using Cntryl.Cassie.Types;
using Xunit;

namespace Cntryl.Cassie.Tests.Types;

public sealed class ValueConversionContractTests
{
    [Theory]
    [InlineData("08006", CassieFailureKind.Connection, true)]
    [InlineData("08007", CassieFailureKind.OutcomeUncertain, false)]
    [InlineData("08P01", CassieFailureKind.Protocol, false)]
    [InlineData("40001", CassieFailureKind.TransactionConflict, true)]
    [InlineData("40P01", CassieFailureKind.TransactionConflict, true)]
    [InlineData("40003", CassieFailureKind.OutcomeUncertain, false)]
    [InlineData("53300", CassieFailureKind.Capacity, true)]
    [InlineData("57014", CassieFailureKind.Canceled, false)]
    [InlineData("57P01", CassieFailureKind.Connection, true)]
    [InlineData("57P03", CassieFailureKind.Connection, true)]
    [InlineData("58030", CassieFailureKind.OutcomeUncertain, false)]
    [InlineData("23505", CassieFailureKind.Other, false)]
    [InlineData("42601", CassieFailureKind.Other, false)]
    [InlineData(null, CassieFailureKind.Other, false)]
    public void ShouldClassifyTransienceGivenSqlStateWhenExceptionIsRead(
        string? sqlState,
        CassieFailureKind kind,
        bool transient
    )
    {
        // Arrange
        CassieException exception = new("failure", sqlState);

        // Act
        var actual = exception.Kind;

        // Assert
        Assert.Equal(kind, actual);
        Assert.Equal(transient, exception.IsTransient);
        Assert.Equal(CassieFailureOutcome.Unspecified, exception.Outcome);
    }

    [Fact]
    public void ShouldConvertToCommonTypesGivenNumericWhenConvertChangeTypeRuns()
    {
        // Arrange
        CassieNumeric numeric = new("12.50");

        // Act
        var asDecimal = Convert.ToDecimal(numeric, CultureInfo.InvariantCulture);
        var asDouble = Convert.ToDouble(numeric, CultureInfo.InvariantCulture);
        var changed = Convert.ChangeType(new CassieNumeric("42"), typeof(int), CultureInfo.InvariantCulture);
        var explicitValue = (decimal)numeric;

        // Assert
        Assert.Equal(12.50m, asDecimal);
        Assert.Equal(12.5, asDouble);
        Assert.Equal(42, changed);
        Assert.Equal(12.50m, explicitValue);
    }

    [Fact]
    public async Task ShouldReuseConvertedValueGivenRepeatedGetValueWhenRowIsCurrent()
    {
        // Arrange
        using ScriptedServer server = new(session => session.ServeQueriesAsync(async _ =>
        {
            await session.WriteIntRowDescriptionAsync();
            await session.WriteTextRowAsync("42");
            await session.WriteTextRowAsync("43");
            await session.WriteCommandCompleteAsync("SELECT 2");
        }));
        await using CassieConnection connection = new() { ConnectionString = server.ConnectionString("Pooling=false") };
        await connection.OpenAsync(TestContext.Current.CancellationToken);
        await using CassieCommand command = new() { Connection = connection, CommandText = "SELECT 1" };
        await using var reader = await command.ExecuteReaderAsync(TestContext.Current.CancellationToken);
        _ = await reader.ReadAsync(TestContext.Current.CancellationToken);

        // Act
        var first = reader.GetValue(0);
        var second = reader.GetValue(0);
        _ = await reader.ReadAsync(TestContext.Current.CancellationToken);
        var next = reader.GetValue(0);

        // Assert
        Assert.Same(first, second);
        Assert.Equal(42, first);
        Assert.Equal(43, next);
    }

    [Fact]
    public async Task ShouldWidenIntegersGivenInt4ColumnWhenTypedGettersAreCalled()
    {
        // Arrange
        using ScriptedServer server = new(session => session.ServeQueriesAsync(async _ =>
        {
            await session.WriteIntRowDescriptionAsync();
            await session.WriteTextRowAsync("42");
            await session.WriteCommandCompleteAsync("SELECT 1");
        }));
        await using CassieConnection connection = new() { ConnectionString = server.ConnectionString("Pooling=false") };
        await connection.OpenAsync(TestContext.Current.CancellationToken);
        await using CassieCommand command = new() { Connection = connection, CommandText = "SELECT 1" };
        await using var reader = await command.ExecuteReaderAsync(TestContext.Current.CancellationToken);
        _ = await reader.ReadAsync(TestContext.Current.CancellationToken);

        // Act
        var (asInt, asLong, asDouble, asDecimal) = (reader.GetInt32(0), reader.GetInt64(0), reader.GetDouble(0),
            reader.GetDecimal(0));

        // Assert
        Assert.Equal((42, 42L, 42.0, 42m), (asInt, asLong, asDouble, asDecimal));
    }

    [Fact]
    public async Task ShouldSendPostgresLiteralGivenNonFiniteDoubleArrayWhenTextFormatIsRequested()
    {
        // Arrange
        string? sentText = null;
        using ScriptedServer server = new(async session =>
        {
            while (true)
            {
                var (tag, payload) = await session.ReadFrameAsync();

                if (tag == (byte)'B')
                {
                    sentText = ReadFirstTextParameter(payload);
                }
                else if (tag == (byte)'H')
                {
                    await session.WriteAsync((byte)'1', []);
                    await session.WriteAsync((byte)'2', []);
                    await session.WriteCommandCompleteAsync("SELECT 0");
                }
                else if (tag == (byte)'S')
                {
                    await session.WriteReadyAsync();
                }
                else if (tag == (byte)'X')
                {
                    return;
                }
            }
        });
        await using CassieConnection connection = new() { ConnectionString = server.ConnectionString("Pooling=false") };
        await connection.OpenAsync(TestContext.Current.CancellationToken);
        await using CassieCommand command = new() { Connection = connection, CommandText = "SELECT @values" };
        _ = command.Parameters.Add(new CassieParameter
        {
            ParameterName = "values",
            Value = new[] { double.NaN, 1.5, double.PositiveInfinity },
            ParameterFormat = CassieParameterFormat.Text
        });

        // Act
        _ = await command.ExecuteNonQueryAsync(TestContext.Current.CancellationToken);

        // Assert
        Assert.Equal("{NaN,1.5,Infinity}", sentText);
    }

    private static string ReadFirstTextParameter(byte[] bind)
    {
        var offset = 2;
        var formatCount = BinaryPrimitives.ReadInt16BigEndian(bind.AsSpan(offset));
        offset += 2 + (formatCount * 2);
        offset += 2;
        var length = BinaryPrimitives.ReadInt32BigEndian(bind.AsSpan(offset));
        return Encoding.UTF8.GetString(bind, offset + 4, length);
    }
}
