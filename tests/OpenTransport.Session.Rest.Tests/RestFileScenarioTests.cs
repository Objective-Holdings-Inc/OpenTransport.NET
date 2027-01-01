// Copyright (c) 2026 Objective Holdings Inc.
// SPDX-License-Identifier: LicenseRef-Objective-Holdings-SAL-1.0
// Source-available, not open source. Use is subject to LICENSE.md in the repository root.
using System;
using System.Buffers;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Primitives;
using OpenTransport.Serialization;
using OpenTransport.Session;
using OpenTransport.Session.Tests;
using TUnit.Core;

namespace OpenTransport.Session.Rest.Tests;

/// <summary>
/// Executes the shared <c>conformance/scenarios/rest.json</c> file-transfer scenarios: the in-process ones
/// here, and the expiry and revocation ones in <c>RestFileScenarioTests.Expiry.cs</c>.
/// </summary>
internal sealed partial class RestFileScenarioTests
{
    private static readonly ObjectShape TickShape = new("count");

    private static WireReason ReadTick(
        SessionCodecKind codec,
        ReadOnlySpan<byte> payload,
        out long count
    )
    {
        count = 0;
        if (codec == SessionCodecKind.MessagePack)
        {
            var reader = new MessagePackReader(payload);
            var r = reader.ReadObjectBegin(TickShape);
            if (r != WireReason.None)
            {
                return r;
            }

            r = reader.ReadInt64(out count);
            if (r != WireReason.None)
            {
                return r;
            }

            reader.EndContainer();
            return reader.Finish();
        }

        var json = new JsonReader(payload);
        var reason = json.ReadObjectBegin();
        if (reason != WireReason.None)
        {
            return reason;
        }

        reason = json.ReadMemberName(TickShape, 0);
        if (reason != WireReason.None)
        {
            return reason;
        }

        reason = json.ReadInt64(out count);
        if (reason != WireReason.None)
        {
            return reason;
        }

        reason = json.ReadObjectEnd(TickShape);
        return reason != WireReason.None ? reason : json.Finish();
    }

    [Test]
    [Arguments("rest-file-download-get")]
    [Arguments("rest-file-download-post")]
    [Arguments("rest-file-download-unknown-length-and-no-name")]
    [Arguments("rest-file-download-range-is-ignored")]
    [Arguments("rest-file-download-accept")]
    [Arguments("rest-file-download-problems-carry-the-headers")]
    [Arguments("rest-file-download-anonymous-token")]
    [Arguments("rest-file-download-empty-roles-denies")]
    [Arguments("rest-file-download-query-refused")]
    [Arguments("rest-file-download-broken-before-the-status")]
    [Arguments("rest-file-download-aborted-on-a-fault")]
    [Arguments("rest-file-download-cors")]
    [Arguments("rest-file-download-name-outside-ascii")]
    [Arguments("rest-file-upload")]
    [Arguments("rest-file-upload-refusals")]
    [Arguments("rest-file-upload-raw")]
    [Arguments("rest-file-upload-raw-without-name-or-length")]
    [Arguments("rest-file-upload-raw-refusals")]
    [Arguments("rest-file-upload-raw-cors")]
    [Arguments("rest-file-upload-one-file-with-a-request")]
    [Arguments("rest-file-upload-request-part-refusals")]
    [Arguments("rest-file-upload-request-part-with-a-filename")]
    [Arguments("rest-file-upload-space-before-the-colon")]
    [Arguments("rest-file-upload-unknown-disposition-parameter")]
    [Arguments("rest-file-upload-unquoted-parameters")]
    [Arguments("rest-file-upload-part-headers")]
    [Arguments("rest-file-upload-boundary-refusals")]
    [Arguments("rest-file-upload-encodings")]
    [Arguments("rest-file-upload-ambiguous-part-headers")]
    [Arguments("rest-file-upload-folded-part-header")]
    [Arguments("rest-file-upload-name-that-is-not-utf-8")]
    [Arguments("rest-file-upload-multipart-at-the-limits")]
    [Arguments("rest-file-upload-multipart-over-the-limits")]
    public async Task SharedFileScenario(string id)
    {
        await using var host = await FileScenarioHost.StartAsync().ConfigureAwait(false);
        var bytes = await File.ReadAllBytesAsync(
                Path.Combine(SpecLocator.Find(), "conformance", "scenarios", "rest.json")
            )
            .ConfigureAwait(false);
        using var document = JsonDocument.Parse(bytes);
        var steps = document
            .RootElement.GetProperty("scenarios")
            .EnumerateArray()
            .Single(scenario => scenario.GetProperty("id").GetString() == id)
            .GetProperty("steps")
            .EnumerateArray()
            .ToList();

        Task<RestFileAnswer>? pendingClient = null;
        RestFileAnswer? lastAnswer = null;
        for (var i = 0; i < steps.Count; i++)
        {
            var step = steps[i];
            var actor = step.GetProperty("actor").GetString();
            if (actor == "app")
            {
                await host.State.ApplyAppStepAsync(step).ConfigureAwait(false);
            }
            else if (actor == "client")
            {
                var http = step.GetProperty("http");
                var nextIsAbort =
                    i + 1 < steps.Count
                    && steps[i + 1].TryGetProperty("httpResponse", out var nextResponse)
                    && nextResponse.TryGetProperty("aborted", out var abortedProp)
                    && abortedProp.GetBoolean();
                var nextIsAppWait =
                    i + 1 < steps.Count
                    && steps[i + 1].GetProperty("actor").GetString() == "app"
                    && steps[i + 1].GetProperty("do").GetString() == "expect-held";

                if (nextIsAppWait)
                {
                    pendingClient = SendAsync(host.Client, http, expectAbort: true);
                }
                else if (nextIsAbort)
                {
                    lastAnswer = await SendAsync(host.Client, http, expectAbort: true)
                        .ConfigureAwait(false);
                }
                else
                {
                    lastAnswer = await SendViaServerAsync(host.Server, http).ConfigureAwait(false);
                }
            }
            else if (actor == "server")
            {
                if (pendingClient is not null)
                {
                    lastAnswer = await pendingClient
                        .WaitAsync(TimeSpan.FromSeconds(5))
                        .ConfigureAwait(false);
                    pendingClient = null;
                }

                Expect.That(lastAnswer is not null, $"{id}: response without request");
                ExpectResponse(step.GetProperty("httpResponse"), lastAnswer!.Value, id);
            }
        }
    }

