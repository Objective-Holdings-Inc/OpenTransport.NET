// Copyright (c) 2026 Objective Holdings Inc.
// SPDX-License-Identifier: LicenseRef-Objective-Holdings-SAL-1.0
// Source-available, not open source. Use is subject to LICENSE.md in the repository root.
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using OpenTransport.ClientGenerator.Catalog;
using OpenTransport.ClientGenerator.Config;
using OpenTransport.ClientGenerator.Emit;
using OpenTransport.Serialization.Tests;

namespace OpenTransport.ClientGenerator.Tests;

/// <summary>Where the tests find the repository, the spec repository and the catalogs, and how they run the generator.</summary>
internal static class Workspace
{
    /// <summary>The repository root: the folder with <c>OpenTransport.NET.slnx</c> above the test binaries.</summary>
    internal static string Root()
    {
        for (
            var folder = new DirectoryInfo(AppContext.BaseDirectory);
            folder is not null;
            folder = folder.Parent
        )
        {
            if (File.Exists(Path.Combine(folder.FullName, "OpenTransport.NET.slnx")))
            {
                return folder.FullName;
            }
        }

        throw new InvalidOperationException(
            "No OpenTransport.NET.slnx above " + AppContext.BaseDirectory
        );
    }

    /// <summary>The built <c>opentransport-gen</c> of this tree, in the configuration this test run was built in.</summary>
    internal static string ToolDll()
    {
        var configuration = new DirectoryInfo(
            AppContext.BaseDirectory.TrimEnd(Path.DirectorySeparatorChar)
        )
            .Parent!
            .Name;
        var dll = Path.Combine(
            Root(),
            "src",
            "OpenTransport.ClientGenerator",
            "bin",
            configuration,
            "net11.0",
            "OpenTransport.ClientGenerator.dll"
        );
        Expect.That(File.Exists(dll), "the tool is not built: " + dll);
        return dll;
    }

    /// <summary>A catalog of the spec repository, <c>conformance/catalog/&lt;name&gt;.catalog.json</c>.</summary>
    internal static byte[] SpecCatalog(string name) =>
        File.ReadAllBytes(
            Path.Combine(SpecLocator.Find(), "conformance", "catalog", name + ".catalog.json")
        );

    /// <summary>A catalog for the generator: the golden one of this project, or one of the spec repository.</summary>
    internal static byte[] GeneratorCatalog(string name) =>
        name == "notes" ? GoldenCatalog(name) : SpecCatalog(name);

