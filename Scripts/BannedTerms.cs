#!/usr/bin/env dotnet
// Copyright (c) 2026 Objective Holdings Inc.
// SPDX-License-Identifier: LicenseRef-Objective-Holdings-SAL-1.0
// Source-available, not open source. Use is subject to LICENSE.md in the repository root.
// The repository gate for what must never ship.
//
// 1. Banned packages, always and first: no commercial or community-licensed test dependency in any
//    Objective-Holdings repository (FluentAssertions; the json-everything packages JsonSchema.Net,
//    JsonPointer.Net and Json.More.Net, which carry the Open Source Maintenance Fee licence). A package id that
//    is a banned id or starts with one (FluentAssertions.Json too), case-insensitive, is a hit in these forms:
//    - the tracked *.csproj, *.fsproj, *.vbproj, *.vcxproj, *.wixproj, *.sqlproj, *.proj, *.projitems, *.props,
//      *.targets and *.user file, parsed as XML (a `>` inside an attribute, the layout and comments do not
//      matter, a DTD is refused): the Include or Update attribute of a PackageReference, PackageVersion,
//      GlobalPackageReference, PackageDownload or DotNetCliToolReference (any letter case, either quote, a `;`
//      list, a character reference or a %XX escape), and an SDK: the Sdk attribute of any element and the Name of
//      an Sdk element (`Id/version`). A file that another extension carries and a project imports by a literal or
//      $(MSBuildThisFileDirectory) path is read the same way; an import that names a file the gate cannot find
//      (a wildcard, a property, a function) is an error unless it names a project file by its extension.
//    - packages.config (the id of a package), *.nuspec (the id of a dependency);
//    - packages.lock.json, dotnet-tools.json and global.json: every JSON key, escapes decoded (the resolved
//      packages, the tools, msbuild-sdks);
//    - a *.cs file-based app: `#:package Id@version` and `#:sdk Id@version`.
//    A reference inside an XML comment is none. What cannot be read is an error (exit 2), not a pass: a file that
//    is not well-formed XML or JSON, an id built from a property, an item or a metadata reference (MSBuild takes
//    a property from other files, the command line and the environment, so no text here says its value). A banned package that arrives only through the restored graph of an allowed one is not
//    seen here (#156). This scan needs no secret.
// 2. Banned terms: product, tenant or personal names of the organisation that sponsors the repo. The
//    terms are not stored here: they come from the OT_BANNED_TERMS environment variable (a regular
//    expression), set from the repository variable BANNED_TERMS in CI and from the maintainer's own
//    environment locally. A file is skipped only when its extension is a known binary one (binaryExtensions),
//    it holds a NUL byte and it does not start with a UTF-16 or UTF-32 byte order mark; every other file is
//    scanned, NUL bytes and all. A line is tested as it is and again
//    with its NUL bytes removed, so a NUL byte cannot split a term, and a UTF-16 file without a byte order mark
//    (one NUL byte between the characters) is found too (#177). A file that starts with a UTF-16 or UTF-32 byte
//    order mark is scanned whatever its extension. A line is tested as each decoding of the file reads it: the
//    reader's (UTF-8, or the encoding its byte order mark names), UTF-16 in both byte orders (first, for a file with
//    NUL bytes and no byte order mark), and, for a file that is not valid UTF-8, Latin-1 and Windows-1252. The hit
//    lines are those of the first decoding that hits, so a term is reported once with that decoding's line number.
//
//   dotnet Scripts/BannedTerms.cs                  both scans
//   dotnet Scripts/BannedTerms.cs --packages-only  the package scan alone (CI runs it unconditionally)
//
// Exit 0 clean, 1 a hit (package or term), 2 a usage error or a file the gate cannot read: OT_BANNED_TERMS
// unset for the full run, an unknown argument, `git ls-files` failing, a file that is not well-formed XML or JSON
// or cannot be opened, an id that names a property, an item or a metadata reference, or an import of a file the
// gate cannot find (with a package hit, the hit wins: exit 1). A package hit is reported and exits 1 even when the pattern is missing.
// The self-check is Scripts/banned-packages-selftest.sh.
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using System.Xml;
using System.Xml.Linq;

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

