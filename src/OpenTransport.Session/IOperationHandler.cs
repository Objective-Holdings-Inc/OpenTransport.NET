using System;
using System.Net;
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
        Func<Exception, CallContext, CancellationToken, ValueTask<Problem>>? mapUnhandledException =
            null
    )
    {
        _retain = retain ?? throw new ArgumentNullException(nameof(retain));
        _release = release ?? throw new ArgumentNullException(nameof(release));
        _mapUnhandledException = mapUnhandledException;
        Operation = operation;
        Open = open;
        Principal = principal;
        Stream = stream;
        Codec = codec;
        Transport = transport;
        RemoteAddress = CallContext.NormalizeRemoteAddress(remoteAddress);
    }

    private readonly Func<int, bool> _retain;
    private readonly Action<int> _release;
    private readonly Func<
        Exception,
        CallContext,
        CancellationToken,
        ValueTask<Problem>
    >? _mapUnhandledException;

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
    /// when the budget does not (the session is then closed <c>overloaded</c>, OT-SES-930) or the call has ended: the caller
    /// keeps nothing and stops reading.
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

    /// <summary>Writes one <c>MESSAGE</c> whose payload is already encoded.</summary>
    /// <param name="payload">The encoded value.</param>
    /// <param name="cancellationToken">Cancels the write.</param>
    public ValueTask WriteMessageAsync(
        ReadOnlyMemory<byte> payload,
        CancellationToken cancellationToken
    ) =>
        Stream.WriteAsync(
            FrameBytes.Encode(new SessionFrame(FrameType.Message, payload)),
            cancellationToken
        );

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
    public ValueTask WriteProblemAsync(Problem problem, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(problem);
        // OT-SES-412: a server never sends a local problem; a handler's one is answered with 500 internal-error (OT-SES-410).
        problem = problem.OrInternalError();
        var bytes = FrameBytes.Encode(
            FrameType.Problem,
            Codec,
            (codec, output) => ProtocolCodec.WriteProblem(codec, output, problem)
        );
        ServerEnded = true;
        // The PROBLEM stops the client's sending: with cancel (OT-SES-332), and with too-large when it is the refusal of a
        // message over the operation's limit that the generated dispatchers write (section 12). A 413 an application
        // raises for its own reason is another problem and stops the sending with cancel.
        var stopSending = ReferenceEquals(problem, ProblemCodes.PayloadTooLarge)
            ? StreamResetCode.TooLarge
            : StreamResetCode.Cancel;
        return Stream is ITerminalStream terminal
            ? terminal.WriteProblemTerminalAsync(bytes, stopSending, cancellationToken)
            : WriteTerminalAsync(bytes, cancellationToken);
    }

    /// <summary>
    /// Maps an unhandled handler <paramref name="exception"/> through the host's configured
    /// <see cref="IOpenTransportExceptionMapper"/> (if any), filters the result against
    /// <see cref="Operation"/> (OT-SES-401, OT-SES-410, OT-SES-411), and writes the resulting
    /// <c>PROBLEM</c> frame when the server has not already ended the stream.
    /// </summary>
    /// <param name="exception">The unhandled exception thrown by the handler.</param>
    /// <param name="cancellationToken">Cancels mapping and writing.</param>
    public async ValueTask WriteUnhandledExceptionAsync(
        Exception exception,
        CancellationToken cancellationToken
    )
    {
        ArgumentNullException.ThrowIfNull(exception);
        if (ServerEnded)
        {
            return;
        }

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
            problem = await _mapUnhandledException(exception, callContext, cancellationToken)
                .ConfigureAwait(false);
        }
        else
        {
            problem = ProblemCodes.InternalError;
        }

        if (ServerEnded)
        {
            return;
        }

        await WriteProblemAsync(problem, cancellationToken).ConfigureAwait(false);
    }

    private async ValueTask WriteTerminalAsync(
        ReadOnlyMemory<byte> frame,
        CancellationToken cancellationToken
    )
    {
        ServerEnded = true;
        if (Stream is ITerminalStream terminal)
        {
            await terminal.WriteTerminalAsync(frame, cancellationToken).ConfigureAwait(false);
            return;
        }

        await Stream.WriteAndFinishAsync(frame, cancellationToken).ConfigureAwait(false);
    }
}
