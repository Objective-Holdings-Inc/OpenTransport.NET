// Copyright (c) 2026 Objective Holdings Inc.
// SPDX-License-Identifier: LicenseRef-Objective-Holdings-SAL-1.0
// Source-available, not open source. Use is subject to LICENSE.md in the repository root.
using System;
using System.Buffers;
using System.Collections.Generic;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Channels;
using System.Threading.Tasks;
using OpenTransport.Serialization;

namespace OpenTransport.Session.Tests;

internal sealed class ScriptableHandler : IOperationHandler
{
    internal readonly System.Collections.Generic.Dictionary<string, TaskCompletionSource> Holds =
        new(StringComparer.Ordinal);

    internal readonly TaskCompletionSource Entered = new(
        TaskCreationOptions.RunContinuationsAsynchronously
    );

    internal readonly TaskCompletionSource HandleReturned = new(
        TaskCreationOptions.RunContinuationsAsynchronously
    );

    /// <summary>Per operation key: completes when that call's token is cancelled.</summary>
    internal readonly Dictionary<string, TaskCompletionSource> Cancelled = new(
        StringComparer.Ordinal
    );

    /// <summary>Per operation key: completes when that call enters the handler.</summary>
    internal readonly Dictionary<string, TaskCompletionSource> EnteredByKey = new(
        StringComparer.Ordinal
    );

    /// <summary>
    /// Per operation key: a cancellation callback that throws this exception when the call token is cancelled.
    /// </summary>
    internal readonly Dictionary<string, Exception> ThrowOnCancel = new(StringComparer.Ordinal);

    /// <summary>
    /// Per operation key: a cancellation callback that blocks on this task until the test releases it.
    /// </summary>
    internal readonly Dictionary<string, TaskCompletionSource> BlockOnCancel = new(
        StringComparer.Ordinal
    );

    /// <summary>
    /// Per operation key: completes when the blocking cancel callback has entered (before it waits).
    /// </summary>
    internal readonly Dictionary<string, TaskCompletionSource> BlockOnCancelEntered = new(
        StringComparer.Ordinal
    );

    internal int EnteredCount;

    internal int CompletedCalls;

    internal bool WriteUntilCancelled { get; set; }

    /// <summary>The hold does not observe the call token, so a re-judge cannot unblock it by cancelling.</summary>
    internal bool IgnoreHoldCancellation { get; set; }

    /// <summary>After the call token fires, the handler throws a non-cancellation exception.</summary>
    internal bool ThrowAfterCancel { get; set; }

    /// <summary>
    /// Routes an <see cref="OperationCanceledException"/> that is not from the call token through
    /// <see cref="OperationCall.WriteUnhandledExceptionAsync"/> (generated-handler path).
    /// </summary>
    internal bool WriteUnhandledOnNonTokenOce { get; set; }

    /// <summary>The handler throws this exception as soon as it is entered.</summary>
    internal Exception? ThrowOnEntry { get; set; }

    /// <summary>The get handler throws after its MESSAGE instead of writing END.</summary>
    internal bool ThrowAfterMessage { get; set; }

    /// <summary>
    /// The handler starts a pump that waits for <see cref="PumpGate"/> and then writes a MESSAGE with
    /// no cancellation token, and then throws. The gate, not a token, must refuse that write.
    /// </summary>
    internal bool PumpThenThrow { get; set; }

    internal TaskCompletionSource PumpGate { get; } =
        new(TaskCreationOptions.RunContinuationsAsynchronously);

    /// <summary>Completes with <c>written</c> or <c>refused</c> once the pump's write ended.</summary>
    internal Task<string>? Pump { get; private set; }

    /// <summary>After the call token fires, the handler attempts another terminal write.</summary>
    internal bool WriteAfterCancel { get; set; }

    /// <summary>A write fault is the application observing a stream the session already ended.</summary>
    internal bool CatchWriteFault { get; set; }

    /// <summary>
    /// Writes this many messages, signals <see cref="UnreadFilled"/>, then waits for the call token without
    /// another write. A peer that never reads leaves the stream full for the demote's terminal frame.
    /// </summary>
    internal int UnreadFramesBeforeHold { get; set; }

    /// <summary>Set after <see cref="UnreadFramesBeforeHold"/> messages have been written.</summary>
    internal TaskCompletionSource? UnreadFilled { get; set; }

    internal string ItemText { get; set; } = "first";

    /// <summary>The echo handler answers with this problem: before it reads anything, or after the client's END.</summary>
    internal Problem? EchoProblem { get; set; }

    /// <summary>The echo handler reads the client's direction to its END before it writes <see cref="EchoProblem"/>.</summary>
    internal bool EchoProblemAfterEnd { get; set; }

    internal SessionPrincipal? LastPrincipal { get; private set; }

