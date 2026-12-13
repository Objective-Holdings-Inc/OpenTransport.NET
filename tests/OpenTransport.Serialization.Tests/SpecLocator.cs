// Copyright (c) 2026 Objective Holdings Inc.
// SPDX-License-Identifier: LicenseRef-Objective-Holdings-SAL-1.0
// Source-available, not open source. Use is subject to LICENSE.md in the repository root.
using System;
using System.Collections.Generic;
using System.IO;

namespace OpenTransport.Serialization.Tests;

/// <summary>
/// Finds the spec repository that holds the shared vectors: the <c>OPENTRANSPORT_SPEC</c> environment variable,
/// else the folder <c>OpenTransport</c> beside the repository root (searched upward from the root, so a git
/// worktree under <c>.worktrees</c> finds it too). When none exists the failure names every path it tried; the
/// vectors are never skipped silently.
/// </summary>
internal static class SpecLocator
{
    internal const string ENVIRONMENT_VARIABLE = "OPENTRANSPORT_SPEC";

    /// <summary>
    /// The spec repository, checked once against <c>build/spec-pin.txt</c> (<see cref="SpecPin"/>): a spec checkout at
    /// another commit, or with edited files, fails here, so every test that reads the spec gets the pin message.
    /// </summary>
    internal static string Find()
    {
        var spec = Locate();
        SpecPin.AssertVerified(spec);
        return spec;
    }

    private static string Locate()
    {
        var tried = new List<string>();
        var configured = Environment.GetEnvironmentVariable(ENVIRONMENT_VARIABLE);
        if (!string.IsNullOrWhiteSpace(configured))
        {
            tried.Add(configured);
            if (IsSpec(configured))
            {
                return configured;
            }

            throw NotFound(tried, $"{ENVIRONMENT_VARIABLE} is set but is not a spec repository");
        }

        var root = RepositoryRoot();
        for (var folder = Directory.GetParent(root); folder is not null; folder = folder.Parent)
        {
            var candidate = Path.Combine(folder.FullName, "OpenTransport");
            tried.Add(candidate);
            if (IsSpec(candidate))
            {
                return candidate;
            }
        }

        throw NotFound(tried, $"{ENVIRONMENT_VARIABLE} is not set");
    }

    private static string RepositoryRoot()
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
            $"No OpenTransport.NET.slnx above {AppContext.BaseDirectory}; set {ENVIRONMENT_VARIABLE} to the spec repository."
        );
    }

    private static bool IsSpec(string folder) =>
        File.Exists(Path.Combine(folder, "vectors", "manifest.json"));

    private static InvalidOperationException NotFound(List<string> tried, string why) =>
        new(
            $"The spec repository was not found ({why}). Tried: {string.Join(", ", tried)}. Set {ENVIRONMENT_VARIABLE} to its path."
        );
}
