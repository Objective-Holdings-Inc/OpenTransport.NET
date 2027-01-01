// Copyright (c) 2026 Objective Holdings Inc.
// SPDX-License-Identifier: LicenseRef-Objective-Holdings-SAL-1.0
// Source-available, not open source. Use is subject to LICENSE.md in the repository root.
using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Http;
using OpenTransport.Serialization;
using OpenTransport.Session;
using OpenTransport.Session.Tests;
using TUnit.Core;

namespace OpenTransport.Session.Rest.Tests;

// The body reader of a file-upload (OT-SES-814 to OT-SES-816, OT-SES-815, OT-SES-821), tested on the bytes
// that the request carries. Each refusal is asserted by its status and its detail.
internal sealed class FileUploadBodyTests
{
    private const string Boundary = "b";
    private const int DefaultMessageLimit = 4_194_304;

    [Test]
    public async Task RawFileNameIsPercentDecodedUtf8_OtSes815_821()
    {
        var items = await ItemsAsync(
                "text/plain",
                Bytes("abc"),
                "attachment; filename*=UTF-8''%C3%A9t%C3%A9.txt"
            )
            .ConfigureAwait(false);

        Expect.That(items.Count == 3, $"raw items: {items.Count}");
        Expect.That(items[0].Span[1] == FileUploadItems.FormRaw, "the form is raw");
        var head = Head(items[1]);
        Expect.That(head.FileName == "été.txt", $"raw name: {head.FileName}");
        Expect.That(head.ContentType == "text/plain", $"raw type: {head.ContentType}");
        Expect.That(head.ContentLength == 3, $"raw length: {head.ContentLength}");
        Expect.That(Data(items[2]) == "abc", "raw bytes");
    }

    [Test]
    public async Task RawWithoutDispositionHasNoName_OtSes815()
    {
        var items = await ItemsAsync("text/plain", Bytes("")).ConfigureAwait(false);

        Expect.That(items.Count == 2, $"an empty raw file has no data: {items.Count}");
        Expect.That(Head(items[1]).FileName is null, "no name");
    }

    [Test]
    public async Task RawLowercaseHexIsRefusedAsFileName_OtSes821()
    {
        var refusal = await RefusalAsync(
                "text/plain",
                Bytes("abc"),
                "attachment; filename*=UTF-8''%c3%a9.txt"
            )
            .ConfigureAwait(false);

        AssertRefused(refusal, 400, ProblemCodes.FileDetail.NonCanonicalText);
    }

    [Test]
    public async Task RawSecondFieldIsRefusedAsFileName_OtSes815()
    {
        var refusal = await RefusalAsync(
                "text/plain",
                Bytes("abc"),
                "attachment; filename*=UTF-8''a.txt; x=1"
            )
            .ConfigureAwait(false);

        AssertRefused(refusal, 400, ProblemCodes.FileDetail.MalformedContentDisposition);
    }

    [Test]
    public async Task MultipartNonAsciiNameIsRawUtf8InsideTheQuotes_OtSes816()
    {
        var body = Form(
            "Content-Disposition: form-data; name=\"file\"; filename=\"été.txt\"\r\nContent-Type: text/plain\r\n\r\nhi"
        );

        var items = await ItemsAsync("multipart/form-data; boundary=" + Boundary, body)
            .ConfigureAwait(false);

        Expect.That(items[0].Span[1] == FileUploadItems.FormMultipart, "the form is multipart");
        var head = Head(items[1]);
        Expect.That(head.FileName == "été.txt", $"multipart name: {head.FileName}");
        Expect.That(items[1].Span[1] == FileUploadItems.PartFile, "a file part");
        Expect.That(Data(items[2]) == "hi", "the file bytes");
    }

    [Test]
    public async Task MultipartPercentTwoTwoIsAQuote_OtSes816()
    {
        var body = Form(
            "Content-Disposition: form-data; name=\"file\"; filename=\"a%22b.txt\"\r\n\r\nhi"
        );

        var items = await ItemsAsync("multipart/form-data; boundary=" + Boundary, body)
            .ConfigureAwait(false);

        Expect.That(Head(items[1]).FileName == "a\"b.txt", $"%22: {Head(items[1]).FileName}");
    }

    [Test]
    public async Task MultipartFilenameStarIsRefusedAsSyntax_OtSes816()
    {
        var body = Form(
            "Content-Disposition: form-data; name=\"file\"; filename*=UTF-8''a.txt\r\n\r\nhi"
        );

        var refusal = await RefusalAsync("multipart/form-data; boundary=" + Boundary, body)
            .ConfigureAwait(false);

        AssertRefused(refusal, 400, ProblemCodes.FileDetail.ExtendedFileName);
    }