var (packageHits, unreadable) = ScanPackages(names, bannedPackages);
if (unreadable > 0)
{
    Console.WriteLine($"banned-packages: {unreadable} reference(s) or file(s) not read");
}

if (packageHits > 0 || unreadable == 0)
{
    Console.WriteLine(
        packageHits == 0 ? "banned-packages: ok" : $"banned-packages: {packageHits} hit(s)"
    );
}

if (unreadable > 0 && packageHits == 0)
{
    return 2;
}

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
HashSet<string> binaryExtensions = new(StringComparer.OrdinalIgnoreCase)
{
    ".png",
    ".jpg",
    ".jpeg",
    ".gif",
    ".webp",
    ".bmp",
    ".ico",
    ".tif",
    ".tiff",
    ".pdf",
    ".zip",
    ".gz",
    ".tgz",
    ".bz2",
    ".xz",
    ".7z",
    ".tar",
    ".dll",
    ".exe",
    ".so",
    ".dylib",
    ".pdb",
    ".wasm",
    ".a",
    ".lib",
    ".o",
    ".obj",
    ".woff",
    ".woff2",
    ".ttf",
    ".otf",
    ".eot",
    ".nupkg",
    ".snupkg",
    ".bin",
    ".db",
    ".sqlite",
    ".mp3",
    ".mp4",
    ".wav",
    ".flac",
    ".ogg",
    ".webm",
    ".mov",
    ".avi",
    ".pyc",
    ".class",
    ".jar",
    ".pfx",
    ".p12",
    ".der",
};

// Windows-1252 is not in the runtime's built-in encodings; the code pages provider ships with the shared framework.
Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);
var windows1252 = Encoding.GetEncoding(1252);
var hits = 0;
foreach (var name in names)
{
    if (!File.Exists(name))
    {
        continue;
    }

    var bytes = File.ReadAllBytes(name);
    if (IsBinaryFile(name, bytes, binaryExtensions))
    {
        continue;
    }

    // The lines come from the first decoding that hits. Another decoding of the same bytes has other line breaks (a UTF-16
    // file with CRLF reads as UTF-8 with a line break on each of its CR and LF bytes), so its line numbers are not the
    // file's, and a term would be reported once for each decoding that hits it.
    var hitLines = new SortedSet<int>();
    foreach (var text in Decodings(bytes, windows1252))
    {
        var lineNumber = 0;
        var lines = new SortedSet<int>();
        foreach (var line in Lines(text))
        {
            lineNumber++;
            if (IsHit(regex, line))
            {
                lines.Add(lineNumber);
            }
        }

        if (lines.Count > 0)
        {
            hitLines = lines;
            break;
        }
    }

    foreach (var lineNumber in hitLines)
    {
        Console.WriteLine($"{name}:{lineNumber}: banned term");
        hits++;
    }
}

Console.WriteLine(hits == 0 ? "banned-terms: ok" : $"banned-terms: {hits} hit(s)");
return hits == 0 && packageHits == 0 ? 0 : 1;

static (int Hits, int Unreadable) ScanPackages(string[] names, string[] banned)
{
    var tracked = new HashSet<string>(names, StringComparer.Ordinal);
    var scanned = new HashSet<string>(StringComparer.Ordinal);
    var hits = 0;
    var unreadable = 0;
    foreach (var name in names)
    {
        if (!File.Exists(name) || !IsPackageFile(name))
        {
            continue;
        }

        foreach (var (file, line, id, problem) in References(name, tracked, scanned))
        {
            if (problem is not null)
            {
                Console.WriteLine($"{file}:{line}: {problem}");
                unreadable++;
            }
            else if (banned.Any(ban => id.StartsWith(ban, StringComparison.OrdinalIgnoreCase)))
            {
                Console.WriteLine($"{file}:{line}: banned package {id}");
                hits++;
            }
        }
    }

    return (hits, unreadable);
}

