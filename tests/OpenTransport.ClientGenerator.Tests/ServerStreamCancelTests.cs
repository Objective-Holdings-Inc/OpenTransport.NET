// Copyright (c) 2026 Objective Holdings Inc.
// SPDX-License-Identifier: LicenseRef-Objective-Holdings-SAL-1.0
// Source-available, not open source. Use is subject to LICENSE.md in the repository root.
using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;
using OpenTransport.Serialization.Tests;
using TUnit.Core;

namespace OpenTransport.ClientGenerator.Tests;

/// <summary>
/// A server-stream operation of a generated hub, run on a real <c>SessionServer</c> over the in-memory transport: the
/// peer cancels the call with a <c>RESET</c> <c>cancel</c> (OT-SES-351, OT-SES-501) and the generated dispatcher must
/// cancel the token it gave the stub, dispose the stub's enumerator (its <c>finally</c> runs), and write nothing
/// more: the peer reads the end of the stream, not an <c>END</c> or a <c>PROBLEM</c>. The scenario is compiled next to
/// the generated output of <c>Golden/shapes.catalog.json</c>, the way <c>DuplexHubFixtureTests</c> runs its scenario.
/// </summary>
internal sealed class ServerStreamCancelTests
{
    private const string NAMESPACE = "Acme.Shapes";

    [Test]
    public async Task APeerCancelOfAGeneratedServerStreamCancelsTheStubAndDisposesItsEnumerator()
    {
        var (assembly, problems) = S2Compiler.Load(
            Workspace.GenerateServices(Workspace.GoldenCatalog("shapes"), NAMESPACE),
            Scenario
        );
        Expect.That(assembly is not null, string.Join("\n", problems.Take(20)));
        var run = assembly!
            .GetType(NAMESPACE + ".ServerStreamCancelScenario")!
            .GetMethod("RunAsync", BindingFlags.NonPublic | BindingFlags.Static)!;
        var failures = await (
            (Task<IReadOnlyList<string>>)run.Invoke(null, [CancellationToken.None])!
        ).ConfigureAwait(false);
        Expect.That(failures.Count == 0, string.Join("\n", failures));
    }

    /// <summary>
    /// The generated client of the same operation: the caller cancels its token while the call is open, or stops
    /// enumerating, and the client resets the stream with <c>cancel</c> (OT-SES-351), so the server's stub is cancelled
    /// and its enumerator disposed (#182).
    /// </summary>
    [Test]
    public async Task ACallerCancelOfAnOpenGeneratedServerStreamCallResetsTheStream()
    {
        var (assembly, problems) = S2Compiler.Load(
            Workspace.GenerateServices(Workspace.GoldenCatalog("shapes"), NAMESPACE),
            Scenario
        );
        Expect.That(assembly is not null, string.Join("\n", problems.Take(20)));
        var run = assembly!
            .GetType(NAMESPACE + ".ServerStreamCancelScenario")!
            .GetMethod("RunCallerCancelAsync", BindingFlags.NonPublic | BindingFlags.Static)!;
        var failures = await (
            (Task<IReadOnlyList<string>>)run.Invoke(null, [CancellationToken.None])!
        ).ConfigureAwait(false);
        Expect.That(failures.Count == 0, string.Join("\n", failures));
    }

