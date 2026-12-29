// Copyright (c) 2026 Objective Holdings Inc.
// SPDX-License-Identifier: LicenseRef-Objective-Holdings-SAL-1.0
// Source-available, not open source. Use is subject to LICENSE.md in the repository root.
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using OpenTransport.ClientGenerator.Catalog;
using OpenTransport.ClientGenerator.Json;

namespace OpenTransport.ClientGenerator.Emit;

/// <summary>What a run would do to the output folder.</summary>
internal sealed record OutputPlan(
    IReadOnlyList<GeneratedFile> ToWrite,
    int Unchanged,
    IReadOnlyList<string> ToRemove
)
{
    /// <summary>True when the folder is already what the run would write.</summary>
    public bool IsCurrent => ToWrite.Count == 0 && ToRemove.Count == 0;
}

/// <summary>
/// The output folder: which files a run writes, which it removes, and the refusals that keep it from writing anywhere but
/// there. The folder keeps a manifest of what a run wrote; a run removes only the files that its own manifest lists and that
/// still carry the marker of this generator, so another config's files, and files of the user, are never touched.
/// </summary>
internal static class OutputFolder
{
    /// <summary>The manifest of a run: the namespace and the files it wrote.</summary>
    public const string MANIFEST = ".opentransport-generated.json";

    /// <summary>The code of a refusal to write: a link, a folder of another run, a manifest that cannot be read.</summary>
    public const string UNSAFE_CODE = "OTG0009";

    /// <summary>The code of output that is stale (<c>check</c>).</summary>
    public const string STALE_CODE = "OTG0008";

    /// <summary>The code of output above the size limit.</summary>
    public const string TOO_LARGE_CODE = "OTG0007";

    /// <summary>
    /// The most characters one run writes and charges for distinct output folders: with the nesting limit of the catalog
    /// and <see cref="FOLDER_BUDGET_COST"/>, only a hostile catalog comes near.
    /// </summary>
    public const long MAX_OUTPUT_CHARACTERS = 64L * 1024 * 1024;

    /// <summary>
    /// Fixed budget charge per distinct output folder created in format 1.1, in addition to its relative path length.
    /// At 256 per folder, a 64 Mi budget caps one run at 262,144 directories (even with short single-letter segments)
    /// while leaving realistic catalogs unaffected.
    /// </summary>
    public const int FOLDER_BUDGET_COST = 256;

    private static readonly UTF8Encoding _utf8 = new(encoderShouldEmitUTF8Identifier: false);

    /// <summary>The bytes of a file as it is written: UTF-8 without a byte-order mark.</summary>
    public static byte[] Bytes(string text) => _utf8.GetBytes(text);

    /// <summary>The manifest file of a run that writes <paramref name="files"/>.</summary>
    public static GeneratedFile ManifestOf(string ns, IReadOnlyList<GeneratedFile> files)
    {
        var text = new StringBuilder("{\n  \"namespace\": ")
            .Append(DtoEmitter.JsonString(ns))
            .Append(",\n  \"files\": [");
        for (var i = 0; i < files.Count; i++)
        {
            _ = text.Append(i == 0 ? "\n    " : ",\n    ")
                .Append(DtoEmitter.JsonString(files[i].Name));
        }

        return new GeneratedFile(MANIFEST, text.Append("\n  ]\n}\n").ToString());
    }

