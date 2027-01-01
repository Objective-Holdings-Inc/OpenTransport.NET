using System;
using System.Buffers;
using System.Collections.Generic;
using System.IO.Pipelines;
using System.Runtime.CompilerServices;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Primitives;
using OpenTransport.Serialization;
using OpenTransport.Session;

namespace OpenTransport.Session.Rest;

/// <summary>
/// Reads the body of a <c>file-upload</c> in the form its <c>Content-Type</c> names (OT-SES-814 to OT-SES-816) and
/// yields the items the generated upload loop reads. The generated code, which knows from the catalog whether the
/// operation has a <c>request</c> and how many files it takes, decides whether the form is the one the operation
/// requires; this reader only decides how the bytes are read.
/// </summary>
/// <remarks>
/// <para>
/// Each item is <c>[tag][part][codec][payload]</c>. The tag is a <see cref="FrameType"/>: <c>Open</c> is the form
/// (<see cref="FileUploadItems.FormRaw"/> or <see cref="FileUploadItems.FormMultipart"/>, the first item); <c>Message</c> is a part, its
/// <see cref="FilePart.Head"/> (encoded in JSON) or the request (encoded in the codec of its <c>Content-Type</c>);
/// <c>Data</c> is a chunk of a file. The part is one of <see cref="FileUploadItems.PartNone"/>, <see cref="FileUploadItems.PartRequest"/>,
/// <see cref="FileUploadItems.PartFile"/> or <see cref="FileUploadItems.PartFiles"/>.
/// </para>
/// <para>
/// The body is read through one bounded buffer. A header line, the delimiter line and the preamble are held to their
/// limits before they are copied past them, and a file is handed on in chunks of at most 64 KiB, never held whole.
/// </para>
/// </remarks>
internal static class FileUploadBody
{
    private const int Capacity = 70_000;
    private const int MaxChunkBytes = 65_536;
    private const int MaxPrologueBytes = 16_384;
    private const int MaxHeaderBytes = 16_384;
    private const int MaxHeaderFields = 16;
    private const int MaxDelimiterTextBytes = 100;
    private const int MaxBoundaryBytes = 70;
    private const string DefaultPartContentType = "text/plain";
    private const string RawDispositionPrefix = "attachment; filename*=UTF-8''";
    private const string FormDataType = "form-data";
    private const string MultipartType = "multipart/form-data";
    private const string InvalidData = "invalid-data";
    private const string UnsupportedMediaType = "unsupported-media-type";

    private static readonly byte[] CrLf = Encoding.ASCII.GetBytes("\r\n");

