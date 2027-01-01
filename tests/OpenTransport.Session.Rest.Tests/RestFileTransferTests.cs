// Copyright (c) 2026 Objective Holdings Inc.
// SPDX-License-Identifier: LicenseRef-Objective-Holdings-SAL-1.0
// Source-available, not open source. Use is subject to LICENSE.md in the repository root.
using System;
using System.Buffers;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using OpenTransport.Serialization;
using OpenTransport.Session;
using OpenTransport.Session.Tests;
using TUnit.Core;

namespace OpenTransport.Session.Rest.Tests;

internal sealed class RestFileTransferTests
{
    [Test]
    public async Task DownloadAcceptChecksQZeroSpecificityAndMalformedEntries_OtSes813()
    {
        var download = new RestOperation(
            "GET",
            "v1/files/get/{id}",
            new OperationDescriptor(
                "v1/files/get/{id}",
                CallShape.FileDownload,
                [new ParameterSlot("id", SlotKind.Uuid)],
                ["member"],
                problems: [404],
                file: FileContract.ForDownload(["application/pdf", "image/png"], maxBytes: 1_024)
            ),
            (invocation, _) =>
            {
                invocation.CompleteFileDownload(
                    ChunkedTransfer.Of(5, "application/pdf", "a.pdf", OneChunk("%PDF-"u8.ToArray()))
                );
                return ValueTask.CompletedTask;
            }
        );

        var pdfOnly = new RestOperation(
            "GET",
            "v1/files/pdf-only",
            new OperationDescriptor(
                "v1/files/pdf-only",
                CallShape.FileDownload,
                [],
                ["member"],
                file: FileContract.ForDownload(["application/pdf"], maxBytes: 1_024)
            ),
            (invocation, _) =>
            {
                invocation.CompleteFileDownload(
                    ChunkedTransfer.Of(5, "application/pdf", "a.pdf", OneChunk("%PDF-"u8.ToArray()))
                );
                return ValueTask.CompletedTask;
            }
        );

        await using var host = await StartHostAsync([download, pdfOnly]).ConfigureAwait(false);
        var path = "/v1/files/get/" + Wires.ItemId.ToString("D");

        // A media range with parameters does not match a declared media type that has none (L2).
        using (
            var parameterized = await SendAsync(
                    host.Client,
                    HttpMethod.Get,
                    "/v1/files/pdf-only",
                    "member",
                    accept: "application/pdf;v=2;q=0, */*"
                )
                .ConfigureAwait(false)
        )
        {
            Expect.That(
                parameterized.StatusCode == HttpStatusCode.OK,
                $"parameterized range on PDF-only returned {parameterized.StatusCode}"
            );
        }

        foreach (
            var accepted in new[]
            {
                "*/*",
                "application/*",
                "image/png",
                "application/pdf;q=0, */*",
            }
        )
        {
            var res = await SendAsync(host.Client, HttpMethod.Get, path, "member", accept: accepted)
                .ConfigureAwait(false);
            Expect.That(
                res.StatusCode == HttpStatusCode.OK,
                $"accept '{accepted}': {res.StatusCode}"
            );
            res.Dispose();
        }

        foreach (
            var refused in new[]
            {
                "text/html",
                "*/*;q=0",
                "application/pdf;q=0, image/png;q=0",
                "pdf",
                "application/pdf, pdf",
                "application/pdf;q=1.5",
                "*/pdf",
                "application/pdf;",
                "application/pdf;q=0.5;q=0",
            }
        )
        {
            var res = await SendAsync(host.Client, HttpMethod.Get, path, "member", accept: refused)
                .ConfigureAwait(false);
            Expect.That(
                res.StatusCode == HttpStatusCode.BadRequest,
                $"accept '{refused}': {res.StatusCode}"
            );
            var body = await res.Content.ReadAsByteArrayAsync().ConfigureAwait(false);
            var problem = RestHttp.ReadProblem(body);
            Expect.That(problem.Title == "unsupported-media-type", $"title {problem.Title}");
            AssertDownloadSecurityHeaders(res, $"accept '{refused}'");
            res.Dispose();
        }
    }

