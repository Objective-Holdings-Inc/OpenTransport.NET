// Copyright (c) 2026 Objective Holdings Inc.
// SPDX-License-Identifier: LicenseRef-Objective-Holdings-SAL-1.0
// Source-available, not open source. Use is subject to LICENSE.md in the repository root.
using System;
using System.Buffers;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace OpenTransport.OpenApi;

/// <summary>UTF-8 JSON without a BOM, indent 2, <c>\n</c> endings, ordinal insertion order of the tree.</summary>
internal static class JsonUtf8
{
    /// <summary>Writes the tree within <see cref="OpenApiEmitter.MaxDocumentBytes"/> bytes.</summary>
    public static byte[] Write(JsonNode node) => Write(node, OpenApiEmitter.MaxDocumentBytes);

    /// <summary>
    /// Writes the tree. Refuses, with <c>document-size-limit</c>, any document that would pass <paramref name="maxBytes"/>
    /// bytes: the count is of the bytes written, so it holds whatever the tree holds (#173).
    /// </summary>
    public static byte[] Write(JsonNode node, long maxBytes)
    {
        var output = new BoundedBuffer(maxBytes);
        using (
            var writer = new Utf8JsonWriter(
                output,
                new JsonWriterOptions
                {
                    Indented = true,
                    Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
                    IndentSize = 2,
                    IndentCharacter = ' ',
                    NewLine = "\n",
                }
            )
        )
        {
            node.WriteTo(writer);
        }

        return output.WrittenSpan.ToArray();
    }

    private sealed class BoundedBuffer(long limit) : IBufferWriter<byte>
    {
        private readonly ArrayBufferWriter<byte> _buffer = new();

        public ReadOnlySpan<byte> WrittenSpan => _buffer.WrittenSpan;

        public void Advance(int count)
        {
            if (_buffer.WrittenCount + (long)count > limit)
            {
                throw new OpenApiException(
                    "document-size-limit: the emitted document is larger than " + limit + " bytes"
                );
            }

            _buffer.Advance(count);
        }

        public Memory<byte> GetMemory(int sizeHint = 0) => _buffer.GetMemory(sizeHint);

        public Span<byte> GetSpan(int sizeHint = 0) => _buffer.GetSpan(sizeHint);
    }
}
