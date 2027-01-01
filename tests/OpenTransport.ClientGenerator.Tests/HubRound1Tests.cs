// Copyright (c) 2026 Objective Holdings Inc.
// SPDX-License-Identifier: LicenseRef-Objective-Holdings-SAL-1.0
// Source-available, not open source. Use is subject to LICENSE.md in the repository root.
using System;
using System.Buffers;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using OpenTransport.ClientGenerator;
using OpenTransport.ClientGenerator.Catalog;
using OpenTransport.ClientGenerator.Emit;
using OpenTransport.Serialization;
using OpenTransport.Serialization.Tests;
using OpenTransport.Session;
using TUnit.Core;

namespace OpenTransport.ClientGenerator.Tests;

/// <summary>Round-1 blockers of the hub generator: findings, frame faults, problems, codec, handle, names, channel.</summary>
internal sealed class HubRound1Tests
{
    private static readonly byte[] Shapes = File.ReadAllBytes(
        Path.Combine(AppContext.BaseDirectory, "Golden", "shapes.catalog.json")
    );

    [Test]
    public void AListBodyIsOtg0012AndTheCliWritesNothing()
    {
        var catalog = ServiceCatalog(
            """
            {
              "name": "List",
              "pattern": "list",
              "shape": "unary",
              "method": "POST",
              "transports": ["rest", "websocket", "webtransport"],
              "parameters": [],
              "request": "list<Empty>",
              "response": "Empty",
              "problems": []
            }
            """
        );
        var read = CatalogReader.Read(catalog);
        Expect.That(read.Model is not null, string.Join("; ", read.Findings.Select(f => f.Code)));
        var findings = ServiceEmitter.Findings(read.Model!);
        Expect.That(
            findings.Any(f =>
                f.Code == ServiceEmitter.UNSUPPORTED_CODE
                && f.Message.Contains("list<Empty>", StringComparison.Ordinal)
            ),
            string.Join("; ", findings.Select(f => f.Code + " " + f.Message))
        );
        var folder = Workspace.TempFolder("otg0012-list");
        try
        {
            File.WriteAllBytes(Path.Combine(folder, "catalog.json"), catalog);
            File.WriteAllText(
                Path.Combine(folder, "opentransport.generator.json"),
                """{ "catalog": "catalog.json", "output": "out", "namespace": "Acme.Round1" }"""
            );
            using var output = new StringWriter();
            using var error = new StringWriter();
            var exit = GeneratorCli.Run(["generate"], output, error, folder);
            Expect.That(exit == GeneratorCli.REFUSED, error.ToString());
            Expect.That(
                error.ToString().Contains("OTG0012", StringComparison.Ordinal),
                error.ToString()
            );
            Expect.That(
                !Directory.Exists(Path.Combine(folder, "out"))
                    || Directory.GetFiles(Path.Combine(folder, "out"), "*.g.cs").Length == 0,
                "wrote files on a refused catalog"
            );
        }
        finally
        {
            Directory.Delete(folder, recursive: true);
        }
    }

    [Test]
    public void BooleanAndInt64PathParametersCompile()
    {
        var catalog = ServiceCatalog(
            """
            {
              "name": "Flag",
              "pattern": "flag/{on}/{n}",
              "shape": "unary",
              "method": "GET",
              "transports": ["rest", "websocket", "webtransport"],
              "parameters": [
                { "name": "on", "type": "boolean" },
                { "name": "n", "type": "int64" }
              ],
              "response": "Empty",
              "problems": []
            }
            """
        );
        var files = Workspace.GenerateServices(catalog, "Acme.Slots");
        var extra = """
            namespace Acme.Slots
            {
                internal sealed class CallsImpl : CallsHub
                {
                    public override global::System.Threading.Tasks.Task<Empty> FlagAsync(bool on, long n, global::OpenTransport.Session.OperationCall call, global::System.Threading.CancellationToken cancellationToken) => global::System.Threading.Tasks.Task.FromResult(new Empty());
                }
            }
            """;
        var problems = S2Compiler.Problems(files, extra);
        Expect.That(problems.Count == 0, string.Join("\n", problems.Take(20)));
        var catalogText = files.Single(f => f.Name == "DemoCatalog.g.cs").Text;
        Expect.That(
            catalogText.Contains("SlotKind.Boolean", StringComparison.Ordinal),
            catalogText
        );
        Expect.That(catalogText.Contains("SlotKind.Int64", StringComparison.Ordinal), catalogText);
    }