    [Test]
    public async Task DownloadResponsesProblemsAndCorsCarryRequiredHeaders_OtSes821_832_834()
    {
        var download = new RestOperation(
            "GET",
            "v1/files/get/{id}",
            new OperationDescriptor(
                "v1/files/get/{id}",
                CallShape.FileDownload,
                [new ParameterSlot("id", SlotKind.Uuid)],
                ["member"],
                problems: [404],
                file: FileContract.ForDownload(["application/pdf"], maxBytes: 1_024)
            ),
            (invocation, _) =>
            {
                var id = ((SlotValue.UuidValue)invocation.Parameters[0]).Value;
                if (id == Guid.Empty)
                {
                    invocation.CompleteProblem(
                        new Problem(
                            null,
                            [],
                            404,
                            "Item removed",
                            "https://app.example/problems/item-removed"
                        )
                    );
                    return ValueTask.CompletedTask;
                }

                invocation.CompleteFileDownload(
                    ChunkedTransfer.Of(5, "application/pdf", "a.pdf", OneChunk("%PDF-"u8.ToArray()))
                );
                return ValueTask.CompletedTask;
            }
        );

        await using var host = await StartHostAsync([download]).ConfigureAwait(false);
        var path = "/v1/files/get/" + Wires.ItemId.ToString("D");

        // 401 on download route carries no-store and no-referrer.
        using (
            var unauth = await SendAsync(host.Client, HttpMethod.Get, path, token: null)
                .ConfigureAwait(false)
        )
        {
            Expect.That(unauth.StatusCode == HttpStatusCode.Unauthorized, "401");
            AssertDownloadSecurityHeaders(unauth, "401");
        }

        // 404 handler problem on download route carries no-store and no-referrer.
        using (
            var notFound = await SendAsync(
                    host.Client,
                    HttpMethod.Get,
                    "/v1/files/get/" + Guid.Empty.ToString("D"),
                    token: "member"
                )
                .ConfigureAwait(false)
        )
        {
            Expect.That(notFound.StatusCode == HttpStatusCode.NotFound, "404");
            AssertDownloadSecurityHeaders(notFound, "404");
        }

        // 405 on download route carries no-store and no-referrer and exposes Content-Disposition.
        using (
            var wrongMethod = await SendAsync(
                    host.Client,
                    HttpMethod.Delete,
                    path,
                    token: "member",
                    origin: "https://app.example"
                )
                .ConfigureAwait(false)
        )
        {
            Expect.That(wrongMethod.StatusCode == HttpStatusCode.MethodNotAllowed, "405");
            AssertDownloadSecurityHeaders(wrongMethod, "405");
            AssertExposeContentDisposition(wrongMethod, "405");
        }

        // CORS preflight (204 and 403) carries OT-SES-834 headers; 204 exposes Content-Disposition.
        using (var preflightReq = new HttpRequestMessage(HttpMethod.Options, path))
        {
            preflightReq.Headers.TryAddWithoutValidation("Origin", "https://app.example");
            preflightReq.Headers.TryAddWithoutValidation("Access-Control-Request-Method", "GET");
            using var preflight = await host.Client.SendAsync(preflightReq).ConfigureAwait(false);
            Expect.That(preflight.StatusCode == HttpStatusCode.NoContent, "204 preflight");
            AssertDownloadSecurityHeaders(preflight, "204 preflight");
            AssertExposeContentDisposition(preflight, "preflight");
        }

        using (var deniedPreflightReq = new HttpRequestMessage(HttpMethod.Options, path))
        {
            deniedPreflightReq.Headers.TryAddWithoutValidation(
                "Origin",
                "https://elsewhere.example"
            );
            deniedPreflightReq.Headers.TryAddWithoutValidation(
                "Access-Control-Request-Method",
                "GET"
            );
            using var deniedPreflight = await host
                .Client.SendAsync(deniedPreflightReq)
                .ConfigureAwait(false);
            Expect.That(deniedPreflight.StatusCode == HttpStatusCode.Forbidden, "403 preflight");
            AssertDownloadSecurityHeaders(deniedPreflight, "403 preflight");
        }

        // Actual cross-origin GET exposes Content-Disposition and formats exact OT-SES-821 header.
        using (
            var ok = await SendAsync(
                    host.Client,
                    HttpMethod.Get,
                    path,
                    token: "member",
                    origin: "https://app.example"
                )
                .ConfigureAwait(false)
        )
        {
            Expect.That(ok.StatusCode == HttpStatusCode.OK, "200");
            AssertDownloadSecurityHeaders(ok, "200");
            AssertExposeContentDisposition(ok, "200");
            Expect.That(
                string.Join(",", ok.Content.Headers.GetValues("Content-Disposition"))
                    == "attachment; filename*=UTF-8''a.pdf",
                "exact OT-SES-821 Content-Disposition"
            );
        }
    }