    /// <summary>Reads the body of a <c>file-upload</c> request. Nothing is read before the first item is asked for.</summary>
    internal static async IAsyncEnumerable<ReadOnlyMemory<byte>> Read(
        HttpRequest request,
        int messageLimit,
        [EnumeratorCancellation] CancellationToken cancellation = default
    )
    {
        if (request.Headers.ContentEncoding.Count > 0)
        {
            throw Refuse(UnsupportedMediaType);
        }

        if (request.Headers.ContentType.Count != 1)
        {
            throw Refuse(UnsupportedMediaType);
        }

        var contentType = request.Headers.ContentType[0] ?? string.Empty;
        var window = new Window(request.BodyReader);
        if (!IsMultipart(contentType))
        {
            yield return Item(
                FrameType.Open,
                FileUploadItems.FormRaw,
                SessionCodecKind.Json,
                ReadOnlySpan<byte>.Empty
            );
            var fileName = RawFileName(request.Headers["Content-Disposition"]);
            var head = new FilePart.Head(request.ContentLength, contentType, fileName);
            yield return Item(
                FrameType.Message,
                FileUploadItems.PartNone,
                SessionCodecKind.Json,
                WriteHead(head)
            );
            while (true)
            {
                if (window.Length > 0)
                {
                    var take = Math.Min(window.Length, MaxChunkBytes);
                    yield return Item(
                        FrameType.Data,
                        FileUploadItems.PartNone,
                        SessionCodecKind.Json,
                        window.Peek(take)
                    );
                    window.Consume(take);
                    continue;
                }

                if (window.Completed)
                {
                    yield break;
                }

                await window.FillAsync(cancellation).ConfigureAwait(false);
            }
        }

        yield return Item(
            FrameType.Open,
            FileUploadItems.FormMultipart,
            SessionCodecKind.Json,
            ReadOnlySpan<byte>.Empty
        );
        var boundary = Boundary(contentType);
        var dash = Encoding.ASCII.GetBytes("--" + boundary);
        var delimiter = Concat(CrLf, dash);

        // The preamble, up to the first delimiter (OT-SES-816: ignored, at most 16,384 bytes).
        var preamble = 0;
        while (true)
        {
            int at;
            if (preamble == 0 && window.StartsWith(dash))
            {
                at = 0;
            }
            else
            {
                var found = window.IndexOf(delimiter);
                at = found >= 0 ? found + 2 : -1;
            }

            if (at >= 0)
            {
                if (preamble + at > MaxPrologueBytes)
                {
                    throw TooLarge(ProblemCodes.FileDetail.PreambleTooLarge);
                }

                window.Consume(at);
                break;
            }

            if (window.Completed)
            {
                if (preamble + window.Length > MaxPrologueBytes)
                {
                    throw TooLarge(ProblemCodes.FileDetail.PreambleTooLarge);
                }

                throw Refuse(InvalidData, ProblemCodes.FileDetail.MissingCloseDelimiter);
            }

            var safe = window.Length - (delimiter.Length - 1);
            if (safe > 0)
            {
                preamble += safe;
                if (preamble > MaxPrologueBytes)
                {
                    throw TooLarge(ProblemCodes.FileDetail.PreambleTooLarge);
                }

                window.Consume(safe);
            }

            await window.FillAsync(cancellation).ConfigureAwait(false);
        }

        while (true)
        {
            // The delimiter line: the boundary, then "--" for the close delimiter or padding, then a line end.
            var end = await FindLineEndAsync(
                    window,
                    dash.Length + MaxDelimiterTextBytes,
                    cancellation
                )
                .ConfigureAwait(false);
            if (end == -2)
            {
                throw TooLarge(ProblemCodes.FileDetail.DelimiterTooLong);
            }

            var text = window.Peek(end >= 0 ? end : window.Length);
            var rest = text[dash.Length..];
            var close = rest.Length >= 2 && rest[0] == (byte)'-' && rest[1] == (byte)'-';
            if (!AllBlank(close ? rest[2..] : rest))
            {
                throw Refuse(InvalidData, ProblemCodes.FileDetail.MalformedDelimiter);
            }

            if (close)
            {
                if (end < 0)
                {
                    yield break;
                }

                window.Consume(end + 2);
                var epilogue = 0;
                while (true)
                {
                    if (window.Length > 0)
                    {
                        epilogue += window.Length;
                        if (epilogue > MaxPrologueBytes)
                        {
                            throw TooLarge(ProblemCodes.FileDetail.EpilogueTooLarge);
                        }

                        window.Consume(window.Length);
                    }

                    if (window.Completed)
                    {
                        yield break;
                    }

                    await window.FillAsync(cancellation).ConfigureAwait(false);
                }
            }

            if (end < 0)
            {
                throw Refuse(InvalidData, ProblemCodes.FileDetail.MissingCloseDelimiter);
            }

            window.Consume(end + 2);
            var fields = await ReadFieldsAsync(window, cancellation).ConfigureAwait(false);
            if (fields.Disposition is null)
            {
                throw Refuse(InvalidData, ProblemCodes.FileDetail.MissingContentDisposition);
            }

            if (fields.Encoding is { } encoding && !IsIgnoredEncoding(encoding))
            {
                throw Refuse(UnsupportedMediaType);
            }

            var (name, fileNameBytes) = ParseDisposition(fields.Disposition);
            var partContentType = fields.ContentType is null
                ? null
                : Encoding.Latin1.GetString(fields.ContentType).Trim();

            if (name == "request")
            {
                // The request is read whole: its body is held to the message limit (OT-SES-816).
                var codec = RequestCodec(partContentType);
                var body = new ArrayBufferWriter<byte>();
                var bodyBytes = 0;
                await foreach (
                    var chunk in ReadPartBodyAsync(window, delimiter, cancellation)
                        .ConfigureAwait(false)
                )
                {
                    bodyBytes += chunk.Length;
                    if (bodyBytes > messageLimit)
                    {
                        throw TooLarge();
                    }

                    body.Write(chunk);
                }

                yield return Item(
                    FrameType.Message,
                    FileUploadItems.PartRequest,
                    codec,
                    body.WrittenMemory.ToArray()
                );
                continue;
            }

            var part = name switch
            {
                "file" => FileUploadItems.PartFile,
                "files" => FileUploadItems.PartFiles,
                _ => throw Refuse(InvalidData, ProblemCodes.FileDetail.UnknownPart),
            };
            var fileHead = new FilePart.Head(
                null,
                partContentType ?? DefaultPartContentType,
                fileNameBytes is null ? null : FileName(fileNameBytes, quotes: true)
            );
            yield return Item(FrameType.Message, part, SessionCodecKind.Json, WriteHead(fileHead));
            await foreach (
                var chunk in ReadPartBodyAsync(window, delimiter, cancellation)
                    .ConfigureAwait(false)
            )
            {
                yield return Item(
                    FrameType.Data,
                    FileUploadItems.PartNone,
                    SessionCodecKind.Json,
                    chunk
                );
            }
        }
    }

