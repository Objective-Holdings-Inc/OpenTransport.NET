// Copyright (c) 2026 Objective Holdings Inc.
// SPDX-License-Identifier: LicenseRef-Objective-Holdings-SAL-1.0
// Source-available, not open source. Use is subject to LICENSE.md in the repository root.
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using OpenTransport.Serialization.Tests;
using TUnit.Core;

namespace OpenTransport.ClientGenerator.Tests;

/// <summary>
/// Executes the shared <c>conformance/scenarios/operations.json</c> file-transfer scenarios (all 33,
/// once per listed session transport), the three WebSocket file close scenarios of
/// <c>websocket.json</c>, and <c>conformance/scenarios/limits.json::file-upload-message-over-the-operation-limit</c>
/// against the generated <c>DeskDispatcher</c> and <c>FilesHubClient</c> from
/// <c>session.catalog.json</c>.
/// </summary>
internal sealed class FileTransferScenarioTests
{
    private const string NAMESPACE = "Acme.Files";

    private static readonly byte[] Catalog = Encoding.UTF8.GetBytes(
        """
        {
          "format": "1.1",
          "info": { "title": "File scenarios", "version": "1.0" },
          "types": [
            {
              "namespace": "Contracts.Desk",
              "name": "Link",
              "entry": "object",
              "members": [
                { "name": "label", "type": "string", "position": 0 },
                { "name": "mirror", "type": "nullable<uri>", "position": 1 },
                { "name": "target", "type": "uri", "position": 2 }
              ]
            },
            {
              "namespace": "Contracts.Desk",
              "name": "Tick",
              "entry": "object",
              "members": [{ "name": "count", "type": "int64", "position": 0 }]
            }
          ],
          "services": [
            {
              "id": "desk",
              "pattern": "v1",
              "mount": "desk/.well-known/desk",
              "security": { "roles": ["member"] },
              "operations": [],
              "hubs": [
                {
                  "id": "files",
                  "pattern": "files",
                  "operations": [
                    {
                      "name": "Attach",
                      "pattern": "attach",
                      "shape": "file-upload",
                      "method": "POST",
                      "transports": ["rest", "websocket", "webtransport"],
                      "parameters": [],
                      "request": "Contracts.Desk.Link",
                      "response": "Contracts.Desk.Tick",
                      "problems": [400, 413],
                      "file": {
                        "mediaTypes": ["text/plain"],
                        "maxFileBytes": 8,
                        "maxTotalBytes": 12,
                        "maxFiles": 2
                      }
                    },
                    {
                      "name": "Export",
                      "pattern": "export",
                      "shape": "file-download",
                      "method": "POST",
                      "transports": ["rest", "websocket", "webtransport"],
                      "parameters": [],
                      "request": "Contracts.Desk.Tick",
                      "problems": [],
                      "file": {
                        "mediaTypes": ["application/pdf", "text/csv"],
                        "maxBytes": 1048576
                      }
                    },
                    {
                      "name": "Get",
                      "pattern": "get/{id}",
                      "shape": "file-download",
                      "method": "GET",
                      "transports": ["rest", "websocket", "webtransport"],
                      "parameters": [{ "name": "id", "type": "uuid" }],
                      "problems": [404],
                      "file": {
                        "mediaTypes": ["application/pdf", "image/png"],
                        "maxBytes": 1024
                      }
                    },
                    {
                      "name": "Import",
                      "pattern": "import",
                      "shape": "file-upload",
                      "method": "POST",
                      "transports": ["rest", "websocket", "webtransport"],
                      "parameters": [],
                      "response": "Contracts.Desk.Tick",
                      "problems": [400, 413],
                      "file": {
                        "mediaTypes": ["application/pdf", "text/plain"],
                        "maxFileBytes": 8,
                        "maxTotalBytes": 12,
                        "maxFiles": 2
                      }
                    },
                    {
                      "name": "Sealed",
                      "pattern": "sealed",
                      "shape": "file-download",
                      "method": "GET",
                      "transports": ["rest", "websocket", "webtransport"],
                      "parameters": [],
                      "problems": [],
                      "security": { "roles": [] },
                      "file": {
                        "mediaTypes": ["application/pdf"],
                        "maxBytes": 1024
                      }
                    },
                    {
                      "name": "Shared",
                      "pattern": "shared/{token}",
                      "shape": "file-download",
                      "method": "GET",
                      "transports": ["rest", "websocket", "webtransport"],
                      "parameters": [{ "name": "token", "type": "string" }],
                      "problems": [404],
                      "security": { "roles": null },
                      "file": {
                        "mediaTypes": ["application/pdf"],
                        "maxBytes": 1024
                      }
                    },
                    {
                      "name": "Upload",
                      "pattern": "upload/{id}",
                      "shape": "file-upload",
                      "method": "POST",
                      "transports": ["rest", "websocket", "webtransport"],
                      "parameters": [{ "name": "id", "type": "uuid" }],
                      "request": "Contracts.Desk.Tick",
                      "response": "Contracts.Desk.Tick",
                      "problems": [400, 413],
                      "file": {
                        "mediaTypes": ["application/pdf", "text/plain"],
                        "maxFileBytes": 8,
                        "maxTotalBytes": 12,
                        "minFiles": 2,
                        "maxFiles": 2
                      }
                    }
                  ]
                }
              ]
            }
          ]
        }
        """
    );

