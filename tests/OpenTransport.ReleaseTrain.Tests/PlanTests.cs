// Copyright (c) 2026 Objective Holdings Inc.
// SPDX-License-Identifier: LicenseRef-Objective-Holdings-SAL-1.0
// Source-available, not open source. Use is subject to LICENSE.md in the repository root.
using System;
using System.IO;
using OpenTransport.Serialization.Tests;
using TUnit.Core;

namespace OpenTransport.ReleaseTrain.Tests;

/// <summary>
/// <c>plan</c>: the version comes from the VERSION file and the tags of the repository, and the pins file agrees with
/// the two pin files; every input is checked against a closed set before anything is derived from it.
/// </summary>
internal sealed class PlanTests
{
    [Test]
    public void TheFirstBetaOfAVersionIsNumberOne()
    {
        using var train = new Train();
        train.Release("0.1.0");

        var (exit, output) = train.Plan("beta");

        Expect.That(exit == 0, output);
        Expect.That(Train.Value(output, "version") == "0.1.0-beta.1", output);
        Expect.That(Train.Value(output, "tag") == "v0.1.0-beta.1", output);
        Expect.That(Train.Value(output, "prerelease") == "true", output);
    }

    [Test]
    public void TheNextBetaIsOneAboveTheHighestBetaTagCountedAsANumber()
    {
        using var train = new Train();
        train.Release("0.1.0");
        foreach (
            var tag in new[]
            {
                "v0.1.0-beta.1",
                "v0.1.0-beta.2",
                "v0.1.0-beta.10",
                "v0.2.0-beta.40",
                "v0.1.0-beta.01",
                "v0.1.0-rc.50",
                "v0.1.0-beta.1x",
                "not-a-version",
            }
        )
        {
            Train.Git(train.Net, "tag", tag);
        }

        var (exit, output) = train.Plan("beta");

        Expect.That(exit == 0, output);
        Expect.That(Train.Value(output, "version") == "0.1.0-beta.11", output);
    }

    [Test]
    public void ABetaIsRefusedOnceTheVersionIsReleased()
    {
        using var train = new Train();
        train.Release("0.1.0");
        Train.Git(train.Net, "tag", "v0.1.0");

        var (exit, output) = train.Plan("beta");

        Expect.That(exit == 1, output);
        Expect.That(output.Contains("v0.1.0", StringComparison.Ordinal), output);
    }

    [Test]
    public void AProductionReleaseIsTheVersionFileOfACommitThatCarriesABetaTag()
    {
        using var train = new Train();
        train.Release("0.1.0");
        Train.Git(train.Net, "tag", "v0.1.0-beta.3");

        var (exit, output) = train.Plan("production");

        Expect.That(exit == 0, output);
        Expect.That(Train.Value(output, "version") == "0.1.0", output);
        Expect.That(Train.Value(output, "tag") == "v0.1.0", output);
        Expect.That(Train.Value(output, "prerelease") == "false", output);
    }

    [Test]
    public void AProductionReleaseFromACommitWithoutABetaTagIsRefused()
    {
        using var train = new Train();
        train.Release("0.1.0");
        Train.Git(train.Net, "tag", "v0.1.0-beta.3");
        train.Write(Train.NET, "later.txt", "later\n");
        train.Commit(Train.NET, "after the beta");

        var (exit, output) = train.Plan("production");

        Expect.That(exit == 1, output);
        Expect.That(output.Contains("beta", StringComparison.Ordinal), output);
    }

    [Test]
    public void TheFourOtherPinsAreReadFromThePinsFile()
    {
        using var train = new Train();
        train.Release("0.1.0");

        var (_, output) = train.Plan("beta");

        Expect.That(Train.Value(output, "spec_sha") == train.Head(Train.SPEC), output);
        Expect.That(Train.Value(output, "quic_sha") == train.Head(Train.QUIC), output);
        Expect.That(
            Train.Value(output, "serializers_sha") == train.Head(Train.SERIALIZERS),
            output
        );
        Expect.That(Train.Value(output, "endpoints_sha") == train.Head(Train.ENDPOINTS), output);
    }

    [Test]
    public void ThePlanIsAppendedToTheGithubOutputFile()
    {
        using var train = new Train();
        train.Release("0.1.0");
        var file = Path.Combine(train.Root, "github-output.txt");

        var (exit, output) = Train.Run(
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
            "--github-output",
            file
        );

        Expect.That(exit == 0, output);
        var text = File.ReadAllText(file);
        Expect.That(text.Contains("version=0.1.0-beta.1\n", StringComparison.Ordinal), text);
        Expect.That(text.Contains("mode=dry-run\n", StringComparison.Ordinal), text);
    }

