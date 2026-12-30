using System;
using System.Buffers;
using System.Collections.Generic;
using System.Diagnostics.CodeAnalysis;
using System.IO;
using System.IO.Pipelines;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.Logging;
using OpenTransport.Session;
using TUnit.Core;

namespace OpenTransport.Session.Rest.Tests;

internal sealed class RestClientStreamTests
{
    [Test]
    public async Task RestClientStreamOver4MiBSucceeds()
    {
        await using var host = await StartUploadHostAsync(
                SessionLimits.MessagePayload,
                RestHostOptions.DefaultClientStreamLimit
            )
            .ConfigureAwait(false);

        // 5 x 1 MiB frames = 5 MiB > 4 MiB SessionLimits.MessagePayload.
        const int chunkCount = 5;
        const int chunkBytes = 1024 * 1024;
        var chunk = new byte[chunkBytes];
        Array.Fill(chunk, (byte)'a');
        var body = BuildFrames(chunk, chunkCount);

        var answer = await RestHttp
            .SendAsync(
                host.Client,
                "POST",
                "/v1/items/upload",
                "member",
                new Dictionary<string, string>
                {
                    ["content-type"] = "application/vnd.opentransport.json-frames",
                    ["accept"] = "application/json",
                },
                body
            )
            .ConfigureAwait(false);

        Expect.That(answer.Status == 200, "status " + answer.Status);
        Expect.That(
            BytesEqual.Of(
                answer.Body,
                Wires.Tick(SessionCodecKind.Json, (long)chunkCount * chunkBytes)
            ),
            "expected exact 5 MiB byte count"
        );
    }

    [Test]
    public async Task RestClientStreamOversizedSingleFrameRefuses413()
    {
        await using var host = await StartUploadHostAsync(
                messageLimit: 64 * 1024,
                clientStreamLimit: 512 * 1024
            )
            .ConfigureAwait(false);

        // Single 100 KiB frame exceeds messageLimit (64 KiB) while staying under clientStreamLimit (512 KiB).
        var oversized = new byte[100 * 1024];
        var body = BuildFrames(oversized, 1);

        var answer = await RestHttp
            .SendAsync(
                host.Client,
                "POST",
                "/v1/items/upload",
                "member",
                new Dictionary<string, string>
                {
                    ["content-type"] = "application/vnd.opentransport.json-frames",
                    ["accept"] = "application/json",
                },
                body
            )
            .ConfigureAwait(false);

        Expect.That(answer.Status == 413, "status " + answer.Status);
        var problem = RestHttp.ReadProblem(answer.Body);
        Expect.That(problem.Status == 413, "problem status " + problem.Status);
        Expect.That(problem.Title == "payload-too-large", "problem title " + problem.Title);
    }

    [Test]
    public async Task RestClientStreamExceedingTotalStreamLimitRefuses413()
    {
        await using var host = await StartUploadHostAsync(
                messageLimit: 64 * 1024,
                clientStreamLimit: 128 * 1024
            )
            .ConfigureAwait(false);

        // 3 x 50 KiB frames: each frame <= 64 KiB messageLimit, total > 128 KiB clientStreamLimit.
        var chunk = new byte[50 * 1024];
        var body = BuildFrames(chunk, 3);

        // 1. With Content-Length header.
        var withLength = await RestHttp
            .SendAsync(
                host.Client,
                "POST",
                "/v1/items/upload",
                "member",
                new Dictionary<string, string>
                {
                    ["content-type"] = "application/vnd.opentransport.json-frames",
                    ["accept"] = "application/json",
                },
                body
            )
            .ConfigureAwait(false);

        Expect.That(withLength.Status == 413, "with Content-Length status " + withLength.Status);
        var lengthProblem = RestHttp.ReadProblem(withLength.Body);
        Expect.That(
            lengthProblem.Title == "payload-too-large",
            "with Content-Length title " + lengthProblem.Title
        );

        // 2. Without Content-Length (streamed chunks exercising incremental total-byte enforcement).
        var streamed = await SendChunkedAsync(
                host.Client,
                "/v1/items/upload",
                body,
                chunkSize: 16 * 1024
            )
            .ConfigureAwait(false);
        Expect.That(streamed.Status == 413, "streamed status " + streamed.Status);
        var streamedProblem = RestHttp.ReadProblem(streamed.Body);
        Expect.That(
            streamedProblem.Title == "payload-too-large",
            "streamed title " + streamedProblem.Title
        );
    }

    [Test]
    public async Task RestClientStreamMultiSegmentFramesParseCleanly()
    {
        await using var host = await StartUploadHostAsync(
                messageLimit: 64 * 1024,
                clientStreamLimit: 512 * 1024
            )
            .ConfigureAwait(false);

        var chunk = new byte[1024];
        Array.Fill(chunk, (byte)'z');
        var body = BuildFrames(chunk, 4);

        // Deliver 7 bytes per read to force frames and varint headers across multiple PipeReader segments.
        var answer = await SendChunkedAsync(host.Client, "/v1/items/upload", body, chunkSize: 7)
            .ConfigureAwait(false);
        Expect.That(answer.Status == 200, "status " + answer.Status);
        Expect.That(
            BytesEqual.Of(answer.Body, Wires.Tick(SessionCodecKind.Json, 4 * 1024)),
            "expected exact 4 KiB byte count"
        );
    }

    [Test]
    public void RestHostOptionsValidatesClientStreamLimitBounds()
    {
        var defaults = new RestHostOptions(["https://app.example"], new RestValidator());
        Expect.That(
            defaults.ClientStreamLimit == RestHostOptions.DefaultClientStreamLimit,
            "default clientStreamLimit"
        );

        var custom = new RestHostOptions(
            ["https://app.example"],
            new RestValidator(),
            clientStreamLimit: 1
        );
        Expect.That(custom.ClientStreamLimit == 1, "custom clientStreamLimit");

        Expect.Throws<ArgumentOutOfRangeException>(() =>
        {
            _ = new RestHostOptions(
                ["https://app.example"],
                new RestValidator(),
                clientStreamLimit: 0
            );
        });
        Expect.Throws<ArgumentOutOfRangeException>(() =>
        {
            _ = new RestHostOptions(
                ["https://app.example"],
                new RestValidator(),
                clientStreamLimit: -1
            );
        });
        Expect.Throws<ArgumentOutOfRangeException>(() =>
        {
            _ = new RestHostOptions(
                ["https://app.example"],
                new RestValidator(),
                clientStreamLimit: long.MaxValue
            );
        });
    }