    private static async Task<RestFileAnswer> SendViaServerAsync(
        TestServer server,
        JsonElement http
    )
    {
        var target = http.GetProperty("target").GetString()!;
        var queryIndex = target.IndexOf('?', StringComparison.Ordinal);
        var pathPart = queryIndex >= 0 ? target[..queryIndex] : target;
        var queryPart = queryIndex >= 0 ? target[queryIndex..] : string.Empty;

        var context = await server
            .SendAsync(ctx =>
            {
                ctx.Request.Method = http.GetProperty("method").GetString()!;
                ctx.Request.Path = string.Join(
                    "%2F",
                    pathPart.Split("%2F").Select(Uri.UnescapeDataString)
                );
                if (queryPart.Length > 0)
                {
                    ctx.Request.QueryString = new QueryString(queryPart);
                }

                ctx.Features.Get<IHttpRequestFeature>()!.RawTarget = target;
                if (http.TryGetProperty("principal", out var principal))
                {
                    ctx.Request.Headers.Authorization =
                        "Bearer " + RestHttp.Token(principal.GetString()!);
                }

                if (http.TryGetProperty("headers", out var headers))
                {
                    foreach (var header in headers.EnumerateObject())
                    {
                        ctx.Request.Headers[header.Name] =
                            header.Value.ValueKind == JsonValueKind.Array
                                ? new StringValues(
                                    header
                                        .Value.EnumerateArray()
                                        .Select(static item => item.GetString())
                                        .ToArray()
                                )
                                : new StringValues(header.Value.GetString());
                    }
                }

                if (http.TryGetProperty("body", out var body))
                {
                    var ct = ctx.Request.ContentType;
                    var bodyBytes = EncodeBody(body, ref ct);
                    ctx.Request.ContentType = ct;
                    ctx.Request.Body = new MemoryStream(bodyBytes);
                    if (
                        !http.TryGetProperty("unknownLength", out var unknownLength)
                        || !unknownLength.GetBoolean()
                    )
                    {
                        ctx.Request.ContentLength = bodyBytes.Length;
                    }
                }
            })
            .ConfigureAwait(false);

        if (context.Response.Body.CanSeek)
        {
            context.Response.Body.Position = 0;
        }

        using var memory = new MemoryStream();
        await context.Response.Body.CopyToAsync(memory).ConfigureAwait(false);
        var collected = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var header in context.Response.Headers)
        {
            collected[header.Key] = string.Join(", ", header.Value.ToArray());
        }