    // The body of one part, in chunks, up to the delimiter. The delimiter's line end is consumed; the boundary
    // and the rest of its line are left for the caller.
    private static async IAsyncEnumerable<byte[]> ReadPartBodyAsync(
        Window window,
        byte[] delimiter,
        [EnumeratorCancellation] CancellationToken cancellation
    )
    {
        while (true)
        {
            var at = window.IndexOf(delimiter);
            var available = at >= 0 ? at : window.Length - (delimiter.Length - 1);
            if (available > 0)
            {
                var take = Math.Min(available, MaxChunkBytes);
                yield return window.Peek(take);
                window.Consume(take);
                continue;
            }

            if (at == 0)
            {
                window.Consume(2);
                yield break;
            }

            if (window.Completed)
            {
                throw Refuse(InvalidData, ProblemCodes.FileDetail.MissingCloseDelimiter);
            }

            await window.FillAsync(cancellation).ConfigureAwait(false);
        }
    }

    // The header fields of a part, up to the blank line (OT-SES-816: exactly the rules of RFC 7578 and RFC 2046).
    private static async Task<PartFields> ReadFieldsAsync(
        Window window,
        CancellationToken cancellation
    )
    {
        byte[]? disposition = null;
        byte[]? contentType = null;
        byte[]? encoding = null;
        var fields = 0;
        var bytes = 0;
        while (true)
        {
            var end = await FindLineEndAsync(window, MaxHeaderBytes - bytes, cancellation)
                .ConfigureAwait(false);
            if (end == -2)
            {
                throw TooLarge(ProblemCodes.FileDetail.PartHeadersTooLarge);
            }

            if (end == -1)
            {
                throw Refuse(InvalidData, ProblemCodes.FileDetail.MissingCloseDelimiter);
            }

            if (end == 0)
            {
                window.Consume(2);
                return new PartFields(disposition, contentType, encoding);
            }

            if (++fields > MaxHeaderFields)
            {
                throw TooLarge(ProblemCodes.FileDetail.PartHeadersTooLarge);
            }

            bytes += end;
            var line = window.Peek(end);
            window.Consume(end + 2);
            if (line[0] is (byte)' ' or (byte)'\t')
            {
                throw Refuse(InvalidData, ProblemCodes.FileDetail.MalformedPartHeader);
            }

            var colon = Array.IndexOf(line, (byte)':');
            if (colon <= 0)
            {
                throw Refuse(InvalidData, ProblemCodes.FileDetail.MalformedPartHeader);
            }

            var fieldName = Encoding.ASCII.GetString(line, 0, colon);
            if (!IsToken(fieldName))
            {
                throw Refuse(InvalidData, ProblemCodes.FileDetail.MalformedPartHeader);
            }

            var value = Trim(line, colon + 1);
            if (fieldName.Equals("Content-Disposition", StringComparison.OrdinalIgnoreCase))
            {
                disposition = Once(disposition, value);
            }
            else if (fieldName.Equals("Content-Type", StringComparison.OrdinalIgnoreCase))
            {
                contentType = Once(contentType, value);
            }
            else if (
                fieldName.Equals("Content-Transfer-Encoding", StringComparison.OrdinalIgnoreCase)
            )
            {
                encoding = Once(encoding, value);
            }
        }
    }