    public async ValueTask HandleAsync(OperationCall operation, CancellationToken cancellationToken)
    {
        try
        {
            await HandleCoreAsync(operation, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            HandleReturned.TrySetResult();
        }
    }

    /// <summary>The <c>MESSAGE</c> payload of <c>v1/public/welcome</c> in <paramref name="codec"/>: the string <c>welcome</c>.</summary>
    internal static ReadOnlyMemory<byte> WelcomePayload(SessionCodecKind codec)
    {
        var payload = new ArrayBufferWriter<byte>();
        var reason =
            codec == SessionCodecKind.MessagePack
                ? new MessagePackWriter(payload).WriteString("welcome")
                : new JsonWriter(payload).WriteString("welcome");
        Expect.That(reason == WireReason.None, $"WriteString: {reason}");
        return payload.WrittenMemory;
    }

    private async Task<string> PumpAsync(OperationCall operation)
    {
        await PumpGate.Task.ConfigureAwait(false);
        var payload = new ArrayBufferWriter<byte>();
        var reason = ProtocolCodec.WriteTick(operation.Codec, payload, 7);
        Expect.That(reason == WireReason.None, $"WriteTick: {reason}");
        try
        {
            await operation
                .WriteMessageAsync(payload.WrittenMemory, CancellationToken.None)
                .ConfigureAwait(false);
            return "written";
        }
        catch (OperationCanceledException)
        {
            return "refused";
        }
    }

    private async ValueTask HandleCoreAsync(
        OperationCall operation,
        CancellationToken cancellationToken
    )
    {
        LastPrincipal = operation.Principal;
        Interlocked.Increment(ref EnteredCount);
        Entered.TrySetResult();
        if (ThrowOnEntry is not null)
        {
            throw ThrowOnEntry;
        }

        if (PumpThenThrow)
        {
            Pump = PumpAsync(operation);
            throw new InvalidOperationException("The handler failed.");
        }

        if (ThrowOnCancel.TryGetValue(operation.Operation.Key, out var cancelFault))
        {
            cancellationToken.Register(static state => throw (Exception)state!, cancelFault);
        }

        if (BlockOnCancel.TryGetValue(operation.Operation.Key, out var blockCancel))
        {
            BlockOnCancelEntered.TryGetValue(operation.Operation.Key, out var blockEntered);
            cancellationToken.Register(
                static state =>
                {
                    var (entered, block) = ((TaskCompletionSource?, TaskCompletionSource))state!;
                    entered?.TrySetResult();
                    block.Task.GetAwaiter().GetResult();
                },
                (blockEntered, blockCancel)
            );
        }

        if (Cancelled.TryGetValue(operation.Operation.Key, out var cancelled))
        {
            cancellationToken.Register(
                static state => ((TaskCompletionSource)state!).TrySetResult(),
                cancelled
            );
        }

        // EnteredByKey only after cancel callbacks are registered, so a demote cannot race past them.
        if (EnteredByKey.TryGetValue(operation.Operation.Key, out var enteredKey))
        {
            enteredKey.TrySetResult();
        }

        if (Holds.TryGetValue(operation.Operation.Key, out var hold))
        {
            if (IgnoreHoldCancellation)
            {
                await hold.Task.ConfigureAwait(false);
            }
            else
            {
                try
                {
                    await hold.Task.WaitAsync(cancellationToken).ConfigureAwait(false);
                }
                catch (OperationCanceledException oce)
                    when (WriteUnhandledOnNonTokenOce && !cancellationToken.IsCancellationRequested)
                {
                    await operation
                        .WriteUnhandledExceptionAsync(oce, cancellationToken)
                        .ConfigureAwait(false);
                    return;
                }
                catch (OperationCanceledException) when (ThrowAfterCancel)
                {
                    throw new InvalidOperationException("The handler failed.");
                }
                catch (OperationCanceledException) when (WriteAfterCancel)
                {
                    try
                    {
                        await operation.WriteEndAsync(CancellationToken.None).ConfigureAwait(false);
                    }
                    catch (OperationCanceledException) when (CatchWriteFault)
                    {
                        // The gate refused the write because the re-judge already owns the stream.
                    }

                    return;
                }
            }
        }

        if (operation.Operation.Key == "v1/items/get/{id}")
        {
            var id = ((SlotValue.UuidValue)operation.Open.Parameters[0].Value).Value;
            var payload = new ArrayBufferWriter<byte>();
            var reason = ProtocolCodec.WriteItem(operation.Codec, payload, id, ItemText);
            Expect.That(reason == WireReason.None, $"WriteItem: {reason}");
            await operation
                .WriteMessageAsync(payload.WrittenMemory, cancellationToken)
                .ConfigureAwait(false);
            if (ThrowAfterMessage)
            {
                throw new InvalidOperationException("The handler failed.");
            }

            await operation.WriteEndAsync(cancellationToken).ConfigureAwait(false);
            Interlocked.Increment(ref CompletedCalls);
            return;
        }

        if (operation.Operation.Key == "v1/echo" && EchoProblem is not null)
        {
            if (EchoProblemAfterEnd)
            {
                while (true)
                {
                    var request = await operation
                        .Stream.ReadAsync(cancellationToken)
                        .ConfigureAwait(false);
                    var reason = FrameCodec.TryRead(
                        request.Span,
                        operation.Transport,
                        SessionLimits.MessagePayload,
                        out var read,
                        out _
                    );
                    Expect.That(
                        reason == FrameReason.None && read is not null,
                        $"echo read {reason}"
                    );
                    if (read!.Type == FrameType.End)
                    {
                        break;
                    }
                }
            }

            await operation.WriteProblemAsync(EchoProblem, cancellationToken).ConfigureAwait(false);
            return;
        }

        if (operation.Operation.Key == "v1/echo")
        {
            var raw = await operation.Stream.ReadAsync(cancellationToken).ConfigureAwait(false);
            if (raw.Length == 0)
            {
                return;
            }

            var read = FrameCodec.TryRead(
                raw.Span,
                operation.Transport,
                SessionLimits.MessagePayload,
                out var frame,
                out var consumed
            );
            Expect.That(
                read == FrameReason.None
                    && frame is { Type: FrameType.Message }
                    && consumed == raw.Length,
                $"echo read {read}"
            );
            await operation
                .WriteMessageAsync(frame!.Payload, cancellationToken)
                .ConfigureAwait(false);
            await operation.WriteEndAsync(cancellationToken).ConfigureAwait(false);
            Interlocked.Increment(ref CompletedCalls);
            return;
        }

        if (operation.Operation.Key is "v1/public/welcome" or "v1/items/audit" or "v1/lounge/hello")
        {
            await operation
                .WriteMessageAsync(WelcomePayload(operation.Codec), cancellationToken)
                .ConfigureAwait(false);
            await operation.WriteEndAsync(cancellationToken).ConfigureAwait(false);
            Interlocked.Increment(ref CompletedCalls);
            return;
        }

        if (operation.Operation.Key == "v1/items/watch/{id}")
        {
            var payload = new ArrayBufferWriter<byte>();
            var reason = ProtocolCodec.WriteTick(operation.Codec, payload, 7);
            Expect.That(reason == WireReason.None, $"WriteTick: {reason}");
            await operation
                .WriteMessageAsync(payload.WrittenMemory, cancellationToken)
                .ConfigureAwait(false);
            await operation.WriteEndAsync(cancellationToken).ConfigureAwait(false);
            Interlocked.Increment(ref CompletedCalls);
            return;
        }

        if (UnreadFramesBeforeHold > 0)
        {
            var payload = new ArrayBufferWriter<byte>();
            var reason = ProtocolCodec.WriteTick(operation.Codec, payload, 7);
            Expect.That(reason == WireReason.None, $"WriteTick: {reason}");
            for (var i = 0; i < UnreadFramesBeforeHold; i++)
            {
                await operation
                    .WriteMessageAsync(payload.WrittenMemory, cancellationToken)
                    .ConfigureAwait(false);
            }

            UnreadFilled?.TrySetResult();
            await new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously)
                .Task.WaitAsync(cancellationToken)
                .ConfigureAwait(false);
            return;
        }

        if (WriteUntilCancelled)
        {
            var payload = new ArrayBufferWriter<byte>();
            var reason = ProtocolCodec.WriteTick(operation.Codec, payload, 7);
            Expect.That(reason == WireReason.None, $"WriteTick: {reason}");
            while (!cancellationToken.IsCancellationRequested)
            {
                await operation
                    .WriteMessageAsync(payload.WrittenMemory, cancellationToken)
                    .ConfigureAwait(false);
            }

            return;
        }

        try
        {
            await operation.WriteEndAsync(cancellationToken).ConfigureAwait(false);
            Interlocked.Increment(ref CompletedCalls);
        }
        catch (OperationCanceledException) when (CatchWriteFault)
        {
            // The gate refused the write because the re-judge already owns the stream.
        }
        catch (ChannelClosedException) when (CatchWriteFault)
        {
            // The session reset the stream while this write was still in flight.
        }
        catch (ObjectDisposedException) when (CatchWriteFault)
        {
            // The gate was disposed after the re-judge and the handler had both released it.
        }
    }
}