    [Test]
    public async Task MultipartPreambleAtTheCapIsIgnored_OtSes816()
    {
        var preamble = new string('x', 16_382) + "\r\n";
        var body = Bytes(
            preamble
                + "--"
                + Boundary
                + "\r\nContent-Disposition: form-data; name=\"file\"\r\n\r\nhi\r\n--"
                + Boundary
                + "--\r\n"
        );

        var items = await ItemsAsync("multipart/form-data; boundary=" + Boundary, body)
            .ConfigureAwait(false);

        Expect.That(items.Count == 3, $"a preamble of 16,384 bytes is ignored: {items.Count}");
    }

    [Test]
    public async Task MultipartPreambleOverTheCapIsTooLarge_OtSes816()
    {
        var preamble = new string('x', 16_383) + "\r\n";
        var body = Bytes(preamble + "--" + Boundary + "--\r\n");

        var refusal = await RefusalAsync("multipart/form-data; boundary=" + Boundary, body)
            .ConfigureAwait(false);

        AssertRefused(refusal, 413, null);
    }

    [Test]
    public async Task MultipartEpilogueOverTheCapIsTooLarge_OtSes816()
    {
        var epilogue = new string('e', 16_385);
        var body = Bytes("--" + Boundary + "--\r\n" + epilogue);

        var refusal = await RefusalAsync("multipart/form-data; boundary=" + Boundary, body)
            .ConfigureAwait(false);

        AssertRefused(refusal, 413, null);
    }

    [Test]
    public async Task MultipartDelimiterLineOverOneHundredBytesIsTooLarge_OtSes816()
    {
        var body = Bytes("--" + Boundary + new string(' ', 101) + "\r\n--" + Boundary + "--\r\n");

        var refusal = await RefusalAsync("multipart/form-data; boundary=" + Boundary, body)
            .ConfigureAwait(false);

        AssertRefused(refusal, 413, null);
    }

    [Test]
    public async Task MultipartBodyWithoutCloseDelimiterIsMissingEnd_OtSes816()
    {
        var body = Bytes(
            "--" + Boundary + "\r\nContent-Disposition: form-data; name=\"file\"\r\n\r\nhi"
        );

        var refusal = await RefusalAsync("multipart/form-data; boundary=" + Boundary, body)
            .ConfigureAwait(false);

        AssertRefused(refusal, 400, ProblemCodes.FileDetail.MissingCloseDelimiter);
    }

    [Test]
    public async Task MultipartPartNamedOtherIsFileOrder_OtSes816()
    {
        var body = Form("Content-Disposition: form-data; name=\"other\"\r\n\r\nhi");

        var refusal = await RefusalAsync("multipart/form-data; boundary=" + Boundary, body)
            .ConfigureAwait(false);

        AssertRefused(refusal, 400, ProblemCodes.FileDetail.UnknownPart);
    }

    [Test]
    public async Task MultipartFoldedHeaderIsSyntax_OtSes816()
    {
        var body = Form("Content-Disposition: form-data;\r\n name=\"file\"\r\n\r\nhi");

        var refusal = await RefusalAsync("multipart/form-data; boundary=" + Boundary, body)
            .ConfigureAwait(false);

        AssertRefused(refusal, 400, ProblemCodes.FileDetail.MalformedPartHeader);
    }

    [Test]
    public async Task MultipartTwoContentDispositionsAreSyntax_OtSes816()
    {
        var body = Form(
            "Content-Disposition: form-data; name=\"file\"\r\nContent-Disposition: form-data; name=\"file\"\r\n\r\nhi"
        );

        var refusal = await RefusalAsync("multipart/form-data; boundary=" + Boundary, body)
            .ConfigureAwait(false);

        AssertRefused(refusal, 400, ProblemCodes.FileDetail.RepeatedPartHeader);
    }

    [Test]
    public async Task MultipartSeventeenHeaderFieldsAreTooLarge_OtSes816()
    {
        var fields = new StringBuilder("Content-Disposition: form-data; name=\"file\"");
        for (var i = 0; i < 16; i++)
        {
            fields.Append("\r\nX-Field-").Append(i).Append(": v");
        }

        var refusal = await RefusalAsync(
                "multipart/form-data; boundary=" + Boundary,
                Form(fields.ToString() + "\r\n\r\nhi")
            )
            .ConfigureAwait(false);

        AssertRefused(refusal, 413, null);
    }

