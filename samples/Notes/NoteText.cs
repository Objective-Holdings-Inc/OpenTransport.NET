using System;
using System.Buffers;
using System.Text;
using OpenTransport.Serialization;
using OpenTransport.Session;

namespace OpenTransport.Samples.Notes;

/// <summary>A note body is one MessagePack string. The session frame around it is the caller's.</summary>
internal static class NoteText
{
    /// <summary>Encodes <paramref name="text"/> as a MessagePack string.</summary>
    /// <param name="text">The note body.</param>
    /// <returns>The encoded bytes.</returns>
    public static byte[] Encode(string text)
    {
        ArgumentNullException.ThrowIfNull(text);
        var buffer = new ArrayBufferWriter<byte>();
        var writer = new MessagePackWriter(buffer);
        var reason = writer.WriteString(text);
        if (reason != WireReason.None)
        {
            throw new InvalidOperationException(reason.ToString());
        }

        return buffer.WrittenSpan.ToArray();
    }

    /// <summary>Reads one MessagePack string and requires the span to end there.</summary>
    /// <param name="payload">The encoded body.</param>
    /// <returns>The text.</returns>
    public static string Decode(ReadOnlySpan<byte> payload)
    {
        var reader = new MessagePackReader(payload);
        var reason = reader.ReadString(out var value);
        if (reason != WireReason.None)
        {
            throw new InvalidOperationException(reason.ToString());
        }

        if (!value.TryGetUtf8(out var utf8))
        {
            throw new InvalidOperationException(WireReason.WrongType.ToString());
        }

        reason = reader.Finish();
        if (reason != WireReason.None)
        {
            throw new InvalidOperationException(reason.ToString());
        }

        return Encoding.UTF8.GetString(utf8);
    }

    /// <summary>Writes one session frame.</summary>
    /// <param name="frame">The frame.</param>
    /// <returns>The bytes a stream write sends as one message.</returns>
    public static byte[] Frame(SessionFrame frame)
    {
        ArgumentNullException.ThrowIfNull(frame);
        var buffer = new ArrayBufferWriter<byte>();
        FrameCodec.Write(buffer, frame);
        return buffer.WrittenSpan.ToArray();
    }
}