internal sealed class SessionHarness : IAsyncDisposable
{
    internal static readonly DateTimeOffset Start = new(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);

    internal static readonly Guid ItemId = Guid.Parse("0b9e3f2a-4c1d-4e8f-9a7b-1c2d3e4f5a6b");

    private SessionHarness(
        ManualTimeProvider time,
        MemoryDuplexPair duplex,
        SessionServer server,
        ScriptableHandler handler,
        ControlWriteGateSession controlGate
    )
    {
        Time = time;
        Duplex = duplex;
        Server = server;
        Handler = handler;
        _controlGate = controlGate;
    }

    private readonly ControlWriteGateSession _controlGate;

    internal ManualTimeProvider Time { get; }

    internal MemoryDuplexPair Duplex { get; }

    internal SessionServer Server { get; }

    internal ScriptableHandler Handler { get; }

    /// <summary>
    /// When set, the next server control write waits for this task. Tests use it to fire the expiry
    /// timer while an accepted <c>REFRESH</c> is still writing <c>REFRESHED</c>.
    /// </summary>
    internal TaskCompletionSource? HoldServerControlWrites
    {
        get => _controlGate.HoldWrites;
        set => _controlGate.HoldWrites = value;
    }

    /// <summary>Completes when a held control write is reached.</summary>
    internal TaskCompletionSource? ServerControlWriteEntered
    {
        get => _controlGate.WriteEntered;
        set => _controlGate.WriteEntered = value;
    }

    /// <summary>When set, the server's transport close waits for this task. Tests hold an in-flight expiry close.</summary>
    internal TaskCompletionSource? HoldServerClose
    {
        get => _controlGate.HoldClose;
        set => _controlGate.HoldClose = value;
    }

    /// <summary>Completes when a held transport close is reached.</summary>
    internal TaskCompletionSource? ServerCloseEntered
    {
        get => _controlGate.CloseEntered;
        set => _controlGate.CloseEntered = value;
    }

    /// <summary>
    /// When set, the next server operation write waits for this task and does not observe cancellation.
    /// The wait is inside the stream write, so the handler holds the operation write lock.
    /// </summary>
    internal TaskCompletionSource? BlockOperationWrite
    {
        get => _controlGate.BlockOperationWrite;
        set => _controlGate.BlockOperationWrite = value;
    }

