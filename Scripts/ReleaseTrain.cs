#!/usr/bin/env dotnet
// Copyright (c) 2026 Objective Holdings Inc.
// SPDX-License-Identifier: LicenseRef-Objective-Holdings-SAL-1.0
// Source-available, not open source. Use is subject to LICENSE.md in the repository root.
#pragma warning disable CA1303 // Operator log of a one-file tool, not a localized library.
// The release train: packs the libraries of five repositories into one folder with one version, checks the folder, and
// pushes it to one NuGet source in dependency order. The workflow .github/workflows/release.yml calls these commands and
// nothing else; every rule lives here so that it runs the same on a developer machine.
//   plan   --net <dir> --event push|workflow_dispatch --ref <ref> [--channel beta|production] [--mode dry-run|publish]
//          [--github-output <file>] [--published-source <flat container url>]
//          Validates the trigger, derives the version from VERSION and the tags, reads build/release-pins.txt. With
//          --published-source (the workflow passes https://api.nuget.org/v3-flatcontainer) the run is refused when any
//          listed package already exists on that source at the version: a number that is spent is never planned again.
//   check  --net <dir> --spec <dir> --quic <dir> --serializers <dir> --endpoints <dir>
//          Every checkout is clean, sits on its pin, and its commit is an ancestor of origin/main.
//   pack   --version <v> --net .. --spec .. --quic .. --serializers .. --endpoints .. --output <dir> [--no-smoke]
//          check, then dotnet pack of every project of build/release-packages.txt in that order, verify, the manifest
//          and the consumer smoke of Scripts/PackAll.cs. Pushes nothing. With OpenTransport.Quic.Native on the list it
//          needs a Mac arm64: the macOS msquic library is built there, must have the hash OpenTransport.Quic pins for
//          that toolchain, must be in that package and must be the built file.
//   verify --version <v> --net <dir> --packages <dir>
//          The folder holds exactly the listed packages at the version, with consistent dependencies.
//   push   --version <v> --net <dir> --packages <dir> [--source <url or folder>] [--dry-run] [--resume]
//          [--published-source <flat container url>]
//          verify, then (without --dry-run) the licence guard on the packages, then dotnet nuget push in list order with NUGET_API_KEY from the environment. --dry-run starts no
//          process and needs no key. --resume adds --skip-duplicate, for a re-run of the failed jobs of the same run. Without
//          --resume, --published-source repeats the plan's check that no listed package exists at the version yet.
//   licence --net .. --spec .. --quic .. --serializers .. --endpoints .. [--packages <dir>]
//          The licence guard of the publish path: LICENSE.md and CLA.md exist in every checkout, and no licence text
//          (LICENSE.md, CLA.md, SPEC-LICENSE.md of a checkout; LICENSE.md, SPEC-LICENSE.md, README.md and the nuspec of a
//          package) still holds a placeholder marker or the words "DRAFT, not yet in force". The workflow runs it before
//          the packages are uploaded, only when the run publishes; a dry run does not run it.
// Exit codes: 0 done, 1 a check failed, 2 usage or an input outside its closed set.
using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading.Tasks;
using System.Xml;
using System.Xml.Linq;

if (args.Length == 0)
{
    Console.Error.WriteLine(
        "usage: dotnet Scripts/ReleaseTrain.cs plan|check|pack|verify|push|licence [options] (see the header)"
    );
    return 2;
}

try
{
    var rest = args[1..];
    return args[0] switch
    {
        "plan" => Train.Plan(
            Options.Parse(
                rest,
                ["net", "event", "ref", "channel", "mode", "github-output", "published-source"],
                []
            )
        ),
        "check" => Train.Check(Options.Parse(rest, Train.RootOptions, [])),
        "pack" => Train.Pack(
            Options.Parse(rest, [.. Train.RootOptions, "version", "output"], ["no-smoke"])
        ),
        "verify" => Train.VerifyCommand(Options.Parse(rest, ["version", "net", "packages"], [])),
        "licence" => Train.LicenceCommand(
            Options.Parse(rest, [.. Train.RootOptions, "packages"], [])
        ),
        "push" => Train.Push(
            Options.Parse(
                rest,
                ["version", "net", "packages", "source", "published-source"],
                ["dry-run", "resume"]
            )
        ),
        _ => throw new Refusal($"unknown command '{args[0]}'", 2),
    };
}
catch (Refusal refusal)
{
    Console.Error.WriteLine(refusal.Message);
    return refusal.ExitCode;
}
// What the file system, a package, a nuspec or a missing program does to a run is a failed check with its message,
// not a stack trace; every other exception is a bug and keeps its trace.
catch (IOException exception)
{
    return Fail(exception);
}
catch (UnauthorizedAccessException exception)
{
    return Fail(exception);
}
catch (InvalidDataException exception)
{
    return Fail(exception);
}
catch (XmlException exception)
{
    return Fail(exception);
}
catch (Win32Exception exception)
{
    return Fail(exception);
}

static int Fail(Exception exception)
{
    Console.Error.WriteLine($"{exception.GetType().Name}: {exception.Message}");
    return 1;
}

internal sealed class Refusal : Exception
{
    public Refusal() { }

    public Refusal(string message)
        : base(message) { }

    public Refusal(string message, Exception innerException)
        : base(message, innerException) { }

    public Refusal(string message, int exitCode)
        : base(message)
    {
        ExitCode = exitCode;
    }

    internal int ExitCode { get; } = 1;
}

internal sealed class Options
{
    private readonly Dictionary<string, string> _values = new(StringComparer.Ordinal);
    private readonly HashSet<string> _flags = new(StringComparer.Ordinal);