        return new RestFileAnswer(context.Response.StatusCode, collected, memory.ToArray(), false);
    }

    private static async Task<RestFileAnswer> SendAsync(
        HttpClient client,
        JsonElement http,
        bool expectAbort
    )
    {
        var method = http.GetProperty("method").GetString()!;
        var target = http.GetProperty("target").GetString()!;
        using var request = new HttpRequestMessage(new HttpMethod(method), target);
        if (http.TryGetProperty("principal", out var principal))
        {
            request.Headers.TryAddWithoutValidation(
                "Authorization",
                "Bearer " + RestHttp.Token(principal.GetString()!)
            );
        }

        string? contentType = null;
        if (http.TryGetProperty("headers", out var headers))
        {
            foreach (var header in headers.EnumerateObject())
            {
                if (string.Equals(header.Name, "content-type", StringComparison.OrdinalIgnoreCase))
                {
                    contentType = header.Value.GetString();
                    continue;
                }

                if (header.Value.ValueKind == JsonValueKind.Array)
                {
                    request.Headers.TryAddWithoutValidation(
                        header.Name,
                        header.Value.EnumerateArray().Select(static item => item.GetString()!)
                    );
                }
                else
                {
                    request.Headers.TryAddWithoutValidation(header.Name, header.Value.GetString());
                }
            }
        }

        if (http.TryGetProperty("body", out var body))
        {
            var bodyBytes = EncodeBody(body, ref contentType);
            var content = new ByteArrayContent(bodyBytes);
            if (contentType is not null)
            {
                content.Headers.ContentType = MediaTypeHeaderValue.Parse(contentType);
            }

            request.Content = content;
        }

        var option = expectAbort
            ? HttpCompletionOption.ResponseHeadersRead
            : HttpCompletionOption.ResponseContentRead;
        using var response = await client.SendAsync(request, option).ConfigureAwait(false);
        var collected = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var header in response.Headers)
        {
            collected[header.Key] = string.Join(", ", header.Value);
        }

        foreach (var header in response.Content.Headers)
        {
            collected[header.Key] = string.Join(", ", header.Value);
        }

        var aborted = false;
        byte[] bytes = [];
        try
        {
            bytes = await response.Content.ReadAsByteArrayAsync().ConfigureAwait(false);
        }
        catch (HttpRequestException)
        {
            aborted = true;
        }
        catch (IOException)
        {
            aborted = true;
        }
        catch (OperationCanceledException)
        {
            aborted = true;
        }

        return new RestFileAnswer((int)response.StatusCode, collected, bytes, aborted);
    }

    /// <summary>
    /// The compact UTF-8 text of a scenario value. The scenario files are indented, but the wire form has no
    /// insignificant whitespace anywhere (JsonReader refuses it as a syntax fault), so the bytes sent are compact.
    /// </summary>
    internal static byte[] CompactJson(JsonElement value)
    {
        using var stream = new MemoryStream();
        using (
            var writer = new Utf8JsonWriter(
                stream,
                new JsonWriterOptions { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping }
            )
        )
        {
            value.WriteTo(writer);
        }

        return stream.ToArray();
    }

    private static byte[] EncodeBody(JsonElement body, ref string? contentType)
    {
        if (body.TryGetProperty("value", out var value))
        {
            return CompactJson(value);
        }

        if (body.TryGetProperty("hex", out var hex))
        {
            return Convert.FromHexString(hex.GetString()!);
        }

        if (body.TryGetProperty("runs", out var runs))
        {
            using var stream = new MemoryStream();
            foreach (var run in runs.EnumerateArray())
            {
                var unit = Convert.FromHexString(run.GetProperty("hex").GetString()!);
                var count = run.GetProperty("count").GetInt32();
                for (var i = 0; i < count; i++)
                {
                    stream.Write(unit, 0, unit.Length);
                }
            }

            return stream.ToArray();
        }

        if (body.TryGetProperty("parts", out var parts))
        {
            const string Boundary = "ot-boundary";
            if (
                string.Equals(
                    contentType,
                    "multipart/form-data",
                    StringComparison.OrdinalIgnoreCase
                )
            )
            {
                contentType = "multipart/form-data; boundary=" + Boundary;
            }

            using var stream = new MemoryStream();
            void WriteAscii(string text)
            {
                var ascii = Encoding.ASCII.GetBytes(text);
                stream.Write(ascii, 0, ascii.Length);
            }

            foreach (var part in parts.EnumerateArray())
            {
                WriteAscii("--" + Boundary + "\r\n");
                var name = part.GetProperty("name").GetString()!;
                WriteAscii($"Content-Disposition: form-data; name=\"{name}\"");
                if (
                    part.TryGetProperty("fileName", out var fileName)
                    && fileName.ValueKind == JsonValueKind.String
                )
                {
                    WriteAscii("; filename=\"");
                    var escaped = Encoding.UTF8.GetBytes(
                        fileName.GetString()!.Replace("\"", "%22", StringComparison.Ordinal)
                    );
                    stream.Write(escaped, 0, escaped.Length);
                    WriteAscii("\"");
                }

                WriteAscii("\r\n");
                string? partContentType =
                    part.TryGetProperty("contentType", out var partCt)
                    && partCt.ValueKind == JsonValueKind.String
                        ? partCt.GetString()
                        : null;
                if (partContentType is not null)
                {
                    WriteAscii("Content-Type: " + partContentType + "\r\n");
                }

                WriteAscii("\r\n");
                byte[] payload;
                if (part.TryGetProperty("value", out var partValue))
                {
                    payload =
                        string.Equals(
                            partContentType,
                            RestEndpointRuntime.MessagePack,
                            StringComparison.OrdinalIgnoreCase
                        ) && partValue.TryGetProperty("count", out var countProp)
                            ? Wires.Tick(SessionCodecKind.MessagePack, countProp.GetInt64())
                            : CompactJson(partValue);
                }
                else
                {
                    payload = Convert.FromBase64String(part.GetProperty("data").GetString()!);
                }

                stream.Write(payload, 0, payload.Length);
                WriteAscii("\r\n");
            }

            WriteAscii("--" + Boundary + "--\r\n");
            return stream.ToArray();
        }

        var writer = new ArrayBufferWriter<byte>();
        foreach (var frame in body.GetProperty("frames").EnumerateArray())
        {
            var type = frame.GetProperty("type").GetString();
            if (type == "end")
            {
                FrameCodec.Write(writer, SessionFrame.End);
            }
            else if (type == "message")
            {
                var payload = CompactJson(frame.GetProperty("value"));
                FrameCodec.Write(writer, new SessionFrame(FrameType.Message, payload));
            }
            else
            {
                throw new InvalidOperationException("unexpected scenario frame type: " + type);
            }
        }

        return writer.WrittenMemory.ToArray();
    }

    private static void ExpectResponse(JsonElement expected, RestFileAnswer answer, string id)
    {
        var status = expected.GetProperty("status").GetInt32();
        Expect.That(answer.Status == status, $"{id}: status {answer.Status}, expected {status}");
        if (expected.TryGetProperty("headers", out var headers))
        {
            foreach (var header in headers.EnumerateObject())
            {
                var actual = answer.Header(header.Name);
                Expect.That(
                    actual == header.Value.GetString(),
                    $"{id}: {header.Name}: '{actual}', expected '{header.Value.GetString()}'"
                );
            }
        }

        if (expected.TryGetProperty("absentHeaders", out var absent))
        {
            foreach (var name in absent.EnumerateArray())
            {
                var headerName = name.GetString()!;
                Expect.That(
                    answer.Header(headerName) is null,
                    $"{id}: expected header {headerName} to be absent, got '{answer.Header(headerName)}'"
                );
            }
        }

        if (expected.TryGetProperty("aborted", out var abortedProp) && abortedProp.GetBoolean())
        {
            Expect.That(answer.Aborted, $"{id}: expected response to abort");
            return;
        }

        if (!expected.TryGetProperty("body", out var body))
        {
            return;
        }

        if (body.TryGetProperty("hex", out var hex))
        {
            var wantedBytes = Convert.FromHexString(hex.GetString()!);
            Expect.That(
                answer.Body.AsSpan().SequenceEqual(wantedBytes),
                $"{id}: body hex mismatch: got {Convert.ToHexString(answer.Body)}"
            );
            return;
        }

        if (body.TryGetProperty("value", out var value))
        {
            using var actual = JsonDocument.Parse(answer.Body);
            Expect.That(
                JsonElement.DeepEquals(value, actual.RootElement),
                $"{id}: body mismatch: {Encoding.UTF8.GetString(answer.Body)}"
            );
            return;
        }

        var wanted = body.GetProperty("problem");
        var problem = RestHttp.ReadProblem(answer.Body);
        Expect.That(
            problem.Status == wanted.GetProperty("status").GetInt32(),
            $"{id}: problem status {problem.Status}"
        );
        Expect.That(
            problem.Title == wanted.GetProperty("title").GetString(),
            $"{id}: problem title {problem.Title}"
        );
        if (wanted.TryGetProperty("detail", out var detail))
        {
            Expect.That(
                problem.Detail == detail.GetString(),
                $"{id}: problem detail {problem.Detail}"
            );
        }

        if (wanted.TryGetProperty("type", out var type))
        {
            Expect.That(problem.Type == type.GetString(), $"{id}: problem type {problem.Type}");
        }
    }

    private readonly struct RestFileAnswer(
        int status,
        IReadOnlyDictionary<string, string> headers,
        byte[] body,
        bool aborted
    )
    {
        internal int Status { get; } = status;

        internal byte[] Body { get; } = body;

        internal bool Aborted { get; } = aborted;

        internal string? Header(string name) =>
            headers.TryGetValue(name, out var value) ? value : null;
    }

    private sealed class FileScenarioHost : IAsyncDisposable
    {
        private readonly WebApplication _app;

        private FileScenarioHost(
            WebApplication app,
            HttpClient client,
            TestServer server,
            FileScenarioState state
        )
        {
            _app = app;
            Client = client;
            Server = server;
            State = state;
        }

        internal HttpClient Client { get; }

        internal TestServer Server { get; }

        internal FileScenarioState State { get; }

        internal static async Task<FileScenarioHost> StartAsync()
        {
            var builder = WebApplication.CreateBuilder();
            builder.Services.AddOpenTransportRest();
            builder.Services.AddCors(options =>
                options.AddDefaultPolicy(policy => policy.WithOrigins("https://app.example"))
            );
            builder.WebHost.UseTestServer();
            builder.Logging.ClearProviders();
            var app = builder.Build();
            var state = new FileScenarioState();
            var host = RestHost.Start(new RestHostOptions(new RestValidator()));

            MapDownload(
                app,
                host,
                state,
                "GET",
                "v1/files/get/{id}",
                new OperationDescriptor(
                    "v1/files/get/{id}",
                    CallShape.FileDownload,
                    [new ParameterSlot("id", SlotKind.Uuid)],
                    ["member"],
                    problems: [404],
                    file: FileContract.ForDownload(["application/pdf", "image/png"], maxBytes: 1024)
                )
            );
            MapDownload(
                app,
                host,
                state,
                "POST",
                "v1/files/export",
                new OperationDescriptor(
                    "v1/files/export",
                    CallShape.FileDownload,
                    [],
                    ["member"],
                    file: FileContract.ForDownload(
                        ["application/pdf", "text/csv"],
                        maxBytes: 1_048_576
                    )
                )
            );
            MapDownload(
                app,
                host,
                state,
                "GET",
                "v1/files/shared/{token}",
                new OperationDescriptor(
                    "v1/files/shared/{token}",
                    CallShape.FileDownload,
                    [new ParameterSlot("token", SlotKind.String)],
                    roles: null,
                    problems: [404],
                    file: FileContract.ForDownload(["application/pdf"], maxBytes: 1024)
                )
            );
            MapDownload(
                app,
                host,
                state,
                "GET",
                "v1/files/sealed",
                new OperationDescriptor(
                    "v1/files/sealed",
                    CallShape.FileDownload,
                    [],
                    roles: [],
                    file: FileContract.ForDownload(["application/pdf"], maxBytes: 1024)
                )
            );
            MapUpload(
                app,
                host,
                state,
                "v1/files/upload/{id}",
                new OperationDescriptor(
                    "v1/files/upload/{id}",
                    CallShape.FileUpload,
                    [new ParameterSlot("id", SlotKind.Uuid)],
                    ["member"],
                    problems: [400, 413],
                    file: FileContract.ForUpload(
                        ["application/pdf", "text/plain"],
                        maxFileBytes: 8,
                        maxTotalBytes: 12,
                        minFiles: 2,
                        maxFiles: 2
                    )
                ),
                expectsRequest: true
            );
            MapUpload(
                app,
                host,
                state,
                "v1/files/import",
                new OperationDescriptor(
                    "v1/files/import",
                    CallShape.FileUpload,
                    [],
                    ["member"],
                    problems: [400, 413],
                    file: FileContract.ForUpload(
                        ["application/pdf", "text/plain"],
                        maxFileBytes: 8,
                        maxTotalBytes: 12,
                        minFiles: 1,
                        maxFiles: 2
                    )
                ),
                expectsRequest: false
            );
            MapUpload(
                app,
                host,
                state,
                "v1/files/drop",
                new OperationDescriptor(
                    "v1/files/drop",
                    CallShape.FileUpload,
                    [],
                    ["member"],
                    problems: [400, 413],
                    file: FileContract.ForUpload(
                        ["application/pdf", "text/plain"],
                        maxFileBytes: 8,
                        maxTotalBytes: 8,
                        minFiles: 1,
                        maxFiles: 1
                    )
                ),
                expectsRequest: false
            );
            MapUpload(
                app,
                host,
                state,
                "v1/files/stamp",
                new OperationDescriptor(
                    "v1/files/stamp",
                    CallShape.FileUpload,
                    [],
                    ["member"],
                    problems: [400, 413],
                    file: FileContract.ForUpload(
                        ["application/pdf", "text/plain"],
                        maxFileBytes: 8,
                        maxTotalBytes: 8,
                        minFiles: 1,
                        maxFiles: 1
                    )
                ),
                expectsRequest: true
            );

            app.MapOpenTransportRestFallback();
            await app.StartAsync().ConfigureAwait(false);
            return new FileScenarioHost(app, app.GetTestClient(), app.GetTestServer(), state);
        }

        public async ValueTask DisposeAsync()
        {
            Client.Dispose();
            await _app.DisposeAsync().ConfigureAwait(false);
        }

        private static void MapDownload(
            WebApplication app,
            RestHost host,
            FileScenarioState state,
            string method,
            string template,
            OperationDescriptor descriptor
        )
        {
            state.Register(template);
            app.MapOpenTransportRest(
                new RestOperation(
                    method,
                    template,
                    descriptor,
                    (invocation, _) =>
                    {
                        state.RecordCall(template);
                        if (state.TryTakeFailure(template, out var problem))
                        {
                            invocation.CompleteProblem(problem!);
                            return ValueTask.CompletedTask;
                        }

                        var result = state.TakeDownload(template);
                        invocation.CompleteFileDownload(result);
                        return ValueTask.CompletedTask;
                    }
                ),
                host
            );
        }

        private static void MapUpload(
            WebApplication app,
            RestHost host,
            FileScenarioState state,
            string template,
            OperationDescriptor descriptor,
            bool expectsRequest
        )
        {
            state.Register(template);
            var contract = descriptor.File!;
            // Mirrors ServerDispatchEmitter.RestFileUpload (FileUploadBody items): the form check, the request,
            // Parts and OnEnd in Parts, so rest-file-upload / rest-file-upload-refusals exercise that mapping.
            var isRaw = !expectsRequest && contract.MaxFiles == 1;
            app.MapOpenTransportRest(
                new RestOperation(
                    "POST",
                    template,
                    descriptor,
                    async (invocation, ct) =>
                    {
                        var frameEnumerator = invocation.RequestFrames.GetAsyncEnumerator(ct);
                        var incomingFault = false;
                        async ValueTask<bool> NextItemAsync()
                        {
                            try
                            {
                                return await frameEnumerator.MoveNextAsync().ConfigureAwait(false);
                            }
                            catch (ProblemException ex)
                            {
                                incomingFault = true;
                                invocation.CompleteProtocolProblem(ex.Problem);
                                throw;
                            }
                        }

                        try
                        {
                            // OT-SES-814: the catalog fixes the form (raw: no request and one file).
                            var single = contract.MaxFiles == 1;
                            var raw = !expectsRequest && single;
                            if (
                                !await NextItemAsync().ConfigureAwait(false)
                                || frameEnumerator.Current.Span[0] != (byte)FrameType.Open
                                || frameEnumerator.Current.Span[1] != (raw ? 0 : 1)
                            )
                            {
                                invocation.CompleteProtocolProblem(
                                    ProblemCodes.Create(400, "unsupported-media-type")
                                );
                                return;
                            }

                            var headPart =
                                raw ? 0
                                : single ? 2
                                : 3;
                            byte[]? requestBytes = null;
                            if (expectsRequest)
                            {
                                if (!await NextItemAsync().ConfigureAwait(false))
                                {
                                    invocation.CompleteProtocolProblem(
                                        ProblemCodes.Create(
                                            400,
                                            "invalid-data",
                                            ProblemCodes.FileDetail.MissingRequest
                                        )
                                    );
                                    return;
                                }

                                if (
                                    frameEnumerator.Current.Span[0] != (byte)FrameType.Message
                                    || frameEnumerator.Current.Span[1] != 1
                                )
                                {
                                    var firstDetail =
                                        frameEnumerator.Current.Span[0] == (byte)FrameType.Message
                                        && frameEnumerator.Current.Span[1] == headPart
                                            ? ProblemCodes.FileDetail.RequestNotFirst
                                            : ProblemCodes.FileDetail.UnknownPart;
                                    invocation.CompleteProtocolProblem(
                                        ProblemCodes.Create(400, "invalid-data", firstDetail)
                                    );
                                    return;
                                }

                                requestBytes = frameEnumerator.Current.Slice(3).ToArray();
                                var requestCodec = (SessionCodecKind)
                                    frameEnumerator.Current.Span[2];
                                var requestReason = ReadTick(
                                    requestCodec,
                                    requestBytes,
                                    out var requestCount
                                );
                                if (requestReason != WireReason.None)
                                {
                                    invocation.CompleteProtocolProblem(
                                        ProblemCodes.Create(
                                            400,
                                            "invalid-data",
                                            requestReason.ToCode()
                                        )
                                    );
                                    return;
                                }

                                if (requestCodec == SessionCodecKind.MessagePack)
                                {
                                    requestBytes = Wires.Tick(SessionCodecKind.Json, requestCount);
                                }
                            }
                            var judge = new FileTransferJudge(contract, isDownload: false);
                            var sawEnd = false;
                            async IAsyncEnumerable<FilePart> Parts(
                                [EnumeratorCancellation] CancellationToken partCt
                            )
                            {
                                if (incomingFault)
                                {
                                    throw new ProblemException(ProblemCodes.InvalidData);
                                }

                                if (sawEnd)
                                {
                                    yield break;
                                }

                                while (await NextItemAsync().ConfigureAwait(false))
                                {
                                    partCt.ThrowIfCancellationRequested();
                                    FilePart part;
                                    if (frameEnumerator.Current.Span[0] == (byte)FrameType.Data)
                                    {
                                        part = new FilePart.Chunk(frameEnumerator.Current.Slice(3));
                                    }
                                    else if (
                                        frameEnumerator.Current.Span[0] == (byte)FrameType.Message
                                        && frameEnumerator.Current.Span[1] == headPart
                                    )
                                    {
                                        var partReason = ProtocolCodec.ReadFilePart(
                                            (SessionCodecKind)frameEnumerator.Current.Span[2],
                                            frameEnumerator.Current.Span.Slice(3),
                                            out var head
                                        );
                                        if (partReason != WireReason.None || head is null)
                                        {
                                            incomingFault = true;
                                            var otProblem = ProblemCodes.Create(
                                                400,
                                                "invalid-data",
                                                (
                                                    partReason == WireReason.None
                                                        ? WireReason.WrongType
                                                        : partReason
                                                ).ToCode()
                                            );
                                            invocation.CompleteProtocolProblem(otProblem);
                                            throw new ProblemException(otProblem);
                                        }

                                        part = head;
                                    }
                                    else
                                    {
                                        incomingFault = true;
                                        var wrongDetail =
                                            expectsRequest
                                            && frameEnumerator.Current.Span[0]
                                                == (byte)FrameType.Message
                                            && frameEnumerator.Current.Span[1] == 1
                                                ? ProblemCodes.FileDetail.RepeatedRequest
                                                : ProblemCodes.FileDetail.UnknownPart;
                                        var orderProblem = ProblemCodes.Create(
                                            400,
                                            "invalid-data",
                                            wrongDetail
                                        );
                                        invocation.CompleteProtocolProblem(orderProblem);
                                        throw new ProblemException(orderProblem);
                                    }

                                    if (judge.OnPart(part) is { } partFault)
                                    {
                                        incomingFault = true;
                                        invocation.CompleteProtocolProblem(partFault);
                                        throw new ProblemException(partFault);
                                    }

                                    yield return part;
                                }

                                if (judge.OnEnd() is { } endFault)
                                {
                                    incomingFault = true;
                                    invocation.CompleteProtocolProblem(endFault);
                                    throw new ProblemException(endFault);
                                }

                                sawEnd = true;
                            }

                            try
                            {
                                var received = new List<(FilePart.Head Head, List<byte> Bytes)>();
                                await foreach (var part in Parts(ct).ConfigureAwait(false))
                                {
                                    if (part is FilePart.Head head)
                                    {
                                        received.Add((head, new List<byte>()));
                                    }
                                    else if (part is FilePart.Chunk chunk)
                                    {
                                        received[received.Count - 1]
                                            .Bytes.AddRange(chunk.Data.ToArray());
                                    }
                                }

                                if (incomingFault)
                                {
                                    return;
                                }

                                if (!sawEnd)
                                {
                                    await foreach (var _ in Parts(ct).ConfigureAwait(false)) { }

                                    if (incomingFault || !sawEnd)
                                    {
                                        return;
                                    }
                                }

                                state.RecordCall(template);
                                state.VerifyExpectedFiles(template, requestBytes, received);
                                invocation.CompleteUnary(state.TakeReturn(template));
                            }
                            catch (ProblemException) when (incomingFault)
                            {
                                return;
                            }
                        }
                        finally
                        {
                            await frameEnumerator.DisposeAsync().ConfigureAwait(false);
                        }
                    },
                    isRawFileUpload: isRaw
                ),
                host
            );
        }
    }

    private sealed class FileScenarioState
    {
        private readonly Dictionary<string, int> _calls = new(StringComparer.Ordinal);
        private readonly Dictionary<string, Problem> _failures = new(StringComparer.Ordinal);
        private readonly Dictionary<string, TransferFile> _downloads = new(StringComparer.Ordinal);
        private readonly Dictionary<string, HeldFile> _held = new(StringComparer.Ordinal);
        private readonly Dictionary<string, byte[]> _returns = new(StringComparer.Ordinal);
        private readonly Dictionary<
            string,
            (string? RequestJson, List<ExpectedFile> Files)
        > _expectedFiles = new(StringComparer.Ordinal);

        internal void Register(string key) => _calls[key] = 0;

        internal void RecordCall(string key) => _calls[key] = _calls.GetValueOrDefault(key) + 1;

        internal async Task ApplyAppStepAsync(JsonElement step)
        {
            var op = step.GetProperty("operation").GetString()!;
            var action = step.GetProperty("do").GetString()!;
            switch (action)
            {
                case "return-file":
                {
                    var file = step.GetProperty("file");
                    var chunks = ReadChunks(file);
                    _downloads[op] = ChunkedTransfer.Of(
                        file.TryGetProperty("contentLength", out var len)
                        && len.ValueKind == JsonValueKind.Number
                            ? len.GetInt64()
                            : null,
                        file.GetProperty("contentType").GetString()!,
                        file.TryGetProperty("fileName", out var name)
                        && name.ValueKind == JsonValueKind.String
                            ? name.GetString()
                            : null,
                        YieldAll(chunks)
                    );
                    _held.Remove(op);
                    _failures.Remove(op);
                    break;
                }
                case "hold-file":
                {
                    var file = step.GetProperty("file");
                    var held = new HeldFile();
                    var chunks = ReadChunks(file);
                    _held[op] = held;
                    _downloads[op] = ChunkedTransfer.Of(
                        file.TryGetProperty("contentLength", out var len)
                        && len.ValueKind == JsonValueKind.Number
                            ? len.GetInt64()
                            : null,
                        file.GetProperty("contentType").GetString()!,
                        file.TryGetProperty("fileName", out var name)
                        && name.ValueKind == JsonValueKind.String
                            ? name.GetString()
                            : null,
                        held.StreamAsync(chunks)
                    );
                    _failures.Remove(op);
                    break;
                }
                case "expect-held":
                    await _held[op]
                        .Entered.Task.WaitAsync(TimeSpan.FromSeconds(5))
                        .ConfigureAwait(false);
                    break;
                case "throw":
                    _held[op]
                        .Action.TrySetException(
                            new InvalidOperationException("held download fault")
                        );
                    break;
                case "fail":
                {
                    var p = step.GetProperty("problem");
                    _failures[op] = new Problem(
                        p.TryGetProperty("detail", out var detail) ? detail.GetString() : null,
                        [],
                        p.GetProperty("status").GetInt32(),
                        p.GetProperty("title").GetString()!,
                        p.GetProperty("type").GetString()!
                    );
                    break;
                }
                case "expect-not-called":
                    Expect.That(
                        _calls.GetValueOrDefault(op) == 0,
                        $"{op} was called {_calls.GetValueOrDefault(op)} times"
                    );
                    break;
                case "expect-files":
                {
                    var reqJson = step.TryGetProperty("request", out var req)
                        ? req.GetRawText()
                        : null;
                    var files = new List<ExpectedFile>();
                    foreach (var f in step.GetProperty("files").EnumerateArray())
                    {
                        files.Add(
                            new ExpectedFile(
                                f.GetProperty("contentType").GetString()!,
                                f.TryGetProperty("fileName", out var fn)
                                && fn.ValueKind == JsonValueKind.String
                                    ? fn.GetString()
                                    : null,
                                f.TryGetProperty("contentLength", out var fl)
                                && fl.ValueKind == JsonValueKind.Number
                                    ? fl.GetInt64()
                                    : null,
                                Convert.FromBase64String(f.GetProperty("data").GetString()!)
                            )
                        );
                    }

                    _expectedFiles[op] = (reqJson, files);
                    break;
                }
                case "return":
                    _returns[op] = CompactJson(step.GetProperty("value"));
                    break;
                default:
                    throw new InvalidOperationException("unknown app step: " + action);
            }
        }

        internal bool TryTakeFailure(string op, out Problem? problem) =>
            _failures.Remove(op, out problem);

        internal TransferFile TakeDownload(string op) => _downloads[op];

        internal byte[] TakeReturn(string op) => _returns[op];

        internal void VerifyExpectedFiles(
            string op,
            byte[]? requestBytes,
            List<(FilePart.Head Head, List<byte> Bytes)> actual
        )
        {
            if (!_expectedFiles.TryGetValue(op, out var expected))
            {
                return;
            }

            if (expected.RequestJson is not null)
            {
                Expect.That(requestBytes is not null, $"{op}: missing request bytes");
                using var expectedDoc = JsonDocument.Parse(expected.RequestJson);
                using var actualDoc = JsonDocument.Parse(requestBytes!);
                Expect.That(
                    JsonElement.DeepEquals(expectedDoc.RootElement, actualDoc.RootElement),
                    $"{op}: request mismatch"
                );
            }

            Expect.That(
                actual.Count == expected.Files.Count,
                $"{op}: expected {expected.Files.Count} files, got {actual.Count}"
            );
            for (var i = 0; i < expected.Files.Count; i++)
            {
                var exp = expected.Files[i];
                var act = actual[i];
                Expect.That(
                    act.Head.ContentType == exp.ContentType
                        && act.Head.FileName == exp.FileName
                        && act.Head.ContentLength == exp.ContentLength
                        && act.Bytes.ToArray().AsSpan().SequenceEqual(exp.Bytes),
                    $"{op}: file {i} mismatch"
                );
            }
        }

        internal static List<byte[]> ReadChunks(JsonElement file)
        {
            var chunks = new List<byte[]>();
            foreach (var c in file.GetProperty("chunks").EnumerateArray())
            {
                chunks.Add(Convert.FromBase64String(c.GetString()!));
            }

            return chunks;
        }

        private static async IAsyncEnumerable<ReadOnlyMemory<byte>> YieldAll(List<byte[]> chunks)
        {
            foreach (var chunk in chunks)
            {
                yield return chunk;
            }

            await Task.CompletedTask.ConfigureAwait(false);
        }
    }

    private sealed record ExpectedFile(
        string ContentType,
        string? FileName,
        long? ContentLength,
        byte[] Bytes
    );

    private sealed class HeldFile
    {
        internal TaskCompletionSource Entered { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);

        internal TaskCompletionSource Action { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);

        internal async IAsyncEnumerable<ReadOnlyMemory<byte>> StreamAsync(
            List<byte[]> chunks,
            [EnumeratorCancellation] CancellationToken cancellationToken = default
        )
        {
            foreach (var chunk in chunks)
            {
                yield return chunk;
            }

            Entered.TrySetResult();
            await Action.Task.WaitAsync(cancellationToken).ConfigureAwait(false);
        }
    }
}
