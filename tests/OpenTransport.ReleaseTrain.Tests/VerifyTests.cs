// Copyright (c) 2026 Objective Holdings Inc.
// SPDX-License-Identifier: LicenseRef-Objective-Holdings-SAL-1.0
// Source-available, not open source. Use is subject to LICENSE.md in the repository root.
using System;
using System.IO;
using OpenTransport.Serialization.Tests;
using TUnit.Core;

namespace OpenTransport.ReleaseTrain.Tests;

/// <summary>
/// <c>verify</c>: the folder holds exactly the listed packages at the release version, every dependency inside the
/// family is at that version and listed before its dependent, and no dependency leaves the family prerelease or local.
/// </summary>
internal sealed class VerifyTests
{
    private const string VERSION = "0.1.0-beta.4";

    private static (int Exit, string Output) Verify(Train train, string packages) =>
        Train.Run("verify", "--version", VERSION, "--net", train.Net, "--packages", packages);

    private static Train NewTrain()
    {
        var train = new Train();
        train.Release();
        return train;
    }

    [Test]
    public void TheListedPackagesAtTheReleaseVersionPass()
    {
        using var train = NewTrain();
        var packages = Path.Combine(train.Root, "out");
        Nupkg.WriteDefaultSet(packages, VERSION);

        var (exit, output) = Verify(train, packages);

        Expect.That(exit == 0, output);
        Expect.That(output.Contains("5 packages", StringComparison.Ordinal), output);
    }

    [Test]
    public void ADependencyOnAnotherVersionOfAFamilyPackageFails()
    {
        foreach (
            var other in new[]
            {
                "0.1.0-beta.3",
                "0.1.0",
                "0.0.0-local.0123456789ab",
                "[0.1.0-beta.4, 0.2.0)",
            }
        )
        {
            using var train = NewTrain();
            var packages = Path.Combine(train.Root, "out");
            Nupkg.Write(packages, "OpenTransport.Fixture.Base", VERSION);
            Nupkg.Write(
                packages,
                "OpenTransport.Fixture.Quic",
                VERSION,
                ("OpenTransport.Fixture.Base", other)
            );
            Nupkg.Write(
                packages,
                "OpenTransport.Fixture.Session",
                VERSION,
                ("OpenTransport.Fixture.Quic", VERSION)
            );
            Nupkg.Write(packages, "OpenTransport.Fixture.Json", VERSION);
            Nupkg.Write(packages, "OpenTransport.Fixture.Endpoints", VERSION);

            var (exit, output) = Verify(train, packages);

            Expect.That(exit == 1, $"{other}: exit {exit}: {output}");
            Expect.That(
                output.Contains("OpenTransport.Fixture.Quic", StringComparison.Ordinal),
                output
            );
            Expect.That(
                output.Contains("OpenTransport.Fixture.Base", StringComparison.Ordinal),
                output
            );
        }
    }

    [Test]
    public void ADependencyOnAFamilyPackageThatIsNotInTheListFails()
    {
        using var train = NewTrain();
        var packages = Path.Combine(train.Root, "out");
        Nupkg.Write(packages, "OpenTransport.Fixture.Base", VERSION);
        Nupkg.Write(
            packages,
            "OpenTransport.Fixture.Quic",
            VERSION,
            ("OpenTransport.Fixture.Base", VERSION)
        );
        Nupkg.Write(
            packages,
            "OpenTransport.Fixture.Session",
            VERSION,
            ("OpenTransport.Unlisted", VERSION)
        );
        Nupkg.Write(packages, "OpenTransport.Fixture.Json", VERSION);
        Nupkg.Write(packages, "OpenTransport.Fixture.Endpoints", VERSION);

        var (exit, output) = Verify(train, packages);

        Expect.That(exit == 1, output);
        Expect.That(output.Contains("OpenTransport.Unlisted", StringComparison.Ordinal), output);
    }

