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

    /// <summary>The most text one run writes: with the nesting limit of the catalog, only a hostile catalog comes near.</summary>
    public const long MAX_OUTPUT_CHARACTERS = 64L * 1024 * 1024;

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
                            $"{MANIFEST} lists {string.Join(", ", foreign.Select(n => "'" + n + "'"))}, which is not a plain <Name>.g.cs file name of this folder; the manifest was edited, so nothing is removed or written"
                        ),
                    ]
                );
            }

            previous = manifest;
        }

        var write = new List<GeneratedFile>();
        var unchanged = 0;
        foreach (var file in all)
        {
            var path = Path.GetFullPath(Path.Combine(root, file.Name));
            if (!path.StartsWith(root + Path.DirectorySeparatorChar, StringComparison.Ordinal))
            {
                findings.Add(Unsafe($"{file.Name} would be written outside the output folder"));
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
                else if (File.ReadAllBytes(path).AsSpan().SequenceEqual(Bytes(file.Text)))
                {
                    unchanged++;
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
        var remove = previous
            .Where(name => !current.Contains(name) && IsOurs(Path.Combine(root, name)))
            .Order(StringComparer.Ordinal)
            .ToList();
        return findings.Count > 0
            ? (null, CatalogShape.Sort(findings))
            : (new OutputPlan(write, unchanged, remove), []);
    }

    /// <summary>Writes what the plan says: the changed files, then the removals.</summary>
    public static void Apply(string folder, OutputPlan plan)
    {
        _ = Directory.CreateDirectory(folder);
        foreach (var file in plan.ToWrite)
        {
            File.WriteAllBytes(Path.Combine(folder, file.Name), Bytes(file.Text));
        }

        foreach (var name in plan.ToRemove)
        {
            File.Delete(Path.Combine(folder, name));
        }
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
    /// A name the manifest may list: a plain file name that ends in <c>.g.cs</c>, with no separator, no <c>..</c>, no drive and
    /// no character a file name cannot hold. A manifest is a file in a repository that people and merges edit, so an entry
    /// is never trusted to be a path.
    /// </summary>
    private static bool IsFileNameOfThisFolder(string name) =>
        name.EndsWith(".g.cs", StringComparison.Ordinal)
        && name.Length > ".g.cs".Length
        && name != "."
        && name != ".."
        && name.IndexOfAny(Path.GetInvalidFileNameChars()) < 0
        && name.IndexOfAny(['/', '\\', ':']) < 0
        && !Path.IsPathRooted(name)
        && Path.GetFileName(name) == name;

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
