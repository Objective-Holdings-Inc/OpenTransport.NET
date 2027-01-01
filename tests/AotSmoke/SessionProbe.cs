// Copyright (c) 2026 Objective Holdings Inc.
// SPDX-License-Identifier: LicenseRef-Objective-Holdings-SAL-1.0
// Source-available, not open source. Use is subject to LICENSE.md in the repository root.
using System;
using System.Buffers;
using System.Threading;
using System.Threading.Tasks;
using OpenTransport.Serialization;
using OpenTransport.Session;

namespace OpenTransport.AotSmoke;

/// <summary>A Native AOT probe of the session frame codec: write and read one HELLO.</summary>
internal static class SessionProbe
{
    // The origin is null, so no policy is consulted and the accept completes at once; IsCompleted is checked first.
    private static int CompletedStatus(ValueTask<SessionConnectResponse> accept) =>
        accept.IsCompleted ? accept.GetAwaiter().GetResult().Status : -1;

    internal static void Run(Action<string, bool> check)
    {
        var payload = new ArrayBufferWriter<byte>();
        var reason = ProtocolCodec.WriteHello(
            SessionCodecKind.MessagePack,
            payload,
            new Hello("2.1")
        );
        var frameBytes = new ArrayBufferWriter<byte>();
        FrameCodec.Write(frameBytes, new SessionFrame(FrameType.Hello, payload.WrittenMemory));
        var read = FrameCodec.TryRead(
            frameBytes.WrittenSpan,
            SessionTransportKind.WebTransport,
            SessionLimits.MessagePayload,
            out var frame,
            out var consumed
        );
        check("session frame hello write", reason == WireReason.None);
        check(
            "session frame hello read",
            read == FrameReason.None
                && frame is { Type: FrameType.Hello }
                && consumed == frameBytes.WrittenCount
        );
        check(
            "session connect exact mount",
            CompletedStatus(
                SessionConnect.AcceptAsync(
                    new SessionConnectRequest(
                        SessionTransportKind.WebTransport,
                        "/desk/.well-known/desk",
                        [ProtocolTokens.MessagePack],
                        null,
                        false
                    ),
                    "desk/.well-known/desk",
                    [],
                    null,
                    true,
                    CancellationToken.None
                )
            ) == 200
        );
        check(
            "session refresh schedule 300s",
            RefreshSchedule.Delay(TimeSpan.FromSeconds(300), TimeSpan.FromMinutes(5))
                == TimeSpan.FromSeconds(150)
        );
        check(
            "session base address injected, verbatim",
            SessionBaseAddress
                .Resolve(
                    null,
                    "https://session-config.example/desk",
                    static _ => "https://session-env.example:9443/desk"
                )
                .OriginalString == "https://session-env.example:9443/desk"
        );
        check("session base address missing refused", BaseAddressMissingIsRefused());

        var head = new FilePart.Head(5, "application/pdf", "a.pdf");
        var headBuf = new ArrayBufferWriter<byte>();
        check(
            "file-part head write",
            ProtocolCodec.WriteFilePart(SessionCodecKind.MessagePack, headBuf, head)
                == WireReason.None
        );
        check(
            "file-part head read",
            ProtocolCodec.ReadFilePart(
                SessionCodecKind.MessagePack,
                headBuf.WrittenSpan,
                out var readHead
            ) == WireReason.None
                && readHead
                    is FilePart.Head
                    {
                        ContentLength: 5,
                        ContentType: "application/pdf",
                        FileName: "a.pdf"
                    }
        );
        check(
            "file message limit floor",
            SessionFileStream.MaxChunkBytes(SessionLimits.FileMessageLimitFloorBytes) > 0
        );
        check(
            "file contract upload",
            FileContract
                .ForUpload(["application/pdf"], maxFileBytes: 10, maxTotalBytes: 10, maxFiles: 1)
                .AllowsMediaType("application/pdf")
        );
    }

    private static bool BaseAddressMissingIsRefused()
    {
        try
        {
            _ = SessionBaseAddress.Resolve(null, null, static _ => null);
            return false;
        }
        catch (InvalidOperationException error)
        {
            return error.Message.Contains("OT_BASE_ADDRESS", StringComparison.Ordinal)
                && error.Message.Contains("OpenTransport:BaseAddress", StringComparison.Ordinal);
        }
    }
}
