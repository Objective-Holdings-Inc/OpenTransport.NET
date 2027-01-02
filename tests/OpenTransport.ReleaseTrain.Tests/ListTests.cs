// Copyright (c) 2026 Objective Holdings Inc.
// SPDX-License-Identifier: LicenseRef-Objective-Holdings-SAL-1.0
// Source-available, not open source. Use is subject to LICENSE.md in the repository root.
using System;
using System.IO;
using OpenTransport.Serialization.Tests;
using TUnit.Core;

namespace OpenTransport.ReleaseTrain.Tests;

/// <summary>
/// <c>build/release-packages.txt</c> is read by every command that touches packages; each line is checked on its own, so
/// a line that is not what it says is refused with the rule named, whatever the command.
/// </summary>
internal sealed class ListTests
{
    // Each case line has an id of its own except the duplicate-id case, so exactly one rule can refuse it.
    private const string GOOD = "OpenTransport.Fixture.Base OpenTransport src/B/B.csproj none\n";

    [Test]
    public void ALineThatBreaksARuleRefusesTheWholeFile()
    {
        var cases = new (string Line, string Reason)[]
        {
            ("OpenTransport.Fixture.Other OpenTransport ../escape/B.csproj none", "is not <id>"),
            ("OpenTransport.Fixture.Other OpenTransport /abs/B.csproj none", "is not <id>"),
            ("OpenTransport.Fixture.Other OpenTransport src/B/B.txt none", "is not <id>"),
            ("OpenTransport.Fixture.Other Elsewhere src/B/B.csproj none", "is not <id>"),
            ("OpenTransport.Fixture.Other OpenTransport src/B/B.csproj maybe", "is not <id>"),
            ("OpenTransport.Fixture.Other OpenTransport src/B/B.csproj", "is not <id>"),
            ("opentransport.fixture.base OpenTransport src/C/C.csproj none", "is not <id>"),
            ("Some.Other.Package OpenTransport src/C/C.csproj none", "reserved prefix"),
            ("openendpoints-merge OpenSerializers src/C/C.csproj none", "reserved prefix"),
            ("OpenEndpoints.Merge OpenSerializers src/C/C.csproj none", "reserved prefix"),
            ("OpenTransport.Fixture.Other OpenEndpoints src/B/B.csproj none", "is not <id>"),
        };
        foreach (var (line, reason) in cases)
        {
            using var train = new Train();
            train.Release(packages: GOOD + line + "\n");

            var (exit, output) = Train.Run(
                "verify",
                "--version",
                "0.1.0-beta.1",
                "--net",
                train.Net,
                "--packages",
                Path.Combine(train.Root, "out")
            );

            Expect.That(exit == 1, $"{line}: exit {exit}: {output}");
            Expect.That(output.Contains(reason, StringComparison.Ordinal), $"{line}: {output}");
        }
    }

    [Test]
    public void AnIdEqualToAReservedPrefixWithoutItsDotIsOurs()
    {
        using var train = new Train();
        train.Release(packages: "OpenSerializers OpenSerializers src/S/S.csproj none\n");
        var packages = Path.Combine(train.Root, "out");
        Nupkg.Write(packages, "OpenSerializers", "0.1.0-beta.1");

        var (exit, output) = Train.Run(
            "verify",
            "--version",
            "0.1.0-beta.1",
            "--net",
            train.Net,
            "--packages",
            packages
        );

        Expect.That(exit == 0, output);
    }
}
