// Copyright (c) 2026 Objective Holdings Inc.
// SPDX-License-Identifier: LicenseRef-Objective-Holdings-SAL-1.0
// Source-available, not open source. Use is subject to LICENSE.md in the repository root.
using System;
using System.Diagnostics;
using System.IO;
using System.Reflection;
using System.Threading.Tasks;
using TUnit.Core;

namespace OpenTransport.Session.WebTransport.Tests;

/// <summary>
/// The located OpenTransport.Quic checkout must contain <c>build/quic-pin.txt</c>. A missing checkout fails the
/// build, so this test does not skip.
/// </summary>
internal sealed class QuicPinTests
{
    [Test]
    public async Task QuicPin_CheckoutIsAtOrAfterThePinnedCommit()
    {
        var repo = FindRepo();
        var pinPath = Path.Combine(repo, "build", "quic-pin.txt");
        Expect.That(File.Exists(pinPath), $"build/quic-pin.txt was not found under {repo}.");
        var pin = (await File.ReadAllTextAsync(pinPath).Bound().ConfigureAwait(false)).Trim();
        Expect.That(
            pin.Length == 40 && IsHex(pin),
            $"build/quic-pin.txt must be one 40-digit commit id. It was '{pin}'."
        );

        var root = QuicRoot();
        Expect.That(
            !string.IsNullOrEmpty(root),
            "Assembly metadata OpenTransportQuicRoot is missing. The test project must import build/QuicReference.props, and a missing checkout must fail that build."
        );
        Expect.That(
            Directory.Exists(root),
            $"OpenTransportQuicRoot '{root}' is not a directory. The locator recorded a checkout that is not there."
        );

        var (code, error) = await GitAsync(root!, "merge-base", "--is-ancestor", pin, "HEAD")
            .Bound()
            .ConfigureAwait(false);
        if (code == 0)
        {
            return;
        }

        if (code == 1)
        {
            throw new InvalidOperationException(
                $"OpenTransport.Quic at {root} is behind pin {pin}. HEAD does not contain that commit."
            );
        }

        throw new InvalidOperationException(
            $"git merge-base --is-ancestor failed for {root} (exit {code}): {error}"
        );
    }

    private static string FindRepo()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null)
        {
            if (File.Exists(Path.Combine(dir.FullName, "OpenTransport.NET.slnx")))
            {
                return dir.FullName;
            }

            dir = dir.Parent;
        }

        throw new InvalidOperationException(
            $"OpenTransport.NET.slnx was not found above {AppContext.BaseDirectory}."
        );
    }

    private static string? QuicRoot()
    {
        foreach (
            var attribute in typeof(QuicPinTests).Assembly.GetCustomAttributes<AssemblyMetadataAttribute>()
        )
        {
            if (string.Equals(attribute.Key, "OpenTransportQuicRoot", StringComparison.Ordinal))
            {
                return attribute.Value;
            }
        }

        return null;
    }

    private static bool IsHex(string text)
    {
        foreach (var character in text)
        {
            if (character is < '0' or > '9' && character is < 'a' or > 'f')
            {
                return false;
            }
        }

        return true;
    }

    private static async Task<(int Code, string Error)> GitAsync(
        string repository,
        params string[] arguments
    )
    {
        var start = new ProcessStartInfo("git")
        {
            RedirectStandardError = true,
            RedirectStandardOutput = true,
            UseShellExecute = false,
        };
        start.ArgumentList.Add("-C");
        start.ArgumentList.Add(repository);
        foreach (var argument in arguments)
        {
            start.ArgumentList.Add(argument);
        }

        using var process = Process.Start(start);
        Expect.That(process is not null, "git did not start.");
        var stdout = process!.StandardOutput.ReadToEndAsync();
        var stderr = process.StandardError.ReadToEndAsync();
        await Task.WhenAll(stdout, stderr, process.WaitForExitAsync())
            .Within("git pin")
            .ConfigureAwait(false);
        _ = await stdout.Bound().ConfigureAwait(false);
        return (process.ExitCode, (await stderr.Bound().ConfigureAwait(false)).Trim());
    }
}