    [Test]
    public void ASpecPinThatDiffersFromBuildSpecPinIsRefused()
    {
        using var train = new Train();
        var other = train.CommitOffMain(Train.SPEC);
        train.Release(
            "0.1.0",
            pins: $"{Train.SPEC} {other}\n{Train.QUIC} {train.Head(Train.QUIC)}\n{Train.NET} self\n{Train.SERIALIZERS} {train.Head(Train.SERIALIZERS)}\n{Train.ENDPOINTS} {train.Head(Train.ENDPOINTS)}\n"
        );

        var (exit, output) = train.Plan("beta");

        Expect.That(exit == 1, output);
        Expect.That(output.Contains("spec-pin.txt", StringComparison.Ordinal), output);
    }

    [Test]
    public void AQuicPinThatDiffersFromBuildQuicPinIsRefused()
    {
        using var train = new Train();
        train.Release("0.1.0");
        train.Write(Train.NET, "build/quic-pin.txt", new string('a', 40) + "\n");
        train.Commit(Train.NET, "quic pin moved alone");

        var (exit, output) = train.Plan("beta");

        Expect.That(exit == 1, output);
        Expect.That(output.Contains("quic-pin.txt", StringComparison.Ordinal), output);
    }

    [Test]
    public void APinsFileThatIsNotExactlyFiveRepositoriesWithFullCommitsIsRefusedForThatReason()
    {
        // Each case edits the good file of its own train, whose spec and Quic lines agree with the two pin files, so
        // the only rule that can refuse it is the one under test.
        var cases = new (Func<string, string> Edit, string Reason)[]
        {
            (
                good => good[..good.LastIndexOf(Train.ENDPOINTS, StringComparison.Ordinal)],
                $"has no line for {Train.ENDPOINTS}"
            ),
            (good => good + good.Split('\n')[3] + "\n", "listed once"),
            (
                good =>
                    good.Replace(
                        good.Split('\n')[3].Split(' ')[1],
                        "abcdef012345",
                        StringComparison.Ordinal
                    ),
                "40 lower-case hex digits"
            ),
            (
                good =>
                    good.Replace(
                        good.Split('\n')[4].Split(' ')[1],
                        "main",
                        StringComparison.Ordinal
                    ),
                "40 lower-case hex digits"
            ),
            (
                good =>
                    good.Replace(
                        $"{Train.NET} self",
                        $"{Train.NET} {good.Split('\n')[3].Split(' ')[1]}",
                        StringComparison.Ordinal
                    ),
                "the word self"
            ),
            (
                good => good + "Something.Else " + good.Split('\n')[4].Split(' ')[1] + "\n",
                "listed once"
            ),
        };
        foreach (var (edit, reason) in cases)
        {
            using var train = new Train();
            var good =
                $"{Train.SPEC} {train.Head(Train.SPEC)}\n{Train.QUIC} {train.Head(Train.QUIC)}\n{Train.NET} self\n{Train.SERIALIZERS} {train.Head(Train.SERIALIZERS)}\n{Train.ENDPOINTS} {train.Head(Train.ENDPOINTS)}\n";
            train.Release("0.1.0", pins: edit(good));

            var (exit, output) = train.Plan("beta");

            Expect.That(exit == 1, $"{reason}: exit {exit}: {output}");
            Expect.That(output.Contains(reason, StringComparison.Ordinal), $"{reason}: {output}");
        }
    }

    [Test]
    public void AMissingVersionFileIsAFailedCheckNotAStackTrace()
    {
        using var train = new Train();
        train.Release("0.1.0");
        File.Delete(Path.Combine(train.Net, "VERSION"));

        var (exit, output) = train.Plan("beta");

        Expect.That(exit == 1, output);
        Expect.That(output.Contains("VERSION", StringComparison.Ordinal), output);
        Expect.That(!output.Contains("   at ", StringComparison.Ordinal), output);
    }

    [Test]
    public void AProductionReleaseIsRefusedOnceTheVersionIsReleased()
    {
        using var train = new Train();
        train.Release("0.1.0");
        Train.Git(train.Net, "tag", "v0.1.0-beta.3");
        Train.Git(train.Net, "tag", "v0.1.0");

        var (exit, output) = train.Plan("production");

        Expect.That(exit == 1, output);
        Expect.That(output.Contains("is released", StringComparison.Ordinal), output);
    }

