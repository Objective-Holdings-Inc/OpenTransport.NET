// Copyright (c) 2026 Objective Holdings Inc.
// SPDX-License-Identifier: LicenseRef-Objective-Holdings-SAL-1.0
// Source-available, not open source. Use is subject to LICENSE.md in the repository root.
using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;
using OpenTransport.Serialization.Tests;
using TUnit.Core;

namespace OpenTransport.ReleaseTrain.Tests;

/// <summary>
/// <c>licence</c>: the guard of the publish path. A final licence passes; a placeholder marker or the draft notice in a
/// licence text of a checkout, or in a text of a package, fails with the file named; a missing licence file fails.
/// </summary>
internal sealed class LicenceTests
{
    private const string FINAL_TEXT = "# Licence\n\nThe terms. Contact licensing@example.org.\n";

    private static Train NewTrain(string licence = FINAL_TEXT)
    {
        var train = new Train();
        foreach (
            var name in new[]
            {
                Train.SPEC,
                Train.QUIC,
                Train.NET,
                Train.SERIALIZERS,
                Train.ENDPOINTS,
            }
        )
        {
            train.Write(name, "LICENSE.md", licence);
            train.Write(name, "CLA.md", FINAL_TEXT);
        }

        return train;
    }

    private static (int Exit, string Output) Licence(Train train, string? packages = null)
    {
        var arguments = new List<string>
        {
            "licence",
            "--net",
            train.Net,
            "--spec",
            train.Repo(Train.SPEC),
            "--quic",
            train.Repo(Train.QUIC),
            "--serializers",
            train.Repo(Train.SERIALIZERS),
            "--endpoints",
            train.Repo(Train.ENDPOINTS),
        };
        if (packages is not null)
        {
            arguments.AddRange(["--packages", packages]);
        }

        return Train.Run(arguments.ToArray());
    }

    private static void WritePackage(
        string folder,
        string file,
        string nuspec,
        string licence,
        params (string Name, string Text)[] more
    )
    {
        Directory.CreateDirectory(folder);
        using var archive = ZipFile.Open(Path.Combine(folder, file), ZipArchiveMode.Create);
        var entries = new List<(string Name, string Text)>
        {
            ("x.nuspec", nuspec),
            ("LICENSE.md", licence),
        };
        entries.AddRange(more);
        foreach (var (name, text) in entries)
        {
            using var writer = new StreamWriter(archive.CreateEntry(name).Open());
            writer.Write(text);
        }
    }

    [Test]
    public void AFinalLicenceInEveryCheckoutAndPackagePasses()
    {
        using var train = NewTrain();
        var packages = Path.Combine(train.Root, "out");
        WritePackage(
            packages,
            "A.0.1.0.nupkg",
            "<package><metadata><id>A</id></metadata></package>",
            FINAL_TEXT
        );

        var (exit, output) = Licence(train, packages);

        Expect.That(exit == 0, output);
        Expect.That(
            output.Contains("licence final: 5 checkouts, 1 package(s)", StringComparison.Ordinal),
            output
        );
    }

    [Test]
    public void ThePlaceholderMarkerOrTheDraftNoticeInACheckoutFails()
    {
        foreach (
            var text in new[]
            {
                "Contact licensing@<DOMAIN — PLACEHOLDER, owner to fill>.",
                "DRAFT, not yet in force.",
            }
        )
        {
            using var train = NewTrain(text);

            var (exit, output) = Licence(train);

            Expect.That(exit == 1, $"{text}: exit {exit}: {output}");
            Expect.That(
                output.Contains("OpenTransport.NET/LICENSE.md", StringComparison.Ordinal),
                output
            );
            Expect.That(output.Contains("nothing is published", StringComparison.Ordinal), output);
        }
    }

    [Test]
    public void AMarkerInAPackageTextOrItsNuspecFails()
    {
        using var train = NewTrain();
        var packages = Path.Combine(train.Root, "out");
        WritePackage(
            packages,
            "A.0.1.0.nupkg",
            "<package><metadata><id>A</id></metadata></package>",
            "DRAFT, not yet in force."
        );
        WritePackage(
            packages,
            "B.0.1.0.nupkg",
            "<package><metadata><id>B</id><copyright>PLACEHOLDER</copyright></metadata></package>",
            FINAL_TEXT
        );

        WritePackage(
            packages,
            "C.0.1.0.nupkg",
            "<package><metadata><id>C</id></metadata></package>",
            FINAL_TEXT,
            ("SPEC-LICENSE.md", "PLACEHOLDER"),
            ("README.md", "DRAFT, not yet in force.")
        );

        var (exit, output) = Licence(train, packages);

        Expect.That(exit == 1, output);
        Expect.That(
            output.Contains("C.0.1.0.nupkg!SPEC-LICENSE.md", StringComparison.Ordinal),
            output
        );
        Expect.That(output.Contains("C.0.1.0.nupkg!README.md", StringComparison.Ordinal), output);
        Expect.That(output.Contains("A.0.1.0.nupkg!LICENSE.md", StringComparison.Ordinal), output);
        Expect.That(output.Contains("B.0.1.0.nupkg!x.nuspec", StringComparison.Ordinal), output);
    }

    [Test]
    public void AMissingLicenceFileFails()
    {
        using var train = NewTrain();
        File.Delete(Path.Combine(train.Repo(Train.QUIC), "CLA.md"));

        var (exit, output) = Licence(train);

        Expect.That(exit == 1, output);
        Expect.That(
            output.Contains("OpenTransport.Quic/CLA.md does not exist", StringComparison.Ordinal),
            output
        );
    }

    [Test]
    public void APushWithoutDryRunStopsAtADraftPackageBeforeItNeedsAKey()
    {
        using var train = new Train();
        train.Release();
        var packages = Path.Combine(train.Root, "out");
        Nupkg.WriteDefaultSet(packages, "0.1.0-beta.4");
        var first = Directory
            .EnumerateFiles(packages, "*.nupkg")
            .Order(StringComparer.Ordinal)
            .First();
        using (var archive = ZipFile.Open(first, ZipArchiveMode.Update))
        {
            using var writer = new StreamWriter(archive.CreateEntry("LICENSE.md").Open());
            writer.Write("DRAFT, not yet in force.");
        }

        var (exit, output) = Train.Run(
            "push",
            "--version",
            "0.1.0-beta.4",
            "--net",
            train.Net,
            "--packages",
            packages
        );

        Expect.That(exit == 1, output);
        Expect.That(output.Contains("nothing is published", StringComparison.Ordinal), output);
        Expect.That(
            output.Contains(Path.GetFileName(first) + "!LICENSE.md", StringComparison.Ordinal),
            output
        );
    }
}