    /// <summary>Plans a run; a finding means nothing may be written.</summary>
    public static (OutputPlan? Plan, IReadOnlyList<Finding> Findings) Plan(
        string folder,
        string ns,
        IReadOnlyList<GeneratedFile> files
    )
    {
        var findings = new List<Finding>();
        var all = files.Append(ManifestOf(ns, files)).ToList();
        var root = Path.GetFullPath(folder);
        if (IsLink(new DirectoryInfo(root)))
        {
            return (
                null,
                [Unsafe($"the output folder {root} is a symbolic link; write to a real folder")]
            );
        }

        IReadOnlyList<string> previous = [];
        var manifestPath = Path.Combine(root, MANIFEST);
        if (File.Exists(manifestPath))
        {
            if (!IsRegularFile(new FileInfo(manifestPath), out var why))
            {
                return (null, [Unsafe($"{MANIFEST} is {why}")]);
            }

            var manifest = ReadManifest(manifestPath, out var manifestNamespace);
            if (manifest is null)
            {
                return (
                    null,
                    [
                        Unsafe(
                            $"{MANIFEST} in the output folder cannot be read; delete it (and the generated files it lists) or choose another folder"
                        ),
                    ]
                );
            }

            if (manifestNamespace != ns)
            {
                return (
                    null,
                    [
                        Unsafe(
                            $"the output folder holds the output of namespace '{manifestNamespace}' (its {MANIFEST}), not '{ns}': one folder per generated namespace"
                        ),
                    ]
                );
            }

            var foreign = manifest.Where(name => !IsFileNameOfThisFolder(name)).ToList();
            if (foreign.Count > 0)
            {
                return (
                    null,
                    [
                        Unsafe(
                            $"{MANIFEST} lists {string.Join(", ", foreign.Select(n => "'" + n + "'"))}, which is not a <Name>.g.cs file of this folder or of a namespace folder below it; the manifest was edited, so nothing is removed or written"
                        ),
                    ]
                );
            }

            previous = manifest;
        }

        var write = new List<GeneratedFile>();
        var unchanged = 0;
        var seenNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var previousFolded = new HashSet<string>(previous, StringComparer.OrdinalIgnoreCase);
        var previousOrdinal = new HashSet<string>(previous, StringComparer.Ordinal);
        var lastFolder = string.Empty;
        string? lastFolderFault = null;
        foreach (var file in all)
        {
            if (!seenNames.Add(file.Name))
            {
                findings.Add(
                    Unsafe($"{file.Name} collides with another output file ignoring case")
                );
                continue;
            }

            if (SegmentFault(file.Name) is { } segmentFault)
            {
                findings.Add(Unsafe(segmentFault));
                continue;
            }

            var path = Path.GetFullPath(Path.Combine(root, file.Name));
            if (!path.StartsWith(root + Path.DirectorySeparatorChar, StringComparison.Ordinal))
            {
                findings.Add(Unsafe($"{file.Name} would be written outside the output folder"));
                continue;
            }

            if (FolderFault(root, file.Name, ref lastFolder, ref lastFolderFault) is { } fault)
            {
                findings.Add(Unsafe(fault));
                continue;
            }

            if (File.Exists(path))
            {
                if (!IsRegularFile(new FileInfo(path), out var why))
                {
                    findings.Add(
                        Unsafe($"{file.Name} in the output folder is {why}; it is not opened")
                    );
                }
                else if (
                    File.ReadAllBytes(path).AsSpan().SequenceEqual(Bytes(file.Text))
                    && !(previousFolded.Contains(file.Name) && !previousOrdinal.Contains(file.Name))
                )
                {
                    unchanged++;
                }
                else if (file.Name != MANIFEST && !IsOurs(path))
                {
                    findings.Add(
                        Unsafe(
                            $"{file.Name} in the output folder was not written by this generator; it is not overwritten"
                        )
                    );
                }
                else
                {
                    write.Add(file);
                }
            }
            else
            {
                write.Add(file);
            }
        }

        var current = all.Select(f => f.Name).ToHashSet(StringComparer.Ordinal);
        var removeFolder = string.Empty;
        string? removeFolderFault = null;
        var remove = previous
            .Order(StringComparer.Ordinal)
            .Where(name =>
                !current.Contains(name)
                && FolderFault(root, name, ref removeFolder, ref removeFolderFault) is null
                && IsOurs(Path.Combine(root, name))
            )
            .ToList();
        return findings.Count > 0
            ? (null, CatalogShape.Sort(findings))
            : (new OutputPlan(write, unchanged, remove), []);
    }

    /// <summary>Writes what the plan says: removals first (for case-only renames on case-insensitive file systems), then writes.</summary>
    public static void Apply(string folder, OutputPlan plan)
    {
        _ = Directory.CreateDirectory(folder);
        foreach (var name in plan.ToRemove)
        {
            File.Delete(Path.Combine(folder, name));
            RemoveEmptyFolders(folder, name);
        }

        foreach (var file in plan.ToWrite)
        {
            var path = Path.Combine(folder, file.Name);
            _ = Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            File.WriteAllBytes(path, Bytes(file.Text));
        }
    }

    /// <summary>Refuses a path segment that is a Windows device name or exceeds 255 UTF-8 bytes.</summary>
    private static string? SegmentFault(string name)
    {
        foreach (var segment in name.Split('/'))
        {
            if (Encoding.UTF8.GetByteCount(segment) > 255)
            {
                return $"{name} has a path segment longer than 255 UTF-8 bytes";
            }

            var dot = segment.IndexOf('.', StringComparison.Ordinal);
            var stem = dot < 0 ? segment : segment[..dot];
            if (ReservedNames.DeviceNames.Contains(stem.ToUpperInvariant()))
            {
                return $"{name} uses reserved device name '{stem}'";
            }
        }

        return null;
    }

    /// <summary>The namespace folders of a removed file that are now empty, the deepest first.</summary>
    private static void RemoveEmptyFolders(string folder, string name)
    {
        for (var at = name.LastIndexOf('/'); at > 0; at = name.LastIndexOf('/', at - 1))
        {
            var directory = Path.Combine(folder, name[..at]);
            if (
                !Directory.Exists(directory)
                || Directory.EnumerateFileSystemEntries(directory).Any()
            )
            {
                return;
            }

            Directory.Delete(directory);
        }
    }

