// Copyright (c) 2026 Objective Holdings Inc.
// SPDX-License-Identifier: LicenseRef-Objective-Holdings-SAL-1.0
// Source-available, not open source. Use is subject to LICENSE.md in the repository root.
using System;
using System.Net;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;

namespace OpenTransport.Session;

/// <summary>
/// The application handler of an accepted <c>OPEN</c> that is not a record hub with a registered
/// <see cref="IRecordHub"/> and not a client channel. Those two are driven by the session.
/// </summary>
public interface IOperationHandler
{
    /// <summary>
    /// Runs the call. The session layer has already judged the <c>OPEN</c> (OT-SES-310 to 312). A handler may end the
    /// call: <c>END</c> or a <c>PROBLEM</c> through <see cref="OperationCall"/>, or a reset of the stream. It never has to
    /// (OT-SES-334): when it returns normally and its direction has no terminal frame, the session ends it with
    /// <c>END</c> when the shape's row is complete (a server stream or a duplex, a unary or a client stream that wrote its
    /// one <c>MESSAGE</c>) and with a <c>PROBLEM</c> 500 <c>internal-error</c> otherwise.
    /// </summary>
    /// <param name="operation">The accepted call.</param>
    /// <param name="cancellationToken">Cancels when the session or the stream ends.</param>
    ValueTask HandleAsync(OperationCall operation, CancellationToken cancellationToken);
}

/// <summary>One accepted operation stream.</summary>
public sealed class OperationCall
{
    internal OperationCall(
        OperationDescriptor operation,
        Open open,
        SessionPrincipal? principal,
        IDuplexStream stream,
        SessionCodecKind codec,
        SessionTransportKind transport,
        Func<int, bool> retain,
        Action<int> release,
        IPAddress? remoteAddress = null,
        Func<
            Exception,
            CallContext,
            bool,
            bool,
            CancellationToken,
            ValueTask<Problem>
        >? mapUnhandledException = null,
        Action<string>? problemDowngraded = null,
        Func<bool>? isEnded = null,
        Action<Exception, CallContext>? reportCallScopeInitializerFailure = null,
        Action<Exception>? reportAbandonedFault = null,
        int fileMessageLimitBytes = SessionLimits.FileMessageLimitBytes,
        Action<Exception, CallContext>? reportHubOperationHookFailure = null,
        CancellationToken inputCancellationToken = default
    )
    {
        _retain = retain ?? throw new ArgumentNullException(nameof(retain));
        _release = release ?? throw new ArgumentNullException(nameof(release));
        _mapUnhandledException = mapUnhandledException;
        _problemDowngraded = problemDowngraded;
        _isEnded = isEnded;
        _reportCallScopeInitializerFailure = reportCallScopeInitializerFailure;
        _reportAbandonedFault = reportAbandonedFault;
        FileMessageLimitBytes = fileMessageLimitBytes;
        _reportHubOperationHookFailure = reportHubOperationHookFailure;
        Operation = operation;
        Open = open;
        Principal = principal;
        Stream = stream;
        Codec = codec;
        Transport = transport;
        RemoteAddress = CallContext.NormalizeRemoteAddress(remoteAddress);
        InputCancellationToken = inputCancellationToken;
    }

    private readonly Func<int, bool> _retain;
    private readonly Action<int> _release;
    private readonly Func<
        Exception,
        CallContext,
        bool,
        bool,
        CancellationToken,
        ValueTask<Problem>
    >? _mapUnhandledException;

    private readonly Action<string>? _problemDowngraded;

    private readonly Func<bool>? _isEnded;

    private readonly Action<Exception, CallContext>? _reportCallScopeInitializerFailure;

    private readonly Action<Exception>? _reportAbandonedFault;

    private readonly Action<Exception, CallContext>? _reportHubOperationHookFailure;

    private static readonly object WriteFaultMarker = new();

    private static readonly object PostFrameStopFaultMarker = new();

    // Weak keys: a fault the handler swallows is not kept for the rest of the call.
    private ConditionalWeakTable<Exception, object>? _transportWriteFaults;