    private const string RUNNER = """
        #nullable enable
        using System;
        using System.Buffers;
        using System.Collections.Generic;
        using System.IO;
        using System.Linq;
        using System.Text;
        using System.Text.Json;
        using System.Threading;
        using System.Threading.Tasks;
        using OpenTransport.Serialization;
        using OpenTransport.Session;

        namespace Acme.Files
        {
            internal static class FileScenarioRunner
            {
                internal static async Task<IReadOnlyList<string>> RunOperationsScenarioAsync(
                    string scenarioJson,
                    CancellationToken cancellationToken
                )
                {
                    var failures = new List<string>();
                    using var doc = JsonDocument.Parse(scenarioJson);
                    var root = doc.RootElement;
                    var id = root.GetProperty("id").GetString()!;
                    var subject = root.TryGetProperty("subject", out var subjProp)
                        ? subjProp.GetString()!
                        : "both";
                    var start = root.TryGetProperty("start", out var startProp)
                        ? startProp.GetString()!
                        : "ready";
                    var steps = root.GetProperty("steps").EnumerateArray().ToList();
                    var transports = root.TryGetProperty("transports", out var transportsProp)
                        ? transportsProp
                            .EnumerateArray()
                            .Select(t => t.GetString()!)
                            .Where(t => t is "webtransport" or "websocket")
                            .ToList()
                        : ["webtransport"];
                    if (transports.Count == 0)
                    {
                        transports.Add("webtransport");
                    }

                    foreach (var transportName in transports)
                    {
                        var transport =
                            transportName == "websocket"
                                ? SessionTransportKind.WebSocket
                                : SessionTransportKind.WebTransport;
                        var filtered = steps.Where(s => StepApplies(s, transportName)).ToList();
                        var label = id + "[" + transportName + "]";
                        if (subject == "both")
                        {
                            await RunBothAsync(label, filtered, transport, failures, cancellationToken)
                                .ConfigureAwait(false);
                        }
                        else if (subject == "server")
                        {
                            var anonymous = id == "file-download-anonymous-session";
                            await RunServerAsync(
                                    label,
                                    filtered,
                                    anonymous,
                                    start,
                                    transport,
                                    failures,
                                    cancellationToken
                                )
                                .ConfigureAwait(false);
                        }
                        else if (subject == "client")
                        {
                            await RunClientAsync(
                                    label,
                                    filtered,
                                    transport,
                                    failures,
                                    cancellationToken
                                )
                                .ConfigureAwait(false);
                        }
                        else
                        {
                            failures.Add(label + ": unknown subject " + subject);
                        }
                    }

                    return failures;
                }

                internal static async Task<IReadOnlyList<string>> RunLoweredUploadLimitAsync(
                    CancellationToken cancellationToken
                )
                {
                    var failures = new List<string>();
                    var hub = new ScenarioFilesHub();
                    var probe = new StreamProbe();
                    await using var conn = await ConnectAsync(
                            SessionTransportKind.WebTransport,
                            SessionCodecKind.MessagePack,
                            token: "member",
                            hub,
                            allowAnonymous: false,
                            probe,
                            cancellationToken,
                            fileMessageLimitBytes: 98_304
                        )
                        .ConfigureAwait(false);
                    var stream = await conn.Client
                        .OpenCallAsync(new Open("v1/files/import", []), cancellationToken)
                        .ConfigureAwait(false);

                    // A MESSAGE of 98,305 bytes: one byte over the server's file message limit (OT-SES-328), and far under the
                    // 4 MiB the constant allows, so only the configured limit refuses it.
                    var frame = EncodeFrame(new SessionFrame(FrameType.Message, new byte[98_305]));
                    await stream.WriteAsync(frame, cancellationToken).ConfigureAwait(false);
                    var raw = await stream.ReadAsync(cancellationToken).AsTask()
                        .WaitAsync(TimeSpan.FromSeconds(5), cancellationToken)
                        .ConfigureAwait(false);
                    var reason = FrameCodec.TryRead(
                        raw.Span,
                        SessionTransportKind.WebTransport,
                        SessionLimits.FileMessageLimitBytes,
                        out var answer,
                        out _
                    );
                    if (reason != FrameReason.None || answer is not { Type: FrameType.Problem })
                    {
                        failures.Add("expected PROBLEM frame, got " + (answer?.Type.ToString() ?? reason.ToString()));
                        return failures;
                    }

                    var read = ProtocolCodec.ReadProblem(
                        SessionCodecKind.MessagePack,
                        answer.Payload.Span,
                        out var problem
                    );
                    if (read != WireReason.None || problem is not { Status: 413, Title: "payload-too-large" })
                    {
                        failures.Add("expected 413 payload-too-large, got " + (problem?.Status.ToString() ?? read.ToString()));
                    }

                    var stopped = await probe.LastStopSending.Task
                        .WaitAsync(TimeSpan.FromSeconds(5), cancellationToken)
                        .ConfigureAwait(false);
                    if (stopped != StreamResetCode.TooLarge)
                    {
                        failures.Add("expected stopSending too-large, got " + stopped);
                    }

                    return failures;
                }

                private static bool StepApplies(JsonElement step, string transport)
                {
                    if (!step.TryGetProperty("transports", out var listed))
                    {
                        return true;
                    }

                    foreach (var t in listed.EnumerateArray())
                    {
                        if (t.GetString() == transport)
                        {
                            return true;
                        }
                    }

                    return false;
                }

                private static byte[] CompactJson(JsonElement value)
                {
                    using var ms = new MemoryStream();
                    using (
                        var writer = new Utf8JsonWriter(
                            ms,
                            new JsonWriterOptions
                            {
                                Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
                            }
                        )
                    )
                    {
                        value.WriteTo(writer);
                    }

                    return ms.ToArray();
                }

                private static byte[] EncodeFrame(SessionFrame frame)
                {
                    var output = new ArrayBufferWriter<byte>();
                    FrameCodec.Write(output, frame);
                    return output.WrittenSpan.ToArray();
                }

                private static byte[] EncodePayload(
                    FrameType type,
                    SessionCodecKind codec,
                    Func<SessionCodecKind, IBufferWriter<byte>, WireReason> writePayload
                )
                {
                    var payload = new ArrayBufferWriter<byte>();
                    var reason = writePayload(codec, payload);
                    if (reason != WireReason.None)
                    {
                        throw new InvalidOperationException(
                            "The payload of " + type + " did not encode: " + reason.ToCode() + "."
                        );
                    }

                    return EncodeFrame(new SessionFrame(type, payload.WrittenMemory));
                }

                internal static async Task<IReadOnlyList<string>> RunOversizedUploadAsync(
                    string headerHex,
                    CancellationToken cancellationToken
                )
                {
                    var failures = new List<string>();
                    var hub = new ScenarioFilesHub();
                    var probe = new StreamProbe();
                    await using var conn = await ConnectAsync(
                            SessionTransportKind.WebTransport,
                            SessionCodecKind.MessagePack,
                            token: "member",
                            hub,
                            allowAnonymous: false,
                            probe,
                            cancellationToken
                        )
                        .ConfigureAwait(false);
                    var stream = await conn.Client
                        .OpenCallAsync(new Open("v1/files/import", []), cancellationToken)
                        .ConfigureAwait(false);
                    var header = Convert.FromHexString(headerHex);
                    await stream.WriteAsync(header, cancellationToken).ConfigureAwait(false);
                    var raw = await stream.ReadAsync(cancellationToken).AsTask()
                        .WaitAsync(TimeSpan.FromSeconds(5), cancellationToken)
                        .ConfigureAwait(false);
                    var reason = FrameCodec.TryRead(
                        raw.Span,
                        SessionTransportKind.WebTransport,
                        SessionLimits.FileMessageLimitBytes,
                        out var frame,
                        out _
                    );
                    if (reason != FrameReason.None || frame is not { Type: FrameType.Problem })
                    {
                        failures.Add("expected PROBLEM frame, got " + (frame?.Type.ToString() ?? reason.ToString()));
                        return failures;
                    }

                    var read = ProtocolCodec.ReadProblem(
                        SessionCodecKind.MessagePack,
                        frame.Payload.Span,
                        out var problem
                    );
                    if (read != WireReason.None || problem is not { Status: 413, Title: "payload-too-large" })
                    {
                        failures.Add("expected 413 payload-too-large, got " + (problem?.Status.ToString() ?? read.ToString()));
                    }

                    var stopped = await probe.LastStopSending.Task
                        .WaitAsync(TimeSpan.FromSeconds(5), cancellationToken)
                        .ConfigureAwait(false);
                    if (stopped != StreamResetCode.TooLarge)
                    {
                        failures.Add("expected stopSending too-large, got " + stopped);
                    }

                    return failures;
                }

                internal static async Task<IReadOnlyList<string>> RunWebSocketFileCloseAsync(
                    string scenarioId,
                    CancellationToken cancellationToken
                )
                {
                    return scenarioId switch
                    {
                        "ws-client-close-cuts-an-upload" => await ClientCloseCutsUploadAsync(cancellationToken)
                            .ConfigureAwait(false),
                        "ws-close-after-a-whole-download-returns-the-file" => await CloseAfterWholeDownloadAsync(
                                cancellationToken
                            )
                            .ConfigureAwait(false),
                        "ws-close-cuts-a-download" => await CloseCutsDownloadAsync(cancellationToken)
                            .ConfigureAwait(false),
                        _ => ["unknown websocket file close scenario: " + scenarioId],
                    };
                }

                private static async Task<IReadOnlyList<string>> ClientCloseCutsUploadAsync(
                    CancellationToken cancellationToken
                )
                {
                    var failures = new List<string>();
                    var hub = new ScenarioFilesHub { HoldUpload = true };
                    var pair = new MemoryDuplexPair(SessionTransportKind.WebSocket, SessionCodecKind.Json);
                    var (catalog, handler, records) = DeskBindings.Bind(hub);
                    var client = new SessionClient(
                        pair.Client,
                        new SessionClientOptions { CatalogVersion = DeskCatalog.Version, EnableAutoRefresh = false },
                        (_, _) => ValueTask.FromResult<string?>("member")
                    );
                    var server = new SessionServer(
                        pair.Server,
                        new SessionOptions { TimeProvider = TimeProvider.System },
                        new ScenarioValidator(),
                        catalog,
                        handler,
                        records
                    );
                    server.Start();
                    await client.HandshakeAsync(cancellationToken).ConfigureAwait(false);
                    var id = Guid.Parse("0b9e3f2a-4c1d-4e8f-9a7b-1c2d3e4f5a6b");
                    var stream = await client
                        .OpenCallAsync(
                            new Open("v1/files/upload/{id}", [new OpenParameter("id", new SlotValue.UuidValue(id))]),
                            cancellationToken
                        )
                        .ConfigureAwait(false);
                    await stream
                        .WriteAsync(
                            EncodeFrame(
                                new SessionFrame(
                                    FrameType.Message,
                                    Encoding.UTF8.GetBytes("{\"count\":1}")
                                )
                            ),
                            cancellationToken
                        )
                        .ConfigureAwait(false);
                    await stream
                        .WriteAsync(
                            EncodeFrame(
                                new SessionFrame(
                                    FrameType.Message,
                                    Encoding.UTF8.GetBytes(
                                        "{\"contentLength\":5,\"contentType\":\"application/pdf\",\"fileName\":\"a.pdf\"}"
                                    )
                                )
                            ),
                            cancellationToken
                        )
                        .ConfigureAwait(false);
                    await stream
                        .WriteAsync(
                            EncodeFrame(new SessionFrame(FrameType.Data, Convert.FromBase64String("JVBERi0="))),
                            cancellationToken
                        )
                        .ConfigureAwait(false);
                    await hub.EnteredUpload.Task.WaitAsync(TimeSpan.FromSeconds(5), cancellationToken)
                        .ConfigureAwait(false);
                    await pair.Client.CloseAsync(SessionCloseCode.GoingAway, cancellationToken)
                        .ConfigureAwait(false);
                    hub.ReleaseUpload.TrySetResult();
                    var (got, failed) = await hub.Uploaded.Task.WaitAsync(TimeSpan.FromSeconds(5), cancellationToken)
                        .ConfigureAwait(false);
                    if (got.Count != 1
                        || got[0].Ct != "application/pdf"
                        || got[0].Name != "a.pdf"
                        || got[0].Len != 5
                        || !got[0].Data.AsSpan().SequenceEqual(Convert.FromBase64String("JVBERi0=")))
                    {
                        failures.Add("ws-client-close-cuts-an-upload: handler files mismatch");
                    }

                    if (!failed)
                    {
                        failures.Add("ws-client-close-cuts-an-upload: request stream completed without failure");
                    }

                    await client.DisposeAsync().ConfigureAwait(false);
                    await server.DisposeAsync().ConfigureAwait(false);
                    return failures;
                }

                private static async Task<IReadOnlyList<string>> CloseAfterWholeDownloadAsync(
                    CancellationToken cancellationToken
                )
                {
                    var failures = new List<string>();
                    var pair = new MemoryDuplexPair(SessionTransportKind.WebSocket, SessionCodecKind.Json);
                    var client = new SessionClient(
                        pair.Client,
                        new SessionClientOptions { CatalogVersion = DeskCatalog.Version, EnableAutoRefresh = false },
                        (_, _) => ValueTask.FromResult<string?>("member")
                    );
                    var serverTask = ScriptDownloadThenCloseAsync(
                        pair.Server,
                        wholeFile: true,
                        cancellationToken
                    );
                    await client.HandshakeAsync(cancellationToken).ConfigureAwait(false);
                    var id = Guid.Parse("0b9e3f2a-4c1d-4e8f-9a7b-1c2d3e4f5a6b");
                    string? contentType = null;
                    string? fileName = null;
                    long? length = null;
                    var bytes = Array.Empty<byte>();
                    Exception? thrown = null;
                    try
                    {
                        await using var file = await new FilesHubClient(client).GetAsync(id, cancellationToken).ConfigureAwait(false);
                        contentType = file.ContentType;
                        fileName = file.FileName;
                        length = DeclaredLength(file.Stream);
                        bytes = await ReadAllAsync(file.Stream, cancellationToken).ConfigureAwait(false);
                    }
                    catch (Exception ex)
                    {
                        thrown = ex;
                    }

                    await serverTask.WaitAsync(TimeSpan.FromSeconds(5), cancellationToken).ConfigureAwait(false);
                    if (thrown is not null)
                    {
                        failures.Add(
                            "ws-close-after-a-whole-download-returns-the-file: unexpected "
                                + thrown.GetType().Name
                                + " "
                                + thrown.Message
                        );
                    }

                    if (contentType != "application/pdf"
                        || fileName != "a.pdf"
                        || length != 5
                        || !bytes.AsSpan().SequenceEqual(Convert.FromBase64String("JVBERi0=")))
                    {
                        failures.Add("ws-close-after-a-whole-download-returns-the-file: file mismatch");
                    }

                    await client.DisposeAsync().ConfigureAwait(false);
                    return failures;
                }

                private static async Task<IReadOnlyList<string>> CloseCutsDownloadAsync(
                    CancellationToken cancellationToken
                )
                {
                    var failures = new List<string>();
                    var pair = new MemoryDuplexPair(SessionTransportKind.WebSocket, SessionCodecKind.Json);
                    var client = new SessionClient(
                        pair.Client,
                        new SessionClientOptions { CatalogVersion = DeskCatalog.Version, EnableAutoRefresh = false },
                        (_, _) => ValueTask.FromResult<string?>("member")
                    );
                    var serverTask = ScriptDownloadThenCloseAsync(
                        pair.Server,
                        wholeFile: false,
                        cancellationToken
                    );
                    await client.HandshakeAsync(cancellationToken).ConfigureAwait(false);
                    var id = Guid.Parse("0b9e3f2a-4c1d-4e8f-9a7b-1c2d3e4f5a6b");
                    Exception? thrown = null;
                    using var received = new MemoryStream();
                    try
                    {
                        await using var file = await new FilesHubClient(client).GetAsync(id, cancellationToken).ConfigureAwait(false);
                        await file.Stream.CopyToAsync(received, cancellationToken).ConfigureAwait(false);
                    }
                    catch (Exception ex)
                    {
                        thrown = ex;
                    }

                    await serverTask.WaitAsync(TimeSpan.FromSeconds(5), cancellationToken).ConfigureAwait(false);
                    if (!received.ToArray().AsSpan().SequenceEqual(Convert.FromBase64String("JVBERi0=")))
                    {
                        failures.Add(
                            "ws-close-cuts-a-download: expected the head and the first chunk before close, got "
                                + received.Length
                                + " bytes"
                        );
                    }

                    if (thrown is null)
                    {
                        failures.Add("ws-close-cuts-a-download: download completed without error");
                    }
                    else if (thrown is not SessionClosedException closed
                        || closed.CloseCode != SessionCloseCode.GoingAway)
                    {
                        failures.Add(
                            "ws-close-cuts-a-download: expected SessionClosedException going-away, got "
                                + thrown.GetType().Name
                                + " "
                                + thrown.Message
                        );
                    }

                    await client.DisposeAsync().ConfigureAwait(false);
                    return failures;
                }

                private static async Task ScriptDownloadThenCloseAsync(
                    IDuplexSession server,
                    bool wholeFile,
                    CancellationToken cancellationToken
                )
                {
                    var control = server.Control;
                    _ = await control.ReadAsync(cancellationToken).ConfigureAwait(false);
                    await control
                        .WriteAsync(
                            EncodePayload(
                                FrameType.Hello,
                                SessionCodecKind.Json,
                                (c, o) => ProtocolCodec.WriteHello(c, o, new Hello("1.0"))
                            ),
                            cancellationToken
                        )
                        .ConfigureAwait(false);
                    _ = await control.ReadAsync(cancellationToken).ConfigureAwait(false);
                    await control
                        .WriteAsync(
                            EncodePayload(
                                FrameType.Authenticated,
                                SessionCodecKind.Json,
                                (c, o) => ProtocolCodec.WriteAuthenticated(c, o, new Authenticated(300_000_000L))
                            ),
                            cancellationToken
                        )
                        .ConfigureAwait(false);

                    await foreach (var stream in server.AcceptStreamsAsync(cancellationToken).ConfigureAwait(false))
                    {
                        _ = await stream.ReadAsync(cancellationToken).ConfigureAwait(false);
                        _ = await stream.ReadAsync(cancellationToken).ConfigureAwait(false);
                        await stream
                            .WriteAsync(
                                EncodeFrame(
                                    new SessionFrame(
                                        FrameType.Message,
                                        Encoding.UTF8.GetBytes(
                                            "{\"contentLength\":5,\"contentType\":\"application/pdf\",\"fileName\":\"a.pdf\"}"
                                        )
                                    )
                                ),
                                cancellationToken
                            )
                            .ConfigureAwait(false);
                        await stream
                            .WriteAsync(
                                EncodeFrame(new SessionFrame(FrameType.Data, Convert.FromBase64String("JVBERi0="))),
                                cancellationToken
                            )
                            .ConfigureAwait(false);
                        if (wholeFile)
                        {
                            await stream.WriteAsync(EncodeFrame(SessionFrame.End), cancellationToken)
                                .ConfigureAwait(false);
                            await stream.FinishAsync(cancellationToken).ConfigureAwait(false);
                        }

                        await server.CloseAsync(SessionCloseCode.GoingAway, cancellationToken)
                            .ConfigureAwait(false);
                        break;
                    }
                }

                private static async Task RunBothAsync(
                    string id,
                    List<JsonElement> steps,
                    SessionTransportKind transport,
                    List<string> failures,
                    CancellationToken cancellationToken
                )
                {
                    var hub = new ScenarioFilesHub();
                    foreach (var step in steps)
                    {
                        if (step.GetProperty("actor").GetString() == "app"
                            && step.GetProperty("side").GetString() == "server")
                        {
                            hub.ApplyApp(step, failures, id);
                        }
                    }

                    await using var conn = await ConnectAsync(
                            transport,
                            SessionCodecKind.Json,
                            token: "member",
                            hub,
                            allowAnonymous: false,
                            probe: null,
                            cancellationToken
                        )
                        .ConfigureAwait(false);
                    var client = new FilesHubClient(conn.Client);

                    var callStep = steps.First(s =>
                        s.GetProperty("actor").GetString() == "app"
                        && s.GetProperty("side").GetString() == "client"
                        && s.GetProperty("do").GetString() == "call"
                    );
                    var op = callStep.GetProperty("operation").GetString()!;
                    if (op == "v1/files/get/{id}")
                    {
                        var paramId = Guid.Parse(callStep.GetProperty("parameters").GetProperty("id").GetString()!);
                        await using var file = await client.GetAsync(paramId, cancellationToken).ConfigureAwait(false);
                        var bytes = await ReadAllAsync(file.Stream, cancellationToken).ConfigureAwait(false);

                        var exp = steps.First(s =>
                            s.GetProperty("actor").GetString() == "app"
                            && s.GetProperty("do").GetString() == "expect-file"
                        ).GetProperty("file");
                        var expLen = exp.GetProperty("contentLength").ValueKind == JsonValueKind.Number
                            ? (long?)exp.GetProperty("contentLength").GetInt64()
                            : null;
                        var expName = exp.GetProperty("fileName").ValueKind == JsonValueKind.String
                            ? exp.GetProperty("fileName").GetString()
                            : null;
                        var expData = Convert.FromBase64String(exp.GetProperty("data").GetString()!);
                        if (file.ContentType != exp.GetProperty("contentType").GetString()
                            || DeclaredLength(file.Stream) != expLen
                            || file.FileName != expName
                            || !bytes.AsSpan().SequenceEqual(expData))
                        {
                            failures.Add(id + ": downloaded file mismatch");
                        }
                    }
                    else if (op == "v1/files/upload/{id}")
                    {
                        var paramId = Guid.Parse(callStep.GetProperty("parameters").GetProperty("id").GetString()!);
                        var req = new Contracts.Desk.Tick
                        {
                            Count = callStep.GetProperty("request").GetProperty("count").GetInt64(),
                        };
                        var files = ReadAppFiles(callStep.GetProperty("files"));
                        var response = await client.UploadAsync(paramId, req, YieldItems(files), cancellationToken)
                            .ConfigureAwait(false);
                        var expVal = steps.First(s =>
                            s.GetProperty("actor").GetString() == "app"
                            && s.GetProperty("do").GetString() == "expect-result"
                        ).GetProperty("value").GetProperty("count").GetInt64();
                        if (response.Count != expVal)
                        {
                            failures.Add(id + ": expected count " + expVal + ", got " + response.Count);
                        }
                    }
                    else
                    {
                        failures.Add(id + ": unsupported both op " + op);
                    }
                }

                private static async Task RunServerAsync(
                    string id,
                    List<JsonElement> steps,
                    bool anonymous,
                    string start,
                    SessionTransportKind transport,
                    List<string> failures,
                    CancellationToken cancellationToken
                )
                {
                    _ = start;
                    var hub = new ScenarioFilesHub();
                    var probe = new StreamProbe();
                    await using var conn = await ConnectAsync(
                            transport,
                            SessionCodecKind.Json,
                            token: anonymous ? null : "member",
                            hub,
                            allowAnonymous: anonymous,
                            probe,
                            cancellationToken
                        )
                        .ConfigureAwait(false);

                    var streams = new Dictionary<int, IDuplexStream>();
                    var lastStop = new Dictionary<int, StreamResetCode?>();
                    foreach (var step in steps)
                    {
                        var actor = step.GetProperty("actor").GetString();
                        if (actor == "app")
                        {
                            hub.ApplyApp(step, failures, id);
                            continue;
                        }

                        var streamNo = step.GetProperty("stream").GetInt32();
                        if (actor == "client")
                        {
                            var frame = step.GetProperty("frame");
                            var ftype = frame.GetProperty("type").GetString();
                            if (ftype == "open")
                            {
                                var opKey = frame.GetProperty("operation").GetString()!;
                                var paramList = new List<OpenParameter>();
                                if (frame.TryGetProperty("parameters", out var parms))
                                {
                                    foreach (var p in parms.EnumerateObject())
                                    {
                                        if (p.Name == "id")
                                        {
                                            paramList.Add(new OpenParameter("id", new SlotValue.UuidValue(Guid.Parse(p.Value.GetString()!))));
                                        }
                                        else
                                        {
                                            paramList.Add(new OpenParameter(p.Name, new SlotValue.StringValue(p.Value.GetString()!)));
                                        }
                                    }
                                }

                                probe.ResetStop();
                                streams[streamNo] = await conn.Client
                                    .OpenCallAsync(new Open(opKey, paramList), cancellationToken)
                                    .ConfigureAwait(false);
                            }
                            else if (ftype == "message")
                            {
                                var bytes = CompactJson(frame.GetProperty("value"));
                                var encoded = EncodeFrame(new SessionFrame(FrameType.Message, bytes));
                                await streams[streamNo].WriteAsync(encoded, cancellationToken).ConfigureAwait(false);
                            }
                            else if (ftype == "data")
                            {
                                var bytes = Convert.FromBase64String(frame.GetProperty("data").GetString()!);
                                var encoded = EncodeFrame(new SessionFrame(FrameType.Data, bytes));
                                await streams[streamNo].WriteAsync(encoded, cancellationToken).ConfigureAwait(false);
                            }
                            else if (ftype == "end")
                            {
                                await streams[streamNo].WriteAsync(EncodeFrame(SessionFrame.End), cancellationToken).ConfigureAwait(false);
                                await streams[streamNo].FinishAsync(cancellationToken).ConfigureAwait(false);
                            }
                        }
                        else if (actor == "server")
                        {
                            var stream = streams[streamNo];
                            if (step.TryGetProperty("stopSending", out var stopProp))
                            {
                                var want = ParseReset(stopProp.GetString()!);
                                var got = lastStop.GetValueOrDefault(streamNo) ?? stream.PeerReset;
                                if (got is null)
                                {
                                    got = await probe.LastStopSending.Task
                                        .WaitAsync(TimeSpan.FromSeconds(5), cancellationToken)
                                        .ConfigureAwait(false);
                                }

                                if (got != want)
                                {
                                    failures.Add(id + " stream " + streamNo + ": expected stopSending " + want + ", got " + got);
                                }

                                continue;
                            }

                            if (step.TryGetProperty("reset", out var resetProp))
                            {
                                var wantReset = ParseReset(resetProp.GetString()!);
                                var rawEnd = await stream.ReadAsync(cancellationToken).AsTask()
                                    .WaitAsync(TimeSpan.FromSeconds(5), cancellationToken)
                                    .ConfigureAwait(false);
                                if (rawEnd.Length != 0)
                                {
                                    failures.Add(id + " stream " + streamNo + ": expected reset, got frame bytes");
                                }
                                else if (stream.PeerReset != wantReset)
                                {
                                    failures.Add(id + " stream " + streamNo + ": expected reset " + wantReset + ", got " + stream.PeerReset);
                                }

                                continue;
                            }

                            var raw = await stream.ReadAsync(cancellationToken).AsTask()
                                .WaitAsync(TimeSpan.FromSeconds(5), cancellationToken)
                                .ConfigureAwait(false);
                            var readReason = FrameCodec.TryRead(
                                raw.Span,
                                transport,
                                SessionLimits.FileMessageLimitBytes,
                                out var actual,
                                out _
                            );
                            if (readReason != FrameReason.None || actual is null)
                            {
                                failures.Add(id + " stream " + streamNo + ": bad frame " + readReason);
                                continue;
                            }

                            var expectedFrame = step.GetProperty("frame");
                            var expType = expectedFrame.GetProperty("type").GetString();
                            if (expType == "end")
                            {
                                if (actual.Type != FrameType.End)
                                {
                                    failures.Add(id + " stream " + streamNo + ": expected END, got " + actual.Type);
                                }
                            }
                            else if (expType == "problem")
                            {
                                if (actual.Type != FrameType.Problem)
                                {
                                    failures.Add(id + " stream " + streamNo + ": expected PROBLEM, got " + actual.Type);
                                    continue;
                                }

                                if (probe.LastStopSending.Task.IsCompleted)
                                {
                                    lastStop[streamNo] = probe.LastStopSending.Task.Result;
                                }

                                var pRead = ProtocolCodec.ReadProblem(SessionCodecKind.Json, actual.Payload.Span, out var p);
                                var wp = expectedFrame.GetProperty("problem");
                                if (pRead != WireReason.None || p is null)
                                {
                                    failures.Add(id + " stream " + streamNo + ": unreadable problem " + pRead);
                                }
                                else
                                {
                                    if (p.Status != wp.GetProperty("status").GetInt32()
                                        || p.Title != wp.GetProperty("title").GetString())
                                    {
                                        failures.Add(id + " stream " + streamNo + ": got problem " + p.Status + "/" + p.Title);
                                    }

                                    if (wp.TryGetProperty("detail", out var detailProp) && p.Detail != detailProp.GetString())
                                    {
                                        failures.Add(id + " stream " + streamNo + ": expected detail " + detailProp.GetString() + ", got " + p.Detail);
                                    }

                                    if (wp.TryGetProperty("type", out var typeProp) && p.Type != typeProp.GetString())
                                    {
                                        failures.Add(id + " stream " + streamNo + ": expected type " + typeProp.GetString() + ", got " + p.Type);
                                    }
                                }
                            }
                            else if (expType == "message")
                            {
                                if (actual.Type != FrameType.Message)
                                {
                                    failures.Add(id + " stream " + streamNo + ": expected MESSAGE, got " + actual.Type);
                                    continue;
                                }

                                var expVal = expectedFrame.GetProperty("value");
                                using var actDoc = JsonDocument.Parse(actual.Payload);
                                if (!JsonElement.DeepEquals(expVal, actDoc.RootElement))
                                {
                                    failures.Add(id + " stream " + streamNo + ": message mismatch: " + Encoding.UTF8.GetString(actual.Payload.Span));
                                }
                            }
                            else if (expType == "data")
                            {
                                if (actual.Type != FrameType.Data)
                                {
                                    failures.Add(id + " stream " + streamNo + ": expected DATA, got " + actual.Type);
                                    continue;
                                }

                                var expBytes = Convert.FromBase64String(expectedFrame.GetProperty("data").GetString()!);
                                if (!actual.Payload.Span.SequenceEqual(expBytes))
                                {
                                    failures.Add(id + " stream " + streamNo + ": data mismatch");
                                }
                            }
                        }
                    }
                }

                private static async Task RunClientAsync(
                    string id,
                    List<JsonElement> steps,
                    SessionTransportKind transport,
                    List<string> failures,
                    CancellationToken cancellationToken
                )
                {
                    var probe = new StreamProbe();
                    var pair = new MemoryDuplexPair(transport, SessionCodecKind.Json);
                    var clientSession = new ProbeSession(pair.Client, probe);
                    var client = new SessionClient(
                        clientSession,
                        new SessionClientOptions { CatalogVersion = DeskCatalog.Version, EnableAutoRefresh = false },
                        (_, _) => ValueTask.FromResult<string?>("member")
                    );
                    var serverTask = AcceptScriptedServerAsync(pair.Server, probe, steps, id, transport, failures, cancellationToken);
                    await client.HandshakeAsync(cancellationToken).ConfigureAwait(false);
                    var hubClient = new FilesHubClient(client);

                    for (var i = 0; i < steps.Count; i++)
                    {
                        var step = steps[i];
                        if (step.GetProperty("actor").GetString() != "app"
                            || step.GetProperty("do").GetString() != "call")
                        {
                            continue;
                        }

                        var op = step.GetProperty("operation").GetString()!;
                        Exception? thrown = null;
                        var sawOpen = false;
                        probe.ResetOpened();
                        probe.ResetReset();
                        probe.ResetStop();
                        try
                        {
                            if (op == "v1/files/get/{id}")
                            {
                                var paramId = Guid.Parse(step.GetProperty("parameters").GetProperty("id").GetString()!);
                                await using var file = await hubClient.GetAsync(paramId, cancellationToken).ConfigureAwait(false);
                                _ = await ReadAllAsync(file.Stream, cancellationToken).ConfigureAwait(false);
                            }
                            else if (op == "v1/files/import")
                            {
                                var files = ReadAppFiles(step.GetProperty("files"));
                                _ = await hubClient.ImportAsync(YieldItems(files), cancellationToken).ConfigureAwait(false);
                            }
                            else if (op == "v1/files/attach")
                            {
                                var r = step.GetProperty("request");
                                var req = new Contracts.Desk.Link
                                {
                                    Label = r.GetProperty("label").GetString()!,
                                    Mirror = r.TryGetProperty("mirror", out var m) && m.ValueKind == JsonValueKind.String
                                        ? new Uri(m.GetString()!)
                                        : null,
                                    Target = new Uri(r.GetProperty("target").GetString()!),
                                };
                                var files = ReadAppFiles(step.GetProperty("files"));
                                _ = await hubClient.AttachAsync(req, YieldItems(files), cancellationToken).ConfigureAwait(false);
                            }
                            else
                            {
                                failures.Add(id + ": unsupported client op " + op);
                            }
                        }
                        catch (Exception ex) when (ex is InvalidOperationException or RemoteProblemException)
                        {
                            thrown = ex;
                        }

                        sawOpen = probe.Opened;
                        var expErr = steps.Skip(i + 1).First(s =>
                            s.GetProperty("actor").GetString() == "app"
                            && s.GetProperty("do").GetString() == "expect-error"
                        );
                        if (thrown is null)
                        {
                            failures.Add(id + ": expected error, call succeeded");
                            continue;
                        }

                        if (expErr.TryGetProperty("reason", out var reasonProp))
                        {
                            if (thrown is RemoteProblemException)
                            {
                                failures.Add(id + ": expected local InvalidOperationException for reason, got RemoteProblemException");
                            }

                            var expectedReason = reasonProp.GetString()!;
                            var actualReason = thrown.Message;
                            if (actualReason != expectedReason)
                            {
                                failures.Add(id + ": expected reason '" + expectedReason + "', got '" + actualReason + "'");
                            }
                        }

                        var hasWireReset = steps
                            .Skip(i + 1)
                            .TakeWhile(s =>
                                !(
                                    s.GetProperty("actor").GetString() == "app"
                                    && s.GetProperty("do").GetString() == "expect-error"
                                )
                            )
                            .Any(s =>
                                s.GetProperty("actor").GetString() == "client"
                                && (s.TryGetProperty("stopSending", out _) || s.TryGetProperty("reset", out _))
                            );
                        if (
                            expErr.TryGetProperty("reset", out var expectResetProp)
                            && (transport != SessionTransportKind.WebSocket || hasWireReset)
                        )
                        {
                            var wantReset = ParseReset(expectResetProp.GetString()!);
                            var gotReset = probe.LastStopSending.Task.IsCompletedSuccessfully
                                ? probe.LastStopSending.Task.Result
                                : (StreamResetCode?)null;
                            if (gotReset is null)
                            {
                                try
                                {
                                    gotReset = await probe.LastStopSending.Task
                                        .WaitAsync(TimeSpan.FromSeconds(5), cancellationToken)
                                        .ConfigureAwait(false);
                                }
                                catch (TimeoutException)
                                {
                                    gotReset = null;
                                }
                            }

                            if (gotReset != wantReset)
                            {
                                failures.Add(id + ": expected client reset/stopSending " + wantReset + ", got " + gotReset);
                            }
                        }

                        if (id.Contains("opens-nothing", StringComparison.Ordinal)
                            || id.Contains("on-first-head", StringComparison.Ordinal)
                            || id.Contains("on-request-before-first-head", StringComparison.Ordinal))
                        {
                            if (sawOpen)
                            {
                                failures.Add(id + ": client opened a stream before failing");
                            }
                        }
                    }

                    await client.CloseAsync(cancellationToken).ConfigureAwait(false);
                    await serverTask.WaitAsync(TimeSpan.FromSeconds(5), cancellationToken).ConfigureAwait(false);
                }

                private static async Task AcceptScriptedServerAsync(
                    IDuplexSession server,
                    StreamProbe probe,
                    List<JsonElement> steps,
                    string id,
                    SessionTransportKind transport,
                    List<string> failures,
                    CancellationToken cancellationToken
                )
                {
                    var control = server.Control;
                    var helloRaw = await control.ReadAsync(cancellationToken).ConfigureAwait(false);
                    _ = helloRaw;
                    await control.WriteAsync(
                            EncodePayload(
                                FrameType.Hello,
                                SessionCodecKind.Json,
                                (c, o) => ProtocolCodec.WriteHello(c, o, new Hello("1.0"))
                            ),
                            cancellationToken
                        )
                        .ConfigureAwait(false);
                    var authRaw = await control.ReadAsync(cancellationToken).ConfigureAwait(false);
                    _ = authRaw;
                    await control.WriteAsync(
                            EncodePayload(
                                FrameType.Authenticated,
                                SessionCodecKind.Json,
                                (c, o) => ProtocolCodec.WriteAuthenticated(c, o, new Authenticated(300_000_000L))
                            ),
                            cancellationToken
                        )
                        .ConfigureAwait(false);

                    var grouped = new Dictionary<int, List<JsonElement>>();
                    foreach (var step in steps)
                    {
                        if (step.TryGetProperty("stream", out var sp))
                        {
                            var num = sp.GetInt32();
                            if (!grouped.TryGetValue(num, out var list))
                            {
                                list = [];
                                grouped[num] = list;
                            }

                            list.Add(step);
                        }
                    }

                    if (grouped.Count == 0)
                    {
                        return;
                    }

                    await foreach (var stream in server.AcceptStreamsAsync(cancellationToken).ConfigureAwait(false))
                    {
                        var streamSteps = grouped.OrderBy(kv => kv.Key).FirstOrDefault();
                        if (streamSteps.Value is null)
                        {
                            break;
                        }

                        grouped.Remove(streamSteps.Key);
                        foreach (var step in streamSteps.Value)
                        {
                            var actor = step.GetProperty("actor").GetString();
                            if (actor == "client")
                            {
                                if (step.TryGetProperty("reset", out var resetProp))
                                {
                                    var wantReset = ParseReset(resetProp.GetString()!);
                                    var raw = await stream.ReadAsync(cancellationToken).AsTask()
                                        .WaitAsync(TimeSpan.FromSeconds(5), cancellationToken)
                                        .ConfigureAwait(false);
                                    if (raw.Length != 0 || stream.PeerReset != wantReset)
                                    {
                                        failures.Add(id + ": expected client reset " + wantReset + ", got " + stream.PeerReset);
                                    }

                                    continue;
                                }

                                if (step.TryGetProperty("stopSending", out var stopProp))
                                {
                                    var wantStop = ParseReset(stopProp.GetString()!);
                                    StreamResetCode? gotStop;
                                    try
                                    {
                                        gotStop = await probe.LastStopSending.Task
                                            .WaitAsync(TimeSpan.FromSeconds(5), cancellationToken)
                                            .ConfigureAwait(false);
                                    }
                                    catch (TimeoutException)
                                    {
                                        gotStop = stream.PeerReset;
                                    }

                                    if (gotStop != wantStop)
                                    {
                                        failures.Add(
                                            id + ": expected client stopSending " + wantStop + ", got " + gotStop
                                        );
                                    }

                                    continue;
                                }

                                if (!step.TryGetProperty("frame", out var expectedClientFrame))
                                {
                                    failures.Add(id + ": client step missing frame");
                                    continue;
                                }

                                var rawClient = await stream.ReadAsync(cancellationToken).AsTask()
                                    .WaitAsync(TimeSpan.FromSeconds(5), cancellationToken)
                                    .ConfigureAwait(false);
                                var clientReason = FrameCodec.TryRead(
                                    rawClient.Span,
                                    transport,
                                    SessionLimits.FileMessageLimitBytes,
                                    out var actualClient,
                                    out _
                                );
                                if (clientReason != FrameReason.None || actualClient is null)
                                {
                                    failures.Add(id + ": bad client frame " + clientReason);
                                    continue;
                                }

                                var expClientType = expectedClientFrame.GetProperty("type").GetString();
                                if (expClientType == "end")
                                {
                                    if (actualClient.Type != FrameType.End)
                                    {
                                        failures.Add(id + ": expected client END, got " + actualClient.Type);
                                    }
                                }
                                else if (expClientType == "open")
                                {
                                    if (actualClient.Type != FrameType.Open)
                                    {
                                        failures.Add(id + ": expected client OPEN, got " + actualClient.Type);
                                    }
                                }
                                else if (expClientType == "message")
                                {
                                    if (actualClient.Type != FrameType.Message)
                                    {
                                        failures.Add(id + ": expected client MESSAGE, got " + actualClient.Type);
                                        continue;
                                    }

                                    using var expDoc = JsonDocument.Parse(expectedClientFrame.GetProperty("value").GetRawText());
                                    using var actDoc = JsonDocument.Parse(actualClient.Payload);
                                    if (!JsonElement.DeepEquals(expDoc.RootElement, actDoc.RootElement))
                                    {
                                        failures.Add(
                                            id + ": client message mismatch: " + Encoding.UTF8.GetString(actualClient.Payload.Span)
                                        );
                                    }
                                }
                                else if (expClientType == "data")
                                {
                                    if (actualClient.Type != FrameType.Data)
                                    {
                                        failures.Add(id + ": expected client DATA, got " + actualClient.Type);
                                        continue;
                                    }

                                    var expData = Convert.FromBase64String(expectedClientFrame.GetProperty("data").GetString()!);
                                    if (!actualClient.Payload.Span.SequenceEqual(expData))
                                    {
                                        failures.Add(id + ": client data mismatch");
                                    }
                                }
                                else
                                {
                                    failures.Add(id + ": unsupported client frame type " + expClientType);
                                }
                            }
                            else if (actor == "server")
                            {
                                if (step.TryGetProperty("frame", out var f))
                                {
                                    var ftype = f.GetProperty("type").GetString();
                                    if (ftype == "end")
                                    {
                                        await stream.WriteAsync(EncodeFrame(SessionFrame.End), cancellationToken).ConfigureAwait(false);
                                        await stream.FinishAsync(cancellationToken).ConfigureAwait(false);
                                    }
                                    else if (ftype == "message")
                                    {
                                        var bytes = CompactJson(f.GetProperty("value"));
                                        await stream.WriteAsync(
                                                EncodeFrame(new SessionFrame(FrameType.Message, bytes)),
                                                cancellationToken
                                            )
                                            .ConfigureAwait(false);
                                    }
                                    else if (ftype == "data")
                                    {
                                        var bytes = Convert.FromBase64String(f.GetProperty("data").GetString()!);
                                        await stream.WriteAsync(EncodeFrame(new SessionFrame(FrameType.Data, bytes)), cancellationToken)
                                            .ConfigureAwait(false);
                                    }
                                    else if (ftype == "reset")
                                    {
                                        var code = ParseReset(f.GetProperty("code").GetString()!);
                                        await stream.ResetAsync(code, cancellationToken).ConfigureAwait(false);
                                    }
                                }
                            }
                        }

                        if (grouped.Count == 0)
                        {
                            break;
                        }
                    }
                }

                private static List<TransferFile> ReadAppFiles(JsonElement filesProp)
                {
                    var list = new List<TransferFile>();
                    foreach (var f in filesProp.EnumerateArray())
                    {
                        var len = f.GetProperty("contentLength").ValueKind == JsonValueKind.Number
                            ? (long?)f.GetProperty("contentLength").GetInt64()
                            : null;
                        var name = f.GetProperty("fileName").ValueKind == JsonValueKind.String
                            ? f.GetProperty("fileName").GetString()
                            : null;
                        var ct = f.GetProperty("contentType").GetString()!;
                        var data = Convert.FromBase64String(f.GetProperty("data").GetString()!);
                        var chunks = data.Length > 0 ? new[] { data } : Array.Empty<byte[]>();
                        list.Add(new TransferFile(new ChunkStream(len, chunks), ct, name));
                    }

                    return list;
                }

                private static async IAsyncEnumerable<TransferFile> YieldItems(List<TransferFile> items)
                {
                    foreach (var item in items)
                    {
                        yield return item;
                    }

                    await Task.CompletedTask.ConfigureAwait(false);
                }

                // The length the sender declared. TransferFile.Stream.Length throws NotSupportedException when none was
                // declared (TransferFile contract); that exception is the answer "no declared length" here.
                private static long? DeclaredLength(Stream stream)
                {
                    try
                    {
                        return stream.Length;
                    }
                    catch (NotSupportedException)
                    {
                        return null;
                    }
                }

                private static async Task<byte[]> ReadAllAsync(Stream stream, CancellationToken cancellationToken)
                {
                    using var copy = new MemoryStream();
                    await stream.CopyToAsync(copy, cancellationToken).ConfigureAwait(false);
                    return copy.ToArray();
                }

                // A file of the given chunks with the length it declares (null: Length throws). A fault, when given, is
                // raised once the chunks are read: the sender fails after the head.
                private sealed class ChunkStream : Stream
                {
                    private readonly long? _declared;
                    private readonly Queue<byte[]> _chunks;
                    private readonly Task<Problem>? _fault;
                    private ReadOnlyMemory<byte> _current;

                    internal ChunkStream(long? declared, byte[][] chunks, Task<Problem>? fault = null)
                    {
                        _declared = declared;
                        _chunks = new Queue<byte[]>(chunks);
                        _fault = fault;
                    }

                    public override bool CanRead => true;

                    public override bool CanSeek => _declared is not null;

                    public override bool CanWrite => false;

                    public override long Length => _declared ?? throw new NotSupportedException("The file declared no size.");

                    public override long Position
                    {
                        get => 0;
                        set => throw new NotSupportedException();
                    }

                    public override void Flush() { }

                    public override int Read(byte[] buffer, int offset, int count) =>
                        throw new NotSupportedException("Use ReadAsync.");

                    public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

                    public override void SetLength(long value) => throw new NotSupportedException();

                    public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

                    public override async ValueTask<int> ReadAsync(
                        Memory<byte> buffer,
                        CancellationToken cancellationToken = default
                    )
                    {
                        if (_current.IsEmpty && _chunks.Count > 0)
                        {
                            _current = _chunks.Dequeue();
                        }

                        if (_current.IsEmpty)
                        {
                            if (_fault is null)
                            {
                                return 0;
                            }

                            throw new ProblemException(await _fault.ConfigureAwait(false));
                        }

                        var count = Math.Min(buffer.Length, _current.Length);
                        _current.Span[..count].CopyTo(buffer.Span);
                        _current = _current[count..];
                        return count;
                    }
                }

                private static StreamResetCode ParseReset(string text) =>
                    text switch
                    {
                        "cancel" => StreamResetCode.Cancel,
                        "frame-error" => StreamResetCode.FrameError,
                        "too-large" => StreamResetCode.TooLarge,
                        "internal-error" => StreamResetCode.InternalError,
                        _ => throw new InvalidOperationException("unknown reset code: " + text),
                    };

                private static async Task<Connected> ConnectAsync(
                    SessionTransportKind transport,
                    SessionCodecKind codec,
                    string? token,
                    ScenarioFilesHub hub,
                    bool allowAnonymous,
                    StreamProbe? probe,
                    CancellationToken cancellationToken,
                    int fileMessageLimitBytes = SessionLimits.FileMessageLimitBytes
                )
                {
                    var pair = new MemoryDuplexPair(transport, codec);
                    IDuplexSession serverSide = probe is null ? pair.Server : new ProbeSession(pair.Server, probe);
                    var (catalog, handler, records) = DeskBindings.Bind(hub);
                    var client = new SessionClient(
                        pair.Client,
                        new SessionClientOptions { CatalogVersion = DeskCatalog.Version, EnableAutoRefresh = false },
                        token is null ? null : (_, _) => ValueTask.FromResult<string?>(token)
                    );
                    var server = new SessionServer(
                        serverSide,
                        new SessionOptions
                        {
                            TimeProvider = TimeProvider.System,
                            AllowAnonymous = allowAnonymous,
                            FileMessageLimitBytes = fileMessageLimitBytes,
                        },
                        new ScenarioValidator(),
                        catalog,
                        handler,
                        records
                    );
                    server.Start();
                    await client.HandshakeAsync(cancellationToken).ConfigureAwait(false);
                    return new Connected(client, server);
                }

                private sealed class Connected(SessionClient client, SessionServer server) : IAsyncDisposable
                {
                    internal SessionClient Client { get; } = client;

                    public async ValueTask DisposeAsync()
                    {
                        await Client.DisposeAsync().ConfigureAwait(false);
                        await server.DisposeAsync().ConfigureAwait(false);
                    }
                }

                private sealed class ScenarioValidator : ICredentialValidator
                {
                    public ValueTask<CredentialValidation> ValidateAsync(
                        string token,
                        DateTimeOffset now,
                        CancellationToken cancellationToken
                    )
                    {
                        _ = cancellationToken;
                        return token == "member"
                            ? ValueTask.FromResult(
                                CredentialValidation.Accept(
                                    new SessionPrincipal("s1", "https://issuer.example", ["member"], now),
                                    now.AddSeconds(300)
                                )
                            )
                            : ValueTask.FromResult(CredentialValidation.Refused);
                    }
                }

                private sealed class StreamProbe
                {
                    internal bool Opened;
                    internal TaskCompletionSource<StreamResetCode> LastStopSending =
                        new(TaskCreationOptions.RunContinuationsAsynchronously);
                    internal TaskCompletionSource<StreamResetCode> LastReset =
                        new(TaskCreationOptions.RunContinuationsAsynchronously);

                    internal void ResetOpened() => Opened = false;

                    internal void ResetStop() =>
                        LastStopSending = new(TaskCreationOptions.RunContinuationsAsynchronously);

                    internal void ResetReset() =>
                        LastReset = new(TaskCreationOptions.RunContinuationsAsynchronously);
                }

                private sealed class ProbeSession(IDuplexSession inner, StreamProbe probe) : IDuplexSession
                {
                    public SessionTransportKind Transport => inner.Transport;
                    public SessionCodecKind Codec => inner.Codec;
                    public IDuplexStream Control => inner.Control;
                    public System.Net.IPAddress? RemoteAddress => inner.RemoteAddress;
                    public SessionCloseCode? CloseCode => inner.CloseCode;
                    public Task WhenClosed => inner.WhenClosed;
                    public event Action<ReadOnlyMemory<byte>>? DatagramReceived
                    {
                        add => inner.DatagramReceived += value;
                        remove => inner.DatagramReceived -= value;
                    }

                    public async ValueTask<IDuplexStream> OpenStreamAsync(CancellationToken cancellationToken)
                    {
                        probe.Opened = true;
                        return new ProbeStream(await inner.OpenStreamAsync(cancellationToken).ConfigureAwait(false), probe);
                    }

                    public async IAsyncEnumerable<IDuplexStream> AcceptStreamsAsync(
                        [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken cancellationToken
                    )
                    {
                        await foreach (var s in inner.AcceptStreamsAsync(cancellationToken).ConfigureAwait(false))
                        {
                            yield return new ProbeStream(s, probe);
                        }
                    }

                    public ValueTask CloseAsync(SessionCloseCode code, CancellationToken cancellationToken) =>
                        inner.CloseAsync(code, cancellationToken);

                    public void ObservePeerClose(SessionCloseCode code) => inner.ObservePeerClose(code);

                    public ValueTask SendDatagramAsync(ReadOnlyMemory<byte> payload, CancellationToken cancellationToken) =>
                        inner.SendDatagramAsync(payload, cancellationToken);
                }

                private sealed class ProbeStream(IDuplexStream inner, StreamProbe probe) : IDuplexStream
                {
                    public StreamResetCode? PeerReset => inner.PeerReset;
                    public ValueTask<ReadOnlyMemory<byte>> ReadAsync(CancellationToken cancellationToken) =>
                        inner.ReadAsync(cancellationToken);
                    public ValueTask WriteAsync(ReadOnlyMemory<byte> frame, CancellationToken cancellationToken) =>
                        inner.WriteAsync(frame, cancellationToken);
                    public ValueTask FinishAsync(CancellationToken cancellationToken) =>
                        inner.FinishAsync(cancellationToken);

                    public ValueTask ResetAsync(StreamResetCode code, CancellationToken cancellationToken)
                    {
                        probe.LastReset.TrySetResult(code);
                        return inner.ResetAsync(code, cancellationToken);
                    }

                    public ValueTask StopSendingAsync(StreamResetCode code, CancellationToken cancellationToken)
                    {
                        probe.LastStopSending.TrySetResult(code);
                        return inner.StopSendingAsync(code, cancellationToken);
                    }
                }

                private sealed class ScenarioFilesHub : FilesHub
                {
                    private readonly Queue<Func<TransferFile>> _downloads = new();
                    private readonly Dictionary<string, Queue<Problem>> _failures = new(StringComparer.Ordinal);
                    private readonly Dictionary<string, TaskCompletionSource<Problem>> _heldFaults =
                        new(StringComparer.Ordinal);
                    private readonly Dictionary<string, Queue<long>> _returns = new(StringComparer.Ordinal);
                    private readonly Dictionary<string, (long? RequestCount, List<(string Ct, string? Name, long? Len, byte[] Data)> Files)> _expected =
                        new(StringComparer.Ordinal);
                    private readonly Dictionary<string, int> _calls = new(StringComparer.Ordinal);
                    private List<string>? _failuresOut;
                    private string? _scenarioId;

                    internal bool HoldUpload;
                    internal TaskCompletionSource EnteredUpload { get; } =
                        new(TaskCreationOptions.RunContinuationsAsynchronously);
                    internal TaskCompletionSource ReleaseUpload { get; } =
                        new(TaskCreationOptions.RunContinuationsAsynchronously);
                    internal TaskCompletionSource<(
                        List<(string Ct, string? Name, long? Len, byte[] Data)> Files,
                        bool Failed
                    )> Uploaded { get; } =
                        new(TaskCreationOptions.RunContinuationsAsynchronously);

                    internal void EnqueueDownload(TransferFile result) =>
                        _downloads.Enqueue(() => result);

                    internal void ApplyApp(JsonElement step, List<string> failures, string scenarioId)
                    {
                        _failuresOut = failures;
                        _scenarioId = scenarioId;
                        var op = step.GetProperty("operation").GetString()!;
                        var action = step.GetProperty("do").GetString()!;
                        if (action == "return-file")
                        {
                            var f = step.GetProperty("file");
                            var chunks = ReadChunks(f);
                            var ct = f.GetProperty("contentType").GetString()!;
                            var name = f.GetProperty("fileName").ValueKind == JsonValueKind.String ? f.GetProperty("fileName").GetString() : null;
                            var len = f.GetProperty("contentLength").ValueKind == JsonValueKind.Number ? (long?)f.GetProperty("contentLength").GetInt64() : null;
                            _downloads.Enqueue(() => new TransferFile(new ChunkStream(len, chunks), ct, name));
                        }
                        else if (action == "hold-file")
                        {
                            var f = step.GetProperty("file");
                            var chunks = ReadChunks(f);
                            var ct = f.GetProperty("contentType").GetString()!;
                            var name = f.GetProperty("fileName").ValueKind == JsonValueKind.String ? f.GetProperty("fileName").GetString() : null;
                            var len = f.GetProperty("contentLength").ValueKind == JsonValueKind.Number ? (long?)f.GetProperty("contentLength").GetInt64() : null;
                            var faultTcs = new TaskCompletionSource<Problem>(TaskCreationOptions.RunContinuationsAsynchronously);
                            _heldFaults[op] = faultTcs;
                            _downloads.Enqueue(() => new TransferFile(new ChunkStream(len, chunks, faultTcs.Task), ct, name));
                        }
                        else if (action == "fail")
                        {
                            var p = ReadProblem(step.GetProperty("problem"));
                            if (_heldFaults.Remove(op, out var heldFault))
                            {
                                _ = heldFault.TrySetResult(p);
                            }
                            else
                            {
                                if (!_failures.TryGetValue(op, out var q))
                                {
                                    q = new Queue<Problem>();
                                    _failures[op] = q;
                                }

                                q.Enqueue(p);
                            }
                        }
                        else if (action == "return")
                        {
                            if (!_returns.TryGetValue(op, out var q))
                            {
                                q = new Queue<long>();
                                _returns[op] = q;
                            }

                            q.Enqueue(step.GetProperty("value").GetProperty("count").GetInt64());
                        }
                        else if (action == "expect-files")
                        {
                            long? reqCount = step.TryGetProperty("request", out var req)
                                ? req.GetProperty("count").GetInt64()
                                : null;
                            var list = new List<(string, string?, long?, byte[])>();
                            foreach (var f in step.GetProperty("files").EnumerateArray())
                            {
                                list.Add((
                                    f.GetProperty("contentType").GetString()!,
                                    f.GetProperty("fileName").ValueKind == JsonValueKind.String ? f.GetProperty("fileName").GetString() : null,
                                    f.GetProperty("contentLength").ValueKind == JsonValueKind.Number ? (long?)f.GetProperty("contentLength").GetInt64() : null,
                                    Convert.FromBase64String(f.GetProperty("data").GetString()!)
                                ));
                            }

                            _expected[op] = (reqCount, list);
                        }
                        else if (action == "expect-not-called")
                        {
                            if (_calls.GetValueOrDefault(op) != 0)
                            {
                                failures.Add(scenarioId + ": " + op + " was called unexpectedly");
                            }
                        }
                    }

                    public override Task<Contracts.Desk.Tick> AttachAsync(
                        Contracts.Desk.Link request,
                        IAsyncEnumerable<TransferFile> files,
                        OperationCall callContext,
                        CancellationToken cancellationToken
                    ) => HandleUploadAsync("v1/files/attach", null, files, cancellationToken);

                    public override Task<TransferFile> ExportAsync(
                        Contracts.Desk.Tick request,
                        OperationCall callContext,
                        CancellationToken cancellationToken
                    ) => Task.FromResult(NextDownload("v1/files/export"));

                    public override Task<TransferFile> GetAsync(
                        Guid id,
                        OperationCall callContext,
                        CancellationToken cancellationToken
                    ) => Task.FromResult(NextDownload("v1/files/get/{id}"));

                    public override Task<Contracts.Desk.Tick> ImportAsync(
                        IAsyncEnumerable<TransferFile> files,
                        OperationCall callContext,
                        CancellationToken cancellationToken
                    ) => HandleUploadAsync("v1/files/import", null, files, cancellationToken);

                    public override Task<TransferFile> SealedAsync(
                        OperationCall callContext,
                        CancellationToken cancellationToken
                    ) => Task.FromResult(NextDownload("v1/files/sealed"));

                    public override Task<TransferFile> SharedAsync(
                        string token,
                        OperationCall callContext,
                        CancellationToken cancellationToken
                    ) => Task.FromResult(NextDownload("v1/files/shared/{token}"));

                    public override Task<Contracts.Desk.Tick> UploadAsync(
                        Guid id,
                        Contracts.Desk.Tick request,
                        IAsyncEnumerable<TransferFile> files,
                        OperationCall callContext,
                        CancellationToken cancellationToken
                    ) => HandleUploadAsync("v1/files/upload/{id}", request.Count, files, cancellationToken);

                    private TransferFile NextDownload(string op)
                    {
                        _calls[op] = _calls.GetValueOrDefault(op) + 1;
                        return _downloads.Dequeue()();
                    }

                    private async Task<Contracts.Desk.Tick> HandleUploadAsync(
                        string op,
                        long? requestCount,
                        IAsyncEnumerable<TransferFile> files,
                        CancellationToken cancellationToken
                    )
                    {
                        _calls[op] = _calls.GetValueOrDefault(op) + 1;
                        var readCt = HoldUpload ? CancellationToken.None : cancellationToken;
                        if (HoldUpload)
                        {
                            EnteredUpload.TrySetResult();
                            await ReleaseUpload.Task.WaitAsync(TimeSpan.FromSeconds(5)).ConfigureAwait(false);
                        }

                        if (_failures.TryGetValue(op, out var fq) && fq.Count > 0)
                        {
                            throw new ProblemException(fq.Dequeue());
                        }

                        if (_scenarioId == "file-upload-handler-returns-early")
                        {
                            var earlyCount = _returns.TryGetValue(op, out var eq) && eq.Count > 0 ? eq.Dequeue() : 0;
                            return new Contracts.Desk.Tick { Count = earlyCount };
                        }

                        var actual = new List<(string Ct, string? Name, long? Len, byte[] Data)>();
                        var failed = false;
                        try
                        {
                            await foreach (var file in files.WithCancellation(readCt).ConfigureAwait(false))
                            {
                                using var ms = new MemoryStream();
                                var buf = new byte[4096];
                                try
                                {
                                    int n;
                                    while ((n = await file.Stream.ReadAsync(buf, readCt).ConfigureAwait(false)) > 0)
                                    {
                                        ms.Write(buf, 0, n);
                                    }
                                }
                                finally
                                {
                                    actual.Add((file.ContentType, file.FileName, DeclaredLength(file.Stream), ms.ToArray()));
                                }
                            }
                        }
                        catch (Exception)
                        {
                            failed = true;
                            Uploaded.TrySetResult((actual, true));
                            throw;
                        }

                        Uploaded.TrySetResult((actual, failed));

                        if (_expected.TryGetValue(op, out var exp))
                        {
                            if (exp.RequestCount is not null && exp.RequestCount != requestCount)
                            {
                                _failuresOut?.Add(_scenarioId + ": request count mismatch");
                            }

                            if (exp.Files.Count != actual.Count)
                            {
                                _failuresOut?.Add(_scenarioId + ": file count mismatch");
                            }
                            else
                            {
                                for (var i = 0; i < exp.Files.Count; i++)
                                {
                                    if (exp.Files[i].Ct != actual[i].Ct
                                        || exp.Files[i].Name != actual[i].Name
                                        || exp.Files[i].Len != actual[i].Len
                                        || !exp.Files[i].Data.AsSpan().SequenceEqual(actual[i].Data))
                                    {
                                        _failuresOut?.Add(_scenarioId + ": file " + i + " mismatch");
                                    }
                                }
                            }
                        }

                        var count = _returns.TryGetValue(op, out var rq) && rq.Count > 0 ? rq.Dequeue() : 0;
                        return new Contracts.Desk.Tick { Count = count };
                    }

                    private static Problem ReadProblem(JsonElement p) =>
                        new(
                            p.TryGetProperty("detail", out var d) ? d.GetString() : null,
                            [],
                            p.GetProperty("status").GetInt32(),
                            p.GetProperty("title").GetString()!,
                            p.GetProperty("type").GetString()!
                        );

                    private static byte[][] ReadChunks(JsonElement f) =>
                        f.GetProperty("chunks").EnumerateArray()
                            .Select(c => Convert.FromBase64String(c.GetString()!))
                            .ToArray();
                }
            }
        }
        """;

