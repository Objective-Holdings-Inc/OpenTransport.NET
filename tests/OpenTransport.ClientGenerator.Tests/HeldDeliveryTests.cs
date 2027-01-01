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
/// OT-SES-266 through the generated client and dispatcher of <c>Golden/shapes.catalog.json</c> over the in-memory
/// transport: what had arrived is delivered, then the call reports the close.
/// </summary>
internal sealed class HeldDeliveryTests
{
    private const string NAMESPACE = "Acme.Shapes";

    [Test]
    [Arguments("UnaryFailsWithTheCloseAsync")]
    [Arguments("ServerStreamAsync")]
    [Arguments("PushAsync")]
    [Arguments("RecordAsync")]
    [Arguments("ClientStreamHandlerAsync")]
    [Arguments("UnstartedUnaryAsync")]
    [Arguments("UnaryResetByThePeerAsync")]
    [Arguments("PushResetByThePeerAsync")]
    [Arguments("ClientStreamRevokedAsync")]
    public async Task OtSes266_TheGeneratedCodeDeliversThenReportsTheEnd(string scenario)
    {
        var (assembly, problems) = S2Compiler.Load(
            Workspace.GenerateServices(Workspace.GoldenCatalog("shapes"), NAMESPACE),
            Scenario
        );
        Expect.That(assembly is not null, string.Join("\n", problems.Take(20)));
        var run = assembly!
            .GetType(NAMESPACE + ".HeldDeliveryScenario")!
            .GetMethod(scenario, BindingFlags.NonPublic | BindingFlags.Static)!;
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
            internal static class HeldDeliveryScenario
            {
                private static readonly TimeSpan Bound = TimeSpan.FromSeconds(10);
                private static readonly Guid Id = Guid.Parse("5f0c8a1e-2b3d-4c5e-8f9a-0b1c2d3e4f50");
                private static readonly Guid SecondId = Guid.Parse("7c3e2b1a-0d4f-4a5b-9c8d-e7f6a5b4c3d2");

                internal static async Task<IReadOnlyList<string>> UnaryFailsWithTheCloseAsync(CancellationToken ct)
                {
                    var failures = new List<string>();
                    var calls = new Calls();
                    await using var session = await Connect(calls, ct).ConfigureAwait(false);
                    var pending = new CallsHubClient(session.Client).GetAsync(Id, ct);
                    await calls.Entered.Task.WaitAsync(Bound, ct).ConfigureAwait(false);
                    await session.CloseByServer(ct).ConfigureAwait(false);
                    await ExpectClosed(failures, "unary", () => pending).ConfigureAwait(false);
                    return failures;
                }

                internal static async Task<IReadOnlyList<string>> ServerStreamAsync(CancellationToken ct)
                {
                    var failures = new List<string>();
                    await using var session = await Connect(new Calls(), ct, countSent: true).ConfigureAwait(false);
                    var sent = session.Sent.When(2);
                    await using var notes = new CallsHubClient(session.Client).WatchAsync(Id, new Empty(), ct).GetAsyncEnumerator(ct);
                    Expect(failures, await notes.MoveNextAsync().AsTask().WaitAsync(Bound, ct).ConfigureAwait(false), "no first item");
                    await sent.WaitAsync(Bound, ct).ConfigureAwait(false);
                    await session.CloseByServer(ct).ConfigureAwait(false);
                    Expect(failures, await notes.MoveNextAsync().AsTask().WaitAsync(Bound, ct).ConfigureAwait(false), "the second item was lost");
                    Expect(failures, notes.Current.Text == "two", "the second item is " + notes.Current.Text);
                    await ExpectClosed(failures, "server stream", () => notes.MoveNextAsync().AsTask()).ConfigureAwait(false);
                    return failures;
                }

                internal static async Task<IReadOnlyList<string>> PushAsync(CancellationToken ct)
                {
                    var failures = new List<string>();
                    await using var session = await Connect(new Calls(), ct, countSent: true).ConfigureAwait(false);
                    var hub = new CallsHubClient(session.Client);
                    var channel = await hub.OpenClientChannelAsync(ct).ConfigureAwait(false);
                    await DemoBindings.WhenClientReady_CallsAsync(session.Server, ct).AsTask().WaitAsync(Bound, ct).ConfigureAwait(false);
                    var sent = session.Sent.When(2);
                    await DemoBindings.Push_Calls_NotifyAsync(session.Server, "one", ct).ConfigureAwait(false);
                    await DemoBindings.Push_Calls_NotifyAsync(session.Server, "two", ct).ConfigureAwait(false);
                    await sent.WaitAsync(Bound, ct).ConfigureAwait(false);
                    await session.CloseByServer(ct).ConfigureAwait(false);
                    foreach (var expected in new[] { "one", "two" })
                    {
                        var value = await hub.ReadNotifyAsync(channel, ct).WaitAsync(Bound, ct).ConfigureAwait(false);
                        Expect(failures, value == expected, "push " + value + " for " + expected);
                    }

                    await ExpectClosed(failures, "push", () => hub.ReadNotifyAsync(channel, ct)).ConfigureAwait(false);
                    return failures;
                }

                internal static async Task<IReadOnlyList<string>> RecordAsync(CancellationToken ct)
                {
                    var failures = new List<string>();
                    await using var session = await Connect(new Calls(), ct, countSent: true).ConfigureAwait(false);
                    var sent = session.Sent.When(2);
                    await using var handle = await new NotesHubClient(session.Client).OpenAsync(Id, ct).WaitAsync(Bound, ct).ConfigureAwait(false);
                    var first = handle.Snapshot;
                    await handle.ApplyAsync(new NotePatch { Text = "patched" }, ct).ConfigureAwait(false);
                    await sent.WaitAsync(Bound, ct).ConfigureAwait(false);
                    await session.CloseByServer(ct).ConfigureAwait(false);
                    var second = await handle.WaitSnapshotAsync(first, ct).WaitAsync(Bound, ct).ConfigureAwait(false);
                    Expect(failures, second.Text == "patched", "the record is " + second.Text);
                    await ExpectClosed(failures, "record", () => handle.WaitSnapshotAsync(second, ct)).ConfigureAwait(false);
                    return failures;
                }

                internal static async Task<IReadOnlyList<string>> ClientStreamHandlerAsync(CancellationToken ct)
                {
                    var failures = new List<string>();
                    var calls = new Calls();
                    await using var session = await Connect(calls, ct).ConfigureAwait(false);
                    var stream = await session.Client.OpenCallAsync(new Open(DemoCatalog.Op_Calls_Upload, []), ct).ConfigureAwait(false);
                    var payload = new ArrayBufferWriter<byte>();
                    Expect(failures, NoteCodec.MessagePack.Write(new Note { Id = Id, Text = "one" }, payload) == WireReason.None, "encode");
                    for (var i = 0; i < 2; i++)
                    {
                        await Write(stream, new SessionFrame(FrameType.Message, payload.WrittenMemory), ct).ConfigureAwait(false);
                    }

                    // The dispatcher reads the whole request before it calls the hub.
                    await session.Dispatched.WaitAsync(Bound, ct).ConfigureAwait(false);
                    await session.CloseByClient(ct).ConfigureAwait(false);
                    var (count, failed) = await calls.Uploaded.Task.WaitAsync(Bound, ct).ConfigureAwait(false);
                    Expect(failures, count == 2, "the handler got " + count + " items");
                    Expect(failures, failed, "the cut request stream completed");
                    return failures;
                }

                /// <summary>Two calls wait to be judged when the session ends: only the one with its END runs.</summary>
                internal static async Task<IReadOnlyList<string>> UnstartedUnaryAsync(CancellationToken ct)
                {
                    var failures = new List<string>();
                    var calls = new Calls();
                    var authorizer = new HeldAuthorizer();
                    await using var session = await Connect(calls, ct, authorizer).ConfigureAwait(false);
                    foreach (var (id, end) in new[] { (Id, true), (SecondId, false) })
                    {
                        var stream = await session.Client
                            .OpenCallAsync(new Open(DemoCatalog.Op_Calls_Get, [new OpenParameter("id", new SlotValue.UuidValue(id))]), ct)
                            .ConfigureAwait(false);
                        if (end)
                        {
                            await Write(stream, SessionFrame.End, ct).ConfigureAwait(false);
                        }
                    }

                    await authorizer.Two.Task.WaitAsync(Bound, ct).ConfigureAwait(false);
                    await session.CloseByClient(ct).ConfigureAwait(false);
                    authorizer.Release.TrySetResult();
                    var ran = await calls.Got.Task.WaitAsync(Bound, ct).ConfigureAwait(false);
                    Expect(failures, ran == Id, "the call without its END ran");
                    // The dispatcher of the call without its END returns only after it has failed to read its request.
                    await session.BothDispatched.WaitAsync(Bound, ct).ConfigureAwait(false);
                    Expect(failures, calls.Gets == 1, calls.Gets + " calls ran");
                    return failures;
                }

                /// <summary>A reset the peer sends is reported by its name, and is not answered with another.</summary>
                internal static async Task<IReadOnlyList<string>> UnaryResetByThePeerAsync(CancellationToken ct)
                {
                    var failures = new List<string>();
                    var calls = new Calls { ResetGet = true };
                    await using var session = await Connect(calls, ct).ConfigureAwait(false);
                    var pending = new CallsHubClient(session.Client).GetAsync(Id, ct);
                    await ExpectReset(failures, "unary", () => pending).ConfigureAwait(false);
                    var stream = await calls.ResetStream.Task.WaitAsync(Bound, ct).ConfigureAwait(false);
                    Expect(failures, stream.PeerReset is null, "the client answered with " + stream.PeerReset);
                    return failures;
                }

                internal static async Task<IReadOnlyList<string>> PushResetByThePeerAsync(CancellationToken ct)
                {
                    var failures = new List<string>();
                    await using var session = await Connect(new Calls(), ct, countSent: true).ConfigureAwait(false);
                    var hub = new CallsHubClient(session.Client);
                    var channel = await hub.OpenClientChannelAsync(ct).ConfigureAwait(false);
                    await DemoBindings.WhenClientReady_CallsAsync(session.Server, ct).AsTask().WaitAsync(Bound, ct).ConfigureAwait(false);
                    var sent = session.Sent.When(1);
                    await DemoBindings.Push_Calls_NotifyAsync(session.Server, "one", ct).ConfigureAwait(false);
                    await sent.WaitAsync(Bound, ct).ConfigureAwait(false);
                    var value = await hub.ReadNotifyAsync(channel, ct).WaitAsync(Bound, ct).ConfigureAwait(false);
                    Expect(failures, value == "one", "push " + value);
                    var stream = session.Sent.LastStream!;
                    await stream.ResetAsync(StreamResetCode.InternalError, ct).ConfigureAwait(false);
                    await ExpectReset(failures, "push", () => hub.ReadNotifyAsync(channel, ct)).ConfigureAwait(false);
                    Expect(failures, stream.PeerReset is null, "the client answered with " + stream.PeerReset);
                    return failures;
                }

                internal static async Task<IReadOnlyList<string>> ClientStreamRevokedAsync(CancellationToken ct)
                {
                    var failures = new List<string>();
                    var calls = new Calls { HoldFirstItem = true };
                    await using var session = await Connect(calls, ct).ConfigureAwait(false);
                    var stream = await session.Client.OpenCallAsync(new Open(DemoCatalog.Op_Calls_Upload, []), ct).ConfigureAwait(false);
                    var payload = new ArrayBufferWriter<byte>();
                    Expect(failures, NoteCodec.MessagePack.Write(new Note { Id = Id, Text = "one" }, payload) == WireReason.None, "encode");
                    for (var i = 0; i < 2; i++)
                    {
                        await Write(stream, new SessionFrame(FrameType.Message, payload.WrittenMemory), ct).ConfigureAwait(false);
                    }

                    await Write(stream, SessionFrame.End, ct).ConfigureAwait(false);
                    await calls.FirstItem.Task.WaitAsync(Bound, ct).ConfigureAwait(false);
                    await session.Server.RevokeAsync(ct).AsTask().WaitAsync(Bound, ct).ConfigureAwait(false);
                    calls.Continue.TrySetResult();
                    var (count, failed) = await calls.Uploaded.Task.WaitAsync(Bound, ct).ConfigureAwait(false);
                    Expect(failures, count == 1, "the handler got " + count + " items after the revocation");
                    Expect(failures, failed, "the withheld request stream completed");
                    return failures;
                }

                private static async Task ExpectReset(List<string> failures, string name, Func<Task> call)
                {
                    try
                    {
                        await call().WaitAsync(Bound).ConfigureAwait(false);
                        failures.Add(name + ": no failure");
                    }
                    catch (InvalidOperationException ex) when (ex.Message == StreamResetCodeExtensions.ToReason(StreamResetCode.InternalError))
                    {
                    }
                    catch (Exception ex)
                    {
                        failures.Add(name + ": " + ex.GetType().Name + " " + ex.Message);
                    }
                }

                private static void Expect(List<string> failures, bool condition, string message)
                {
                    if (!condition)
                    {
                        failures.Add(message);
                    }
                }

                private static async Task ExpectClosed(List<string> failures, string name, Func<Task> call)
                {
                    try
                    {
                        await call().WaitAsync(Bound).ConfigureAwait(false);
                        failures.Add(name + ": no failure");
                    }
                    catch (SessionClosedException ex) when (ex.CloseCode == SessionCloseCode.GoingAway)
                    {
                    }
                    catch (Exception ex)
                    {
                        failures.Add(name + ": " + ex.GetType().Name + " " + ex.Message);
                    }
                }

                private static async Task Write(IDuplexStream stream, SessionFrame frame, CancellationToken ct)
                {
                    var buffer = new ArrayBufferWriter<byte>();
                    FrameCodec.Write(buffer, frame);
                    await stream.WriteAsync(buffer.WrittenMemory, ct).ConfigureAwait(false);
                }

                private static async Task<Session> Connect(
                    Calls calls,
                    CancellationToken ct,
                    IOpenTransportAuthorizer? authorizer = null,
                    bool countSent = false
                )
                {
                    var pair = new MemoryDuplexPair(SessionTransportKind.WebTransport, SessionCodecKind.MessagePack);
                    var sent = new Counter();
                    var (catalog, handler, records) = DemoBindings.Bind(calls, new Notes());
                    var dispatched = new Dispatched(handler);
                    // The counting wrapper is not the library's own session: it is used only where the server ends the session.
                    var server = new SessionServer(
                        countSent ? new CountingSession(pair.Server, sent) : pair.Server,
                        new SessionOptions { Authorizer = authorizer ?? DefaultOpenTransportAuthorizer.Instance },
                        new Tokens(),
                        catalog,
                        dispatched,
                        records
                    );
                    var client = new SessionClient(
                        pair.Client,
                        new SessionClientOptions { CatalogVersion = DemoCatalog.Version, EnableAutoRefresh = false },
                        (_, _) => ValueTask.FromResult<string?>("reader")
                    );
                    server.Start();
                    await client.HandshakeAsync(ct).ConfigureAwait(false);
                    return new Session(pair, server, client, sent, dispatched);
                }

                private sealed class Session(MemoryDuplexPair pair, SessionServer server, SessionClient client, Counter sent, Dispatched dispatched) : IAsyncDisposable
                {
                    internal Task Dispatched => dispatched.One.Task;

                    internal Task BothDispatched => dispatched.Two.Task;

                    internal SessionServer Server => server;

                    internal SessionClient Client => client;

                    internal Counter Sent => sent;

                    internal ValueTask CloseByServer(CancellationToken ct) => pair.Server.CloseAsync(SessionCloseCode.GoingAway, ct);

                    internal ValueTask CloseByClient(CancellationToken ct) => pair.Client.CloseAsync(SessionCloseCode.Done, ct);

                    public async ValueTask DisposeAsync()
                    {
                        await client.DisposeAsync().ConfigureAwait(false);
                        await server.DisposeAsync().ConfigureAwait(false);
                    }
                }

                private sealed class Dispatched(IOperationHandler inner) : IOperationHandler
                {
                    private int _done;

                    internal TaskCompletionSource One { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

                    internal TaskCompletionSource Two { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

                    public async ValueTask HandleAsync(OperationCall operation, CancellationToken cancellationToken)
                    {
                        One.TrySetResult();
                        try
                        {
                            await inner.HandleAsync(operation, cancellationToken).ConfigureAwait(false);
                        }
                        finally
                        {
                            if (Interlocked.Increment(ref _done) == 2)
                            {
                                Two.TrySetResult();
                            }
                        }
                    }
                }

                /// <summary>Counts the MESSAGE and PUSH frames the server has written to its operation streams.</summary>
                private sealed class Counter
                {
                    private readonly object _gate = new();
                    private readonly List<(int Target, TaskCompletionSource Done)> _waiting = [];
                    private int _count;

                    internal Task When(int more)
                    {
                        var done = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                        lock (_gate)
                        {
                            _waiting.Add((_count + more, done));
                        }

                        return done.Task;
                    }

                    internal IDuplexStream? LastStream { get; private set; }

                    internal void Add(ReadOnlyMemory<byte> frame, IDuplexStream stream)
                    {
                        if (frame.Span[0] is not ((byte)FrameType.Message or (byte)FrameType.Push))
                        {
                            return;
                        }

                        lock (_gate)
                        {
                            LastStream = stream;
                            _count++;
                            foreach (var (target, done) in _waiting)
                            {
                                if (_count >= target)
                                {
                                    done.TrySetResult();
                                }
                            }
                        }
                    }
                }

                private sealed class CountingSession(IDuplexSession inner, Counter sent) : IDuplexSession
                {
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

                    public ValueTask<IDuplexStream> OpenStreamAsync(CancellationToken cancellationToken) => inner.OpenStreamAsync(cancellationToken);

                    public async IAsyncEnumerable<IDuplexStream> AcceptStreamsAsync([EnumeratorCancellation] CancellationToken cancellationToken)
                    {
                        await foreach (var stream in inner.AcceptStreamsAsync(cancellationToken).ConfigureAwait(false))
                        {
                            yield return new CountingStream(stream, sent);
                        }
                    }

                    public ValueTask SendDatagramAsync(ReadOnlyMemory<byte> payload, CancellationToken cancellationToken) => inner.SendDatagramAsync(payload, cancellationToken);

                    public void ObservePeerClose(SessionCloseCode code) => inner.ObservePeerClose(code);

                    public ValueTask CloseAsync(SessionCloseCode code, CancellationToken cancellationToken) => inner.CloseAsync(code, cancellationToken);
                }

                private sealed class CountingStream(IDuplexStream inner, Counter sent) : IDuplexStream
                {
                    public StreamResetCode? PeerReset => inner.PeerReset;

                    public async ValueTask WriteAsync(ReadOnlyMemory<byte> frame, CancellationToken cancellationToken)
                    {
                        await inner.WriteAsync(frame, cancellationToken).ConfigureAwait(false);
                        sent.Add(frame, inner);
                    }

                    public ValueTask<ReadOnlyMemory<byte>> ReadAsync(CancellationToken cancellationToken) => inner.ReadAsync(cancellationToken);

                    public ValueTask FinishAsync(CancellationToken cancellationToken) => inner.FinishAsync(cancellationToken);

                    public ValueTask ResetAsync(StreamResetCode code, CancellationToken cancellationToken) => inner.ResetAsync(code, cancellationToken);

                    public ValueTask StopSendingAsync(StreamResetCode code, CancellationToken cancellationToken) => inner.StopSendingAsync(code, cancellationToken);
                }

                private sealed class HeldAuthorizer : IOpenTransportAuthorizer
                {
                    private int _entered;

                    internal TaskCompletionSource Two { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

                    internal TaskCompletionSource Release { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

                    public async ValueTask<bool> AuthorizeAsync(SessionPrincipal? principal, OperationDescriptor operation, CancellationToken cancellationToken)
                    {
                        if (Interlocked.Increment(ref _entered) == 2)
                        {
                            Two.TrySetResult();
                        }

                        await Release.Task.ConfigureAwait(false);
                        return true;
                    }
                }

                private sealed class Tokens : ICredentialValidator
                {
                    public ValueTask<CredentialValidation> ValidateAsync(string token, DateTimeOffset now, CancellationToken cancellationToken) =>
                        ValueTask.FromResult(
                            CredentialValidation.Accept(new SessionPrincipal("subject", "https://issuer.example", ["reader"], now), now.AddSeconds(300))
                        );
                }

                private sealed class Calls : CallsHub
                {
                    private int _gets;

                    internal bool ResetGet { get; init; }

                    internal bool HoldFirstItem { get; init; }

                    internal TaskCompletionSource<IDuplexStream> ResetStream { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

                    internal TaskCompletionSource FirstItem { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

                    internal TaskCompletionSource Continue { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

                    internal int Gets => Volatile.Read(ref _gets);

                    internal TaskCompletionSource Entered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

                    internal TaskCompletionSource<Guid> Got { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

                    internal TaskCompletionSource<(int Count, bool Failed)> Uploaded { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

                    public override async Task<Note> GetAsync(Guid id, OperationCall call, CancellationToken cancellationToken)
                    {
                        Interlocked.Increment(ref _gets);
                        Entered.TrySetResult();
                        Got.TrySetResult(id);
                        if (ResetGet)
                        {
                            await call.Stream.ResetAsync(StreamResetCode.InternalError, cancellationToken).ConfigureAwait(false);
                            ResetStream.TrySetResult(call.Stream);
                        }

                        await Task.Delay(Timeout.Infinite, cancellationToken).ConfigureAwait(false);
                        return new Note { Id = id, Text = "unreached" };
                    }

                    public override async IAsyncEnumerable<Note> WatchAsync(Guid id, Empty request, OperationCall call, [EnumeratorCancellation] CancellationToken cancellationToken)
                    {
                        yield return new Note { Id = id, Text = "one" };
                        yield return new Note { Id = id, Text = "two" };
                        await Task.Delay(Timeout.Infinite, cancellationToken).ConfigureAwait(false);
                    }

                    public override async Task<Empty> UploadAsync(IAsyncEnumerable<Note> request, OperationCall call, CancellationToken cancellationToken)
                    {
                        var count = 0;
                        var failed = false;
                        try
                        {
                            await foreach (var note in request.ConfigureAwait(false))
                            {
                                count++;
                                if (HoldFirstItem && count == 1)
                                {
                                    FirstItem.TrySetResult();
                                    await Continue.Task.ConfigureAwait(false);
                                }
                            }
                        }
                        catch (OperationCanceledException)
                        {
                            failed = true;
                        }

                        Uploaded.TrySetResult((count, failed));
                        return new Empty();
                    }

                    public override Task<Empty> AtAsync(int index, DateOnly day, OperationCall call, CancellationToken cancellationToken) => throw new NotImplementedException();

                    public override IAsyncEnumerable<Note> ChatAsync(Guid id, IAsyncEnumerable<Note> request, OperationCall call, CancellationToken cancellationToken) => throw new NotImplementedException();

                    public override Task<Note> PutAsync(Note request, OperationCall call, CancellationToken cancellationToken) => throw new NotImplementedException();
                }

                private sealed class Notes : NotesRecordHub
                {
                    public override ValueTask<RecordOpenResult> OpenAsync(Guid? id, SessionPrincipal principal, SessionCodecKind codec, CancellationToken cancellationToken) =>
                        ValueTask.FromResult(RecordOpenResult.Opened(id ?? Id, Encode(new Note { Id = id ?? Id, Text = "start" })));

                    public override ValueTask<RecordApplyResult> ApplyAsync(Guid id, NotePatch patch, SessionPrincipal principal, SessionCodecKind codec, CancellationToken cancellationToken) =>
                        ValueTask.FromResult(RecordApplyResult.Snapshot(Encode(new Note { Id = id, Text = patch.Text })));

                    public override bool MayRead(Guid id, SessionPrincipal principal) => true;

                    private static byte[] Encode(Note note)
                    {
                        var buffer = new ArrayBufferWriter<byte>();
                        if (NoteCodec.MessagePack.Write(note, buffer) != WireReason.None)
                        {
                            throw new InvalidOperationException("The note did not encode.");
                        }

                        return buffer.WrittenSpan.ToArray();
                    }
                }
            }
        }
        """;
}
