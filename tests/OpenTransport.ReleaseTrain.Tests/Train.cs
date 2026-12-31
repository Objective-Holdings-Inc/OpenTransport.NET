// Copyright (c) 2026 Objective Holdings Inc.
// SPDX-License-Identifier: LicenseRef-Objective-Holdings-SAL-1.0
// Source-available, not open source. Use is subject to LICENSE.md in the repository root.
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.IO.Compression;
using System.Text;
using OpenTransport.Serialization.Tests;
using TUnit.Core;

namespace OpenTransport.ReleaseTrain.Tests;

/// <summary>
/// Five git repositories named like the real ones, each cloned from its own bare origin so that
/// <c>origin/main</c> exists, plus the release files in the OpenTransport.NET one. Everything lives in one temp folder.
/// </summary>
internal sealed class Train : IDisposable
{
    internal const string NET = "OpenTransport.NET";
    internal const string SPEC = "OpenTransport";
    internal const string QUIC = "OpenTransport.Quic";
    internal const string SERIALIZERS = "OpenSerializers";
    internal const string ENDPOINTS = "OpenEndpoints";

    internal const string DEFAULT_LIST =
        "# id repository project symbols\n"
        + "OpenTransport.Fixture.Base OpenTransport src/OpenTransport.Fixture.Base/OpenTransport.Fixture.Base.csproj none\n"
        + "OpenTransport.Fixture.Quic OpenTransport.Quic src/OpenTransport.Fixture.Quic/OpenTransport.Fixture.Quic.csproj none\n"
        + "OpenTransport.Fixture.Session OpenTransport.NET src/OpenTransport.Fixture.Session/OpenTransport.Fixture.Session.csproj none\n"
        + "OpenTransport.Fixture.Json OpenSerializers src/OpenTransport.Fixture.Json/OpenTransport.Fixture.Json.csproj none\n"
        + "OpenTransport.Fixture.Endpoints OpenEndpoints src/OpenTransport.Fixture.Endpoints/OpenTransport.Fixture.Endpoints.csproj none\n";

    /// <summary>The default list with a symbols package for every package.</summary>
    internal static readonly string SymbolList = DEFAULT_LIST.Replace(
        " none\n",
        " snupkg\n",
        StringComparison.Ordinal
    );

    private static readonly string[] Names = [SPEC, QUIC, NET, SERIALIZERS, ENDPOINTS];

    private static readonly string Script = FindScript();

    internal Train()
    {
        Root = Path.Combine(Path.GetTempPath(), "ot-train-" + Guid.NewGuid().ToString("N")[..12]);
        Directory.CreateDirectory(Root);
        foreach (var name in Names)
        {
            var origin = Path.Combine(Root, "origins", name + ".git");
            Directory.CreateDirectory(origin);
            Git(origin, "init", "-q", "--bare", "-b", "main");
            Directory.CreateDirectory(Repo(name));
            Git(Repo(name), "init", "-q", "-b", "main");
            Git(Repo(name), "remote", "add", "origin", origin);
            Write(name, "README.md", name + "\n");
            // The real repositories ignore their build output; a pack must leave the checkout clean.
            Write(name, ".gitignore", "bin/\nobj/\n");
            Commit(name, "initial");
            Git(Repo(name), "push", "-q", "-u", "origin", "main");
        }
    }

    internal string Root { get; }

    internal string Net => Repo(NET);

    internal string Repo(string name) => Path.Combine(Root, name);

    /// <summary>
    /// Writes the release files into OpenTransport.NET at the current heads of the other four, then commits and pushes
    /// it.
    /// </summary>
    internal void Release(
        string version = "0.1.0",
        string packages = DEFAULT_LIST,
        string? pins = null
    )
    {
        var spec = Head(SPEC);
        var quic = Head(QUIC);
        Write(NET, "VERSION", version + "\n");
        Write(NET, "build/spec-pin.txt", spec + "\n");
        Write(NET, "build/quic-pin.txt", quic + "\n");
        Write(
            NET,
            "build/release-pins.txt",
            pins
                ?? $"# test pins\n{SPEC} {spec}\n{QUIC} {quic}\n{NET} self\n{SERIALIZERS} {Head(SERIALIZERS)}\n{ENDPOINTS} {Head(ENDPOINTS)}\n"
        );
        Write(NET, "build/release-packages.txt", packages);
        Commit(NET, "release files");
        Git(Net, "push", "-q", "origin", "main");
    }

