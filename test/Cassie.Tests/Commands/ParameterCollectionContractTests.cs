using System.Data;
using System.Data.Common;
using Cntryl.Cassie.Commands;
using Cntryl.Cassie.Connection;
using Xunit;

namespace Cntryl.Cassie.Tests.Commands;

public sealed class ParameterCollectionContractTests
{
    [Theory]
    [InlineData(-1)]
    [InlineData(2)]
    public void ShouldReportIndexOutOfRangeGivenIndexOutsideCollectionWhenIndexerIsUsed(int index)
    {
        // Arrange
        CassieParameterCollection parameters = [];
        _ = parameters.Add(new CassieParameter { ParameterName = "first", Value = 1 });
        _ = parameters.Add(new CassieParameter { ParameterName = "second", Value = 2 });
        DbParameterCollection collection = parameters;

        // Act
        void Read()
        {
            _ = collection[index];
        }

        void Write()
        {
            collection[index] = new CassieParameter { ParameterName = "replacement" };
        }

        // Assert
        _ = Assert.Throws<IndexOutOfRangeException>(Read);
        _ = Assert.Throws<IndexOutOfRangeException>(Write);
        Assert.Equal(2, collection.Count);
    }

    [Fact]
    public void ShouldReadAndReplaceGivenIndexInsideCollectionWhenIndexerIsUsed()
    {
        // Arrange
        CassieParameterCollection parameters = [];
        _ = parameters.Add(new CassieParameter { ParameterName = "first", Value = 1 });
        DbParameterCollection collection = parameters;
        CassieParameter replacement = new() { ParameterName = "replacement", Value = 9 };

        // Act
        var original = collection[0];
        collection[0] = replacement;

        // Assert
        Assert.Equal("first", original.ParameterName);
        Assert.Same(replacement, collection[0]);
        Assert.Same(replacement, collection["@replacement"]);
    }

    [Fact]
    public void ShouldReportIndexOutOfRangeGivenUnknownNameWhenParameterIsReadAssignedOrRemoved()
    {
        // Arrange
        CassieParameterCollection parameters = [];
        _ = parameters.Add(new CassieParameter { ParameterName = "first", Value = 1 });
        DbParameterCollection collection = parameters;

        // Act
        void Read()
        {
            _ = collection["missing"];
        }

        void Assign()
        {
            collection["missing"] = new CassieParameter { ParameterName = "missing", Value = 2 };
        }

        void Remove()
        {
            collection.RemoveAt("missing");
        }

        // Assert
        Assert.Contains("missing", Assert.Throws<IndexOutOfRangeException>(Read).Message, StringComparison.Ordinal);
        _ = Assert.Throws<IndexOutOfRangeException>(Assign);
        _ = Assert.Throws<IndexOutOfRangeException>(Remove);
        _ = Assert.Single(collection);
    }

    [Fact]
    public void ShouldReplaceAndRemoveGivenKnownNameWhenParameterIsAssignedOrRemoved()
    {
        // Arrange
        CassieParameterCollection parameters = [];
        _ = parameters.Add(new CassieParameter { ParameterName = "first", Value = 1 });
        _ = parameters.Add(new CassieParameter { ParameterName = "second", Value = 2 });
        DbParameterCollection collection = parameters;
        CassieParameter replacement = new() { ParameterName = "first", Value = 9 };

        // Act
        collection["@FIRST"] = replacement;
        collection.RemoveAt("second");

        // Assert
        Assert.Same(replacement, collection["first"]);
        _ = Assert.Single(collection);
    }

    [Fact]
    public void ShouldAddNamedValueGivenOneCallWhenParameterIsBound()
    {
        // Arrange
        CassieParameterCollection parameters = [];

        // Act
        var added = parameters.AddWithValue("@id", 7);
        _ = parameters.Add(new CassieParameter("name", null));

        // Assert
        Assert.Same(added, ((DbParameterCollection)parameters)["id"]);
        Assert.Equal(7, added.Value);
        Assert.Equal(ParameterDirection.Input, added.Direction);
        Assert.Equal(DbType.Object, added.DbType);
        Assert.Null(((DbParameterCollection)parameters)["name"].Value);
    }

    [Fact]
    public void ShouldRejectNullNameGivenOneCallWhenParameterIsBound()
    {
        // Arrange
        CassieParameterCollection parameters = [];

        // Act
        void AddUnnamed()
        {
            _ = parameters.AddWithValue(null!, 1);
        }

        // Assert
        _ = Assert.Throws<ArgumentNullException>(AddUnnamed);
        Assert.Empty(parameters);
    }

    [Fact]
    public void ShouldAddNamedValueGivenProviderNeutralCommandWhenParameterIsBound()
    {
        // Arrange
        using DbCommand command = new CassieCommand("SELECT @id");

        // Act
        var added = command.Parameters.AddWithValue("id", 7);

        // Assert
        Assert.Same(added, command.Parameters["id"]);
        Assert.Equal(7, added.Value);
    }

    [Fact]
    public void ShouldUseConnectionDefaultsGivenConnectionWhenCommandIsConstructed()
    {
        // Arrange
        using CassieConnection connection = new("Host=localhost;Username=root;Command Timeout=7");

        // Act
        using CassieCommand command = new("SELECT 1", connection);

        // Assert
        Assert.Equal("SELECT 1", command.CommandText);
        Assert.Same(connection, command.Connection);
        Assert.Equal(7, command.CommandTimeout);
        Assert.Null(command.Transaction);
    }

    [Fact]
    public void ShouldSendArrayGivenCollectionWhenParameterIsPrepared()
    {
        // Arrange
        CassieParameterCollection parameters = [];
        var ids = new List<Guid> { Guid.NewGuid(), Guid.NewGuid() };
        _ = parameters.AddWithValue("ids", ids);
        _ = parameters.AddWithValue("names", new HashSet<string> { "a" });
        _ = parameters.AddWithValue("counts", new List<int?> { 1, null });

        // Act
        var prepared = CommandParameterBinder.Prepare("SELECT @ids, @names, @counts", CommandType.Text, parameters);

        // Assert
        Assert.Equal(ids, Assert.IsType<Guid[]>(prepared.Values[0]));
        Assert.Equal(["a"], Assert.IsType<string[]>(prepared.Values[1]));
        Assert.Equal([1, null], Assert.IsType<int?[]>(prepared.Values[2]));
        Assert.Equal([2951, 1009, 1007], prepared.ParameterTypeOids);
    }

    [Fact]
    public void ShouldKeepBoxedValueGivenScalarWhenParameterIsPrepared()
    {
        // Arrange
        CassieParameterCollection parameters = [];
        object number = 42;
        _ = parameters.AddWithValue("number", number);

        // Act
        var prepared = CommandParameterBinder.Prepare("SELECT @number", CommandType.Text, parameters);

        // Assert
        Assert.Same(number, prepared.Values[0]);
    }

    [Theory]
    [InlineData(DbType.Object, DayOfWeek.Friday)]
    [InlineData(DbType.Int16, (short)5)]
    [InlineData(DbType.Int32, 5)]
    [InlineData(DbType.Int64, 5L)]
    public void ShouldSendNumberGivenEnumWhenIntegerTypeIsDeclared(DbType type, object expected)
    {
        // Arrange
        CassieParameterCollection parameters = [];
        parameters.AddWithValue("day", DayOfWeek.Friday).DbType = type;

        // Act
        var prepared = CommandParameterBinder.Prepare("SELECT @day", CommandType.Text, parameters);

        // Assert
        Assert.Equal(expected, prepared.Values[0]);
    }
}
