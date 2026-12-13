// Copyright (c) 2026 Objective Holdings Inc.
// SPDX-License-Identifier: LicenseRef-Objective-Holdings-SAL-1.0
// Source-available, not open source. Use is subject to LICENSE.md in the repository root.
using System;
using System.IO;
using OpenTransport.Serialization.Tests;
using TUnit.Core;

namespace OpenTransport.ReleaseTrain.Tests;

/// <summary>
/// <c>check</c>: every checkout is clean, sits on its pin, and the pin is an ancestor of the main branch of its own
/// repository.
/// </summary>
internal sealed class CheckTests
{
    [Test]
    public void FiveCleanCheckoutsOnTheirPinsPass()
    {
        using var train = new Train();
        train.Release();

        var (exit, output) = train.Check();

        Expect.That(exit == 0, output);
    }

    [Test]
    public void APinThatIsNotAnAncestorOfMainFails()
    {
        foreach (var name in new[] { Train.SPEC, Train.QUIC, Train.SERIALIZERS, Train.ENDPOINTS })
        {
            using var train = new Train();
            var side = train.CommitOffMain(name);
            Train.Git(train.Repo(name), "checkout", "-q", side);
            train.Release(
                pins: $"{Train.SPEC} {(name == Train.SPEC ? side : train.Head(Train.SPEC))}\n{Train.QUIC} {(name == Train.QUIC ? side : train.Head(Train.QUIC))}\n{Train.NET} self\n{Train.SERIALIZERS} {(name == Train.SERIALIZERS ? side : train.Head(Train.SERIALIZERS))}\n{Train.ENDPOINTS} {(name == Train.ENDPOINTS ? side : train.Head(Train.ENDPOINTS))}\n"
            );

            var (exit, output) = train.Check();

            Expect.That(exit == 1, $"{name}: exit {exit}: {output}");
            Expect.That(output.Contains($"{name}: ", StringComparison.Ordinal), output);
            Expect.That(output.Contains("ancestor", StringComparison.Ordinal), output);
        }
    }

    [Test]
    public void ACheckoutThatIsNotOnItsPinFails()
    {
        using var train = new Train();
        train.Release();
        train.Write(Train.QUIC, "moved.txt", "moved\n");
        train.Commit(Train.QUIC, "moved past the pin");
        Train.Git(train.Repo(Train.QUIC), "push", "-q", "origin", "main");

        var (exit, output) = train.Check();

        Expect.That(exit == 1, output);
        Expect.That(output.Contains($"{Train.QUIC}: ", StringComparison.Ordinal), output);
        Expect.That(output.Contains("pin", StringComparison.Ordinal), output);
    }

    [Test]
    public void ADirtyTreeFailsWhateverTheDirtIs()
    {
        foreach (
            var name in new[]
            {
                Train.NET,
                Train.SPEC,
                Train.QUIC,
                Train.SERIALIZERS,
                Train.ENDPOINTS,
            }
        )
        {
            foreach (var kind in new[] { "untracked", "modified", "staged" })
            {
                using var train = new Train();
                train.Release();
                var path = Path.Combine(
                    train.Repo(name),
                    kind == "untracked" ? "new.txt" : "README.md"
                );
                File.WriteAllText(path, "dirt\n");
                if (kind == "staged")
                {
                    Train.Git(train.Repo(name), "add", "README.md");
                }

                var (exit, output) = train.Check();

                Expect.That(exit == 1, $"{name} {kind}: exit {exit}: {output}");
                Expect.That(output.Contains($"{name}: ", StringComparison.Ordinal), output);
                Expect.That(output.Contains("uncommitted", StringComparison.Ordinal), output);
            }
        }
    }

    [Test]
    public void ThisRepositoryMustBeAnAncestorOfItsMainToo()
    {
        using var train = new Train();
        train.Release();
        var side = train.CommitOffMain(Train.NET);
        Train.Git(train.Net, "checkout", "-q", side);

        var (exit, output) = train.Check();

        Expect.That(exit == 1, output);
        Expect.That(output.Contains($"{Train.NET}: ", StringComparison.Ordinal), output);
        Expect.That(output.Contains("ancestor", StringComparison.Ordinal), output);
    }
}
