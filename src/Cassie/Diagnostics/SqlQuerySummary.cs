using Cntryl.Cassie.Commands;

namespace Cntryl.Cassie.Diagnostics;

/// <summary>Derives a bounded SQL operation and an unambiguous relation from lexical tokens.</summary>
internal readonly record struct SqlQuerySummary(string Operation, string? Collection, string? Schema = null)
{
    internal string DisplayName => Collection is null ? Operation : $"{Operation} {Collection}";

    internal static SqlQuerySummary Read(string sql)
    {
        using var tokens = SqlLexicalTraversal.Read(sql).GetEnumerator();
        var operation = tokens.MoveNext() && tokens.Current.Kind == SqlTokenKind.Identifier
            ? Text(sql, tokens.Current).ToString().ToUpperInvariant()
            : string.Empty;
        return operation switch
        {
            "SELECT" => ReadSelect(sql, tokens),
            "INSERT" or "MERGE" => Describe(operation, AfterKeyword(sql, tokens, "INTO")),
            "DELETE" => Describe(operation, AfterKeyword(sql, tokens, "FROM")),
            "UPDATE" => Describe(operation, ReadNextName(sql, tokens)),
            "CREATE" or "ALTER" or "DROP" or "TRUNCATE" => ReadDdl(sql, tokens, operation),
            "COPY" => Describe(operation, ReadNextName(sql, tokens)),
            "BEGIN" or "COMMIT" or "ROLLBACK" => new(operation, null),
            _ => new("QUERY", null)
        };
    }

    private static SqlQuerySummary ReadDdl(string sql, IEnumerator<SqlToken> tokens, string operation)
    {
        if (!tokens.MoveNext() || tokens.Current.Kind != SqlTokenKind.Identifier)
        {
            return new(operation, null);
        }

        var kind = Text(sql, tokens.Current).ToString().ToUpperInvariant();

        if (kind is not ("TABLE" or "VIEW" or "INDEX" or "SCHEMA" or "SEQUENCE" or "GRAPH"))
        {
            return new(operation, null);
        }

        operation += " " + kind;

        if (!tokens.MoveNext())
        {
            return new(operation, null);
        }


        if (IsKeyword(sql, tokens.Current, "IF"))
        {
            if (!tokens.MoveNext() || (IsKeyword(sql, tokens.Current, "NOT") && !tokens.MoveNext()) ||
                !IsKeyword(sql, tokens.Current, "EXISTS") || !tokens.MoveNext())
            {
                return new(operation, null);
            }
        }

        return Describe(operation, ReadName(sql, tokens));
    }

    private static SqlQuerySummary ReadSelect(string sql, IEnumerator<SqlToken> tokens)
    {
        var depth = 0;
        var foundFrom = false;

        while (tokens.MoveNext())
        {
            var text = Text(sql, tokens.Current);

            if (depth == 0 && IsKeyword(sql, tokens.Current, "FROM"))
            {
                foundFrom = tokens.MoveNext();
                break;
            }

            depth = ChangeDepth(depth, text);
        }

        if (foundFrom && IsKeyword(sql, tokens.Current, "GRAPH_TABLE"))
        {
            var graph = tokens.MoveNext() && Text(sql, tokens.Current).SequenceEqual("(")
                ? ReadNextName(sql, tokens)
                : null;
            return graph is not null && IsKeyword(sql, tokens.Current, "MATCH")
                ? Describe("GRAPH_TABLE", graph)
                : new("SELECT", null);
        }

        var relation = foundFrom ? ReadName(sql, tokens) : null;

        if (relation is null || Text(sql, tokens.Current).SequenceEqual("("))
        {
            return new("SELECT", null);
        }

        var fromClause = true;
        do
        {
            var text = Text(sql, tokens.Current);

            if (depth == 0)
            {
                fromClause &= !EndsFromClause(sql, tokens.Current);

                if ((fromClause && (text.SequenceEqual(",") || IsKeyword(sql, tokens.Current, "JOIN"))) ||
                    IsKeyword(sql, tokens.Current, "UNION") || IsKeyword(sql, tokens.Current, "INTERSECT") ||
                    IsKeyword(sql, tokens.Current, "EXCEPT"))
                {
                    return new("SELECT", null);
                }
            }

            depth = ChangeDepth(depth, text);
        } while (tokens.MoveNext());

        return Describe("SELECT", relation);
    }

    private static bool EndsFromClause(string sql, SqlToken token)
    {
        return IsKeyword(sql, token, "WHERE") || IsKeyword(sql, token, "GROUP") ||
               IsKeyword(sql, token, "HAVING") || IsKeyword(sql, token, "ORDER") ||
               IsKeyword(sql, token, "LIMIT") || IsKeyword(sql, token, "OFFSET") ||
               IsKeyword(sql, token, "FETCH");
    }

    private static int ChangeDepth(int depth, ReadOnlySpan<char> text)
    {
        return text switch
        {
            "(" => depth + 1,
            ")" => depth - 1,
            _ => depth
        };
    }

    private static (string Name, string? Schema)? AfterKeyword(string sql, IEnumerator<SqlToken> tokens, string keyword)
    {
        return tokens.MoveNext() && IsKeyword(sql, tokens.Current, keyword) ? ReadNextName(sql, tokens) : null;
    }

    private static (string Name, string? Schema)? ReadNextName(string sql, IEnumerator<SqlToken> tokens)
    {
        return tokens.MoveNext() ? ReadName(sql, tokens) : null;
    }

    private static (string Name, string? Schema)? ReadName(string sql, IEnumerator<SqlToken> tokens)
    {
        var first = Identifier(sql, tokens.Current);

        if (first is null || !tokens.MoveNext() || !Text(sql, tokens.Current).SequenceEqual("."))
        {
            return first is null ? null : (first, null);
        }

        var second = tokens.MoveNext() ? Identifier(sql, tokens.Current) : null;
        _ = tokens.MoveNext();
        return second is null ? null : ($"{first}.{second}", first);
    }

    private static SqlQuerySummary Describe(string operation, (string Name, string? Schema)? relation)
    {
        return new SqlQuerySummary(operation, relation?.Name, relation?.Schema);
    }

    private static string? Identifier(string sql, SqlToken token)
    {
        var text = Text(sql, token);
        return token.Kind switch
        {
            SqlTokenKind.Identifier => text.ToString(),
            SqlTokenKind.QuotedIdentifier when text.Length > 2 && text[^1] == '"' =>
                text[1..^1].ToString().Replace("\"\"", "\"", StringComparison.Ordinal),
            _ => null
        };
    }

    private static ReadOnlySpan<char> Text(string sql, SqlToken token)
    {
        return sql.AsSpan(token.Start, token.Length);
    }

    private static bool IsKeyword(string sql, SqlToken token, string keyword)
    {
        return token.Kind == SqlTokenKind.Identifier && Text(sql, token).Equals(keyword, StringComparison.OrdinalIgnoreCase);
    }
}
