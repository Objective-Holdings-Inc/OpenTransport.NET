#!/usr/bin/env dotnet
// Fails when a tracked file mentions a term that must never ship in this repo (product, tenant or
// personal names of the organisation that sponsors it). The terms are not stored here: they come
// from the OT_BANNED_TERMS environment variable (a regular expression), set from the repository
// variable BANNED_TERMS in CI and from the maintainer's own environment locally.
//   dotnet Scripts/BannedTerms.cs        exit 0 clean, 1 hit, 2 usage
using System;
using System.Diagnostics;
using System.IO;
using System.Text.RegularExpressions;

var pattern = Environment.GetEnvironmentVariable("OT_BANNED_TERMS");
if (string.IsNullOrWhiteSpace(pattern))
{
    Console.Error.WriteLine(
        "OT_BANNED_TERMS is not set; set it to a regular expression (see CONTRIBUTING.md)."
    );
    return 2;
}

var regex = new Regex(pattern, RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
using var list = Process.Start(
    new ProcessStartInfo("git", "ls-files -z") { RedirectStandardOutput = true }
)!;
var names = list.StandardOutput.ReadToEnd().Split('\0', StringSplitOptions.RemoveEmptyEntries);
list.WaitForExit();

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
return hits == 0 ? 0 : 1;