    private const string Scenario = """
        using System;
        using System.Buffers;
        using System.Collections.Generic;
        using System.Runtime.CompilerServices;
        using System.Threading;
        using System.Threading.Tasks;
        using OpenTransport.Serialization;
        using OpenTransport.Serialization.Generated;
        using OpenTransport.Session;

        namespace Acme.Shapes
        {
            internal static class ServerStreamCancelScenario
            {
                private static readonly TimeSpan Bound = TimeSpan.FromSeconds(30);
                private static readonly Guid CallId = Guid.Parse("5f0c8a1e-2b3d-4c5e-8f9a-0b1c2d3e4f50");

                internal static async Task<IReadOnlyList<string>> RunAsync(CancellationToken cancellationToken)
                {
                    var failures = new List<string>();
                    foreach (var codec in new[] { SessionCodecKind.MessagePack, SessionCodecKind.Json })
                    {
                        await APeerCancelEndsTheStubAsync(codec, failures, cancellationToken).ConfigureAwait(false);
                    }

                    return failures;
                }

                internal static async Task<IReadOnlyList<string>> RunCallerCancelAsync(CancellationToken cancellationToken)
                {
                    var failures = new List<string>();
                    foreach (var codec in new[] { SessionCodecKind.MessagePack, SessionCodecKind.Json })
                    {
                        foreach (var how in new[] { "token", "dispose" })
                        {
                            await ACallerCancelEndsTheStubAsync(codec, how, failures, cancellationToken).ConfigureAwait(false);
                        }

                        await ACancelWhileTheRequestWriteIsBlockedResetsTheCallAsync(codec, failures, cancellationToken).ConfigureAwait(false);
                        foreach (var throwing in new[] { false, true })
                        {
                            await ACallerCancelOfADuplexCallEndsTheStubAsync(codec, throwing, failures, cancellationToken).ConfigureAwait(false);
                        }
                    }

                    return failures;
                }

                /// <summary>The server takes no data on the call's stream: the request write blocks, and the caller cancels.</summary>
                private static async Task ACancelWhileTheRequestWriteIsBlockedResetsTheCallAsync(
                    SessionCodecKind codec,
                    List<string> failures,
                    CancellationToken cancellationToken
                )
                {
                    var label = codec + " blocked request write";
                    var pair = new MemoryDuplexPair(SessionTransportKind.WebTransport, codec);
                    var blocking = new BlockingSession(pair.Client);
                    await using var server = new SessionServer(
                        pair.Server,
                        new SessionOptions(),
                        new Tokens(),
                        new DemoCatalog(),
                        new DemoDispatcher(new WatchStub()),
                        null
                    );
                    await using var client = new SessionClient(
                        blocking,
                        new SessionClientOptions { CatalogVersion = DemoCatalog.Version, EnableAutoRefresh = false },
                        (_, _) => ValueTask.FromResult<string?>("reader")
                    );
                    server.Start();
                    await client.HandshakeAsync(cancellationToken).ConfigureAwait(false);

                    using var cancel = new CancellationTokenSource();
                    var hub = new CallsHubClient(client);
                    await using var enumerator = hub.WatchAsync(CallId, new Empty(), cancel.Token).GetAsyncEnumerator(cancel.Token);
                    var moving = enumerator.MoveNextAsync().AsTask();
                    try
                    {
                        await blocking.WriteBlocked.Task.WaitAsync(TimeSpan.FromSeconds(10), cancellationToken).ConfigureAwait(false);
                    }
                    catch (TimeoutException)
                    {
                        failures.Add($"{label}: the request write was not reached");
                        return;
                    }

                    await cancel.CancelAsync().ConfigureAwait(false);
                    try
                    {
                        await moving.WaitAsync(TimeSpan.FromSeconds(10), cancellationToken).ConfigureAwait(false);
                        failures.Add($"{label}: the call did not fail when cancelled");
                    }
                    catch (OperationCanceledException)
                    {
                    }

                    if (blocking.Resets.Count != 1 || blocking.Resets[0] != StreamResetCode.Cancel)
                    {
                        failures.Add($"{label}: the stream was reset with [{string.Join(",", blocking.Resets)}], not with one cancel");
                    }
                }

                /// <summary>The generated duplex client gives its call up with a reset when the caller cancels (OT-SES-351).</summary>
                private static async Task ACallerCancelOfADuplexCallEndsTheStubAsync(
                    SessionCodecKind codec,
                    bool throwing,
                    List<string> failures,
                    CancellationToken cancellationToken
                )
                {
                    var label = codec + (throwing ? " duplex with a request sequence that throws" : " duplex");
                    var stub = new WatchStub();
                    var pair = new MemoryDuplexPair(SessionTransportKind.WebTransport, codec);
                    await using var server = new SessionServer(
                        pair.Server,
                        new SessionOptions(),
                        new Tokens(),
                        new DemoCatalog(),
                        new DemoDispatcher(stub),
                        null
                    );
                    await using var client = new SessionClient(
                        pair.Client,
                        new SessionClientOptions { CatalogVersion = DemoCatalog.Version, EnableAutoRefresh = false },
                        (_, _) => ValueTask.FromResult<string?>("reader")
                    );
                    server.Start();
                    await client.HandshakeAsync(cancellationToken).ConfigureAwait(false);

                    using var cancel = new CancellationTokenSource();
                    var hub = new CallsHubClient(client);
                    var request = throwing ? ThrowingAfterOne(cancel.Token) : NeverEnding(cancel.Token);
                    var enumerator = hub.ChatAsync(CallId, request, cancel.Token).GetAsyncEnumerator(cancel.Token);
                    var ended = false;
                    try
                    {
                        if (!await enumerator.MoveNextAsync().ConfigureAwait(false))
                        {
                            failures.Add($"{label}: the call ended before the first note");
                            return;
                        }
                    }
                    catch (InvalidOperationException) when (throwing)
                    {
                        // The caller's own sequence threw and its exception surfaced at once, unchanged: the call is
                        // given up with a reset all the same.
                        ended = true;
                    }

                    if (!ended)
                    {
                        await cancel.CancelAsync().ConfigureAwait(false);
                        try
                        {
                            while (await enumerator.MoveNextAsync().ConfigureAwait(false))
                            {
                            }

                            failures.Add($"{label}: the cancelled call ended without an exception");
                        }
                        catch (OperationCanceledException)
                        {
                        }
                        catch (InvalidOperationException) when (throwing)
                        {
                        }
                    }

                    try
                    {
                        await enumerator.DisposeAsync().ConfigureAwait(false);
                    }
                    catch (InvalidOperationException) when (throwing)
                    {
                        // The caller's own sequence threw: its exception surfaces from the dispose, unchanged.
                    }

                    try
                    {
                        await stub.Finished.Task.WaitAsync(TimeSpan.FromSeconds(10), cancellationToken).ConfigureAwait(false);
                    }
                    catch (TimeoutException)
                    {
                        failures.Add($"{label}: the stub's enumerator was not disposed after the caller's cancel");
                        return;
                    }

                    if (!stub.TokenWasCancelled)
                    {
                        failures.Add($"{label}: the enumerator was disposed but the stub's token was not cancelled");
                    }
                }

                private static async IAsyncEnumerable<Note> ThrowingAfterOne([EnumeratorCancellation] CancellationToken cancellationToken)
                {
                    yield return new Note { Id = CallId, Text = "request" };
                    await Task.Yield();
                    throw new InvalidOperationException("the caller's own sequence threw");
                }

                private static async IAsyncEnumerable<Note> NeverEnding([EnumeratorCancellation] CancellationToken cancellationToken)
                {
                    await Task.Delay(Timeout.Infinite, cancellationToken).ConfigureAwait(false);
                    yield break;
                }

                private static async Task ACallerCancelEndsTheStubAsync(
                    SessionCodecKind codec,
                    string how,
                    List<string> failures,
                    CancellationToken cancellationToken
                )
                {
                    var label = codec + " " + how;
                    var stub = new WatchStub();
                    var pair = new MemoryDuplexPair(SessionTransportKind.WebTransport, codec);
                    await using var server = new SessionServer(
                        pair.Server,
                        new SessionOptions(),
                        new Tokens(),
                        new DemoCatalog(),
                        new DemoDispatcher(stub),
                        null
                    );
                    await using var client = new SessionClient(
                        pair.Client,
                        new SessionClientOptions { CatalogVersion = DemoCatalog.Version, EnableAutoRefresh = false },
                        (_, _) => ValueTask.FromResult<string?>("reader")
                    );
                    server.Start();
                    await client.HandshakeAsync(cancellationToken).ConfigureAwait(false);

                    using var cancel = new CancellationTokenSource();
                    var hub = new CallsHubClient(client);
                    var enumerator = hub.WatchAsync(CallId, new Empty(), cancel.Token).GetAsyncEnumerator(cancel.Token);
                    if (!await enumerator.MoveNextAsync().ConfigureAwait(false))
                    {
                        failures.Add($"{label}: the call ended before the first note");
                        return;
                    }

                    if (how == "token")
                    {
                        await cancel.CancelAsync().ConfigureAwait(false);
                        try
                        {
                            while (await enumerator.MoveNextAsync().ConfigureAwait(false))
                            {
                            }

                            failures.Add($"{label}: the cancelled call ended without an exception");
                        }
                        catch (OperationCanceledException)
                        {
                        }
                    }

                    await enumerator.DisposeAsync().ConfigureAwait(false);

                    try
                    {
                        await stub.Finished.Task.WaitAsync(TimeSpan.FromSeconds(10), cancellationToken).ConfigureAwait(false);
                    }
                    catch (TimeoutException)
                    {
                        failures.Add($"{label}: the stub's enumerator was not disposed after the caller's cancel");
                        return;
                    }

                    if (!stub.TokenWasCancelled)
                    {
                        failures.Add($"{label}: the enumerator was disposed but the stub's token was not cancelled");
                    }
                }

                private static async Task APeerCancelEndsTheStubAsync(
                    SessionCodecKind codec,
                    List<string> failures,
                    CancellationToken cancellationToken
                )
                {
                    var stub = new WatchStub();
                    var pair = new MemoryDuplexPair(SessionTransportKind.WebTransport, codec);
                    await using var server = new SessionServer(
                        pair.Server,
                        new SessionOptions(),
                        new Tokens(),
                        new DemoCatalog(),
                        new DemoDispatcher(stub),
                        null
                    );
                    await using var client = new SessionClient(
                        pair.Client,
                        new SessionClientOptions { CatalogVersion = DemoCatalog.Version, EnableAutoRefresh = false },
                        (_, _) => ValueTask.FromResult<string?>("reader")
                    );
                    server.Start();
                    await client.HandshakeAsync(cancellationToken).ConfigureAwait(false);

                    var stream = await client
                        .OpenCallAsync(
                            new Open(DemoCatalog.Op_Calls_Watch, [new OpenParameter("id", new SlotValue.UuidValue(CallId))]),
                            cancellationToken
                        )
                        .ConfigureAwait(false);
                    var request = new ArrayBufferWriter<byte>();
                    var written = codec == SessionCodecKind.Json
                        ? EmptyCodec.Json.Write(new Empty(), request)
                        : EmptyCodec.MessagePack.Write(new Empty(), request);
                    if (written != WireReason.None)
                    {
                        failures.Add($"{codec}: the request did not encode: {written}");
                        return;
                    }

                    await WriteAsync(stream, new SessionFrame(FrameType.Message, request.WrittenMemory), cancellationToken).ConfigureAwait(false);
                    await WriteAsync(stream, SessionFrame.End, cancellationToken).ConfigureAwait(false);
                    await stream.FinishAsync(cancellationToken).ConfigureAwait(false);

                    var first = await ReadAsync(stream, cancellationToken).ConfigureAwait(false);
                    if (first is not { Type: FrameType.Message })
                    {
                        failures.Add($"{codec}: the first frame of the stream is {first?.Type.ToString() ?? "the end"}, not a MESSAGE");
                        return;
                    }

                    await stream.ResetAsync(StreamResetCode.Cancel, cancellationToken).ConfigureAwait(false);

                    try
                    {
                        await stub.Finished.Task.WaitAsync(Bound, cancellationToken).ConfigureAwait(false);
                    }
                    catch (TimeoutException)
                    {
                        failures.Add($"{codec}: the stub's enumerator was not disposed after the peer's cancel");
                        return;
                    }

                    if (!stub.TokenWasCancelled)
                    {
                        failures.Add($"{codec}: the enumerator was disposed but the stub's token was not cancelled");
                    }

                    // The peer reset the stream: what it reads is the end of the stream, never an END or a PROBLEM (OT-SES-501).
                    var after = await ReadAsync(stream, cancellationToken).ConfigureAwait(false);
                    if (after is not null)
                    {
                        failures.Add($"{codec}: a {after.Type} frame followed the peer's reset");
                    }
                }

                private static async Task WriteAsync(IDuplexStream stream, SessionFrame frame, CancellationToken cancellationToken)
                {
                    var buffer = new ArrayBufferWriter<byte>();
                    FrameCodec.Write(buffer, frame);
                    await stream.WriteAsync(buffer.WrittenMemory, cancellationToken).ConfigureAwait(false);
                }

                /// <summary>The next frame, or null when the stream ended with no frame.</summary>
                private static async Task<SessionFrame?> ReadAsync(IDuplexStream stream, CancellationToken cancellationToken)
                {
                    var raw = await stream.ReadAsync(cancellationToken).AsTask().WaitAsync(Bound, cancellationToken).ConfigureAwait(false);
                    if (raw.Length == 0)
                    {
                        return null;
                    }

                    var reason = FrameCodec.TryRead(raw.Span, SessionTransportKind.WebTransport, SessionLimits.MessagePayload, out var frame, out var consumed);
                    if (reason != FrameReason.None || frame is null || consumed != raw.Length)
                    {
                        throw new InvalidOperationException("unreadable frame: " + reason);
                    }

                    return frame;
                }

                private sealed class Tokens : ICredentialValidator
                {
                    public ValueTask<CredentialValidation> ValidateAsync(string token, DateTimeOffset now, CancellationToken cancellationToken) =>
                        ValueTask.FromResult(
                            CredentialValidation.Accept(new SessionPrincipal("subject", "https://issuer.example", ["reader"], now), now.AddSeconds(300))
                        );
                }

                /// <summary>A client session whose operation streams block the write after the OPEN until its token is cancelled.</summary>
                private sealed class BlockingSession(IDuplexSession inner) : IDuplexSession
                {
                    internal TaskCompletionSource WriteBlocked { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

                    internal List<StreamResetCode> Resets { get; } = [];

                    public SessionTransportKind Transport => inner.Transport;

                    public SessionCodecKind Codec => inner.Codec;

                    public IDuplexStream Control => inner.Control;

                    public SessionCloseCode? CloseCode => inner.CloseCode;

                    public Task WhenClosed => inner.WhenClosed;

                    public event Action<ReadOnlyMemory<byte>>? DatagramReceived
                    {
                        add => inner.DatagramReceived += value;
                        remove => inner.DatagramReceived -= value;
                    }

                    public async ValueTask<IDuplexStream> OpenStreamAsync(CancellationToken cancellationToken) =>
                        new BlockingStream(await inner.OpenStreamAsync(cancellationToken).ConfigureAwait(false), this);

                    public IAsyncEnumerable<IDuplexStream> AcceptStreamsAsync(CancellationToken cancellationToken) => inner.AcceptStreamsAsync(cancellationToken);

                    public ValueTask SendDatagramAsync(ReadOnlyMemory<byte> payload, CancellationToken cancellationToken) => inner.SendDatagramAsync(payload, cancellationToken);

                    public void ObservePeerClose(SessionCloseCode code) => inner.ObservePeerClose(code);

                    public ValueTask CloseAsync(SessionCloseCode code, CancellationToken cancellationToken) => inner.CloseAsync(code, cancellationToken);
                }

                private sealed class BlockingStream(IDuplexStream inner, BlockingSession session) : IDuplexStream
                {
                    private int _writes;

                    public StreamResetCode? PeerReset => inner.PeerReset;

                    public async ValueTask WriteAsync(ReadOnlyMemory<byte> frame, CancellationToken cancellationToken)
                    {
                        // The first write is the OPEN; the next one, the request, finds the server taking no data.
                        if (Interlocked.Increment(ref _writes) == 2)
                        {
                            session.WriteBlocked.TrySetResult();
                            await Task.Delay(Timeout.Infinite, cancellationToken).ConfigureAwait(false);
                        }

                        await inner.WriteAsync(frame, cancellationToken).ConfigureAwait(false);
                    }

                    public ValueTask<ReadOnlyMemory<byte>> ReadAsync(CancellationToken cancellationToken) => inner.ReadAsync(cancellationToken);

                    public ValueTask FinishAsync(CancellationToken cancellationToken) => inner.FinishAsync(cancellationToken);

                    public ValueTask ResetAsync(StreamResetCode code, CancellationToken cancellationToken)
                    {
                        lock (session.Resets)
                        {
                            session.Resets.Add(code);
                        }

                        return inner.ResetAsync(code, cancellationToken);
                    }

                    public ValueTask StopSendingAsync(StreamResetCode code, CancellationToken cancellationToken) => inner.StopSendingAsync(code, cancellationToken);
                }

                /// <summary>Yields a note every 10 ms until its token is cancelled, and says when its enumerator was disposed.</summary>
                private sealed class WatchStub : CallsHub
                {
                    internal TaskCompletionSource Finished { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

                    internal bool TokenWasCancelled { get; private set; }

                    public override async IAsyncEnumerable<Note> WatchAsync(Guid id, Empty request, OperationCall call, [EnumeratorCancellation] CancellationToken cancellationToken)
                    {
                        try
                        {
                            while (true)
                            {
                                yield return new Note { Id = id, Text = "watch" };
                                await Task.Delay(TimeSpan.FromMilliseconds(10), cancellationToken).ConfigureAwait(false);
                            }
                        }
                        finally
                        {
                            TokenWasCancelled = cancellationToken.IsCancellationRequested;
                            _ = Finished.TrySetResult();
                        }
                    }

                    public override Task<Empty> AtAsync(int index, DateOnly day, OperationCall call, CancellationToken cancellationToken) => throw new NotImplementedException();

                    public override async IAsyncEnumerable<Note> ChatAsync(Guid id, IAsyncEnumerable<Note> request, OperationCall call, [EnumeratorCancellation] CancellationToken cancellationToken)
                    {
                        try
                        {
                            yield return new Note { Id = id, Text = "chat" };
                            await Task.Delay(Timeout.Infinite, cancellationToken).ConfigureAwait(false);
                        }
                        finally
                        {
                            TokenWasCancelled = cancellationToken.IsCancellationRequested;
                            _ = Finished.TrySetResult();
                        }
                    }

                    public override Task<Note> GetAsync(Guid id, OperationCall call, CancellationToken cancellationToken) => throw new NotImplementedException();

                    public override Task<Note> PutAsync(Note request, OperationCall call, CancellationToken cancellationToken) => throw new NotImplementedException();

                    public override Task<Empty> UploadAsync(IAsyncEnumerable<Note> request, OperationCall call, CancellationToken cancellationToken) => throw new NotImplementedException();
                }
            }
        }
        """;
}