    [Test]
    public async Task AListedProblemIsWrittenAndAnUnhandledThrowIsInternalError()
    {
        var loaded = LoadShapes();
        var dispatcher = Dispatcher(loaded);
        var id = Guid.Parse("aaaaaaaa-bbbb-cccc-dddd-eeeeeeeeeeee"u8);
        loaded
            .GetType("Acme.Shapes.Round1Calls")!
            .GetProperty("Get")!
            .SetValue(
                null,
                new Func<Guid, OperationCall, CancellationToken, Task<object>>(
                    (_, _, _) =>
                        throw new ProblemException(
                            new Problem(null, [], 404, "not-found", "https://example/not-found")
                        )
                )
            );
        var (call, client) = await OpenUnaryAsync(id).ConfigureAwait(false);
        await dispatcher.HandleAsync(call, CancellationToken.None).ConfigureAwait(false);
        var problem = await ReadProblemAsync(client, call.Codec, call.Transport)
            .ConfigureAwait(false);
        Expect.That(problem.Status == 404, problem.Status.ToString(CultureInfo.InvariantCulture));
        Expect.That(problem.Title == "not-found", problem.Title);

        loaded
            .GetType("Acme.Shapes.Round1Calls")!
            .GetProperty("Get")!
            .SetValue(
                null,
                new Func<Guid, OperationCall, CancellationToken, Task<object>>(
                    (_, _, _) => throw new InvalidOperationException("secret")
                )
            );
        (call, client) = await OpenUnaryAsync(id).ConfigureAwait(false);
        await dispatcher.HandleAsync(call, CancellationToken.None).ConfigureAwait(false);
        problem = await ReadProblemAsync(client, call.Codec, call.Transport).ConfigureAwait(false);
        Expect.That(problem.Status == 500, problem.Status.ToString(CultureInfo.InvariantCulture));
        Expect.That(problem.Title == "internal-error", problem.Title);
        Expect.That(problem.Detail is null, problem.Detail ?? "not-null");
    }

    [Test]
    [Arguments("write-end", "End")]
    [Arguments("peer-reset", "")]
    [Arguments("stream-reset", "")]
    [Arguments("stream-end", "End")]
    [Arguments("incoming-fault", "")]
    public async Task AProblemThrownAfterTheCallEndedIsReportedAndWritesNothingMore(
        string ending,
        string frames
    )
    {
        var loaded = LoadShapes();
        var dispatcher = Dispatcher(loaded);
        var fault = new ProblemException(
            new Problem(null, [], 404, "not-found", "https://example/not-found")
        );
        var clientStream = new TaskCompletionSource<IDuplexStream>(
            TaskCreationOptions.RunContinuationsAsynchronously
        );
        var calls = loaded.GetType("Acme.Shapes.Round1Calls")!;
        calls
            .GetProperty("Get")!
            .SetValue(
                null,
                new Func<Guid, OperationCall, CancellationToken, Task<object>>(
                    async (_, operation, token) =>
                    {
                        if (ending == "write-end")
                        {
                            await operation.WriteEndAsync(token).ConfigureAwait(false);
                        }
                        else if (ending == "peer-reset")
                        {
                            var peer = await clientStream.Task.ConfigureAwait(false);
                            await peer.ResetAsync(StreamResetCode.Cancel, CancellationToken.None)
                                .ConfigureAwait(false);
                        }
                        else if (ending == "stream-reset")
                        {
                            await operation
                                .Stream.ResetAsync(StreamResetCode.InternalError, token)
                                .ConfigureAwait(false);
                        }
                        else
                        {
                            var end = new ArrayBufferWriter<byte>();
                            FrameCodec.Write(end, SessionFrame.End);
                            await operation
                                .Stream.WriteAsync(end.WrittenMemory, token)
                                .ConfigureAwait(false);
                        }

                        throw fault;
                    }
                )
            );
        calls.GetProperty("ChatFault")!.SetValue(null, fault);
        var mapperCalls = 0;
        var reported = new ConcurrentQueue<(Exception Ex, bool WriteFault)>();
        var written = new ConcurrentQueue<FrameType>();
        var catalog = new GetCatalog();
        var pair = new MemoryDuplexPair(SessionTransportKind.WebTransport, SessionCodecKind.Json);
        var server = new SessionServer(
            new RecordingSession(pair.Server, written),
            new SessionOptions
            {
                ExceptionMapper = new CountingMapper(() => Interlocked.Increment(ref mapperCalls)),
                OnExceptionMapped = (_, ex, outcome) =>
                    reported.Enqueue((ex, outcome.TransportWriteFault)),
            },
            new ReaderValidator(),
            catalog,
            dispatcher
        );
        await using (server.ConfigureAwait(false))
        {
            var client = new SessionClient(
                pair.Client,
                new SessionClientOptions
                {
                    CatalogVersion = catalog.Version,
                    EnableAutoRefresh = false,
                },
                static (_, _) => new ValueTask<string?>("reader")
            );
            await using (client.ConfigureAwait(false))
            {
                var bound = TimeSpan.FromSeconds(5);
                server.Start();
                await client
                    .HandshakeAsync(CancellationToken.None)
                    .AsTask()
                    .WaitAsync(bound)
                    .ConfigureAwait(false);
                var id = Guid.Parse("aaaaaaaa-bbbb-cccc-dddd-eeeeeeeeeeee"u8);
                var chat = ending == "incoming-fault";
                var stream = await client
                    .OpenCallAsync(
                        new Open(
                            chat ? GetCatalog.ChatKey : GetCatalog.Key,
                            [new OpenParameter("id", new SlotValue.UuidValue(id))]
                        ),
                        CancellationToken.None
                    )
                    .ConfigureAwait(false);
                // A PROBLEM from the client is no incoming frame of a duplex call: the dispatcher resets the stream.
                await WriteFrameAsync(
                        stream,
                        chat
                            ? new SessionFrame(FrameType.Problem, "{}"u8.ToArray())
                            : SessionFrame.End
                    )
                    .ConfigureAwait(false);
                clientStream.TrySetResult(stream);

                using var deadline = new CancellationTokenSource(bound);
                while (reported.IsEmpty || server.OpenOperations != 0)
                {
                    await Task.Yield();
                    deadline.Token.ThrowIfCancellationRequested();
                }

                var reports = reported.ToArray();
                Expect.That(
                    reports.Length == 1
                        && ReferenceEquals(reports[0].Ex, fault)
                        && !reports[0].WriteFault,
                    string.Join(",", reports.Select(r => r.Ex.GetType().Name))
                );
                Expect.That(
                    Volatile.Read(ref mapperCalls) == 0,
                    "a ProblemException is never mapped"
                );
                Expect.That(
                    string.Join(",", written) == frames,
                    $"frames written: {string.Join(",", written)}"
                );
            }
        }
    }

