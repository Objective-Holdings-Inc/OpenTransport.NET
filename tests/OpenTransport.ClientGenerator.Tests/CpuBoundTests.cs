using System;
using System.Threading;
using System.Threading.Tasks;
using OpenTransport.Serialization.Tests;
using TUnit.Core;

namespace OpenTransport.ClientGenerator.Tests;

/// <summary>
/// #226: the bound of a CPU-bound check is CPU time. Work that spins is ended at its budget (the red case a wall-clock bound
/// also had, now independent of the speed of the host), work that waits spends none and is not ended for waiting, work that
/// ends is reported as finished, an exception of the work reaches the caller, and work that waits for ever is ended by the
/// idle limit.
/// </summary>
[NotInParallel]
internal sealed class CpuBoundTests
{
    [Test]
    public void WorkThatSpinsIsEndedAtItsCpuBudget()
    {
        using var stop = new CancellationTokenSource();
        var outcome = CpuBound.Run(
            () =>
            {
                while (!stop.IsCancellationRequested) { }
            },
            TimeSpan.FromMilliseconds(300)
        );
        stop.Cancel();
        Expect.That(outcome == CpuBound.Outcome.SpentItsBudget, outcome.ToString());
    }

    [Test]
    public void WorkThatOnlyWaitsSpendsNoCpuAndIsNotEndedForTheTimeItTakes()
    {
        // 3 s of the clock against a budget of 1 s of CPU: the work spends none of it, so a bound on the clock would end it
        // and a bound on CPU does not.
        var outcome = CpuBound.Run(
            () => Thread.Sleep(TimeSpan.FromSeconds(3)),
            TimeSpan.FromSeconds(1)
        );
        Expect.That(outcome == CpuBound.Outcome.Finished, outcome.ToString());
    }

    [Test]
    public void WorkThatEndsIsFinished()
    {
        var outcome = CpuBound.Run(() => _ = Math.Sqrt(2), TimeSpan.FromSeconds(30));
        Expect.That(outcome == CpuBound.Outcome.Finished, outcome.ToString());
    }

    [Test]
    public void AnExceptionOfTheWorkReachesTheCallerAndDoesNotEndTheProcess()
    {
        InvalidOperationException? thrown = null;
        try
        {
            _ = CpuBound.Run(
                () => throw new InvalidOperationException("of the work"),
                TimeSpan.FromSeconds(30)
            );
        }
        catch (InvalidOperationException ex)
        {
            thrown = ex;
        }

        Expect.That(thrown is { Message: "of the work" }, thrown?.Message ?? "nothing was thrown");
    }

    [Test]
    public void WorkThatWaitsForEverIsEndedByTheIdleLimit()
    {
        var never = new TaskCompletionSource();
        var outcome = CpuBound.Run(
            () => never.Task.Wait(),
            TimeSpan.FromSeconds(30),
            TimeSpan.FromSeconds(2)
        );
        never.SetResult();
        Expect.That(outcome == CpuBound.Outcome.Idle, outcome.ToString());
    }
}
