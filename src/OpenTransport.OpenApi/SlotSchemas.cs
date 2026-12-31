// Copyright (c) 2026 Objective Holdings Inc.
// SPDX-License-Identifier: LicenseRef-Objective-Holdings-SAL-1.0
// Source-available, not open source. Use is subject to LICENSE.md in the repository root.
using System;
using System.Collections.Generic;
using System.Text.Json.Nodes;

namespace OpenTransport.OpenApi;

/// <summary>OpenAPI schemas for the 27 leaf kinds, taken from <c>spec/slots.json</c> <c>openapi.schema</c>.</summary>
internal static class SlotSchemas
{
    private static readonly Dictionary<string, string> LeafJson = new(StringComparer.Ordinal)
    {
        ["int8"] =
            """{"type":"integer","format":"int8","minimum":-128,"maximum":127,"x-opentransport-kind":"int8","x-opentransport-exact":true}""",
        ["int16"] =
            """{"type":"integer","format":"int16","minimum":-32768,"maximum":32767,"x-opentransport-kind":"int16","x-opentransport-exact":true}""",
        ["int32"] =
            """{"type":"integer","format":"int32","minimum":-2147483648,"maximum":2147483647,"x-opentransport-kind":"int32","x-opentransport-exact":true}""",
        ["int64"] =
            """{"type":"integer","format":"int64","minimum":-9223372036854775808,"maximum":9223372036854775807,"x-opentransport-kind":"int64","x-opentransport-exact":true}""",
        ["int128"] =
            """{"type":"integer","minimum":-170141183460469231731687303715884105728,"maximum":170141183460469231731687303715884105727,"x-opentransport-kind":"int128","x-opentransport-exact":true}""",
        ["uint8"] =
            """{"type":"integer","format":"uint8","minimum":0,"maximum":255,"x-opentransport-kind":"uint8","x-opentransport-exact":true}""",
        ["uint16"] =
            """{"type":"integer","format":"uint16","minimum":0,"maximum":65535,"x-opentransport-kind":"uint16","x-opentransport-exact":true}""",
        ["uint32"] =
            """{"type":"integer","format":"uint32","minimum":0,"maximum":4294967295,"x-opentransport-kind":"uint32","x-opentransport-exact":true}""",
        ["uint64"] =
            """{"type":"integer","format":"uint64","minimum":0,"maximum":18446744073709551615,"x-opentransport-kind":"uint64","x-opentransport-exact":true}""",
        ["uint128"] =
            """{"type":"integer","minimum":0,"maximum":340282366920938463463374607431768211455,"x-opentransport-kind":"uint128","x-opentransport-exact":true}""",
        ["binary16"] =
            """{"type":"number","x-opentransport-kind":"binary16","x-opentransport-exact":true}""",
        ["binary32"] =
            """{"type":"number","format":"float","x-opentransport-kind":"binary32","x-opentransport-exact":true}""",
        ["binary64"] =
            """{"type":"number","format":"double","x-opentransport-kind":"binary64","x-opentransport-exact":true}""",
        ["binary128"] =
            """{"type":"number","x-opentransport-kind":"binary128","x-opentransport-exact":true}""",
        ["decimal32"] =
            """{"type":"number","x-opentransport-kind":"decimal32","x-opentransport-exact":true}""",
        ["decimal64"] =
            """{"type":"number","x-opentransport-kind":"decimal64","x-opentransport-exact":true}""",
        ["decimal128"] =
            """{"type":"number","format":"decimal128","x-opentransport-kind":"decimal128","x-opentransport-exact":true}""",
        ["boolean"] = """{"type":"boolean","x-opentransport-kind":"boolean"}""",
        ["string"] = """{"type":"string","x-opentransport-kind":"string"}""",
        ["bytes"] =
            """{"type":"string","contentEncoding":"base64","x-opentransport-kind":"bytes"}""",
        ["uuid"] =
            """{"type":"string","format":"uuid","pattern":"^[0-9a-f]{8}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{12}$","x-opentransport-kind":"uuid"}""",
        ["uri"] =
            """{"type":"string","format":"uri","pattern":"^(?![\\s\\S]*\\n)(?!(?:[Dd][Aa][Tt][Aa]|[Ff][Ii][Ll][Ee]|[Mm][Aa][Ii][Ll][Tt][Oo]|[Nn][Ee][Tt]\\.[Pp][Ii][Pp][Ee]|[Nn][Ee][Ww][Ss]|[Uu][Uu][Ii][Dd]|[Vv][Ss][Mm][Aa][Cc][Rr][Oo][Ss]):)[A-Za-z][A-Za-z0-9+\\-.]{1,63}://(?:\\[(?:(?:[0-9A-Fa-f]{1,4}:){6}(?:[0-9A-Fa-f]{1,4}:[0-9A-Fa-f]{1,4}|(?:25[0-5]|2[0-4][0-9]|1[0-9]{2}|[1-9][0-9]|[0-9])(?:\\.(?:25[0-5]|2[0-4][0-9]|1[0-9]{2}|[1-9][0-9]|[0-9])){3})|::(?:[0-9A-Fa-f]{1,4}:){5}(?:[0-9A-Fa-f]{1,4}:[0-9A-Fa-f]{1,4}|(?:25[0-5]|2[0-4][0-9]|1[0-9]{2}|[1-9][0-9]|[0-9])(?:\\.(?:25[0-5]|2[0-4][0-9]|1[0-9]{2}|[1-9][0-9]|[0-9])){3})|(?:[0-9A-Fa-f]{1,4})?::(?:[0-9A-Fa-f]{1,4}:){4}(?:[0-9A-Fa-f]{1,4}:[0-9A-Fa-f]{1,4}|(?:25[0-5]|2[0-4][0-9]|1[0-9]{2}|[1-9][0-9]|[0-9])(?:\\.(?:25[0-5]|2[0-4][0-9]|1[0-9]{2}|[1-9][0-9]|[0-9])){3})|(?:(?:[0-9A-Fa-f]{1,4}:){0,1}[0-9A-Fa-f]{1,4})?::(?:[0-9A-Fa-f]{1,4}:){3}(?:[0-9A-Fa-f]{1,4}:[0-9A-Fa-f]{1,4}|(?:25[0-5]|2[0-4][0-9]|1[0-9]{2}|[1-9][0-9]|[0-9])(?:\\.(?:25[0-5]|2[0-4][0-9]|1[0-9]{2}|[1-9][0-9]|[0-9])){3})|(?:(?:[0-9A-Fa-f]{1,4}:){0,2}[0-9A-Fa-f]{1,4})?::(?:[0-9A-Fa-f]{1,4}:){2}(?:[0-9A-Fa-f]{1,4}:[0-9A-Fa-f]{1,4}|(?:25[0-5]|2[0-4][0-9]|1[0-9]{2}|[1-9][0-9]|[0-9])(?:\\.(?:25[0-5]|2[0-4][0-9]|1[0-9]{2}|[1-9][0-9]|[0-9])){3})|(?:(?:[0-9A-Fa-f]{1,4}:){0,3}[0-9A-Fa-f]{1,4})?::[0-9A-Fa-f]{1,4}:(?:[0-9A-Fa-f]{1,4}:[0-9A-Fa-f]{1,4}|(?:25[0-5]|2[0-4][0-9]|1[0-9]{2}|[1-9][0-9]|[0-9])(?:\\.(?:25[0-5]|2[0-4][0-9]|1[0-9]{2}|[1-9][0-9]|[0-9])){3})|(?:(?:[0-9A-Fa-f]{1,4}:){0,4}[0-9A-Fa-f]{1,4})?::(?:[0-9A-Fa-f]{1,4}:[0-9A-Fa-f]{1,4}|(?:25[0-5]|2[0-4][0-9]|1[0-9]{2}|[1-9][0-9]|[0-9])(?:\\.(?:25[0-5]|2[0-4][0-9]|1[0-9]{2}|[1-9][0-9]|[0-9])){3})|(?:(?:[0-9A-Fa-f]{1,4}:){0,5}[0-9A-Fa-f]{1,4})?::[0-9A-Fa-f]{1,4}|(?:(?:[0-9A-Fa-f]{1,4}:){0,6}[0-9A-Fa-f]{1,4})?::)\\]|(?![A-Za-z0-9.-]{254})[A-Za-z0-9](?:[A-Za-z0-9-]{0,61}[A-Za-z0-9])?(?:\\.[A-Za-z0-9](?:[A-Za-z0-9-]{0,61}[A-Za-z0-9])?)*)(?::(?:0+|0*(?:[1-9][0-9]{0,3}|[1-5][0-9]{4}|6[0-4][0-9]{3}|65[0-4][0-9]{2}|655[0-2][0-9]|6553[0-5])))?(?:/(?:[A-Za-z0-9\\-._~!$&'()*+,;=:@]|%[0-9A-Fa-f][0-9A-Fa-f])*)*(?:\\?(?:(?:[A-Za-z0-9\\-._~!$&'()*+,;=:@]|%[0-9A-Fa-f][0-9A-Fa-f])|[/?])*)?(?:#(?:(?:[A-Za-z0-9\\-._~!$&'()*+,;=:@]|%[0-9A-Fa-f][0-9A-Fa-f])|[/?])*)?$","maxLength":8192,"x-opentransport-kind":"uri"}""",
        ["datetime"] =
            """{"type":"string","format":"date-time","pattern":"^[0-9]{4}-[0-9]{2}-[0-9]{2}T[0-9]{2}:[0-9]{2}:[0-9]{2}\\.[0-9]{6}(Z|[+-][0-9]{2}:[0-9]{2})$","x-opentransport-kind":"datetime"}""",
        ["date"] =
            """{"type":"string","format":"date","pattern":"^[0-9]{4}-[0-9]{2}-[0-9]{2}$","x-opentransport-kind":"date"}""",
        ["time"] =
            """{"type":"string","pattern":"^[0-9]{2}:[0-9]{2}:[0-9]{2}\\.[0-9]{6}$","x-opentransport-kind":"time"}""",
        ["duration"] =
            """{"type":"integer","format":"int64","minimum":-9223372036854775808,"maximum":9223372036854775807,"x-opentransport-kind":"duration","x-opentransport-exact":true}""",
        ["json"] = """{"x-opentransport-kind":"json"}""",
    };

    /// <summary>The OpenAPI schema of a leaf kind, a fresh tree each call.</summary>
    public static JsonNode Leaf(string kind) =>
        JsonNode.Parse(LeafJson[kind])
        ?? throw new InvalidOperationException("slot schema for " + kind + " is empty");

    /// <summary>
    /// The bytes of the compact JSON of a leaf kind, as the emitter writes it before the writer's indentation. The literals
    /// are ASCII, so a character is a byte.
    /// </summary>
    internal static int LeafBytes(string kind) => LeafJson[kind].Length;

    /// <summary>Whether <paramref name="kind"/> is one of the 27 leaf kinds.</summary>
    public static bool IsLeaf(string kind) => LeafJson.ContainsKey(kind);

    /// <summary>
    /// The propertyNames of a map with uuid keys: an object with the <c>pattern</c> member of the uuid row and no other
    /// member (the key kind of a map is the presence of propertyNames and nothing else, point P85).
    /// </summary>
    public static JsonNode UuidPropertyNames() =>
        new JsonObject { ["pattern"] = Leaf("uuid")["pattern"]!.DeepClone() };
}