    private static readonly Lazy<(Assembly? Assembly, IReadOnlyList<string> Problems)> Loaded = new(
        () =>
            S2Compiler.Load(Workspace.GenerateServices(Catalog, NAMESPACE), RUNNER)
    );

    [Test]
    public async Task FileUploadMessageOverOperationLimit_LimitsJson()
    {
        var (assembly, problems) = Loaded.Value;
        Expect.That(assembly is not null, string.Join("\n", problems.Take(20)));
        var bytes = await File.ReadAllBytesAsync(
                Path.Combine(SpecLocator.Find(), "conformance", "scenarios", "limits.json")
            )
            .ConfigureAwait(false);
        using var doc = JsonDocument.Parse(bytes);
        var scenario = doc
            .RootElement.GetProperty("scenarios"u8)
            .EnumerateArray()
            .Single(s =>
                s.GetProperty("id"u8).GetString() == "file-upload-message-over-the-operation-limit"
            );
        var headerHex = scenario
            .GetProperty("steps"u8)
            .EnumerateArray()
            .First(s =>
                s.TryGetProperty("frameHex"u8, out _)
                && s.GetProperty("transports"u8)
                    .EnumerateArray()
                    .Any(t => t.GetString() == "webtransport")
            )
            .GetProperty("frameHex"u8)
            .GetString()!;

        using var bound = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var method = assembly!
            .GetType(NAMESPACE + ".FileScenarioRunner")!
            .GetMethod("RunOversizedUploadAsync", BindingFlags.NonPublic | BindingFlags.Static)!;
        var failures = await (
            (Task<IReadOnlyList<string>>)method.Invoke(null, [headerHex, bound.Token])!
        ).ConfigureAwait(false);
        Expect.That(failures.Count == 0, string.Join("\n", failures));
    }

