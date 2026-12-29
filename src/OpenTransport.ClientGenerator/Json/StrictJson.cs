// Copyright (c) 2026 Objective Holdings Inc.
// SPDX-License-Identifier: LicenseRef-Objective-Holdings-SAL-1.0
// Source-available, not open source. Use is subject to LICENSE.md in the repository root.
using System;
using System.Collections.Generic;
using System.Globalization;
using System.Numerics;
using System.Text.Json;

namespace OpenTransport.ClientGenerator.Json;

/// <summary>
/// The strict reader of the catalog and of the config file: UTF-8 JSON with no comment, no trailing comma and no
/// duplicate key; a number that is an integer in canonical text is read losslessly as a <see cref="BigInteger"/>.
/// It uses only the token reader of <c>System.Text.Json</c>: no binder, no reflection.
/// </summary>
internal static class StrictJson
{
    private const int MAX_DEPTH = 256;

    /// <summary>
    /// Parses <paramref name="utf8"/>. On a fault returns false and sets <paramref name="fault"/> to a text that says what
    /// is wrong and where.
    /// </summary>
    public static bool TryParse(ReadOnlySpan<byte> utf8, out JsonValue? root, out string fault)
    {
        var reader = new Utf8JsonReader(
            utf8,
            new JsonReaderOptions
            {
                CommentHandling = JsonCommentHandling.Disallow,
                AllowTrailingCommas = false,
                MaxDepth = MAX_DEPTH,
            }
        );
        try
        {
            if (!reader.Read())
            {
                root = null;
                fault = "the document is empty";
                return false;
            }

            root = ReadValue(ref reader, string.Empty, out fault);
            if (root is not null && reader.Read())
            {
                root = null;
                fault = "text after the end of the document";
            }

            return root is not null;
        }
        catch (JsonException e)
        {
            root = null;
            fault = e.Message;
            return false;
        }
        catch (InvalidOperationException e)
        {
            // GetString on a string that holds an unpaired surrogate escape: the text is not valid Unicode.
            root = null;
            fault = e.Message;
            return false;
        }
    }

    /// <summary>The JSON pointer of the child <paramref name="key"/> of <paramref name="parent"/>.</summary>
    public static string Child(string parent, string key) =>
        parent
        + "/"
        + key.Replace("~", "~0", StringComparison.Ordinal)
            .Replace("/", "~1", StringComparison.Ordinal);

    /// <summary>The JSON pointer of the item <paramref name="index"/> of <paramref name="parent"/>.</summary>
    public static string Child(string parent, int index) =>
        parent + "/" + index.ToString(CultureInfo.InvariantCulture);

    private static JsonValue? ReadValue(ref Utf8JsonReader reader, string path, out string fault)
    {
        fault = string.Empty;
        switch (reader.TokenType)
        {
            case JsonTokenType.StartObject:
                return ReadObject(ref reader, path, out fault);
            case JsonTokenType.StartArray:
                return ReadArray(ref reader, path, out fault);
            case JsonTokenType.String:
                return ReadString(ref reader, path);
            case JsonTokenType.Number:
                // A token of more than MaxIntegerCharacters has no legal value and is refused before it is turned into a big
                // integer, which takes time in proportion to the square of its length (OT-CAT-001).
                return
                    reader.ValueSpan.Length <= MaxIntegerCharacters
                    && IsCanonicalInteger(reader.ValueSpan)
                    ? JsonValue.IntegerOf(
                        path,
                        BigInteger.Parse(
                            System.Text.Encoding.ASCII.GetString(reader.ValueSpan),
                            NumberStyles.AllowLeadingSign,
                            CultureInfo.InvariantCulture
                        )
                    )
                    : JsonValue.NumberOf(path);
            case JsonTokenType.True:
                return JsonValue.BooleanOf(path, true);
            case JsonTokenType.False:
                return JsonValue.BooleanOf(path, false);
            case JsonTokenType.Null:
                return JsonValue.NullOf(path);
            default:
                fault = $"unexpected token {reader.TokenType} at {Describe(path)}";
                return null;
        }
    }

    /// <summary>
    /// A string value. One that holds a surrogate escape with no partner has no text; it is a value that the text rules
    /// refuse at its pointer (a name with one is not JSON text at all and ends the parse).
    /// </summary>
    private static JsonValue ReadString(ref Utf8JsonReader reader, string path)
    {
        try
        {
            return JsonValue.StringOf(path, reader.GetString()!);
        }
        catch (InvalidOperationException)
        {
            return JsonValue.LoneSurrogateOf(path);
        }
    }

    private static JsonValue? ReadObject(ref Utf8JsonReader reader, string path, out string fault)
    {
        fault = string.Empty;
        var properties = new List<JsonProperty>();
        var names = new HashSet<string>(StringComparer.Ordinal);
        while (reader.Read() && reader.TokenType == JsonTokenType.PropertyName)
        {
            var name = reader.GetString()!;
            if (!names.Add(name))
            {
                fault = $"the key '{name}' occurs twice at {Describe(path)}";
                return null;
            }

            _ = reader.Read();
            var value = ReadValue(ref reader, Child(path, name), out fault);
            if (value is null)
            {
                return null;
            }

            properties.Add(new JsonProperty(name, value));
        }

        return JsonValue.ObjectOf(path, properties);
    }

    private static JsonValue? ReadArray(ref Utf8JsonReader reader, string path, out string fault)
    {
        fault = string.Empty;
        var items = new List<JsonValue>();
        while (reader.Read() && reader.TokenType != JsonTokenType.EndArray)
        {
            var item = ReadValue(ref reader, Child(path, items.Count), out fault);
            if (item is null)
            {
                return null;
            }

            items.Add(item);
        }

        return JsonValue.ArrayOf(path, items);
    }

    /// <summary>
    /// The most characters of an integer token, sign included: <c>-170141183460469231731687303715884105728</c>, the minimum
    /// of an <c>int128</c> (OT-CAT-001).
    /// </summary>
    internal const int MaxIntegerCharacters = 40;

    /// <summary>An integer without fraction, exponent or leading zero; <c>-0</c> is not one (<c>catalog.md</c> section 1).</summary>
    private static bool IsCanonicalInteger(ReadOnlySpan<byte> text)
    {
        var digits = text.Length > 0 && text[0] == (byte)'-' ? text[1..] : text;
        if (digits.Length == 0)
        {
            return false;
        }

        foreach (var b in digits)
        {
            if (b is < (byte)'0' or > (byte)'9')
            {
                return false;
            }
        }

        if (digits[0] == (byte)'0')
        {
            return digits.Length == 1 && text.Length == 1;
        }

        return true;
    }

    private static string Describe(string path) => path.Length == 0 ? "the document" : path;
}
