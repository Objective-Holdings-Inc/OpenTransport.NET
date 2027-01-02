#!/usr/bin/env dotnet
// Copyright (c) 2026 Objective Holdings Inc.
// SPDX-License-Identifier: LicenseRef-Objective-Holdings-SAL-1.0
// Source-available, not open source. Use is subject to LICENSE.md in the repository root.
#pragma warning disable CA1303 // Operator log of a one-file tool, not a localized library.
// Packs the pinned OpenTransport.NET, OpenTransport.Quic and OpenTransport spec libraries
// into a local folder. It does not publish and it does not push to a feed.
//   dotnet Scripts/PackAll.cs [--output <dir>] [--quic <checkout>] [--spec <checkout>] [--no-smoke]
//   dotnet Scripts/PackAll.cs --smoke-only <packages dir> <version>   (the consumer smoke alone, for Scripts/ReleaseTrain.cs)
// The version is 0.0.0-local.<12 hex chars of this repo's HEAD>.
// The Quic checkout must be clean and its HEAD must be build/quic-pin.txt.
// .artifacts/pack-evidence.txt is written with \n line ends on every host. An output folder whose path holds '%'
// is refused: the consumer's nuget.config names it, and NuGet expands %NAME% there with no escape.
// Exit codes: 0 packed (and the smoke passed, unless --no-smoke), 1 a check failed, 2 usage.
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.IO.Compression;
using System.Security;
using System.Text;

var smoke = true;
string? outputOverride = null;
string? quicOverride = null;
string? specOverride = null;
string? smokeOnlyFolder = null;
string? smokeOnlyVersion = null;
for (var i = 0; i < args.Length; i++)
{
    if (args[i] == "--no-smoke")
    {
        smoke = false;
    }
    else if (args[i] == "--output" && i + 1 < args.Length)
    {
        outputOverride = args[++i];
    }
    else if (args[i] == "--quic" && i + 1 < args.Length)
    {
        quicOverride = args[++i];
    }
    else if (args[i] == "--spec" && i + 1 < args.Length)
    {
        specOverride = args[++i];
    }
    else if (args[i] == "--smoke-only" && i + 2 < args.Length)
    {
        smokeOnlyFolder = args[++i];
        smokeOnlyVersion = args[++i];
    }
    else
    {
        Console.Error.WriteLine(
            "usage: dotnet Scripts/PackAll.cs [--output <dir>] [--quic <checkout>] [--spec <checkout>] [--no-smoke] | --smoke-only <packages dir> <version>"
        );
        return 2;
    }
}

var root = FindRoot(Directory.GetCurrentDirectory());
if (root is null)
{
    Console.Error.WriteLine("OpenTransport.NET.slnx was not found above the current directory.");
    return 2;
}

if (smokeOnlyFolder is not null && smokeOnlyVersion is not null)
{
    var folder = Path.GetFullPath(smokeOnlyFolder);
    if (folder.Contains('%', StringComparison.Ordinal))
    {
        Console.Error.WriteLine(
            $"The packages folder {folder} holds '%', which NuGet would expand in the consumer's nuget.config."
        );
        return 2;
    }

    return RunSmoke(root, folder, smokeOnlyVersion, new StringBuilder());
}

var pin = File.ReadAllText(Path.Combine(root, "build", "quic-pin.txt")).Trim();
var netSha = Git(root, "rev-parse", "HEAD");
if (netSha.Length != 40)
{
    Console.Error.WriteLine("git rev-parse HEAD did not return a full commit.");
    return 1;
}

var dirty = Git(root, "status", "--porcelain");
if (dirty.Length != 0)
{
    Console.Error.WriteLine(
        "This checkout has uncommitted changes. PackAll packs HEAD, so commit first."
    );
    return 1;
}

var quic = quicOverride ?? Environment.GetEnvironmentVariable("OPENTRANSPORT_QUIC");
if (string.IsNullOrWhiteSpace(quic))
{
    quic = FindQuic(root);
}

