// Copyright (c) 2026 Objective Holdings Inc.
// SPDX-License-Identifier: LicenseRef-Objective-Holdings-SAL-1.0
// Source-available, not open source. Use is subject to LICENSE.md in the repository root.
using System;
using System.IO;
using OpenTransport.OpenApi;
using OpenTransport.Serialization.Tests;
using TUnit.Core;

namespace OpenTransport.OpenApi.Tests;

internal sealed class PathConfineTests
{
    [Test]
    public void ARelativePathInsideTheProjectResolves()
    {
        var folder = Workspace.TempFolder("confine-ok");
        try
        {
            var resolved = DocumentPath.Resolve(folder, "wwwroot/help/v1/openapi.json");
            Expect.That(
                resolved == Path.GetFullPath(Path.Combine(folder, "wwwroot/help/v1/openapi.json")),
                resolved
            );
            Expect.That(
                DocumentPath.Refusal(folder, "wwwroot/help/v1/openapi.json") is null,
                "refused"
            );
        }
        finally
        {
            Directory.Delete(folder, recursive: true);
        }
    }

    [Test]
    public void AParentEscapeIsRefused()
    {
        var folder = Workspace.TempFolder("confine-escape");
        try
        {
            var refused = DocumentPath.Refusal(folder, "../outside.json");
            Expect.That(refused == "escapes the project directory", refused ?? "null");
        }
        finally
        {
            Directory.Delete(folder, recursive: true);
        }
    }

    [Test]
    public void AnAbsolutePathOutsideTheProjectIsRefused()
    {
        var folder = Workspace.TempFolder("confine-abs");
        try
        {
            var refused = DocumentPath.Refusal(folder, "/etc/passwd");
            Expect.That(refused == "escapes the project directory", refused ?? "null");
        }
        finally
        {
            Directory.Delete(folder, recursive: true);
        }
    }

    [Test]
    public void ATrailingSlashOnTheProjectRootDoesNotEscapeAnInsidePath()
    {
        var folder = Workspace.TempFolder("confine-slash");
        try
        {
            var withSlash =
                folder.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)
                + Path.DirectorySeparatorChar;
            Expect.That(
                DocumentPath.Refusal(withSlash, "wwwroot/help/v1/openapi.json") is null,
                DocumentPath.Refusal(withSlash, "wwwroot/help/v1/openapi.json") ?? "null"
            );
            Expect.That(
                DocumentPath.Inside(
                    withSlash,
                    Path.GetFullPath(Path.Combine(folder, "catalog.json"))
                ),
                "inside"
            );
        }
        finally
        {
            Directory.Delete(folder, recursive: true);
        }
    }

    [Test]
    public void WindowsComparisonIgnoresCaseAndAcceptsTheAltSeparator()
    {
        if (!OperatingSystem.IsWindows())
        {
            return;
        }

        var folder = Workspace.TempFolder("confine-win");
        try
        {
            var mixed = folder.ToUpperInvariant();
            Expect.That(
                DocumentPath.Refusal(mixed, "openapi.json") is null,
                DocumentPath.Refusal(mixed, "openapi.json") ?? "null"
            );
            var alt = folder.TrimEnd('\\', '/') + '/' + "openapi.json";
            Expect.That(DocumentPath.Inside(folder, Path.GetFullPath(alt)), "alt separator");
        }
        finally
        {
            Directory.Delete(folder, recursive: true);
        }
    }

    [Test]
    public void AFolderWhereTheFileShouldBeIsRefused()
    {
        var folder = Workspace.TempFolder("confine-dir");
        try
        {
            var target = Path.Combine(folder, "openapi.json");
            _ = Directory.CreateDirectory(target);
            Expect.That(DocumentPath.UnsafeFile(target) == "is a folder", "folder");
        }
        finally
        {
            Directory.Delete(folder, recursive: true);
        }
    }

    [Test]
    public void AnAncestorDirectorySymbolicLinkIsRefused()
    {
        if (OperatingSystem.IsWindows())
        {
            return;
        }

        var folder = Workspace.TempFolder("confine-ancestor-link");
        try
        {
            var link = Path.Combine(folder, "rootlink");
            _ = Directory.CreateSymbolicLink(link, "/");
            var refused = DocumentPath.Refusal(folder, "rootlink/tmp/pwned-openapi.json");
            Expect.That(refused == "is in a folder that is a symbolic link", refused ?? "null");
        }
        finally
        {
            Directory.Delete(folder, recursive: true);
        }
    }

    [Test]
    public void WriteIsAtomicAndASecondIdenticalWriteLeavesTheFile()
    {
        var folder = Workspace.TempFolder("confine-write");
        try
        {
            var path = Path.Combine(folder, "a", "openapi.json");
            var bytes = "{\n  \"ok\": true\n}"u8.ToArray();
            Expect.That(DocumentPath.Write(path, bytes), "first write");
            var time = File.GetLastWriteTimeUtc(path);
            Expect.That(!DocumentPath.Write(path, bytes), "second write");
            Expect.That(File.GetLastWriteTimeUtc(path) == time, "touched");
        }
        finally
        {
            Directory.Delete(folder, recursive: true);
        }
    }
}