    internal static Options Parse(string[] arguments, string[] valueNames, string[] flagNames)
    {
        var options = new Options();
        for (var i = 0; i < arguments.Length; i++)
        {
            var name = arguments[i].StartsWith("--", StringComparison.Ordinal)
                ? arguments[i][2..]
                : "";
            if (flagNames.Contains(name, StringComparer.Ordinal))
            {
                options._flags.Add(name);
            }
            else if (
                valueNames.Contains(name, StringComparer.Ordinal)
                && i + 1 < arguments.Length
                && !arguments[i + 1].StartsWith("--", StringComparison.Ordinal)
            )
            {
                options._values[name] = arguments[++i];
            }
            else
            {
                throw new Refusal($"unknown or incomplete option '{arguments[i]}'", 2);
            }
        }

        return options;
    }

    /// <summary>The value of the option; an option that is absent or empty is a usage error.</summary>
    internal string Require(string name) =>
        _values.TryGetValue(name, out var value) && value.Length > 0
            ? value
            : throw new Refusal($"--{name} is required", 2);

    /// <summary>The value, or the empty string when the option is absent.</summary>
    internal string Optional(string name) => _values.GetValueOrDefault(name, "");

    internal bool Flag(string name) => _flags.Contains(name);
}

internal sealed record Entry(string Id, string Repository, string Project, bool Symbols);

internal static partial class Train
{
    internal const string SPEC = "OpenTransport";
    internal const string QUIC = "OpenTransport.Quic";
    internal const string NET = "OpenTransport.NET";
    internal const string SERIALIZERS = "OpenSerializers";
    internal const string ENDPOINTS = "OpenEndpoints";
    internal const string DEFAULT_SOURCE = "https://api.nuget.org/v3/index.json";
    internal const string MANIFEST = "release-manifest.md";
    private const string NATIVE_PACKAGE = "OpenTransport.Quic.Native";
    private const string MACOS_ENTRY = "runtimes/osx-arm64/native/libmsquic.dylib";

    internal static readonly string[] RootOptions =
    [
        "net",
        "spec",
        "quic",
        "serializers",
        "endpoints",
    ];

    /// <summary>The five repositories in dependency order, with the option that names each checkout.</summary>
    private static readonly (string Name, string Option)[] Repositories =
    [
        (SPEC, "spec"),
        (QUIC, "quic"),
        (NET, "net"),
        (SERIALIZERS, "serializers"),
        (ENDPOINTS, "endpoints"),
    ];

    private static readonly string[] Extensions = ["nupkg", "snupkg"];

    private static readonly (string Name, string File)[] PinFiles =
    [
        (SPEC, "spec-pin.txt"),
        (QUIC, "quic-pin.txt"),
    ];

    /// <summary>
    /// The prefixes reserved on nuget.org, and so the ids a key scoped to them can push. Every package of the list has
    /// an id under one of them (or exactly one without its dot), and a dependency on such an id must be on this release.
    /// </summary>
    private static readonly string[] FamilyPrefixes =
    [
        "OpenTransport.",
        "OpenEndpoints.",
        "OpenSerializers.",
    ];

    // ---- plan -------------------------------------------------------------------------------------------------

    internal static int Plan(Options options)
    {
        var net = Path.GetFullPath(options.Require("net"));
        var (channel, mode) = Trigger(
            options.Require("event"),
            options.Require("ref"),
            options.Optional("channel"),
            options.Optional("mode")
        );
        var baseVersion = ReadVersionFile(net);
        var version =
            channel == "beta" ? NextBeta(net, baseVersion) : ProductionVersion(net, baseVersion);
        var pins = ReadPins(net);
        var source = options.Optional("published-source");
        if (source.Length > 0)
        {
            RequireUnpublished(source, ReadList(net), version);
        }

        var lines = new List<string>
        {
            $"version={version}",
            $"tag=v{version}",
            $"channel={channel}",
            $"mode={mode}",
            $"prerelease={(channel == "beta" ? "true" : "false")}",
            $"spec_sha={pins[SPEC]}",
            $"quic_sha={pins[QUIC]}",
            $"serializers_sha={pins[SERIALIZERS]}",
            $"endpoints_sha={pins[ENDPOINTS]}",
        };
        foreach (var line in lines)
        {
            Console.WriteLine(line);
        }

        var outputFile = options.Optional("github-output");
        if (outputFile.Length > 0)
        {
            File.AppendAllText(outputFile, string.Join('\n', lines) + "\n");
        }

        return 0;
    }

    /// <summary>
    /// The channel and mode of the run. A push is a release cut of the branch it pushed to; a dispatch names both. A
    /// publish runs only from the branch of its channel. Anything outside the closed sets is refused, so no value of a
    /// run input or a ref reaches a command line or a tag name.
    /// </summary>
    private static (string Channel, string Mode) Trigger(
        string eventName,
        string reference,
        string channel,
        string mode
    )
    {
        if (eventName == "push")
        {
            if (channel.Length > 0 || mode.Length > 0)
            {
                throw new Refusal(
                    "a push run takes its channel from the branch and has no inputs",
                    2
                );
            }

            return reference switch
            {
                "refs/heads/beta" => ("beta", "publish"),
                "refs/heads/production" => ("production", "publish"),
                _ => throw new Refusal(
                    $"a push to '{reference}' is not a release cut: only refs/heads/beta and refs/heads/production are",
                    2
                ),
            };
        }

        if (eventName != "workflow_dispatch")
        {
            throw new Refusal($"event '{eventName}' does not start a release", 2);
        }

        if (channel is not ("beta" or "production"))
        {
            throw new Refusal("the channel must be beta or production", 2);
        }

        if (mode is not ("dry-run" or "publish"))
        {
            throw new Refusal("the mode must be dry-run or publish", 2);
        }

        if (mode == "publish" && reference != "refs/heads/" + channel)
        {
            throw new Refusal(
                $"a {channel} publish runs only from refs/heads/{channel}, not from '{reference}'; a dry run runs from any commit in the history of main",
                1
            );
        }

        return (channel, mode);
    }

    private static string ReadVersionFile(string net)
    {
        var text = File.ReadAllText(Path.Combine(net, "VERSION")).TrimEnd('\r', '\n');
        if (!VersionPattern().IsMatch(text))
        {
            throw new Refusal(
                "VERSION must be three numbers without leading zeros, for example 0.1.0",
                1
            );
        }

        return text;
    }

