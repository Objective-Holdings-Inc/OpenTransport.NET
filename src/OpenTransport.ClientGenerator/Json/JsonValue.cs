// Copyright (c) 2026 Objective Holdings Inc.
// SPDX-License-Identifier: LicenseRef-Objective-Holdings-SAL-1.0
// Source-available, not open source. Use is subject to LICENSE.md in the repository root.
using System;
using System.Collections.Generic;
using System.Numerics;

namespace OpenTransport.ClientGenerator.Json;

/// <summary>The kind of a <see cref="JsonValue"/>.</summary>
internal enum JsonValueKind
{
    /// <summary>An object: ordered members, no key twice.</summary>
    Object,

    /// <summary>An array.</summary>
    Array,

    /// <summary>A string.</summary>
    String,

    /// <summary>An integer in canonical text: no fraction, no exponent, no leading zero, not <c>-0</c>.</summary>
    Integer,

    /// <summary>A number that is not an integer in canonical text.</summary>
    Number,

    /// <summary><c>true</c> or <c>false</c>.</summary>
    Boolean,

    /// <summary><c>null</c>.</summary>
    Null,
}

/// <summary>One member of a JSON object.</summary>
internal readonly record struct JsonProperty(string Name, JsonValue Value);

/// <summary>
/// A parsed JSON value that remembers where it is (<see cref="Path"/>, a JSON pointer). An integer is a
/// <see cref="BigInteger"/>, never a double (<c>catalog.md</c> section 1).
/// </summary>
internal sealed class JsonValue
{
    private JsonValue(JsonValueKind kind, string path)
    {
        Kind = kind;
        Path = path;
    }

    /// <summary>What the value is.</summary>
    public JsonValueKind Kind { get; }

    /// <summary>The JSON pointer of the value in its document; the empty string is the document.</summary>
    public string Path { get; }

    /// <summary>The text of a string value.</summary>
    public string Text { get; private init; } = string.Empty;

    /// <summary>True for a string that holds a surrogate escape with no partner: it has no text (OT-CAT-011).</summary>
    public bool LoneSurrogate { get; private init; }

    /// <summary>The value of an integer.</summary>
    public BigInteger Integer { get; private init; }

    /// <summary>The value of a boolean.</summary>
    public bool Boolean { get; private init; }

    /// <summary>The members of an object, in document order.</summary>
    public IReadOnlyList<JsonProperty> Properties { get; private init; } = [];

    /// <summary>The items of an array.</summary>
    public IReadOnlyList<JsonValue> Items { get; private init; } = [];

    /// <summary>The member named <paramref name="name"/> of an object, or null.</summary>
    public JsonValue? Get(string name)
    {
        foreach (var property in Properties)
        {
            if (string.Equals(property.Name, name, StringComparison.Ordinal))
            {
                return property.Value;
            }
        }

        return null;
    }

    internal static JsonValue ObjectOf(string path, IReadOnlyList<JsonProperty> properties) =>
        new(JsonValueKind.Object, path) { Properties = properties };

    internal static JsonValue ArrayOf(string path, IReadOnlyList<JsonValue> items) =>
        new(JsonValueKind.Array, path) { Items = items };

    internal static JsonValue StringOf(string path, string text) =>
        new(JsonValueKind.String, path) { Text = text };

    internal static JsonValue LoneSurrogateOf(string path) =>
        new(JsonValueKind.String, path) { LoneSurrogate = true };

    internal static JsonValue IntegerOf(string path, BigInteger value) =>
        new(JsonValueKind.Integer, path) { Integer = value };

    internal static JsonValue NumberOf(string path) => new(JsonValueKind.Number, path);

    internal static JsonValue BooleanOf(string path, bool value) =>
        new(JsonValueKind.Boolean, path) { Boolean = value };

    internal static JsonValue NullOf(string path) => new(JsonValueKind.Null, path);
}
