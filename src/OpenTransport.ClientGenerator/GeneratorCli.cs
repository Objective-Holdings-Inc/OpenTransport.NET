// Copyright (c) 2026 Objective Holdings Inc.
// SPDX-License-Identifier: LicenseRef-Objective-Holdings-SAL-1.0
// Source-available, not open source. Use is subject to LICENSE.md in the repository root.
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Text;
using OpenTransport.ClientGenerator.Catalog;
using OpenTransport.ClientGenerator.Config;
using OpenTransport.ClientGenerator.Emit;
using OpenTransport.OpenApi;

namespace OpenTransport.ClientGenerator;

/// <summary>
/// The command line: <c>generate</c> reads the settings and the catalog and writes the contract types, <c>check</c> reads
/// and checks and also fails when the output folder is not what <c>generate</c> would write. A refusal writes no file. Exit
/// codes: 0 ok, 1 the catalog or the output is refused, 2 a usage or config fault, 3 a file could not be read or written.
/// </summary>
internal static class GeneratorCli
{
    /// <summary>Success.</summary>
    public const int OK = 0;

    /// <summary>The catalog is refused, the output cannot be written faithfully, or <c>check</c> found it stale.</summary>
    public const int REFUSED = 1;

    /// <summary>A usage or config fault.</summary>
    public const int USAGE = 2;

    /// <summary>A file could not be read or written.</summary>
    public const int IO = 3;

    /// <summary>The option that writes the stack of an internal error to a log file.</summary>
    public const string VERBOSE = "--verbose";

    private const string IO_CODE = "OTG0003";
    private const string INTERNAL_CODE = "OTG0005";
    private const string LOG_FILE_NAME = "opentransport-gen.log";

    private static readonly string[] _valueOptions =
    [
        "--catalog",
        "--output",
        "--namespace",
        "--layout",
        "--visibility",
        "--services",
        "--types-namespace",
    ];

    private const string HELP = """
        opentransport-gen: C# contract types, session stubs and clients from an OpenTransport catalog

        usage:
          opentransport-gen generate [options]   write the contract types, stubs and clients
          opentransport-gen check [options]      read and check the catalog and the output folder, write nothing
          opentransport-gen extract-catalog --assembly <dll> --output <file>
                                                 write the catalog that the serialization generator put into a built assembly
          opentransport-gen emit-openapi --catalog <file> | --assembly <dll> --output <file>
                                                 write an OpenAPI 3.2 document from a catalog (or from the catalog in a built assembly)
          opentransport-gen @<file>              the arguments of one command, one per line (a build passes paths this way)
          opentransport-gen --help | --version

        options (each one overrides the same key of the config file):
          --config <file>       the JSON config file (default: ./opentransport.generator.json, when it exists)
          --catalog <file>      path of the catalog (a config path is relative to the config file)
          --output <folder>     folder of the generated files
          --namespace <name>    namespace of the generated types
          --layout <name>       file-per-type (default) or per-namespace
          --visibility <name>   public (default) or internal
          --services ignored    generate the types of a catalog that has services (stubs and clients are not)
          --types-namespace <name>
                                the contract types already exist in this C# namespace (a Contracts project): write the stubs,
                                dispatcher, catalog, binding and clients, which refer to them, and no type; the compiler checks
                                the types against the catalog. Not with --services ignored
          --verbose             write the stack of an internal error to opentransport-gen.log

        check exits 1 when the output folder is stale, so it can gate a build.
        exit codes: 0 ok, 1 catalog or output refused, 2 usage or config fault, 3 file error
        """;