    [Test]
    public async Task ASecondUnaryMessageResetsFrameError()
    {
        var loaded = LoadShapes();
        var dispatcher = Dispatcher(loaded);
        loaded
            .GetType("Acme.Shapes.Round1Calls")!
            .GetProperty("Get")!
            .SetValue(
                null,
                new Func<Guid, OperationCall, CancellationToken, Task<object>>(
                    (_, _, _) => Task.FromResult<object>(new object())
                )
            );
        var id = Guid.Parse("aaaaaaaa-bbbb-cccc-dddd-eeeeeeeeeeee"u8);
        var (call, client) = await OpenCallAsync(id).ConfigureAwait(false);
        await WriteFrameAsync(
                client,
                new SessionFrame(FrameType.Message, ReadOnlyMemory<byte>.Empty)
            )
            .ConfigureAwait(false);
        await WriteFrameAsync(
                client,
                new SessionFrame(FrameType.Message, ReadOnlyMemory<byte>.Empty)
            )
            .ConfigureAwait(false);
        await WriteFrameAsync(client, SessionFrame.End).ConfigureAwait(false);
        await dispatcher.HandleAsync(call, CancellationToken.None).ConfigureAwait(false);
        Expect.That(
            client.PeerReset == StreamResetCode.FrameError,
            client.PeerReset?.ToReason() ?? "none"
        );
    }

    [Test]
    public async Task AUnaryFinishWithoutEndResetsFrameError()
    {
        var loaded = LoadShapes();
        var dispatcher = Dispatcher(loaded);
        loaded
            .GetType("Acme.Shapes.Round1Calls")!
            .GetProperty("Get")!
            .SetValue(
                null,
                new Func<Guid, OperationCall, CancellationToken, Task<object>>(
                    (_, _, _) => Task.FromResult<object>(new object())
                )
            );
        var id = Guid.Parse("aaaaaaaa-bbbb-cccc-dddd-eeeeeeeeeeee"u8);
        var (call, client) = await OpenCallAsync(id).ConfigureAwait(false);
        await client.FinishAsync(CancellationToken.None).ConfigureAwait(false);
        await dispatcher.HandleAsync(call, CancellationToken.None).ConfigureAwait(false);
        Expect.That(
            client.PeerReset == StreamResetCode.FrameError,
            client.PeerReset?.ToReason() ?? "none"
        );
    }

    [Test]
    public async Task AMalformedUnaryFrameResetsFrameError()
    {
        var loaded = LoadShapes();
        var dispatcher = Dispatcher(loaded);
        loaded
            .GetType("Acme.Shapes.Round1Calls")!
            .GetProperty("Get")!
            .SetValue(
                null,
                new Func<Guid, OperationCall, CancellationToken, Task<object>>(
                    (_, _, _) => Task.FromResult<object>(new object())
                )
            );
        var id = Guid.Parse("aaaaaaaa-bbbb-cccc-dddd-eeeeeeeeeeee"u8);
        var (call, client) = await OpenCallAsync(id).ConfigureAwait(false);
        await client
            .WriteAsync(new byte[] { 0xff, 0xff, 0xff, 0xff }, CancellationToken.None)
            .ConfigureAwait(false);
        await dispatcher.HandleAsync(call, CancellationToken.None).ConfigureAwait(false);
        Expect.That(
            client.PeerReset == StreamResetCode.FrameError,
            client.PeerReset?.ToReason() ?? "none"
        );
    }

    /// <summary>
    /// OT-SES-341: an <c>OPEN</c> parameter whose value is not of the kind its slot declares is refused as the value that
    /// was read: <c>PROBLEM</c> 400 <c>invalid-data</c> with the reason code as its detail (a null in a slot that is not
    /// nullable is <c>null-not-allowed</c>, any other kind is <c>wrong-type</c>), and the handler never runs. The server's
    /// own decoding of the OPEN refuses these first; the dispatcher's check is the second line, for a catalog that
    /// disagrees with the dispatcher.
    /// </summary>
    [Test]
    [Arguments("null", "null-not-allowed")]
    [Arguments("int32", "wrong-type")]
    public async Task OtSes341_AParameterOfTheWrongKindIsRefusedWithTheReasonCode(
        string kind,
        string reason
    )
    {
        var loaded = LoadShapes();
        var dispatcher = Dispatcher(loaded);
        var ran = false;
        loaded
            .GetType("Acme.Shapes.Round1Calls")!
            .GetProperty("Get")!
            .SetValue(
                null,
                new Func<Guid, OperationCall, CancellationToken, Task<object>>(
                    (_, _, _) =>
                    {
                        ran = true;
                        return Task.FromResult<object>(new object());
                    }
                )
            );
        SlotValue wrong = string.Equals(kind, "null", StringComparison.Ordinal)
            ? SlotValue.NullValue.Instance
            : new SlotValue.Int32Value(7);
        var (call, client) = await OpenShapeAsync(
                new OperationDescriptor(
                    "v1/calls/get/{id}",
                    CallShape.Unary,
                    [new ParameterSlot("id", SlotKind.Uuid)],
                    ["reader"],
                    "v1/calls",
                    problems: [401, 404]
                ),
                new OpenParameter("id", wrong)
            )
            .ConfigureAwait(false);
        await dispatcher.HandleAsync(call, CancellationToken.None).ConfigureAwait(false);
        var problem = await ReadProblemAsync(client, call.Codec, call.Transport)
            .ConfigureAwait(false);
        Expect.That(problem.Status == 400, problem.Status.ToString(CultureInfo.InvariantCulture));
        Expect.That(
            string.Equals(problem.Title, "invalid-data", StringComparison.Ordinal),
            problem.Title
        );
        Expect.That(
            string.Equals(problem.Detail, reason, StringComparison.Ordinal),
            problem.Detail ?? "null"
        );
        Expect.That(!ran, "the handler ran");
    }

