using System;
using System.IO;
using OpenTransport.Serialization.Tests;
using TUnit.Core;

namespace OpenTransport.ClientGenerator.Tests;

/// <summary>
/// <see cref="SpecPin"/> on a throwaway repository of three commits: the pinned commit passes, an older checkout and a
/// newer one each fail and name the pinned commit.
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
    public void ACheckoutAtThePinPassesAndAnOlderOrNewerOneNamesThePin()
    {
        var folder = Workspace.TempFolder("specpin");
        try
        {
            Git(folder, "init", "-q");
            var older = Commit(folder, "first");
            var pin = Commit(folder, "second");
            var newer = Commit(folder, "third");

            Git(folder, "checkout", "-q", pin);
            SpecPin.AssertCheckout(folder, pin);

            Git(folder, "checkout", "-q", older);
            var behind = Refusal(folder, pin);
            Expect.That(behind.Contains($"older than {pin}", StringComparison.Ordinal), behind);

            Git(folder, "checkout", "-q", newer);
            var ahead = Refusal(folder, pin);
            Expect.That(ahead.Contains($"newer than {pin}", StringComparison.Ordinal), ahead);
        }
        finally
        {
            Directory.Delete(folder, recursive: true);
        }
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
            "user.email=noreply@objective.holdings",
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
