// Copyright (c) 2026 Objective Holdings Inc.
// SPDX-License-Identifier: LicenseRef-Objective-Holdings-SAL-1.0
// Source-available, not open source. Use is subject to LICENSE.md in the repository root.
using System;
using System.Collections.Generic;
using System.IO;
using System.Text.Json;

namespace OpenTransport.Serialization.Tests;

/// <summary>One case of a vector file, as <c>vectors/vectors.schema.json</c> defines it.</summary>
internal sealed record VectorCase(
    string File,
    string Id,
    string Kind,
    string? Slot,
    string Expect,
    string? Status,
    string? Wire,
    string? Input,
    string? InputHex,
    string? Reason,
    string? MsgPack,
    string? Json,
    JsonElement? Value,
    JsonElement? FoldedValue,
    string? Op,
    IReadOnlyList<JsonElement>? Operands,
    string? Mode,
    string? From,
    string? To,
    JsonElement? Result
);

/// <summary>A vector file read from the spec repository. The parsed document stays alive as long as the file does.</summary>
internal sealed class VectorFile : IDisposable
{
    private readonly JsonDocument _document;

    private VectorFile(string name, JsonDocument document, IReadOnlyList<VectorCase> cases)
    {
        Name = name;
        _document = document;
        Cases = cases;
    }

    internal string Name { get; }

    internal IReadOnlyList<VectorCase> Cases { get; }

    internal static VectorFile Load(string specFolder, string name)
    {
        var document = JsonDocument.Parse(
            File.ReadAllBytes(Path.Combine(specFolder, "vectors", name))
        );
        var cases = new List<VectorCase>();
        foreach (var element in document.RootElement.GetProperty("cases").EnumerateArray())
        {
            cases.Add(ReadCase(name, element));
        }

        return new VectorFile(name, document, cases);
    }

    public void Dispose() => _document.Dispose();

    private static VectorCase ReadCase(string file, JsonElement e)
    {
        List<JsonElement>? operands = null;
        if (e.TryGetProperty("operands", out var operandsElement))
        {
            operands = [.. operandsElement.EnumerateArray()];
        }

        return new VectorCase(
            file,
            e.GetProperty("id").GetString()!,
            e.GetProperty("kind").GetString()!,
            Text(e, "slot"),
            e.GetProperty("expect").GetString()!,
            Text(e, "status"),
            Text(e, "wire"),
            Text(e, "input"),
            Text(e, "inputHex"),
            Text(e, "reason"),
            Text(e, "msgpack"),
            Text(e, "json"),
            Element(e, "value"),
            Element(e, "foldedValue"),
            Text(e, "op"),
            operands,
            Text(e, "mode"),
            Text(e, "from"),
            Text(e, "to"),
            Element(e, "result")
        );
    }

    private static string? Text(JsonElement e, string name) =>
        e.TryGetProperty(name, out var p) ? p.GetString() : null;

    private static JsonElement? Element(JsonElement e, string name) =>
        e.TryGetProperty(name, out var p) ? p : null;
}
