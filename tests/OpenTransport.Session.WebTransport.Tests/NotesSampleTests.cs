// Copyright (c) 2026 Objective Holdings Inc.
// SPDX-License-Identifier: LicenseRef-Objective-Holdings-SAL-1.0
// Source-available, not open source. Use is subject to LICENSE.md in the repository root.
using System;
using System.Globalization;
using System.Threading;
using System.Threading.Tasks;
using OpenTransport.Samples.Notes;
using OpenTransport.Session;
using TUnit.Core;

namespace OpenTransport.Session.WebTransport.Tests;

/// <summary>
/// The notes sample over a real loopback WebTransport session. The certificate helper is this
/// project's. The sample does not reference it.
/// </summary>
[NotInParallel("session-webtransport")]
internal sealed class NotesSampleTests
{
    [Test]
    public async Task UnaryRecordPushAndScheduledRefresh()
    {
        var certificate = LoopbackCertificate.Create();
        try
        {
            var time = new ManualTimeProvider(
                new DateTimeOffset(2026, 6, 1, 0, 0, 0, TimeSpan.Zero)
            );
            var tokens = new NotesTokens(time, TimeSpan.FromSeconds(300));
            var refreshed = new TaskCompletionSource<TimeSpan>(
                TaskCreationOptions.RunContinuationsAsynchronously
            );
            // Holds the server's OnCredentialRefreshed hook. The server runs it after REFRESHED is on
            // the wire (OT-SES-260), so the client event can come first; the gate makes that order certain.
            using var hookGate = new ManualResetEventSlim(false);
            var loop = await NotesLoop
                .RunAsync(
                    certificate,
                    time,
                    tokens,
                    static async server =>
                        Expect.That(
                            await NotesBindings
                                .WhenClientReady_NotesAsync(server, CancellationToken.None)
                                .ConfigureAwait(false),
                            "the notes client channel is not ready"
                        ),
                    () =>
                    {
                        if (!hookGate.Wait(TestBounds.Limit))
                        {
                            throw new TimeoutException(
                                "The test did not release the refresh hook."
                            );
                        }
                    },
                    CancellationToken.None
                )
                .Bound()
                .ConfigureAwait(false);
            await using (loop.ConfigureAwait(false))
            {
                Expect.That(
                    loop.UnaryText == "5f0c8a1e-2b3d-4c5e-8f9a-0b1c2d3e4f50",
                    loop.UnaryText
                );
                Expect.That(loop.OpenedText == "draft", loop.OpenedText);
                Expect.That(loop.EditedText == "revised", loop.EditedText);
                Expect.That(loop.PushText == "ping", loop.PushText ?? "null");
                var lifetime =
                    loop.Client.Lifetime
                    ?? throw new InvalidOperationException("The handshake did not set a lifetime.");
                Expect.That(lifetime == TimeSpan.FromSeconds(300), lifetime.ToString());
                var margin = TimeSpan.FromMinutes(SessionLimits.RefreshBeforeExpirationMinutes);
                var delay = RefreshSchedule.Delay(lifetime, margin);
                Expect.That(delay == TimeSpan.FromSeconds(150), delay.ToString());
                loop.Client.AuthenticationRefreshed += lifetime => refreshed.TrySetResult(lifetime);
                try
                {
                    time.Advance(delay);
                    var next = await refreshed.Task.Bound().ConfigureAwait(false);
                    Expect.That(next == TimeSpan.FromSeconds(300), next.ToString());
                    // The server stores the new principal before it writes REFRESHED; the hook is still held.
                    var stored = loop.Server.Principal;
                    Expect.That(
                        stored?.IssuedAt == time.GetUtcNow(),
                        stored?.IssuedAt?.ToString("O", CultureInfo.InvariantCulture) ?? "null"
                    );
                    Expect.That(!loop.Refreshed.First.IsCompleted, "the hook ran past its gate");
                }
                finally
                {
                    hookGate.Set();
                }

                var seen = await loop.Refreshed.First.Bound().ConfigureAwait(false);
                Expect.That(seen.Subject == PlaceholderCredentialValidator.Subject, seen.Subject);
                Expect.That(seen.IssuedAt == time.GetUtcNow(), "the hook saw an older principal");
                var after = await NotesClient
                    .EditAsync(loop.Record, "after", CancellationToken.None)
                    .Bound()
                    .ConfigureAwait(false);
                Expect.That(after == "after", after);
                Expect.That(loop.Client.CloseCode is null, "client closed");
                Expect.That(loop.Server.CloseCode is null, "server closed");
            }
        }
        finally
        {
            certificate.Dispose();
        }
    }
}
