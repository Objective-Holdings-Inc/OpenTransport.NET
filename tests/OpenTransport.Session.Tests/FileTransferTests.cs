// Copyright (c) 2026 Objective Holdings Inc.
// SPDX-License-Identifier: LicenseRef-Objective-Holdings-SAL-1.0
// Source-available, not open source. Use is subject to LICENSE.md in the repository root.
using System;
using System.Buffers;
using System.Text;
using OpenTransport.Serialization;
using OpenTransport.Serialization.Tests;
using TUnit.Core;

namespace OpenTransport.Session.Tests;

internal sealed class FileTransferTests
{
    /// <summary>
    /// The <c>FileHead</c> object of a <c>MESSAGE</c> (OT-SES-113): the bytes of draft vectors/session.json
    /// <c>frame.golden.file-head.msgpack</c> and <c>frame.golden.file-head.json</c>, less the frame header. The chunk
    /// is not a <c>FilePart</c> of a <c>MESSAGE</c>: its bytes are a <c>DATA</c> payload (OT-SES-114), see DataFrameTests.
    /// </summary>
    [Test]
    public void FilePartHeadMatchesTheSessionFileHeadVector()
    {
        var head = new FilePart.Head(5, "application/pdf", "a.pdf");
        var headBuf = new ArrayBufferWriter<byte>();
        Expect.That(
            ProtocolCodec.WriteFilePart(SessionCodecKind.MessagePack, headBuf, head)
                == WireReason.None,
            "write head msgpack"
        );
        Expect.That(
            Convert.ToHexStringLower(headBuf.WrittenSpan)
                == "9305af6170706c69636174696f6e2f706466a5612e706466",
            "head msgpack hex mismatch: " + Convert.ToHexStringLower(headBuf.WrittenSpan)
        );
        Expect.That(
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
                    },
            "read head msgpack"
        );

        var unnamed = new FilePart.Head(null, "application/pdf", null);
        var unnamedBuf = new ArrayBufferWriter<byte>();
        Expect.That(
            ProtocolCodec.WriteFilePart(SessionCodecKind.MessagePack, unnamedBuf, unnamed)
                == WireReason.None,
            "write unnamed head msgpack"
        );
        Expect.That(
            Convert.ToHexStringLower(unnamedBuf.WrittenSpan)
                == "93c0af6170706c69636174696f6e2f706466c0",
            "unnamed head msgpack hex mismatch: " + Convert.ToHexStringLower(unnamedBuf.WrittenSpan)
        );