static bool IsProjectFile(string name) =>
    name.EndsWith(".csproj", StringComparison.OrdinalIgnoreCase)
    || name.EndsWith(".fsproj", StringComparison.OrdinalIgnoreCase)
    || name.EndsWith(".vbproj", StringComparison.OrdinalIgnoreCase)
    || name.EndsWith(".vcxproj", StringComparison.OrdinalIgnoreCase)
    || name.EndsWith(".wixproj", StringComparison.OrdinalIgnoreCase)
    || name.EndsWith(".sqlproj", StringComparison.OrdinalIgnoreCase)
    || name.EndsWith(".proj", StringComparison.OrdinalIgnoreCase)
    || name.EndsWith(".projitems", StringComparison.OrdinalIgnoreCase)
    || name.EndsWith(".props", StringComparison.OrdinalIgnoreCase)
    || name.EndsWith(".targets", StringComparison.OrdinalIgnoreCase)
    || name.EndsWith(".user", StringComparison.OrdinalIgnoreCase);

static bool NameIs(string name, string fileName) =>
    string.Equals(Path.GetFileName(name), fileName, StringComparison.OrdinalIgnoreCase);

// The JSON files whose every key can name a package: the lock file (the resolved packages), the tool manifest, global.json
// (msbuild-sdks).
static bool IsJsonKeyFile(string name) =>
    NameIs(name, "packages.lock.json")
    || NameIs(name, "dotnet-tools.json")
    || NameIs(name, "global.json");

static bool IsPackageFile(string name) =>
    IsProjectFile(name)
    || IsJsonKeyFile(name)
    || NameIs(name, "packages.config")
    || name.EndsWith(".nuspec", StringComparison.OrdinalIgnoreCase)
    || name.EndsWith(".cs", StringComparison.OrdinalIgnoreCase);

// A file the banned-terms scan skips: a known binary extension, a NUL byte, and no UTF-16 or UTF-32 byte order mark. The
// extension alone decides nothing, so a text file named notes.bin is still scanned (#177); a NUL byte alone does not skip
// a text file, so it cannot hide a term; and a file that starts with a wide byte order mark is text, whatever its extension.
static bool IsBinaryFile(string name, byte[] bytes, HashSet<string> extensions) =>
    extensions.Contains(Path.GetExtension(name))
    && !StartsWithWideByteOrderMark(bytes)
    && Array.IndexOf(bytes, (byte)0) >= 0;

// FE FF (UTF-16 big-endian), FF FE (UTF-16 little-endian, and UTF-32 little-endian, which begins with it) and 00 00 FE FF
// (UTF-32 big-endian).
static bool StartsWithWideByteOrderMark(byte[] bytes) =>
    bytes is [0xFE, 0xFF, ..] or [0xFF, 0xFE, ..] or [0x00, 0x00, 0xFE, 0xFF, ..];

// The text of a file in each decoding the term scan reads it as, in the order it is tried: the reader's first (UTF-8, or the
// encoding that a byte order mark names), then UTF-16 in both byte orders, for a file without a byte order mark (one NUL byte
// between the characters of ASCII), and, for a file that is not valid UTF-8, Latin-1 and Windows-1252. A file that has NUL
// bytes and no byte order mark is read as UTF-16 first, since that is the likelier encoding. A decoding never fails: a byte
// it cannot read is a replacement character, so no file is refused for its encoding.
static IEnumerable<string> Decodings(byte[] bytes, Encoding windows1252)
{
    var wideFirst =
        Array.IndexOf(bytes, (byte)0) >= 0
        && !StartsWithWideByteOrderMark(bytes)
        && !(bytes is [0xEF, 0xBB, 0xBF, ..]);
    if (wideFirst)
    {
        yield return Encoding.Unicode.GetString(bytes);
        yield return Encoding.BigEndianUnicode.GetString(bytes);
    }

    using (
        var reader = new StreamReader(
            new MemoryStream(bytes),
            Encoding.UTF8,
            detectEncodingFromByteOrderMarks: true
        )
    )
    {
        yield return reader.ReadToEnd();
    }

    if (!wideFirst)
    {
        yield return Encoding.Unicode.GetString(bytes);
        yield return Encoding.BigEndianUnicode.GetString(bytes);
    }

    if (!System.Text.Unicode.Utf8.IsValid(bytes))
    {
        yield return Encoding.Latin1.GetString(bytes);
        yield return windows1252.GetString(bytes);
    }
}

// The lines of a text, split as a reader splits them: at a line feed, a carriage return or both.
static IEnumerable<string> Lines(string text)
{
    using var reader = new StringReader(text);
    string? line;
    while ((line = reader.ReadLine()) is not null)
    {
        yield return line;
    }
}

