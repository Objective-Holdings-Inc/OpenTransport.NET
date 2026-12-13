// Copyright (c) 2026 Objective Holdings Inc.
// SPDX-License-Identifier: LicenseRef-Objective-Holdings-SAL-1.0
// Source-available, not open source. Use is subject to LICENSE.md in the repository root.
using System.Threading;
using System.Threading.Tasks;
using TUnit.Core;

namespace OpenTransport.Session.Tests;

internal sealed class PeerCloseTests
{
    [Test]
    public async Task OtSes240_PeerCloseIsVisibleBeforeTheControlReadReturns()
    {
        var pair = new MemoryDuplexPair();
        var read = pair.Server.Control.ReadAsync(CancellationToken.None).AsTask();
        var saw = new TaskCompletionSource<SessionCloseCode?>(
            TaskCreationOptions.RunContinuationsAsynchronously
        );
        _ = read.ContinueWith(
            _ => saw.TrySetResult(pair.Server.CloseCode),
            CancellationToken.None,
            TaskContinuationOptions.ExecuteSynchronously,
            TaskScheduler.Default
        );
        await pair
            .Client.CloseAsync(SessionCloseCode.AuthExpired, CancellationToken.None)
            .ConfigureAwait(false);
        var frame = await read.ConfigureAwait(false);
        Expect.That(frame.Length == 0, "The control read is empty after a close.");
        Expect.That(
            pair.Server.CloseCode == SessionCloseCode.AuthExpired,
            $"The peer close code is {pair.Server.CloseCode}."
        );
        var observed = await saw.Task.ConfigureAwait(false);
        Expect.That(
            observed == SessionCloseCode.AuthExpired,
            $"The code at the moment the read completed is {observed}."
        );
        Expect.That(
            pair.Client.CloseCode == SessionCloseCode.AuthExpired,
            "The side that closed keeps its code."
        );
    }

    [Test]
    public async Task OtSes201_FinishAloneLeavesThePeerCloseCodeUnset()
    {
        var pair = new MemoryDuplexPair();
        await pair.Client.Control.FinishAsync(CancellationToken.None).ConfigureAwait(false);
        var frame = await pair
            .Server.Control.ReadAsync(CancellationToken.None)
            .ConfigureAwait(false);
        Expect.That(frame.Length == 0, "A FIN ends the read.");
        Expect.That(pair.Server.CloseCode is null, "A FIN alone is not a close (OT-SES-201).");
        Expect.That(pair.Client.CloseCode is null, "Finish does not set the local close code.");
    }
}