    [Test]
    public async Task RestFileLimitsRefuseMessageLimitBelowFloorAndAllowUploadsPastClientStreamLimit_OtSes328()
    {
        var upload = new RestOperation(
            "POST",
            "v1/files/upload",
            new OperationDescriptor(
                "v1/files/upload",
                CallShape.FileUpload,
                [],
                ["member"],
                file: FileContract.ForUpload(
                    ["text/plain"],
                    maxFileBytes: 1_024,
                    maxTotalBytes: 1_024,
                    minFiles: 1,
                    maxFiles: 1
                )
            ),
            async (invocation, ct) =>
            {
                var total = 0;
                await foreach (
                    var item in invocation.RequestFrames.WithCancellation(ct).ConfigureAwait(false)
                )
                {
                    // Each item is [tag][part][codec][payload] (FileUploadBody); the DATA payloads are the file.
                    if (item.Span[0] == (byte)FrameType.Data)
                    {
                        total += item.Length - 3;
                    }
                }

                invocation.CompleteUnary(BitConverter.GetBytes(total));
            }
        );

        var lowOptions = new RestHostOptions(
            new RestValidator(),
            messageLimit: SessionLimits.FileMessageLimitFloorBytes - 1
        );
        var builder = WebApplication.CreateBuilder();
        builder.Services.AddOpenTransportRest();
        builder.WebHost.UseTestServer();
        builder.Logging.ClearProviders();
        await using (var lowApp = builder.Build())
        {
            Expect.Throws<ArgumentOutOfRangeException>(() =>
                lowApp.MapOpenTransportRest(upload, RestHost.Start(lowOptions))
            );
        }

        await Expect
            .ThrowsAsync<ArgumentOutOfRangeException>(() =>
                RestEndpointRuntime.HandleAsync(
                    new DefaultHttpContext(),
                    upload,
                    RestHost.Start(lowOptions)
                )
            )
            .ConfigureAwait(false);

        // ClientStreamLimit is 100 bytes, yet a 200-byte raw upload (OT-SES-815) succeeds.
        await using var host = await StartHostAsync([upload], clientStreamLimit: 100)
            .ConfigureAwait(false);
        using var req = new HttpRequestMessage(HttpMethod.Post, "/v1/files/upload")
        {
            Content = new ByteArrayContent(new byte[200]),
        };
        req.Content.Headers.ContentType = new MediaTypeHeaderValue("text/plain");
        req.Headers.TryAddWithoutValidation("Authorization", "Bearer member");
        req.Headers.TryAddWithoutValidation("Accept", RestEndpointRuntime.Json);
        using var res = await host.Client.SendAsync(req).ConfigureAwait(false);
        Expect.That(
            res.StatusCode == HttpStatusCode.OK,
            $"upload past ClientStreamLimit returned {res.StatusCode}"
        );
    }