    [Test]
    public async Task MultipartBase64TransferEncodingIsUnsupported_OtSes816()
    {
        var body = Form(
            "Content-Disposition: form-data; name=\"file\"\r\nContent-Transfer-Encoding: base64\r\n\r\naGk="
        );

        var refusal = await RefusalAsync("multipart/form-data; boundary=" + Boundary, body)
            .ConfigureAwait(false);

        AssertRefused(refusal, 400, null);
    }

    [Test]
    public async Task MultipartZeroFilesIsTheMarkerOnly_OtSes816()
    {
        var items = await ItemsAsync(
                "multipart/form-data; boundary=" + Boundary,
                Bytes("--" + Boundary + "--\r\n")
            )
            .ConfigureAwait(false);

        Expect.That(items.Count == 1, $"zero files: {items.Count} items");
    }

    [Test]
    public async Task MultipartEmptyFileIsItsHeadOnly_OtSes816()
    {
        var body = Form("Content-Disposition: form-data; name=\"file\"\r\n\r\n");

        var items = await ItemsAsync("multipart/form-data; boundary=" + Boundary, body)
            .ConfigureAwait(false);

        Expect.That(items.Count == 2, $"an empty file: {items.Count} items");
    }

    [Test]
    public async Task MultipartWithoutBoundaryIsUnsupportedMediaType_OtSes816()
    {
        var refusal = await RefusalAsync("multipart/form-data", Bytes("--b--\r\n"))
            .ConfigureAwait(false);

        AssertRefused(refusal, 400, null);
        Expect.That(
            refusal!.Type.EndsWith("unsupported-media-type", StringComparison.Ordinal),
            "the type"
        );
    }

    // The request part's filename is not a file: a browser writes one for a Blob part. It is not checked (OT-SES-816).
    [Test]
    public async Task RequestPartFileNameIsIgnoredAndNotChecked_OtSes816()
    {
        var body = Bytes(
            "--b\r\nContent-Disposition: form-data; name=\"request\"; filename=\"a/b\"\r\nContent-Type: application/json\r\n\r\n{}\r\n"
                + "--b\r\nContent-Disposition: form-data; name=\"file\"; filename=\"f.txt\"\r\nContent-Type: text/plain\r\n\r\nhi\r\n--b--\r\n"
        );

        var items = await ItemsAsync("multipart/form-data; boundary=" + Boundary, body)
            .ConfigureAwait(false);

        Expect.That(items.Count == 4, $"marker, request, head and data: {items.Count}");
        Expect.That(
            items[1].Span[FileUploadItems.PartOffset] == FileUploadItems.PartRequest,
            "the request part"
        );
        Expect.That(
            Encoding.UTF8.GetString(items[1].Span[FileUploadItems.HeaderLength..]) == "{}",
            "the request bytes"
        );
        Expect.That(Head(items[2]).FileName == "f.txt", "the file after the request");
    }

    private static async Task<List<ReadOnlyMemory<byte>>> ItemsAsync(
        string contentType,
        byte[] body,
        string? disposition = null
    )
    {
        var context = new DefaultHttpContext();
        context.Request.Body = new MemoryStream(body);
        context.Request.ContentType = contentType;
        context.Request.ContentLength = body.Length;
        if (disposition is not null)
        {
            context.Request.Headers["Content-Disposition"] = disposition;
        }

        var items = new List<ReadOnlyMemory<byte>>();
        await foreach (
            var item in FileUploadBody
                .Read(context.Request, DefaultMessageLimit)
                .ConfigureAwait(false)
        )
        {
            items.Add(item);
        }

        return items;
    }

    private static async Task<Problem?> RefusalAsync(
        string contentType,
        byte[] body,
        string? disposition = null
    )
    {
        try
        {
            await ItemsAsync(contentType, body, disposition).ConfigureAwait(false);
        }
        catch (ProblemException ex)
        {
            return ex.Problem;
        }

        return null;
    }

    private static void AssertRefused(Problem? refusal, int status, string? detail)
    {
        Expect.That(refusal is not null, "the body was accepted; it is refused");
        Expect.That(refusal!.Status == status, $"status {refusal.Status}, expected {status}");
        Expect.That(
            detail is null || refusal.Detail == detail,
            $"detail {refusal.Detail}, expected {detail}"
        );
    }

    private static FilePart.Head Head(ReadOnlyMemory<byte> item)
    {
        var reason = ProtocolCodec.ReadFilePart(
            SessionCodecKind.Json,
            item.Span.Slice(FileUploadItems.HeaderLength),
            out var part
        );
        Expect.That(reason == WireReason.None && part is FilePart.Head, $"head: {reason}");
        return (FilePart.Head)part!;
    }

    private static string Data(ReadOnlyMemory<byte> item)
    {
        Expect.That(item.Span[0] == (byte)FrameType.Data, "a DATA item");
        return Encoding.UTF8.GetString(item.Span.Slice(FileUploadItems.HeaderLength));
    }