    /// <summary>
    /// Reports a fault that no caller of this call will observe: the late fault of a file download's pending chunk move
    /// or its dispose, after the write gave up waiting for it. The host's report hook receives it.
    /// </summary>
    internal void ReportAbandonedFault(Exception exception) =>
        _reportAbandonedFault?.Invoke(exception);

    /// <summary>
    /// True when <paramref name="exception"/> is the failure of one of this call's own <c>MESSAGE</c>, <c>END</c>
    /// or <c>PROBLEM</c> writes.
    /// </summary>
    internal bool IsTransportWriteFault(Exception exception) =>
        Volatile.Read(ref _transportWriteFaults)?.TryGetValue(exception, out var marker) == true
        && ReferenceEquals(marker, WriteFaultMarker);

    /// <summary>
    /// True when <paramref name="exception"/> is a failure of <c>StopSendingAsync</c> after this call's terminal
    /// <c>END</c> or <c>PROBLEM</c> frame and finish already went out.
    /// </summary>
    internal bool IsPostFrameStopFault(Exception exception) =>
        Volatile.Read(ref _transportWriteFaults)?.TryGetValue(exception, out var marker) == true
        && ReferenceEquals(marker, PostFrameStopFaultMarker);

    private void RecordTransportWriteFault(Exception exception) =>
        RecordFaultMarker(exception, WriteFaultMarker);

    private void RecordPostFrameStopFault(Exception exception) =>
        RecordFaultMarker(exception, PostFrameStopFaultMarker);

    private void RecordFaultMarker(Exception exception, object marker)
    {
        var faults = Volatile.Read(ref _transportWriteFaults);
        if (faults is null)
        {
            var created = new ConditionalWeakTable<Exception, object>();
            faults =
                Interlocked.CompareExchange(ref _transportWriteFaults, created, null) ?? created;
        }

        faults.AddOrUpdate(exception, marker);
    }