    /// <summary>
    /// Runs one command line. This is the one place where an exception a person can cause becomes a finding: a file that
    /// cannot be read or written, text that is not what it must be. An exception nothing expects is a defect; it is not
    /// caught here, <c>Program</c> ends the process with <see cref="ReportInternalError"/> (one finding, no stack trace).
    /// </summary>
    public static int Run(
        string[] args,
        TextWriter output,
        TextWriter error,
        string workingDirectory
    )
    {
        try
        {
            return RunCommand(
                [.. Arguments(args, workingDirectory).Where(a => a != VERBOSE)],
                output,
                error,
                workingDirectory
            );
        }
        catch (BadImageFormatException e)
        {
            return Fail(
                error,
                CatalogExtractor.NOT_AN_ASSEMBLY_CODE,
                $"not-an-assembly: the file is not a readable .NET assembly (it is empty, truncated or another kind of file): {e.Message}",
                REFUSED
            );
        }
        catch (FileNotFoundException e)
        {
            return Fail(
                error,
                IO_CODE,
                $"{Path.GetFileName(e.FileName)}: the file does not exist",
                IO
            );
        }
        catch (IOException e)
        {
            return Fail(error, IO_CODE, e.Message, IO);
        }
        catch (UnauthorizedAccessException e)
        {
            return Fail(error, IO_CODE, e.Message, IO);
        }
    }

    /// <summary>
    /// The arguments of the command line. One argument that starts with <c>@</c> names a response file: one argument per line, so a
    /// build hands over a path as it is (a quote, a space, a <c>$</c> or a backtick in it is not for any shell to read).
    /// </summary>
    private static string[] Arguments(string[] args, string workingDirectory) =>
        args.Length == 1 && args[0].Length > 1 && args[0][0] == '@'
            ?
            [
                .. File.ReadAllLines(Path.GetFullPath(Path.Combine(workingDirectory, args[0][1..])))
                    .Where(line => line.Length > 0),
            ]
            : args;

    /// <summary>
    /// What the process does with an exception nothing here expects (a defect): one finding that names the type and the
    /// message, never a stack trace on the terminal (with <c>--verbose</c> the stack goes to a log file), and a non-zero
    /// exit. <c>Program</c> calls it from the handler of unhandled exceptions, so no <c>catch (Exception)</c> hides a defect.
    /// </summary>
    public static int ReportInternalError(
        Exception e,
        bool verbose,
        TextWriter error,
        string workingDirectory
    )
    {
        var detail = verbose ? Log(e, workingDirectory) : string.Empty;
        return Fail(
            error,
            INTERNAL_CODE,
            $"internal-error: {e.GetType().Name}: {e.Message}{detail}",
            REFUSED
        );
    }

    private static int Fail(TextWriter error, string code, string message, int exit)
    {
        error.WriteLine(FreeText.ForTerminal($"opentransport-gen: error {code}: {message}"));
        return exit;
    }

    /// <summary>Writes the stack of an unexpected exception to the log file; the terminal gets only the file's name.</summary>
    private static string Log(Exception e, string workingDirectory)
    {
        var path = Path.Combine(workingDirectory, LOG_FILE_NAME);
        try
        {
            File.WriteAllText(path, e.ToString());
            return $" (the stack is in {LOG_FILE_NAME})";
        }
        catch (Exception logFault) when (logFault is IOException or UnauthorizedAccessException)
        {
            return $" (the stack could not be written to {LOG_FILE_NAME}: {logFault.Message})";
        }
    }

    private static int RunCommand(
        string[] args,
        TextWriter output,
        TextWriter error,
        string workingDirectory
    )
    {
        if (args.Length == 0 || args[0] is "--help" or "-h" or "help")
        {
            output.WriteLine(HELP);
            return args.Length == 0 ? USAGE : OK;
        }

        if (args[0] == "--version")
        {
            output.WriteLine(
                typeof(GeneratorCli)
                    .Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()
                    ?.InformationalVersion
                    ?? "unknown"
            );
            return OK;
        }

        if (args[0] == "extract-catalog")
        {
            return ExtractCatalog(args, workingDirectory, output, error);
        }

        if (args[0] == "emit-openapi")
        {
            return EmitOpenApi(args, workingDirectory, output, error);
        }

        if (args[0] is not ("generate" or "check"))
        {
            return Fail(
                error,
                ConfigReader.CODE,
                $"unknown command '{args[0]}'; run opentransport-gen --help",
                USAGE
            );
        }

        var findings = new List<Finding>();
        if (!TryOptions(args, workingDirectory, findings, out var configPath, out var options))
        {
            Report(error, "command line", findings);
            return USAGE;
        }

        return Execute(args[0] == "generate", configPath, options, workingDirectory, output, error);
    }