    [Test]
    public void APushRunWithInputsAndAnEventThatIsNotAReleaseAreUsageErrors()
    {
        using var train = new Train();
        train.Release("0.1.0");

        var withInputs = Train.Run(
            "plan",
            "--net",
            train.Net,
            "--event",
            "push",
            "--ref",
            "refs/heads/beta",
            "--channel",
            "beta",
            "--mode",
            ""
        );
        Expect.That(withInputs.Exit == 2, withInputs.Output);

        var other = Train.Run(
            "plan",
            "--net",
            train.Net,
            "--event",
            "pull_request",
            "--ref",
            "refs/heads/beta",
            "--channel",
            "",
            "--mode",
            ""
        );
        Expect.That(other.Exit == 2, other.Output);
    }

    [Test]
    public void AVersionFileThatIsNotThreeNumbersIsRefused()
    {
        foreach (var version in new[] { "0.1", "0.1.0-beta.1", "v0.1.0", "01.1.0", "0.1.0\n0.2.0" })
        {
            using var train = new Train();
            train.Release(version);

            var (exit, output) = train.Plan("beta");

            Expect.That(exit == 1, $"{version} gave exit {exit}: {output}");
        }
    }

    [Test]
    public void InputsOutsideTheClosedSetsAreRefusedBeforeAnythingIsDerived()
    {
        using var train = new Train();
        train.Release("0.1.0");

        foreach (
            var channel in new[] { "", "Beta", "beta;rm", "main", "v0.1.0", "beta\nmode=publish" }
        )
        {
            var (exit, output) = train.Plan(channel);
            Expect.That(exit == 2, $"channel '{channel}' gave exit {exit}: {output}");
        }

        foreach (var mode in new[] { "", "Publish", "publish;", "dry_run", "dry-run\nx" })
        {
            var (exit, output) = train.Plan("beta", mode);
            Expect.That(exit == 2, $"mode '{mode}' gave exit {exit}: {output}");
        }
    }

    [Test]
    public void APublishOnlyRunsFromTheBranchOfItsChannel()
    {
        using var train = new Train();
        train.Release("0.1.0");

        var fromMain = train.Plan("beta", "publish");
        Expect.That(fromMain.Exit == 1, fromMain.Output);
        Expect.That(
            fromMain.Output.Contains("refs/heads/beta", StringComparison.Ordinal),
            fromMain.Output
        );

        var fromBeta = Train.Run(
            "plan",
            "--net",
            train.Net,
            "--event",
            "workflow_dispatch",
            "--ref",
            "refs/heads/beta",
            "--channel",
            "beta",
            "--mode",
            "publish"
        );
        Expect.That(fromBeta.Exit == 0, fromBeta.Output);
        Expect.That(Train.Value(fromBeta.Output, "mode") == "publish", fromBeta.Output);

        var wrongBranch = Train.Run(
            "plan",
            "--net",
            train.Net,
            "--event",
            "workflow_dispatch",
            "--ref",
            "refs/heads/production",
            "--channel",
            "beta",
            "--mode",
            "publish"
        );
        Expect.That(wrongBranch.Exit == 1, wrongBranch.Output);
    }

    [Test]
    public void APushToBetaIsAPublishOfTheBetaChannelAndNoOtherBranchIsARelease()
    {
        using var train = new Train();
        train.Release("0.1.0");

        var beta = Train.Run(
            "plan",
            "--net",
            train.Net,
            "--event",
            "push",
            "--ref",
            "refs/heads/beta",
            "--channel",
            "",
            "--mode",
            ""
        );
        Expect.That(beta.Exit == 0, beta.Output);
        Expect.That(Train.Value(beta.Output, "channel") == "beta", beta.Output);
        Expect.That(Train.Value(beta.Output, "mode") == "publish", beta.Output);

        foreach (
            var reference in new[]
            {
                "refs/heads/main",
                "refs/heads/beta2",
                "refs/tags/beta",
                "beta",
            }
        )
        {
            var other = Train.Run(
                "plan",
                "--net",
                train.Net,
                "--event",
                "push",
                "--ref",
                reference,
                "--channel",
                "",
                "--mode",
                ""
            );
            Expect.That(other.Exit == 2, $"{reference} gave exit {other.Exit}: {other.Output}");
        }
    }
}