    [Test]
    public async Task AClientStreamFinishWithoutEndResetsFrameError()
    {
        var loaded = LoadShapes();
        var dispatcher = Dispatcher(loaded);
        var descriptor = new OperationDescriptor(
            "v1/calls/upload",
            CallShape.ClientStream,
            [],
            ["reader"],
            "v1/calls",
            problems: [400]
        );
        var (call, client) = await OpenShapeAsync(descriptor).ConfigureAwait(false);
        await client.FinishAsync(CancellationToken.None).ConfigureAwait(false);
        await dispatcher.HandleAsync(call, CancellationToken.None).ConfigureAwait(false);
        Expect.That(
            client.PeerReset == StreamResetCode.FrameError,
            client.PeerReset?.ToReason() ?? "none"
        );
    }

    [Test]
    public async Task ADuplexFinishWithoutEndResetsFrameError()
    {
        var loaded = LoadShapes();
        var dispatcher = Dispatcher(loaded);
        var id = Guid.Parse("aaaaaaaa-bbbb-cccc-dddd-eeeeeeeeeeee"u8);
        var descriptor = new OperationDescriptor(
            "v1/calls/chat/{id}",
            CallShape.Duplex,
            [new ParameterSlot("id", SlotKind.Uuid)],
            ["reader"],
            "v1/calls",
            problems: [401]
        );
        var (call, client) = await OpenShapeAsync(
                descriptor,
                new OpenParameter("id", new SlotValue.UuidValue(id))
            )
            .ConfigureAwait(false);
        await client.FinishAsync(CancellationToken.None).ConfigureAwait(false);
        await dispatcher.HandleAsync(call, CancellationToken.None).ConfigureAwait(false);
        Expect.That(
            client.PeerReset == StreamResetCode.FrameError,
            client.PeerReset?.ToReason() ?? "none"
        );
    }

    [Test]
    public async Task ADuplexMalformedFrameResetsFrameError()
    {
        var loaded = LoadShapes();
        var dispatcher = Dispatcher(loaded);
        var id = Guid.Parse("aaaaaaaa-bbbb-cccc-dddd-eeeeeeeeeeee"u8);
        var descriptor = new OperationDescriptor(
            "v1/calls/chat/{id}",
            CallShape.Duplex,
            [new ParameterSlot("id", SlotKind.Uuid)],
            ["reader"],
            "v1/calls",
            problems: [401]
        );
        var (call, client) = await OpenShapeAsync(
                descriptor,
                new OpenParameter("id", new SlotValue.UuidValue(id))
            )
            .ConfigureAwait(false);
        await client
            .WriteAsync(new byte[] { 0xff, 0xff, 0xff, 0xff }, CancellationToken.None)
            .ConfigureAwait(false);
        await dispatcher.HandleAsync(call, CancellationToken.None).ConfigureAwait(false);
        Expect.That(
            client.PeerReset == StreamResetCode.FrameError,
            client.PeerReset?.ToReason() ?? "none"
        );
    }

    [Test]
    public void RecordHubEncodeSwitchesOnTheSessionCodec()
    {
        var files = Workspace.GenerateServices(Shapes, "Acme.Shapes");
        var hub = files.Single(f => f.Name == "NotesRecordHub.g.cs").Text;
        Expect.That(hub.Contains("SessionCodecKind codec", StringComparison.Ordinal), hub);
        Expect.That(hub.Contains("Codec.Json.Write", StringComparison.Ordinal), hub);
        Expect.That(hub.Contains("Codec.MessagePack.Write", StringComparison.Ordinal), hub);
        var client = files.Single(f => f.Name == "NotesHubClient.g.cs").Text;
        Expect.That(client.Contains("IAsyncDisposable", StringComparison.Ordinal), client);
        Expect.That(client.Contains("SemaphoreSlim", StringComparison.Ordinal), client);
        Expect.That(
            !client.Contains("public IDuplexStream Stream", StringComparison.Ordinal),
            client
        );
        Expect.That(client.Contains("StreamResetCode.Cancel", StringComparison.Ordinal), client);
    }

