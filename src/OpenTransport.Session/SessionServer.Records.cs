// Copyright (c) 2026 Objective Holdings Inc.
// SPDX-License-Identifier: LicenseRef-Objective-Holdings-SAL-1.0
// Source-available, not open source. Use is subject to LICENSE.md in the repository root.
using System;
using System.Collections.Generic;
using System.Diagnostics.CodeAnalysis;
using System.Threading;
using System.Threading.Tasks;

namespace OpenTransport.Session;

public sealed partial class SessionServer
{
    /// <summary>
    /// Bytes this session still holds against the one session cap: copies queued to send, and bytes a write
    /// has not finished sending (OT-SES-613, OT-SES-950).
    /// </summary>
    internal int QueuedBytes => _buffer.Held;

    /// <summary>
    /// Queues the whole record for every live stream of <paramref name="operationKey"/> and <paramref name="id"/>.
    /// A slow reader keeps one pending record (OT-SES-701). This does not wait for the peer to read.
    /// </summary>
    /// <param name="operationKey">The record <c>Open</c> key.</param>
    /// <param name="id">The record.</param>
    /// <param name="payload">The encoded record. It is copied.</param>
    /// <exception cref="ArgumentException">
    /// <paramref name="operationKey"/> is empty, or <paramref name="payload"/> is empty: no encoded value is empty.
    /// </exception>
    public void PublishRecord(string operationKey, Guid id, ReadOnlyMemory<byte> payload)
    {
        ArgumentException.ThrowIfNullOrEmpty(operationKey);
        if (payload.IsEmpty)
        {
            throw new ArgumentException("An encoded record is never empty.", nameof(payload));
        }

        var copy = payload.ToArray();
        foreach (var stream in FindRecordStreams(operationKey, id))
        {
            OfferSnapshot(stream, copy);
        }
    }

    /// <summary>
    /// Ends every live stream of <paramref name="operationKey"/> and <paramref name="id"/> because the record
    /// ceased to exist by another writer: the deletion case, then <c>END</c> (OT-SES-704). Changes published
    /// after it are not sent. This does not wait for the peer to read.
    /// </summary>
    /// <param name="operationKey">The record <c>Open</c> key.</param>
    /// <param name="id">The record.</param>
    /// <param name="payload">
    /// The encoded deletion case of the response union. It is copied. When the union declares no deletion
    /// case, pass an empty payload: <c>END</c> alone ends each stream (OT-SES-704 "if it declares one").
    /// </param>
    public void PublishRecordGone(string operationKey, Guid id, ReadOnlyMemory<byte> payload)
    {
        ArgumentException.ThrowIfNullOrEmpty(operationKey);
        var copy = payload.ToArray();
        foreach (var stream in FindRecordStreams(operationKey, id))
        {
            OfferStrict(stream, copy, ends: true, problem: null);
        }
    }

    private List<LiveStream> FindRecordStreams(string operationKey, Guid id)
    {
        List<LiveStream>? found = null;
        lock (_gate)
        {
            foreach (var stream in _live)
            {
                if (
                    stream.Mailbox is not null
                    && stream.RecordId == id
                    && string.Equals(stream.Descriptor.Key, operationKey, StringComparison.Ordinal)
                )
                {
                    found ??= [];
                    found.Add(stream);
                }
            }
        }

        if (found is null)
        {
            return [];
        }

        AfterRecordPublishScan?.Invoke();
        return found;
    }