    /// <summary>
    /// <c>extract-catalog</c>: the catalog constant of a built assembly into a file. The assembly is only read (as metadata,
    /// nothing is loaded or run), and a file with the same bytes is left alone.
    /// </summary>
    private static int ExtractCatalog(
        string[] args,
        string workingDirectory,
        TextWriter output,
        TextWriter error
    )
    {
        string? assembly = null;
        string? target = null;
        for (var i = 1; i < args.Length; i += 2)
        {
            if (i + 1 >= args.Length || args[i] is not ("--assembly" or "--output"))
            {
                return Fail(
                    error,
                    ConfigReader.CODE,
                    $"unexpected argument '{args[i]}'; extract-catalog takes --assembly <dll> and --output <file>",
                    USAGE
                );
            }

            if (args[i] == "--assembly")
            {
                assembly = Path.GetFullPath(Path.Combine(workingDirectory, args[i + 1]));
            }
            else
            {
                target = Path.GetFullPath(Path.Combine(workingDirectory, args[i + 1]));
            }
        }

        if (assembly is null || target is null)
        {
            return Fail(
                error,
                ConfigReader.CODE,
                "extract-catalog needs --assembly <dll> and --output <file>",
                USAGE
            );
        }

        if (CatalogExtractor.Refusal(target) is { } unsafeTarget)
        {
            return Fail(
                error,
                OutputFolder.UNSAFE_CODE,
                $"unsafe-output: {Show(target, workingDirectory)} {unsafeTarget}; nothing is written",
                REFUSED
            );
        }

        var catalog = CatalogExtractor.Read(assembly);
        if (catalog is null)
        {
            return Fail(
                error,
                CatalogExtractor.CODE,
                $"no-catalog: {Show(assembly, workingDirectory)} holds no OpenTransportCatalog.Json; set OpenTransportCatalog to true (and the title and version) in the project that references OpenTransport.Serialization.Generator",
                REFUSED
            );
        }

        var written = CatalogExtractor.Write(target, catalog);
        output.WriteLine(
            $"opentransport-gen: {Show(target, workingDirectory)} {(written ? "written" : "unchanged")}"
        );
        return OK;
    }