if (quic is null || !File.Exists(Path.Combine(quic, "OpenTransport.Quic.slnx")))
{
    Console.Error.WriteLine(
        "The OpenTransport.Quic checkout was not found. Pass --quic or set OPENTRANSPORT_QUIC."
    );
    return 1;
}

var spec = specOverride ?? Environment.GetEnvironmentVariable("OPENTRANSPORT_SPEC");
if (string.IsNullOrWhiteSpace(spec))
{
    spec = FindSpec(root);
}

if (spec is null || !File.Exists(Path.Combine(spec, "vectors", "manifest.json")))
{
    Console.Error.WriteLine(
        "The OpenTransport spec checkout was not found. Pass --spec or set OPENTRANSPORT_SPEC."
    );
    return 1;
}

spec = Path.GetFullPath(spec);
var specSha = Git(spec, "rev-parse", "HEAD");
if (specSha.Length != 40)
{
    Console.Error.WriteLine(
        "git rev-parse HEAD in the spec checkout did not return a full commit."
    );
    return 1;
}

var specDirty = Git(spec, "status", "--porcelain");
if (specDirty.Length != 0)
{
    Console.Error.WriteLine("The OpenTransport spec checkout has uncommitted changes.");
    return 1;
}

quic = Path.GetFullPath(quic);
var quicSha = Git(quic, "rev-parse", "HEAD");
if (!string.Equals(quicSha, pin, StringComparison.Ordinal))
{
    Console.Error.WriteLine(
        $"OpenTransport.Quic HEAD {quicSha} is not the pin {pin}. Check out the pin; this script does not move it."
    );
    return 1;
}

var quicDirty = Git(quic, "status", "--porcelain");
if (quicDirty.Length != 0)
{
    Console.Error.WriteLine("The OpenTransport.Quic checkout has uncommitted changes.");
    return 1;
}

var version = "0.0.0-local." + netSha[..12];
var output = Path.GetFullPath(outputOverride ?? Path.Combine(root, ".artifacts", "packages"));
if (output.Contains('%', StringComparison.Ordinal))
{
    // The consumer's nuget.config names this folder, and NuGet expands %NAME% in a config value with no escape.
    Console.Error.WriteLine(
        $"The output folder {output} holds '%', which NuGet would expand in the consumer's nuget.config. Choose a folder without it."
    );
    return 2;
}

Directory.CreateDirectory(output);
foreach (var old in Directory.EnumerateFiles(output, "*.nupkg"))
{
    File.Delete(old);
}

var winX64 = Path.Combine(quic, "artifacts", "native", "win-x64", "opentransport-msquic.dll");
var winArm64 = Path.Combine(quic, "artifacts", "native", "win-arm64", "opentransport-msquic.dll");
if (!File.Exists(winX64) || !File.Exists(winArm64))
{
    Console.WriteLine(
        "Staging Windows opentransport-msquic.dll with Scripts/FetchNative.cs (no macOS dylib)."
    );
    if (Run("dotnet", ["Scripts/FetchNative.cs"], quic) != 0)
    {
        Console.Error.WriteLine(
            "FetchNative failed. OpenTransport.Quic.Native refuses to pack without the staged Windows libraries (OpenTransport.Quic.Native.csproj, target RequireStagedNativeAssets)."
        );
        return 1;
    }
}