    /// <summary>A catalog that lives in this project, below <c>Golden</c>.</summary>
    internal static byte[] GoldenCatalog(string name) =>
        File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, "Golden", name + ".catalog.json"));

    /// <summary>The findings (code and pointer) the reader reports for a catalog text, with services ignored.</summary>
    internal static IReadOnlyList<(string Code, string Path)> Findings(string catalog) =>
        [
            .. CatalogReader
                .Read(Encoding.UTF8.GetBytes(catalog), ServicesMode.Ignored)
                .Findings.Select(f => (f.Code, f.Path)),
        ];

    /// <summary>Reads a catalog and fails the test when it is refused.</summary>
    internal static CatalogModel Accept(byte[] catalog)
    {
        var result = CatalogReader.Read(catalog, ServicesMode.Ignored);
        Expect.That(
            result.Model is not null,
            "the catalog is refused: "
                + string.Join("; ", result.Findings.Select(f => f.Code + " " + f.Path))
        );
        return result.Model!;
    }

    /// <summary>The generated files of a catalog, with a namespace and the default layout and visibility.</summary>
    internal static IReadOnlyList<GeneratedFile> Generate(
        byte[] catalog,
        string ns = "Acme.Contracts",
        Layout layout = Layout.FilePerType,
        bool publicTypes = true
    ) =>
        DtoEmitter.Emit(
            Accept(catalog),
            new GeneratorConfig(
                "catalog.json",
                "out",
                ns,
                layout,
                publicTypes,
                ServicesMode.Ignored
            ),
            new SizeBudget(long.MaxValue)
        );

    /// <summary>The generated files of a catalog whose services are validated and emitted.</summary>
    internal static IReadOnlyList<GeneratedFile> GenerateServices(
        byte[] catalog,
        string ns = "Acme.Contracts",
        Layout layout = Layout.FilePerType,
        bool publicTypes = true
    )
    {
        var result = CatalogReader.Read(catalog);
        Expect.That(
            result.Model is not null,
            "the catalog is refused: "
                + string.Join("; ", result.Findings.Select(f => f.Code + " " + f.Path))
        );
        var emitFindings = ServiceEmitter.Findings(result.Model!);
        Expect.That(
            emitFindings.Count == 0,
            "the generator refused: "
                + string.Join(
                    "; ",
                    emitFindings.Select(f => f.Code + " " + f.Path + " " + f.Message)
                )
        );
        return DtoEmitter.Emit(
            result.Model!,
            new GeneratorConfig(
                "catalog.json",
                "out",
                ns,
                layout,
                publicTypes,
                ServicesMode.Generate
            ),
            new SizeBudget(long.MaxValue)
        );
    }

    /// <summary>A new empty folder inside the repository (below <c>artifacts</c>, which git ignores), removed by the caller.</summary>
    internal static string TempFolder(string purpose)
    {
        var folder = Path.Combine(
            Root(),
            "artifacts",
            "s7-tests",
            purpose + "-" + Guid.NewGuid().ToString("N")
        );
        _ = Directory.CreateDirectory(folder);
        return folder;
    }

    /// <summary>The folder every <see cref="TempFolder"/> is made under.</summary>
    internal static string TempRoot() =>
        Path.GetFullPath(Path.Combine(Root(), "artifacts", "s7-tests"));

    /// <summary>
    /// Deletes a folder made by <see cref="TempFolder"/>, including read-only files such as the loose objects git writes
    /// (a recursive delete cannot remove them on Windows). Only a folder under <see cref="TempRoot"/> is accepted; the
    /// read-only flag is cleared on the files and folders found there, and a link or junction is neither followed nor
    /// touched. A file that still cannot be deleted throws.
    /// </summary>
    internal static void DeleteTempFolder(string folder)
    {
        var full = Path.GetFullPath(folder);
        var prefix = TempRoot() + Path.DirectorySeparatorChar;
        var comparison = OperatingSystem.IsWindows()
            ? StringComparison.OrdinalIgnoreCase
            : StringComparison.Ordinal;
        if (full.Length <= prefix.Length || !full.StartsWith(prefix, comparison))
        {
            throw new ArgumentException(
                $"'{full}' is not a folder under the test temp root '{prefix}'.",
                nameof(folder)
            );
        }

        if (new DirectoryInfo(full).Attributes.HasFlag(FileAttributes.ReparsePoint))
        {
            throw new ArgumentException($"'{full}' is a link, not a folder.", nameof(folder));
        }

        var options = new EnumerationOptions
        {
            RecurseSubdirectories = true,
            AttributesToSkip = FileAttributes.ReparsePoint,
            IgnoreInaccessible = false,
        };
        foreach (var entry in new DirectoryInfo(full).EnumerateFileSystemInfos("*", options))
        {
            if (entry.Attributes.HasFlag(FileAttributes.ReadOnly))
            {
                entry.Attributes &= ~FileAttributes.ReadOnly;
            }
        }

        Directory.Delete(full, recursive: true);
    }

    /// <summary>
    /// Runs <paramref name="body"/> in a new temp folder and deletes the folder afterwards. A failed body and a failed
    /// delete are both reported: the delete's failure never hides the body's.
    /// </summary>
    internal static void WithTempFolder(string purpose, Action<string> body)
    {
        var folder = TempFolder(purpose);
        try
        {
            body(folder);
        }
        catch (Exception failure)
        {
            try
            {
                DeleteTempFolder(folder);
            }
            catch (Exception cleanup)
            {
                throw new AggregateException(
                    $"The test failed, and deleting its folder '{folder}' failed as well.",
                    failure,
                    cleanup
                );
            }

            throw;
        }

        try
        {
            DeleteTempFolder(folder);
        }
        catch (Exception cleanup)
        {
            throw new InvalidOperationException(
                $"The test body passed; deleting its folder '{folder}' failed: {cleanup.Message}",
                cleanup
            );
        }
    }

    internal static string Text(byte[] utf8) => Encoding.UTF8.GetString(utf8);
}