    [Test]
    public async Task RestClientStreamRateLimiterDenialBlocksBeforeReadingBody()
    {
        var limiter = new DenyingClientStreamRateLimiter();
        var handlerRuns = 0;
        var descriptor = new OperationDescriptor(
            "v1/items/upload",
            CallShape.ClientStream,
            [],
            ["member"],
            problems: [400, 413]
        );
        var operation = new RestOperation(
            "POST",
            "v1/items/upload",
            descriptor,
            (invocation, _) =>
            {
                Interlocked.Increment(ref handlerRuns);
                invocation.CompleteUnary(Wires.Tick(invocation.Codec, 0));
                return ValueTask.CompletedTask;
            }
        );
        var options = new RestHostOptions(
            ["https://app.example"],
            new RestValidator(),
            clientStreamLimit: 64 * 1024
        )
        {
            RateLimiter = limiter,
        };

        using var requestBody = new ChunkedReadStream(BuildFrames(new byte[128], 2), maxChunk: 32);
        using var responseBody = new MemoryStream();
        var context = new DefaultHttpContext();
        context.Connection.RemoteIpAddress = IPAddress.Parse("::ffff:203.0.113.42");
        context.Request.Method = "POST";
        context.Request.Path = "/v1/items/upload";
        context.Request.Headers.Authorization = "Bearer member";
        context.Request.Headers.ContentType = "application/vnd.opentransport.json-frames";
        context.Request.Headers.Accept = "application/json";
        context.Request.ContentLength = 1024 * 1024;
        context.Request.Body = requestBody;
        context.Response.Body = responseBody;

        await RestEndpointRuntime
            .HandleAsync(context, operation, RestHost.Start(options))
            .ConfigureAwait(false);

        Expect.That(context.Response.StatusCode == 429, "status " + context.Response.StatusCode);
        var problem = RestHttp.ReadProblem(responseBody.ToArray());
        Expect.That(problem.Status == 429, "problem status " + problem.Status);
        Expect.That(problem.Title == "too-many-calls", "problem title " + problem.Title);
        Expect.That(requestBody.ReadCalls == 0, "body must not be read on 429");
        Expect.That(Volatile.Read(ref handlerRuns) == 0, "handler must not run on 429");
        Expect.That(limiter.LastContext is not null, "rate limiter must be invoked");
        Expect.That(
            Equals(limiter.LastContext!.RemoteAddress, IPAddress.Parse("203.0.113.42")),
            "normalized IPv4 RemoteAddress mismatch"
        );
        Expect.That(
            limiter.LastContext.Operation.Shape == CallShape.ClientStream,
            "client-stream shape mismatch"
        );
    }

    [Test]
    public async Task RestClientStreamJudgingOrderZeroBodyReadsOn401And403()
    {
        var descriptor = new OperationDescriptor(
            "v1/items/upload",
            CallShape.ClientStream,
            [],
            ["member"],
            problems: [400, 413]
        );
        var handlerRuns = 0;
        var operation = new RestOperation(
            "POST",
            "v1/items/upload",
            descriptor,
            (invocation, _) =>
            {
                Interlocked.Increment(ref handlerRuns);
                invocation.CompleteUnary(Wires.Tick(invocation.Codec, 0));
                return ValueTask.CompletedTask;
            }
        );
        var options = new RestHostOptions(
            ["https://app.example"],
            new RestValidator(),
            clientStreamLimit: 64 * 1024
        );

        // 1. 401 unauthenticated -> zero body reads.
        using (var body401 = new ChunkedReadStream(BuildFrames(new byte[64], 1), maxChunk: 16))
        using (var resp401 = new MemoryStream())
        {
            var ctx = new DefaultHttpContext();
            ctx.Request.Method = "POST";
            ctx.Request.Path = "/v1/items/upload";
            ctx.Request.Headers.ContentType = "application/vnd.opentransport.json-frames";
            ctx.Request.Headers.Accept = "application/json";
            ctx.Request.Body = body401;
            ctx.Response.Body = resp401;

            await RestEndpointRuntime
                .HandleAsync(ctx, operation, RestHost.Start(options))
                .ConfigureAwait(false);

            Expect.That(ctx.Response.StatusCode == 401, "401 status " + ctx.Response.StatusCode);
            Expect.That(body401.ReadCalls == 0, "body must not be read on 401");
        }

        // 2. 403 wrong role ("outsider" holds no roles) -> zero body reads.
        using (var body403 = new ChunkedReadStream(BuildFrames(new byte[64], 1), maxChunk: 16))
        using (var resp403 = new MemoryStream())
        {
            var ctx = new DefaultHttpContext();
            ctx.Request.Method = "POST";
            ctx.Request.Path = "/v1/items/upload";
            ctx.Request.Headers.Authorization = "Bearer outsider";
            ctx.Request.Headers.ContentType = "application/vnd.opentransport.json-frames";
            ctx.Request.Headers.Accept = "application/json";
            ctx.Request.Body = body403;
            ctx.Response.Body = resp403;

            await RestEndpointRuntime
                .HandleAsync(ctx, operation, RestHost.Start(options))
                .ConfigureAwait(false);

            Expect.That(ctx.Response.StatusCode == 403, "403 status " + ctx.Response.StatusCode);
            Expect.That(body403.ReadCalls == 0, "body must not be read on 403");
        }

        Expect.That(Volatile.Read(ref handlerRuns) == 0, "handler must not run on 401/403");
    }

