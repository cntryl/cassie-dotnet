namespace Cntryl.Cassie.Commands;

/// <summary>Traverses SQL once, sharing literal/comment boundaries across marker and function detection.</summary>
internal static class SqlLexicalTraversal
{
    public static IEnumerable<SqlToken> Read(string sql)
    {
        ArgumentNullException.ThrowIfNull(sql);
        var index = 0;

        while (index < sql.Length)
        {
            var current = sql[index];
            var next = index + 1 < sql.Length ? sql[index + 1] : '\0';

            if (char.IsWhiteSpace(current))
            {
                index++;
                continue;
            }


            if (current == '-' && next == '-')
            {
                while (index < sql.Length && sql[index] is not ('\r' or '\n'))
                {
                    index++;
                }

                continue;
            }

            if (current == '/' && next == '*')
            {
                SkipBlockComment(sql, ref index);
                continue;
            }

            var start = index;
            SqlTokenKind kind;

            if (current is '\'' or '"')
            {
                var escapes = current == '\'' && IsEscapeStringPrefix(sql, index);
                SkipQuoted(sql, ref index, current, escapes);
                kind = current == '"' ? SqlTokenKind.QuotedIdentifier : SqlTokenKind.Literal;
            }
            else if (current == '$' && TryReadDollarQuoteDelimiter(sql, index, out var delimiter))
            {
                var end = sql.IndexOf(delimiter, index + delimiter.Length, StringComparison.Ordinal);
                index = end < 0 ? sql.Length : end + delimiter.Length;
                kind = SqlTokenKind.Literal;
            }
            else if (current == '$' && char.IsAsciiDigit(next))
            {
                index += 2;

                while (index < sql.Length && char.IsAsciiDigit(sql[index]))
                {
                    index++;
                }

                kind = SqlTokenKind.PositionalParameter;
            }
            else if (char.IsAsciiDigit(current) || (current == '.' && char.IsAsciiDigit(next)))
            {
                SkipNumericLiteral(sql, ref index);
                kind = SqlTokenKind.Literal;
            }
            else if ((current == '@' || current == '<') && next == '@')
            {
                index += 2;

                while (index < sql.Length && sql[index] == '@')
                {
                    index++;
                }


                kind = SqlTokenKind.Symbol;
            }
            else if (current == '@' && IsIdentifierStart(next))
            {
                index += 2;
                SkipIdentifierTail(sql, ref index);
                kind = SqlTokenKind.Parameter;
            }
            else if (IsIdentifierStart(current))
            {
                index++;
                SkipIdentifierTail(sql, ref index);
                kind = SqlTokenKind.Identifier;
            }
            else
            {
                index++;
                kind = SqlTokenKind.Symbol;
            }


            yield return new SqlToken(kind, start, index - start);
        }
    }

    public static bool ContainsFunctionCall(string sql, string functionName)
    {
        var expectingParenthesis = false;

        foreach (var token in Read(sql))
        {
            var text = sql.AsSpan(token.Start, token.Length);

            if (expectingParenthesis && token.Kind == SqlTokenKind.Symbol && text.SequenceEqual("("))
            {
                return true;
            }


            expectingParenthesis = token.Kind switch
            {
                SqlTokenKind.Identifier => text.Equals(functionName, StringComparison.OrdinalIgnoreCase),
                SqlTokenKind.QuotedIdentifier => text.Length == functionName.Length + 2
                                                 && text[1..^1].Equals(functionName, StringComparison.Ordinal),
                _ => false
            };
        }


        return false;
    }

    private static void SkipBlockComment(string sql, ref int index)
    {
        var depth = 1;
        index += 2;

        while (index < sql.Length && depth > 0)
        {
            var current = sql[index++];
            var next = index < sql.Length ? sql[index] : '\0';

            if (current == '/' && next == '*')
            {
                depth++;
                index++;
            }
            else if (current == '*' && next == '/')
            {
                depth--;
                index++;
            }
        }
    }

    private static void SkipQuoted(string sql, ref int index, char delimiter, bool escapes)
    {
        index++;

        while (index < sql.Length)
        {
            var current = sql[index++];

            if (current == delimiter)
            {
                if (index >= sql.Length || sql[index] != delimiter)
                {
                    return;
                }

                index++;
            }
            else if (current == '\\' && escapes && index < sql.Length)
            {
                index++;
            }
        }
    }

    private static void SkipNumericLiteral(string sql, ref int index)
    {
        // Consume numeric suffixes and base prefixes as part of the same token.
        while (index < sql.Length && (char.IsAsciiLetterOrDigit(sql[index]) || sql[index] is '.' or '_'))
        {
            if (sql[index++] is 'e' or 'E' && index < sql.Length && sql[index] is '+' or '-')
            {
                index++;
            }
        }
    }

    private static void SkipIdentifierTail(string sql, ref int index)
    {
        while (index < sql.Length && (char.IsLetterOrDigit(sql[index]) || sql[index] is '_' or '$'))
        {
            index++;
        }
    }

    private static bool IsIdentifierStart(char value)
    {
        return char.IsLetter(value) || value == '_';
    }

    private static bool IsEscapeStringPrefix(string sql, int quoteIndex)
    {
        return quoteIndex > 0 && sql[quoteIndex - 1] is 'e' or 'E'
                              && (quoteIndex < 2 || !(char.IsLetterOrDigit(sql[quoteIndex - 2]) ||
                                                      sql[quoteIndex - 2] is '_' or '$'));
    }

    private static bool TryReadDollarQuoteDelimiter(string sql, int start, out string delimiter)
    {
        delimiter = string.Empty;
        var index = start + 1;

        if (index < sql.Length && sql[index] == '$')
        {
            delimiter = "$$";
            return true;
        }


        if (index >= sql.Length || !IsIdentifierStart(sql[index]))
        {
            return false;
        }

        while (index < sql.Length && (char.IsLetterOrDigit(sql[index]) || sql[index] == '_'))
        {
            index++;
        }

        if (index >= sql.Length || sql[index] != '$')
        {
            return false;
        }

        delimiter = sql[start..(index + 1)];
        return true;
    }
}
