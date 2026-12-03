using System.Text;
using Cntryl.Cassie.Commands;

namespace Cntryl.Cassie.Diagnostics;

/// <summary>Renders bounded query text from lexical tokens without access to parameter values.</summary>
internal static class SqlQueryText
{
    private const int MaximumLength = 4096;

    internal static string? Sanitize(string sql)
    {
        // Escape syntax can depend on the server setting. Omit text with ambiguous escaping.
        if (sql.Length > MaximumLength || sql.Contains('\\', StringComparison.Ordinal))
        {
            return null;
        }

        using var tokens = SqlLexicalTraversal.Read(sql).GetEnumerator();

        if (!tokens.MoveNext() || tokens.Current.Kind != SqlTokenKind.Identifier ||
            !IsSupportedOperation(sql.AsSpan(tokens.Current.Start, tokens.Current.Length)))
        {
            return null;
        }

        StringBuilder text = new(sql.Length);
        var hasParameter = false;
        var ended = false;
        do
        {
            if (ended)
            {
                return null;
            }

            var token = tokens.Current;
            var value = sql.AsSpan(token.Start, token.Length);

            if (token.Kind == SqlTokenKind.Symbol && value.SequenceEqual(";"))
            {
                ended = true;
                continue;
            }

            if (!AppendToken(text, token.Kind, value))
            {
                return null;
            }

            hasParameter |= token.Kind == SqlTokenKind.PositionalParameter;
        } while (tokens.MoveNext());

        return hasParameter && text.Length <= MaximumLength ? text.ToString() : null;
    }

    private static bool IsSupportedOperation(ReadOnlySpan<char> text)
    {
        return text.Equals("SELECT", StringComparison.OrdinalIgnoreCase) ||
               text.Equals("INSERT", StringComparison.OrdinalIgnoreCase) ||
               text.Equals("UPDATE", StringComparison.OrdinalIgnoreCase) ||
               text.Equals("DELETE", StringComparison.OrdinalIgnoreCase) ||
               text.Equals("MERGE", StringComparison.OrdinalIgnoreCase) ||
               text.Equals("WITH", StringComparison.OrdinalIgnoreCase);
    }

    private static bool AppendToken(StringBuilder text, SqlTokenKind kind, ReadOnlySpan<char> value)
    {
        if (text.Length != 0)
        {
            _ = text.Append(' ');
        }

        switch (kind)
        {
            case SqlTokenKind.Identifier when IsLiteralWord(value):
            case SqlTokenKind.Literal:
            case SqlTokenKind.PositionalParameter:
                _ = text.Append('?');
                return true;
            case SqlTokenKind.QuotedIdentifier:
                _ = text.Append("\"?\"");
                return true;
            case SqlTokenKind.Identifier:
            case SqlTokenKind.Symbol when IsPunctuation(value):
                _ = text.Append(value);
                return true;
            default:
                return false;
        }
    }

    private static bool IsLiteralWord(ReadOnlySpan<char> value)
    {
        return value.Equals("true", StringComparison.OrdinalIgnoreCase) ||
               value.Equals("false", StringComparison.OrdinalIgnoreCase) ||
               value.Equals("null", StringComparison.OrdinalIgnoreCase) ||
               value.Equals("nan", StringComparison.OrdinalIgnoreCase) ||
               value.Equals("infinity", StringComparison.OrdinalIgnoreCase);
    }

    private static bool IsPunctuation(ReadOnlySpan<char> value)
    {
        return value.Length == 1 && "(),.[]+-*/%<>=!~^|&:#".Contains(value[0], StringComparison.Ordinal);
    }
}