    /// <summary>Makes the operation streams observe the token of <c>StopSendingAsync</c> and <c>FinishAsync</c>.</summary>
    internal bool OperationStreamsHonorCancellation
    {
        get => _controlGate.OperationStreamsHonorCancellation;
        set => _controlGate.OperationStreamsHonorCancellation = value;
    }

    /// <summary>Completes when a blocked operation write is reached.</summary>
    internal TaskCompletionSource? OperationWriteEntered
    {
        get => _controlGate.OperationWriteEntered;
        set => _controlGate.OperationWriteEntered = value;
    }

    /// <summary>
    /// When set, the next server reset of an operation stream waits for this task before it reaches the peer, so the
    /// session's own ending is in flight while a refresh is judged.
    /// </summary>
    internal TaskCompletionSource? BlockOperationReset
    {
        get => _controlGate.BlockOperationReset;
        set => _controlGate.BlockOperationReset = value;
    }

    /// <summary>Completes when a blocked operation reset is reached.</summary>
    internal TaskCompletionSource? OperationResetEntered
    {
        get => _controlGate.OperationResetEntered;
        set => _controlGate.OperationResetEntered = value;
    }

    /// <summary>
    /// The next server <c>StopSendingAsync</c> of an operation stream waits for this task and observes its token.
    /// </summary>
    internal TaskCompletionSource? HoldNextStopSending
    {
        get => _controlGate.HoldNextStopSending;
        set => _controlGate.HoldNextStopSending = value;
    }

    /// <summary>Completes when a held stop of the peer's sending (<see cref="HoldNextStopSending"/>) is reached.</summary>
    internal TaskCompletionSource? HeldStopSendingEntered
    {
        get => _controlGate.HeldStopSendingEntered;
        set => _controlGate.HeldStopSendingEntered = value;
    }

    /// <summary>The first accepted operation stream's next write throws this exception, as a transport that failed would.</summary>
    internal Exception? FailFirstAcceptedOperationWrite
    {
        get => _controlGate.FailFirstAcceptedOperationWrite;
        set => _controlGate.FailFirstAcceptedOperationWrite = value;
    }

    /// <summary>
    /// The next server operation write waits for this task and observes its token, as a transport does when the peer
    /// gives the stream no flow-control credit: a deadline that cancels the token ends the wait.
    /// </summary>
    internal TaskCompletionSource? HoldNextOperationWrite
    {
        get => _controlGate.HoldNextOperationWrite;
        set => _controlGate.HoldNextOperationWrite = value;
    }

    /// <summary>Completes when a held operation write (<see cref="HoldNextOperationWrite"/>) is reached.</summary>
    internal TaskCompletionSource? HeldOperationWriteEntered
    {
        get => _controlGate.HeldOperationWriteEntered;
        set => _controlGate.HeldOperationWriteEntered = value;
    }

    /// <summary>The first accepted operation stream's next reset throws this exception, as a failed transport would.</summary>
    internal Exception? FailFirstAcceptedOperationReset
    {
        get => _controlGate.FailFirstAcceptedOperationReset;
        set => _controlGate.FailFirstAcceptedOperationReset = value;
    }

    /// <summary>How many resets of an operation stream the server has attempted.</summary>
    internal int OperationResetCount => Volatile.Read(ref _controlGate.OperationResetCount);

    /// <summary>
    /// Holds the first <c>PROBLEM</c> write on the first accepted operation stream until released, ignoring the write
    /// token so a re-judge deadline alone does not unblock it (M2 concurrent demote).
    /// </summary>
    internal TaskCompletionSource? HoldFirstAcceptedProblem
    {
        get => _controlGate.HoldFirstAcceptedProblem;
        set => _controlGate.HoldFirstAcceptedProblem = value;
    }

    /// <summary>Completes when <see cref="HoldFirstAcceptedProblem"/> is reached.</summary>
    internal TaskCompletionSource? FirstAcceptedProblemEntered
    {
        get => _controlGate.FirstAcceptedProblemEntered;
        set => _controlGate.FirstAcceptedProblemEntered = value;
    }

    internal static SessionHarness StartReady(
        IRefreshPolicy? policy = null,
        Task? holdAuthentication = null,
        SessionTransportKind transport = SessionTransportKind.WebTransport,
        SessionCodecKind codec = SessionCodecKind.MessagePack,
        Action<SessionPrincipal>? onCredentialRefreshed = null,
        IOperationHandler? handler = null,
        IReadOnlyList<IRecordHub>? recordHubs = null,
        ICredentialValidator? validator = null,
        TimeSpan? refreshValidationDeadline = null,
        bool allowAnonymous = false,
        ISessionBuffer? buffer = null,
        TimeSpan? maximumCredentialLifetime = null,
        int sessionBufferBytes = SessionLimits.SessionBufferedBytes,
        TimeSpan? terminalWriteDeadline = null,
        IOpenTransportAuthorizer? authorizer = null,
        TimeSpan? rejudgeDeadline = null,
        Action<CallContext, Exception, ExceptionMappingOutcome>? onExceptionMapped = null,
        TimeSpan? heldInputDeadline = null
    )
    {
        var harness = Create(
            policy,
            holdAuthentication,
            transport,
            codec,
            onCredentialRefreshed,
            handler,
            recordHubs,
            validator,
            refreshValidationDeadline,
            allowAnonymous,
            maximumCredentialLifetime,
            sessionBufferBytes,
            terminalWriteDeadline,
            authorizer,
            rejudgeDeadline,
            onExceptionMapped,
            heldInputDeadline
        );
        if (buffer is not null)
        {
            harness.Server.UseSessionBuffer(buffer);
        }

        harness.Server.Start();
        return harness;
    }

