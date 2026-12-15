using System;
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
        Func<int, bool> retain
    )
    {
        _retain = retain ?? throw new ArgumentNullException(nameof(retain));
        Operation = operation;
        Open = open;
        Principal = principal;
        Stream = stream;
        Codec = codec;
        Transport = transport;
    }

    private readonly Func<int, bool> _retain;

    /// <summary>
    /// Charges <paramref name="bytes"/> to the per-session byte budget for what the application keeps of this call until the
    /// call ends (OT-SES-353): the payload of each message it keeps plus 64 bytes for each value in it (the value of the
    /// message and each member, item and entry inside it). Call it when a message is judged, before keeping it. A call that
    /// keeps no message calls it never.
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

    /// <summary>The catalog descriptor.</summary>
    public OperationDescriptor Operation { get; }

    /// <summary>The <c>OPEN</c>.</summary>
    public Open Open { get; }

    /// <summary>
    /// The principal at <c>OPEN</c> time. A unary or client-stream call keeps this across a refresh (OT-SES-253).
    /// <see langword="null"/> only for an anonymous session calling an operation the catalog marks anonymous
    /// (<see cref="OperationDescriptor.IsAnonymous"/>, OT-SES-226).
    /// </summary>
    public SessionPrincipal? Principal { get; }

    /// <summary>The stream.</summary>
    public IDuplexStream Stream { get; }

    /// <summary>The session codec.</summary>
    public SessionCodecKind Codec { get; }

    /// <summary>The session transport.</summary>
    public SessionTransportKind Transport { get; }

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

        await Stream.WriteAsync(frame, cancellationToken).ConfigureAwait(false);
        await Stream.FinishAsync(cancellationToken).ConfigureAwait(false);
    }
}
