using System.Diagnostics.CodeAnalysis;
using System.Text;

namespace Cntryl.Cassie.Commands;

/// <summary>Quotes PostgreSQL identifiers, including schema-qualified relation and procedure names.</summary>
internal static class SqlIdentifier
{
    [SuppressMessage("Globalization", "CA1308",
        Justification = "PostgreSQL folds unquoted identifiers to lowercase before resolution.")]
    public static string QuoteQualified(
        string commandText,
        string errorMessage,
        string parameterName,
        bool foldUnicode = false
    )
    {
        if (string.IsNullOrWhiteSpace(commandText))
        {
            throw new ArgumentException(errorMessage, parameterName);
        }

        List<string> components = [];
        var index = 0;

        while (true)
        {
            SkipWhitespace(commandText, ref index);

            if (index >= commandText.Length || components.Count == 2)
            {
                throw new ArgumentException(errorMessage, parameterName);
            }


            string component;

            if (commandText[index] == '"')
            {
                index++;
                StringBuilder quoted = new();
                var closed = false;

                while (index < commandText.Length)
                {
                    var current = commandText[index++];

                    if (current == '\0')
                    {
                        throw new ArgumentException(errorMessage, parameterName);
                    }


                    if (current != '"')
                    {
                        _ = quoted.Append(current);
                        continue;
                    }

                    if (index < commandText.Length && commandText[index] == '"')
                    {
                        _ = quoted.Append('"');
                        index++;
                        continue;
                    }

                    closed = true;
                    break;
                }


                if (!closed || quoted.Length == 0)
                {
                    throw new ArgumentException(errorMessage, parameterName);
                }

                component = quoted.ToString();
            }
            else
            {
                var start = index;

                if (!IsIdentifierStart(commandText[index]))
                {
                    throw new ArgumentException(errorMessage, parameterName);
                }


                index++;

                while (index < commandText.Length && IsIdentifierPart(commandText[index]))
                {
                    index++;
                }


                component = foldUnicode
                    ? commandText[start..index].ToLowerInvariant()
                    : FoldAscii(commandText, start, index - start);
            }


            components.Add(component);
            SkipWhitespace(commandText, ref index);

            if (index == commandText.Length)
            {
                break;
            }


            if (commandText[index++] != '.')
            {
                throw new ArgumentException(errorMessage, parameterName);
            }
        }


        return string.Join('.', components.Select(Quote));
    }

    public static string Quote(string identifier)
    {
        ArgumentException.ThrowIfNullOrEmpty(identifier);

        return identifier.Contains('\0', StringComparison.Ordinal)
            ? throw new ArgumentException("An identifier cannot contain a NUL character.", nameof(identifier))
            : "\"" + identifier.Replace("\"", "\"\"", StringComparison.Ordinal) + "\"";
    }

    private static string FoldAscii(string text, int start, int length)
    {
        return string.Create(length, (Text: text, Start: start), static (output, input) =>
        {
            for (var index = 0; index < output.Length; index++)
            {
                var character = input.Text[input.Start + index];
                output[index] = char.IsAsciiLetterUpper(character) ? char.ToLowerInvariant(character) : character;
            }
        });
    }

    private static bool IsIdentifierStart(char value)
    {
        return char.IsLetter(value) || value == '_';
    }

    private static bool IsIdentifierPart(char value)
    {
        return char.IsLetterOrDigit(value) || value is '_' or '$';
    }

    private static void SkipWhitespace(string value, ref int index)
    {
        while (index < value.Length && char.IsWhiteSpace(value[index]))
        {
            index++;
        }
    }
}
