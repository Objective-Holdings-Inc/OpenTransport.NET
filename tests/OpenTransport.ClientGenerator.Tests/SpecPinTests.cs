// Copyright (c) 2026 Objective Holdings Inc.
// SPDX-License-Identifier: LicenseRef-Objective-Holdings-SAL-1.0
// Source-available, not open source. Use is subject to LICENSE.md in the repository root.
using System;
using System.IO;
using OpenTransport.Serialization.Tests;
using TUnit.Core;

namespace OpenTransport.ClientGenerator.Tests;

/// <summary>
/// <see cref="SpecPin"/> on a throwaway repository: the pinned commit passes; an older, a newer and a diverged
/// checkout and a modified tree at the pinned commit each fail and say which.
/// </summary>
internal sealed class SpecPinTests
{
    [Test]
    public void TheRecordedPinIsOneCommitId()
    {
        var pin = SpecPin.Read();
        Expect.That(pin.Length == 40, pin);
    }

    [Test]
    public void ACheckoutAtThePinPasses()
    {
        Workspace.WithTempFolder(
            "specpin",
            folder =>
            {
                Git(folder, "init", "-q");
                var pin = Commit(folder, "pin");
                SpecPin.AssertCheckout(folder, pin);
            }
        );
    }

    [Test]
    public void AnOlderCheckoutIsRefusedAsOlder()
    {
        Workspace.WithTempFolder(
            "specpin",
            folder =>
            {
                Git(folder, "init", "-q");
                var older = Commit(folder, "older");
                var pin = Commit(folder, "pin");
                Git(folder, "checkout", "-q", older);
                var refusal = Refusal(folder, pin);
                Expect.That(
                    refusal.Contains($"older than {pin}", StringComparison.Ordinal),
                    refusal
                );
            }
        );
    }

    [Test]
    public void ANewerCheckoutIsRefusedAsNewer()
    {
        Workspace.WithTempFolder(
            "specpin",
            folder =>
            {
                Git(folder, "init", "-q");
                var pin = Commit(folder, "pin");
                _ = Commit(folder, "newer");
                var refusal = Refusal(folder, pin);
                Expect.That(
                    refusal.Contains($"newer than {pin}", StringComparison.Ordinal),
                    refusal
                );
            }
        );
    }

    [Test]
    public void ADivergedCheckoutIsRefusedAsDiverged()
    {
        Workspace.WithTempFolder(
            "specpin",
            folder =>
            {
                Git(folder, "init", "-q");
                var shared = Commit(folder, "shared");
                var pin = Commit(folder, "pin");
                Git(folder, "checkout", "-q", shared);
                Git(folder, "checkout", "-q", "-b", "side");
                _ = Commit(folder, "side");
                var refusal = Refusal(folder, pin);
                Expect.That(
                    refusal.Contains($"diverged from {pin}", StringComparison.Ordinal),
                    refusal
                );
            }
        );
    }

    [Test]
    public void AModifiedTreeAtThePinIsRefusedWithTheFileCount()
    {
        Workspace.WithTempFolder(
            "specpin",
            folder =>
            {
                Git(folder, "init", "-q");
                File.WriteAllText(Path.Combine(folder, "tracked.txt"), "one");
                Git(folder, "add", "tracked.txt");
                var pin = Commit(folder, "pin");
                SpecPin.AssertCheckout(folder, pin);

                File.WriteAllText(Path.Combine(folder, "tracked.txt"), "two");
                File.WriteAllText(Path.Combine(folder, "untracked.txt"), "new");
                var refusal = Refusal(folder, pin);
                Expect.That(
                    refusal.Contains(
                        "2 file(s) are modified or untracked",
                        StringComparison.Ordinal
                    ),
                    refusal
                );
            }
        );
    }

    [Test]
    public void AFolderInsideAnotherRepositoryIsNotACheckoutOfTheSpec()
    {
        Workspace.WithTempFolder(
            "specpin",
            folder =>
            {
                Git(folder, "init", "-q");
                var unpacked = Path.Combine(folder, "unpacked-tarball");
                Directory.CreateDirectory(unpacked);
                File.WriteAllText(Path.Combine(unpacked, "spec.md"), "text");
                Git(folder, "add", "unpacked-tarball");
                var parent = Commit(folder, "parent");

                // The parent's commit is the pin and the tarball's files are committed in the parent: without the check the
                // folder would pass as the spec at that commit.
                var refusal = Refusal(unpacked, parent);
                Expect.That(
                    refusal.Contains("is not a git checkout of its own", StringComparison.Ordinal),
                    refusal
                );
            }
        );
    }

    private static string Refusal(string folder, string pin)
    {
        try
        {
            SpecPin.AssertCheckout(folder, pin);
        }
        catch (InvalidOperationException refused)
        {
            return refused.Message;
        }

        throw new InvalidOperationException("the checkout was accepted");
    }

    private static string Commit(string folder, string message)
    {
        Git(
            folder,
            "-c",
            "user.name=test",
            "-c",
            "user.email=noreply@git.objective.holdings",
            "commit",
            "-q",
            "--allow-empty",
            "-m",
            message
        );
        return Git(folder, "rev-parse", "HEAD").Trim();
    }

    private static string Git(string folder, params string[] arguments)
    {
        var (exit, output) = SpecPin.Git(folder, arguments);
        Expect.That(exit == 0, $"git {string.Join(' ', arguments)}: {output}");
        return output;
    }
}
