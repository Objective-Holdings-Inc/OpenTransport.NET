// Copyright (c) 2026 Objective Holdings Inc.
// SPDX-License-Identifier: LicenseRef-Objective-Holdings-SAL-1.0
// Source-available, not open source. Use is subject to LICENSE.md in the repository root.
using System;
using System.IO;
using OpenTransport.Serialization.Tests;
using TUnit.Core;

namespace OpenTransport.ClientGenerator.Tests;

/// <summary>
/// <see cref="Workspace.DeleteTempFolder"/> on read-only files. On Windows a recursive delete cannot remove a read-only
/// file, so <see cref="ADeletedFolderHoldsNoReadOnlyFileBack"/> fails there without the helper; on Linux a read-only
/// file does not block a delete, so it passes with and without it.
/// </summary>
internal sealed class TempFolderTests
{
    [Test]
    public void ADeletedFolderHoldsNoReadOnlyFileBack()
    {
        var folder = Workspace.TempFolder("readonly");
        var nested = Path.Combine(folder, "objects", "ab");
        _ = Directory.CreateDirectory(nested);
        var file = Path.Combine(nested, "0123");
        File.WriteAllText(file, "loose object");
        File.SetAttributes(file, FileAttributes.ReadOnly);

        Workspace.DeleteTempFolder(folder);

        Expect.That(!Directory.Exists(folder), $"{folder} is still there");
    }

    [Test]
    public void AFolderOutsideTheTempRootIsRefused()
    {
        var outside = Path.Combine(
            Path.GetTempPath(),
            "ot-outside-" + Guid.NewGuid().ToString("N")
        );
        _ = Directory.CreateDirectory(outside);
        try
        {
            Expect.That(Refuses(outside), "a folder outside the temp root was accepted");
            Expect.That(Directory.Exists(outside), "the refused folder was deleted");
            Expect.That(Refuses(Workspace.TempRoot()), "the temp root itself was accepted");
        }
        finally
        {
            Directory.Delete(outside, recursive: true);
        }
    }

    [Test]
    public void ABodyFailureIsNotHiddenByTheCleanup()
    {
        string? folder = null;
        var thrown = Record(() =>
            Workspace.WithTempFolder(
                "failing",
                f =>
                {
                    folder = f;
                    throw new InvalidOperationException("the body failed");
                }
            )
        );

        Expect.That(
            thrown is InvalidOperationException && thrown.Message == "the body failed",
            thrown?.ToString() ?? "nothing was thrown"
        );
        Expect.That(folder is not null && !Directory.Exists(folder), "the folder was not deleted");
    }

    private static bool Refuses(string folder)
    {
        try
        {
            Workspace.DeleteTempFolder(folder);
        }
        catch (ArgumentException)
        {
            return true;
        }

        return false;
    }

    private static InvalidOperationException? Record(Action action)
    {
        try
        {
            action();
        }
        catch (InvalidOperationException failure)
        {
            return failure;
        }

        return null;
    }
}