string[] projects =
[
    Path.Combine(spec, "src", "OpenTransport.Validation", "OpenTransport.Validation.csproj"),
    Path.Combine(
        spec,
        "src",
        "OpenTransport.Validation.Testing",
        "OpenTransport.Validation.Testing.csproj"
    ),
    Path.Combine(quic, "src", "OpenTransport.Quic.Native", "OpenTransport.Quic.Native.csproj"),
    Path.Combine(quic, "src", "OpenTransport.Quic", "OpenTransport.Quic.csproj"),
    Path.Combine(quic, "src", "OpenTransport.WebTransport", "OpenTransport.WebTransport.csproj"),
    Path.Combine(root, "src", "OpenTransport.Serialization", "OpenTransport.Serialization.csproj"),
    Path.Combine(
        root,
        "src",
        "OpenTransport.Serialization.Generator",
        "OpenTransport.Serialization.Generator.csproj"
    ),
    Path.Combine(
        root,
        "src",
        "OpenTransport.Server.Generator",
        "OpenTransport.Server.Generator.csproj"
    ),
    Path.Combine(root, "src", "OpenTransport.Session", "OpenTransport.Session.csproj"),
    Path.Combine(
        root,
        "src",
        "OpenTransport.Session.WebTransport",
        "OpenTransport.Session.WebTransport.csproj"
    ),
    Path.Combine(root, "src", "OpenTransport.OpenApi", "OpenTransport.OpenApi.csproj"),
    Path.Combine(
        root,
        "src",
        "OpenTransport.Session.WebSocket",
        "OpenTransport.Session.WebSocket.csproj"
    ),
    Path.Combine(root, "src", "OpenTransport.Session.Rest", "OpenTransport.Session.Rest.csproj"),
    Path.Combine(
        root,
        "src",
        "OpenTransport.Session.AspNetCore",
        "OpenTransport.Session.AspNetCore.csproj"
    ),
    Path.Combine(
        root,
        "src",
        "OpenTransport.Session.StackExchangeRedis",
        "OpenTransport.Session.StackExchangeRedis.csproj"
    ),
    Path.Combine(
        root,
        "src",
        "OpenTransport.ClientGenerator",
        "OpenTransport.ClientGenerator.csproj"
    ),
];

foreach (var project in projects)
{
    if (!File.Exists(project))
    {
        Console.Error.WriteLine($"Missing project: {project}");
        return 1;
    }

    var code = Run(
        "dotnet",
        [
            "pack",
            project,
            "-c",
            "Release",
            "-o",
            output,
            "-m:6",
            $"-p:Version={version}",
            "--nologo",
            "-v",
            "q",
        ],
        root
    );
    if (code != 0)
    {
        Console.Error.WriteLine($"dotnet pack failed for {project} (exit {code}).");
        return 1;
    }
}

var evidence = new StringBuilder();
evidence.Append("version=").AppendLine(version);
evidence.Append("opentransport_net=").AppendLine(netSha);
evidence.Append("opentransport_spec=").AppendLine(specSha);
evidence.Append("opentransport_quic=").AppendLine(quicSha);
evidence.Append("quic_pin=").AppendLine(pin);
if (
    !RequireDependency(
        output,
        "OpenTransport.Session.WebTransport",
        version,
        "OpenTransport.WebTransport",
        evidence
    )
    || !RequireDependency(
        output,
        "OpenTransport.Session.WebTransport",
        version,
        "OpenTransport.Session",
        evidence
    )
    || !RequireDependency(
        output,
        "OpenTransport.Session",
        version,
        "OpenTransport.Serialization",
        evidence
    )
    || !RequireDependency(
        output,
        "OpenTransport.WebTransport",
        version,
        "OpenTransport.Quic",
        evidence
    )
    || !RequireDependency(
        output,
        "OpenTransport.Quic",
        version,
        "OpenTransport.Quic.Native",
        evidence
    )
    || !RequireDependency(
        output,
        "OpenTransport.Validation.Testing",
        version,
        "OpenTransport.Validation",
        evidence
    )
    || !RequireNativeAssets(output, version, evidence)
)
{
    return 1;
}

var evidencePath = Path.Combine(root, ".artifacts", "pack-evidence.txt");
Directory.CreateDirectory(Path.GetDirectoryName(evidencePath)!);
if (smoke)
{
    if (RunSmoke(root, output, version, evidence) != 0)
    {
        File.WriteAllText(evidencePath, evidence.ToString().ReplaceLineEndings("\n"));
        return 1;
    }
}

File.WriteAllText(evidencePath, evidence.ToString().ReplaceLineEndings("\n"));
Console.WriteLine($"Packed {version} into {output}");
return 0;

