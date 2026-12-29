// Copyright (c) 2026 Objective Holdings Inc.
// SPDX-License-Identifier: LicenseRef-Objective-Holdings-SAL-1.0
// Source-available, not open source. Use is subject to LICENSE.md in the repository root.
using System;
using System.IO;
using System.Threading.Tasks;
using TUnit.Core;

namespace OpenTransport.Session.WebTransport.Tests;

/// <summary>
/// PackAll default output is checkout-relative. A pack in one worktree does not overwrite another.
/// </summary>
internal sealed class PackAllPathTests
{
    [Test]
    public async Task DefaultOutputIsCheckoutRelativeArtifactsPackages()
    {
        var repo = FindRepo();
        var source = await File.ReadAllTextAsync(Path.Combine(repo, "Scripts", "PackAll.cs"))
            .Bound()
            .ConfigureAwait(false);
        Expect.That(
            source.Contains(
                "Path.Combine(root, \".artifacts\", \"packages\")",
                StringComparison.Ordinal
            ),
            "PackAll default output must be <checkout>/.artifacts/packages"
        );
        Expect.That(
            source.Contains(
                "Path.Combine(root, \".artifacts\", \"pack-evidence.txt\")",
                StringComparison.Ordinal
            ),
            "PackAll evidence must be <checkout>/.artifacts/pack-evidence.txt"
        );
        Expect.That(
            source.Contains(
                "Path.Combine(root, \".artifacts\", \"consumer\")",
                StringComparison.Ordinal
            ),
            "PackAll smoke consumer must be <checkout>/.artifacts/consumer"
        );
        Expect.That(
            source.Contains("value=\"nuget-packages\"", StringComparison.Ordinal),
            "the smoke consumer globalPackagesFolder must be checkout-relative"
        );

        var output = Path.GetFullPath(Path.Combine(repo, ".artifacts", "packages"));
        Expect.That(
            output.StartsWith(repo, StringComparison.Ordinal),
            $"default output {output} is outside {repo}"
        );
        Expect.That(
            !source.Contains("/tmp/ot-", StringComparison.Ordinal),
            "PackAll names a machine-wide /tmp/ot- path"
        );
    }

    private static string FindRepo()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null)
        {
            if (File.Exists(Path.Combine(dir.FullName, "OpenTransport.NET.slnx")))
            {
                return dir.FullName;
            }

            dir = dir.Parent;
        }

        throw new InvalidOperationException(
            $"OpenTransport.NET.slnx was not found above {AppContext.BaseDirectory}."
        );
    }
}
