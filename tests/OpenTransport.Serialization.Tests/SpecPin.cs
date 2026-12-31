// Copyright (c) 2026 Objective Holdings Inc.
// SPDX-License-Identifier: LicenseRef-Objective-Holdings-SAL-1.0
// Source-available, not open source. Use is subject to LICENSE.md in the repository root.
using System;
using System.Collections.Concurrent;
using System.Diagnostics;
using System.IO;

namespace OpenTransport.Serialization.Tests;

/// <summary>
/// The spec revision these tests are written against: the commit in <c>build/spec-pin.txt</c>. Counts and ids that the
/// tests keep from the spec files hold for that commit only, so a spec checkout that is not that commit, or is that
/// commit with edited files, fails with the commit named, rather than as a count or a case that has no explanation.
/// <c>SpecLocator.Find</c> runs the check, so every test that reads the spec gets it.
/// </summary>
internal static class SpecPin
{
    private static readonly ConcurrentDictionary<string, bool> Verified = new(
        StringComparer.Ordinal
    );

    internal static string Read()
    {
        var root = RepositoryRoot();
        var pin = File.ReadAllText(Path.Combine(root, "build", "spec-pin.txt")).Trim();
        if (pin.Length != 40 || !IsLowerHex(pin))
        {
            throw new InvalidOperationException(
                $"build/spec-pin.txt must be one 40-digit commit id. It was '{pin}'."
            );
        }

        return pin;
    }

    /// <summary>
    /// <see cref="AssertCheckout(string)"/> once per spec folder and process: a spec folder that failed is checked
    /// again by the next caller, so every test that reads it fails with the message.
    /// </summary>
    internal static void AssertVerified(string spec)
    {
        if (Verified.ContainsKey(spec))
        {
            return;
        }

        AssertCheckout(spec);
        Verified[spec] = true;
    }

    /// <summary>
    /// Fails unless the spec checkout is exactly the pinned commit with no modified or untracked file; the message
    /// says older, newer, diverged or dirty.
    /// </summary>
    internal static void AssertCheckout(string spec) => AssertCheckout(spec, Read());

    internal static void AssertCheckout(string spec, string pin)
    {
        // An unpacked release tarball inside another repository would report the commit of that repository: the folder
        // must be the top of a checkout of its own (an empty prefix) for HEAD to say anything about the spec.
        var prefix = Git(spec, "rev-parse", "--show-prefix");
        var below = prefix.Output.Trim();
        if (prefix.Exit == 0 && below.Length > 0)
        {
            throw new InvalidOperationException(
                $"The spec folder {spec} is not a git checkout of its own: it lies inside another repository ({below} below its top), "
                    + "so its revision cannot be compared with the commit in build/spec-pin.txt. "
                    + "Check out the pinned commit of the spec repository there, or change the pin check to read a revision file that the tarball ships."
            );
        }

        var head = Git(spec, "rev-parse", "HEAD");
        if (head.Exit != 0)
        {
            throw new InvalidOperationException($"git rev-parse HEAD in {spec}: {head.Output}");
        }

        var current = head.Output.Trim();
        if (current == pin)
        {
            var status = Git(spec, "status", "--porcelain");
            if (status.Exit != 0)
            {
                throw new InvalidOperationException(
                    $"git status --porcelain in {spec} (exit {status.Exit}): {status.Output}"
                );
            }

            var changed = status.Output.Split('\n', StringSplitOptions.RemoveEmptyEntries).Length;
            if (changed > 0)
            {
                throw new InvalidOperationException(
                    $"The spec checkout {spec} is at {pin} that build/spec-pin.txt records, but {changed} file(s) are modified or untracked "
                        + "(git status --porcelain). The tests read the files of that commit: restore them."
                );
            }

            return;
        }

        var newer = Git(spec, "merge-base", "--is-ancestor", pin, current);
        if (newer.Exit == 0)
        {
            throw new InvalidOperationException(
                $"The spec checkout {spec} is at {current}, newer than {pin} that build/spec-pin.txt records. "
                    + "Check out that commit, or move the pin together with the counts that depend on it."
            );
        }

        if (newer.Exit != 1)
        {
            throw new InvalidOperationException(
                $"The spec checkout {spec} is at {current}; git merge-base --is-ancestor {pin} {current} failed (exit {newer.Exit}): {newer.Output}"
            );
        }

        var older = Git(spec, "merge-base", "--is-ancestor", current, pin);
        if (older.Exit == 0)
        {
            throw new InvalidOperationException(
                $"The spec checkout {spec} is at {current}, older than {pin} that build/spec-pin.txt records. "
                    + "Fetch and check out that commit."
            );
        }

        if (older.Exit == 1)
        {
            throw new InvalidOperationException(
                $"The spec checkout {spec} is at {current}, diverged from {pin} that build/spec-pin.txt records "
                    + "(neither contains the other). Check out that commit."
            );
        }

        throw new InvalidOperationException(
            $"The spec checkout {spec} is at {current}; git merge-base --is-ancestor {current} {pin} failed (exit {older.Exit}): {older.Output}"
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

        using var process = ProbeProcess.Start(start);

        // Both pipes are drained at once, so a command that fills one while the other is read cannot block.
        var error = process.StandardError.ReadToEndAsync();
        var output = process.StandardOutput.ReadToEndAsync();
        ProbeProcess.Finish(process, output, error, $"git {string.Join(' ', arguments)}");
        return (process.ExitCode, output.GetAwaiter().GetResult() + error.GetAwaiter().GetResult());
    }
}
