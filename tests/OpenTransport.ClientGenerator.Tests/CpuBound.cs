using System;
using System.Diagnostics;
using System.Threading;
using System.Threading.Tasks;

namespace OpenTransport.ClientGenerator.Tests;

/// <summary>
/// Runs work on a thread and bounds it by the CPU time the process spends, not by the clock (#226): work that loops spends
/// CPU and is ended at its budget however fast the host is, and work that is merely starved of CPU by a busy host spends
/// none and is never ended for waiting. The process-wide CPU time is what the runtime offers on every platform it supports
/// (not a browser or a mobile app), so a test that uses this runs alone (<c>[NotInParallel]</c> with no key), and the CPU of
/// the work is the CPU of the process. Work that does not end leaves its thread behind, a thread that the end of
/// the process stops: a failed run keeps spending CPU until then, and a test that follows it in the same process sees it.
/// </summary>
internal static class CpuBound
{
    private static readonly TimeSpan Slice = TimeSpan.FromMilliseconds(50);

    /// <summary>The longest the process may spend next to no CPU before the work that has not ended is called idle: a deadlock, not a slow host.</summary>
    private static readonly TimeSpan IdleLimit = TimeSpan.FromMinutes(10);

    /// <summary>The share of the idle window in CPU that still counts as idle: the runtime's own background work is a few percent.</summary>
    private const double IdleShare = 0.10;

    /// <summary>The outcome of one bounded run.</summary>
    internal enum Outcome
    {
        /// <summary>The work ended.</summary>
        Finished,

        /// <summary>The work spent its CPU budget and had not ended: it loops.</summary>
        SpentItsBudget,

        /// <summary>The process spent next to no CPU for the idle limit while the work had not ended: it waits for ever.</summary>
        Idle,
    }

    /// <summary>Runs <paramref name="work"/> on its own thread; ends the wait at its CPU budget or when it has been idle too long.</summary>
    /// <param name="work">The work. An exception it throws is thrown again here, on the caller.</param>
    /// <param name="cpuBudget">The CPU time the process may spend while the work runs.</param>
    /// <returns>How the run ended.</returns>
    internal static Outcome Run(Action work, TimeSpan cpuBudget) => Run(work, cpuBudget, IdleLimit);

    /// <summary>As <see cref="Run(Action, TimeSpan)"/> with the idle limit given, for the test of the guard itself.</summary>
    internal static Outcome Run(Action work, TimeSpan cpuBudget, TimeSpan idleLimit)
    {
        ArgumentNullException.ThrowIfNull(work);

        // A task of its own thread: an exception of the work is kept in it and thrown again on the caller, and never ends the process.
        var task = Task.Factory.StartNew(
            work,
            CancellationToken.None,
            TaskCreationOptions.LongRunning,
            TaskScheduler.Default
        );
        var started = Environment.CpuUsage.TotalTime;
        var windowCpu = started;
        var windowStart = Stopwatch.GetTimestamp();
        // Waited for through a task that ends when the work does, however it ends: waiting on the task itself throws its fault.
        var ended = task.ContinueWith(
            static _ => { },
            CancellationToken.None,
            TaskContinuationOptions.None,
            TaskScheduler.Default
        );
        while (!ended.Wait(Slice))
        {
            var cpu = Environment.CpuUsage.TotalTime;
            if (cpu - started > cpuBudget)
            {
                return Outcome.SpentItsBudget;
            }

            // The work is idle when the process spent next to no CPU in a whole window of the idle limit; CPU that is spent
            // in the window starts the next one.
            if (Stopwatch.GetElapsedTime(windowStart) >= idleLimit)
            {
                if (cpu - windowCpu < idleLimit * IdleShare)
                {
                    return Outcome.Idle;
                }

                windowStart = Stopwatch.GetTimestamp();
                windowCpu = cpu;
            }
        }

        task.GetAwaiter().GetResult();
        return Outcome.Finished;
    }
}