    [Test]
    public void RecordHubEncodeFailureThrowsWireEncodeException()
    {
        var files = Workspace.GenerateServices(Shapes, "Acme.Shapes");
        var (assembly, problems) = S2Compiler.Load(files, Extra);
        Expect.That(assembly is not null, string.Join("\n", problems.Take(20)));
        var noteType = assembly!.GetType("Acme.Shapes.Note")!;
        var note = Activator.CreateInstance(noteType)!;
        noteType.GetProperty("Text")!.SetValue(note, null);
        var encode = assembly
            .GetType("Acme.Shapes.NotesRecordHub")!
            .GetMethod("Encode", BindingFlags.NonPublic | BindingFlags.Static)!;
        foreach (var codec in new[] { SessionCodecKind.MessagePack, SessionCodecKind.Json })
        {
            Exception? thrown = null;
            try
            {
                _ = encode.Invoke(null, [note, codec]);
            }
            catch (TargetInvocationException ex)
            {
                thrown = ex.InnerException;
            }

            Expect.That(
                thrown is WireEncodeException { Reason: WireReason.NullNotAllowed },
                $"{codec}: {thrown?.GetType().Name}"
            );
        }
    }

    [Test]
    public async Task ConcurrentAppliesSerializeAndAnInterleavedSnapshotUpdatesTheHandle()
    {
        var files = Workspace.GenerateServices(Shapes, "Acme.Shapes");
        var (assembly, problems) = S2Compiler.Load(files, Extra);
        Expect.That(assembly is not null, string.Join("\n", problems.Take(20)));
        foreach (var codec in new[] { SessionCodecKind.MessagePack, SessionCodecKind.Json })
        {
            var pair = new MemoryDuplexPair(SessionTransportKind.WebTransport, codec);
            var accept = AcceptOneAsync(pair.Server);
            var clientStream = await pair
                .Client.OpenStreamAsync(CancellationToken.None)
                .ConfigureAwait(false);
            var serverStream = await accept.ConfigureAwait(false);
            var handleType = assembly!.GetType("Acme.Shapes.NotesHubClient+NotesRecordHandle")!;
            var noteType = assembly.GetType("Acme.Shapes.Note")!;
            var first = Activator.CreateInstance(noteType)!;
            noteType.GetProperty("Id")!.SetValue(first, Guid.NewGuid());
            noteType.GetProperty("Text")!.SetValue(first, "one");
            var client = new SessionClient(
                pair.Client,
                new SessionClientOptions { CatalogVersion = "1.0", EnableAutoRefresh = false },
                static (_, _) => ValueTask.FromResult<string?>("reader")
            );
            await using var disposal = client.ConfigureAwait(false);
            var handle = Activator.CreateInstance(
                handleType,
                BindingFlags.Instance | BindingFlags.NonPublic,
                binder: null,
                args: [clientStream, client, first],
                culture: null
            )!;
            var other = Activator.CreateInstance(noteType)!;
            noteType.GetProperty("Id")!.SetValue(other, Guid.NewGuid());
            noteType.GetProperty("Text")!.SetValue(other, "other");
            var previous = handleType.GetProperty("Snapshot")!.GetValue(handle)!;
            var wait = (Task)
                handleType
                    .GetMethod("WaitSnapshotAsync")!
                    .Invoke(handle, [previous, CancellationToken.None])!;
            await WriteEncodedAsync(serverStream, EncodeNote(assembly, codec, other))
                .ConfigureAwait(false);
            await wait.ConfigureAwait(false);
            Expect.That(
                (string)
                    handleType
                        .GetProperty("Snapshot")!
                        .GetValue(handle)!
                        .GetType()
                        .GetProperty("Text")!
                        .GetValue(handleType.GetProperty("Snapshot")!.GetValue(handle)!)!
                    == "other",
                "interleaved snapshot"
            );
            var patchType = assembly.GetType("Acme.Shapes.NotePatch")!;
            var apply = handleType.GetMethod("ApplyAsync")!;
            var patchA = Activator.CreateInstance(patchType)!;
            patchType.GetProperty("Text")!.SetValue(patchA, "a");
            var patchB = Activator.CreateInstance(patchType)!;
            patchType.GetProperty("Text")!.SetValue(patchB, "b");
            var firstApply = (Task)apply.Invoke(handle, [patchA, CancellationToken.None])!;
            var secondApply = (Task)apply.Invoke(handle, [patchB, CancellationToken.None])!;
            await firstApply.ConfigureAwait(false);
            await secondApply.ConfigureAwait(false);
            await ((IAsyncDisposable)handle).DisposeAsync().ConfigureAwait(false);
        }
    }

