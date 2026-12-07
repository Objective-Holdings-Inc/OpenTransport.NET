using System;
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
                time.Advance(delay);
                var next = await refreshed.Task.Bound().ConfigureAwait(false);
                Expect.That(next == TimeSpan.FromSeconds(300), next.ToString());
                Expect.That(
                    loop.Refreshed.Principal?.Subject == PlaceholderCredentialValidator.Subject,
                    loop.Refreshed.Principal?.Subject ?? "null"
                );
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
