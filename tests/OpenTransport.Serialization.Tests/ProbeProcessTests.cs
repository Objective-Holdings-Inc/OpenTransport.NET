// Copyright (c) 2026 Objective Holdings Inc.
// SPDX-License-Identifier: LicenseRef-Objective-Holdings-SAL-1.0
// Source-available, not open source. Use is subject to LICENSE.md in the repository root.
using System;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using TUnit.Core;

namespace OpenTransport.Serialization.Tests;

/// <summary>The drain branch of <see cref="ProbeProcess.Finish"/>: a probe's child keeps an output pipe open.</summary>
internal sealed class ProbeProcessTests
{
    // Short, so the test does not wait the two-minute default. The child holds the pipe for its whole sleep.
    private static readonly TimeSpan DrainLimit = TimeSpan.FromSeconds(10);

    private static readonly char[] Separators = { ' ', '\r', '\n' };

    [Test]
    public void ADrainHeldOpenByAChildAfterTheProcessExitsFailsWithoutKillingTheProcess()
    {
        var folder = Path.Combine(Path.GetTempPath(), "ot-drain-" + Guid.NewGuid().ToString("N"));
        _ = Directory.CreateDirectory(folder);
        try
        {
            var child = 0;
            var pidFile = Path.Combine(folder, "pids.txt");
            try
            {
                using var process = ProbeProcess.Start(Probe(folder, pidFile));
                var output = process.StandardOutput.ReadToEndAsync();
                var error = process.StandardError.ReadToEndAsync();

                string? message = null;
                try
                {
                    ProbeProcess.Finish(process, output, error, "the probe", DrainLimit);
                }
                catch (InvalidOperationException failure)
                {
                    message = failure.Message;
                }

                // The probe writes both ids before it exits; read the child id before asserting so a failing assertion
                // still ends it in finally.
                if (process.HasExited && File.Exists(pidFile))
                {
                    child = ReadProcessIds(pidFile)[1];
                }

                Expect.That(message is not null, "the drain limit did not fail the probe");
                Expect.That(
                    message!.Contains("was not killed", StringComparison.Ordinal),
                    "the failure did not say the process was not killed: " + message
                );
                Expect.That(process.HasExited, "the probe process should have exited");

                if (child == 0)
                {
                    child = ReadProcessIds(pidFile)[1];
                }

                using var alive = Find(child);
                Expect.That(
                    alive is not null && !alive.HasExited,
                    "the child that holds the output pipe should still be running, because nothing killed it"
                );
            }
            finally
            {
                if (child == 0 && File.Exists(pidFile))
                {
                    var parts = File.ReadAllText(pidFile)
                        .Split(Separators, StringSplitOptions.RemoveEmptyEntries);
                    if (
                        parts.Length == 2
                        && int.TryParse(
                            parts[1],
                            NumberStyles.Integer,
                            CultureInfo.InvariantCulture,
                            out var parsed
                        )
                    )
                    {
                        child = parsed;
                    }
                }

                if (child != 0)
                {
                    // The test's own child, ended by its process id; nothing else is touched.
                    using var started = Find(child);
                    if (started is not null)
                    {
                        _ = ProbeProcess.Kill(started);
                    }
                }
            }
        }
        finally
        {
            Directory.Delete(folder, recursive: true);
        }
    }

    [Test]
    public void AProcessThatExceedsItsLimitIsKilledAndNamesWhatTimedOut()
    {
        using var process = ProbeProcess.Start(Sleeper());
        try
        {
            var output = process.StandardOutput.ReadToEndAsync();
            var error = process.StandardError.ReadToEndAsync();

            string? message = null;
            try
            {
                ProbeProcess.Finish(
                    process,
                    output,
                    error,
                    "the slow probe",
                    limit: TimeSpan.FromSeconds(1)
                );
            }
            catch (InvalidOperationException failure)
            {
                message = failure.Message;
            }

            Expect.That(message is not null, "the process limit did not fail the slow probe");
            Expect.That(
                message!.Contains("the slow probe", StringComparison.Ordinal),
                "the failure did not name the probe: " + message
            );
            Expect.That(
                message.Contains("was killed", StringComparison.Ordinal),
                "the failure did not say the process was killed: " + message
            );
            Expect.That(process.HasExited, "the slow probe should have exited after being killed");
        }
        finally
        {
            _ = ProbeProcess.Kill(process);
        }
    }

    // The probe starts one child that sleeps and inherits the probe's output pipes, then writes "probe-id child-id"
    // to pidFile and exits. The pipes stay open after the probe exits, because the child still holds them.
    private static ProcessStartInfo Probe(string folder, string pidFile)
    {
        if (OperatingSystem.IsWindows())
        {
            var script = Path.Combine(folder, "probe.ps1");
            File.WriteAllText(
                script,
                "param([string]$PidFile)\r\n"
                    + "$child = Start-Process -FilePath powershell.exe -PassThru -NoNewWindow "
                    + "-ArgumentList '-NoProfile','-NonInteractive','-Command','Start-Sleep -Seconds 120'\r\n"
                    + "Set-Content -LiteralPath $PidFile -Value @($PID, $child.Id)\r\n"
            );
            var start = new ProcessStartInfo("powershell.exe")
            {
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
            };
            start.ArgumentList.Add("-NoProfile");
            start.ArgumentList.Add("-NonInteractive");
            start.ArgumentList.Add("-ExecutionPolicy");
            start.ArgumentList.Add("Bypass");
            start.ArgumentList.Add("-File");
            start.ArgumentList.Add(script);
            start.ArgumentList.Add(pidFile);
            return start;
        }

        var shell = new ProcessStartInfo("sh")
        {
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
        };
        shell.ArgumentList.Add("-c");
        shell.ArgumentList.Add("sleep 120 & echo $$ $! > \"$1\"");
        shell.ArgumentList.Add("sh");
        shell.ArgumentList.Add(pidFile);
        return shell;
    }

    private static ProcessStartInfo Sleeper()
    {
        if (OperatingSystem.IsWindows())
        {
            var start = new ProcessStartInfo("powershell.exe")
            {
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
            };
            start.ArgumentList.Add("-NoProfile");
            start.ArgumentList.Add("-NonInteractive");
            start.ArgumentList.Add("-Command");
            start.ArgumentList.Add("Start-Sleep -Seconds 120");
            return start;
        }

        var shell = new ProcessStartInfo("sh")
        {
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
        };
        shell.ArgumentList.Add("-c");
        shell.ArgumentList.Add("sleep 120");
        return shell;
    }

    // The two ids the probe wrote before it exited: the probe's, then the child's.
    private static int[] ReadProcessIds(string pidFile)
    {
        var parts = File.ReadAllText(pidFile)
            .Split(Separators, StringSplitOptions.RemoveEmptyEntries);
        Expect.That(parts.Length == 2, "the probe did not write two process ids to " + pidFile);
        return new[]
        {
            int.Parse(parts[0], CultureInfo.InvariantCulture),
            int.Parse(parts[1], CultureInfo.InvariantCulture),
        };
    }

    // A process by id, or null when no such process is running.
    private static Process? Find(int id)
    {
        try
        {
            return Process.GetProcessById(id);
        }
        catch (ArgumentException)
        {
            return null;
        }
    }
}