    // Reads a Content-Disposition of a part: form-data, name, and filename when there is one (OT-SES-816).
    // Parameters other than name and filename are ignored; filename* is refused.
    private static (string Name, byte[]? FileName) ParseDisposition(byte[] value)
    {
        var text = Encoding.Latin1.GetString(value);
        var semi = text.IndexOf(';', StringComparison.Ordinal);
        var type = (semi < 0 ? text : text[..semi]).Trim();
        if (!type.Equals(FormDataType, StringComparison.OrdinalIgnoreCase))
        {
            throw Refuse(InvalidData, ProblemCodes.FileDetail.MalformedPartHeader);
        }

        string? name = null;
        byte[]? fileName = null;
        var position = semi < 0 ? text.Length : semi;
        while (position < text.Length)
        {
            position = SkipBlanks(text, position + 1);
            var equals = text.IndexOf('=', position, StringComparison.Ordinal);
            if (equals < 0)
            {
                throw Refuse(InvalidData, ProblemCodes.FileDetail.MalformedPartHeader);
            }

            var parameter = text[position..equals];
            if (!IsToken(parameter))
            {
                throw Refuse(InvalidData, ProblemCodes.FileDetail.MalformedPartHeader);
            }

            position = equals + 1;
            if (position >= text.Length)
            {
                throw Refuse(InvalidData, ProblemCodes.FileDetail.MalformedPartHeader);
            }

            string? quoted = null;
            string? unquoted = null;
            if (text[position] == '"')
            {
                var close = text.IndexOf('"', position + 1, StringComparison.Ordinal);
                if (close < 0)
                {
                    throw Refuse(InvalidData, ProblemCodes.FileDetail.MalformedPartHeader);
                }

                quoted = text[(position + 1)..close];
                position = close + 1;
            }
            else
            {
                var stop = text.IndexOf(';', position, StringComparison.Ordinal);
                unquoted = (stop < 0 ? text[position..] : text[position..stop]).TrimEnd(' ', '\t');
                position = stop < 0 ? text.Length : stop;
            }

            if (parameter.Equals("name", StringComparison.OrdinalIgnoreCase))
            {
                if (name is not null)
                {
                    throw Refuse(InvalidData, ProblemCodes.FileDetail.RepeatedPartParameter);
                }

                if (quoted is null)
                {
                    throw Refuse(InvalidData, ProblemCodes.FileDetail.UnquotedPartParameter);
                }

                name = quoted;
            }
            else if (parameter.Equals("filename", StringComparison.OrdinalIgnoreCase))
            {
                if (fileName is not null)
                {
                    throw Refuse(InvalidData, ProblemCodes.FileDetail.RepeatedPartParameter);
                }

                if (quoted is null)
                {
                    throw Refuse(InvalidData, ProblemCodes.FileDetail.UnquotedPartParameter);
                }

                fileName = Encoding.Latin1.GetBytes(quoted);
            }
            else if (parameter.Equals("filename*", StringComparison.OrdinalIgnoreCase))
            {
                throw Refuse(InvalidData, ProblemCodes.FileDetail.ExtendedFileName);
            }
            else if (quoted is null && !IsToken(unquoted!))
            {
                throw Refuse(InvalidData, ProblemCodes.FileDetail.MalformedPartHeader);
            }

            position = SkipBlanks(text, position);
            if (position < text.Length && text[position] != ';')
            {
                throw Refuse(InvalidData, ProblemCodes.FileDetail.MalformedPartHeader);
            }
        }

        if (name is null)
        {
            throw Refuse(InvalidData, ProblemCodes.FileDetail.MissingPartName);
        }

        return (name, fileName);
    }

