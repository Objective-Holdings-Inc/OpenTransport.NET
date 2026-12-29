// Copyright (c) 2026 Objective Holdings Inc.
// SPDX-License-Identifier: LicenseRef-Objective-Holdings-SAL-1.0
// Source-available, not open source. Use is subject to LICENSE.md in the repository root.
using System;
using System.Text;
using OpenTransport.OpenApi;
using OpenTransport.Serialization.Generated;

namespace OpenTransport.AotSmoke;

/// <summary>
/// The OpenAPI emitter runs inside the published Native AOT binary: it reads the catalog constant and
/// writes a document, with no reflection and no file.
/// </summary>
internal static class OpenApiProbe
{
    internal static void Run(Action<string, bool> check)
    {
        var json = OpenTransportCatalog.Json;
        var first = OpenApiEmitter.Emit(json);
        var second = OpenApiEmitter.Emit(json);
        var text = Encoding.UTF8.GetString(first);
        check("openapi version", text.Contains("\"openapi\": \"3.2.0\"", StringComparison.Ordinal));
        check(
            "openapi dialect",
            text.Contains(OpenApiEmitter.JsonSchemaDialect, StringComparison.Ordinal)
        );
        check("openapi determinism", first.AsSpan().SequenceEqual(second));
        check("openapi Problem", text.Contains("\"Problem\"", StringComparison.Ordinal));
        check("openapi has only line feeds", !text.Contains('\r', StringComparison.Ordinal));
    }
}