    internal static SessionHarness Create(
        IRefreshPolicy? policy = null,
        Task? holdAuthentication = null,
        SessionTransportKind transport = SessionTransportKind.WebTransport,
        SessionCodecKind codec = SessionCodecKind.MessagePack,
        Action<SessionPrincipal>? onCredentialRefreshed = null,
        IOperationHandler? handler = null,
        IReadOnlyList<IRecordHub>? recordHubs = null,
        ICredentialValidator? validator = null,
        TimeSpan? refreshValidationDeadline = null,
        bool allowAnonymous = false,
        TimeSpan? maximumCredentialLifetime = null,
        int sessionBufferBytes = SessionLimits.SessionBufferedBytes,
        TimeSpan? terminalWriteDeadline = null,
        IOpenTransportAuthorizer? authorizer = null,
        TimeSpan? rejudgeDeadline = null,
        Action<CallContext, Exception, ExceptionMappingOutcome>? onExceptionMapped = null,
        TimeSpan? heldInputDeadline = null
    )
    {
        var time = new ManualTimeProvider(Start);
        var duplex = new MemoryDuplexPair(transport, codec);
        var script = new ScriptableHandler();
        var options = new SessionOptions
        {
            TimeProvider = time,
            RefreshPolicy = policy ?? DefaultRefreshPolicy.Instance,
            Authorizer = authorizer ?? DefaultOpenTransportAuthorizer.Instance,
            RejudgeDeadline =
                rejudgeDeadline ?? TimeSpan.FromSeconds(SessionLimits.RejudgeDeadlineSeconds),
            HoldAuthentication = holdAuthentication,
            OnCredentialRefreshed = onCredentialRefreshed,
            RefreshValidationDeadline =
                refreshValidationDeadline
                ?? TimeSpan.FromSeconds(SessionLimits.RefreshValidationDeadlineSeconds),
            AllowAnonymous = allowAnonymous,
            MaximumCredentialLifetime =
                maximumCredentialLifetime
                ?? TimeSpan.FromHours(SessionLimits.MaximumCredentialLifetimeHours),
            SessionBufferBytes = sessionBufferBytes,
            TerminalWriteDeadline =
                terminalWriteDeadline
                ?? TimeSpan.FromSeconds(SessionLimits.TerminalWriteDeadlineSeconds),
            OnExceptionMapped = onExceptionMapped,
            HeldInputDeadline = heldInputDeadline ?? TimeSpan.FromSeconds(5),
        };
        var controlGate = new ControlWriteGateSession(duplex.Server);
        SessionServer? server = null;
        try
        {
            server = new SessionServer(
                controlGate,
                options,
                validator ?? new FixtureValidator(),
                new DeskCatalog(),
                handler ?? script,
                recordHubs
            );
            var harness = new SessionHarness(time, duplex, server, script, controlGate);
            server = null;
            return harness;
        }
        finally
        {
            server?.DisposeAsync().AsTask().GetAwaiter().GetResult();
        }
    }

    internal Task WriteHelloAsync(string version = "2.1") =>
        WriteControlAsync(
            FrameType.Hello,
            (c, o) => ProtocolCodec.WriteHello(c, o, new Hello(version))
        );

    internal Task WriteAuthenticateAsync(string? token) =>
        WriteControlAsync(
            FrameType.Authenticate,
            (c, o) => ProtocolCodec.WriteAuthenticate(c, o, new Authenticate(token))
        );

    internal Task WriteRefreshAsync(string token) =>
        WriteControlAsync(
            FrameType.Refresh,
            (c, o) => ProtocolCodec.WriteRefresh(c, o, new Refresh(token))
        );

    internal async Task<SessionFrame> HandshakeAsync(string? token = "member")
    {
        await WriteHelloAsync().ConfigureAwait(false);
        await WriteAuthenticateAsync(token).ConfigureAwait(false);
        var hello = await ReadControlAsync()
            .WaitAsync(TimeSpan.FromSeconds(5))
            .ConfigureAwait(false);
        Expect.That(hello is { Type: FrameType.Hello }, $"expected HELLO, got {hello?.Type}");
        var authenticated = await ReadControlAsync()
            .WaitAsync(TimeSpan.FromSeconds(5))
            .ConfigureAwait(false);
        Expect.That(
            authenticated is { Type: FrameType.Authenticated },
            $"expected AUTHENTICATED, got {authenticated?.Type}"
        );
        Expect.That(Server.IsReady, "server is not ready");
        return authenticated!;
    }

    internal Authenticated ReadAuthenticated(SessionFrame frame)
    {
        var reason = ProtocolCodec.ReadAuthenticated(
            Duplex.Client.Codec,
            frame.Payload.Span,
            out var value
        );
        Expect.That(reason == WireReason.None && value is not null, $"AUTHENTICATED {reason}");
        return value!;
    }

    internal Refreshed ReadRefreshed(SessionFrame frame)
    {
        var reason = ProtocolCodec.ReadRefreshed(
            Duplex.Client.Codec,
            frame.Payload.Span,
            out var value
        );
        Expect.That(reason == WireReason.None && value is not null, $"REFRESHED {reason}");
        return value!;
    }