    private static string NextBeta(string net, string baseVersion)
    {
        var tags = GitLines(net, "tag", "--list");
        if (tags.Contains("v" + baseVersion, StringComparer.Ordinal))
        {
            throw new Refusal(
                $"the tag v{baseVersion} exists: that version is released, so VERSION must move before another beta",
                1
            );
        }

        var pattern = new Regex(
            "^v" + Regex.Escape(baseVersion) + "-beta\\.([1-9][0-9]{0,8})$",
            RegexOptions.CultureInvariant
        );
        var highest = 0L;
        foreach (var tag in tags)
        {
            var match = pattern.Match(tag);
            if (match.Success)
            {
                highest = Math.Max(
                    highest,
                    long.Parse(match.Groups[1].Value, CultureInfo.InvariantCulture)
                );
            }
        }

        return $"{baseVersion}-beta.{highest + 1}";
    }

    private static string ProductionVersion(string net, string baseVersion)
    {
        if (GitLines(net, "tag", "--list").Contains("v" + baseVersion, StringComparer.Ordinal))
        {
            throw new Refusal($"the tag v{baseVersion} exists: that version is released", 1);
        }

        var pattern = new Regex(
            "^v" + Regex.Escape(baseVersion) + "-beta\\.[1-9][0-9]{0,8}$",
            RegexOptions.CultureInvariant
        );
        if (!GitLines(net, "tag", "--points-at", "HEAD").Any(tag => pattern.IsMatch(tag)))
        {
            throw new Refusal(
                $"production is promoted from a beta: HEAD carries no v{baseVersion}-beta.N tag",
                1
            );
        }

        return baseVersion;
    }

    /// <summary>
    /// Refuses the version when any listed package exists on the source (the flat container API of nuget.org). A version
    /// that is partly published by an earlier run is spent: a new run on other commits must not resume onto it, which
    /// would leave one version built from two commits. A source that cannot be read refuses the run too.
    /// </summary>
    private static void RequireUnpublished(string source, List<Entry> list, string version)
    {
        using var client = new HttpClient { Timeout = TimeSpan.FromSeconds(30) };
        var exists = new List<string>();
        foreach (var entry in list)
        {
            var url = $"{source.TrimEnd('/')}/{LowerCaseId(entry.Id)}/index.json";
            try
            {
                using var response = client.GetAsync(new Uri(url)).GetAwaiter().GetResult();
                if (response.StatusCode == HttpStatusCode.NotFound)
                {
                    continue;
                }

                response.EnsureSuccessStatusCode();
                using var document = JsonDocument.Parse(
                    response.Content.ReadAsStringAsync().GetAwaiter().GetResult()
                );
                if (
                    document.RootElement.ValueKind != JsonValueKind.Object
                    || !document.RootElement.TryGetProperty("versions", out var versions)
                    || versions.ValueKind != JsonValueKind.Array
                )
                {
                    throw new Refusal(
                        $"{url} did not answer with a list of versions: whether {entry.Id} {version} exists is not known",
                        1
                    );
                }

                if (
                    versions
                        .EnumerateArray()
                        .Any(item =>
                            item.ValueKind == JsonValueKind.String
                            && string.Equals(
                                item.GetString(),
                                version,
                                StringComparison.OrdinalIgnoreCase
                            )
                        )
                )
                {
                    exists.Add(entry.Id);
                }
            }
            catch (JsonException exception)
            {
                throw new Refusal(
                    $"{url} did not answer with JSON ({exception.Message}): whether {entry.Id} {version} exists is not known",
                    1
                );
            }
            catch (HttpRequestException exception)
            {
                throw new Refusal(
                    $"{url} could not be read ({exception.Message}): whether {entry.Id} {version} exists is not known",
                    1
                );
            }
            catch (TaskCanceledException exception)
            {
                throw new Refusal(
                    $"{url} timed out ({exception.Message}): whether {entry.Id} {version} exists is not known",
                    1
                );
            }
        }

        if (exists.Count > 0)
        {
            throw new Refusal(
                $"{version} is spent: {string.Join(", ", exists)} already exist on {source}. A version that is partly or fully published is never planned again; unlist it and cut the next number (docs/release.md, Rollback)",
                1
            );
        }
    }

    /// <summary>
    /// The flat container API names a package by its id in lower case. An id is ASCII (<see cref="PackageIdPattern"/>), so
    /// each letter is lowered on its own; the string is used in a URL only, never compared.
    /// </summary>
    private static string LowerCaseId(string id) => string.Concat(id.Select(char.ToLowerInvariant));

    /// <summary>
    /// build/release-pins.txt: one line per repository, name then commit. This repository's line says <c>self</c>: its
    /// commit is the one that carries the file. The spec and Quic lines must equal build/spec-pin.txt and
    /// build/quic-pin.txt, which the tests of this repository and its build read.
    /// </summary>
    private static Dictionary<string, string> ReadPins(string net)
    {
        var path = Path.Combine(net, "build", "release-pins.txt");
        var pins = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var line in DataLines(path))
        {
            var parts = line.Split(' ', StringSplitOptions.RemoveEmptyEntries);
            var known = Repositories.Any(repository =>
                repository.Name == (parts.Length > 0 ? parts[0] : "")
            );
            if (parts.Length != 2 || !known || !pins.TryAdd(parts[0], parts[1]))
            {
                throw new Refusal(
                    $"build/release-pins.txt: '{line}' is not a line of a repository that is listed once: <repository> <commit>",
                    1
                );
            }

            var valid = parts[0] == NET ? parts[1] == "self" : CommitPattern().IsMatch(parts[1]);
            if (!valid)
            {
                throw new Refusal(
                    $"build/release-pins.txt: the commit of {parts[0]} must be {(parts[0] == NET ? "the word self" : "40 lower-case hex digits")}",
                    1
                );
            }
        }

        var missing = Repositories
            .Select(repository => repository.Name)
            .Where(name => !pins.ContainsKey(name))
            .ToArray();
        if (missing.Length > 0)
        {
            throw new Refusal(
                $"build/release-pins.txt has no line for {string.Join(", ", missing)}",
                1
            );
        }