    // The parameters every generated method adds itself (request, cancellationToken, call, session) are refused by the catalog
    // rules (reserved-parameter-name, OT-CAT-095), before the generator; the others are names the generated code uses.
    [Test]
    [Arguments("bytes")]
    [Arguments("message")]
    [Arguments("end")]
    [Arguments("outgoing")]
    [Arguments("outgoingItem")]
    public void AReservedParameterIsOtg0013BeforeAnyFile(string name)
    {
        var catalog = ServiceCatalog(
            $$"""
            {
              "name": "Echo",
              "pattern": "echo/{{{name}}}",
              "shape": "unary",
              "method": "GET",
              "transports": ["rest", "websocket", "webtransport"],
              "parameters": [{ "name": "{{name}}", "type": "string" }],
              "response": "Empty",
              "problems": []
            }
            """
        );
        var read = CatalogReader.Read(catalog);
        Expect.That(read.Model is not null, string.Join("; ", read.Findings.Select(f => f.Code)));
        var findings = ServiceEmitter.Findings(read.Model!);
        Expect.That(
            findings.Any(f =>
                f.Code == ServiceEmitter.IDENTIFIER_CODE
                && f.Message.Contains("'" + name + "'", StringComparison.Ordinal)
            ),
            name + ": " + string.Join("; ", findings.Select(f => f.Code + " " + f.Message))
        );
        var folder = Workspace.TempFolder("otg0013-" + name);
        try
        {
            File.WriteAllBytes(Path.Combine(folder, "catalog.json"), catalog);
            File.WriteAllText(
                Path.Combine(folder, "opentransport.generator.json"),
                """{ "catalog": "catalog.json", "output": "out", "namespace": "Acme.Round1" }"""
            );
            using var output = new StringWriter();
            using var error = new StringWriter();
            var exit = GeneratorCli.Run(["generate"], output, error, folder);
            Expect.That(exit == GeneratorCli.REFUSED, name + ": " + error.ToString());
            Expect.That(
                error.ToString().Contains("OTG0013", StringComparison.Ordinal),
                name + ": " + error.ToString()
            );
            Expect.That(
                !Directory.Exists(Path.Combine(folder, "out"))
                    || Directory.GetFiles(Path.Combine(folder, "out"), "*.g.cs").Length == 0,
                "wrote files on a reserved parameter " + name
            );
        }
        finally
        {
            Directory.Delete(folder, recursive: true);
        }
    }

    [Test]
    public void ATypeNamedCallsHubCollidesWithTheGeneratedHub()
    {
        var text = """
            {
              "format": "1.0",
              "info": { "title": "Clash", "version": "1.0" },
              "types": [
                { "name": "Empty", "entry": "object", "members": [] },
                { "name": "CallsHub", "entry": "object", "members": [] }
              ],
              "services": [
                {
                  "id": "demo",
                  "pattern": "v1",
                  "mount": "demo",
                  "hubs": [
                    {
                      "id": "calls",
                      "pattern": "calls",
                      "operations": [
                        {
                          "name": "Ping",
                          "pattern": "ping",
                          "shape": "unary",
                          "method": "GET",
                          "transports": ["rest", "websocket", "webtransport"],
                          "parameters": [],
                          "response": "Empty",
                          "problems": []
                        }
                      ]
                    }
                  ],
                  "operations": []
                }
              ]
            }
            """;
        var read = CatalogReader.Read(Encoding.UTF8.GetBytes(text));
        Expect.That(read.Model is null, "the catalog must be refused");
        Expect.That(
            read.Findings.Any(f => f.Code == "generated-name-collision"),
            string.Join("; ", read.Findings.Select(f => f.Code + " " + f.Message))
        );
    }

    [Test]
    public void AHubWithoutPushHasNoClientChannel()
    {
        var files = Workspace.GenerateServices(Shapes, "Acme.Shapes");
        var catalog = files.Single(f => f.Name == "DemoCatalog.g.cs").Text;
        Expect.That(catalog.Contains("CallShape.ClientChannel", StringComparison.Ordinal), catalog);
        Expect.That(catalog.Contains("HubClient_Calls", StringComparison.Ordinal), catalog);
        Expect.That(!catalog.Contains("HubClient_Notes", StringComparison.Ordinal), catalog);
        Expect.That(!catalog.Contains("v1/notes/client", StringComparison.Ordinal), catalog);
    }

    private static byte[] ServiceCatalog(string operation) =>
        Encoding.UTF8.GetBytes(
            $$"""
            {
              "format": "1.0",
              "info": { "title": "Slots", "version": "1.0" },
              "types": [{ "name": "Empty", "entry": "object", "members": [] }],
              "services": [
                {
                  "id": "demo",
                  "pattern": "v1",
                  "mount": "demo",
                  "hubs": [
                    {
                      "id": "calls",
                      "pattern": "calls",
                      "operations": [{{operation}}]
                    }
                  ],
                  "operations": []
                }
              ]
            }
            """
        );

    private sealed class GetCatalog : IOperationCatalog
    {
        internal const string Key = "v1/calls/get/{id}";
        internal const string ChatKey = "v1/calls/chat/{id}";

        public string Version => "1.0";

        public bool TryGet(string key, out OperationDescriptor? operation)
        {
            operation = string.Equals(key, Key, StringComparison.Ordinal)
                ? new OperationDescriptor(
                    Key,
                    CallShape.Unary,
                    [new ParameterSlot("id", SlotKind.Uuid)],
                    ["reader"],
                    "v1/calls",
                    problems: [401, 404]
                )
                : null;
            if (string.Equals(key, ChatKey, StringComparison.Ordinal))
            {
                operation = new OperationDescriptor(
                    ChatKey,
                    CallShape.Duplex,
                    [new ParameterSlot("id", SlotKind.Uuid)],
                    ["reader"],
                    "v1/calls",
                    problems: [401, 404]
                );
            }

            return operation is not null;
        }
    }

    private sealed class ReaderValidator : ICredentialValidator
    {
        public ValueTask<CredentialValidation> ValidateAsync(
            string token,
            DateTimeOffset now,
            CancellationToken cancellationToken
        ) =>
            new(
                CredentialValidation.Accept(
                    new SessionPrincipal("sub", "https://issuer.example", ["reader"], now),
                    now.AddMinutes(5)
                )
            );
    }

