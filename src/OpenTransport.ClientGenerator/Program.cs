using System;
using System.Linq;

namespace OpenTransport.ClientGenerator;

internal static class Program
{
    private static int Main(string[] args)
    {
        // The boundary for a defect: an exception nothing expects ends the process with one finding, no stack trace.
        var verbose = args.Contains(GeneratorCli.VERBOSE, StringComparer.Ordinal);
        AppDomain.CurrentDomain.UnhandledException += (_, e) =>
            Environment.Exit(
                GeneratorCli.ReportInternalError(
                    e.ExceptionObject as Exception
                        ?? new InvalidOperationException(e.ExceptionObject?.ToString()),
                    verbose,
                    Console.Error,
                    Environment.CurrentDirectory
                )
            );
        return GeneratorCli.Run(args, Console.Out, Console.Error, Environment.CurrentDirectory);
    }
}