    /// <summary>
    /// OT-SES-328: a server built with the file message limit at its floor (98,304 bytes) refuses, from its header, a
    /// file-upload MESSAGE of 98,305 bytes with PROBLEM 413 and a stop of the client's sending (too-large), through the
    /// generated dispatcher. The constant (4 MiB) would accept that frame, so the test fails without the configured limit.
    /// </summary>
    [Test]
    public async Task OtSes328_ALoweredFileMessageLimitRefusesAnUploadChunkThroughTheGeneratedDispatch()
    {
        var (assembly, problems) = Loaded.Value;
        Expect.That(assembly is not null, string.Join("\n", problems.Take(20)));
        using var bound = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var method = assembly!
            .GetType(NAMESPACE + ".FileScenarioRunner")!
            .GetMethod("RunLoweredUploadLimitAsync", BindingFlags.NonPublic | BindingFlags.Static)!;
        var failures = await (
            (Task<IReadOnlyList<string>>)method.Invoke(null, [bound.Token])!
        ).ConfigureAwait(false);
        Expect.That(failures.Count == 0, string.Join("\n", failures));
    }

    [Test]
    [Arguments("file-download-session")]
    [Arguments("file-download-with-a-request")]
    [Arguments("file-download-empty-file")]
    [Arguments("file-download-fails-after-the-head")]
    [Arguments("file-download-descriptor-broken-before-the-head")]
    [Arguments("file-download-descriptor-broken-after-the-head")]
    [Arguments("file-download-client-refuses-a-chunk-before-the-head")]
    [Arguments("file-download-client-refuses-bytes-past-the-length")]
    [Arguments("file-download-client-refuses-an-unlisted-media-type")]
    [Arguments("file-upload-session")]
    [Arguments("file-upload-empty-file-without-a-request")]
    [Arguments("file-upload-at-the-limits")]
    [Arguments("file-upload-refuses-order-count-and-type")]
    [Arguments("file-upload-refuses-names-lengths-and-empty-chunks")]
    [Arguments("file-upload-refuses-over-the-byte-limits")]
    [Arguments("file-upload-request-refused-before-the-files")]
    [Arguments("file-upload-handler-returns-early")]
    [Arguments("file-download-anonymous-session")]
    [Arguments("file-upload-declared-total-at-the-limit")]
    [Arguments("file-download-client-refuses-framing-faults")]
    [Arguments("file-download-unknown-length-over-max-bytes")]
    [Arguments("file-download-client-refuses-a-file-name")]
    [Arguments("file-upload-chunk-past-both-limits-is-file-too-long")]
    [Arguments("file-upload-short-last-file-below-min-files-is-file-too-short")]
    [Arguments("file-upload-handler-fails-early")]
    [Arguments("file-upload-client-fails-on-first-head-opens-nothing")]
    [Arguments("file-upload-client-fails-on-first-head-negative-length")]
    [Arguments("file-upload-client-fails-on-first-head-media-type")]
    [Arguments("file-upload-client-fails-on-first-head-fault-order")]
    [Arguments("file-upload-client-fails-on-request-before-first-head")]
    [Arguments("file-upload-client-fails-short-of-content-length")]
    [Arguments("file-upload-client-fails-past-content-length")]
    [Arguments("file-upload-client-fails-inside-the-files-resets-cancel")]
    [Arguments("file-upload-data-before-the-request")]
    public async Task SharedFileScenario_OperationsJson(string id)
    {
        var (assembly, problems) = Loaded.Value;
        Expect.That(assembly is not null, string.Join("\n", problems.Take(20)));
        var bytes = await File.ReadAllBytesAsync(
                Path.Combine(SpecLocator.Find(), "conformance", "scenarios", "operations.json")
            )
            .ConfigureAwait(false);
        using var doc = JsonDocument.Parse(bytes);
        var scenario = doc
            .RootElement.GetProperty("scenarios"u8)
            .EnumerateArray()
            .Single(s => s.GetProperty("id"u8).GetString() == id)
            .GetRawText();

        using var bound = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var method = assembly!
            .GetType(NAMESPACE + ".FileScenarioRunner")!
            .GetMethod("RunOperationsScenarioAsync", BindingFlags.NonPublic | BindingFlags.Static)!;
        var failures = await (
            (Task<IReadOnlyList<string>>)method.Invoke(null, [scenario, bound.Token])!
        ).ConfigureAwait(false);
        Expect.That(failures.Count == 0, string.Join("\n", failures));
    }

    [Test]
    [Arguments("ws-client-close-cuts-an-upload")]
    [Arguments("ws-close-after-a-whole-download-returns-the-file")]
    [Arguments("ws-close-cuts-a-download")]
    public async Task SharedFileScenario_WebSocketClose(string id)
    {
        var (assembly, problems) = Loaded.Value;
        Expect.That(assembly is not null, string.Join("\n", problems.Take(20)));
        using var bound = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var method = assembly!
            .GetType(NAMESPACE + ".FileScenarioRunner")!
            .GetMethod("RunWebSocketFileCloseAsync", BindingFlags.NonPublic | BindingFlags.Static)!;
        var failures = await (
            (Task<IReadOnlyList<string>>)method.Invoke(null, [id, bound.Token])!
        ).ConfigureAwait(false);
        Expect.That(failures.Count == 0, string.Join("\n", failures));
    }
}