    [Test]
    public async Task FaultOfTheFirstChunkWhileTheCallEndsIsLoggedBeforeTheEndingAnswer_OtSes824()
    {
        var clock = new ManualTimeProvider(new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero));
        using var logs = new FaultLog();
        var builder = WebApplication.CreateBuilder();
        builder.Services.AddOpenTransportRest();
        builder.WebHost.UseTestServer();
        builder.Logging.ClearProviders();
        builder.Logging.AddProvider(logs);
        await using var app = builder.Build();
        app.MapOpenTransportRest(
            new RestOperation(
                "GET",
                "v1/files/get",
                new OperationDescriptor(
                    "v1/files/get",
                    CallShape.FileDownload,
                    [],
                    ["member"],
                    file: FileContract.ForDownload(["application/pdf"], maxBytes: 1_024)
                ),
                (invocation, _) =>
                {
                    invocation.CompleteFileDownload(
                        ChunkedTransfer.Of(null, "application/pdf", null, EndingThenFaulting(clock))
                    );
                    return ValueTask.CompletedTask;
                }
            ),
            RestHost.Start(new RestHostOptions(new RestValidator(), clock))
        );
        await app.StartAsync().ConfigureAwait(false);

        using var client = app.GetTestClient();
        using var request = new HttpRequestMessage(HttpMethod.Get, "/v1/files/get");
        request.Headers.Authorization = new AuthenticationHeaderValue(
            "Bearer",
            RestHttp.Token("member")
        );
        using var response = await client.SendAsync(request).ConfigureAwait(false);
        await logs.Faulted.WaitAsync(TimeSpan.FromSeconds(5)).ConfigureAwait(false);
        Expect.That(
            response.StatusCode == HttpStatusCode.Unauthorized,
            $"an ending call answers 401 after a faulted first chunk, got {(int)response.StatusCode}"
        );
    }

    /// <summary>
    /// A chunk source whose first move happens after the member token's 300 s lifetime has passed, then throws. The
    /// iterator keeps its <c>yield</c> so that it is an iterator; the throw is the outcome of the first move.
    /// </summary>
    private static async IAsyncEnumerable<ReadOnlyMemory<byte>> EndingThenFaulting(
        ManualTimeProvider clock
    )
    {
        // Past the 300 s token lifetime plus 5 s expiry grace so the call is already ending.
        clock.Advance(TimeSpan.FromSeconds(306));
        if (clock.GetUtcNow() > DateTimeOffset.MinValue)
        {
            throw new InvalidOperationException("download fault");
        }

        yield break;
    }

    /// <summary>Captures the logged exception messages and completes when the download fault is logged.</summary>
    private sealed class FaultLog : ILoggerProvider, ILogger
    {
        private readonly TaskCompletionSource _faulted = new(
            TaskCreationOptions.RunContinuationsAsynchronously
        );

        internal Task Faulted => _faulted.Task;

        public ILogger CreateLogger(string categoryName) => this;

        public void Dispose() { }

        public IDisposable? BeginScope<TState>(TState state)
            where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(
            LogLevel logLevel,
            EventId eventId,
            TState state,
            Exception? exception,
            Func<TState, Exception?, string> formatter
        )
        {
            if (exception?.Message == "download fault")
            {
                _faulted.TrySetResult();
            }
        }
    }

    // OT-SES-821: a name outside ASCII is percent-encoded as UTF-8; the bytes of the field are asserted.
    [Test]
    public async Task DownloadNonAsciiNameIsPercentEncodedUtf8OnTheWire_OtSes821()
    {
        var download = new RestOperation(
            "GET",
            "v1/files/utf8-name",
            new OperationDescriptor(
                "v1/files/utf8-name",
                CallShape.FileDownload,
                [],
                ["member"],
                file: FileContract.ForDownload(["text/plain"], maxBytes: 1_024)
            ),
            (invocation, _) =>
            {
                invocation.CompleteFileDownload(
                    ChunkedTransfer.Of(
                        3,
                        "text/plain",
                        "\u00e9t\u00e9.txt",
                        OneChunk("abc"u8.ToArray())
                    )
                );
                return ValueTask.CompletedTask;
            }
        );

        await using var host = await StartHostAsync([download]).ConfigureAwait(false);
        using var req = new HttpRequestMessage(HttpMethod.Get, "/v1/files/utf8-name");
        req.Headers.TryAddWithoutValidation("Authorization", "Bearer member");
        using var res = await host.Client.SendAsync(req).ConfigureAwait(false);
        Expect.That(res.StatusCode == HttpStatusCode.OK, $"download returned {res.StatusCode}");
        Expect.That(
            res.Content.Headers.TryGetValues("Content-Disposition", out var values)
                && values.Single() == "attachment; filename*=UTF-8''%C3%A9t%C3%A9.txt",
            "the Content-Disposition bytes"
        );
    }

    private static async Task<TestHost> StartHostAsync(
        IReadOnlyList<RestOperation> operations,
        long clientStreamLimit = RestHostOptions.DefaultClientStreamLimit
    )
    {
        var builder = WebApplication.CreateBuilder();
        builder.Services.AddOpenTransportRest();
        builder.Services.AddCors(options =>
            options.AddDefaultPolicy(policy => policy.WithOrigins("https://app.example"))
        );
        builder.WebHost.UseTestServer();
        builder.Logging.ClearProviders();
        var app = builder.Build();
        var options = new RestHostOptions(
            new RestValidator(),
            clientStreamLimit: clientStreamLimit
        );
        foreach (var op in operations)
        {
            app.MapOpenTransportRest(op, RestHost.Start(options));
        }

        await app.StartAsync().ConfigureAwait(false);
        return new TestHost(app, app.GetTestClient());
    }

    [Test]
    public async Task DownloadWhoseStreamThrowsFromCanSeekDisposesFileAndReturns500()
    {
        await using var stream = new ThrowingCanSeekStream();
        var download = new RestOperation(
            "GET",
            "v1/files/throwing-seek",
            new OperationDescriptor(
                "v1/files/throwing-seek",
                CallShape.FileDownload,
                [],
                ["member"],
                file: FileContract.ForDownload(["application/pdf"], maxBytes: 1_024)
            ),
            (invocation, _) =>
            {
                invocation.CompleteFileDownload(new TransferFile(stream, "application/pdf"));
                return ValueTask.CompletedTask;
            }
        );

        await using var host = await StartHostAsync([download]).ConfigureAwait(false);
        using var req = new HttpRequestMessage(HttpMethod.Get, "/v1/files/throwing-seek");
        req.Headers.TryAddWithoutValidation("Authorization", "Bearer member");
        using var res = await host.Client.SendAsync(req).ConfigureAwait(false);
        Expect.That(
            res.StatusCode == HttpStatusCode.InternalServerError,
            $"expected 500 internal-error, got {res.StatusCode}"
        );
        Expect.That(stream.Disposed, "TransferFile stream was not disposed when CanSeek threw");
    }

    private sealed class ThrowingCanSeekStream : Stream
    {
        internal bool Disposed { get; private set; }

        public override bool CanRead => true;
        public override bool CanSeek => throw new IOException("seek metadata failed");
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position
        {
            get => throw new NotSupportedException();
            set => throw new NotSupportedException();
        }

        public override void Flush() { }

        public override int Read(byte[] buffer, int offset, int count) => 0;

        public override long Seek(long offset, SeekOrigin origin) =>
            throw new NotSupportedException();

        public override void SetLength(long value) => throw new NotSupportedException();

        public override void Write(byte[] buffer, int offset, int count) =>
            throw new NotSupportedException();

        public override ValueTask DisposeAsync()
        {
            Disposed = true;
            return base.DisposeAsync();
        }

        protected override void Dispose(bool disposing)
        {
            Disposed = true;
            base.Dispose(disposing);
        }
    }

    // OT-SES-324: a download whose contract check refuses it releases its chunk source, which was never read.
    [Test]
    public async Task DownloadRefusedByItsContractReleasesItsChunkSource_OtSes324()
    {
        await using var chunks = new ReleaseCountingChunks();
        var download = new RestOperation(
            "GET",
            "v1/files/pdf-only",
            new OperationDescriptor(
                "v1/files/pdf-only",
                CallShape.FileDownload,
                [],
                ["member"],
                file: FileContract.ForDownload(["application/pdf"], maxBytes: 1_024)
            ),
            (invocation, _) =>
            {
                invocation.CompleteFileDownload(
                    ChunkedTransfer.Of(5, "text/plain", "a.txt", chunks)
                );
                return ValueTask.CompletedTask;
            }
        );

        await using var host = await StartHostAsync([download]).ConfigureAwait(false);
        using var response = await SendAsync(
                host.Client,
                HttpMethod.Get,
                "/v1/files/pdf-only",
                "member"
            )
            .ConfigureAwait(false);

        Expect.That(
            response.StatusCode == HttpStatusCode.InternalServerError,
            $"a download outside its contract returned {response.StatusCode}"
        );
        Expect.That(
            chunks.Releases == 1,
            $"the chunk source was released {chunks.Releases} time(s)"
        );
    }

    /// <summary>A chunk source that counts its releases; it yields nothing, as the refused download never reads it.</summary>
    private sealed class ReleaseCountingChunks
        : IAsyncEnumerable<ReadOnlyMemory<byte>>,
            IAsyncEnumerator<ReadOnlyMemory<byte>>
    {
        internal int Releases { get; private set; }

        public IAsyncEnumerator<ReadOnlyMemory<byte>> GetAsyncEnumerator(
            CancellationToken cancellationToken = default
        ) => this;

        public ReadOnlyMemory<byte> Current => default;

        public ValueTask<bool> MoveNextAsync() => ValueTask.FromResult(false);

        public ValueTask DisposeAsync()
        {
            Releases++;
            return ValueTask.CompletedTask;
        }
    }

    private static async Task<HttpResponseMessage> SendAsync(
        HttpClient client,
        HttpMethod method,
        string path,
        string? token,
        string? accept = null,
        string? origin = null
    )
    {
        using var req = new HttpRequestMessage(method, path);
        if (token is not null)
        {
            req.Headers.TryAddWithoutValidation("Authorization", "Bearer " + token);
        }

        if (accept is not null)
        {
            req.Headers.TryAddWithoutValidation("Accept", accept);
        }

        if (origin is not null)
        {
            req.Headers.TryAddWithoutValidation("Origin", origin);
        }

        return await client.SendAsync(req).ConfigureAwait(false);
    }

    private static void AssertDownloadSecurityHeaders(HttpResponseMessage response, string label)
    {
        Expect.That(
            response.Headers.TryGetValues("Cache-Control", out var cc)
                && cc.Contains("no-store", StringComparer.Ordinal),
            $"{label}: missing Cache-Control: no-store"
        );
        Expect.That(
            response.Headers.TryGetValues("Referrer-Policy", out var rp)
                && rp.Contains("no-referrer", StringComparer.Ordinal),
            $"{label}: missing Referrer-Policy: no-referrer"
        );
    }

    private static void AssertExposeContentDisposition(HttpResponseMessage response, string label)
    {
        Expect.That(
            response.Headers.TryGetValues("Access-Control-Expose-Headers", out var values)
                && string.Join(", ", values)
                    .Contains("Content-Disposition", StringComparison.Ordinal),
            $"{label}: missing Content-Disposition in Access-Control-Expose-Headers"
        );
    }

    private static async IAsyncEnumerable<ReadOnlyMemory<byte>> OneChunk(byte[] bytes)
    {
        yield return bytes;
        await Task.CompletedTask.ConfigureAwait(false);
    }

    private sealed class TestHost(WebApplication app, HttpClient client) : IAsyncDisposable
    {
        internal HttpClient Client { get; } = client;

        public async ValueTask DisposeAsync()
        {
            Client.Dispose();
            await app.DisposeAsync().ConfigureAwait(false);
        }
    }
}