    // The name of a raw file: absent, or exactly the one form that OT-SES-815 reads (OT-SES-821 encoding).
    // Judged in OT-SES-815 order: repeated-content-disposition, malformed-content-disposition, non-canonical-text,
    // invalid-utf8, file-name-length, file-name-character, file-name-reserved.
    private static string? RawFileName(StringValues disposition)
    {
        if (disposition.Count == 0)
        {
            return null;
        }

        if (disposition.Count > 1)
        {
            throw Refuse(InvalidData, ProblemCodes.FileDetail.RepeatedContentDisposition);
        }

        var value = disposition.ToString();
        if (!value.StartsWith(RawDispositionPrefix, StringComparison.Ordinal))
        {
            throw Refuse(InvalidData, ProblemCodes.FileDetail.MalformedContentDisposition);
        }

        var bytes = PercentDecode(value[RawDispositionPrefix.Length..]);
        return FileName(bytes, quotes: false);
    }

    // The UTF-8 bytes of a name, read as UTF-8. In a multipart part, %22 stands for the quotation mark
    // (OT-SES-816); a raw file has no such escape. OT-SES-113 name checks run in FileTransferJudge.OnHead
    // in OT-SES-325 row order (after part-order, maxFiles, and media-type checks).
    private static string FileName(byte[] bytes, bool quotes)
    {
        if (!System.Text.Unicode.Utf8.IsValid(bytes))
        {
            throw Refuse(InvalidData, ProblemCodes.FileDetail.InvalidUtf8);
        }

        var name = Encoding.UTF8.GetString(bytes);
        return quotes ? name.Replace("%22", "\"", StringComparison.Ordinal) : name;
    }

    // OT-SES-821 / OT-SES-815: %XX is a byte, with uppercase hex; a byte outside the unreserved set is written as %XX only.
    private static byte[] PercentDecode(string encoded)
    {
        var bytes = new List<byte>(encoded.Length);
        var nonCanonical = false;
        for (var i = 0; i < encoded.Length; i++)
        {
            var c = encoded[i];
            if (IsUnreserved(c))
            {
                bytes.Add((byte)c);
            }
            else if (
                c == '%'
                && i + 2 < encoded.Length
                && IsHex(encoded[i + 1])
                && IsHex(encoded[i + 2])
            )
            {
                var h1 = encoded[i + 1];
                var h2 = encoded[i + 2];
                var decoded = (byte)((HexValue(h1) << 4) | HexValue(h2));
                if (!IsUpperHex(h1) || !IsUpperHex(h2) || IsUnreserved((char)decoded))
                {
                    nonCanonical = true;
                }

                bytes.Add(decoded);
                i += 2;
            }
            else
            {
                throw Refuse(InvalidData, ProblemCodes.FileDetail.MalformedContentDisposition);
            }
        }

        if (nonCanonical)
        {
            throw Refuse(InvalidData, ProblemCodes.FileDetail.NonCanonicalText);
        }

        return bytes.ToArray();
    }

    private static string Boundary(string contentType)
    {
        var parts = contentType.Split(';');
        if (
            parts.Length != 2
            || !parts[0].Trim().Equals(MultipartType, StringComparison.OrdinalIgnoreCase)
        )
        {
            throw Refuse(UnsupportedMediaType);
        }

        var parameter = parts[1].Trim();
        var equals = parameter.IndexOf('=', StringComparison.Ordinal);
        if (
            equals < 0
            || !parameter[..equals].Equals("boundary", StringComparison.OrdinalIgnoreCase)
        )
        {
            throw Refuse(UnsupportedMediaType);
        }

        var value = parameter[(equals + 1)..];
        var quoted = value.Length >= 2 && value[0] == '"' && value[^1] == '"';
        if (quoted)
        {
            value = value[1..^1];
            if (value.Contains('"', StringComparison.Ordinal))
            {
                throw Refuse(UnsupportedMediaType);
            }
        }
        else if (!IsToken(value))
        {
            throw Refuse(UnsupportedMediaType);
        }

        if (value.Length is < 1 or > MaxBoundaryBytes || !IsBoundary(value))
        {
            throw Refuse(UnsupportedMediaType);
        }

        return value;
    }

