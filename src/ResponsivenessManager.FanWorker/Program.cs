using System.Globalization;
using ResponsivenessManager.Core.Hardware;

try
{
    if (args.Length is < 2 or > 3 || (args.Length == 3 && args[2] != "--lighting-only"))
        throw new ArgumentException("Expected parent process ID, start time and optional --lighting-only.");
    FanControlWorker.Run(int.Parse(args[0], CultureInfo.InvariantCulture), long.Parse(args[1], CultureInfo.InvariantCulture),
        coolingEnabled: args.Length == 2);
    return 0;
}
catch (Exception exception)
{
    Console.Error.WriteLine(exception.Message);
    return 1;
}