    [Test]
    public async Task RepeatedContentTypeHeaderIsRefused_OtSes816()
    {
        var context = new DefaultHttpContext();
        context.Request.Headers.Append("Content-Type", "multipart/form-data; boundary=abc");
        context.Request.Headers.Append("Content-Type", "foo");
        context.Request.Body = new MemoryStream(Bytes("--abc--\r\n"));
        Problem? refusal = null;
        try
        {
            await foreach (
                var _ in FileUploadBody
                    .Read(context.Request, DefaultMessageLimit)
                    .ConfigureAwait(false)
            ) { }
        }
        catch (ProblemException ex)
        {
            refusal = ex.Problem;
        }

        AssertRefused(refusal, 400, null);
        Expect.That(refusal!.Title == "unsupported-media-type", refusal.Title);
    }

    [Test]
    [Arguments("multipart/form-data; boundary=a b")]
    [Arguments("multipart/form-data; boundary=a/b")]
    [Arguments("multipart/form-data; boundary=a:b")]
    [Arguments("multipart/form-data; boundary=a,b")]
    [Arguments("multipart/form-data; boundary=\"a\"b\"")]
    public async Task UnquotedNonTokenOrInteriorQuoteBoundaryIsRefused_OtSes816(string contentType)
    {
        var refusal = await RefusalAsync(contentType, Bytes("--a--\r\n")).ConfigureAwait(false);
        AssertRefused(refusal, 400, null);
        Expect.That(refusal!.Title == "unsupported-media-type", refusal.Title);
    }

    [Test]
    public async Task SingleReadOversizedPreambleWithoutBoundaryIs413_OtSes816()
    {
        var body = new byte[16_385];
        Array.Fill(body, (byte)'x');
        var refusal = await RefusalAsync("multipart/form-data; boundary=" + Boundary, body)
            .ConfigureAwait(false);
        AssertRefused(refusal, 413, ProblemCodes.FileDetail.PreambleTooLarge);
    }

    [Test]
    public async Task CloseDelimiterAt101BytesWithoutCrLfIs413_OtSes816()
    {
        var body = Bytes("--" + Boundary + "--" + new string(' ', 99));
        var refusal = await RefusalAsync("multipart/form-data; boundary=" + Boundary, body)
            .ConfigureAwait(false);
        AssertRefused(refusal, 413, ProblemCodes.FileDetail.DelimiterTooLong);
    }

    [Test]
    public async Task UnterminatedPartHeaderAt16385BytesAtEofIs413_OtSes816()
    {
        var body = Bytes("--" + Boundary + "\r\nX-Big: " + new string('a', 16_378));
        var refusal = await RefusalAsync("multipart/form-data; boundary=" + Boundary, body)
            .ConfigureAwait(false);
        AssertRefused(refusal, 413, ProblemCodes.FileDetail.PartHeadersTooLarge);
    }

    [Test]
    public async Task FileNameValidationDefersToJudgeForOtSes325Priority()
    {
        var items = await ItemsAsync(
                "application/octet-stream",
                Bytes("abc"),
                "attachment; filename*=UTF-8''..%2Fx"
            )
            .ConfigureAwait(false);
        var head = Head(items[1]);
        Expect.That(head.FileName == "../x", $"head.FileName={head.FileName}");
        var contract = FileContract.ForUpload(["text/plain"], maxFileBytes: 10, maxTotalBytes: 10);
        var judge = new FileTransferJudge(contract, isDownload: false);
        var fault = judge.OnHead(head);
        Expect.That(
            fault is { Status: 400, Title: "unsupported-media-type" },
            $"expected unsupported-media-type before file-name-character, got {fault?.Title}/{fault?.Detail}"
        );
    }

    [Test]
    public async Task UnquotedNonTokenIgnoredDispositionParamIsMalformed_OtSes816()
    {
        var body = Form(
            "Content-Disposition: form-data; name=\"file\"; foo=bar baz\r\nContent-Type: text/plain\r\n\r\nhi"
        );
        var refusal = await RefusalAsync("multipart/form-data; boundary=" + Boundary, body)
            .ConfigureAwait(false);
        AssertRefused(refusal, 400, ProblemCodes.FileDetail.MalformedPartHeader);
    }

    private static byte[] Bytes(string text) => Encoding.UTF8.GetBytes(text);

    // A multipart body: each part is its header fields, a blank line, and its body.
    private static byte[] Form(string part) =>
        Bytes("--" + Boundary + "\r\n" + part + "\r\n--" + Boundary + "--\r\n");
}