    internal string Head(string name) => Git(Repo(name), "rev-parse", "HEAD").Trim();

    internal void Write(string name, string relative, string content)
    {
        var path = Path.Combine(Repo(name), relative);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, content);
    }

    internal string Commit(string name, string message)
    {
        Git(Repo(name), "add", "-A");
        Git(Repo(name), "commit", "-q", "-m", message);
        return Head(name);
    }

    /// <summary>Makes a commit that origin/main does not have, returns it and leaves the checkout where it was.</summary>
    internal string CommitOffMain(string name)
    {
        var main = Head(name);
        Git(Repo(name), "checkout", "-q", "-b", "side");
        Write(name, "side.txt", "side\n");
        var side = Commit(name, "side");
        Git(Repo(name), "checkout", "-q", main);
        return side;
    }

    internal static (int Exit, string Output) Run(params string[] arguments) =>
        Run(null, arguments);

    internal static (int Exit, string Output) Run(
        IReadOnlyDictionary<string, string>? environment,
        params string[] arguments
    )
    {
        var start = new ProcessStartInfo("dotnet")
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
        };
        start.ArgumentList.Add(Script);
        foreach (var argument in arguments)
        {
            start.ArgumentList.Add(argument);
        }

        start.Environment.Remove("NUGET_API_KEY");
        if (environment is not null)
        {
            foreach (var pair in environment)
            {
                start.Environment[pair.Key] = pair.Value;
            }
        }

        using var process = ProbeProcess.Start(start);
        var output = process.StandardOutput.ReadToEndAsync();
        var error = process.StandardError.ReadToEndAsync();
        ProbeProcess.Finish(
            process,
            output,
            error,
            $"dotnet {Script} {string.Join(' ', arguments)}"
        );
        return (process.ExitCode, output.Result + error.Result);
    }

    /// <summary>The plan of a dispatched run on main.</summary>
    internal (int Exit, string Output) Plan(string channel, string mode = "dry-run") =>
        Run(
            "plan",
            "--net",
            Net,
            "--event",
            "workflow_dispatch",
            "--ref",
            "refs/heads/main",
            "--channel",
            channel,
            "--mode",
            mode
        );

    internal (int Exit, string Output) Check() =>
        Run(
            "check",
            "--net",
            Net,
            "--spec",
            Repo(SPEC),
            "--quic",
            Repo(QUIC),
            "--serializers",
            Repo(SERIALIZERS),
            "--endpoints",
            Repo(ENDPOINTS)
        );

    internal static string Git(string folder, params string[] arguments)
    {
        var start = new ProcessStartInfo("git")
        {
            WorkingDirectory = folder,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
        };
        foreach (
            var argument in new[]
            {
                "-c",
                "user.email=noreply@git.objective.holdings",
                "-c",
                "user.name=Fixture",
                "-c",
                "commit.gpgsign=false",
                "-c",
                "tag.gpgsign=false",
            }
        )
        {
            start.ArgumentList.Add(argument);
        }

        foreach (var argument in arguments)
        {
            start.ArgumentList.Add(argument);
        }

        using var process = ProbeProcess.Start(start);
        var output = process.StandardOutput.ReadToEndAsync();
        var error = process.StandardError.ReadToEndAsync();
        ProbeProcess.Finish(process, output, error, $"git {string.Join(' ', arguments)}");
        if (process.ExitCode != 0)
        {
            throw new InvalidOperationException(
                $"git {string.Join(' ', arguments)} failed in {folder}: {error.Result}"
            );
        }

        return output.Result;
    }

    /// <summary>The text after <c>key=</c> on the line of <paramref name="output"/> that starts with it.</summary>
    internal static string Value(string output, string key)
    {
        foreach (var line in output.ReplaceLineEndings("\n").Split('\n'))
        {
            if (line.StartsWith(key + "=", StringComparison.Ordinal))
            {
                return line[(key.Length + 1)..];
            }
        }

        throw new InvalidOperationException($"no {key}= line in: {output}");
    }

    public void Dispose()
    {
        // Git writes its object files read-only; Windows refuses to delete those until the attribute is cleared.
        foreach (var file in Directory.EnumerateFiles(Root, "*", SearchOption.AllDirectories))
        {
            File.SetAttributes(file, FileAttributes.Normal);
        }

        Directory.Delete(Root, recursive: true);
    }

    private static string FindScript()
    {
        for (var dir = AppContext.BaseDirectory; dir is not null; dir = Path.GetDirectoryName(dir))
        {
            var candidate = Path.Combine(dir, "Scripts", "ReleaseTrain.cs");
            if (File.Exists(Path.Combine(dir, "OpenTransport.NET.slnx")))
            {
                return candidate;
            }
        }

        throw new InvalidOperationException(
            "OpenTransport.NET.slnx was not found above the test output folder."
        );
    }
}