    [Test]
    public void ADependencyListedAfterItsDependentFails()
    {
        using var train = new Train();
        train.Release(
            packages: "OpenTransport.Fixture.Quic OpenTransport.Quic src/Q/Q.csproj none\n"
                + "OpenTransport.Fixture.Base OpenTransport src/B/B.csproj none\n"
        );
        var packages = Path.Combine(train.Root, "out");
        Nupkg.Write(packages, "OpenTransport.Fixture.Base", VERSION);
        Nupkg.Write(
            packages,
            "OpenTransport.Fixture.Quic",
            VERSION,
            ("OpenTransport.Fixture.Base", VERSION)
        );

        var (exit, output) = Verify(train, packages);

        Expect.That(exit == 1, output);
        Expect.That(output.Contains("order", StringComparison.Ordinal), output);
        Expect.That(
            output.Contains("OpenTransport.Fixture.Base", StringComparison.Ordinal),
            output
        );
    }

    [Test]
    public void ADependencyOutsideTheFamilyMustNotBePrereleaseOrLocal()
    {
        foreach (
            var version in new[]
            {
                "1.2.0-preview.3",
                "0.0.0-local.0123456789ab",
                "1.*",
                "[1.0.0-rc.1, )",
            }
        )
        {
            using var train = NewTrain();
            var packages = Path.Combine(train.Root, "out");
            Nupkg.Write(
                packages,
                "OpenTransport.Fixture.Base",
                VERSION,
                ("Some.Third.Party", version)
            );
            Nupkg.Write(
                packages,
                "OpenTransport.Fixture.Quic",
                VERSION,
                ("OpenTransport.Fixture.Base", VERSION)
            );
            Nupkg.Write(
                packages,
                "OpenTransport.Fixture.Session",
                VERSION,
                ("OpenTransport.Fixture.Quic", VERSION)
            );
            Nupkg.Write(packages, "OpenTransport.Fixture.Json", VERSION);
            Nupkg.Write(packages, "OpenTransport.Fixture.Endpoints", VERSION);

            var (exit, output) = Verify(train, packages);

            Expect.That(exit == 1, $"{version}: exit {exit}: {output}");
            Expect.That(output.Contains("Some.Third.Party", StringComparison.Ordinal), output);
        }
    }

    [Test]
    public void AReleasedThirdPartyDependencyPasses()
    {
        using var train = NewTrain();
        var packages = Path.Combine(train.Root, "out");
        Nupkg.Write(
            packages,
            "OpenTransport.Fixture.Base",
            VERSION,
            ("Some.Third.Party", "[11.0.0, )")
        );
        Nupkg.Write(
            packages,
            "OpenTransport.Fixture.Quic",
            VERSION,
            ("OpenTransport.Fixture.Base", VERSION)
        );
        Nupkg.Write(
            packages,
            "OpenTransport.Fixture.Session",
            VERSION,
            ("OpenTransport.Fixture.Quic", VERSION)
        );
        Nupkg.Write(packages, "OpenTransport.Fixture.Json", VERSION, ("Other.Party", "2.1.0"));
        Nupkg.Write(packages, "OpenTransport.Fixture.Endpoints", VERSION);

        var (exit, output) = Verify(train, packages);

        Expect.That(exit == 0, output);
    }