// The consumer runs with a dotnet home of its own, created for this run and deleted after it. A local tool that
// `dotnet tool install` records in the machine-wide tool-resolver cache (one entry per tool id and version, under the
// dotnet home of the user) would otherwise outlive a previous run of the same version, point at a folder that no
// longer exists, and make `dotnet tool run` answer "Run dotnet tool restore". The same home holds the user-level
// NuGet.Config, the default global packages folder and the HTTP cache of NuGet, so the consumer uses none of the
// user's NuGet settings (the sources are in its own nuget.config) and starts with a cold HTTP cache.
static int RunSmoke(string root, string packages, string version, StringBuilder evidence)
{
    var home = Path.Combine(
        Path.GetTempPath(),
        "ot-pack-smoke-" + Guid.NewGuid().ToString("N")[..12]
    );
    Directory.CreateDirectory(home);
    try
    {
        var environment = new Dictionary<string, string>
        {
            ["DOTNET_CLI_HOME"] = home,
            ["DOTNET_NOLOGO"] = "1",
            ["DOTNET_GENERATE_ASPNET_CERTIFICATE"] = "false",
        };
        return RunConsumer(root, packages, version, evidence, environment);
    }
    finally
    {
        Directory.Delete(home, recursive: true);
    }
}

static int RunConsumer(
    string root,
    string packages,
    string version,
    StringBuilder evidence,
    IReadOnlyDictionary<string, string> environment
)
{
    var dir = Path.Combine(root, ".artifacts", "consumer");
    if (Directory.Exists(dir))
    {
        Directory.Delete(dir, recursive: true);
    }

    Directory.CreateDirectory(dir);
    // The local source is the folder this run packed into (--output included), as an absolute path. The mapping
    // restores every OpenTransport.* package from that folder only, never from nuget.org.
    File.WriteAllText(
        Path.Combine(dir, "nuget.config"),
        $"""
        <?xml version="1.0" encoding="utf-8"?>
        <configuration>
          <config>
            <add key="globalPackagesFolder" value="nuget-packages" />
          </config>
          <packageSources>
            <clear />
            <add key="local" value="{SecurityElement.Escape(packages)}" />
            <add key="nuget.org" value="https://api.nuget.org/v3/index.json" />
          </packageSources>
          <packageSourceMapping>
            <packageSource key="local">
              <package pattern="OpenTransport.*" />
            </packageSource>
            <packageSource key="nuget.org">
              <package pattern="*" />
            </packageSource>
          </packageSourceMapping>
        </configuration>
        """
    );

    // The hub types of the sample come from its catalog through the packed opentransport-gen tool, run the way
    // src/OpenTransport.ClientGenerator/README.md tells a consumer to (a local tool, before the build), with the
    // options samples/Notes passes through tests/GenerateContracts.targets.
    var contracts = Path.Combine(dir, "Contracts");
    if (
        Run("dotnet", ["new", "tool-manifest"], dir, environment: environment) != 0
        || Run(
            "dotnet",
            ["tool", "install", "OpenTransport.ClientGenerator", "--version", version],
            dir,
            environment: environment
        ) != 0
        || Run(
            "dotnet",
            [
                "tool",
                "run",
                "opentransport-gen",
                "generate",
                "--catalog",
                Path.Combine(root, "samples", "Notes", "catalog.json"),
                "--output",
                contracts,
                "--namespace",
                "OpenTransport.Samples.Notes",
                "--visibility",
                "internal",
            ],
            dir,
            environment: environment
        ) != 0
    )
    {
        Console.Error.WriteLine(
            "The package consumer could not generate the Notes contracts with the packed opentransport-gen."
        );
        return 1;
    }

    File.WriteAllText(
        Path.Combine(dir, "NotesPackConsumer.csproj"),
        $"""
        <Project Sdk="Microsoft.NET.Sdk">
          <PropertyGroup>
            <OutputType>Exe</OutputType>
            <TargetFramework>net11.0</TargetFramework>
            <ImplicitUsings>disable</ImplicitUsings>
            <Nullable>enable</Nullable>
            <GenerateDocumentationFile>false</GenerateDocumentationFile>
            <AssemblyName>NotesPackConsumer</AssemblyName>
            <RootNamespace>OpenTransport.Samples.Notes</RootNamespace>
            <EnableDefaultCompileItems>false</EnableDefaultCompileItems>
          </PropertyGroup>
          <ItemGroup>
            <Compile Include="..\..\samples\Notes\*.cs" />
            <Compile Include="Contracts\*.g.cs" />
            <PackageReference Include="OpenTransport.Session.WebTransport" Version="{version}" />
            <PackageReference Include="OpenTransport.Session" Version="{version}" />
            <PackageReference Include="OpenTransport.Serialization" Version="{version}" />
            <PackageReference Include="OpenTransport.Serialization.Generator" Version="{version}" PrivateAssets="all" />
          </ItemGroup>
        </Project>
        """
    );
    if (
        Run(
            "dotnet",
            ["build", "NotesPackConsumer.csproj", "-c", "Release", "-m:6", "--nologo", "-v", "q"],
            dir,
            environment: environment
        ) != 0
    )
    {
        Console.Error.WriteLine("The package consumer failed to build.");
        return 1;
    }

    var built = Path.Combine(dir, "bin", "Release", "net11.0", "NotesPackConsumer.dll");
    var stdout = Path.Combine(dir, "smoke.txt");
    var code = Run("dotnet", [built], dir, stdout, environment: environment);
    var text = File.Exists(stdout) ? File.ReadAllText(stdout) : "";
    evidence.AppendLine("smoke_exit=" + code);
    evidence.AppendLine(text.TrimEnd());
    if (code != 0)
    {
        Console.Error.WriteLine("The package consumer failed.");
        Console.Error.WriteLine(text);
        return 1;
    }

    if (
        !text.Contains("refreshed", StringComparison.Ordinal)
        || !text.Contains("notes-user", StringComparison.Ordinal)
    )
    {
        Console.Error.WriteLine("The package consumer did not report the refresh.");
        Console.Error.WriteLine(text);
        return 1;
    }

    return 0;
}