    /// <summary>
    /// Why the namespace folders of <paramref name="name"/> cannot be used: a link, a file, or another run's manifest
    /// stands where one is. Entries arrive sorted, so only the shared prefix with the previous file's folder chain needs
    /// no re-stat (O(1) memory).
    /// </summary>
    private static string? FolderFault(
        string root,
        string name,
        ref string lastFolder,
        ref string? lastFault
    )
    {
        var slash = name.LastIndexOf('/');
        if (slash <= 0)
        {
            return null;
        }

        var folder = name[..slash];
        if (string.Equals(folder, lastFolder, StringComparison.Ordinal))
        {
            return lastFault;
        }

        var start = 0;
        if (lastFault is null && lastFolder.Length > 0)
        {
            var shared = 0;
            var limit = Math.Min(lastFolder.Length, folder.Length);
            while (shared < limit && lastFolder[shared] == folder[shared])
            {
                shared++;
            }

            if (shared == lastFolder.Length && (shared == folder.Length || folder[shared] == '/'))
            {
                start = shared + 1;
            }
            else if (shared > 0)
            {
                var prevSlash = folder.LastIndexOf('/', shared - 1);
                start = prevSlash >= 0 ? prevSlash + 1 : 0;
            }
        }

        string? fault = null;
        for (var pos = start; pos <= folder.Length; )
        {
            var next = folder.IndexOf('/', pos);
            var end = next < 0 ? folder.Length : next;
            var relative = folder[..end];
            var path = Path.Combine(root, relative);
            if (new DirectoryInfo(path).LinkTarget is not null)
            {
                fault =
                    $"{relative} in the output folder is a symbolic link; it is not written through";
                break;
            }

            if (File.Exists(path))
            {
                fault = $"{relative} in the output folder is a file, where a namespace folder goes";
                break;
            }

            if (File.Exists(Path.Combine(path, MANIFEST)))
            {
                fault =
                    $"{relative} in the output folder contains another run's {MANIFEST}; it is not written into";
                break;
            }

            if (next < 0)
            {
                break;
            }

            pos = next + 1;
        }

        lastFolder = folder;
        lastFault = fault;
        return fault;
    }

    private static Finding Unsafe(string message) =>
        new(UNSAFE_CODE, string.Empty, "unsafe-output: " + message);

    private static bool IsLink(FileSystemInfo info) => info.Exists && info.LinkTarget is not null;

    /// <summary>
    /// A file this generator wrote: it is a regular file (see <see cref="IsRegularFile"/>), is no link, and its first line is
    /// the marker. It is never opened before that is known, so a pipe or a device in the folder cannot block the run.
    /// </summary>
    private static bool IsOurs(string path)
    {
        if (!IsRegularFile(new FileInfo(path), out _))
        {
            return false;
        }

        using var reader = new StreamReader(path, Encoding.UTF8);
        return reader.ReadLine()?.StartsWith(DtoEmitter.MARKER, StringComparison.Ordinal) == true;
    }

    /// <summary>
    /// A name the manifest may list: a file that ends in <c>.g.cs</c>, in the output folder or below folders named as the
    /// segments of a namespace (letters and digits), separated by <c>/</c>: no <c>..</c>, no <c>\</c>, no drive, no root
    /// and no character a file name cannot hold. A manifest is a file in a repository that people and merges edit, so an
    /// entry is never trusted to be a path.
    /// </summary>
    private static bool IsFileNameOfThisFolder(string name)
    {
        var segments = name.Split('/');
        var file = segments[^1];
        return segments[..^1].All(s => s.Length > 0 && s.All(char.IsAsciiLetterOrDigit))
            && file.EndsWith(".g.cs", StringComparison.Ordinal)
            && file.Length > ".g.cs".Length
            && file.IndexOfAny(Path.GetInvalidFileNameChars()) < 0
            && file.IndexOfAny(['\\', ':']) < 0;
    }

    /// <summary>
    /// True for a regular file this generator can read without opening anything special: it is no link, no directory, and
    /// it is not empty. A named pipe, a socket and a device report a length of 0 (a generated file starts with the marker
    /// line, so it never does), and opening a pipe for reading blocks until a writer comes; that is judged from the metadata
    /// and never by opening.
    /// </summary>
    private static bool IsRegularFile(FileInfo info, out string why)
    {
        if (info.LinkTarget is not null)
        {
            why = "a symbolic link";
        }
        else if ((info.Attributes & FileAttributes.Directory) != 0)
        {
            why = "a directory";
        }
        else if (info.Length == 0)
        {
            why = "empty or not a regular file (a pipe, a socket or a device)";
        }
        else
        {
            why = string.Empty;
            return true;
        }

        return false;
    }

    private static IReadOnlyList<string>? ReadManifest(string path, out string ns)
    {
        ns = string.Empty;
        if (
            !StrictJson.TryParse(File.ReadAllBytes(path), out var root, out _)
            || root!.Kind != JsonValueKind.Object
        )
        {
            return null;
        }

        var namespaceValue = root.Get("namespace");
        var list = root.Get("files");
        if (
            namespaceValue?.Kind != JsonValueKind.String
            || list?.Kind != JsonValueKind.Array
            || list.Items.Any(i => i.Kind != JsonValueKind.String)
        )
        {
            return null;
        }

        ns = namespaceValue.Text;
        return [.. list.Items.Select(i => i.Text)];
    }
}
