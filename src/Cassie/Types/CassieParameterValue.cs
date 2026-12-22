using System.Globalization;

namespace Cntryl.Cassie.Types;

/// <summary>Converts parameter values that have an obvious wire equivalent before type inference and encoding.</summary>
internal static class CassieParameterValue
{
    private const int Int8Oid = 20;
    private const int Int2Oid = 21;
    private const int Int4Oid = 23;

    /// <summary>Returns null for a database null and an array for a supported collection; other values are unchanged.</summary>
    internal static object? Normalize(object? value)
    {
        // Class checks come first: testing a number or Guid for an interface scans the dozens it implements.
        return value switch
        {
            null or DBNull => null,
            ValueType or string or Array or CassieArray or CassieVector => value,
            IReadOnlyCollection<string?> items => items.ToArray(),
            _ => ToArray<Guid>(value) ?? ToArray<int>(value) ?? ToArray<long>(value) ?? ToArray<short>(value)
                ?? ToArray<decimal>(value) ?? ToArray<double>(value) ?? ToArray<float>(value) ?? ToArray<bool>(value)
                ?? ToArray<DateTimeOffset>(value) ?? ToArray<DateTime>(value) ?? ToArray<DateOnly>(value)
                ?? ToArray<TimeOnly>(value) ?? value
        };
    }

    /// <summary>
    ///     Converts an enum to its number when the parameter declares an integer type. Without a declared type the
    ///     enum keeps binding as its name, which suits a text column.
    /// </summary>
    internal static object? ForType(object? value, int oid)
    {
        return value is not Enum
            ? value
            : oid switch
            {
                Int2Oid => Convert.ToInt16(value, CultureInfo.InvariantCulture),
                Int4Oid => Convert.ToInt32(value, CultureInfo.InvariantCulture),
                Int8Oid => Convert.ToInt64(value, CultureInfo.InvariantCulture),
                _ => value
            };
    }

    // The element types are listed because creating an array from a runtime type needs dynamic code.
    private static Array? ToArray<T>(object value)
        where T : struct
    {
        return value switch
        {
            IReadOnlyCollection<T> items => items.ToArray(),
            IReadOnlyCollection<T?> items => items.ToArray(),
            _ => null
        };
    }
}