static bool RequireDependency(
    string output,
    string packageId,
    string version,
    string dependencyId,
    StringBuilder evidence
)
{
    var nuspec = ReadNuspec(Path.Combine(output, $"{packageId}.{version}.nupkg"));
    var marker = $"id=\"{dependencyId}\"";
    var at = nuspec.IndexOf(marker, StringComparison.Ordinal);
    var start = at < 0 ? 0 : Math.Max(0, at - 80);
    var window = at < 0 ? "" : nuspec.Substring(start, Math.Min(nuspec.Length - start, 220));
    if (at < 0 || !window.Contains($"version=\"{version}\"", StringComparison.Ordinal))
    {
        Console.Error.WriteLine($"{packageId} does not depend on {dependencyId} {version}.");
        Console.Error.WriteLine(nuspec);
        return false;
    }

    if (
        nuspec.Contains("ProjectReference", StringComparison.Ordinal)
        || nuspec.Contains("HintPath", StringComparison.Ordinal)
    )
    {
        Console.Error.WriteLine($"{packageId} nuspec still names a project reference.");
        return false;
    }

    evidence.Append(packageId).Append(" -> ").Append(dependencyId).Append(' ').AppendLine(version);
    return true;
}

static bool RequireNativeAssets(string output, string version, StringBuilder evidence)
{
    var nupkg = Path.Combine(output, $"OpenTransport.Quic.Native.{version}.nupkg");
    using var zip = ZipFile.OpenRead(nupkg);
    var winX64 = false;
    var winArm64 = false;
    var osx = false;
    var linux = false;
    foreach (var entry in zip.Entries)
    {
        if (entry.FullName == "runtimes/win-x64/native/opentransport-msquic.dll")
        {
            winX64 = true;
        }
        else if (entry.FullName == "runtimes/win-arm64/native/opentransport-msquic.dll")
        {
            winArm64 = true;
        }
        else if (entry.FullName.StartsWith("runtimes/osx-", StringComparison.Ordinal))
        {
            osx = true;
        }
        else if (entry.FullName.StartsWith("runtimes/linux-", StringComparison.Ordinal))
        {
            linux = true;
        }
    }

    evidence.Append("native win-x64=").Append(winX64).Append(" win-arm64=").Append(winArm64);
    evidence.Append(" osx=").Append(osx).Append(" linux=").AppendLine(linux.ToString());
    if (!winX64 || !winArm64)
    {
        Console.Error.WriteLine(
            "OpenTransport.Quic.Native is missing a Windows opentransport-msquic.dll."
        );
        return false;
    }

    if (linux)
    {
        Console.Error.WriteLine(
            "OpenTransport.Quic.Native packed a Linux asset; Linux uses the system library."
        );
        return false;
    }

    return true;
}