// A line is a hit as it is, and with its NUL bytes removed, so a NUL byte inside a term (forbidden\0term) cannot hide it.
static bool IsHit(Regex regex, string line) =>
    regex.IsMatch(line)
    || (
        line.Contains('\0', StringComparison.Ordinal)
        && regex.IsMatch(line.Replace("\0", "", StringComparison.Ordinal))
    );

// The package ids a tracked file names, with the file and line, or the problem that stops the gate from reading a reference
static IEnumerable<(string File, int Line, string Id, string? Problem)> References(
    string name,
    HashSet<string> tracked,
    HashSet<string> scanned,
    bool importedAsProject = false
)
{
    // A file is read in one mode: as the file its name says, or, when a project imports it, as a project (a file named
    // packages.config or *.nuspec that a project imports is read as the project MSBuild reads).
    if (!scanned.Add(importedAsProject ? name + "\0project" : name))
    {
        return [];
    }

    string text;
    try
    {
        text = File.ReadAllText(name);
    }
    catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
    {
        return [(name, 1, "", $"could not be read: {exception.Message}")];
    }

    if (importedAsProject || IsProjectFile(name))
    {
        return XmlReferences(name, text, importedAsProject, tracked, scanned);
    }

    if (IsJsonKeyFile(name))
    {
        return JsonKeys(text).Select(item => (name, item.Line, item.Id, item.Problem));
    }

    if (
        NameIs(name, "packages.config")
        || name.EndsWith(".nuspec", StringComparison.OrdinalIgnoreCase)
    )
    {
        return XmlReferences(name, text, importedAsProject: false, tracked, scanned);
    }

    // A file-based app: `#:package Id@version` and `#:sdk Id@version`
    return Regex
        .Matches(
            text,
            @"^[ \t]*#:[ \t]*(?:package|sdk)[ \t]+(?<id>[^\s@]+)",
            RegexOptions.Multiline | RegexOptions.IgnoreCase | RegexOptions.CultureInvariant
        )
        .Select(match =>
            Unescape(match.Groups["id"].Value) is { } id
                ? (name, LineOf(text, match.Groups["id"].Index), id, (string?)null)
                : (
                    name,
                    LineOf(text, match.Groups["id"].Index),
                    "",
                    (string?)
                        $"package id '{match.Groups["id"].Value}' names a property, an item or a metadata reference: packages cannot be checked"
                )
        );
}

// Every key of the file, its escapes decoded as the tools decode them: the resolved packages and the dependencies of each,
// the tools of a manifest, the SDKs of global.json. A file that is not JSON cannot be checked.
static IEnumerable<(int Line, string Id, string? Problem)> JsonKeys(string text)
{
    var bytes = System.Text.Encoding.UTF8.GetBytes(text);
    var found = new List<(int Line, string Id, string? Problem)>();
    try
    {
        var reader = new System.Text.Json.Utf8JsonReader(
            bytes,
            new System.Text.Json.JsonReaderOptions
            {
                CommentHandling = System.Text.Json.JsonCommentHandling.Skip,
                AllowTrailingCommas = true,
            }
        );
        while (reader.Read())
        {
            if (reader.TokenType == System.Text.Json.JsonTokenType.PropertyName)
            {
                var line = bytes.AsSpan(0, (int)reader.TokenStartIndex).Count((byte)'\n') + 1;
                found.Add((line, reader.GetString()!, null));
            }
        }
    }
    catch (Exception exception)
        when (exception is System.Text.Json.JsonException or InvalidOperationException)
    {
        found.Add(
            (1, "", $"could not be read as JSON, packages cannot be checked: {exception.Message}")
        );
    }

    return found;
}

