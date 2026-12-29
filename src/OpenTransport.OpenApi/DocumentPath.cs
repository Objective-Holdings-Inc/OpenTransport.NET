// Copyright (c) 2026 Objective Holdings Inc.
// SPDX-License-Identifier: LicenseRef-Objective-Holdings-SAL-1.0
// Source-available, not open source. Use is subject to LICENSE.md in the repository root.
using System;
using System.IO;

namespace OpenTransport.OpenApi;

/// <summary>
/// Project-relative document outputs: a catalog or OpenAPI file must resolve inside the project
/// directory. A <c>..</c> escape, or an absolute path outside the project, is refused. A symbolic
/// link or a folder where the file should be is refused the same way the catalog extract refuses it.
/// </summary>
public static class DocumentPath
{
    /// <summary>
    /// Why <paramref name="output"/> cannot be written under <paramref name="projectDirectory"/>, or
    /// <see langword="null"/> when it can.
    /// </summary>
    public static string? Refusal(string projectDirectory, string output)
    {
        ArgumentException.ThrowIfNullOrEmpty(projectDirectory);
        ArgumentException.ThrowIfNullOrEmpty(output);
        var root = Path.GetFullPath(projectDirectory);
        var full = Path.IsPathRooted(output)
            ? Path.GetFullPath(output)
            : Path.GetFullPath(Path.Combine(root, output));
        if (!Inside(root, full))
        {
            return "escapes the project directory";
        }

        return UnsafeFile(full, root);
    }

    /// <summary>Why <paramref name="fullPath"/> cannot be written as a regular file, or <see langword="null"/> when it can.</summary>
    public static string? UnsafeFile(string fullPath) =>
        UnsafeFile(fullPath, stopAtDirectory: null);

    /// <summary>
    /// Why <paramref name="fullPath"/> cannot be written as a regular file, or <see langword="null"/> when it can.
    /// Every ancestor directory up to <paramref name="stopAtDirectory"/> (or the volume root when that is null) is
    /// refused when it is a symbolic link, so a link under the project cannot redirect a write outside it.
    /// </summary>
    public static string? UnsafeFile(string fullPath, string? stopAtDirectory)
    {
        var full = Path.GetFullPath(fullPath);
        if (Directory.Exists(full))
        {
            return "is a folder";
        }

        if (new FileInfo(full).LinkTarget is not null)
        {
            return "is a symbolic link";
        }

        var comparison = OperatingSystem.IsWindows()
            ? StringComparison.OrdinalIgnoreCase
            : StringComparison.Ordinal;
        var stop = stopAtDirectory is null
            ? null
            : Path.GetFullPath(stopAtDirectory)
                .TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        var folder = new DirectoryInfo(Path.GetDirectoryName(full)!);
        while (true)
        {
            var name = folder.FullName.TrimEnd(
                Path.DirectorySeparatorChar,
                Path.AltDirectorySeparatorChar
            );
            if (stop is not null && name.Equals(stop, comparison))
            {
                break;
            }

            if (folder.Exists && folder.LinkTarget is not null)
            {
                return "is in a folder that is a symbolic link";
            }

            var parent = folder.Parent;
            if (parent is null)
            {
                break;
            }

            folder = parent;
        }

        return null;
    }

    /// <summary>The full path of <paramref name="output"/> under the project, after <see cref="Refusal"/> is null.</summary>
    public static string Resolve(string projectDirectory, string output)
    {
        var refused = Refusal(projectDirectory, output);
        if (refused is not null)
        {
            throw new OpenApiException("unsafe-output", "unsafe-output: " + output + " " + refused);
        }

        var root = Path.GetFullPath(projectDirectory);
        return Path.IsPathRooted(output)
            ? Path.GetFullPath(output)
            : Path.GetFullPath(Path.Combine(root, output));
    }

    /// <summary>
    /// Writes <paramref name="bytes"/> through a temporary file of the same folder that replaces the
    /// target in one step; <see langword="false"/> when the file already held exactly these bytes.
    /// </summary>
    public static bool Write(string path, ReadOnlySpan<byte> bytes)
    {
        if (File.Exists(path) && File.ReadAllBytes(path).AsSpan().SequenceEqual(bytes))
        {
            return false;
        }

        var folder = Path.GetDirectoryName(Path.GetFullPath(path))!;
        _ = Directory.CreateDirectory(folder);
        var temporary = Path.Combine(
            folder,
            Path.GetFileName(path) + "." + Guid.NewGuid().ToString("N") + ".tmp"
        );
        try
        {
            File.WriteAllBytes(temporary, bytes.ToArray());
            File.Move(temporary, path, overwrite: true);
        }
        finally
        {
            File.Delete(temporary);
        }

        return true;
    }

    internal static bool Inside(string root, string full)
    {
        var comparison = OperatingSystem.IsWindows()
            ? StringComparison.OrdinalIgnoreCase
            : StringComparison.Ordinal;
        var trimmed = root.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        return full.Equals(trimmed, comparison)
            || full.StartsWith(trimmed + Path.DirectorySeparatorChar, comparison)
            || (
                Path.AltDirectorySeparatorChar != Path.DirectorySeparatorChar
                && full.StartsWith(trimmed + Path.AltDirectorySeparatorChar, comparison)
            );
    }
}