static string ReadNuspec(string nupkg)
{
    using var zip = ZipFile.OpenRead(nupkg);
    foreach (var entry in zip.Entries)
    {
        if (entry.FullName.EndsWith(".nuspec", StringComparison.Ordinal))
        {
            using var reader = new StreamReader(entry.Open());
            return reader.ReadToEnd();
        }
    }

    throw new InvalidOperationException($"No nuspec in {nupkg}.");
}

static string? FindRoot(string start)
{
    for (var dir = start; dir is not null; dir = Path.GetDirectoryName(dir))
    {
        if (
            File.Exists(Path.Combine(dir, "OpenTransport.NET.slnx"))
            && File.Exists(Path.Combine(dir, "build", "quic-pin.txt"))
        )
        {
            return dir;
        }
    }

    return null;
}

static string? FindSpec(string root)
{
    for (var dir = root; dir is not null; dir = Path.GetDirectoryName(dir))
    {
        var candidate = Path.Combine(dir, "OpenTransport");
        if (File.Exists(Path.Combine(candidate, "vectors", "manifest.json")))
        {
            return candidate;
        }
    }

    return null;
}

static string? FindQuic(string root)
{
    for (var dir = root; dir is not null; dir = Path.GetDirectoryName(dir))
    {
        var candidate = Path.Combine(dir, "OpenTransport.Quic");
        if (File.Exists(Path.Combine(candidate, "OpenTransport.Quic.slnx")))
        {
            return candidate;
        }
    }

    return null;
}

static string Git(string cwd, string command, string argument)
{
    var stdout = new StringBuilder();
    var code = Run("git", ["-C", cwd, command, argument], cwd, capture: stdout);
    if (code != 0)
    {
        throw new InvalidOperationException($"git {command} failed in {cwd}.");
    }

    return stdout.ToString().Trim();
}

static int Run(
    string file,
    IReadOnlyList<string> arguments,
    string workingDirectory,
    string? stdoutPath = null,
    StringBuilder? capture = null,
    IReadOnlyDictionary<string, string>? environment = null
)
{
    Console.WriteLine("> " + file + " " + string.Join(' ', arguments));
    var redirect = stdoutPath is not null || capture is not null;
    var start = new ProcessStartInfo(file)
    {
        WorkingDirectory = workingDirectory,
        UseShellExecute = false,
        RedirectStandardOutput = redirect,
        RedirectStandardError = redirect,
    };
    foreach (var argument in arguments)
    {
        start.ArgumentList.Add(argument);
    }

    if (environment is not null)
    {
        foreach (var (name, value) in environment)
        {
            start.Environment[name] = value;
        }
    }

    using var process = Process.Start(start);
    if (process is null)
    {
        return 1;
    }

    string? stdout = null;
    string? stderr = null;
    if (start.RedirectStandardOutput)
    {
        var stdoutTask = process.StandardOutput.ReadToEndAsync();
        var stderrTask = process.StandardError.ReadToEndAsync();
        stdout = stdoutTask.GetAwaiter().GetResult();
        stderr = stderrTask.GetAwaiter().GetResult();
    }

    process.WaitForExit();
    if (stdoutPath is not null)
    {
        File.WriteAllText(stdoutPath, (stdout ?? "") + (stderr ?? ""));
    }

    capture?.Append(stdout);
    if (!string.IsNullOrEmpty(stdout) && stdoutPath is null && capture is null)
    {
        Console.Write(stdout);
    }

    if (!string.IsNullOrEmpty(stderr) && stdoutPath is null)
    {
        Console.Error.Write(stderr);
    }

    return process.ExitCode;
}
