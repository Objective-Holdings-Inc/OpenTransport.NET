// Copyright (c) 2026 Objective Holdings Inc.
// SPDX-License-Identifier: LicenseRef-Objective-Holdings-SAL-1.0
// Source-available, not open source. Use is subject to LICENSE.md in the repository root.
using System.IO;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace OpenTransport.OpenApi;

/// <summary>UTF-8 JSON without a BOM, indent 2, <c>\n</c> endings, ordinal insertion order of the tree.</summary>
internal static class JsonUtf8
{
    public static byte[] Write(JsonNode node)
    {
        using var stream = new MemoryStream();
        using (
            var writer = new Utf8JsonWriter(
                stream,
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

        return stream.ToArray();
    }
}
