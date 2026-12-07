using System;
using System.Diagnostics;
using System.IO;

namespace OpenTransport.Serialization.Tests;

/// <summary>
/// The spec revision these tests are written against: the commit in <c>build/spec-pin.txt</c>. Counts and ids that the
/// tests keep from the spec files hold for that commit only, so a spec checkout that is not that commit fails with the
/// commit named, rather than as a count or a case that has no explanation.
/// </summary>
internal static class SpecPin
{
    internal static string Read()
    {
        var root = RepositoryRoot();
        var pin = File.ReadAllText(Path.Combine(root, "build", "spec-pin.txt")).Trim();
        Expect.That(
            pin.Length == 40 && IsLowerHex(pin),
            $"build/spec-pin.txt must be one 40-digit commit id. It was '{pin}'."
        );
        return pin;
    }

    /// <summary>Fails unless the spec checkout is exactly the pinned commit; the message says older or newer.</summary>
    internal static void AssertCheckout(string spec) => AssertCheckout(spec, Read());

    internal static void AssertCheckout(string spec, string pin)
    {
        var head = Git(spec, "rev-parse", "HEAD");
        Expect.That(head.Exit == 0, $"git rev-parse HEAD in {spec}: {head.Output}");
        var current = head.Output.Trim();
        if (current == pin)
        {
            return;
        }

        var contained = Git(spec, "merge-base", "--is-ancestor", pin, current);
        if (contained.Exit == 0)
        {
            throw new InvalidOperationException(
                $"The spec checkout {spec} is at {current}, newer than {pin} that build/spec-pin.txt records. "
                    + "Check out that commit, or move the pin together with the counts that depend on it."
            );
        }

        if (contained.Exit == 1)
        {
            throw new InvalidOperationException(
                $"The spec checkout {spec} is at {current}, older than {pin} that build/spec-pin.txt records. "
                    + "Fetch and check out that commit."
            );
        }

        throw new InvalidOperationException(
            $"The spec checkout {spec} is at {current}; git merge-base --is-ancestor {pin} failed (exit {contained.Exit}): {contained.Output}"
        );
    }

    private static bool IsLowerHex(string text)
    {
        foreach (var c in text)
        {
            if (c is not ((>= '0' and <= '9') or (>= 'a' and <= 'f')))
            {
                return false;
            }
        }

        return true;
    }

    private static string RepositoryRoot()
    {
        for (
            var folder = new DirectoryInfo(AppContext.BaseDirectory);
            folder is not null;
            folder = folder.Parent
        )
        {
            if (File.Exists(Path.Combine(folder.FullName, "OpenTransport.NET.slnx")))
            {
                return folder.FullName;
            }
        }

        throw new InvalidOperationException(
            $"No OpenTransport.NET.slnx above {AppContext.BaseDirectory}."
        );
    }

    internal static (int Exit, string Output) Git(string folder, params string[] arguments)
    {
        var start = new ProcessStartInfo("git")
        {
            WorkingDirectory = folder,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
        };
        foreach (var argument in arguments)
        {
            start.ArgumentList.Add(argument);
        }

        using var process = Process.Start(start)!;
        var output = process.StandardOutput.ReadToEnd();
        var error = process.StandardError.ReadToEnd();
        process.WaitForExit();
        return (process.ExitCode, output + error);
    }
}