    [SuppressMessage(
        "Design",
        "CA1031:Do not catch general exception types",
        Justification = "OT-SES-410: a hub Open that throws is 500 internal-error with a null detail. OT-SES-259: a re-judge that already owns the stream writes the one ending, and a write that loses that race is observed here. The exception text is not a wire value."
    )]
    private async Task DriveRecordAsync(
        IDuplexStream stream,
        OperationDescriptor descriptor,
        Open open,
        SessionPrincipal principal,
        long principalVersion,
        IRecordHub hub,
        Action<LiveStream> register,
        CancellationToken cancellationToken
    )
    {
        // The descriptor of a record hub's Open has the one slot of a nullable uuid, and the OPEN was decoded against it:
        // its value is a uuid or null.
        var requested = (open.Parameters[0].Value as SlotValue.UuidValue)?.Value;

        // OT-SES-253: a duplex whose server direction has not ended is re-judged at REFRESHED.
        // The open is that stream, so it joins the set before OpenAsync can outlast a refresh.
        var live = CreateLive(descriptor, stream);
        live.RecordHub = hub;
        if (requested is Guid known)
        {
            // A change or a deletion another writer publishes while OpenAsync runs is held here and goes
            // after the record (OT-SES-700, OT-SES-701, OT-SES-704). A created record has no id to publish to yet.
            // Until the hub returns the record, what is held is not charged and nothing is reset or closed, so a
            // refused open reveals nothing (OT-SES-700).
            live.RecordId = known;
            live.Mailbox = new RecordMailbox { Opening = true };
        }

        register(live);
        BeforeLiveJoin?.Invoke();
        var (joinOutcome, joined, joinedVersion) = await TryJoinLiveAsync(
                live,
                descriptor,
                principalVersion,
                principal,
                cancellationToken
            )
            .ConfigureAwait(false);
        if (joinOutcome == AuthorizationOutcome.Ending)
        {
            return;
        }

        if (joinOutcome != AuthorizationOutcome.Allow)
        {
            // OT-SES-253: a refresh stored since the open was judged withdrew authorization, and its snapshot of the
            // set did not hold this stream. The hub is not asked to create or open anything for that principal.
            await WriteStreamProblemAsync(
                    stream,
                    joinOutcome == AuthorizationOutcome.Deny
                        ? ProblemCodes.Forbidden
                        : ProblemCodes.InternalError,
                    cancellationToken
                )
                .ConfigureAwait(false);
            return;
        }

        if (joined is null)
        {
            await WriteStreamProblemAsync(stream, ProblemCodes.Unauthenticated, cancellationToken)
                .ConfigureAwait(false);
            return;
        }

        var reportContext = new CallContext(
            descriptor.Key,
            joined,
            CallContext.FromSession(_transport.Transport),
            _transport.Codec,
            _transport.RemoteAddress
        );
        using var callStop = CancellationTokenSource.CreateLinkedTokenSource(
            cancellationToken,
            live.CallCts.Token
        );
        // The hub's token is cancelled at once when the session ends; callStop goes on while what had arrived is held
        // (OT-SES-266).
        using var handlerStop = CancellationTokenSource.CreateLinkedTokenSource(
            _sessionToken,
            live.CallCts.Token
        );
        if (_transport.CloseCode is not null)
        {
            await handlerStop.CancelAsync().ConfigureAwait(false);
        }

        RecordOpenResult opened;
        try
        {
            opened = await hub.OpenAsync(requested, joined, _transport.Codec, handlerStop.Token)
                .ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (handlerStop.IsCancellationRequested)
        {
            // The re-judge, a reset or the end of the session cancelled the call, and the one that did owns the ending.
            return;
        }
        catch (Exception ex)
        {
            // A cancellation the call token did not cause is the hub's own failure (OT-SES-410). Nothing else
            // writes before hub.OpenAsync returns. The session token bounds the write, so a peer
            // that stopped reading cannot hold the operation slot past the session (OpenTransport.NET-archive#119).
            var mapped = await MapUnhandledExceptionAsync(
                    descriptor,
                    reportContext,
                    ex,
                    transportWriteFault: false,
                    willWriteProblem: true,
                    peerStream: null,
                    ownerStopping: live.Stopping,
                    handlerStop.Token
                )
                .ConfigureAwait(false);
            if (IsEnding() || live.Stopping || callStop.IsCancellationRequested)
            {
                return;
            }

            await WriteProblemOnceAsync(
                    stream,
                    live,
                    mapped,
                    cancellationToken,
                    reportContext: reportContext
                )
                .ConfigureAwait(false);
            return;
        }

        if (live.Stopping || callStop.IsCancellationRequested)
        {
            return;
        }

        if (opened.Kind == RecordOpenKind.NotFound)
        {
            await WriteProblemOnceAsync(
                    stream,
                    live,
                    ProblemCodes.RecordNotFound,
                    cancellationToken,
                    reportContext: reportContext
                )
                .ConfigureAwait(false);
            return;
        }

        if (opened.Kind == RecordOpenKind.Forbidden)
        {
            await WriteProblemOnceAsync(
                    stream,
                    live,
                    ProblemCodes.Forbidden,
                    cancellationToken,
                    reportContext: reportContext
                )
                .ConfigureAwait(false);
            return;
        }

        if (requested is Guid asked && opened.Id != asked)
        {
            // OpenTransport.NET-archive#175: IRecordHub.OpenAsync opens the record with the id asked for. A hub that opened another one
            // broke that contract: a fault of the hub (OT-SES-410). What was held for the asked id while the
            // hub ran belongs to no stream now and is dropped.
            lock (_gate)
            {
                ReleaseLiveQueueLocked(live);
            }

            await WriteProblemOnceAsync(
                    stream,
                    live,
                    ProblemCodes.InternalError,
                    cancellationToken,
                    reportContext: reportContext
                )
                .ConfigureAwait(false);
            return;
        }

        // No encoded value is empty: a hub that opens a record with an empty first message broke its contract (OT-SES-410).
        var payload = opened.Payload.ToArray();
        if (payload.Length == 0)
        {
            await WriteProblemOnceAsync(
                    stream,
                    live,
                    ProblemCodes.InternalError,
                    cancellationToken,
                    reportContext: reportContext
                )
                .ConfigureAwait(false);
            return;
        }

        if (payload.Length > SessionLimits.MessagePayload)
        {
            await ResetOnceAsync(live, StreamResetCode.TooLarge, cancellationToken)
                .ConfigureAwait(false);
            return;
        }

        SessionPrincipal? latest;
        long latestVersion;
        lock (_gate)
        {
            // The open stays opening until it is authorized below: what another writer publishes meanwhile is held,
            // and nothing is reset or closed before the read check has passed (OT-SES-700).
            live.RecordId = opened.Id;
            latest = _principal;
            latestVersion = _principalVersion;
            live.Mailbox ??= new RecordMailbox { Opening = true };
        }

        // A refresh that stored after the open read the principal and before the id was set was not seen by the
        // re-judge as a stream with a record: a create has no id until now, and a stream that joined the set after the
        // refresh took its snapshot was not in it (OT-SES-253, OT-SES-700). The id is set under the lock that read
        // the principal, so every refresh stored before it is judged here, and one stored after it finds the id.
        if (latestVersion != joinedVersion)
        {
            bool allowed;
            // This check is the re-judge of this stream, so the one deadline of OT-SES-259 bounds it, from before the
            // check starts, and the PROBLEM that follows a denial: `bound` is the session token and that deadline, and
            // not the call token, which the claim of the ending cancels.
            using var bound = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            using var deadline = ArmRejudgeDeadline(bound);
            using var readStop = CancellationTokenSource.CreateLinkedTokenSource(
                callStop.Token,
                bound.Token
            );
            var read = Task.Run(async () =>
                latest is { } now
                && descriptor.Roles is not null
                && await _options
                    .Authorizer.AuthorizeAsync(now, descriptor, readStop.Token)
                    .ConfigureAwait(false)
                && !Refusing
                && hub.MayRead(opened.Id, now)
            );
            try
            {
                allowed = await read.WaitAsync(readStop.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (callStop.IsCancellationRequested)
            {
                Observe(read);
                return;
            }
            catch (OperationCanceledException) when (readStop.IsCancellationRequested)
            {
                // The deadline passed first: the stream is reset and no PROBLEM follows (OT-SES-259, OT-SES-501).
                Observe(read);
                if (Refusing)
                {
                    return;
                }

                await ResetOnceAsync(live, StreamResetCode.InternalError, cancellationToken)
                    .ConfigureAwait(false);
                return;
            }
            catch (Exception)
            {
                Observe(read);
                if (Refusing)
                {
                    return;
                }

                await WriteProblemOnceAsync(
                        stream,
                        live,
                        ProblemCodes.InternalError,
                        cancellationToken,
                        reportContext: reportContext
                    )
                    .ConfigureAwait(false);
                return;
            }

            if (Refusing)
            {
                return;
            }

            if (!allowed)
            {
                await WriteProblemOnceAsync(
                        stream,
                        live,
                        ProblemCodes.Forbidden,
                        bound.Token,
                        boundedByRejudge: true
                    )
                    .ConfigureAwait(false);
                return;
            }
        }

        bool oversized;
        bool overload;
        lock (_gate)
        {
            if (Refusing)
            {
                return;
            }

            var box = live.Mailbox!;
            box.Opening = false;
            oversized = box.OversizedWhileOpening;
            overload = !oversized && !TryChargeOpenedLocked(box, payload);
            foreach (var held in box.Strict)
            {
                if (held.Ends)
                {
                    // An ending that came in while the open ran has the terminal write deadline from the moment the record
                    // is first sent, not from the open, during which nothing reaches the wire (OT-SES-700, OT-SES-944).
                    live.ArmEndingDeadline();
                    break;
                }
            }
        }

        if (oversized)
        {
            // An oversized change arrived while the open ran. The open is authorized now, so it resets the
            // stream, as it would have after the record (OT-SES-501).
            await ResetOnceAsync(live, StreamResetCode.TooLarge, cancellationToken)
                .ConfigureAwait(false);
            return;
        }

        if (overload)
        {
            CloseFireAndForget(SessionCloseCode.Overloaded);
            return;
        }
        // OT-SES-266: the reader is not stopped by the end of the session, so the patches that had arrived still reach the
        // hub, with its cancellation signalled.
        using var readerStop = CancellationTokenSource.CreateLinkedTokenSource(
            live.CallCts.Token,
            _holdToken
        );
        var reading = ReadRecordAsync(live, hub, opened.Id, handlerStop.Token, readerStop.Token);
        try
        {
            await WriteRecordAsync(live, handlerStop.Token).ConfigureAwait(false);
        }
        finally
        {
            // The stream has its ending: an apply still in flight is cancelled with it (OT-SES-330, OT-SES-704).
            await handlerStop.CancelAsync().ConfigureAwait(false);
            if (!Delivers)
            {
                await readerStop.CancelAsync().ConfigureAwait(false);
            }

            try
            {
                await reading.ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                // The reader stops with the stream.
            }
        }
    }

    // The reset the session itself sends on a stream that is already in the re-judge's set. The claim comes first, for
    // the reason it does before a PROBLEM, and the reset follows the token the caller passes, never the call token that
    // the claim cancels (OT-SES-330, OT-SES-501).
    private static async Task ResetOnceAsync(
        LiveStream live,
        StreamResetCode code,
        CancellationToken cancellationToken
    )
    {
        if (!live.TryClaimIdleTerminal())
        {
            return;
        }

        await live.Inner.ResetAsync(code, cancellationToken).ConfigureAwait(false);
    }

    // The one ending a session writes itself on a stream that is already in the re-judge's set (an internal-error, a
    // refusal of a record open). The claim comes first, so the re-judge finds the ending owned and writes none of its
    // own, and the write follows the session token, not the call token a re-judge cancels (OT-SES-330, OT-SES-253).
    [SuppressMessage(
        "Design",
        "CA1031:Do not catch general exception types",
        Justification = "OT-SES-410: a handler or hub that throws is 500 internal-error with a null detail. A write that loses the race to a re-judge or a deadline is observed here, the exception text is not a wire value."
    )]
    private async Task<bool> WriteProblemOnceAsync(
        IDuplexStream stream,
        LiveStream live,
        Problem problem,
        CancellationToken cancellationToken,
        bool boundedByRejudge = false,
        CallContext? reportContext = null
    )
    {
        // The re-judge already stopped this stream, or a deadline already reset it.
        // That owner writes the one ending (OT-SES-259, OT-SES-330, OT-SES-501).
        if (!live.TryClaimIdleTerminal())
        {
            return false;
        }

        // OT-SES-944: the wait for the writer and the write have one deadline; when it passes, the stream is reset. The
        // PROBLEM of a re-judge is bounded by its own deadline (OT-SES-259) and not by this one.
        CancellationTokenSource? linked = null;
        CancellationTokenSource? deadline = null;
        var token = cancellationToken;
        if (!boundedByRejudge)
        {
            (linked, deadline) = live.TerminalWriteScope(cancellationToken);
            token = linked.Token;
        }

        var wroteProblem = false;
        try
        {
            // The claim makes the gate refuse later application writes. A write already in flight
            // finishes first, so the PROBLEM is the last frame and never shares the stream with one.
            await live.WriteLock.WaitAsync(token).ConfigureAwait(false);
            try
            {
                await WriteStreamProblemCoreAsync(stream, problem, token).ConfigureAwait(false);
                wroteProblem = true;
                if (!live.ClientEnded)
                {
                    // OT-SES-332: a PROBLEM sent before the client's END stops the read.
                    await stream
                        .StopSendingAsync(StreamResetCode.Cancel, token)
                        .ConfigureAwait(false);
                }
            }
            finally
            {
                live.WriteLock.Release();
            }
        }
        catch (Exception ex)
        {
            // Judged before this side's own reset. A PROBLEM that went out is no failed write.
            var shouldReport = !wroteProblem && !IsEnding() && stream.PeerReset is null;

            // A PROBLEM that went out with its FIN is the stream's ending: a failure of the stop of the client's sending
            // after it resets nothing. A session that is closing owes neither the reset nor the frame (OT-SES-241,
            // OT-SES-944). The token of a re-judge is cancelled by its own deadline, and then the reset is owed
            // (OT-SES-259).
            if (!wroteProblem && (boundedByRejudge || !cancellationToken.IsCancellationRequested))
            {
                await ResetAfterFailedEndingAsync(stream).ConfigureAwait(false);
            }

            // After the reset: a report that throws does not keep the stream open.
            if (shouldReport && reportContext is not null)
            {
                ReportTransportWriteFault(reportContext, ex);
            }
        }
        finally
        {
            linked?.Dispose();
            deadline?.Dispose();
        }

        return true;
    }

    // The one ending a session writes itself when a handler returned without ending its call and the row of its shape is
    // complete (OT-SES-334): END, with the stop of the client's sending when the client has not ended (OT-SES-332). The
    // claim and the deadline are those of WriteProblemOnceAsync.
    [SuppressMessage(
        "Design",
        "CA1031:Do not catch general exception types",
        Justification = "A write that loses the race to a re-judge or a deadline is observed here and ends the stream with the reset; the exception text is not a wire value."
    )]
    private async Task<bool> WriteEndOnceAsync(
        IDuplexStream stream,
        LiveStream live,
        CancellationToken cancellationToken,
        CallContext? reportContext = null
    )
    {
        if (!live.TryClaimIdleTerminal())
        {
            return false;
        }

        var (linked, deadline) = live.TerminalWriteScope(cancellationToken);
        var finished = false;
        try
        {
            await live.WriteLock.WaitAsync(linked.Token).ConfigureAwait(false);
            try
            {
                await stream
                    .WriteAndFinishAsync(FrameBytes.Encode(SessionFrame.End), linked.Token)
                    .ConfigureAwait(false);
                finished = true;
                if (!live.ClientEnded)
                {
                    await stream
                        .StopSendingAsync(StreamResetCode.Cancel, linked.Token)
                        .ConfigureAwait(false);
                }
            }
            finally
            {
                live.WriteLock.Release();
            }
        }
        catch (Exception ex)
        {
            var shouldReport = !finished && !IsEnding() && stream.PeerReset is null;

            // An END that went out with its FIN is the stream's ending: a failure of the stop of the client's sending after
            // it resets nothing. A session that is closing owes neither the reset nor the frame (OT-SES-241, OT-SES-944).
            if (!finished && !cancellationToken.IsCancellationRequested)
            {
                await ResetAfterFailedEndingAsync(stream).ConfigureAwait(false);
            }

            if (shouldReport && reportContext is not null)
            {
                ReportTransportWriteFault(reportContext, ex);
            }
        }
        finally
        {
            linked.Dispose();
            deadline.Dispose();
        }

        return true;
    }

    // The stop of the client's sending (OT-SES-332) after a handler that wrote its own terminal frame returned: the
    // write lock orders it after any terminal write the handler left running, and the deadline of the terminal write
    // bounds it (OT-SES-944). If the lock wait passes the deadline before that write finished, the stream ends with
    // internal-error; once the terminal frame has gone out, a failure of the stop after it resets nothing (as in
    // WriteEndOnceAsync). A session that is closing owes it nothing.
    internal enum StopClientTimeoutOutcome
    {
        Skip,
        StopClientOnly,
        DeferredToTerminalWriter,
        ResetInternalError,
    }

    private static async Task StopClientSendingAsync(
        IDuplexStream stream,
        LiveStream live,
        CancellationToken cancellationToken
    )
    {
        var (linked, deadline) = live.TerminalWriteScope(cancellationToken);
        var lockHeld = false;
        try
        {
            await live.WriteLock.WaitAsync(linked.Token).ConfigureAwait(false);
            lockHeld = true;
            if (!live.TryClaimClientStopIfEligible())
            {
                return;
            }

            await stream
                .StopSendingAsync(StreamResetCode.Cancel, linked.Token)
                .ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            if (!lockHeld && !cancellationToken.IsCancellationRequested)
            {
                switch (live.TryHandleStopClientTimeout())
                {
                    case StopClientTimeoutOutcome.StopClientOnly:
                        if (live.TryClaimClientStopIfEligible())
                        {
                            try
                            {
                                await stream
                                    .StopSendingAsync(StreamResetCode.Cancel, linked.Token)
                                    .ConfigureAwait(false);
                            }
                            catch (OperationCanceledException)
                            {
                                // The terminal frame already went out; the detached WebSocket RESET cancel goes out without resetting.
                            }
                        }

                        break;

                    case StopClientTimeoutOutcome.ResetInternalError:
                        await ResetAfterFailedEndingAsync(stream).ConfigureAwait(false);
                        break;
                }
            }
        }
        finally
        {
            if (lockHeld)
            {
                live.WriteLock.Release();
            }

            linked.Dispose();
            deadline.Dispose();
        }
    }

    [SuppressMessage(
        "Design",
        "CA1031:Do not catch general exception types",
        Justification = "The claim keeps every other writer off this stream and the session stays up whatever the reset throws."
    )]
    private static async Task ResetAfterFailedEndingAsync(IDuplexStream stream)
    {
        try
        {
            await stream
                .ResetAsync(StreamResetCode.InternalError, CancellationToken.None)
                .ConfigureAwait(false);
        }
        catch (Exception)
        {
            // The claim keeps every other writer off this stream. The session stays up.
        }
    }

    [SuppressMessage(
        "Design",
        "CA1031:Do not catch general exception types",
        Justification = "OT-SES-410: a hub Apply that throws is 500 internal-error with a null detail, and the writer is released."
    )]
    private async Task ReadRecordAsync(
        LiveStream live,
        IRecordHub hub,
        Guid id,
        CancellationToken handlerToken,
        CancellationToken cancellationToken
    )
    {
        while (!cancellationToken.IsCancellationRequested)
        {
            var raw = await live.Inner.ReadAsync(cancellationToken).ConfigureAwait(false);
            if (Withholds)
            {
                return;
            }

            if (raw.Length == 0)
            {
                if (live.Inner.PeerReset is not null)
                {
                    DropRecord(live);
                }

                return;
            }

            var reason = FrameCodec.TryRead(
                raw.Span,
                _transport.Transport,
                SessionLimits.MessagePayload,
                out var frame,
                out var consumed
            );
            if (reason == FrameReason.FrameTooLarge)
            {
                if (raw.Span[0] == (byte)FrameType.Message)
                {
                    // OT-WIRE-602, OT-SES-101, OT-SES-332: send PROBLEM 413 payload-too-large through the outbox so
                    // it keeps order behind anything already owed (and loses to an ending already queued), and the
                    // writer owns STOP_SENDING too-large and any failure cleanup.
                    OfferStrict(
                        live,
                        [],
                        ends: true,
                        problem: ProblemCodes.PayloadTooLarge,
                        stopSending: StreamResetCode.TooLarge
                    );
                    return;
                }

                await ResetOnceAsync(live, StreamResetCode.TooLarge, CancellationToken.None)
                    .ConfigureAwait(false);
                DropRecord(live);
                return;
            }

            if (reason != FrameReason.None || frame is null || consumed != raw.Length)
            {
                await ResetOnceAsync(live, StreamResetCode.FrameError, CancellationToken.None)
                    .ConfigureAwait(false);
                DropRecord(live);
                return;
            }

            if (frame.Type == FrameType.End)
            {
                // OT-SES-705: the client sends no more changes. The server direction continues.
                return;
            }

            if (frame.Type != FrameType.Message)
            {
                await ResetOnceAsync(live, StreamResetCode.FrameError, CancellationToken.None)
                    .ConfigureAwait(false);
                DropRecord(live);
                return;
            }

            // A patch is a new hub call: it waits for the scope refresh hook, on the call token, so
            // that a re-judge that ends this stream does not wait for the hook.
            SessionPrincipal? current;
            while (true)
            {
                Task? refreshing;
                lock (_gate)
                {
                    refreshing = _scopeRefreshPending?.Task;
                    current = _principal;
                }

                if (refreshing is null)
                {
                    break;
                }

                await refreshing.WaitAsync(cancellationToken).ConfigureAwait(false);
            }

            if (current is null || Refusing)
            {
                return;
            }

            // A deletion, a fault or an oversize reset already ended the record: a later patch is not
            // applied, even while the END that ends the stream is still queued for a slow reader (OpenTransport.NET-archive#174).
            lock (_gate)
            {
                if (live.Mailbox is { Closed: true })
                {
                    return;
                }
            }

            // OT-SES-353: a patch is charged from its bytes before the hub decodes it, and released when the hub has answered.
            if (!TryChargeFrame(frame.Payload.Span, out var patchCharge))
            {
                return;
            }

            RecordApplyResult applied;
            try
            {
                applied = await hub.ApplyAsync(
                        id,
                        frame.Payload,
                        current,
                        _transport.Codec,
                        handlerToken
                    )
                    .ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (handlerToken.IsCancellationRequested)
            {
                ReleaseFrameCharge(patchCharge);
                if (Delivers)
                {
                    // The hub is still given each patch that had arrived (OT-SES-266).
                    continue;
                }

                return;
            }
            catch (Exception ex)
            {
                ReleaseFrameCharge(patchCharge);
                var callContext = new CallContext(
                    live.Descriptor.Key,
                    current,
                    CallContext.FromSession(_transport.Transport),
                    _transport.Codec,
                    _transport.RemoteAddress
                );
                var mapped = await MapUnhandledExceptionAsync(
                        live.Descriptor,
                        callContext,
                        ex,
                        transportWriteFault: false,
                        willWriteProblem: true,
                        peerStream: null,
                        ownerStopping: live.Stopping,
                        cancellationToken
                    )
                    .ConfigureAwait(false);
                OfferStrict(live, [], ends: true, problem: mapped);
                return;
            }

            ReleaseFrameCharge(patchCharge);

            // A snapshot and an in-band response are encoded values, and no encoded value is empty. An empty one is a
            // hub that broke its contract (OT-SES-410); it must not enter the queue as a note that costs nothing.
            if (
                applied.Kind is RecordApplyKind.Snapshot or RecordApplyKind.InBand
                && applied.Payload.IsEmpty
            )
            {
                OfferStrict(live, [], ends: true, problem: ProblemCodes.InternalError);
                return;
            }

            switch (applied.Kind)
            {
                case RecordApplyKind.Snapshot:
                    OfferSnapshot(live, applied.Payload.ToArray());
                    break;
                case RecordApplyKind.InBand:
                    OfferStrict(live, applied.Payload.ToArray(), ends: false, problem: null);
                    break;
                case RecordApplyKind.Gone:
                    OfferStrict(live, applied.Payload.ToArray(), ends: true, problem: null);
                    return;
                case RecordApplyKind.Fault:
                    OfferStrict(
                        live,
                        [],
                        ends: true,
                        problem: applied.Problem is null ? ProblemCodes.InternalError
                            : applied.IsProtocolFault ? applied.Problem
                            : ProblemCodes.FilterHandlerProblem(live.Descriptor, applied.Problem)
                    );
                    return;
                default:
                    OfferStrict(live, [], ends: true, problem: ProblemCodes.InternalError);
                    return;
            }
        }
    }

    [SuppressMessage(
        "Design",
        "CA1031:Do not catch general exception types",
        Justification = "A terminal write that loses to a reset or a demote is observed here. It does not fault the session, and it does not write a second frame (OT-SES-259, OT-SES-501)."
    )]
    private async Task WriteRecordAsync(LiveStream live, CancellationToken cancellationToken)
    {
        // OT-SES-944: the ending of the record has the terminal write deadline from the moment it is queued; every write of
        // the writer is cut off at it, so a peer that never reads cannot hold the stream.
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(
            cancellationToken,
            live.EndingToken
        );
        var token = linked.Token;
        var box = live.Mailbox ?? throw new InvalidOperationException("The record has no outbox.");
        while (!cancellationToken.IsCancellationRequested)
        {
            RecordNote note;
            Task? wait = null;
            lock (_gate)
            {
                if (TryTakeRecordLocked(box, out note))
                {
                    // The charge stays until the transport write finishes, is aborted, or the session ends.
                }
                else if (box.Closed)
                {
                    return;
                }
                else
                {
                    note = default;
                    wait = box.Signal.Task;
                }
            }

            if (wait is not null)
            {
                await wait.WaitAsync(token).ConfigureAwait(false);
                continue;
            }

            var charge = note.Charge;
            try
            {
                if (live.Inner.PeerReset is not null)
                {
                    return;
                }

                if (note.Problem is not null)
                {
                    var encoded = ProblemCodes.EncodeOrInternal(_transport.Codec, note.Problem);
                    if (ProblemCodes.IsDowngrade(note.Problem, encoded.Problem))
                    {
                        _options.OnProblemDowngraded?.Invoke(live.Descriptor.Key);
                    }

                    var bytes = FrameBytes.Encode(
                        new SessionFrame(FrameType.Problem, encoded.Payload)
                    );
                    await live
                        .Gated.WriteProblemTerminalAsync(
                            bytes,
                            note.StopSending ?? StreamResetCode.Cancel,
                            frameWritten: null,
                            token
                        )
                        .ConfigureAwait(false);
                    return;
                }

                var payload =
                    note.Payload
                    ?? throw new InvalidOperationException("A queued record has no payload.");

                // An ending with no payload is a deletion whose response union declares no case for it:
                // END alone ends the stream (OT-SES-704). No encoded value is empty, so nothing else is lost.
                if (!note.Ends || payload.Length > 0)
                {
                    await live
                        .Gated.WriteChargedAsync(
                            FrameBytes.Encode(new SessionFrame(FrameType.Message, payload)),
                            charge,
                            token
                        )
                        .ConfigureAwait(false);
                }

                if (!note.Ends)
                {
                    continue;
                }

                await live
                    .Gated.WriteTerminalAsync(
                        FrameBytes.Encode(SessionFrame.End),
                        frameWritten: null,
                        token
                    )
                    .ConfigureAwait(false);
                await live
                    .Inner.StopSendingAsync(StreamResetCode.Cancel, CancellationToken.None)
                    .ConfigureAwait(false);
                return;
            }
            catch (OperationCanceledException)
                when (live.EndingToken.IsCancellationRequested
                    && !cancellationToken.IsCancellationRequested
                )
            {
                // The deadline passed before the transport took the ending: the stream is reset internal-error (OT-SES-944).
                if (live.Inner.PeerReset is null && !live.ServerEnded)
                {
                    try
                    {
                        await AbandonAndStopWebSocketClientSendingAsync(live, token)
                            .ConfigureAwait(false);
                    }
                    catch (Exception)
                    {
                        // The stream is already ending.
                    }
                }

                return;
            }
            catch (OperationCanceledException)
            {
                // The re-judge owns the one 403, or the session is closing.
                return;
            }
            catch (Exception)
            {
                if (live.Inner.PeerReset is null && !live.ServerEnded)
                {
                    try
                    {
                        await AbandonAndStopWebSocketClientSendingAsync(live, token)
                            .ConfigureAwait(false);
                    }
                    catch (Exception)
                    {
                        // The stream is already ending.
                    }
                }

                return;
            }
            finally
            {
                if (charge > 0)
                {
                    lock (_gate)
                    {
                        ReleaseReservedLocked(charge);
                    }
                }
            }
        }
    }

    private void OfferSnapshot(LiveStream live, byte[] payload)
    {
        if (payload.Length > SessionLimits.MessagePayload)
        {
            ResetOversize(live);
            return;
        }

        var overload = false;
        lock (_gate)
        {
            var box = live.Mailbox;
            if (box is null || box.Closed)
            {
                return;
            }

            if (box.Opening)
            {
                // Charged when the hub returns the record (OT-SES-700).
                box.Pending = payload;
                return;
            }

            var charge = Charged(payload);
            var delta = charge - box.PendingCharge;
            if (delta > 0 && !TryReserveLocked(delta))
            {
                box.Closed = true;
                overload = true;
            }
            else
            {
                if (delta < 0)
                {
                    ReleaseReservedLocked(-delta);
                }

                box.Pending = payload;
                box.PendingCharge = charge;
            }

            Pulse(box);
        }

        if (overload)
        {
            CloseFireAndForget(SessionCloseCode.Overloaded);
        }
    }

    private void OfferStrict(
        LiveStream live,
        byte[] payload,
        bool ends,
        Problem? problem,
        StreamResetCode? stopSending = null
    )
    {
        if (payload.Length > SessionLimits.MessagePayload)
        {
            ResetOversize(live);
            return;
        }

        var overload = false;
        lock (_gate)
        {
            var box = live.Mailbox;
            if (box is null || box.Closed)
            {
                return;
            }

            if (box.Pending is not null)
            {
                // A snapshot already stored was published first. The note goes behind it (OT-SES-701).
                box.Strict.Enqueue(
                    new RecordNote { Payload = box.Pending, Charge = box.PendingCharge }
                );
                box.Pending = null;
                box.PendingCharge = 0;
            }

            if (box.Opening)
            {
                // Charged when the hub returns the record (OT-SES-700).
                box.Strict.Enqueue(
                    new RecordNote
                    {
                        Payload = payload,
                        Ends = ends,
                        Problem = problem,
                        StopSending = stopSending,
                    }
                );
                box.Closed = ends;
                return;
            }

            var charge = Charged(payload);
            if (!TryReserveLocked(charge))
            {
                box.Closed = true;
                overload = true;
            }
            else
            {
                box.Strict.Enqueue(
                    new RecordNote
                    {
                        Payload = payload,
                        Charge = charge,
                        Ends = ends,
                        Problem = problem,
                        StopSending = stopSending,
                    }
                );

                // The stream's one ending is queued (OT-SES-330, OT-SES-704). The writer drains what is
                // queued up to it, and nothing offered later is charged or sent.
                if (ends)
                {
                    live.ArmEndingDeadline();
                    box.Closed = true;
                }
            }

            Pulse(box);
        }

        if (overload)
        {
            CloseFireAndForget(SessionCloseCode.Overloaded);
        }
    }

    /// <summary>
    /// A message above the limit resets the stream with <c>too-large</c>, unless the stream already has its one
    /// ending queued or was dropped (OT-SES-330, OT-SES-501).
    /// </summary>
    private void ResetOversize(LiveStream live)
    {
        lock (_gate)
        {
            if (live.Mailbox is not { Closed: false } box)
            {
                return;
            }

            box.Closed = true;
            ReleaseMailboxLocked(box);
            Pulse(box);
            if (box.Opening)
            {
                // Before the open is authorized nothing reaches the wire (OT-SES-700). The open resets the
                // stream once the hub returns the record.
                box.OversizedWhileOpening = true;
                return;
            }
        }

        // The reset is the stream's one ending: a re-judge or a deadline that already owns the stream ends it
        // instead, and one that comes later finds the ending claimed (OT-SES-259, OT-SES-501, OpenTransport.NET-archive#174).
        if (!live.TryClaimIdleTerminal())
        {
            return;
        }

        _ = live.Inner.ResetAsync(StreamResetCode.TooLarge, CancellationToken.None).AsTask();
    }

    /// <summary>
    /// Charges the record and what was held while <c>OpenAsync</c> ran, in one reservation, after the hub
    /// returned the record. False when the session budget cannot hold it (OT-SES-950).
    /// </summary>
    private bool TryChargeOpenedLocked(RecordMailbox box, byte[] payload)
    {
        long total = Charged(payload) + Charged(box.Pending);
        foreach (var note in box.Strict)
        {
            total += Charged(note.Payload);
        }

        if (total > int.MaxValue || !TryReserveLocked((int)total))
        {
            return false;
        }

        box.Sticky = payload;
        box.StickyCharge = Charged(payload);
        box.PendingCharge = Charged(box.Pending);
        for (var i = box.Strict.Count; i > 0; i--)
        {
            var note = box.Strict.Dequeue();
            note.Charge = Charged(note.Payload);
            box.Strict.Enqueue(note);
        }

        return true;
    }

    private void DropRecord(LiveStream live)
    {
        lock (_gate)
        {
            if (!CloseRecordLocked(live))
            {
                return;
            }

            ReleaseMailboxLocked(live.Mailbox!);
            Pulse(live.Mailbox!);
        }
    }

    /// <summary>
    /// Marks the outbox closed before its charge is released, under <see cref="_gate"/>, so a publish that
    /// already found the stream cannot charge a writer that has returned (OT-SES-950).
    /// </summary>
    private static bool CloseRecordLocked(LiveStream live)
    {
        if (live.Mailbox is not { } box)
        {
            return false;
        }

        box.Closed = true;
        return true;
    }

    private static bool TryTakeRecordLocked(RecordMailbox box, out RecordNote note)
    {
        if (box.Sticky is not null)
        {
            note = new RecordNote { Payload = box.Sticky, Charge = box.StickyCharge };
            box.Sticky = null;
            box.StickyCharge = 0;
            return true;
        }

        if (box.Strict.Count > 0)
        {
            note = box.Strict.Dequeue();
            return true;
        }

        if (box.Pending is not null)
        {
            note = new RecordNote { Payload = box.Pending, Charge = box.PendingCharge };
            box.Pending = null;
            box.PendingCharge = 0;
            return true;
        }

        note = default;
        return false;
    }

    private void ReleaseLiveQueueLocked(LiveStream live)
    {
        if (live.Mailbox is not null)
        {
            CloseRecordLocked(live);
            ReleaseMailboxLocked(live.Mailbox);
        }

        if (live.Channel is not null)
        {
            ReleaseChannelLocked(live.Channel);
        }
    }

    private void ReleaseMailboxLocked(RecordMailbox box)
    {
        if (box.StickyCharge > 0)
        {
            ReleaseReservedLocked(box.StickyCharge);
            box.StickyCharge = 0;
            box.Sticky = null;
        }

        if (box.PendingCharge > 0)
        {
            ReleaseReservedLocked(box.PendingCharge);
            box.PendingCharge = 0;
            box.Pending = null;
        }

        while (box.Strict.Count > 0)
        {
            var note = box.Strict.Dequeue();
            ReleaseReservedLocked(note.Charge);
        }
    }

    /// <summary>
    /// What a held message counts against the per-session byte budget: its payload plus 64 bytes (OT-SES-930); nothing for
    /// a slot that holds none.
    /// </summary>
    private static int Charged(byte[]? payload) =>
        payload is null ? 0 : payload.Length + SessionLimits.HeldFrameOverhead;

    private bool TryReserveLocked(int bytes)
    {
        if (bytes < 0)
        {
            return false;
        }

        return _buffer.TryHold(bytes);
    }

    private void ReleaseReservedLocked(int bytes) => _buffer.Release(bytes);

    private static void Pulse(RecordMailbox box)
    {
        box.Signal.TrySetResult();
        box.Signal = NewSignal();
    }

    private static TaskCompletionSource NewSignal() =>
        new(TaskCreationOptions.RunContinuationsAsynchronously);

    private sealed class RecordMailbox
    {
        internal byte[]? Sticky;
        internal int StickyCharge;
        internal byte[]? Pending;
        internal int PendingCharge;
        internal readonly Queue<RecordNote> Strict = new();
        internal TaskCompletionSource Signal = NewSignal();
        internal bool Closed;

        /// <summary>The hub's <c>OpenAsync</c> runs: held messages are not charged yet (OT-SES-700).</summary>
        internal bool Opening;

        /// <summary>An oversized change arrived while <c>OpenAsync</c> ran; acted on once the open is authorized.</summary>
        internal bool OversizedWhileOpening;
    }

    private struct RecordNote
    {
        internal byte[]? Payload;
        internal int Charge;
        internal bool Ends;
        internal Problem? Problem;
        internal StreamResetCode? StopSending;
    }
}