    private sealed class CountingMapper(Action called) : IOpenTransportExceptionMapper
    {
        public ValueTask<Problem?> MapAsync(
            Exception exception,
            CallContext context,
            CancellationToken cancellationToken
        )
        {
            called();
            return new ValueTask<Problem?>((Problem?)null);
        }
    }

    private sealed class RecordingStream(IDuplexStream inner, ConcurrentQueue<FrameType> written)
        : IDuplexStream,
            IResetObservable
    {
        public StreamResetCode? PeerReset => inner.PeerReset;

        [SuppressMessage(
            "Design",
            "CA1003:Use generic EventHandler",
            Justification = "IResetObservable takes the reset code, not EventArgs."
        )]
        public event Action<StreamResetCode>? ResetObserved
        {
            add => ((IResetObservable)inner).ResetObserved += value;
            remove => ((IResetObservable)inner).ResetObserved -= value;
        }

        public ValueTask WriteAsync(ReadOnlyMemory<byte> frame, CancellationToken cancellationToken)
        {
            written.Enqueue((FrameType)frame.Span[0]);
            return inner.WriteAsync(frame, cancellationToken);
        }

        public ValueTask<ReadOnlyMemory<byte>> ReadAsync(CancellationToken cancellationToken) =>
            inner.ReadAsync(cancellationToken);

        public ValueTask FinishAsync(CancellationToken cancellationToken) =>
            inner.FinishAsync(cancellationToken);

        public ValueTask ResetAsync(StreamResetCode code, CancellationToken cancellationToken) =>
            inner.ResetAsync(code, cancellationToken);

        public ValueTask StopSendingAsync(
            StreamResetCode code,
            CancellationToken cancellationToken
        ) => inner.StopSendingAsync(code, cancellationToken);
    }

    private sealed class RecordingSession(IDuplexSession inner, ConcurrentQueue<FrameType> written)
        : IDuplexSession
    {
        public SessionTransportKind Transport => inner.Transport;

        public SessionCodecKind Codec => inner.Codec;

        public IDuplexStream Control => inner.Control;

        public ValueTask<IDuplexStream> OpenStreamAsync(CancellationToken cancellationToken) =>
            inner.OpenStreamAsync(cancellationToken);

        public async IAsyncEnumerable<IDuplexStream> AcceptStreamsAsync(
            [EnumeratorCancellation] CancellationToken cancellationToken
        )
        {
            await foreach (
                var stream in inner.AcceptStreamsAsync(cancellationToken).ConfigureAwait(false)
            )
            {
                yield return new RecordingStream(stream, written);
            }
        }

        public ValueTask SendDatagramAsync(
            ReadOnlyMemory<byte> payload,
            CancellationToken cancellationToken
        ) => inner.SendDatagramAsync(payload, cancellationToken);

        public event Action<ReadOnlyMemory<byte>>? DatagramReceived
        {
            add => inner.DatagramReceived += value;
            remove => inner.DatagramReceived -= value;
        }

        public void ObservePeerClose(SessionCloseCode code) => inner.ObservePeerClose(code);

        public ValueTask CloseAsync(SessionCloseCode code, CancellationToken cancellationToken) =>
            inner.CloseAsync(code, cancellationToken);

        public SessionCloseCode? CloseCode => inner.CloseCode;

        public Task WhenClosed => inner.WhenClosed;
    }

    private const string Extra = """
        namespace Acme.Shapes
        {
            internal sealed class Round1Calls : CallsHub
            {
                public static global::System.Func<global::System.Guid, global::OpenTransport.Session.OperationCall, global::System.Threading.CancellationToken, global::System.Threading.Tasks.Task<object>>? Get { get; set; }

                public static global::System.Exception? ChatFault { get; set; }

                public override async global::System.Threading.Tasks.Task<Note> GetAsync(global::System.Guid id, global::OpenTransport.Session.OperationCall call, global::System.Threading.CancellationToken cancellationToken)
                {
                    if (Get is null)
                    {
                        throw new global::System.NotImplementedException();
                    }

                    return (Note)await Get(id, call, cancellationToken).ConfigureAwait(false);
                }

                public override global::System.Threading.Tasks.Task<Note> PutAsync(Note request, global::OpenTransport.Session.OperationCall call, global::System.Threading.CancellationToken cancellationToken) => throw new global::System.NotImplementedException();
                public override global::System.Collections.Generic.IAsyncEnumerable<Note> WatchAsync(global::System.Guid id, Empty request, global::OpenTransport.Session.OperationCall call, global::System.Threading.CancellationToken cancellationToken) => throw new global::System.NotImplementedException();
                public override async global::System.Threading.Tasks.Task<Empty> UploadAsync(global::System.Collections.Generic.IAsyncEnumerable<Note> request, global::OpenTransport.Session.OperationCall call, global::System.Threading.CancellationToken cancellationToken)
                {
                    await foreach (var _ in request)
                    {
                    }

                    return new Empty();
                }
                public override async global::System.Collections.Generic.IAsyncEnumerable<Note> ChatAsync(global::System.Guid id, global::System.Collections.Generic.IAsyncEnumerable<Note> request, global::OpenTransport.Session.OperationCall call, [global::System.Runtime.CompilerServices.EnumeratorCancellation] global::System.Threading.CancellationToken cancellationToken)
                {
                    await foreach (var _ in request)
                    {
                    }

                    if (ChatFault is not null)
                    {
                        throw ChatFault;
                    }

                    yield break;
                }
                public override global::System.Threading.Tasks.Task<Empty> AtAsync(int index, global::System.DateOnly day, global::OpenTransport.Session.OperationCall call, global::System.Threading.CancellationToken cancellationToken) => throw new global::System.NotImplementedException();
            }
        }
        """;