    [Test]
    public async Task RestClientStreamFrameChecksRefuseInvalidWireForms400()
    {
        var host = await StartUploadHostAsync(messageLimit: 1024, clientStreamLimit: 8192)
            .ConfigureAwait(false);
        try
        {
            var okItem = new byte[] { (byte)'{', (byte)'}' };

            // 1. Bytes after END.
            var bytesAfterEnd = new ArrayBufferWriter<byte>();
            FrameCodec.Write(bytesAfterEnd, new SessionFrame(FrameType.Message, okItem));
            FrameCodec.Write(bytesAfterEnd, SessionFrame.End);
            bytesAfterEnd.Write<byte>([0x01]);
            await Assert400InvalidDataAsync(
                    host.Client,
                    bytesAfterEnd.WrittenMemory.ToArray(),
                    "bytes after END"
                )
                .ConfigureAwait(false);

            // 2. Duplicate END.
            var duplicateEnd = new ArrayBufferWriter<byte>();
            FrameCodec.Write(duplicateEnd, new SessionFrame(FrameType.Message, okItem));
            FrameCodec.Write(duplicateEnd, SessionFrame.End);
            FrameCodec.Write(duplicateEnd, SessionFrame.End);
            await Assert400InvalidDataAsync(
                    host.Client,
                    duplicateEnd.WrittenMemory.ToArray(),
                    "duplicate END"
                )
                .ConfigureAwait(false);

            // 3. Wrong/unknown frame type (0xFF).
            await Assert400InvalidDataAsync(host.Client, [0xFF, 0x00], "unknown frame type")
                .ConfigureAwait(false);

            // 4. Non-shortest varint (2-byte encoding 0x40 0x01 for length 1).
            await Assert400InvalidDataAsync(
                    host.Client,
                    [(byte)FrameType.Message, 0x40, 0x01, (byte)'a'],
                    "non-shortest varint"
                )
                .ConfigureAwait(false);

            // 5. Truncated header (2-byte varint prefix with missing second byte).
            await Assert400InvalidDataAsync(
                    host.Client,
                    [(byte)FrameType.Message, 0x40],
                    "truncated header"
                )
                .ConfigureAwait(false);

            // 6. Truncated payload (declares length 10, only 3 bytes follow).
            await Assert400InvalidDataAsync(
                    host.Client,
                    [(byte)FrameType.Message, 0x0A, 0x01, 0x02, 0x03],
                    "truncated payload"
                )
                .ConfigureAwait(false);
        }
        finally
        {
            await host.DisposeAsync().ConfigureAwait(false);
        }
    }

    [Test]
    public async Task RestClientStreamMultiSegmentFaultPaths()
    {
        var host = await StartUploadHostAsync(messageLimit: 64, clientStreamLimit: 128)
            .ConfigureAwait(false);
        try
        {
            var valid10 = new byte[10];
            Array.Fill(valid10, (byte)'a');

            // 1. Oversized frame (> 64) delivered in 7-byte chunks -> 413.
            var oversizedBody = BuildFrames(new byte[80], 1);
            var oversized = await SendChunkedAsync(
                    host.Client,
                    "/v1/items/upload",
                    oversizedBody,
                    chunkSize: 7
                )
                .ConfigureAwait(false);
            Expect.That(oversized.Status == 413, "multi-segment oversized: " + oversized.Status);
            Expect.That(
                RestHttp.ReadProblem(oversized.Body).Title == "payload-too-large",
                "multi-segment oversized title"
            );

            // 2. Total limit (> 128) delivered in 7-byte chunks -> 413.
            var overTotalBody = BuildFrames(new byte[50], 3);
            var overTotal = await SendChunkedAsync(
                    host.Client,
                    "/v1/items/upload",
                    overTotalBody,
                    chunkSize: 7
                )
                .ConfigureAwait(false);
            Expect.That(overTotal.Status == 413, "multi-segment total: " + overTotal.Status);
            Expect.That(
                RestHttp.ReadProblem(overTotal.Body).Title == "payload-too-large",
                "multi-segment total title"
            );

            // 3. Bad frame type after a valid frame across 7-byte chunks -> 400.
            var badType = new ArrayBufferWriter<byte>();
            FrameCodec.Write(badType, new SessionFrame(FrameType.Message, valid10));
            badType.Write<byte>([0xFE, 0x00]);
            var badTypeAns = await SendChunkedAsync(
                    host.Client,
                    "/v1/items/upload",
                    badType.WrittenMemory.ToArray(),
                    chunkSize: 7
                )
                .ConfigureAwait(false);
            Expect.That(badTypeAns.Status == 400, "multi-segment bad type: " + badTypeAns.Status);
            Expect.That(
                RestHttp.ReadProblem(badTypeAns.Body).Title == "invalid-data",
                "multi-segment bad type title"
            );

            // 4. Non-shortest varint across 7-byte chunks -> 400.
            var nonShortest = new ArrayBufferWriter<byte>();
            FrameCodec.Write(nonShortest, new SessionFrame(FrameType.Message, valid10));
            nonShortest.Write<byte>([(byte)FrameType.Message, 0x40, 0x01, (byte)'x']);
            var nonShortestAns = await SendChunkedAsync(
                    host.Client,
                    "/v1/items/upload",
                    nonShortest.WrittenMemory.ToArray(),
                    chunkSize: 7
                )
                .ConfigureAwait(false);
            Expect.That(
                nonShortestAns.Status == 400,
                "multi-segment non-shortest: " + nonShortestAns.Status
            );
            Expect.That(
                RestHttp.ReadProblem(nonShortestAns.Body).Title == "invalid-data",
                "multi-segment non-shortest title"
            );

            // 5. Truncated varint across 7-byte chunks -> 400.
            var truncatedVarint = new ArrayBufferWriter<byte>();
            FrameCodec.Write(truncatedVarint, new SessionFrame(FrameType.Message, valid10));
            truncatedVarint.Write<byte>([(byte)FrameType.Message, 0x40]);
            var truncatedAns = await SendChunkedAsync(
                    host.Client,
                    "/v1/items/upload",
                    truncatedVarint.WrittenMemory.ToArray(),
                    chunkSize: 7
                )
                .ConfigureAwait(false);
            Expect.That(
                truncatedAns.Status == 400,
                "multi-segment truncated varint: " + truncatedAns.Status
            );
            Expect.That(
                RestHttp.ReadProblem(truncatedAns.Body).Title == "invalid-data",
                "multi-segment truncated varint title"
            );
        }
        finally
        {
            await host.DisposeAsync().ConfigureAwait(false);
        }
    }