    [Test]
    public void AMissingAnExtraAndAWrongVersionPackageAllFail()
    {
        using var missing = NewTrain();
        var folder = Path.Combine(missing.Root, "out");
        Nupkg.WriteDefaultSet(folder, VERSION);
        File.Delete(Path.Combine(folder, $"OpenTransport.Fixture.Json.{VERSION}.nupkg"));
        var gone = Verify(missing, folder);
        Expect.That(gone.Exit == 1, gone.Output);
        Expect.That(
            gone.Output.Contains("OpenTransport.Fixture.Json", StringComparison.Ordinal),
            gone.Output
        );

        using var extra = NewTrain();
        folder = Path.Combine(extra.Root, "out");
        Nupkg.WriteDefaultSet(folder, VERSION);
        Nupkg.Write(folder, "OpenTransport.Fixture.Stray", VERSION);
        var stray = Verify(extra, folder);
        Expect.That(stray.Exit == 1, stray.Output);
        Expect.That(
            stray.Output.Contains("OpenTransport.Fixture.Stray", StringComparison.Ordinal),
            stray.Output
        );

        using var wrong = NewTrain();
        folder = Path.Combine(wrong.Root, "out");
        Nupkg.WriteDefaultSet(folder, VERSION);
        Nupkg.WriteNamed(folder, "OpenTransport.Fixture.Json", VERSION, "0.0.0-local.0123456789ab");
        var other = Verify(wrong, folder);
        Expect.That(other.Exit == 1, other.Output);
        Expect.That(other.Output.Contains("0.0.0-local", StringComparison.Ordinal), other.Output);
    }

    [Test]
    public void ASymbolsPackageIsRequiredWhereTheListSaysSnupkgAndRefusedWhereItSaysNone()
    {
        using var train = new Train();
        train.Release(packages: Train.SymbolList);
        var packages = Path.Combine(train.Root, "out");
        Nupkg.WriteDefaultSet(packages, VERSION);

        var without = Verify(train, packages);
        Expect.That(without.Exit == 1, without.Output);
        Expect.That(
            without.Output.Contains(
                "OpenTransport.Fixture.Base.0.1.0-beta.4.snupkg",
                StringComparison.Ordinal
            ),
            without.Output
        );

        foreach (
            var id in new[]
            {
                "OpenTransport.Fixture.Base",
                "OpenTransport.Fixture.Quic",
                "OpenTransport.Fixture.Session",
                "OpenTransport.Fixture.Json",
                "OpenTransport.Fixture.Endpoints",
            }
        )
        {
            File.WriteAllText(Path.Combine(packages, $"{id}.{VERSION}.snupkg"), "symbols");
        }

        var with = Verify(train, packages);
        Expect.That(with.Exit == 0, with.Output);

        using var plain = NewTrain();
        var folder = Path.Combine(plain.Root, "out");
        Nupkg.WriteDefaultSet(folder, VERSION);
        File.WriteAllText(
            Path.Combine(folder, $"OpenTransport.Fixture.Base.{VERSION}.snupkg"),
            "symbols"
        );
        var extra = Verify(plain, folder);
        Expect.That(extra.Exit == 1, extra.Output);
        Expect.That(
            extra.Output.Contains(
                "OpenTransport.Fixture.Base.0.1.0-beta.4.snupkg",
                StringComparison.Ordinal
            ),
            extra.Output
        );
    }

    [Test]
    public void ACorruptPackageAndAStrayFolderAreRefusedWithAMessage()
    {
        using var corrupt = NewTrain();
        var packages = Path.Combine(corrupt.Root, "out");
        Nupkg.WriteDefaultSet(packages, VERSION);
        File.WriteAllText(
            Path.Combine(packages, $"OpenTransport.Fixture.Json.{VERSION}.nupkg"),
            "not a zip"
        );

        var broken = Verify(corrupt, packages);

        Expect.That(broken.Exit == 1, broken.Output);
        Expect.That(
            broken.Output.Contains("InvalidDataException", StringComparison.Ordinal),
            broken.Output
        );
        Expect.That(!broken.Output.Contains("   at ", StringComparison.Ordinal), broken.Output);

        using var folder = NewTrain();
        var other = Path.Combine(folder.Root, "out");
        Nupkg.WriteDefaultSet(other, VERSION);
        Directory.CreateDirectory(Path.Combine(other, "nested"));

        var nested = Verify(folder, other);

        Expect.That(nested.Exit == 1, nested.Output);
        Expect.That(
            nested.Output.Contains("nested is a folder", StringComparison.Ordinal),
            nested.Output
        );
    }
}