    internal Problem ReadProblem(SessionFrame frame)
    {
        var reason = ProtocolCodec.ReadProblem(
            Duplex.Client.Codec,
            frame.Payload.Span,
            out var value
        );
        Expect.That(reason == WireReason.None && value is not null, $"PROBLEM {reason}");
        return value!;
    }

    internal async Task<IDuplexStream> OpenOperationAsync(
        string operation,
        params OpenParameter[] parameters
    )
    {
        var stream = await Duplex
            .Client.OpenStreamAsync(CancellationToken.None)
            .ConfigureAwait(false);
        await stream
            .WriteAsync(
                FrameBytes.Encode(
                    FrameType.Open,
                    Duplex.Client.Codec,
                    (c, o) => ProtocolCodec.WriteOpen(c, o, new Open(operation, parameters))
                ),
                CancellationToken.None
            )
            .ConfigureAwait(false);
        return stream;
    }

    internal Task<IDuplexStream> OpenGetAsync() =>
        OpenOperationAsync(
            "v1/items/get/{id}",
            new OpenParameter("id", new SlotValue.UuidValue(ItemId))
        );

    // OT-SES-330: END, then the direction finishes right after it.
    internal async Task WriteEndAsync(IDuplexStream stream)
    {
        await stream
            .WriteAsync(FrameBytes.Encode(SessionFrame.End), CancellationToken.None)
            .ConfigureAwait(false);
        await stream.FinishAsync(CancellationToken.None).ConfigureAwait(false);
    }

    internal async Task<SessionFrame?> ReadStreamAsync(IDuplexStream stream)
    {
        var raw = await stream.ReadAsync(CancellationToken.None).ConfigureAwait(false);
        if (raw.Length == 0)
        {
            return null;
        }

        var reason = FrameCodec.TryRead(
            raw.Span,
            Duplex.Client.Transport,
            SessionLimits.MessagePayload,
            out var frame,
            out _
        );
        Expect.That(reason == FrameReason.None, $"stream read {reason.ToCode()}");
        return frame;
    }

    /// <summary>
    /// Waits for the peer's reset of <paramref name="stream"/>. The end of the frames is not that reset: a PROBLEM carries
    /// the end of the server's direction, and the server stops the read in a second step that nothing orders before it.
    /// </summary>
    internal async Task WaitPeerResetAsync(IDuplexStream stream, StreamResetCode code)
    {
        var observable = (IResetObservable)stream;
        var reset = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        void Observed(StreamResetCode _) => reset.TrySetResult();
        observable.ResetObserved += Observed;
        try
        {
            while (
                (
                    await stream
                        .ReadAsync(CancellationToken.None)
                        .AsTask()
                        .WaitAsync(TimeSpan.FromSeconds(2))
                        .ConfigureAwait(false)
                ).Length != 0
            ) { }

            if (stream.PeerReset is null)
            {
                await reset.Task.WaitAsync(TimeSpan.FromSeconds(2)).ConfigureAwait(false);
            }
        }
        finally
        {
            observable.ResetObserved -= Observed;
        }

        Expect.That(
            stream.PeerReset == code,
            $"Stream reset {code.ToReason()} did not arrive; peer={stream.PeerReset?.ToReason() ?? "null"}."
        );
    }

    internal Task WriteControlAsync(
        FrameType type,
        Func<SessionCodecKind, IBufferWriter<byte>, WireReason> write
    ) =>
        Duplex
            .Client.Control.WriteAsync(
                FrameBytes.Encode(type, Duplex.Client.Codec, write),
                CancellationToken.None
            )
            .AsTask();

    internal Task WriteControlFrameAsync(SessionFrame frame) =>
        Duplex.Client.Control.WriteAsync(FrameBytes.Encode(frame), CancellationToken.None).AsTask();

    internal async Task<SessionFrame?> ReadControlAsync()
    {
        var raw = await Duplex
            .Client.Control.ReadAsync(CancellationToken.None)
            .ConfigureAwait(false);
        if (raw.Length == 0)
        {
            return null;
        }

        var reason = FrameCodec.TryRead(
            raw.Span,
            Duplex.Client.Transport,
            SessionLimits.MessagePayload,
            out var frame,
            out _
        );
        Expect.That(reason == FrameReason.None, $"control read {reason.ToCode()}");
        return frame;
    }

    internal async Task WaitClosedAsync(SessionCloseCode code)
    {
        await Duplex.Server.WhenClosed.WaitAsync(TimeSpan.FromSeconds(2)).ConfigureAwait(false);
        var got = Server.CloseCode ?? Duplex.Server.CloseCode;
        Expect.That(
            got == code,
            $"Session did not close {code.ToReason()}; server={Server.CloseCode?.ToReason() ?? "null"} transport={Duplex.Server.CloseCode?.ToReason() ?? "null"}."
        );
    }

    public async ValueTask DisposeAsync() => await Server.DisposeAsync().ConfigureAwait(false);
}

/// <summary>Forwards an <see cref="IDuplexSession"/> and can hold the next control write.</summary>
internal sealed class ControlWriteGateSession : IDuplexSession, IDeliveringSession
{
    private readonly IDuplexSession _inner;
    private readonly ControlWriteGateStream _control;

    internal ControlWriteGateSession(IDuplexSession inner)
    {
        _inner = inner;
        _control = new ControlWriteGateStream(inner.Control, this);
    }

    public bool Delivers => ((IDeliveringSession)_inner).Delivers;