    [Test]
    public async Task RestClientStreamExactLimitBoundaries()
    {
        const int messageLimit = 100;
        var exactSingleFrameBody = BuildFrames(new byte[messageLimit], 1);
        var exactStreamLimit = exactSingleFrameBody.Length;

        var host = await StartUploadHostAsync(
                messageLimit: messageLimit,
                clientStreamLimit: exactStreamLimit
            )
            .ConfigureAwait(false);
        try
        {
            // 1. Single frame at exact MessageLimit AND exact ClientStreamLimit -> 200.
            var exactOk = await SendChunkedAsync(
                    host.Client,
                    "/v1/items/upload",
                    exactSingleFrameBody,
                    chunkSize: 16
                )
                .ConfigureAwait(false);
            Expect.That(exactOk.Status == 200, "exact limit: " + exactOk.Status);

            // 2. Single frame at MessageLimit + 1 -> 413.
            var hostLargerTotal = await StartUploadHostAsync(
                    messageLimit: messageLimit,
                    clientStreamLimit: exactStreamLimit + 1024
                )
                .ConfigureAwait(false);
            try
            {
                var overMsg = BuildFrames(new byte[messageLimit + 1], 1);
                var overMsgAns = await SendChunkedAsync(
                        hostLargerTotal.Client,
                        "/v1/items/upload",
                        overMsg,
                        chunkSize: 16
                    )
                    .ConfigureAwait(false);
                Expect.That(overMsgAns.Status == 413, "MessageLimit + 1: " + overMsgAns.Status);
                Expect.That(
                    RestHttp.ReadProblem(overMsgAns.Body).Title == "payload-too-large",
                    "MessageLimit + 1 title"
                );
            }
            finally
            {
                await hostLargerTotal.DisposeAsync().ConfigureAwait(false);
            }

            // 3. Total stream at ClientStreamLimit + 1 (chunked, frames each <= MessageLimit) -> 413.
            // Build two smaller frames whose wire total is exactStreamLimit + 1.
            var twoSmall = new ArrayBufferWriter<byte>();
            // exactSingleFrameBody = [type(1) + len(2 for 100) + payload(100)] + [END(2)] = 105 bytes.
            // Need 106 bytes total: frame1 (type 1 + len 1 + payload 50 = 52) + frame2 (type 1 + len 1 + payload 50 = 52) + END (2) = 106!
            FrameCodec.Write(twoSmall, new SessionFrame(FrameType.Message, new byte[50]));
            FrameCodec.Write(twoSmall, new SessionFrame(FrameType.Message, new byte[50]));
            FrameCodec.Write(twoSmall, SessionFrame.End);
            var overTotalBytes = twoSmall.WrittenMemory.ToArray();
            Expect.That(
                overTotalBytes.Length == exactStreamLimit + 1,
                $"expected {exactStreamLimit + 1} bytes, built {overTotalBytes.Length}"
            );

            var overTotalAns = await SendChunkedAsync(
                    host.Client,
                    "/v1/items/upload",
                    overTotalBytes,
                    chunkSize: 16
                )
                .ConfigureAwait(false);
            Expect.That(
                overTotalAns.Status == 413,
                "ClientStreamLimit + 1: " + overTotalAns.Status
            );
            Expect.That(
                RestHttp.ReadProblem(overTotalAns.Body).Title == "payload-too-large",
                "ClientStreamLimit + 1 title"
            );
        }
        finally
        {
            await host.DisposeAsync().ConfigureAwait(false);
        }
    }

    [Test]
    [SuppressMessage(
        "Design",
        "CA1031:Do not catch general exception types",
        Justification = "Test deliberately swallows the framing fault to prove streamFault precedence over CompleteUnary."
    )]
    public async Task RestClientStreamFaultPrecedesSwallowedHandlerUnaryCompletion()
    {
        var host = await StartCustomUploadHostAsync(
                messageLimit: 64,
                clientStreamLimit: 512,
                async (invocation, cancellation) =>
                {
                    try
                    {
                        await foreach (
                            var _ in invocation
                                .RequestFrames.WithCancellation(cancellation)
                                .ConfigureAwait(false)
                        ) { }
                    }
                    catch (Exception)
                    {
                        // Deliberately swallow the framing fault and attempt a 200 unary reply.
                    }

                    invocation.CompleteUnary(Wires.Tick(invocation.Codec, 1));
                }
            )
            .ConfigureAwait(false);
        try
        {
            // 1. Truncated/missing END -> 400 invalid-data, NOT 200.
            var missingEnd = new ArrayBufferWriter<byte>();
            FrameCodec.Write(missingEnd, new SessionFrame(FrameType.Message, new byte[8]));
            var ans400 = await SendChunkedAsync(
                    host.Client,
                    "/v1/items/upload",
                    missingEnd.WrittenMemory.ToArray(),
                    chunkSize: 4
                )
                .ConfigureAwait(false);
            Expect.That(ans400.Status == 400, "swallowed 400: " + ans400.Status);
            Expect.That(
                RestHttp.ReadProblem(ans400.Body).Title == "invalid-data",
                "swallowed 400 title"
            );

            // 2. Oversized frame -> 413 payload-too-large, NOT 200.
            var oversized = BuildFrames(new byte[80], 1);
            var ans413 = await SendChunkedAsync(
                    host.Client,
                    "/v1/items/upload",
                    oversized,
                    chunkSize: 16
                )
                .ConfigureAwait(false);
            Expect.That(ans413.Status == 413, "swallowed 413: " + ans413.Status);
            Expect.That(
                RestHttp.ReadProblem(ans413.Body).Title == "payload-too-large",
                "swallowed 413 title"
            );
        }
        finally
        {
            await host.DisposeAsync().ConfigureAwait(false);
        }
    }

    [Test]
    public async Task RestClientStreamHandWrittenEarlyExitAndZeroReadJudgeRemainingFrames()
    {
        RestInvoke earlyExit = async (invocation, cancellation) =>
        {
            await foreach (
                var _ in invocation
                    .RequestFrames.WithCancellation(cancellation)
                    .ConfigureAwait(false)
            )
            {
                break;
            }

            invocation.CompleteUnary(Wires.Tick(invocation.Codec, 1));
        };

        RestInvoke zeroRead = (invocation, _) =>
        {
            invocation.CompleteUnary(Wires.Tick(invocation.Codec, 0));
            return ValueTask.CompletedTask;
        };

        await AssertEarlyOrZeroReadJudgesRemainingFramesAsync("early-exit", earlyExit)
            .ConfigureAwait(false);
        await AssertEarlyOrZeroReadJudgesRemainingFramesAsync("zero-read", zeroRead)
            .ConfigureAwait(false);
    }

