using System;
using System.Diagnostics.CodeAnalysis;
using System.Threading;
using System.Threading.Tasks;

namespace OpenTransport.Session;

/// <summary>
/// Server-side publish/subscribe backplane for multi-host session fan-out and subject revocation.
/// Group and user identifiers remain strictly server-side and never travel on the session wire (OT-SES-601).
/// Delivery to each local subscriber is bounded and non-blocking so one slow or faulting subscriber never
/// stalls other subscribers or the backplane subscriber loop (OT-SES-613).
/// </summary>
public interface ISessionBackplane : IAsyncDisposable
{
    /// <summary>
    /// Raised when the backplane recovers its underlying subscription connection after an interruption,
    /// allowing hosts to trigger application-level cursor resync.
    /// </summary>
    [SuppressMessage(
        "Design",
        "CA1003:Use generic EventHandler",
        Justification = "A reconnection signal carries no payload; an EventArgs wrapper would add a type with no extra data."
    )]
    event Action? Reconnected;

    /// <summary>
    /// Publishes an opaque event payload to every subscriber of <paramref name="group"/> across all hosts
    /// using fire-and-forget semantics. Group keys are opaque server-side identifiers (including per-user
    /// groups so private events never broadcast to a shared group).
    /// </summary>
    /// <param name="group">Opaque, non-empty server-side group identifier.</param>
    /// <param name="payload">Opaque event payload bytes.</param>
    /// <param name="cancellationToken">Cancels the publish operation.</param>
    /// <returns>A task that completes when the payload has been handed to the backplane.</returns>
    ValueTask PublishAsync(
        string group,
        ReadOnlyMemory<byte> payload,
        CancellationToken cancellationToken = default
    );

    /// <summary>
    /// Subscribes one local connection or viewer to <paramref name="group"/>. The callback receives each
    /// published payload through an isolated, bounded, non-blocking delivery queue and may project distinct
    /// per-viewer wire bytes before writing to its client channel. Disposing the returned handle unsubscribes
    /// cleanly.
    /// </summary>
    /// <param name="group">Opaque, non-empty server-side group identifier.</param>
    /// <param name="onMessage">Per-subscriber delivery and projection callback.</param>
    /// <param name="cancellationToken">Cancels the subscribe operation.</param>
    /// <returns>An async disposable handle that removes the subscription when disposed.</returns>
    ValueTask<IAsyncDisposable> SubscribeAsync(
        string group,
        Func<ReadOnlyMemory<byte>, CancellationToken, ValueTask> onMessage,
        CancellationToken cancellationToken = default
    );

    /// <summary>
    /// Publishes a subject revocation signal so every host invokes its registered revocation handlers for
    /// (<paramref name="subject"/>, <paramref name="issuer"/>).
    /// </summary>
    /// <param name="subject">Non-empty subject identifier to revoke.</param>
    /// <param name="issuer">Non-empty issuer identifier of the subject.</param>
    /// <param name="cancellationToken">Cancels the publish operation.</param>
    /// <returns>A task that completes when the revocation signal has been handed to the backplane.</returns>
    ValueTask PublishRevokeSubjectAsync(
        string subject,
        string issuer,
        CancellationToken cancellationToken = default
    );

    /// <summary>
    /// Registers a local handler to invoke whenever a subject revocation signal arrives from any host.
    /// Disposing the returned handle unregisters the handler cleanly.
    /// </summary>
    /// <param name="onRevoke">Callback receiving <c>(subject, issuer, cancellationToken)</c>.</param>
    /// <param name="cancellationToken">Cancels the registration operation.</param>
    /// <returns>An async disposable handle that removes the handler when disposed.</returns>
    ValueTask<IAsyncDisposable> SubscribeRevocationsAsync(
        Func<string, string, CancellationToken, ValueTask> onRevoke,
        CancellationToken cancellationToken = default
    );
}