static IEnumerable<(string File, int Line, string Id, string? Problem)> XmlReferences(
    string name,
    string text,
    bool importedAsProject,
    HashSet<string> tracked,
    HashSet<string> scanned
)
{
    XDocument document;
    try
    {
        // A DTD is never part of these files, and the reader resolves none: an entity could hide an id from the gate.
        using var reader = XmlReader.Create(
            new StringReader(text),
            new XmlReaderSettings { DtdProcessing = DtdProcessing.Prohibit, XmlResolver = null }
        );
        document = XDocument.Load(reader, LoadOptions.SetLineInfo);
    }
    catch (XmlException exception)
    {
        return [(name, exception.LineNumber, "", $"could not be read as XML: {exception.Message}")];
    }

    if (!importedAsProject && !IsProjectFile(name))
    {
        // packages.config names a package by the id of a package element; a nuspec by the id of a dependency, which ships
        // to the consumers of the package.
        var element = NameIs(name, "packages.config") ? "package" : "dependency";
        var nuspec = element == "dependency";
        return document
            .Descendants()
            .Where(candidate => Is(candidate.Name, element))
            .SelectMany(candidate =>
                candidate
                    .Attributes()
                    .Where(attribute => Is(attribute.Name, "id"))
                    .Select(attribute =>
                        nuspec && attribute.Value.Contains('$', StringComparison.Ordinal)
                            // a token ($id$) that `dotnet pack -p:NuspecProperties` fills in
                            ? (
                                name,
                                ((IXmlLineInfo)attribute).LineNumber,
                                "",
                                (string?)
                                    $"dependency id '{attribute.Value}' is a token: packages cannot be checked"
                            )
                            : (
                                name,
                                ((IXmlLineInfo)attribute).LineNumber,
                                attribute.Value.Trim(),
                                (string?)null
                            )
                    )
            )
            .ToList();
    }

    return ProjectReferences(name, document, tracked, scanned).ToList();
}

static IEnumerable<(string File, int Line, string Id, string? Problem)> ProjectReferences(
    string name,
    XDocument document,
    HashSet<string> tracked,
    HashSet<string> scanned
)
{
    string[] items =
    [
        "PackageReference",
        "PackageVersion",
        "GlobalPackageReference",
        "PackageDownload",
        "DotNetCliToolReference",
    ];
    foreach (var element in document.Descendants())
    {
        var isItem = items.Any(item => Is(element.Name, item));
        foreach (var attribute in element.Attributes())
        {
            // An item names its package in Include or Update. An SDK is a package too: the Sdk attribute of any element
            // (Project, Import) and the Name of an Sdk element, written Id/version in a ';' list.
            var package = isItem && (Is(attribute.Name, "Include") || Is(attribute.Name, "Update"));
            var sdk =
                Is(attribute.Name, "Sdk")
                || (Is(element.Name, "Sdk") && Is(attribute.Name, "Name"));
            if (!package && !sdk)
            {
                continue;
            }

            var attributeLine = ((IXmlLineInfo)attribute).LineNumber;
            var value = Unescape(attribute.Value);
            if (value is null)
            {
                yield return (
                    name,
                    attributeLine,
                    "",
                    $"package id '{attribute.Value}' names a property, an item or a metadata reference: packages cannot be checked"
                );
                continue;
            }

            foreach (
                var id in value.Split(
                    ';',
                    StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries
                )
            )
            {
                yield return (name, attributeLine, sdk ? id.Split('/')[0] : id, null);
            }
        }

        // A project reference names a file MSBuild loads as a project, whatever its extension, and restore takes its packages.
        if (Is(element.Name, "ProjectReference") && element.Attribute("Include") is { } include)
        {
            var referenceLine = ((IXmlLineInfo)include).LineNumber;
            foreach (
                var found in ImportedReferences(
                    name,
                    include.Value,
                    referenceLine,
                    tracked,
                    scanned,
                    projectReference: true
                )
            )
            {
                yield return found;
            }
        }

        // A file that another extension carries and a project imports is read as a project file too.
        if (Is(element.Name, "Import") && element.Attribute("Project") is { } import)
        {
            var line = ((IXmlLineInfo)import).LineNumber;
            foreach (
                var reference in ImportedReferences(name, import.Value, line, tracked, scanned)
            )
            {
                yield return reference;
            }
        }
    }
}

