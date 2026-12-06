#!/usr/bin/env dotnet
// The repository gate for what must never ship.
//
// 1. Banned packages, always and first: no commercial or community-licensed test dependency in any
//    Objective-Holdings repository (FluentAssertions; the json-everything packages JsonSchema.Net,
//    JsonPointer.Net and Json.More.Net, which carry the Open Source Maintenance Fee licence). The
//    whole text of every tracked *.csproj, *.props, *.targets, *.fsproj, *.vbproj and
//    packages.lock.json is read, and the `#:package` lines of every tracked *.cs.
//    A package id that is a banned id or starts with one (FluentAssertions.Json too), case-insensitive,
//    in the Include or Update attribute of a PackageReference, PackageVersion or GlobalPackageReference
//    (either quote, any attribute order, the element spread over lines, a `;` list), as a key of a lock
//    file, or after `#:package`, is a hit. This scan needs no secret.
// 2. Banned terms: product, tenant or personal names of the organisation that sponsors the repo. The
//    terms are not stored here: they come from the OT_BANNED_TERMS environment variable (a regular
//    expression), set from the repository variable BANNED_TERMS in CI and from the maintainer's own
//    environment locally.
//
//   dotnet Scripts/BannedTerms.cs                  both scans
//   dotnet Scripts/BannedTerms.cs --packages-only  the package scan alone (CI runs it unconditionally)
//
// Exit 0 clean, 1 a hit (package or term), 2 a usage error: OT_BANNED_TERMS unset for the full run, an
// unknown argument, or `git ls-files` failing. A package hit is reported and exits 1 even when the
// pattern is missing. The self-check is Scripts/banned-packages-selftest.sh.
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Text.RegularExpressions;

string[] bannedPackages =
[
    "FluentAssertions",
    "JsonSchema.Net",
    "JsonPointer.Net",
    "Json.More.Net",
];

var packagesOnly = args is ["--packages-only"];
if (args.Length > 0 && !packagesOnly)
{
    Console.Error.WriteLine("usage: dotnet Scripts/BannedTerms.cs [--packages-only]");
    return 2;
}

using var list = Process.Start(
    new ProcessStartInfo("git", "ls-files -z")
    {
        RedirectStandardOutput = true,
        RedirectStandardError = true,
    }
)!;
var listed = list.StandardOutput.ReadToEnd();
var listError = list.StandardError.ReadToEnd();
list.WaitForExit();
if (list.ExitCode != 0)
{
    Console.Error.WriteLine("git ls-files failed (" + list.ExitCode + "): " + listError.Trim());
    return 2;
}

var names = listed.Split('\0', StringSplitOptions.RemoveEmptyEntries);

var packageHits = ScanPackages(names, bannedPackages);
Console.WriteLine(
    packageHits == 0 ? "banned-packages: ok" : $"banned-packages: {packageHits} hit(s)"
);
if (packagesOnly)
{
    return packageHits == 0 ? 0 : 1;
}

var pattern = Environment.GetEnvironmentVariable("OT_BANNED_TERMS");
if (string.IsNullOrWhiteSpace(pattern))
{
    Console.Error.WriteLine(
        "OT_BANNED_TERMS is not set; set it to a regular expression (see CONTRIBUTING.md)."
    );
    return packageHits == 0 ? 2 : 1;
}

var regex = new Regex(pattern, RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
var hits = 0;
foreach (var name in names)
{
    if (!File.Exists(name))
    {
        continue;
    }

    if (Array.IndexOf(File.ReadAllBytes(name), (byte)0) >= 0)
    {
        continue;
    }

    var lineNumber = 0;
    foreach (var line in File.ReadLines(name))
    {
        lineNumber++;
        if (regex.IsMatch(line))
        {
            Console.WriteLine($"{name}:{lineNumber}: banned term");
            hits++;
        }
    }
}

Console.WriteLine(hits == 0 ? "banned-terms: ok" : $"banned-terms: {hits} hit(s)");
return hits == 0 && packageHits == 0 ? 0 : 1;

static int ScanPackages(string[] names, string[] banned)
{
    const RegexOptions Options =
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.Singleline;
    var element = new Regex(
        @"<\s*(?:PackageReference|PackageVersion|GlobalPackageReference)\b[^>]*>",
        Options
    );
    var attribute = new Regex(
        @"\b(?:Include|Update)\s*=\s*(?:""(?<v>[^""]*)""|'(?<v>[^']*)')",
        Options
    );
    var lockKey = new Regex(@"""(?<v>[^""\\]+)""\s*:", Options);
    var directive = new Regex(
        @"^[ \t]*#:package[ \t]+(?<v>[^\s@]+)",
        Options | RegexOptions.Multiline
    );
    var hits = 0;
    foreach (var name in names)
    {
        var file = Path.GetFileName(name);
        var project =
            name.EndsWith(".csproj", StringComparison.OrdinalIgnoreCase)
            || name.EndsWith(".props", StringComparison.OrdinalIgnoreCase)
            || name.EndsWith(".targets", StringComparison.OrdinalIgnoreCase)
            || name.EndsWith(".fsproj", StringComparison.OrdinalIgnoreCase)
            || name.EndsWith(".vbproj", StringComparison.OrdinalIgnoreCase);
        var lockFile = string.Equals(
            file,
            "packages.lock.json",
            StringComparison.OrdinalIgnoreCase
        );
        var source = name.EndsWith(".cs", StringComparison.OrdinalIgnoreCase);
        if ((!project && !lockFile && !source) || !File.Exists(name))
        {
            continue;
        }

        var text = File.ReadAllText(name);
        var found = new List<(int Index, string Id)>();
        if (project)
        {
            foreach (Match reference in element.Matches(text))
            {
                foreach (Match value in attribute.Matches(reference.Value))
                {
                    var group = value.Groups["v"];
                    foreach (var id in group.Value.Split(';'))
                    {
                        found.Add((reference.Index + group.Index, id.Trim()));
                    }
                }
            }
        }
        else if (lockFile)
        {
            foreach (Match key in lockKey.Matches(text))
            {
                found.Add((key.Groups["v"].Index, key.Groups["v"].Value));
            }
        }
        else
        {
            foreach (Match package in directive.Matches(text))
            {
                found.Add((package.Groups["v"].Index, package.Groups["v"].Value));
            }
        }

        foreach (var (index, id) in found)
        {
            foreach (var ban in banned)
            {
                if (id.StartsWith(ban, StringComparison.OrdinalIgnoreCase))
                {
                    var line = 1;
                    for (var i = 0; i < index; i++)
                    {
                        if (text[i] == '\n')
                        {
                            line++;
                        }
                    }

                    Console.WriteLine($"{name}:{line}: banned package {id}");
                    hits++;
                    break;
                }
            }
        }
    }

    return hits;
}