    /// <summary>
    /// <c>emit-openapi</c>: an OpenAPI 3.2 document from a catalog file or from the catalog constant of a
    /// built assembly. Nothing of the assembly is loaded or run.
    /// </summary>
    private static int EmitOpenApi(
        string[] args,
        string workingDirectory,
        TextWriter output,
        TextWriter error
    )
    {
        string? catalogPath = null;
        string? assembly = null;
        string? target = null;
        string? project = null;
        string? servers = null;
        for (var i = 1; i < args.Length; i += 2)
        {
            if (
                i + 1 >= args.Length
                || args[i]
                    is not ("--catalog" or "--assembly" or "--output" or "--project" or "--servers")
            )
            {
                return Fail(
                    error,
                    ConfigReader.CODE,
                    $"unexpected argument '{args[i]}'; emit-openapi takes --catalog <file> or --assembly <dll>, --output <file>, optional --project <dir> and --servers <urls>",
                    USAGE
                );
            }

            switch (args[i])
            {
                case "--catalog":
                    catalogPath = Path.GetFullPath(Path.Combine(workingDirectory, args[i + 1]));
                    break;
                case "--assembly":
                    assembly = Path.GetFullPath(Path.Combine(workingDirectory, args[i + 1]));
                    break;
                case "--output":
                    target = Path.GetFullPath(Path.Combine(workingDirectory, args[i + 1]));
                    break;
                case "--project":
                    project = Path.GetFullPath(Path.Combine(workingDirectory, args[i + 1]));
                    break;
                default:
                    servers = args[i + 1];
                    break;
            }
        }

        if (
            target is null
            || (catalogPath is null && assembly is null)
            || (catalogPath is not null && assembly is not null)
        )
        {
            return Fail(
                error,
                ConfigReader.CODE,
                "emit-openapi needs --output <file> and exactly one of --catalog <file> or --assembly <dll>",
                USAGE
            );
        }

        if (project is not null)
        {
            var confined = DocumentPath.Refusal(project, target);
            if (confined is not null)
            {
                return Fail(
                    error,
                    OutputFolder.UNSAFE_CODE,
                    $"unsafe-output: {Show(target, workingDirectory)} {confined}; nothing is written",
                    REFUSED
                );
            }
        }
        else if (DocumentPath.UnsafeFile(target) is { } unsafeTarget)
        {
            return Fail(
                error,
                OutputFolder.UNSAFE_CODE,
                $"unsafe-output: {Show(target, workingDirectory)} {unsafeTarget}; nothing is written",
                REFUSED
            );
        }

        byte[] catalog;
        if (catalogPath is not null)
        {
            catalog = File.ReadAllBytes(catalogPath);
        }
        else
        {
            var extracted = CatalogExtractor.Read(assembly!);
            if (extracted is null)
            {
                return Fail(
                    error,
                    CatalogExtractor.CODE,
                    $"no-catalog: {Show(assembly!, workingDirectory)} holds no OpenTransportCatalog.Json; set OpenTransportCatalog to true (and the title and version) in the project that references OpenTransport.Serialization.Generator",
                    REFUSED
                );
            }

            catalog = Encoding.UTF8.GetBytes(extracted);
        }

        // The emitter reads a catalog the generator would accept. The check the generator runs comes first, so a
        // catalog it refuses is refused here with the same findings and the emitter never meets it (#89).
        var read = CatalogReader.Read(catalog);
        if (read.Model is null)
        {
            Report(error, Show(catalogPath ?? assembly!, workingDirectory), read.Findings);
            return REFUSED;
        }

        byte[] bytes;
        try
        {
            var options = new OpenApiEmitOptions
            {
                Servers = string.IsNullOrEmpty(servers)
                    ? []
                    : servers.Split(
                        ';',
                        StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries
                    ),
            };
            bytes = OpenApiEmitter.Emit(catalog, options);
        }
        catch (OpenApiException e)
        {
            return Fail(error, "OTG0014", $"{e.Code}: {e.Message}", REFUSED);
        }

        var written = DocumentPath.Write(target, bytes);
        output.WriteLine(
            $"opentransport-gen: {Show(target, workingDirectory)} {(written ? "written" : "unchanged")}"
        );
        return OK;
    }

    /// <summary>Parses the options after the command: the config file and the values that override it.</summary>
    private static bool TryOptions(
        string[] args,
        string workingDirectory,
        List<Finding> findings,
        out string? configPath,
        out ConfigValues options
    )
    {
        configPath = null;
        options = new ConfigValues();
        for (var i = 1; i < args.Length; i++)
        {
            var option = args[i];
            var known = option == "--config" || _valueOptions.Contains(option);
            if (!known || i + 1 >= args.Length)
            {
                findings.Add(
                    new Finding(
                        ConfigReader.CODE,
                        string.Empty,
                        known
                            ? $"the option '{option}' needs a value"
                            : $"unexpected argument '{option}'; run opentransport-gen --help"
                    )
                );
                return false;
            }

            var value = args[++i];
            if (option == "--config")
            {
                configPath = Path.GetFullPath(Path.Combine(workingDirectory, value));
            }
            else
            {
                options = options.Override(
                    ConfigReader.FromOption(option, value, workingDirectory, findings)
                );
            }
        }

        return findings.Count == 0;
    }

