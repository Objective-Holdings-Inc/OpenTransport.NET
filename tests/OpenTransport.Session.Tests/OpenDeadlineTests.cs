// Copyright (c) 2026 Objective Holdings Inc.
// SPDX-License-Identifier: LicenseRef-Objective-Holdings-SAL-1.0
// Source-available, not open source. Use is subject to LICENSE.md in the repository root.
using System;
using System.Threading;
using System.Threading.Tasks;
using TUnit.Core;

namespace OpenTransport.Session.Tests;

/// <summary>The 10 s of an <c>OPEN</c> after a stream opened (section 12, OT-SES-340).</summary>
internal sealed class OpenDeadlineTests
{
    /// <summary>
    /// The 10 s count from the accept. A stream that waits for a pool thread (here, held before its task starts) has
    /// used them when the task gets to it, and is reset <c>timeout</c> at once, not 10 s after it starts.
    /// </summary>
    [Test]
    public async Task OtSes340_TheOpenDeadlineCountsFromTheAcceptNotFromTheTaskThatReadsIt()
    {
        await using var harness = SessionHarness.StartReady();
        await harness.HandshakeAsync().ConfigureAwait(false);
        var held = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        harness.Server.BeforeOperationStart = () =>
        {
            held.TrySetResult();
            release.Task.GetAwaiter().GetResult();
        };
        try
        {
            var stream = await harness
                .Duplex.Client.OpenStreamAsync(CancellationToken.None)
                .ConfigureAwait(false);
            await held.Task.WaitAsync(TimeSpan.FromSeconds(2)).ConfigureAwait(false);
            harness.Time.Advance(TimeSpan.FromSeconds(SessionLimits.OpenTimeoutSeconds));
            release.TrySetResult();

            await harness.WaitPeerResetAsync(stream, StreamResetCode.Timeout).ConfigureAwait(false);
            Expect.That(harness.Server.CloseCode is null, "session closed");
        }
        finally
        {
            release.TrySetResult();
        }
    }
}