    private static bool IsMultipart(string contentType) =>
        contentType.Split(';')[0].Trim().Equals(MultipartType, StringComparison.OrdinalIgnoreCase);

    private static SessionCodecKind RequestCodec(string? contentType)
    {
        if (contentType is null)
        {
            throw Refuse(UnsupportedMediaType);
        }

        if (contentType.Equals(RestEndpointRuntime.Json, StringComparison.OrdinalIgnoreCase))
        {
            return SessionCodecKind.Json;
        }

        if (contentType.Equals(RestEndpointRuntime.MessagePack, StringComparison.OrdinalIgnoreCase))
        {
            return SessionCodecKind.MessagePack;
        }

        throw Refuse(UnsupportedMediaType);
    }

    private static bool IsIgnoredEncoding(byte[] value)
    {
        var text = Encoding.ASCII.GetString(value);
        return text.Equals("7bit", StringComparison.OrdinalIgnoreCase)
            || text.Equals("8bit", StringComparison.OrdinalIgnoreCase)
            || text.Equals("binary", StringComparison.OrdinalIgnoreCase);
    }

    private static byte[] Once(byte[]? previous, byte[] value) =>
        previous is null
            ? value
            : throw Refuse(InvalidData, ProblemCodes.FileDetail.RepeatedPartHeader);

    // Reads to the next CRLF no further than maxIndex. Returns its index, -1 when the body ends first, or -2 when the
    // line is longer than maxIndex (the caller refuses it without reading on).
    private static async Task<int> FindLineEndAsync(
        Window window,
        int maxIndex,
        CancellationToken cancellation
    )
    {
        while (true)
        {
            var found = window.IndexOf(CrLf);
            if (found >= 0)
            {
                return found <= maxIndex ? found : -2;
            }

            if (window.Length > maxIndex + 1)
            {
                return -2;
            }

            if (window.Completed)
            {
                return window.Length > maxIndex ? -2 : -1;
            }

            await window.FillAsync(cancellation).ConfigureAwait(false);
        }
    }

    private static byte[] WriteHead(FilePart head)
    {
        var writer = new ArrayBufferWriter<byte>();
        var reason = ProtocolCodec.WriteFilePart(SessionCodecKind.Json, writer, head);
        if (reason != WireReason.None)
        {
            throw new InvalidOperationException("A file head the server built does not encode.");
        }

        return writer.WrittenMemory.ToArray();
    }

    private static ReadOnlyMemory<byte> Item(
        FrameType tag,
        byte part,
        SessionCodecKind codec,
        ReadOnlySpan<byte> payload
    )
    {
        var item = new byte[FileUploadItems.HeaderLength + payload.Length];
        item[FileUploadItems.TagOffset] = (byte)tag;
        item[FileUploadItems.PartOffset] = part;
        item[FileUploadItems.CodecOffset] = (byte)codec;
        payload.CopyTo(item.AsSpan(FileUploadItems.HeaderLength));
        return item;
    }

    private static ProblemException Refuse(string code, string? detail = null) =>
        new(ProblemCodes.Create(400, code, detail));

    private static ProblemException TooLarge(string? detail = null) =>
        detail is null
            ? new(ProblemCodes.PayloadTooLarge)
            : new(ProblemCodes.Create(413, "payload-too-large", detail));

    private static byte[] Concat(byte[] first, byte[] second)
    {
        var joined = new byte[first.Length + second.Length];
        first.CopyTo(joined, 0);
        second.CopyTo(joined, first.Length);
        return joined;
    }

    private static byte[] Trim(byte[] line, int from)
    {
        var start = from;
        var end = line.Length;
        while (start < end && line[start] is (byte)' ' or (byte)'\t')
        {
            start++;
        }

        while (end > start && line[end - 1] is (byte)' ' or (byte)'\t')
        {
            end--;
        }

        return line[start..end];
    }

