// Copyright (c) 2026 Objective Holdings Inc.
// SPDX-License-Identifier: LicenseRef-Objective-Holdings-SAL-1.0
// Source-available, not open source. Use is subject to LICENSE.md in the repository root.
using System;
using System.Linq;
using OpenTransport.Serialization.Tests;
using TUnit.Core;

namespace OpenTransport.ReleaseTrain.Tests;

/// <summary>
/// With <c>--published-source</c>, <c>plan</c> refuses a version that any listed package already has on the source: a
/// version that is partly published is spent, and a new run must not resume onto it.
/// </summary>
internal sealed class PublishedTests
{
    private static (int Exit, string Output) Plan(Train train, string source) =>
        Train.Run(
            "plan",
            "--net",
            train.Net,
            "--event",
            "workflow_dispatch",
            "--ref",
            "refs/heads/main",
            "--channel",
            "beta",
            "--mode",
            "dry-run",
            "--published-source",
            source
        );

    [Test]
    public void AVersionThatNoListedPackageHasPlansAndAsksForEveryIdInLowerCase()
    {
        using var train = new Train();
        train.Release();
        using var server = new SourceServer(path =>
            path.EndsWith("quic/index.json", StringComparison.Ordinal)
                ? (200, "{\"versions\":[\"0.1.0-beta.0\",\"0.1.0\"]}")
                : (404, "")
        );

        var (exit, output) = Plan(train, server.Url);

        Expect.That(exit == 0, output);
        Expect.That(Train.Value(output, "version") == "0.1.0-beta.1", output);
        var asked = server.Requests.ToArray();
        Expect.That(
            asked.Length == 5
                && asked.All(path =>
                    path.StartsWith("/opentransport.fixture.", StringComparison.Ordinal)
                ),
            string.Join(", ", asked)
        );
    }

    [Test]
    public void AVersionThatOneListedPackageHasIsSpentAndNamed()
    {
        using var train = new Train();
        train.Release();
        using var server = new SourceServer(path =>
            path == "/opentransport.fixture.session/index.json"
                ? (200, "{\"versions\":[\"0.1.0-beta.1\"]}")
                : (404, "")
        );

        var (exit, output) = Plan(train, server.Url);

        Expect.That(exit == 1, output);
        Expect.That(output.Contains("0.1.0-beta.1 is spent", StringComparison.Ordinal), output);
        Expect.That(
            output.Contains("OpenTransport.Fixture.Session", StringComparison.Ordinal),
            output
        );
    }

    [Test]
    public void ASourceThatCannotBeReadRefusesTheRun()
    {
        using var train = new Train();
        train.Release();
        using var broken = new SourceServer(_ => (500, "oops"));

        var failing = Plan(train, broken.Url);
        Expect.That(failing.Exit == 1, failing.Output);
        Expect.That(
            failing.Output.Contains("could not be read", StringComparison.Ordinal),
            failing.Output
        );

        // Port 0 is never listening: the connection is refused, whatever else runs on the machine.
        const string gone = "http://127.0.0.1:0";

        var unreachable = Plan(train, gone);
        Expect.That(unreachable.Exit == 1, unreachable.Output);
        Expect.That(
            unreachable.Output.Contains("could not be read", StringComparison.Ordinal),
            unreachable.Output
        );
    }

    [Test]
    public void AnAnswerThatIsNotAListOfVersionsRefusesTheRun()
    {
        foreach (var body in new[] { "not json", "{}", "{\"versions\":\"0.1.0-beta.1\"}", "[]" })
        {
            using var train = new Train();
            train.Release();
            using var server = new SourceServer(_ => (200, body));

            var (exit, output) = Plan(train, server.Url);

            Expect.That(exit == 1, $"{body}: exit {exit}: {output}");
            Expect.That(
                output.Contains("is not known", StringComparison.Ordinal),
                $"{body}: {output}"
            );
            Expect.That(!output.Contains("   at ", StringComparison.Ordinal), $"{body}: {output}");
        }
    }

    [Test]
    public void APushChecksThePublishedVersionAgainUnlessItResumes()
    {
        using var train = new Train();
        train.Release();
        var packages = System.IO.Path.Combine(train.Root, "out");
        Nupkg.WriteDefaultSet(packages, "0.1.0-beta.1");
        var feed = System.IO.Path.Combine(train.Root, "feed");
        System.IO.Directory.CreateDirectory(feed);
        using var server = new SourceServer(path =>
            path == "/opentransport.fixture.quic/index.json"
                ? (200, "{\"versions\":[\"0.1.0-beta.1\"]}")
                : (404, "")
        );
        var environment = new System.Collections.Generic.Dictionary<string, string>
        {
            ["NUGET_API_KEY"] = "oy2-test-key",
        };

        var refused = Train.Run(
            environment,
            "push",
            "--version",
            "0.1.0-beta.1",
            "--net",
            train.Net,
            "--packages",
            packages,
            "--source",
            feed,
            "--published-source",
            server.Url
        );
        Expect.That(refused.Exit == 1, refused.Output);
        Expect.That(refused.Output.Contains("is spent", StringComparison.Ordinal), refused.Output);
        Expect.That(
            !System
                .IO.Directory.EnumerateFiles(feed, "*", System.IO.SearchOption.AllDirectories)
                .Any(),
            "sent"
        );

        var resumed = Train.Run(
            environment,
            "push",
            "--version",
            "0.1.0-beta.1",
            "--net",
            train.Net,
            "--packages",
            packages,
            "--source",
            feed,
            "--published-source",
            server.Url,
            "--resume"
        );
        Expect.That(resumed.Exit == 0, resumed.Output);
    }
}
