// Copyright (c) 2026 Objective Holdings Inc.
// SPDX-License-Identifier: LicenseRef-Objective-Holdings-SAL-1.0
// Source-available, not open source. Use is subject to LICENSE.md in the repository root.
using System;
using System.IO;
using System.Linq;
using OpenTransport.Serialization.Tests;
using TUnit.Core;

namespace OpenTransport.ReleaseTrain.Tests;

/// <summary>
/// <c>pack</c> against five fixture repositories that hold one tiny library each, wired together the way the real ones
/// are: through the <c>OPENTRANSPORT_*</c> checkout variables the script sets. Heavy: it runs <c>dotnet pack</c>.
/// </summary>
[NotInParallel("dotnet-build")]
internal sealed class PackTests
{
    private const string VERSION = "0.1.0-beta.1";

    private static readonly string[] Libraries = ["Base", "Quic", "Session", "Json", "Endpoints"];

    private static void Library(
        Train train,
        string repository,
        string name,
        string reference = "",
        bool packable = true
    )
    {
        train.Write(
            repository,
            $"src/{name}/{name}.csproj",
            $"""
            <Project Sdk="Microsoft.NET.Sdk">
              <PropertyGroup>
                <TargetFramework>net11.0</TargetFramework>
                <IsPackable>{(packable ? "true" : "false")}</IsPackable>
                <Description>fixture</Description>
                <Authors>fixture</Authors>
              </PropertyGroup>
              {reference}
            </Project>
            """
        );
        train.Write(
            repository,
            $"src/{name}/Library.cs",
            $"namespace {name};\npublic static class Marker {{ }}\n"
        );
    }

    private static string Reference(string variable, string name) =>
        $"<ItemGroup><ProjectReference Include=\"$({variable})/src/{name}/{name}.csproj\" /></ItemGroup>";

    private static Train Arrange(bool stray = false, bool strayPackable = true)
    {
        var train = new Train();
        Library(train, Train.SPEC, "OpenTransport.Fixture.Base");
        Library(
            train,
            Train.QUIC,
            "OpenTransport.Fixture.Quic",
            Reference("OPENTRANSPORT_SPEC", "OpenTransport.Fixture.Base")
        );
        Library(
            train,
            Train.NET,
            "OpenTransport.Fixture.Session",
            Reference("OPENTRANSPORT_QUIC", "OpenTransport.Fixture.Quic")
        );
        Library(train, Train.SERIALIZERS, "OpenTransport.Fixture.Json");
        Library(
            train,
            Train.ENDPOINTS,
            "OpenTransport.Fixture.Endpoints",
            Reference("OPENTRANSPORT_NET", "OpenTransport.Fixture.Session")
        );
        if (stray)
        {
            Library(
                train,
                Train.SERIALIZERS,
                "OpenTransport.Fixture.Stray",
                packable: strayPackable
            );
        }

        foreach (var name in new[] { Train.SPEC, Train.QUIC, Train.SERIALIZERS, Train.ENDPOINTS })
        {
            train.Commit(name, "libraries");
            Train.Git(train.Repo(name), "push", "-q", "origin", "main");
        }

        train.Release(packages: Train.SymbolList);
        return train;
    }

    private static (int Exit, string Output) Pack(Train train, string output) =>
        Train.Run(
            "pack",
            "--version",
            VERSION,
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
            "--output",
            output,
            "--no-smoke"
        );