    private static bool AllBlank(byte[] bytes)
    {
        foreach (var b in bytes)
        {
            if (b is not ((byte)' ' or (byte)'\t'))
            {
                return false;
            }
        }

        return true;
    }

    private static int SkipBlanks(string text, int position)
    {
        var at = position;
        while (at < text.Length && text[at] is ' ' or '\t')
        {
            at++;
        }

        return at;
    }

    private static bool IsToken(string text)
    {
        if (text.Length == 0)
        {
            return false;
        }

        foreach (var c in text)
        {
            var ok =
                c is (>= 'A' and <= 'Z') or (>= 'a' and <= 'z') or (>= '0' and <= '9')
                || "!#$%&'*+-.^_`|~".Contains(c, StringComparison.Ordinal);
            if (!ok)
            {
                return false;
            }
        }

        return true;
    }

    private static bool IsBoundary(string value)
    {
        if (value[^1] == ' ')
        {
            return false;
        }

        foreach (var c in value)
        {
            var ok =
                c is (>= 'A' and <= 'Z') or (>= 'a' and <= 'z') or (>= '0' and <= '9')
                || " '()+_,-./:=?".Contains(c, StringComparison.Ordinal);
            if (!ok)
            {
                return false;
            }
        }

        return true;
    }

    private static bool IsUnreserved(char c) =>
        c
            is (>= 'A' and <= 'Z')
                or (>= 'a' and <= 'z')
                or (>= '0' and <= '9')
                or '-'
                or '.'
                or '_'
                or '~';

    private static bool IsUpperHex(char c) => c is (>= '0' and <= '9') or (>= 'A' and <= 'F');

    private static bool IsHex(char c) =>
        c is (>= '0' and <= '9') or (>= 'A' and <= 'F') or (>= 'a' and <= 'f');

    private static int HexValue(char c) =>
        c <= '9' ? c - '0' : (c <= 'F' ? c - 'A' + 10 : c - 'a' + 10);

    private sealed record PartFields(byte[]? Disposition, byte[]? ContentType, byte[]? Encoding);

    // One bounded buffer over the request body. A caller takes bytes out of it and fills it as it needs more.
    private sealed class Window
    {
        private readonly PipeReader _reader;
        private readonly byte[] _bytes = new byte[Capacity];
        private int _start;
        private int _end;

        internal Window(PipeReader reader)
        {
            _reader = reader;
        }

        internal int Length => _end - _start;

        internal bool Completed { get; private set; }

        internal int IndexOf(byte[] pattern) =>
            _bytes.AsSpan(_start, _end - _start).IndexOf(pattern.AsSpan());

        internal bool StartsWith(byte[] pattern) =>
            Length >= pattern.Length
            && _bytes.AsSpan(_start, pattern.Length).SequenceEqual(pattern.AsSpan());

        internal byte[] Peek(int count) => _bytes.AsSpan(_start, count).ToArray();

        internal void Consume(int count)
        {
            _start += count;
            if (_start == _end)
            {
                _start = 0;
                _end = 0;
            }
        }

        internal async Task FillAsync(CancellationToken cancellation)
        {
            if (Completed)
            {
                return;
            }

            if (_start > 0)
            {
                Array.Copy(_bytes, _start, _bytes, 0, Length);
                _end = Length;
                _start = 0;
            }

            ReadResult result;
            try
            {
                result = await _reader.ReadAsync(cancellation).ConfigureAwait(false);
            }
            catch (BadHttpRequestException ex)
                when (ex.StatusCode == StatusCodes.Status413PayloadTooLarge)
            {
                throw TooLarge();
            }

            var sequence = result.Buffer;
            var take = (int)Math.Min(sequence.Length, _bytes.Length - _end);
            if (take == 0 && sequence.Length > 0)
            {
                throw new InvalidOperationException(
                    "The upload window has no room for the body it was given."
                );
            }

            sequence.Slice(0, take).CopyTo(_bytes.AsSpan(_end));
            _end += take;
            _reader.AdvanceTo(sequence.GetPosition(take));
            if (result.IsCompleted && take == sequence.Length)
            {
                Completed = true;
            }
        }
    }
}