    [Test]
    public async Task RestClientStreamPersistsSawEndFrameAcrossHandlerCancellation()
    {
        // (a) MESSAGE END + handler cancels its own token while body is still open + MESSAGE END -> 400.
        await AssertCancelAfterEndFrameOutcomeAsync(sendTrailingFrames: true).ConfigureAwait(false);
        // (b) MESSAGE END + handler cancels its own token while body is still open + delayed EOF -> 200.
        await AssertCancelAfterEndFrameOutcomeAsync(sendTrailingFrames: false)
            .ConfigureAwait(false);
    }

    private static async Task AssertCancelAfterEndFrameOutcomeAsync(bool sendTrailingFrames)
    {
        var pipe = new Pipe();
        var waitingAfterEnd = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously
        );
        var handlerFinished = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously
        );
        var wrappedReader = new SignallingPipeReader(
            pipe.Reader,
            targetReadCall: 3,
            waitingAfterEnd
        );

        var descriptor = new OperationDescriptor(
            "v1/items/upload",
            CallShape.ClientStream,
            [],
            ["member"],
            problems: [400, 413]
        );
        var operation = new RestOperation(
            "POST",
            "v1/items/upload",
            descriptor,
            async (invocation, cancellation) =>
            {
                using var ownCts = new CancellationTokenSource();
                var enumerator = invocation.RequestFrames.GetAsyncEnumerator(ownCts.Token);
                try
                {
                    var hasFirst = await enumerator.MoveNextAsync().ConfigureAwait(false);
                    Expect.That(hasFirst, "expected first MESSAGE frame");
                    var secondMove = enumerator.MoveNextAsync().AsTask();
                    await waitingAfterEnd
                        .Task.WaitAsync(TimeSpan.FromSeconds(5), cancellation)
                        .ConfigureAwait(false);
                    await ownCts.CancelAsync().ConfigureAwait(false);
                    try
                    {
                        await secondMove.ConfigureAwait(false);
                    }
                    catch (OperationCanceledException)
                    {
                        // Deliberately swallow handler-token cancellation after END was consumed.
                    }
                }
                finally
                {
                    await enumerator.DisposeAsync().ConfigureAwait(false);
                }

                invocation.CompleteUnary(Wires.Tick(invocation.Codec, 1));
                handlerFinished.TrySetResult();
            }
        );
        var options = new RestHostOptions(
            ["https://app.example"],
            new RestValidator(),
            messageLimit: 256,
            clientStreamLimit: 4096
        );

        using var responseBody = new MemoryStream();
        var context = new DefaultHttpContext();
        context.Request.Method = "POST";
        context.Request.Path = "/v1/items/upload";
        context.Request.Headers.Authorization = "Bearer member";
        context.Request.Headers.ContentType = "application/vnd.opentransport.json-frames";
        context.Request.Headers.Accept = "application/json";
        context.Request.Headers.TransferEncoding = "chunked";
        context.Features.Set<IRequestBodyPipeFeature>(new StaticBodyPipeFeature(wrappedReader));
        context.Response.Body = responseBody;

        var firstBatch = BuildFrames(new byte[8], 1);
        await pipe.Writer.WriteAsync(firstBatch).ConfigureAwait(false);
        await pipe.Writer.FlushAsync().ConfigureAwait(false);

        var handleTask = RestEndpointRuntime.HandleAsync(
            context,
            operation,
            RestHost.Start(options)
        );
        await handlerFinished.Task.WaitAsync(TimeSpan.FromSeconds(5)).ConfigureAwait(false);

        if (sendTrailingFrames)
        {
            await pipe.Writer.WriteAsync(firstBatch).ConfigureAwait(false);
            await pipe.Writer.FlushAsync().ConfigureAwait(false);
        }

        await pipe.Writer.CompleteAsync().ConfigureAwait(false);
        await handleTask.WaitAsync(TimeSpan.FromSeconds(5)).ConfigureAwait(false);

        if (sendTrailingFrames)
        {
            Expect.That(
                context.Response.StatusCode == 400,
                $"trailing frames after END: status {context.Response.StatusCode}"
            );
            var problem = RestHttp.ReadProblem(responseBody.ToArray());
            Expect.That(
                problem.Status == 400 && problem.Title == "invalid-data",
                $"trailing frames after END problem: {problem.Status} {problem.Title}"
            );
        }
        else
        {
            Expect.That(
                context.Response.StatusCode == 200,
                $"delayed EOF after END: status {context.Response.StatusCode}"
            );
        }
    }

    [Test]
    [SuppressMessage(
        "Design",
        "CA1031:Do not catch general exception types",
        Justification = "Test deliberately catches the framing fault and throws a fresh handler-token OperationCanceledException."
    )]
    public async Task RestClientStreamHandlerOwnCancellationDoesNotHideLatchedFault()
    {
        var host = await StartCustomUploadHostAsync(
                messageLimit: 64,
                clientStreamLimit: 512,
                async (invocation, cancellation) =>
                {
                    try
                    {
                        await foreach (
                            var _ in invocation
                                .RequestFrames.WithCancellation(cancellation)
                                .ConfigureAwait(false)
                        ) { }
                    }
                    catch (Exception)
                    {
                        // Swallow the framing fault and throw a fresh handler-token cancellation.
                    }

                    using var ownCts = new CancellationTokenSource();
                    await ownCts.CancelAsync().ConfigureAwait(false);
                    throw new OperationCanceledException(ownCts.Token);
                }
            )
            .ConfigureAwait(false);
        try
        {
            // 1. Latched 400 fault (missing END) still returns 400 invalid-data.
            var missingEnd = new ArrayBufferWriter<byte>();
            FrameCodec.Write(missingEnd, new SessionFrame(FrameType.Message, new byte[8]));
            var ans400 = await SendChunkedAsync(
                    host.Client,
                    "/v1/items/upload",
                    missingEnd.WrittenMemory.ToArray(),
                    chunkSize: 4
                )
                .ConfigureAwait(false);
            Expect.That(ans400.Status == 400, "handler OCE with latched 400: " + ans400.Status);
            Expect.That(
                RestHttp.ReadProblem(ans400.Body).Title == "invalid-data",
                "handler OCE with latched 400 title"
            );

            // 2. Latched 413 fault (oversized frame) still returns 413 payload-too-large.
            var oversized = BuildFrames(new byte[80], 1);
            var ans413 = await SendChunkedAsync(
                    host.Client,
                    "/v1/items/upload",
                    oversized,
                    chunkSize: 16
                )
                .ConfigureAwait(false);
            Expect.That(ans413.Status == 413, "handler OCE with latched 413: " + ans413.Status);
            Expect.That(
                RestHttp.ReadProblem(ans413.Body).Title == "payload-too-large",
                "handler OCE with latched 413 title"
            );

            // 3. No latched fault + handler-token OCE returns 500 internal-error problem body.
            var valid = BuildFrames(new byte[8], 1);
            var ans500 = await SendChunkedAsync(
                    host.Client,
                    "/v1/items/upload",
                    valid,
                    chunkSize: 8
                )
                .ConfigureAwait(false);
            Expect.That(ans500.Status == 500, "handler OCE without fault: " + ans500.Status);
            var problem500 = RestHttp.ReadProblem(ans500.Body);
            Expect.That(
                problem500.Status == 500 && problem500.Title == "internal-error",
                $"handler OCE without fault problem: {problem500.Status} {problem500.Title}"
            );
        }
        finally
        {
            await host.DisposeAsync().ConfigureAwait(false);
        }
    }

    [Test]
    [SuppressMessage(
        "Design",
        "CA1031:Do not catch general exception types",
        Justification = "Test deliberately swallows the framing exception to prove 413 still takes precedence."
    )]
    public async Task RestBadHttpRequest413MapsToPayloadTooLargeInReadBodyAndAdvanceReader()
    {
        var options = new RestHostOptions(
            ["https://app.example"],
            new RestValidator(),
            messageLimit: 256,
            clientStreamLimit: 4096
        );

        // 1. Unary ReadBodyAsync: BadHttpRequestException(413) from ReadAsync and from AdvanceTo.
        var unaryOp = new RestOperation(
            "POST",
            "v1/items/echo",
            new OperationDescriptor(
                "v1/items/echo",
                CallShape.Unary,
                [],
                ["member"],
                problems: [400, 413]
            ),
            (invocation, _) =>
            {
                invocation.CompleteUnary(Wires.Tick(invocation.Codec, 1));
                return ValueTask.CompletedTask;
            }
        );

        await AssertBadHttpRequest413Async(
                unaryOp,
                options,
                "application/json",
                "/v1/items/echo",
                new Throwing413PipeReader(throwOnRead: true, initialPayload: []),
                "unary ReadAsync 413"
            )
            .ConfigureAwait(false);
        await AssertBadHttpRequest413Async(
                unaryOp,
                options,
                "application/json",
                "/v1/items/echo",
                new Throwing413PipeReader(throwOnRead: false, initialPayload: [0x7B, 0x7D]),
                "unary AdvanceTo 413"
            )
            .ConfigureAwait(false);

        // 2. Client-stream ReadFramesAsync / AdvanceReader: BadHttpRequestException(413) from ReadAsync and AdvanceTo,
        //    even when the handler swallows the exception and tries to CompleteUnary.
        var streamOp = new RestOperation(
            "POST",
            "v1/items/upload",
            new OperationDescriptor(
                "v1/items/upload",
                CallShape.ClientStream,
                [],
                ["member"],
                problems: [400, 413]
            ),
            async (invocation, cancellation) =>
            {
                try
                {
                    await foreach (
                        var _ in invocation
                            .RequestFrames.WithCancellation(cancellation)
                            .ConfigureAwait(false)
                    ) { }
                }
                catch (Exception)
                {
                    // Deliberately swallow to prove latched 413 wins.
                }

                invocation.CompleteUnary(Wires.Tick(invocation.Codec, 1));
            }
        );

        var oneFrame = BuildFrames(new byte[8], 1);
        await AssertBadHttpRequest413Async(
                streamOp,
                options,
                "application/vnd.opentransport.json-frames",
                "/v1/items/upload",
                new Throwing413PipeReader(throwOnRead: true, initialPayload: []),
                "client-stream ReadAsync 413"
            )
            .ConfigureAwait(false);
        await AssertBadHttpRequest413Async(
                streamOp,
                options,
                "application/vnd.opentransport.json-frames",
                "/v1/items/upload",
                new Throwing413PipeReader(throwOnRead: false, initialPayload: oneFrame),
                "client-stream AdvanceTo 413"
            )
            .ConfigureAwait(false);
    }

    private static async Task AssertBadHttpRequest413Async(
        RestOperation operation,
        RestHostOptions options,
        string contentType,
        string path,
        PipeReader reader,
        string label
    )
    {
        using var responseBody = new MemoryStream();
        var context = new DefaultHttpContext();
        context.Request.Method = "POST";
        context.Request.Path = path;
        context.Request.Headers.Authorization = "Bearer member";
        context.Request.Headers.ContentType = contentType;
        context.Request.Headers.Accept = "application/json";
        context.Request.Headers.TransferEncoding = "chunked";
        context.Features.Set<IRequestBodyPipeFeature>(new StaticBodyPipeFeature(reader));
        context.Response.Body = responseBody;

        await RestEndpointRuntime
            .HandleAsync(context, operation, RestHost.Start(options))
            .ConfigureAwait(false);

        Expect.That(
            context.Response.StatusCode == 413,
            $"{label}: status {context.Response.StatusCode}"
        );
        var problem = RestHttp.ReadProblem(responseBody.ToArray());
        Expect.That(
            problem.Status == 413 && problem.Title == "payload-too-large",
            $"{label}: problem {problem.Status} {problem.Title}"
        );
    }

    [Test]
    public async Task RestClientStreamCompleteServerStreamReturns500InternalError()
    {
        var host = await StartCustomUploadHostAsync(
                messageLimit: 256,
                clientStreamLimit: 4096,
                (invocation, _) =>
                {
                    invocation.CompleteServerStream(SingleItemAsync(invocation.Codec));
                    return ValueTask.CompletedTask;
                }
            )
            .ConfigureAwait(false);
        try
        {
            var body = BuildFrames(new byte[8], 1);
            var answer = await SendChunkedAsync(host.Client, "/v1/items/upload", body, chunkSize: 8)
                .ConfigureAwait(false);
            Expect.That(
                answer.Status == 500,
                "CompleteServerStream on client-stream: " + answer.Status
            );
            var problem = RestHttp.ReadProblem(answer.Body);
            Expect.That(
                problem.Status == 500 && problem.Title == "internal-error",
                $"CompleteServerStream on client-stream problem: {problem.Status} {problem.Title}"
            );
        }
        finally
        {
            await host.DisposeAsync().ConfigureAwait(false);
        }
    }

    private static async IAsyncEnumerable<ReadOnlyMemory<byte>> SingleItemAsync(
        SessionCodecKind codec
    )
    {
        await Task.CompletedTask.ConfigureAwait(false);
        yield return Wires.Tick(codec, 1);
    }

    private static async Task AssertEarlyOrZeroReadJudgesRemainingFramesAsync(
        string label,
        RestInvoke invoke
    )
    {
        var host = await StartCustomUploadHostAsync(
                messageLimit: 64,
                clientStreamLimit: 512,
                invoke
            )
            .ConfigureAwait(false);
        try
        {
            var okItem = new byte[8];

            // (a) Trailing garbage after END -> 400.
            var garbage = new ArrayBufferWriter<byte>();
            FrameCodec.Write(garbage, new SessionFrame(FrameType.Message, okItem));
            FrameCodec.Write(garbage, SessionFrame.End);
            garbage.Write<byte>([0xDE, 0xAD]);
            var garbageAns = await SendChunkedAsync(
                    host.Client,
                    "/v1/items/upload",
                    garbage.WrittenMemory.ToArray(),
                    chunkSize: 7
                )
                .ConfigureAwait(false);
            Expect.That(garbageAns.Status == 400, $"{label} trailing garbage: {garbageAns.Status}");

            // (b) Oversized second frame -> 413.
            var oversized = new ArrayBufferWriter<byte>();
            FrameCodec.Write(oversized, new SessionFrame(FrameType.Message, okItem));
            FrameCodec.Write(oversized, new SessionFrame(FrameType.Message, new byte[80]));
            FrameCodec.Write(oversized, SessionFrame.End);
            var oversizedAns = await SendChunkedAsync(
                    host.Client,
                    "/v1/items/upload",
                    oversized.WrittenMemory.ToArray(),
                    chunkSize: 16
                )
                .ConfigureAwait(false);
            Expect.That(oversizedAns.Status == 413, $"{label} oversized: {oversizedAns.Status}");

            // (c) Missing END -> 400.
            var missingEnd = new ArrayBufferWriter<byte>();
            FrameCodec.Write(missingEnd, new SessionFrame(FrameType.Message, okItem));
            var missingEndAns = await SendChunkedAsync(
                    host.Client,
                    "/v1/items/upload",
                    missingEnd.WrittenMemory.ToArray(),
                    chunkSize: 7
                )
                .ConfigureAwait(false);
            Expect.That(
                missingEndAns.Status == 400,
                $"{label} missing END: {missingEndAns.Status}"
            );

            // (d) Valid END -> 200.
            var valid = BuildFrames(okItem, 2);
            var validAns = await SendChunkedAsync(
                    host.Client,
                    "/v1/items/upload",
                    valid,
                    chunkSize: 7
                )
                .ConfigureAwait(false);
            Expect.That(validAns.Status == 200, $"{label} valid END: {validAns.Status}");
        }
        finally
        {
            await host.DisposeAsync().ConfigureAwait(false);
        }
    }

    private static async Task Assert400InvalidDataAsync(
        HttpClient client,
        byte[] body,
        string label
    )
    {
        var answer = await RestHttp
            .SendAsync(
                client,
                "POST",
                "/v1/items/upload",
                "member",
                new Dictionary<string, string>
                {
                    ["content-type"] = "application/vnd.opentransport.json-frames",
                    ["accept"] = "application/json",
                },
                body
            )
            .ConfigureAwait(false);
        Expect.That(answer.Status == 400, $"{label}: status {answer.Status}");
        var problem = RestHttp.ReadProblem(answer.Body);
        Expect.That(problem.Status == 400, $"{label}: problem status {problem.Status}");
        Expect.That(problem.Title == "invalid-data", $"{label}: problem title {problem.Title}");
    }

    private static Task<UploadHost> StartCustomUploadHostAsync(
        int messageLimit,
        long clientStreamLimit,
        RestInvoke invoke
    ) => StartUploadHostCoreAsync(messageLimit, clientStreamLimit, invoke);

    private static Task<UploadHost> StartUploadHostAsync(
        int messageLimit,
        long clientStreamLimit
    ) =>
        StartUploadHostCoreAsync(
            messageLimit,
            clientStreamLimit,
            async (invocation, cancellation) =>
            {
                long totalBytes = 0;
                await foreach (
                    var frame in invocation
                        .RequestFrames.WithCancellation(cancellation)
                        .ConfigureAwait(false)
                )
                {
                    totalBytes += frame.Length;
                }

                invocation.CompleteUnary(Wires.Tick(invocation.Codec, totalBytes));
            }
        );

    private static async Task<UploadHost> StartUploadHostCoreAsync(
        int messageLimit,
        long clientStreamLimit,
        RestInvoke invoke
    )
    {
        var builder = WebApplication.CreateBuilder();
        builder.Services.AddOpenTransportRest();
        builder.WebHost.UseTestServer();
        builder.Logging.ClearProviders();
        var validator = new RestValidator();
        var app = builder.Build();
        var options = new RestHostOptions(
            ["https://app.example"],
            validator,
            messageLimit: messageLimit,
            clientStreamLimit: clientStreamLimit
        );
        app.MapOpenTransportRest(
            new RestOperation(
                "POST",
                "v1/items/upload",
                new OperationDescriptor(
                    "v1/items/upload",
                    CallShape.ClientStream,
                    [],
                    ["member"],
                    problems: [400, 413]
                ),
                invoke
            ),
            RestHost.Start(options)
        );
        await app.StartAsync().ConfigureAwait(false);
        return new UploadHost(app, app.GetTestClient());
    }

    private static byte[] BuildFrames(byte[] singlePayload, int repeat)
    {
        var writer = new ArrayBufferWriter<byte>();
        for (var i = 0; i < repeat; i++)
        {
            FrameCodec.Write(writer, new SessionFrame(FrameType.Message, singlePayload));
        }

        FrameCodec.Write(writer, SessionFrame.End);
        return writer.WrittenMemory.ToArray();
    }

    private static async Task<RestAnswer> SendChunkedAsync(
        HttpClient client,
        string target,
        byte[] body,
        int chunkSize
    )
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, target);
        request.Headers.TryAddWithoutValidation("Authorization", "Bearer member");
        request.Headers.TryAddWithoutValidation("Accept", "application/json");
        using var stream = new ChunkedReadStream(body, chunkSize);
        var content = new StreamContent(stream);
        content.Headers.ContentType = MediaTypeHeaderValue.Parse(
            "application/vnd.opentransport.json-frames"
        );
        request.Content = content;

        using var response = await client.SendAsync(request).ConfigureAwait(false);
        var bytes = await response.Content.ReadAsByteArrayAsync().ConfigureAwait(false);
        var headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var header in response.Headers)
        {
            headers[header.Key] = string.Join(", ", header.Value);
        }

        foreach (var header in response.Content.Headers)
        {
            headers[header.Key] = string.Join(", ", header.Value);
        }

        return new RestAnswer((int)response.StatusCode, headers, bytes);
    }

    private sealed class UploadHost(WebApplication app, HttpClient client) : IAsyncDisposable
    {
        internal HttpClient Client { get; } = client;

        public async ValueTask DisposeAsync()
        {
            Client.Dispose();
            await app.DisposeAsync().ConfigureAwait(false);
        }
    }

    private sealed class DenyingClientStreamRateLimiter : IOpenTransportRateLimiter
    {
        internal CallRateLimitContext? LastContext { get; private set; }

        public ValueTask<bool> AllowAsync(
            CallRateLimitContext context,
            CancellationToken cancellationToken
        )
        {
            _ = cancellationToken;
            LastContext = context;
            return new(false);
        }
    }

    private sealed class ChunkedReadStream(byte[] data, int maxChunk) : Stream
    {
        private int _position;
        private int _readCalls;

        internal int ReadCalls => Volatile.Read(ref _readCalls);

        public override bool CanRead => true;

        public override bool CanSeek => false;

        public override bool CanWrite => false;

        public override long Length => throw new NotSupportedException();

        public override long Position
        {
            get => throw new NotSupportedException();
            set => throw new NotSupportedException();
        }

        public override void Flush() { }

        public override int Read(byte[] buffer, int offset, int count) =>
            Read(buffer.AsSpan(offset, count));

        public override int Read(Span<byte> buffer)
        {
            Interlocked.Increment(ref _readCalls);
            var remaining = data.Length - _position;
            if (remaining <= 0)
            {
                return 0;
            }

            var take = Math.Min(Math.Min(remaining, maxChunk), buffer.Length);
            data.AsSpan(_position, take).CopyTo(buffer);
            _position += take;
            return take;
        }

        public override ValueTask<int> ReadAsync(
            Memory<byte> buffer,
            CancellationToken cancellationToken = default
        ) => new(Read(buffer.Span));

        public override Task<int> ReadAsync(
            byte[] buffer,
            int offset,
            int count,
            CancellationToken cancellationToken
        ) => Task.FromResult(Read(buffer, offset, count));

        public override long Seek(long offset, SeekOrigin origin) =>
            throw new NotSupportedException();

        public override void SetLength(long value) => throw new NotSupportedException();

        public override void Write(byte[] buffer, int offset, int count) =>
            throw new NotSupportedException();
    }

    private sealed class StaticBodyPipeFeature(PipeReader reader) : IRequestBodyPipeFeature
    {
        public PipeReader Reader { get; } = reader;
    }

    private sealed class SignallingPipeReader(
        PipeReader inner,
        int targetReadCall,
        TaskCompletionSource reached
    ) : PipeReader
    {
        private int _readCalls;

        public override void AdvanceTo(SequencePosition consumed) => inner.AdvanceTo(consumed);

        public override void AdvanceTo(SequencePosition consumed, SequencePosition examined) =>
            inner.AdvanceTo(consumed, examined);

        public override void CancelPendingRead() => inner.CancelPendingRead();

        public override void Complete(Exception? exception = null) => inner.Complete(exception);

        public override ValueTask<ReadResult> ReadAsync(
            CancellationToken cancellationToken = default
        )
        {
            if (Interlocked.Increment(ref _readCalls) == targetReadCall)
            {
                reached.TrySetResult();
            }

            return inner.ReadAsync(cancellationToken);
        }

        public override bool TryRead(out ReadResult result) => inner.TryRead(out result);
    }

    private sealed class Throwing413PipeReader(bool throwOnRead, byte[] initialPayload) : PipeReader
    {
        public override void AdvanceTo(SequencePosition consumed) =>
            throw new BadHttpRequestException(
                "Request body too large.",
                StatusCodes.Status413PayloadTooLarge
            );

        public override void AdvanceTo(SequencePosition consumed, SequencePosition examined) =>
            throw new BadHttpRequestException(
                "Request body too large.",
                StatusCodes.Status413PayloadTooLarge
            );

        public override void CancelPendingRead() { }

        public override void Complete(Exception? exception = null) { }

        public override ValueTask<ReadResult> ReadAsync(
            CancellationToken cancellationToken = default
        )
        {
            _ = cancellationToken;
            if (throwOnRead)
            {
                throw new BadHttpRequestException(
                    "Request body too large.",
                    StatusCodes.Status413PayloadTooLarge
                );
            }

            return new(new ReadResult(new ReadOnlySequence<byte>(initialPayload), false, true));
        }

        public override bool TryRead(out ReadResult result)
        {
            result = default;
            return false;
        }
    }
}
