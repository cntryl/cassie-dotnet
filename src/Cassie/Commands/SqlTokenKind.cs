namespace Cntryl.Cassie.Commands;

internal enum SqlTokenKind
{
    Parameter,
    PositionalParameter,
    Identifier,
    QuotedIdentifier,
    Literal,
    Symbol
}