    [Test]
    public void ADryRunPacksTheFolderInListOrderAndPublishesNothing()
    {
        using var train = Arrange();
        var output = Path.Combine(train.Root, "out");
        var feed = Path.Combine(train.Root, "feed");
        Directory.CreateDirectory(feed);

        var packed = Pack(train, output);

        Expect.That(packed.Exit == 0, packed.Output);
        // The script prints each project path as the platform joins it (backslashes on Windows, joined to the
        // forward-slash path of the list): the comparison is made on the output with the platform separator read as '/'.
        var slashed = packed.Output.Replace(Path.DirectorySeparatorChar, '/');
        var positions = Libraries
            .Select(name =>
                slashed.IndexOf(
                    $"/src/OpenTransport.Fixture.{name}/OpenTransport.Fixture.{name}.csproj",
                    StringComparison.Ordinal
                )
            )
            .ToArray();
        Expect.That(
            positions.All(position => position >= 0) && positions.SequenceEqual(positions.Order()),
            $"the projects were not packed in list order: {string.Join(", ", positions)}"
        );
        var files = Directory
            .EnumerateFiles(output, "*.nupkg")
            .Select(Path.GetFileName)
            .Order(StringComparer.Ordinal)
            .ToArray();
        Expect.That(
            files.SequenceEqual([
                $"OpenTransport.Fixture.Base.{VERSION}.nupkg",
                $"OpenTransport.Fixture.Endpoints.{VERSION}.nupkg",
                $"OpenTransport.Fixture.Json.{VERSION}.nupkg",
                $"OpenTransport.Fixture.Quic.{VERSION}.nupkg",
                $"OpenTransport.Fixture.Session.{VERSION}.nupkg",
            ]),
            string.Join(", ", files)
        );
        Expect.That(
            Directory.EnumerateFiles(output, "*.snupkg").Count() == 5,
            "a symbols package is missing"
        );
        var manifest = File.ReadAllText(Path.Combine(output, "release-manifest.md"));
        Expect.That(manifest.Contains(VERSION, StringComparison.Ordinal), manifest);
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
            Expect.That(
                manifest.Contains(train.Head(name), StringComparison.Ordinal),
                $"{name} is not in the manifest"
            );
        }

        var dry = Train.Run(
            "push",
            "--version",
            VERSION,
            "--net",
            train.Net,
            "--packages",
            output,
            "--source",
            feed,
            "--dry-run"
        );
        Expect.That(dry.Exit == 0, dry.Output);
        Expect.That(
            !Directory.EnumerateFiles(feed, "*", SearchOption.AllDirectories).Any(),
            "the dry run sent a package"
        );
    }

    [Test]
    public void APackableProjectThatIsNotOnTheListFailsTheRun()
    {
        using var train = Arrange(stray: true);

        var (exit, output) = Pack(train, Path.Combine(train.Root, "out"));

        Expect.That(exit == 1, output);
        Expect.That(
            output.Contains("OpenTransport.Fixture.Stray", StringComparison.Ordinal),
            output
        );
        Expect.That(output.Contains("release-packages.txt", StringComparison.Ordinal), output);
    }

    [Test]
    public void AProjectThatIsNotPackableNeedsNoListEntry()
    {
        using var train = Arrange(stray: true, strayPackable: false);

        var (exit, output) = Pack(train, Path.Combine(train.Root, "out"));

        Expect.That(exit == 0, output);
    }

    [Test]
    public void ADirtyCheckoutIsRefusedBeforeAnythingIsPacked()
    {
        using var train = Arrange();
        File.WriteAllText(Path.Combine(train.Repo(Train.QUIC), "dirt.txt"), "x\n");
        var output = Path.Combine(train.Root, "out");

        var packed = Pack(train, output);

        Expect.That(packed.Exit == 1, packed.Output);
        Expect.That(packed.Output.Contains("uncommitted", StringComparison.Ordinal), packed.Output);
        Expect.That(!Directory.Exists(output) || !Directory.EnumerateFiles(output).Any(), "packed");
    }

    [Test]
    public void AnOutputFolderThatIsNotEmptyOrHoldsAPercentSignIsRefusedBeforeAnythingIsPacked()
    {
        using var train = Arrange();
        var full = Path.Combine(train.Root, "full");
        Directory.CreateDirectory(full);
        File.WriteAllText(Path.Combine(full, "old.nupkg"), "old");

        var notEmpty = Pack(train, full);
        Expect.That(notEmpty.Exit == 1, notEmpty.Output);
        Expect.That(
            notEmpty.Output.Contains("is not empty", StringComparison.Ordinal),
            notEmpty.Output
        );

        var percent = Pack(train, Path.Combine(train.Root, "a%b"));
        Expect.That(percent.Exit == 2, percent.Output);
        Expect.That(percent.Output.Contains("'%'", StringComparison.Ordinal), percent.Output);
    }
}