/// <summary>Writes minimal .nupkg files: a zip with one nuspec.</summary>
internal static class Nupkg
{
    internal static void Write(
        string folder,
        string id,
        string version,
        params (string Id, string Range)[] dependencies
    )
    {
        Directory.CreateDirectory(folder);
        var nuspec = new StringBuilder();
        nuspec.Append("<?xml version=\"1.0\" encoding=\"utf-8\"?>\n");
        nuspec.Append(
            "<package xmlns=\"http://schemas.microsoft.com/packaging/2013/05/nuspec.xsd\"><metadata>"
        );
        nuspec.Append(
            CultureInfo.InvariantCulture,
            $"<id>{id}</id><version>{version}</version><authors>x</authors><description>x</description>"
        );
        if (dependencies.Length > 0)
        {
            nuspec.Append("<dependencies><group targetFramework=\"net11.0\">");
            foreach (var (dependency, range) in dependencies)
            {
                nuspec.Append(
                    CultureInfo.InvariantCulture,
                    $"<dependency id=\"{dependency}\" version=\"{range}\" exclude=\"Build,Analyzers\" />"
                );
            }

            nuspec.Append("</group></dependencies>");
        }

        nuspec.Append("</metadata></package>");
        using var zip = ZipFile.Open(
            Path.Combine(folder, $"{id}.{version}.nupkg"),
            ZipArchiveMode.Create
        );
        var entry = zip.CreateEntry(id + ".nuspec");
        using var writer = new StreamWriter(entry.Open(), new UTF8Encoding(false));
        writer.Write(nuspec.ToString());
    }

    /// <summary>
    /// A package whose file name says <paramref name="fileVersion"/> while its nuspec says <paramref name="nuspecVersion"/>.
    /// </summary>
    internal static void WriteNamed(
        string folder,
        string id,
        string fileVersion,
        string nuspecVersion
    )
    {
        var named = Path.Combine(folder, $"{id}.{fileVersion}.nupkg");
        File.Delete(named);
        Write(folder, id, nuspecVersion);
        File.Move(Path.Combine(folder, $"{id}.{nuspecVersion}.nupkg"), named);
    }

    /// <summary>The five default fixture packages at <paramref name="version"/>, in the order of the default list.</summary>
    internal static void WriteDefaultSet(string folder, string version)
    {
        Write(folder, "OpenTransport.Fixture.Base", version);
        Write(
            folder,
            "OpenTransport.Fixture.Quic",
            version,
            ("OpenTransport.Fixture.Base", version)
        );
        Write(
            folder,
            "OpenTransport.Fixture.Session",
            version,
            ("OpenTransport.Fixture.Quic", version),
            ("OpenTransport.Fixture.Base", version)
        );
        Write(folder, "OpenTransport.Fixture.Json", version);
        Write(
            folder,
            "OpenTransport.Fixture.Endpoints",
            version,
            ("OpenTransport.Fixture.Session", version)
        );
    }
}

internal static class ScriptBuild
{
    /// <summary>
    /// The first run of a file-based app compiles it and caches the result. Tests run in parallel, and several first
    /// runs would replace the cached build under each other, so the script is compiled once here, before any test runs
    /// it. A script that does not compile fails here with the compiler output.
    /// </summary>
    [Before(HookType.Assembly)]
    public static void CompileTheScript()
    {
        var (exit, output) = Train.Run();
        if (exit != 2)
        {
            throw new InvalidOperationException(
                $"Scripts/ReleaseTrain.cs did not print its usage (exit {exit}): {output}"
            );
        }
    }
}