        foreach (var (name, file) in PinFiles)
        {
            var pinned = File.ReadAllText(Path.Combine(net, "build", file)).Trim();
            if (pinned != pins[name])
            {
                throw new Refusal(
                    $"build/release-pins.txt pins {name} at {pins[name]} but build/{file} pins {pinned}: move both in one change",
                    1
                );
            }
        }

        return pins;
    }

    // ---- check ------------------------------------------------------------------------------------------------

    internal static int Check(Options options)
    {
        var roots = Roots(options);
        CheckRoots(roots, ReadPins(roots[NET]));
        Console.WriteLine(
            "checked: five checkouts are clean, on their pins, and in the history of origin/main"
        );
        return 0;
    }

    private static Dictionary<string, string> Roots(Options options) =>
        Repositories.ToDictionary(
            repository => repository.Name,
            repository => Path.GetFullPath(options.Require(repository.Option)),
            StringComparer.Ordinal
        );

    private static void CheckRoots(
        Dictionary<string, string> roots,
        Dictionary<string, string> pins
    )
    {
        var problems = new List<string>();
        foreach (var (name, _) in Repositories)
        {
            var root = roots[name];
            var head = Git(root, "rev-parse", "HEAD");
            if (head.Exit != 0 || !CommitPattern().IsMatch(head.Output.Trim()))
            {
                problems.Add($"{name}: {root} is not a git checkout with a commit");
                continue;
            }

            var commit = head.Output.Trim();
            if (Git(root, "status", "--porcelain").Output.Length != 0)
            {
                problems.Add($"{name}: the checkout {root} has uncommitted changes");
            }

            if (name != NET && commit != pins[name])
            {
                problems.Add(
                    $"{name}: HEAD {commit} is not the pin {pins[name]} of build/release-pins.txt"
                );
            }

            var ancestor = Git(
                root,
                "merge-base",
                "--is-ancestor",
                commit,
                "refs/remotes/origin/main"
            );
            if (ancestor.Exit == 1)
            {
                problems.Add($"{name}: {commit} is not an ancestor of origin/main");
            }
            else if (ancestor.Exit != 0)
            {
                problems.Add(
                    $"{name}: origin/main could not be read in {root} (fetch the full history): {ancestor.Error.Trim()}"
                );
            }
        }

        if (problems.Count > 0)
        {
            throw new Refusal(string.Join('\n', problems), 1);
        }
    }

    // ---- pack -------------------------------------------------------------------------------------------------

    internal static int Pack(Options options)
    {
        var version = ReleaseVersion(options.Require("version"));
        var roots = Roots(options);
        var net = roots[NET];
        CheckRoots(roots, ReadPins(net));
        var list = ReadList(net);
        var output = Path.GetFullPath(options.Require("output"));
        if (Directory.Exists(output) && Directory.EnumerateFileSystemEntries(output).Any())
        {
            throw new Refusal($"the output folder {output} is not empty", 1);
        }

        if (output.Contains('%', StringComparison.Ordinal))
        {
            // The consumer smoke names this folder in a nuget.config, where NuGet expands %NAME% with no escape.
            throw new Refusal(
                $"the output folder {output} holds '%', which NuGet expands in a nuget.config",
                2
            );
        }

        var environment = new Dictionary<string, string>
        {
            ["OPENTRANSPORT_SPEC"] = roots[SPEC],
            ["OPENTRANSPORT_QUIC"] = roots[QUIC],
            ["OPENTRANSPORT_NET"] = roots[NET],
        };
        RequireEveryPackableProjectListed(roots, list, environment);
        Directory.CreateDirectory(output);
        var native = list.Any(entry => entry.Id == NATIVE_PACKAGE);
        (string Sha256, string Toolchain)? checkedMacOs = null;
        if (native)
        {
            StageNative(roots[QUIC]);
            checkedMacOs = RequirePinnedMacOsLibrary(roots[QUIC]);
        }

        foreach (var entry in list)
        {
            var project = Path.Combine(roots[entry.Repository], entry.Project);
            var code = Run(
                "dotnet",
                [
                    "pack",
                    project,
                    "-c",
                    "Release",
                    "-o",
                    output,
                    $"-p:Version={version}",
                    "-p:ContinuousIntegrationBuild=true",
                    .. entry.Symbols
                        ? (string[])["-p:IncludeSymbols=true", "-p:SymbolPackageFormat=snupkg"]
                        : [],
                    .. entry.Id == NATIVE_PACKAGE ? (string[])["-p:RequireMacOsAsset=true"] : [],
                    "--nologo",
                    "-v",
                    "q",
                ],
                roots[entry.Repository],
                environment
            );
            if (code != 0)
            {
                throw new Refusal(
                    $"dotnet pack failed for {entry.Id} ({entry.Project}, exit {code})",
                    1
                );
            }
        }

        CheckRoots(roots, ReadPins(net));
        var verified = Verify(version, list, output);
        if (checkedMacOs is { } macOs)
        {
            RequirePackedMacOsLibrary(verified[$"{NATIVE_PACKAGE}.{version}.nupkg"], macOs.Sha256);
        }

        WriteManifest(version, roots, verified, checkedMacOs?.Toolchain, output);
        if (!options.Flag("no-smoke"))
        {
            var code = Run(
                "dotnet",
                ["Scripts/PackAll.cs", "--smoke-only", output, version],
                net,
                environment
            );
            if (code != 0)
            {
                throw new Refusal($"the consumer smoke failed (exit {code})", 1);
            }
        }

        Console.WriteLine($"packed {verified.Count} packages {version} into {output}");
        return 0;
    }

    private static string ReleaseVersion(string version) =>
        ReleaseVersionPattern().IsMatch(version)
            ? version
            : throw new Refusal("--version must be X.Y.Z or X.Y.Z-beta.N", 2);

    /// <summary>
    /// Every project under src/ of the five repositories that is not on the list must say IsPackable=false. A project
    /// that became packable without a line in build/release-packages.txt would otherwise never be published.
    /// </summary>
    private static void RequireEveryPackableProjectListed(
        Dictionary<string, string> roots,
        List<Entry> list,
        Dictionary<string, string> environment
    )
    {
        var listed = list.Select(entry =>
                Path.GetFullPath(Path.Combine(roots[entry.Repository], entry.Project))
            )
            .ToHashSet(StringComparer.Ordinal);
        var problems = new List<string>();
        foreach (var (name, _) in Repositories)
        {
            var source = Path.Combine(roots[name], "src");
            if (!Directory.Exists(source))
            {
                continue;
            }

            foreach (
                var project in Directory
                    .EnumerateFiles(source, "*.csproj", SearchOption.AllDirectories)
                    .Order(StringComparer.Ordinal)
            )
            {
                var parts = Path.GetRelativePath(source, project)
                    .Split(Path.DirectorySeparatorChar);
                if (listed.Contains(project) || parts.Any(part => part is "bin" or "obj"))
                {
                    continue;
                }

                var evaluated = Capture(
                    "dotnet",
                    ["msbuild", project, "-nologo", "-getProperty:IsPackable"],
                    roots[name],
                    environment
                );
                var packable = evaluated.Exit == 0 ? evaluated.Output.Trim() : null;
                if (!string.Equals(packable, "false", StringComparison.OrdinalIgnoreCase))
                {
                    problems.Add(
                        $"{name}: {Path.GetRelativePath(roots[name], project)} is packable (IsPackable '{packable}') and is not in build/release-packages.txt"
                    );
                }
            }
        }

        if (problems.Count > 0)
        {
            throw new Refusal(string.Join('\n', problems), 1);
        }
    }

    /// <summary>
    /// OpenTransport.Quic.Native packs what the scripts of the Quic repository stage. FetchNative.cs checks the Windows
    /// libraries against the hashes pinned in that repository, and BuildMsQuic.cs builds the macOS one from the pinned
    /// source, on a Mac arm64 only. Both always run: libraries already in an ignored folder are not trusted.
    /// </summary>
    private static void StageNative(string quic)
    {
        foreach (var script in (string[])["Scripts/FetchNative.cs", "Scripts/BuildMsQuic.cs"])
        {
            if (Run("dotnet", [script], quic, []) != 0)
            {
                throw new Refusal(
                    $"{script} of OpenTransport.Quic failed: {NATIVE_PACKAGE} cannot pack without the staged libraries",
                    1
                );
            }
        }
    }

    /// <summary>
    /// A release publishes a macOS library only when eng/msquic.json of the Quic repository pins its hash for the
    /// toolchain the build recorded. BuildMsQuic.cs itself accepts another toolchain on the source, the flags and its
    /// checks, so a source checkout builds with any; a release with a new toolchain waits until that one is pinned.
    /// </summary>
    private static (string Sha256, string Toolchain) RequirePinnedMacOsLibrary(string quic)
    {
        var folder = Path.Combine(quic, "artifacts", "native", "osx-arm64");
        using var record = JsonDocument.Parse(
            File.ReadAllText(Path.Combine(folder, "libmsquic.build.json"))
        );
        using var native = JsonDocument.Parse(
            File.ReadAllText(Path.Combine(quic, "eng", "msquic.json"))
        );
        var toolchain = record.RootElement.GetProperty("toolchain");
        var built = Convert.ToHexStringLower(
            SHA256.HashData(File.ReadAllBytes(Path.Combine(folder, "libmsquic.dylib")))
        );
        var pinned = native
            .RootElement.GetProperty("macos")
            .GetProperty("reproducible")
            .EnumerateArray()
            .Any(pin =>
                JsonElement.DeepEquals(pin.GetProperty("toolchain"), toolchain)
                && pin.GetProperty("sha256").GetString() == built
            );
        if (!pinned)
        {
            throw new Refusal(
                $"libmsquic.dylib, sha256 {built}, has no hash pinned in eng/msquic.json of OpenTransport.Quic for the toolchain that built it, {toolchain.GetRawText()}: pin that toolchain there first",
                1
            );
        }

        Console.WriteLine(
            $"checked: libmsquic.dylib has the hash pinned for its toolchain, {built}"
        );
        var tools = toolchain
            .EnumerateObject()
            .Select(tool => $"{tool.Name}: {tool.Value.GetString()}");
        return (built, string.Join("; ", tools));
    }

    /// <summary>
    /// The macOS library in the package is the one that passed <see cref="RequirePinnedMacOsLibrary"/>, byte for byte.
    /// The hash of that check is compared, not the staged file, which the build of the pack loop may have changed.
    /// </summary>
    private static void RequirePackedMacOsLibrary(string nupkg, string checkedHash)
    {
        using var zip = ZipFile.OpenRead(nupkg);
        var item =
            zip.GetEntry(MACOS_ENTRY)
            ?? throw new Refusal($"{Path.GetFileName(nupkg)} has no {MACOS_ENTRY}", 1);
        using var content = item.Open();
        var packed = Convert.ToHexStringLower(SHA256.HashData(content));
        if (packed != checkedHash)
        {
            throw new Refusal(
                $"{MACOS_ENTRY} in {Path.GetFileName(nupkg)} has sha256 {packed} and is not the library that passed the pin check, sha256 {checkedHash}",
                1
            );
        }

        Console.WriteLine(
            $"checked: {MACOS_ENTRY} is the library that passed the pin check, sha256 {packed}"
        );
    }

    private static void WriteManifest(
        string version,
        Dictionary<string, string> roots,
        Dictionary<string, string> files,
        string? macOsToolchain,
        string output
    )
    {
        var text = new StringBuilder();
        text.Append("# OpenTransport packages ").Append(version).Append("\n\n");
        text.Append(
            "One release train: every package below was packed from the commits in this table.\n\n"
        );
        text.Append("| Repository | Commit |\n| --- | --- |\n");
        foreach (var (name, _) in Repositories)
        {
            text.Append("| ")
                .Append(name)
                .Append(" | `")
                .Append(Git(roots[name], "rev-parse", "HEAD").Output.Trim())
                .Append("` |\n");
        }

        text.Append("\n| File | SHA-256 |\n| --- | --- |\n");
        foreach (var file in files.Values.Order(StringComparer.Ordinal))
        {
            var hash = Convert.ToHexStringLower(SHA256.HashData(File.ReadAllBytes(file)));
            text.Append("| ")
                .Append(Path.GetFileName(file))
                .Append(" | `")
                .Append(hash)
                .Append("` |\n");
        }

        if (macOsToolchain is not null)
        {
            // The tools whose pin the pack checked: the manifest does not read the build record again.
            text.Append("\n`libmsquic.dylib` was built with: ")
                .Append(macOsToolchain)
                .Append('\n');
        }

        File.WriteAllText(Path.Combine(output, MANIFEST), text.ToString());
    }

    // ---- verify -----------------------------------------------------------------------------------------------

    internal static int VerifyCommand(Options options)
    {
        var version = ReleaseVersion(options.Require("version"));
        var files = Verify(
            version,
            ReadList(Path.GetFullPath(options.Require("net"))),
            Path.GetFullPath(options.Require("packages"))
        );
        Console.WriteLine(
            $"verified: {files.Count(file => file.Key.EndsWith(".nupkg", StringComparison.OrdinalIgnoreCase))} packages {version}"
        );
        return 0;
    }

    // ---- licence ----------------------------------------------------------------------------------------------

    private static readonly string[] LicenceMarkers = ["PLACEHOLDER", "DRAFT, not yet in force"];

    private static readonly string[] CheckoutLicenceFiles =
    [
        "LICENSE.md",
        "CLA.md",
        "SPEC-LICENSE.md",
    ];

    private static readonly string[] RequiredLicenceFiles = ["LICENSE.md", "CLA.md"];

    private static readonly string[] PackageLicenceEntries =
    [
        "LICENSE.md",
        "SPEC-LICENSE.md",
        "README.md",
    ];

    /// <summary>
    /// The licence guard of the publish path: a licence text of a checkout or of a package that still holds a
    /// placeholder marker, or says it is a draft, stops the release. Everything wrong is reported in one message.
    /// </summary>
    internal static int LicenceCommand(Options options)
    {
        var problems = new List<string>();
        foreach (var option in RootOptions)
        {
            var root = Path.GetFullPath(options.Require(option));
            foreach (var name in CheckoutLicenceFiles)
            {
                var path = Path.Combine(root, name);
                if (File.Exists(path))
                {
                    ScanLicenceText(
                        $"{Path.GetFileName(root)}/{name}",
                        File.ReadAllText(path),
                        problems
                    );
                }
                else if (RequiredLicenceFiles.Contains(name, StringComparer.Ordinal))
                {
                    problems.Add($"{Path.GetFileName(root)}/{name} does not exist");
                }
            }
        }

        var packages = options.Optional("packages");
        var checkedPackages = packages.Length > 0 ? ScanPackages(packages, problems) : 0;

        if (problems.Count > 0)
        {
            throw new Refusal(
                "the licence is not final, nothing is published:\n  "
                    + string.Join("\n  ", problems)
            );
        }

        Console.WriteLine(
            $"licence final: {RootOptions.Length} checkouts, {checkedPackages} package(s)"
        );
        return 0;
    }

    /// <summary>Scans the licence texts and the nuspec of every package of the folder; returns how many packages it read.</summary>
    private static int ScanPackages(string packages, List<string> problems)
    {
        var count = 0;
        foreach (
            var package in Directory
                .EnumerateFiles(Path.GetFullPath(packages), "*.nupkg")
                .Order(StringComparer.Ordinal)
        )
        {
            count++;
            using var archive = ZipFile.OpenRead(package);
            foreach (var entry in archive.Entries)
            {
                if (
                    PackageLicenceEntries.Contains(entry.FullName, StringComparer.Ordinal)
                    || entry.FullName.EndsWith(".nuspec", StringComparison.Ordinal)
                )
                {
                    using var reader = new StreamReader(entry.Open(), Encoding.UTF8);
                    ScanLicenceText(
                        $"{Path.GetFileName(package)}!{entry.FullName}",
                        reader.ReadToEnd(),
                        problems
                    );
                }
            }
        }

        return count;
    }

    private static void ScanLicenceText(string where, string text, List<string> problems)
    {
        foreach (var marker in LicenceMarkers)
        {
            if (text.Contains(marker, StringComparison.Ordinal))
            {
                problems.Add($"{where} contains \"{marker}\"");
            }
        }
    }

    /// <summary>
    /// Checks the folder against the list and returns every file that belongs to the release by file name.
    /// Everything wrong is reported in one message.
    /// </summary>
    private static Dictionary<string, string> Verify(
        string version,
        List<Entry> list,
        string packages
    )
    {
        var problems = new List<string>();
        var present = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (
            var directory in Directory.Exists(packages)
                ? Directory.EnumerateDirectories(packages)
                : []
        )
        {
            problems.Add(
                $"{Path.GetFileName(directory)} is a folder in {packages}: a release folder holds files only"
            );
        }

        foreach (var file in Directory.Exists(packages) ? Directory.EnumerateFiles(packages) : [])
        {
            if (!present.TryAdd(Path.GetFileName(file), file))
            {
                problems.Add(
                    $"{Path.GetFileName(file)} and another file of {packages} differ only in case"
                );
            }
        }

        var belonging = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var entry in list)
        {
            foreach (var extension in entry.Symbols ? Extensions : Extensions[..1])
            {
                var name = $"{entry.Id}.{version}.{extension}";
                if (present.TryGetValue(name, out var file))
                {
                    belonging[name] = file;
                }
                else
                {
                    problems.Add($"{entry.Id}: {name} is not in {packages}");
                }
            }
        }

        foreach (var (name, file) in present)
        {
            if (
                !belonging.ContainsKey(name)
                && !string.Equals(name, MANIFEST, StringComparison.OrdinalIgnoreCase)
            )
            {
                problems.Add(
                    $"{Path.GetFileName(file)} is in {packages} and is not a package of build/release-packages.txt at {version}"
                );
            }
        }

        var order = list.Select((entry, index) => (entry.Id, index))
            .ToDictionary(pair => pair.Id, pair => pair.index, StringComparer.OrdinalIgnoreCase);
        foreach (var entry in list)
        {
            if (belonging.TryGetValue($"{entry.Id}.{version}.nupkg", out var nupkg))
            {
                VerifyPackage(entry, version, nupkg, order, problems);
            }
        }

        if (problems.Count > 0)
        {
            throw new Refusal(string.Join('\n', problems), 1);
        }

        return belonging;
    }

    private static bool InFamily(string id) =>
        FamilyPrefixes.Any(prefix =>
            id.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)
            || string.Equals(id, prefix.TrimEnd('.'), StringComparison.OrdinalIgnoreCase)
        );

    private static void VerifyPackage(
        Entry entry,
        string version,
        string nupkg,
        Dictionary<string, int> order,
        List<string> problems
    )
    {
        XDocument nuspec;
        using (var zip = ZipFile.OpenRead(nupkg))
        {
            var item = zip.Entries.FirstOrDefault(candidate =>
                !candidate.FullName.Contains('/', StringComparison.Ordinal)
                && candidate.FullName.EndsWith(".nuspec", StringComparison.OrdinalIgnoreCase)
            );
            if (item is null)
            {
                problems.Add($"{entry.Id}: {Path.GetFileName(nupkg)} has no nuspec");
                return;
            }

            using var stream = item.Open();
            nuspec = XDocument.Load(stream);
        }

        var id = nuspec
            .Descendants()
            .FirstOrDefault(element => element.Name.LocalName == "id")
            ?.Value;
        var declared = nuspec
            .Descendants()
            .FirstOrDefault(element => element.Name.LocalName == "version")
            ?.Value;
        if (!string.Equals(id, entry.Id, StringComparison.OrdinalIgnoreCase))
        {
            problems.Add($"{entry.Id}: {Path.GetFileName(nupkg)} says its id is '{id}'");
        }

        if (declared != version)
        {
            problems.Add(
                $"{entry.Id}: {Path.GetFileName(nupkg)} says its version is '{declared}', not {version}"
            );
        }

        foreach (
            var dependency in nuspec
                .Descendants()
                .Where(element => element.Name.LocalName == "dependency")
        )
        {
            var dependencyId = dependency.Attribute("id")?.Value ?? "";
            var range = dependency.Attribute("version")?.Value ?? "";
            if (InFamily(dependencyId))
            {
                if (!order.TryGetValue(dependencyId, out var position))
                {
                    problems.Add(
                        $"{entry.Id} depends on {dependencyId}, which is not a package of build/release-packages.txt"
                    );
                }
                else if (range != version)
                {
                    problems.Add($"{entry.Id} depends on {dependencyId} {range}, not {version}");
                }
                else if (position >= order[entry.Id])
                {
                    problems.Add(
                        $"{entry.Id} depends on {dependencyId}, which build/release-packages.txt lists after it: the order must put a package after every package it depends on"
                    );
                }
            }
            else if (
                range.Length == 0
                || range.Contains('-', StringComparison.Ordinal)
                || range.Contains('*', StringComparison.Ordinal)
            )
            {
                problems.Add(
                    $"{entry.Id} depends on {dependencyId} '{range}': a dependency outside the family must not be empty, a prerelease or floating"
                );
            }
        }
    }

    // ---- push -------------------------------------------------------------------------------------------------

    internal static int Push(Options options)
    {
        var version = ReleaseVersion(options.Require("version"));
        var list = ReadList(Path.GetFullPath(options.Require("net")));
        var files = Verify(version, list, Path.GetFullPath(options.Require("packages")));
        var source = options.Optional("source");
        source = source.Length == 0 ? DEFAULT_SOURCE : source;
        var dryRun = options.Flag("dry-run");
        if (!dryRun)
        {
            // The licence guard also stands in front of a push from a developer machine: the workflow runs the
            // `licence` command too, and this is the same scan of the packages.
            var licenceProblems = new List<string>();
            _ = ScanPackages(options.Require("packages"), licenceProblems);
            if (licenceProblems.Count > 0)
            {
                throw new Refusal(
                    "the licence is not final, nothing is published:\n  "
                        + string.Join("\n  ", licenceProblems)
                );
            }
        }

        var published = options.Optional("published-source");
        if (published.Length > 0 && !options.Flag("resume"))
        {
            // The plan checked this before the approval wait; a run that started right after a failed one can have
            // planned while the source had not indexed that run's packages yet.
            RequireUnpublished(published, list, version);
        }

        var key = Environment.GetEnvironmentVariable("NUGET_API_KEY") ?? "";
        if (!dryRun && key.Length == 0)
        {
            throw new Refusal(
                "NUGET_API_KEY is not set: the publish job gets it from NuGet/login (trusted publishing) or, as the documented fallback, from the environment secret of that name",
                1
            );
        }

        var pushed = 0;
        foreach (var entry in list)
        {
            var file = files[$"{entry.Id}.{version}.nupkg"];
            var name = Path.GetFileName(file);
            if (dryRun)
            {
                Console.WriteLine($"would push {name}");
                continue;
            }

            var code = Run(
                "dotnet",
                [
                    "nuget",
                    "push",
                    file,
                    "--source",
                    source,
                    "--api-key",
                    key,
                    .. options.Flag("resume") ? (string[])["--skip-duplicate"] : [],
                ],
                Path.GetDirectoryName(file)!,
                [],
                secret: key
            );
            if (code != 0)
            {
                throw new Refusal(
                    $"dotnet nuget push failed for {name} (exit {code}) after {pushed} of {list.Count} packages; re-run the failed jobs of that same run (it resumes and skips the packages already on the source), not a new run and not Re-run all jobs",
                    1
                );
            }

            pushed++;
            Console.WriteLine($"pushed {name}");
        }

        Console.WriteLine(
            dryRun
                ? $"dry run: {list.Count} packages {version} would be pushed to {source}; nothing was sent"
                : $"published {pushed} packages {version} to {source}"
        );
        return 0;
    }

    // ---- files and processes ----------------------------------------------------------------------------------

    /// <summary>
    /// build/release-packages.txt: one package per line, <c>id repository project symbols</c> (<c>snupkg</c> or <c>none</c>), in the order they are packed and
    /// pushed. The project is a path inside the repository.
    /// </summary>
    private static List<Entry> ReadList(string net)
    {
        var list = new List<Entry>();
        foreach (var line in DataLines(Path.Combine(net, "build", "release-packages.txt")))
        {
            var parts = line.Split(' ', StringSplitOptions.RemoveEmptyEntries);
            var sound =
                parts.Length == 4
                && parts[3] is "snupkg" or "none"
                && PackageIdPattern().IsMatch(parts[0])
                && Repositories.Any(repository => repository.Name == parts[1])
                && !Path.IsPathRooted(parts[2])
                && parts[2].EndsWith(".csproj", StringComparison.Ordinal)
                && !parts[2].Split('/').Contains("..", StringComparer.Ordinal)
                && !list.Any(entry =>
                    string.Equals(entry.Id, parts[0], StringComparison.OrdinalIgnoreCase)
                );
            if (!sound)
            {
                throw new Refusal(
                    $"build/release-packages.txt: '{line}' is not <id> <repository> <project.csproj inside it> <snupkg|none> of a package listed once",
                    1
                );
            }

            if (!InFamily(parts[0]))
            {
                throw new Refusal(
                    $"build/release-packages.txt: the id {parts[0]} is not under a reserved prefix ({string.Join(", ", FamilyPrefixes)}): a key scoped to those prefixes is refused for it, which would stop the train half way",
                    1
                );
            }

            list.Add(new Entry(parts[0], parts[1], parts[2], parts[3] == "snupkg"));
        }

        return list.Count > 0
            ? list
            : throw new Refusal("build/release-packages.txt lists no package", 1);
    }

    private static IEnumerable<string> DataLines(string path) =>
        File.ReadAllLines(path)
            .Select(line => line.Trim())
            .Where(line => line.Length > 0 && line[0] != '#');

    private static string[] GitLines(string root, params string[] arguments)
    {
        var result = Git(root, arguments);
        return result.Exit == 0
            ? result
                .Output.ReplaceLineEndings("\n")
                .Split('\n', StringSplitOptions.RemoveEmptyEntries)
            : throw new Refusal(
                $"git {string.Join(' ', arguments)} failed in {root}: {result.Error.Trim()}",
                1
            );
    }

    private static (int Exit, string Output, string Error) Git(
        string root,
        params string[] arguments
    ) => Capture("git", ["-C", root, .. arguments], root, []);

    private static (int Exit, string Output, string Error) Capture(
        string file,
        IReadOnlyList<string> arguments,
        string directory,
        Dictionary<string, string> environment
    )
    {
        using var process = Start(file, arguments, directory, environment, redirect: true);
        var output = process.StandardOutput.ReadToEndAsync();
        var error = process.StandardError.ReadToEndAsync();
        process.WaitForExit();
        return (process.ExitCode, output.Result, error.Result);
    }

    /// <summary>
    /// Runs a program with its output on ours. A <paramref name="secret"/> is replaced by *** in the echoed command
    /// line and in everything the program prints.
    /// </summary>
    private static int Run(
        string file,
        IReadOnlyList<string> arguments,
        string directory,
        Dictionary<string, string> environment,
        string secret = ""
    )
    {
        string Hide(string text) =>
            secret.Length == 0 ? text : text.Replace(secret, "***", StringComparison.Ordinal);
        Console.WriteLine(Hide("> " + file + " " + string.Join(' ', arguments)));
        using var process = Start(
            file,
            arguments,
            directory,
            environment,
            redirect: secret.Length > 0
        );
        if (secret.Length > 0)
        {
            var output = process.StandardOutput.ReadToEndAsync();
            var error = process.StandardError.ReadToEndAsync();
            process.WaitForExit();
            Console.Write(Hide(output.Result));
            Console.Error.Write(Hide(error.Result));
        }
        else
        {
            process.WaitForExit();
        }

        return process.ExitCode;
    }

    private static Process Start(
        string file,
        IReadOnlyList<string> arguments,
        string directory,
        Dictionary<string, string> environment,
        bool redirect
    )
    {
        var start = new ProcessStartInfo(file)
        {
            WorkingDirectory = directory,
            UseShellExecute = false,
            RedirectStandardOutput = redirect,
            RedirectStandardError = redirect,
        };
        foreach (var argument in arguments)
        {
            start.ArgumentList.Add(argument);
        }

        foreach (var (name, value) in environment)
        {
            start.Environment[name] = value;
        }

        return Process.Start(start) ?? throw new Refusal($"{file} could not be started", 1);
    }

    [GeneratedRegex(
        "\\A(0|[1-9][0-9]*)\\.(0|[1-9][0-9]*)\\.(0|[1-9][0-9]*)\\z",
        RegexOptions.CultureInvariant
    )]
    private static partial Regex VersionPattern();

    [GeneratedRegex(
        "\\A(0|[1-9][0-9]*)\\.(0|[1-9][0-9]*)\\.(0|[1-9][0-9]*)(-beta\\.[1-9][0-9]{0,8})?\\z",
        RegexOptions.CultureInvariant
    )]
    private static partial Regex ReleaseVersionPattern();

    [GeneratedRegex("\\A[0-9a-f]{40}\\z", RegexOptions.CultureInvariant)]
    private static partial Regex CommitPattern();

    [GeneratedRegex("\\A[A-Za-z0-9][A-Za-z0-9._-]*\\z", RegexOptions.CultureInvariant)]
    private static partial Regex PackageIdPattern();
}
