// Copyright (c) 2026 Objective Holdings Inc.
// SPDX-License-Identifier: LicenseRef-Objective-Holdings-SAL-1.0
// Source-available, not open source. Use is subject to LICENSE.md in the repository root.
using System;

namespace OpenTransport.Session;

/// <summary>The <c>Hello</c> protocol object: catalog <c>info.version</c> (OT-SES-210).</summary>
public sealed class Hello
{
    /// <summary>Builds a hello.</summary>
    /// <param name="version">The catalog version; it must match <c>^(0|[1-9][0-9]*)\.(0|[1-9][0-9]*)$</c> (OT-SES-111).</param>
    public Hello(string version)
    {
        ArgumentNullException.ThrowIfNull(version);
        Version = version;
    }

    /// <summary>The catalog version.</summary>
    public string Version { get; }

    /// <summary>Whether <see cref="Version"/> matches OT-SES-111.</summary>
    public bool IsVersionWellFormed => CatalogVersion.IsWellFormed(Version);

    /// <summary>The major of a well-formed version, or -1.</summary>
    public int Major => CatalogVersion.Major(Version);
}

/// <summary>The catalog version grammar of OT-SES-111 and the major comparison of OT-SES-210.</summary>
public static class CatalogVersion
{
    /// <summary>Whether <paramref name="version"/> matches <c>^(0|[1-9][0-9]*)\.(0|[1-9][0-9]*)$</c>.</summary>
    /// <param name="version">The candidate.</param>
    /// <returns><see langword="true"/> when the grammar holds.</returns>
    public static bool IsWellFormed(string version)
    {
        ArgumentNullException.ThrowIfNull(version);
        var dot = version.IndexOf('.', StringComparison.Ordinal);
        if (
            dot <= 0
            || dot == version.Length - 1
            || version.IndexOf('.', dot + 1, StringComparison.Ordinal) >= 0
        )
        {
            return false;
        }

        return IsComponent(version.AsSpan(0, dot)) && IsComponent(version.AsSpan(dot + 1));
    }

    /// <summary>The major of a well-formed version, or -1.</summary>
    /// <param name="version">The version.</param>
    /// <returns>The major, or -1 when the grammar does not hold.</returns>
    public static int Major(string version)
    {
        if (!IsWellFormed(version))
        {
            return -1;
        }

        var dot = version.IndexOf('.', StringComparison.Ordinal);
        return int.Parse(version.AsSpan(0, dot), System.Globalization.CultureInfo.InvariantCulture);
    }

    private static bool IsComponent(ReadOnlySpan<char> text)
    {
        if (text.Length == 0)
        {
            return false;
        }

        if (text[0] == '0')
        {
            return text.Length == 1;
        }

        foreach (var c in text)
        {
            if (c is < '0' or > '9')
            {
                return false;
            }
        }

        return true;
    }
}
