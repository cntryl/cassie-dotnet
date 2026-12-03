using System.Data;

namespace Cntryl.Cassie.Commands;

internal static class CommandBehaviorChecks
{
    internal static void RequireSupportedKeyInfo(CommandBehavior behavior)
    {
        if ((behavior & CommandBehavior.KeyInfo) != 0)
        {
            throw new NotSupportedException(
                "Cassie does not support CommandBehavior.KeyInfo because result columns do not identify their origin.");
        }
    }
}
