// Copyright (c) 2026 Objective Holdings Inc.
// SPDX-License-Identifier: LicenseRef-Objective-Holdings-SAL-1.0
// Source-available, not open source. Use is subject to LICENSE.md in the repository root.
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using OpenTransport.Serialization.Tests;
using TUnit.Core;

namespace OpenTransport.ReleaseTrain.Tests;

/// <summary>
/// <c>push</c> sends the verified packages in list order to one source, with the key from the environment only. These
/// tests push to a folder feed, so nothing leaves the machine.
/// </summary>
internal sealed class PushTests
{
    private const string VERSION = "0.1.0-beta.4";
    private const string KEY = "oy2-test-key-that-must-never-be-printed";

    private static (Train Train, string Packages, string Feed) Arrange()
    {
        var train = new Train();
        train.Release();
        var packages = Path.Combine(train.Root, "out");
        Nupkg.WriteDefaultSet(packages, VERSION);
        var feed = Path.Combine(train.Root, "feed");
        Directory.CreateDirectory(feed);
        return (train, packages, feed);
    }

    private static (int Exit, string Output) Push(
        Train train,
        string packages,
        string feed,
        IReadOnlyDictionary<string, string>? environment,
        params string[] extra
    ) =>
        Train.Run(
            environment,
            [
                "push",
                "--version",
                VERSION,
                "--net",
                train.Net,
                "--packages",
                packages,
                "--source",
                feed,
                .. extra,
            ]
        );

    private static IEnumerable<string> Pushed(string output) =>
        output
            .ReplaceLineEndings("\n")
            .Split('\n')
            .Where(line => line.StartsWith("pushed ", StringComparison.Ordinal))
            .Select(line => line["pushed ".Length..].Trim());

    [Test]
    public void ADryRunListsTheOrderAndPublishesNothing()
    {
        var (train, packages, feed) = Arrange();
        using var _ = train;

        var (exit, output) = Push(train, packages, feed, null, "--dry-run");

        Expect.That(exit == 0, output);
        var listed = output
            .ReplaceLineEndings("\n")
            .Split('\n')
            .Where(line => line.StartsWith("would push ", StringComparison.Ordinal))
            .Select(line => line["would push ".Length..].Trim())
            .ToArray();
        Expect.That(
            listed.SequenceEqual([
                $"OpenTransport.Fixture.Base.{VERSION}.nupkg",
                $"OpenTransport.Fixture.Quic.{VERSION}.nupkg",
                $"OpenTransport.Fixture.Session.{VERSION}.nupkg",
                $"OpenTransport.Fixture.Json.{VERSION}.nupkg",
                $"OpenTransport.Fixture.Endpoints.{VERSION}.nupkg",
            ]),
            output
        );
        Expect.That(
            !Directory.EnumerateFileSystemEntries(feed, "*", SearchOption.AllDirectories).Any(),
            "the dry run wrote into the feed"
        );
    }

    [Test]
    public void APushSendsEveryPackageInListOrderAndNeverPrintsTheKey()
    {
        var (train, packages, feed) = Arrange();
        using var _ = train;

        var (exit, output) = Push(
            train,
            packages,
            feed,
            new Dictionary<string, string> { ["NUGET_API_KEY"] = KEY }
        );

        Expect.That(exit == 0, output);
        Expect.That(!output.Contains(KEY, StringComparison.Ordinal), "the key was printed");
        Expect.That(
            Pushed(output)
                .SequenceEqual([
                    $"OpenTransport.Fixture.Base.{VERSION}.nupkg",
                    $"OpenTransport.Fixture.Quic.{VERSION}.nupkg",
                    $"OpenTransport.Fixture.Session.{VERSION}.nupkg",
                    $"OpenTransport.Fixture.Json.{VERSION}.nupkg",
                    $"OpenTransport.Fixture.Endpoints.{VERSION}.nupkg",
                ]),
            output
        );
        var arrived = Directory
            .EnumerateFiles(feed, "*.nupkg", SearchOption.AllDirectories)
            .Select(Path.GetFileName)
            .Order(StringComparer.Ordinal)
            .ToArray();
        Expect.That(arrived.Length == 5, string.Join(", ", arrived));
    }

    [Test]
    public void APushWithoutAKeyIsRefusedAndNothingIsSent()
    {
        var (train, packages, feed) = Arrange();
        using var _ = train;

        var (exit, output) = Push(train, packages, feed, null);

        Expect.That(exit == 1, output);
        Expect.That(output.Contains("NUGET_API_KEY", StringComparison.Ordinal), output);
        Expect.That(
            !Directory.EnumerateFiles(feed, "*", SearchOption.AllDirectories).Any(),
            "sent"
        );
    }

    [Test]
    public void AFolderThatFailsVerificationSendsNothing()
    {
        var (train, packages, feed) = Arrange();
        using var _ = train;
        File.Delete(Path.Combine(packages, $"OpenTransport.Fixture.Endpoints.{VERSION}.nupkg"));

        var (exit, output) = Push(
            train,
            packages,
            feed,
            new Dictionary<string, string> { ["NUGET_API_KEY"] = KEY }
        );

        Expect.That(exit == 1, output);
        Expect.That(
            output.Contains("OpenTransport.Fixture.Endpoints", StringComparison.Ordinal),
            output
        );
        Expect.That(
            !Directory.EnumerateFiles(feed, "*", SearchOption.AllDirectories).Any(),
            "sent"
        );
    }

    /// <summary>
    /// A folder feed overwrites a package that is there, so this cannot show nuget.org refusing a duplicate (docs/release.md,
    /// "Not covered"); it shows the one thing the script decides: the flag is sent on a resume and never otherwise.
    /// </summary>
    [Test]
    public void OnlyAResumeSendsSkipDuplicate()
    {
        var (train, packages, feed) = Arrange();
        using var _ = train;
        var environment = new Dictionary<string, string> { ["NUGET_API_KEY"] = KEY };

        var first = Push(train, packages, feed, environment);
        Expect.That(first.Exit == 0, first.Output);
        Expect.That(
            !first.Output.Contains("--skip-duplicate", StringComparison.Ordinal),
            first.Output
        );

        var resumed = Push(train, packages, feed, environment, "--resume");
        Expect.That(resumed.Exit == 0, resumed.Output);
        Expect.That(
            resumed.Output.Contains("--skip-duplicate", StringComparison.Ordinal),
            resumed.Output
        );
    }
}
