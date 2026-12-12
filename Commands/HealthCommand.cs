using LocalAdmin.V2.Commands.Meta;
using LocalAdmin.V2.IO;

namespace LocalAdmin.V2.Commands;

internal sealed class HealthCommand : CommandBase
{
    public HealthCommand() : base("Health", "Show this child's startup watchdog status.") { }

    internal override void Execute(string[] arguments) =>
        ConsoleUtil.WriteLine(Core.LocalAdmin.Singleton!.StartupStatus);
}