    internal TaskCompletionSource? HoldWrites;

    internal TaskCompletionSource? WriteEntered;

    internal TaskCompletionSource? HoldClose;

    internal TaskCompletionSource? CloseEntered;

    internal TaskCompletionSource? BlockOperationWrite;

    internal TaskCompletionSource? OperationWriteEntered;

    internal TaskCompletionSource? BlockOperationReset;

    internal TaskCompletionSource? OperationResetEntered;

    internal Exception? FailFirstAcceptedOperationWrite;

    internal TaskCompletionSource? HoldNextOperationWrite;

    internal TaskCompletionSource? HeldOperationWriteEntered;

    internal Exception? FailFirstAcceptedOperationReset;

    internal TaskCompletionSource? HoldNextStopSending;

    internal TaskCompletionSource? HeldStopSendingEntered;

    internal int OperationResetCount;

    /// <summary>
    /// When set, an operation stream's <c>StopSendingAsync</c> and <c>FinishAsync</c> observe their token, as the
    /// WebSocket and WebTransport streams do. The memory stream ignores it.
    /// </summary>
    internal bool OperationStreamsHonorCancellation;

    /// <summary>
    /// Holds the first <c>PROBLEM</c> write on the first accepted operation stream until this task completes; the wait
    /// ignores the write token so a demote deadline alone does not release it.
    /// </summary>
    internal TaskCompletionSource? HoldFirstAcceptedProblem;

    /// <summary>Completes when <see cref="HoldFirstAcceptedProblem"/> is reached.</summary>
    internal TaskCompletionSource? FirstAcceptedProblemEntered;

    private int _acceptedStreams;

    internal readonly object WriteGate = new();

    public SessionTransportKind Transport => _inner.Transport;

    public SessionCodecKind Codec => _inner.Codec;

    public IDuplexStream Control => _control;

    public SessionCloseCode? CloseCode => _inner.CloseCode;

    public Task WhenClosed => _inner.WhenClosed;

    public event Action<ReadOnlyMemory<byte>>? DatagramReceived
    {
        add => _inner.DatagramReceived += value;
        remove => _inner.DatagramReceived -= value;
    }

    public ValueTask<IDuplexStream> OpenStreamAsync(CancellationToken cancellationToken) =>
        _inner.OpenStreamAsync(cancellationToken);

    public IAsyncEnumerable<IDuplexStream> AcceptStreamsAsync(
        CancellationToken cancellationToken
    ) => WrapAccepted(cancellationToken);

    private async IAsyncEnumerable<IDuplexStream> WrapAccepted(
        [EnumeratorCancellation] CancellationToken cancellationToken
    )
    {
        await foreach (
            var stream in _inner.AcceptStreamsAsync(cancellationToken).ConfigureAwait(false)
        )
        {
            var index = Interlocked.Increment(ref _acceptedStreams) - 1;
            yield return new OperationWriteGateStream(stream, this, index);
        }
    }

    public ValueTask SendDatagramAsync(
        ReadOnlyMemory<byte> payload,
        CancellationToken cancellationToken
    ) => _inner.SendDatagramAsync(payload, cancellationToken);

    public void ObservePeerClose(SessionCloseCode code) => _inner.ObservePeerClose(code);

    public async ValueTask CloseAsync(SessionCloseCode code, CancellationToken cancellationToken)
    {
        var hold = HoldClose;
        if (hold is not null)
        {
            CloseEntered?.TrySetResult();
            await hold.Task.WaitAsync(cancellationToken).ConfigureAwait(false);
        }

        await _inner.CloseAsync(code, cancellationToken).ConfigureAwait(false);
    }
}

/// <summary>
/// Forwards an operation stream and can hold the next server write without observing cancellation,
/// so a re-judge has to time out the write lock instead of unblocking the write. A reset the inner stream
/// observes is forwarded, as the memory transport reports it (OT-SES-501).
/// </summary>
internal sealed class OperationWriteGateStream : IDuplexStream, IResetObservable
{
    private readonly IDuplexStream _inner;
    private readonly ControlWriteGateSession _session;
    private readonly int _acceptedIndex;

    internal OperationWriteGateStream(
        IDuplexStream inner,
        ControlWriteGateSession session,
        int acceptedIndex
    )
    {
        _inner = inner;
        _session = session;
        _acceptedIndex = acceptedIndex;
    }

    public StreamResetCode? PeerReset => _inner.PeerReset;

    [System.Diagnostics.CodeAnalysis.SuppressMessage(
        "Design",
        "CA1003:Use generic EventHandler",
        Justification = "IResetObservable takes the reset code, not EventArgs."
    )]
    public event Action<StreamResetCode>? ResetObserved
    {
        add => ((IResetObservable)_inner).ResetObserved += value;
        remove => ((IResetObservable)_inner).ResetObserved -= value;
    }

    private void TakeWriteHooks(
        ReadOnlyMemory<byte> frame,
        out TaskCompletionSource? block,
        out Exception? fault,
        out TaskCompletionSource? firstProblemHold
    )
    {
        lock (_session.WriteGate)
        {
            block = _session.BlockOperationWrite;
            if (block is not null)
            {
                _session.BlockOperationWrite = null;
            }

            // First accepted stream only: concurrent re-judge races otherwise steal the one-shot fault from the
            // stream the test pinned (OT-SES-253 failed-reset sibling).
            fault = null;
            if (_acceptedIndex == 0)
            {
                fault = _session.FailFirstAcceptedOperationWrite;
                _session.FailFirstAcceptedOperationWrite = null;
            }

            firstProblemHold = null;
            if (_acceptedIndex == 0 && frame.Length > 0 && frame.Span[0] == (byte)FrameType.Problem)
            {
                firstProblemHold = _session.HoldFirstAcceptedProblem;
                _session.HoldFirstAcceptedProblem = null;
            }
        }
    }