    private static int Execute(
        bool write,
        string? configPath,
        ConfigValues options,
        string workingDirectory,
        TextWriter output,
        TextWriter error
    )
    {
        var explicitConfig = configPath is not null;
        configPath ??= Path.Combine(workingDirectory, ConfigReader.DEFAULT_FILE_NAME);
        var values = new ConfigValues();
        var source = "options";
        if (File.Exists(configPath))
        {
            source = Show(configPath, workingDirectory);
            var (fileValues, configFindings) = ConfigReader.Read(
                File.ReadAllBytes(configPath),
                Path.GetDirectoryName(configPath)!
            );
            if (fileValues is null)
            {
                Report(error, source, configFindings);
                return USAGE;
            }

            values = fileValues;
        }
        else if (explicitConfig || options.CatalogPath is null)
        {
            return Fail(
                error,
                ConfigReader.CODE,
                $"the config file {Show(configPath, workingDirectory)} does not exist",
                USAGE
            );
        }

        var missing = new List<Finding>();
        var config = values.Override(options).Complete(missing, "config file or options");
        if (config is null)
        {
            Report(error, source, missing);
            return USAGE;
        }

        var result = CatalogReader.Read(File.ReadAllBytes(config.CatalogPath), config.Services);
        var catalogName = Show(config.CatalogPath, workingDirectory);
        if (result.Model is null)
        {
            Report(error, catalogName, result.Findings);
            return REFUSED;
        }

        if (config.Services != ServicesMode.Ignored)
        {
            var emitFindings = ServiceEmitter.Findings(result.Model);
            if (emitFindings.Count > 0)
            {
                Report(error, catalogName, emitFindings);
                return REFUSED;
            }
        }

        var nameFindings = DtoEmitter.NameFindings(
            result.Model,
            config.Namespace,
            config.Services,
            config.TypesNamespace
        );
        if (nameFindings.Count > 0)
        {
            Report(error, catalogName, nameFindings);
            return REFUSED;
        }

        var budget = new SizeBudget(OutputFolder.MAX_OUTPUT_CHARACTERS);
        var files = DtoEmitter.Emit(result.Model, config, budget);
        if (budget.IsSpent)
        {
            return Fail(
                error,
                OutputFolder.TOO_LARGE_CODE,
                $"output-too-large: the output (including output folder paths and per-folder cost) would exceed {OutputFolder.MAX_OUTPUT_CHARACTERS} characters; writing stopped there",
                REFUSED
            );
        }

        var (plan, planFindings) = OutputFolder.Plan(config.OutputPath, config.Namespace, files);
        if (plan is null)
        {
            Report(error, Show(config.OutputPath, workingDirectory), planFindings);
            return REFUSED;
        }

        var summary =
            $"{result.Model.Objects.Count} objects, {result.Model.Unions.Count} unions, {result.Model.Enums.Count} enums";
        var notValidated = result.Model.ServicesNotValidated;
        var folder = Show(config.OutputPath, workingDirectory);
        if (!write)
        {
            output.WriteLine(
                notValidated
                    ? $"opentransport-gen: {catalogName}: types accepted; services not validated ({summary})"
                    : $"opentransport-gen: {catalogName} is accepted ({summary})"
            );
            if (plan.IsCurrent)
            {
                output.WriteLine($"opentransport-gen: {folder} is current");
                return OK;
            }

            var names = plan
                .ToWrite.Select(f => f.Name)
                .Concat(plan.ToRemove.Select(n => n + " (to remove)"))
                .ToList();
            return Fail(
                error,
                OutputFolder.STALE_CODE,
                $"output-stale: {folder} is not what generate would write: {string.Join(", ", names.Take(10))}{(names.Count > 10 ? ", ..." : string.Empty)}",
                REFUSED
            );
        }

        if (notValidated)
        {
            output.WriteLine(
                $"opentransport-gen: services not validated (\"services\": \"ignored\"): only the types of {catalogName} were checked and generated"
            );
        }

        OutputFolder.Apply(config.OutputPath, plan);
        var written = plan.ToWrite.Count(f => f.Name != OutputFolder.MANIFEST);
        output.WriteLine(
            $"opentransport-gen: {files.Count} file(s) in {folder}: {written} written, {files.Count - written} unchanged, {plan.ToRemove.Count} removed"
        );
        return OK;
    }

    private static void Report(TextWriter error, string file, IEnumerable<Finding> findings)
    {
        foreach (var finding in findings)
        {
            var place = finding.Path.Length == 0 ? file : file + "#" + finding.Path;
            // The message and the pointer can hold catalog text: nothing raw reaches the terminal.
            error.WriteLine(
                FreeText.ForTerminal($"{place}: error {finding.Code}: {finding.Message}")
            );
        }
    }

    private static string Show(string path, string workingDirectory)
    {
        var relative = Path.GetRelativePath(workingDirectory, path);
        return relative.StartsWith("..", StringComparison.Ordinal) ? path : relative;
    }
}
