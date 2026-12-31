// Copyright (c) 2026 Objective Holdings Inc.
// SPDX-License-Identifier: LicenseRef-Objective-Holdings-SAL-1.0
// Source-available, not open source. Use is subject to LICENSE.md in the repository root.
using System;
using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.Threading.Tasks;

namespace OpenTransport.Serialization.Tests;

/// <summary>
/// The bound on every probe process. A probe must exit, and both of its output pipes must close, within the limits
/// below. A process that does not exit is killed with its tree and the probe fails, naming the process, so a hung build
/// cannot hang the test session. A process that exits but leaves a pipe open is not killed, because it has already
/// exited and its children cannot be reached from here; the probe fails instead. <see cref="Start"/> sets the build
/// environment for every probe. Linked into each test project that runs a probe (<c>ProbeSources</c>, <c>SpecPin</c>).
/// It depends on nothing else in the test code, so it compiles in each test project.
/// </summary>
internal static class ProbeProcess
{
    /// <summary>How long a probe process may run before it is killed.</summary>
    internal static readonly TimeSpan Limit = TimeSpan.FromMinutes(15);

    /// <summary>How long the output pipes may take to close after the process exits.</summary>
    internal static readonly TimeSpan DrainLimit = TimeSpan.FromMinutes(2);

    /// <summary>How long a killed process may take to exit, so that the files it held are released.</summary>
    internal static readonly TimeSpan KillWait = TimeSpan.FromSeconds(30);

    /// <summary>
    /// Starts a probe process with the environment every probe uses. MSBuild does not reuse a node or use a build
    /// server, and C# compiles in the build itself rather than in a shared compiler server
    /// (<c>UseSharedCompilation=false</c>), so a build leaves no MSBuild node or compiler server running.
    /// </summary>
    internal static Process Start(ProcessStartInfo start)
    {
        start.Environment["MSBUILDDISABLENODEREUSE"] = "1";
        start.Environment["DOTNET_CLI_USE_MSBUILD_SERVER"] = "0";
        start.Environment["UseSharedCompilation"] = "false";
        start.Environment["DOTNET_CLI_TELEMETRY_OPTOUT"] = "1";
        return Process.Start(start)
            ?? throw new InvalidOperationException(start.FileName + " could not be started");
    }

    /// <summary>
    /// Waits for the process to exit, then for both output reads to finish. The reads are the tasks started right after
    /// the process started (<c>ReadToEndAsync</c>), so both pipes are drained at once. When the call returns,
    /// <c>output.Result</c> and <c>error.Result</c> do not block, and <c>process.ExitCode</c> is set.
    /// <list type="bullet">
    /// <item>
    /// If the process does not exit within <paramref name="limit"/> (by default <see cref="Limit"/>), it is killed with
    /// its tree and the call throws.
    /// </item>
    /// <item>
    /// If it exits but the pipes do not close within <paramref name="drainLimit"/> (by default
    /// <see cref="DrainLimit"/>), the call throws. The process has already exited, so it is not killed, and a child
    /// process that still holds a pipe keeps running. The message says so.
    /// </item>
    /// </list>
    /// The exception names <paramref name="what"/>.
    /// </summary>
    internal static void Finish(
        Process process,
        Task<string> output,
        Task<string> error,
        string what,
        TimeSpan? drainLimit = null,
        TimeSpan? limit = null
    )
    {
        var runLimit = limit ?? Limit;
        var drain = drainLimit ?? DrainLimit;
        if (!process.WaitForExit(runLimit))
        {
            var killed = Kill(process);
            var stillRunning = killed && !process.HasExited;
            throw new InvalidOperationException(
                $"{what} did not exit within {Describe(runLimit)}; it {Outcome(killed)}"
                    + (
                        stillRunning
                            ? $", and had not exited {Describe(KillWait)} later"
                            : string.Empty
                    )
                    + "."
            );
        }

        if (!Task.WaitAll(new[] { output, error }, drain))
        {
            throw new InvalidOperationException(
                $"{what} exited, but its output stayed open for more than {Describe(drain)}. "
                    + "The process had already exited, so it was not killed; "
                    + "a child process may still hold the output open."
            );
        }

        process.WaitForExit();
    }

    /// <summary>
    /// Kills a process and its children. Returns true when the kill was sent, and false when the process had already
    /// exited, in which case nothing was signalled.
    /// </summary>
    internal static bool Kill(Process process)
    {
        if (process.HasExited)
        {
            return false;
        }

        try
        {
            process.Kill(entireProcessTree: true);
        }
        catch (InvalidOperationException) when (process.HasExited)
        {
            return false;
        }
        catch (Win32Exception) when (process.HasExited)
        {
            return false;
        }
        catch (AggregateException) when (process.HasExited)
        {
            // A descendant exited concurrently while signalling the tree; the root has exited.
            _ = process.WaitForExit(KillWait);
            return true;
        }
        catch
        {
            if (!process.HasExited)
            {
                _ = process.WaitForExit(KillWait);
            }

            throw;
        }

        // Bounded: files the process held are released once it has exited, and a caller may delete them next.
        _ = process.WaitForExit(KillWait);
        return true;
    }

    /// <summary>What happened to a process a probe had to stop, as the words after "it" in a failure message.</summary>
    internal static string Outcome(bool killed) =>
        killed ? "was killed" : "exited before the kill, so nothing was killed";

    /// <summary>A time limit as it reads in a failure message: minutes when whole, otherwise seconds.</summary>
    internal static string Describe(TimeSpan span) =>
        span.TotalSeconds % 60 == 0
            ? string.Create(CultureInfo.InvariantCulture, $"{span.TotalMinutes} minutes")
            : string.Create(CultureInfo.InvariantCulture, $"{span.TotalSeconds} seconds");
}