// The references of the files an Import names. MSBuild splits the text on ';', and each item is read relative to the importing
// file, with $(MSBuildThisFileDirectory) as that file's folder. An item that is one tracked file is read (a project file by the
// scan itself). What else it can be is let through only when it is exactly the form this repository uses to find the
// Directory.Build.props above a folder, or a literal path that ends in a project extension; anything else (a wildcard, a
// property, a function, a rooted path, a path that leaves the repository, a file that is not tracked) cannot be read, and is
// an error. A project reference is read the same way, and an item that ends in a project extension is let through.
static IEnumerable<(string File, int Line, string Id, string? Problem)> ImportedReferences(
    string name,
    string project,
    int line,
    HashSet<string> tracked,
    HashSet<string> scanned,
    bool projectReference = false
)
{
    var directory = (Path.GetDirectoryName(name) ?? "").Replace('\\', '/');
    foreach (
        var item in project.Split(
            ';',
            StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries
        )
    )
    {
        var target = Unescape(
            item.Replace("$(MSBuildThisFileDirectory)", "", StringComparison.OrdinalIgnoreCase)
        );
        // A rooted path is no path inside the repository: it is not read as one relative to the importing file, which would
        // read a decoy.
        var resolved =
            target is null || IsRooted(target)
                ? null
                : Normalize(directory.Length == 0 ? target : directory + "/" + target);
        if (resolved is null || !tracked.Contains(resolved) || !File.Exists(resolved))
        {
            if (!IsReadableImport(item) && !(projectReference && IsProjectPath(item)))
            {
                yield return (
                    name,
                    line,
                    "",
                    $"import '{item}' names a file that is not one tracked file: its packages cannot be checked"
                );
            }

            continue;
        }

        if (IsProjectFile(resolved))
        {
            // read by the main loop on its own
            continue;
        }

        foreach (var reference in References(resolved, tracked, scanned, importedAsProject: true))
        {
            yield return reference;
        }
    }
}

static bool IsRooted(string path) =>
    (path.Length > 0 && path[0] is '/' or '\\') || Regex.IsMatch(path, "^[A-Za-z]:");

// A path that ends in a project extension names a file the scan reads when it is tracked, whatever the folder in front of it.
static bool IsProjectPath(string path) =>
    Regex.IsMatch(
        path,
        @"\.(csproj|fsproj|vbproj|vcxproj|wixproj|sqlproj|proj|projitems|props|targets|user)$",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant
    );

// An import item the main loop reads whatever it resolves to: a literal path that ends in a project extension, or the search
// for Directory.Build.props above the importing folder that the repository's own projects use.
static bool IsReadableImport(string item) =>
    Regex.IsMatch(
        item,
        @"^[^$@%*?]*\.(csproj|fsproj|vbproj|vcxproj|wixproj|sqlproj|proj|projitems|props|targets|user)$",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant
    )
    || Regex.IsMatch(
        item,
        @"^\$\(\[MSBuild\]::GetPathOfFileAbove\('[A-Za-z0-9._-]+\.(props|targets)', '\$\(MSBuildThisFileDirectory\)[^'$@%()*?;]*'\)\)$",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant
    );

// The path as the tracked file list spells it: forward slashes, no '.' or '..' segments; null when it leaves the repository
static string? Normalize(string path)
{
    var parts = new List<string>();
    foreach (var segment in path.Replace('\\', '/').Split('/'))
    {
        if (segment is "" or ".")
        {
            continue;
        }

        if (segment == "..")
        {
            if (parts.Count == 0)
            {
                return null;
            }

            parts.RemoveAt(parts.Count - 1);
            continue;
        }

        parts.Add(segment);
    }

    return string.Join('/', parts);
}

// The value with each %XX escape decoded as MSBuild decodes it; null when a property, an item or a metadata reference is left
static string? Unescape(string value)
{
    value = Regex.Replace(
        value,
        "%(?<hex>[0-9A-Fa-f]{2})",
        match => ((char)Convert.ToInt32(match.Groups["hex"].Value, 16)).ToString()
    );
    return
        value.Contains("$(", StringComparison.Ordinal)
        || value.Contains("@(", StringComparison.Ordinal)
        || value.Contains("%(", StringComparison.Ordinal)
        ? null
        : value;
}

// An element or attribute name in any letter case, in any namespace
static bool Is(XName name, string expected) =>
    string.Equals(name.LocalName, expected, StringComparison.OrdinalIgnoreCase);

static int LineOf(string text, int index) => text.AsSpan(0, index).Count('\n') + 1;