    /// <summary>
    /// Keeps what is charged for the message the call read last, and charges <paramref name="bytes"/> in all for it until the
    /// call ends (OT-SES-353): the server charges every message a client sends from its bytes when the call reads it, its
    /// payload plus 64 bytes for each value the walk of OT-SES-354 counts (a map entry counts two), and releases that charge
    /// when the call reads again, answers with a <c>PROBLEM</c> or ends. A dispatcher that keeps the messages of a call for its
    /// application calls this with the same count before it keeps one; the charge it adopts is not charged twice. A
    /// <c>PROBLEM</c> the call writes releases the message it kept last, which is the one it refuses (OT-SES-353).
    /// </summary>
    /// <param name="bytes">The charge, zero or more.</param>
    /// <returns>
    /// <see langword="true"/> when the budget holds it; the charge is released when the call ends. <see langword="false"/>
    /// when the budget does not (the session is then closed <c>overloaded</c>, OT-SES-930), when the call has ended, or when
    /// its session ended and nothing more of its input is given to it (OT-SES-266): the caller keeps nothing, stops reading
    /// and gives the handler nothing more. A charge of zero asks only for this.
    /// </returns>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="bytes"/> is negative.</exception>
    public bool TryRetain(int bytes)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(bytes);
        return _retain(bytes);
    }

    /// <summary>
    /// Gives back what is charged for a message the caller has handed on (OT-SES-353: a charge lasts until the message is
    /// handed to the handler): the charge of the message the call read last, which the next read would release, and what
    /// <see cref="TryRetain"/> charged for a message it kept. A dispatcher that decoded a duplex message releases it right
    /// after, so that an idle call holds no charge for its last message, and one that kept a request to decode it does
    /// the same, so that the charge of a request ends when its handler has it and not when the call ends. At most what is
    /// charged is released; a call that has ended releases nothing.
    /// </summary>
    /// <param name="bytes">The charge to give back: the charge of the message by the walk of OT-SES-354, or what was passed to <see cref="TryRetain"/> for it.</param>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="bytes"/> is negative.</exception>
    public void ReleaseRetained(int bytes)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(bytes);
        _release(bytes);
    }

    /// <summary>The catalog descriptor.</summary>
    public OperationDescriptor Operation { get; }

    /// <summary>
    /// The operation message limit of this call's <c>file-download</c> or <c>file-upload</c> in bytes: the
    /// <see cref="SessionOptions.FileMessageLimitBytes"/> of the server that accepted the call (OT-SES-328), 4 MiB by
    /// default. The generated dispatch reads it for each chunk it writes or reads; a call of another shape does not use it.
    /// </summary>
    public int FileMessageLimitBytes { get; }

    /// <summary>The <c>OPEN</c>.</summary>
    public Open Open { get; }

    /// <summary>
    /// The principal at <c>OPEN</c> time. A unary or client-stream call keeps this across a refresh (OT-SES-253).
    /// <see langword="null"/> only for an anonymous session calling an operation whose
    /// <see cref="OperationDescriptor.Roles"/> is <see langword="null"/> (OT-SES-226, OT-SES-316).
    /// </summary>
    public SessionPrincipal? Principal { get; }

    /// <summary>The stream.</summary>
    public IDuplexStream Stream { get; }

    /// <summary>The session codec.</summary>
    public SessionCodecKind Codec { get; }

    /// <summary>The session transport.</summary>
    public SessionTransportKind Transport { get; }

    /// <summary>
    /// The caller's remote IP address, or <see langword="null"/> when unavailable (for example an in-memory transport).
    /// </summary>
    public IPAddress? RemoteAddress { get; }

    /// <summary>
    /// Cancels when this call must stop waiting to read or start its handler: on a peer stream reset, a
    /// refresh re-judge, a non-delivering close, a credential lapse or revocation, or the expiry of
    /// <see cref="SessionOptions.HeldInputDeadline"/>. Unlike the <see cref="CancellationToken"/> passed to
    /// <see cref="IOperationHandler.HandleAsync"/>, this token remains uncancelled across a delivering peer
    /// close or lost connection while the server is still delivering held calls (OT-SES-266).
    /// </summary>
    public CancellationToken InputCancellationToken { get; }

    /// <summary>Writes one <c>MESSAGE</c> whose payload is already encoded.</summary>
    /// <param name="payload">The encoded value.</param>
    /// <param name="cancellationToken">Cancels the write.</param>
    public ValueTask WriteMessageAsync(
        ReadOnlyMemory<byte> payload,
        CancellationToken cancellationToken
    ) => WriteFrameAsync(FrameType.Message, payload, cancellationToken);

    /// <summary>
    /// Writes one <c>DATA</c> whose payload is the next raw bytes of the file whose <c>head</c> came before it (OT-SES-114).
    /// The payload is not encoded.
    /// </summary>
    /// <param name="payload">The bytes of the file.</param>
    /// <param name="cancellationToken">Cancels the write.</param>
    internal ValueTask WriteDataAsync(
        ReadOnlyMemory<byte> payload,
        CancellationToken cancellationToken
    ) => WriteFrameAsync(FrameType.Data, payload, cancellationToken);

    private async ValueTask WriteFrameAsync(
        FrameType type,
        ReadOnlyMemory<byte> payload,
        CancellationToken cancellationToken
    )
    {
        var frame = FrameBytes.Encode(new SessionFrame(type, payload));
        try
        {
            await Stream.WriteAsync(frame, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            RecordTransportWriteFault(ex);
            throw;
        }
    }

    /// <summary>Writes <c>END</c> and finishes this direction.</summary>
    /// <param name="cancellationToken">Cancels the write.</param>
    public ValueTask WriteEndAsync(CancellationToken cancellationToken) =>
        WriteTerminalAsync(FrameBytes.Encode(SessionFrame.End), cancellationToken);

    /// <summary>
    /// True after this call has written a terminal frame (<c>END</c> or <c>PROBLEM</c>). A stub that already
    /// ended the direction must not be followed by another write.
    /// </summary>
    public bool ServerEnded { get; private set; }

    /// <summary>Writes a terminal <c>PROBLEM</c> and finishes this direction.</summary>
    /// <param name="problem">The problem.</param>
    /// <param name="cancellationToken">Cancels the write.</param>
    /// <remarks>
    /// A problem whose type OT-SES-412 reserves, whose status is outside OT-SES-401, which the codec cannot encode or
    /// whose payload is longer than <see cref="SessionLimits.ProblemPayload"/> is sent as 500 <c>internal-error</c>
    /// (OT-SES-410). The declared statuses of the operation are not checked here. Generated dispatchers additionally
    /// filter handler problems through <see cref="ProblemCodes.FilterHandlerProblem"/>; hand-written
    /// <see cref="IOperationHandler"/> implementations raising application problems must filter through
    /// <see cref="ProblemCodes.FilterHandlerProblem"/> before calling this method.
    /// </remarks>
    public ValueTask WriteProblemAsync(Problem problem, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(problem);
        // OT-SES-401, OT-SES-412: neither another status nor a local problem leaves a server (OT-SES-410).
        var allowed = problem.HasAllowedStatus ? problem : ProblemCodes.InternalError;
        var encoded = ProblemCodes.EncodeOrInternal(Codec, allowed);
        if (ProblemCodes.IsDowngrade(allowed, encoded.Problem))
        {
            _problemDowngraded?.Invoke(Operation.Key);
        }

        problem = encoded.Problem;
        var bytes = FrameBytes.Encode(new SessionFrame(FrameType.Problem, encoded.Payload));
        ServerEnded = true;
        // The PROBLEM stops the client's sending: with cancel (OT-SES-332), and with too-large when it is the refusal of a
        // message over the operation's limit that the generated dispatchers write (section 12). A 413 an application
        // raises for its own reason is another problem and stops the sending with cancel.
        var stopSending = ReferenceEquals(problem, ProblemCodes.PayloadTooLarge)
            ? StreamResetCode.TooLarge
            : StreamResetCode.Cancel;
        return Stream is ITerminalStream terminal
            ? WriteProblemCoreAsync(terminal, bytes, stopSending, cancellationToken)
            : WriteTerminalAsync(bytes, cancellationToken);
    }

    /// <summary>
    /// Answers an <paramref name="exception"/> the handler let out, and writes the resulting <c>PROBLEM</c> frame when
    /// the stream has no ending yet. A <see cref="ProblemException"/> is never offered to the mapper: its problem is
    /// filtered against <see cref="Operation"/> with <see cref="ProblemCodes.FilterHandlerProblem"/>. Any other
    /// exception is mapped through the host's <see cref="IOpenTransportExceptionMapper"/> (500 <c>internal-error</c>
    /// without one) and filtered the same way (OT-SES-401, OT-SES-410, OT-SES-411). A failed stop of the client's
    /// sending (<c>StopSendingAsync</c>) after the terminal <c>END</c> or <c>PROBLEM</c> frame and finish have gone
    /// out is neither mapped nor reported. The failure of this call's own <c>MESSAGE</c>, <c>END</c>, or
    /// <c>PROBLEM</c> write is not a handler exception: when the handler does not catch it, it is never offered to the
    /// mapper, only to the host's log, and it is answered 500 <c>internal-error</c> when the stream can still take an
    /// ending. A cancellation while the session is ending, or of a write the peer's reset stopped, is rethrown, neither
    /// mapped nor reported. Any other exception thrown after the ending (written by this call, on its stream or by the
    /// session, or a peer's reset) is still observed by the mapper and the host's log (a <see cref="ProblemException"/>
    /// by the log only), and nothing more is written; a mapper that gives up on the cancelled token leaves the original
    /// exception in the host's log.
    /// </summary>
    /// <param name="exception">The unhandled exception thrown by the handler.</param>
    /// <param name="cancellationToken">Cancels mapping and writing.</param>
    public async ValueTask WriteUnhandledExceptionAsync(
        Exception exception,
        CancellationToken cancellationToken
    )
    {
        ArgumentNullException.ThrowIfNull(exception);
        if (IsPostFrameStopFault(exception))
        {
            return;
        }

        var alreadyEnded = IsCallEnded();
        Problem problem;
        if (_mapUnhandledException is not null)
        {
            var callContext = new CallContext(
                Operation.Key,
                Principal,
                CallContext.FromSession(Transport),
                Codec,
                RemoteAddress
            );
            problem = await _mapUnhandledException(
                    exception,
                    callContext,
                    IsTransportWriteFault(exception),
                    !alreadyEnded,
                    cancellationToken
                )
                .ConfigureAwait(false);
        }
        else
        {
            problem = exception is ProblemException raised
                ? ProblemCodes.FilterHandlerProblem(Operation, raised.Problem)
                : ProblemCodes.InternalError;
        }

        // Read again: the call may have ended while the mapper ran.
        if (alreadyEnded || IsCallEnded())
        {
            return;
        }

        await WriteProblemAsync(problem, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// Answers an <paramref name="exception"/> from an <see cref="IOpenTransportCallScopeInitializer"/>, its
    /// construction included: reports it to the host's log and writes 500 <c>internal-error</c> when the stream has no
    /// ending yet (OT-SES-410). The exception is never offered to the <see cref="IOpenTransportExceptionMapper"/>, and
    /// the problem of a <see cref="ProblemException"/> is not used. A cancellation while the session is ending is
    /// rethrown and not reported.
    /// </summary>
    /// <param name="exception">The exception of the call scope initializer.</param>
    /// <param name="cancellationToken">Cancels the write.</param>
    public async ValueTask WriteCallScopeInitializerFailureAsync(
        Exception exception,
        CancellationToken cancellationToken
    )
    {
        ArgumentNullException.ThrowIfNull(exception);
        _reportCallScopeInitializerFailure?.Invoke(
            exception,
            new CallContext(
                Operation.Key,
                Principal,
                CallContext.FromSession(Transport),
                Codec,
                RemoteAddress
            )
        );

        if (!IsCallEnded())
        {
            await WriteProblemAsync(ProblemCodes.InternalError, cancellationToken)
                .ConfigureAwait(false);
        }
    }

    /// <summary>
    /// Answers an <paramref name="exception"/> from an <see cref="IOpenTransportHubOperationHook"/>:
    /// reports it to the host's log and writes 500 <c>internal-error</c> when the stream has no
    /// ending yet (OT-SES-410). The exception is never offered to the
    /// <see cref="IOpenTransportExceptionMapper"/>, and the problem of a
    /// <see cref="ProblemException"/> is not used. A cancellation while the session is ending is
    /// rethrown and not reported.
    /// </summary>
    /// <param name="exception">The exception thrown by the hub operation hook.</param>
    /// <param name="cancellationToken">Cancels the write.</param>
    public async ValueTask WriteHubOperationHookFailureAsync(
        Exception exception,
        CancellationToken cancellationToken
    )
    {
        ArgumentNullException.ThrowIfNull(exception);
        _reportHubOperationHookFailure?.Invoke(
            exception,
            new CallContext(
                Operation.Key,
                Principal,
                CallContext.FromSession(Transport),
                Codec,
                RemoteAddress
            )
        );

        if (!IsCallEnded())
        {
            await WriteProblemAsync(ProblemCodes.InternalError, cancellationToken)
                .ConfigureAwait(false);
        }
    }

    private bool IsCallEnded() =>
        ServerEnded || (_isEnded?.Invoke() ?? false) || Stream.PeerReset is not null;

    private async ValueTask WriteProblemCoreAsync(
        ITerminalStream terminal,
        ReadOnlyMemory<byte> bytes,
        StreamResetCode stopSending,
        CancellationToken cancellationToken
    )
    {
        var written = false;
        try
        {
            await terminal
                .WriteProblemTerminalAsync(
                    bytes,
                    stopSending,
                    () => written = true,
                    cancellationToken
                )
                .ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            // Once the frame is out, a failure of the stop of the client's sending is no failed write.
            if (!written)
            {
                RecordTransportWriteFault(ex);
            }
            else
            {
                RecordPostFrameStopFault(ex);
            }

            throw;
        }
    }

    private async ValueTask WriteTerminalAsync(
        ReadOnlyMemory<byte> frame,
        CancellationToken cancellationToken
    )
    {
        ServerEnded = true;
        var written = false;
        try
        {
            if (Stream is ITerminalStream terminal)
            {
                await terminal
                    .WriteTerminalAsync(frame, () => written = true, cancellationToken)
                    .ConfigureAwait(false);
                return;
            }

            await Stream.WriteAndFinishAsync(frame, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            if (!written)
            {
                RecordTransportWriteFault(ex);
            }
            else
            {
                RecordPostFrameStopFault(ex);
            }

            throw;
        }
    }
}