        var jsonBuf = new ArrayBufferWriter<byte>();
        Expect.That(
            ProtocolCodec.WriteFilePart(SessionCodecKind.Json, jsonBuf, head) == WireReason.None,
            "write head json"
        );
        Expect.That(
            Encoding.UTF8.GetString(jsonBuf.WrittenSpan)
                == "{\"contentLength\":5,\"contentType\":\"application/pdf\",\"fileName\":\"a.pdf\"}",
            "head json mismatch: " + Encoding.UTF8.GetString(jsonBuf.WrittenSpan)
        );
        Expect.That(
            ProtocolCodec.ReadFilePart(
                SessionCodecKind.Json,
                jsonBuf.WrittenSpan,
                out var readJsonHead
            ) == WireReason.None
                && readJsonHead
                    is FilePart.Head
                    {
                        ContentLength: 5,
                        ContentType: "application/pdf",
                        FileName: "a.pdf"
                    },
            "read head json"
        );
    }

    [Test]
    public void ActiveMediaTypesAndFileNamesFollowSpec()
    {
        Expect.That(FileContract.IsActiveMediaType("text/html"), "text/html");
        Expect.That(FileContract.IsActiveMediaType("application/xhtml+xml"), "xhtml+xml");
        Expect.That(FileContract.IsActiveMediaType("image/svg+xml"), "svg+xml");
        Expect.That(FileContract.IsActiveMediaType("application/vnd.custom+xml"), "+xml");
        Expect.That(FileContract.IsActiveMediaType("text/javascript"), "text/javascript");
        Expect.That(FileContract.IsActiveMediaType("application/javascript"), "app/javascript");
        Expect.That(!FileContract.IsActiveMediaType("application/pdf"), "pdf safe");
        Expect.That(!FileContract.IsActiveMediaType("image/png"), "png safe");

        Expect.That(FileContract.IsValidFileName("report.pdf"), "valid name");
        Expect.That(!FileContract.IsValidFileName(""), "empty");
        Expect.That(!FileContract.IsValidFileName("."), "dot");
        Expect.That(!FileContract.IsValidFileName(".."), "dotdot");
        Expect.That(!FileContract.IsValidFileName("a/b.pdf"), "slash");
        Expect.That(!FileContract.IsValidFileName("a\\b.pdf"), "backslash");
        Expect.That(!FileContract.IsValidFileName("a\0b.pdf"), "nul");
        Expect.That(!FileContract.IsValidFileName("a\u202eb.pdf"), "bidi override");
        Expect.That(!FileContract.IsValidFileName(new string('x', 256)), "too long");
    }

    [Test]
    public void FileTransferJudgeEnforcesOrderLimitsAndOverflowSafety()
    {
        var upload = FileContract.ForUpload(
            ["application/pdf", "image/png"],
            maxFileBytes: 10,
            maxTotalBytes: 12,
            minFiles: 1,
            maxFiles: 2
        );
        var judge = new FileTransferJudge(upload, isDownload: false);

        Expect.That(
            judge.OnChunk(new FilePart.Chunk(new byte[] { 1 }))
                is { Status: 400, Detail: ProblemCodes.FileDetail.DataBeforeHead },
            "chunk before head"
        );
        Expect.That(
            judge.OnEnd() is { Status: 400, Detail: ProblemCodes.FileDetail.TooFewFiles },
            "minFiles"
        );

        Expect.That(
            judge.OnHead(new FilePart.Head(null, "text/html", null))
                is { Status: 400, Title: "unsupported-media-type" },
            "disallowed media type"
        );
        Expect.That(
            judge.OnHead(new FilePart.Head(null, "application/pdf", "../evil.pdf"))
                is { Status: 400, Detail: ProblemCodes.FileDetail.FileNameCharacter },
            "bad file name"
        );
        Expect.That(
            judge.OnHead(new FilePart.Head(-1, "application/pdf", null))
                is { Status: 400, Detail: ProblemCodes.FileDetail.NegativeLength },
            "negative length"
        );

        Expect.That(
            judge.OnHead(new FilePart.Head(5, "application/pdf", "a.pdf")) is null,
            "head 1"
        );
        Expect.That(
            judge.OnChunk(new FilePart.Chunk(ReadOnlyMemory<byte>.Empty))
                is { Status: 400, Detail: ProblemCodes.FileDetail.EmptyData },
            "empty chunk"
        );
        Expect.That(judge.OnChunk(new FilePart.Chunk(new byte[] { 1, 2, 3 })) is null, "chunk 1a");
        Expect.That(
            judge.OnHead(new FilePart.Head(1, "image/png", "b.png"))
                is { Status: 400, Detail: ProblemCodes.FileDetail.FileTooShort },
            "short previous file"
        );
        Expect.That(
            judge.OnChunk(new FilePart.Chunk(new byte[] { 4, 5, 6 }))
                is { Status: 400, Detail: ProblemCodes.FileDetail.FileTooLong },
            "past declared length"
        );
        Expect.That(judge.OnChunk(new FilePart.Chunk(new byte[] { 4, 5 })) is null, "chunk 1b");
        Expect.That(
            judge.OnHead(new FilePart.Head(long.MaxValue, "image/png", "big.png"))
                is {
                    Status: 413,
                    Title: "payload-too-large",
                    Detail: ProblemCodes.FileDetail.FileTooLarge,
                },
            "overflow-safe maxFileBytes"
        );
        Expect.That(
            judge.OnHead(new FilePart.Head(8, "image/png", "big2.png"))
                is {
                    Status: 413,
                    Title: "payload-too-large",
                    Detail: ProblemCodes.FileDetail.FilesTooLarge,
                },
            "overflow-safe maxTotalBytes"
        );
        Expect.That(judge.OnHead(new FilePart.Head(7, "image/png", "b.png")) is null, "head 2");
        Expect.That(
            judge.OnChunk(new FilePart.Chunk(new byte[] { 1, 2, 3, 4, 5, 6, 7 })) is null,
            "chunk 2"
        );
        Expect.That(
            judge.OnHead(new FilePart.Head(0, "image/png", "c.png"))
                is { Status: 400, Detail: ProblemCodes.FileDetail.TooManyFiles },
            "maxFiles"
        );
        Expect.That(judge.OnEnd() is null, "valid end");
    }
}
