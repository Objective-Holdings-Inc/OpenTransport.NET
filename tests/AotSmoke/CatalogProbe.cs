// Copyright (c) 2026 Objective Holdings Inc.
// SPDX-License-Identifier: LicenseRef-Objective-Holdings-SAL-1.0
// Source-available, not open source. Use is subject to LICENSE.md in the repository root.
using System;
using OpenTransport.Serialization.Generated;

namespace OpenTransport.AotSmoke;

/// <summary>
/// The catalog constant of this assembly (<c>OpenTransportCatalog.Json</c>), read in the published binary: it is data (no
/// reflection, no file) and it is the text the writer promises. (It is a document, not a wire value: the strict wire reader
/// of the runtime refuses its indentation, so it is not read with that.)
/// </summary>
internal static class CatalogProbe
{
    internal static void Run(Action<string, bool> check)
    {
        var json = OpenTransportCatalog.Json;
        check(
            "catalog head",
            json.StartsWith(
                "{\n  \"format\": \"1.1\",\n  \"info\": { \"title\": \"AotSmoke\", \"version\": \"7.1\" },\n  \"types\": [\n",
                StringComparison.Ordinal
            )
        );
        check("catalog tail", json.EndsWith("\n}\n", StringComparison.Ordinal));
        check("catalog has only line feeds", !json.Contains('\r', StringComparison.Ordinal));
        check(
            "catalog names a generated contract",
            json.Contains("\"name\": \"Mail\"", StringComparison.Ordinal)
        );
        check(
            "catalog has the generic template",
            json.Contains("\"parameters\": [\"T\"]", StringComparison.Ordinal)
        );
        check(
            "catalog lists the closed use no member names",
            json.Contains(
                "\"closedUses\": [\n    \"OpenTransport.AotSmoke.Pager<int32>\"\n  ]",
                StringComparison.Ordinal
            )
        );
    }
}