    public async ValueTask WriteAsync(
        ReadOnlyMemory<byte> frame,
        CancellationToken cancellationToken
    )
    {
        TakeWriteHooks(frame, out var block, out var fault, out var firstProblemHold);

        if (fault is not null)
        {
            throw fault;
        }

        if (firstProblemHold is not null)
        {
            _session.FirstAcceptedProblemEntered?.TrySetResult();
            // Ignore the write token: the sibling demote must finish while this PROBLEM stays held.
            await firstProblemHold.Task.ConfigureAwait(false);
        }

        TaskCompletionSource? hold;
        lock (_session.WriteGate)
        {
            hold = _session.HoldNextOperationWrite;
            _session.HoldNextOperationWrite = null;
        }

        if (hold is not null)
        {
            _session.HeldOperationWriteEntered?.TrySetResult();
            await hold.Task.WaitAsync(cancellationToken).ConfigureAwait(false);
        }

        if (block is not null)
        {
            _session.OperationWriteEntered?.TrySetResult();
            // This write already entered and does not observe cancellation, which is the demote
            // case the deadline has to bound. The frame is attempted when the test releases it.
            await block.Task.ConfigureAwait(false);
            await _inner.WriteAsync(frame, CancellationToken.None).ConfigureAwait(false);
            return;
        }

        await _inner.WriteAsync(frame, cancellationToken).ConfigureAwait(false);
    }

    public ValueTask<ReadOnlyMemory<byte>> ReadAsync(CancellationToken cancellationToken) =>
        _inner.ReadAsync(cancellationToken);

    public ValueTask FinishAsync(CancellationToken cancellationToken)
    {
        if (_session.OperationStreamsHonorCancellation)
        {
            cancellationToken.ThrowIfCancellationRequested();
        }

        return _inner.FinishAsync(cancellationToken);
    }

    public async ValueTask ResetAsync(StreamResetCode code, CancellationToken cancellationToken)
    {
        TaskCompletionSource? block;
        Exception? resetFault;
        lock (_session.WriteGate)
        {
            block = _session.BlockOperationReset;
            if (block is not null)
            {
                _session.BlockOperationReset = null;
            }

            resetFault = null;
            if (_acceptedIndex == 0)
            {
                resetFault = _session.FailFirstAcceptedOperationReset;
                _session.FailFirstAcceptedOperationReset = null;
            }
        }

        Interlocked.Increment(ref _session.OperationResetCount);
        if (resetFault is not null)
        {
            throw resetFault;
        }

        if (block is not null)
        {
            _session.OperationResetEntered?.TrySetResult();
            await block.Task.ConfigureAwait(false);
        }

        if (_session.OperationStreamsHonorCancellation)
        {
            cancellationToken.ThrowIfCancellationRequested();
        }

        await _inner.ResetAsync(code, cancellationToken).ConfigureAwait(false);
    }

    public async ValueTask StopSendingAsync(
        StreamResetCode code,
        CancellationToken cancellationToken
    )
    {
        TaskCompletionSource? hold;
        lock (_session.WriteGate)
        {
            hold = _session.HoldNextStopSending;
            _session.HoldNextStopSending = null;
        }

        if (hold is not null)
        {
            _session.HeldStopSendingEntered?.TrySetResult();
            await hold.Task.WaitAsync(cancellationToken).ConfigureAwait(false);
        }

        if (_session.OperationStreamsHonorCancellation)
        {
            cancellationToken.ThrowIfCancellationRequested();
        }

        await _inner.StopSendingAsync(code, cancellationToken).ConfigureAwait(false);
    }
}

internal sealed class ControlWriteGateStream : IDuplexStream
{
    private readonly IDuplexStream _inner;
    private readonly ControlWriteGateSession _session;

    internal ControlWriteGateStream(IDuplexStream inner, ControlWriteGateSession session)
    {
        _inner = inner;
        _session = session;
    }

    public StreamResetCode? PeerReset => _inner.PeerReset;

    public async ValueTask WriteAsync(
        ReadOnlyMemory<byte> frame,
        CancellationToken cancellationToken
    )
    {
        var hold = _session.HoldWrites;
        if (hold is not null)
        {
            _session.WriteEntered?.TrySetResult();
            await hold.Task.WaitAsync(cancellationToken).ConfigureAwait(false);
        }

        await _inner.WriteAsync(frame, cancellationToken).ConfigureAwait(false);
    }

    public ValueTask<ReadOnlyMemory<byte>> ReadAsync(CancellationToken cancellationToken) =>
        _inner.ReadAsync(cancellationToken);

    public ValueTask FinishAsync(CancellationToken cancellationToken) =>
        _inner.FinishAsync(cancellationToken);

    public ValueTask ResetAsync(StreamResetCode code, CancellationToken cancellationToken) =>
        _inner.ResetAsync(code, cancellationToken);

    public ValueTask StopSendingAsync(StreamResetCode code, CancellationToken cancellationToken) =>
        _inner.StopSendingAsync(code, cancellationToken);
}