    private static Assembly LoadShapes()
    {
        var files = Workspace.GenerateServices(Shapes, "Acme.Shapes");
        var (assembly, problems) = S2Compiler.Load(files, Extra);
        Expect.That(assembly is not null, string.Join("\n", problems.Take(20)));
        return assembly!;
    }

    private static IOperationHandler Dispatcher(Assembly assembly)
    {
        var stub = Activator.CreateInstance(assembly.GetType("Acme.Shapes.Round1Calls")!)!;
        return (IOperationHandler)
            Activator.CreateInstance(assembly.GetType("Acme.Shapes.DemoDispatcher")!, stub)!;
    }

    private static async Task<(OperationCall Call, IDuplexStream Client)> OpenUnaryAsync(Guid id)
    {
        var (call, client) = await OpenCallAsync(id).ConfigureAwait(false);
        await WriteFrameAsync(client, SessionFrame.End).ConfigureAwait(false);
        return (call, client);
    }

    private static Task<(OperationCall Call, IDuplexStream Client)> OpenCallAsync(Guid id) =>
        OpenShapeAsync(
            new OperationDescriptor(
                "v1/calls/get/{id}",
                CallShape.Unary,
                [new ParameterSlot("id", SlotKind.Uuid)],
                ["reader"],
                "v1/calls",
                problems: [401, 404]
            ),
            new OpenParameter("id", new SlotValue.UuidValue(id))
        );

    private static async Task<(OperationCall Call, IDuplexStream Client)> OpenShapeAsync(
        OperationDescriptor descriptor,
        params OpenParameter[] parameters
    )
    {
        var pair = new MemoryDuplexPair();
        var accept = AcceptOneAsync(pair.Server);
        var client = await pair
            .Client.OpenStreamAsync(CancellationToken.None)
            .ConfigureAwait(false);
        var server = await accept.ConfigureAwait(false);
        var open = new Open(descriptor.Key, parameters);
        var principal = new SessionPrincipal("sub", "iss", ["reader"], null);
        var call = new OperationCall(
            descriptor,
            open,
            principal,
            server,
            pair.Server.Codec,
            pair.Server.Transport,
            _ => true,
            _ => { }
        );
        return (call, client);
    }

    private static async Task<IDuplexStream> AcceptOneAsync(IDuplexSession server)
    {
        await foreach (
            var stream in server.AcceptStreamsAsync(CancellationToken.None).ConfigureAwait(false)
        )
        {
            return stream;
        }

        throw new InvalidOperationException("no stream");
    }

    private static async Task WriteFrameAsync(IDuplexStream stream, SessionFrame frame)
    {
        var buffer = new ArrayBufferWriter<byte>();
        FrameCodec.Write(buffer, frame);
        await stream.WriteAsync(buffer.WrittenMemory, CancellationToken.None).ConfigureAwait(false);
    }

    private static async Task WriteEncodedAsync(IDuplexStream stream, ReadOnlyMemory<byte> payload)
    {
        await WriteFrameAsync(stream, new SessionFrame(FrameType.Message, payload))
            .ConfigureAwait(false);
    }

    private static async Task<Problem> ReadProblemAsync(
        IDuplexStream stream,
        SessionCodecKind codec,
        SessionTransportKind transport
    )
    {
        var raw = await stream.ReadAsync(CancellationToken.None).ConfigureAwait(false);
        var reason = FrameCodec.TryRead(
            raw.Span,
            transport,
            SessionLimits.MessagePayload,
            out var frame,
            out var consumed
        );
        Expect.That(
            reason == FrameReason.None && frame is not null && consumed == raw.Length,
            reason.ToString()
        );
        Expect.That(frame!.Type == FrameType.Problem, frame.Type.ToString());
        var read = ProtocolCodec.ReadProblem(codec, frame.Payload.Span, out var problem);
        Expect.That(read == WireReason.None && problem is not null, read.ToString());
        return problem!;
    }

    private static ReadOnlyMemory<byte> EncodeNote(
        Assembly assembly,
        SessionCodecKind codec,
        object note
    )
    {
        var nested = assembly.GetType("OpenTransport.Serialization.Generated.NoteCodec");
        Expect.That(nested is not null, "NoteCodec missing");
        var writer = nested!.GetNestedType(
            codec == SessionCodecKind.Json ? "Json" : "MessagePack",
            BindingFlags.Public | BindingFlags.NonPublic
        );
        Expect.That(writer is not null, "codec nested type missing");
        var write = writer!.GetMethod(
            "Write",
            BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static,
            [note.GetType(), typeof(IBufferWriter<byte>)]
        );
        Expect.That(write is not null, "Write missing");
        var buffer = new ArrayBufferWriter<byte>();
        write!.Invoke(null, [note, buffer]);
        return buffer.WrittenMemory.ToArray();
    }
}
