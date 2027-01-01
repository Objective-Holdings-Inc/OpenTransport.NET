// Copyright (c) 2026 Objective Holdings Inc.
// SPDX-License-Identifier: LicenseRef-Objective-Holdings-SAL-1.0
// Source-available, not open source. Use is subject to LICENSE.md in the repository root.
using System;
using System.Threading;
using System.Threading.Tasks;

namespace OpenTransport.Session;

/// <summary>
/// Opt-in hook invoked inside a session hub's DI scope immediately before each dispatched hub
/// operation runs, after authentication, authorization, and rate-limit checks, and inside any
/// per-hub unary serialization gate (<see cref="OpenTransportHubAttribute.SequentialUnaryCalls"/>).
/// </summary>
/// <remarks>
/// <para>
/// Scope and exclusions: runs for unary, server-stream, client-stream, duplex, file-download, and
/// file-upload hub operations dispatched by generated session dispatchers. Record hub <c>Open</c>
/// and patch operations are driven directly by <see cref="SessionServer"/> (<see cref="IRecordHub"/>)
/// and do not invoke this hook. Hub operations served over REST do not invoke this hook either;
/// register <see cref="IOpenTransportCallScopeInitializer"/> for REST requests and hubless single
/// endpoints.
/// </para>
/// <para>
/// Concurrency: when <see cref="OpenTransportHubAttribute.SequentialUnaryCalls"/> is enabled, unary
/// calls run the hook inside the hub's unary gate. Streaming and file-transfer operations
/// (<c>server-stream</c>, <c>client-stream</c>, <c>duplex</c>, <c>file-download</c>,
/// <c>file-upload</c>) do not acquire that gate, so if a hub mixes those shapes with
/// <see cref="OpenTransportHubAttribute.SequentialUnaryCalls"/>, implementations must be safe against
/// concurrent invocations from those calls.
/// </para>
/// <para>
/// Fail-closed behavior: throwing any exception (other than cancellation caused by
/// <c>cancellationToken</c>) fails closed with 500 <c>internal-error</c> without consulting
/// <see cref="IOpenTransportExceptionMapper"/>; the exception text is never sent on the wire. When
/// no implementation is registered, generated dispatchers incur no per-operation DI lookup or
/// allocation overhead.
/// </para>
/// </remarks>
public interface IOpenTransportHubOperationHook
{
    /// <summary>Runs before a hub operation executes.</summary>
    /// <param name="services">The session's scoped service provider.</param>
    /// <param name="context">The transport-neutral call context.</param>
    /// <param name="operation">The catalog descriptor of the operation about to run.</param>
    /// <param name="cancellationToken">
    /// The call's <see cref="OperationCall.InputCancellationToken"/>: cancels on a peer stream reset, a
    /// refresh re-judge, a non-delivering close, a credential lapse or revocation, or the expiry of
    /// <see cref="SessionOptions.HeldInputDeadline"/>, while remaining uncancelled across a delivering
    /// peer close or lost connection until the hold ends (OT-SES-266).
    /// </param>
    ValueTask BeforeOperationAsync(
        IServiceProvider services,
        CallContext context,
        OperationDescriptor operation,
        CancellationToken cancellationToken
    );
}
