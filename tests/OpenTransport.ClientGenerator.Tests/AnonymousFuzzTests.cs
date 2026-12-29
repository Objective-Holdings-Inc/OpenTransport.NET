// Copyright (c) 2026 Objective Holdings Inc.
// SPDX-License-Identifier: LicenseRef-Objective-Holdings-SAL-1.0
// Source-available, not open source. Use is subject to LICENSE.md in the repository root.
using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using OpenTransport.ClientGenerator.Catalog;
using OpenTransport.OpenApi;
using OpenTransport.Serialization.Tests;
using TUnit.Core;

namespace OpenTransport.ClientGenerator.Tests;

/// <summary>
/// The OpenAPI emitter does not run the catalog check, and a document that says <c>security: []</c> for an operation
/// publishes it as open to anyone. Over documents that differ from one valid catalog only in the places the marker and the
/// role gate live (the security of an operation, a hub and a service, the record of a hub, repeated keys), whenever the
/// emitter writes <c>security: []</c> the catalog reader of the generator accepts the catalog, the operations written
/// open are exactly the REST operations the catalog marks, none of them has <c>x-roles</c>, and the emitter fails with
/// no exception but <see cref="OpenApiException"/>. A catalog the generator accepts is also written by the emitter.
/// </summary>
internal sealed class AnonymousFuzzTests
{
    private const int DOCUMENTS = 10_000;
    private const int SEED = 20261207;

    private const string TYPES = """
        { "name": "Ack", "entry": "object", "members": [] },
        { "name": "Entity", "entry": "object", "abstract": true, "members": [{ "name": "id", "type": "uuid", "order": 0, "position": 0 }] },
        { "name": "Item", "entry": "object", "parent": "Entity", "members": [{ "name": "name", "type": "string", "position": 1 }] },
        { "name": "ItemPatch", "entry": "object", "members": [{ "name": "name", "type": "nullable<string>", "position": 0 }] }
        """;

    /// <summary>A security of an operation: an empty text is no key.</summary>
    private static readonly string[] OperationSecurity =
    [
        "",
        "",
        "",
        "",
        "{ \"roles\": null }",
        "{ \"roles\": null }",
        "{ \"roles\": [] }",
        "{ \"roles\": [\"Admin\"] }",
        "{ \"roles\": [\"Admin\", \"User\"] }",
        "{ \"anonymous\": true }",
        "{ \"anonymous\": false }",
        "{}",
        "null",
        "{ \"anonymous\": true, \"roles\": [] }",
        "{ \"roles\": \"Admin\" }",
        "{ \"roles\": [null] }",
        "{ \"roles\": [\"User\", \"Admin\"] }",
        "{ \"roles\": null, \"x\": 1 }",
        "{ \"roles\": false }",
        "[]",
    ];

    /// <summary>A security of a service or a hub.</summary>
    private static readonly string[] Gate =
    [
        "",
        "",
        "",
        "{ \"roles\": [\"Admin\"] }",
        "{ \"roles\": [\"Admin\"] }",
        "{ \"roles\": [] }",
        "{ \"roles\": null }",
        "{ \"roles\": [\"User\", \"Admin\"] }",
        "{ \"roles\": \"Admin\" }",
        "{ \"Roles\": [\"Admin\"] }",
        "{ \"roles\": [[\"Admin\"]] }",
        "{ \"roles\": [null] }",
        "{ \"roles\": [{ \"x\": \"Admin\" }] }",
        "{ \"roles\": [\"\"] }",
        "{ \"roles\": [\"Admin\", \"Admin\"] }",
        "null",
        "[]",
        "{}",
        "{ \"anonymous\": true }",
        "{ \"roles\": [], \"anonymous\": true }",
        "{ \"roles\": [\"Admin\"], \"x\": 1 }",
    ];

    private static readonly string[] Record =
    [
        "",
        "",
        "",
        "{ \"type\": \"Item\", \"patch\": \"ItemPatch\" }",
        "{ \"type\": \"Item\", \"patch\": \"ItemPatch\" }",
        "null",
        "{}",
        "\"x\"",
        "[]",
        "false",
    ];

    [Test]
    public void WheneverTheEmitterWritesTheEmptyRequirementTheGeneratorAcceptsTheCatalogAndTheMarksAgree()
    {
        var random = new Splitmix(SEED);
        var failures = new List<string>();
        var refused = 0;
        var written = 0;
        var writtenOpen = 0;
        var generatorAccepted = 0;
        for (var i = 0; i < DOCUMENTS; i++)
        {
            var text = Document(random);
            var accepted = CatalogReader.Read(Encoding.UTF8.GetBytes(text)).Findings.Count == 0;
            generatorAccepted += accepted ? 1 : 0;
            byte[] emitted;
            try
            {
                emitted = OpenApiEmitter.Emit(text);
            }
            catch (OpenApiException)
            {
                refused++;
                if (accepted)
                {
                    failures.Add(
                        $"#{i} the generator accepts it and the emitter refuses it: {text}"
                    );
                }

                continue;
            }
            catch (Exception e) when (Unexpected(i, text, e))
            {
                throw;
            }

            written++;
            var open = OpenOperations(emitted, out var openWithRoles);
            if (open == 0 && !accepted)
            {
                continue;
            }

            writtenOpen += open > 0 ? 1 : 0;
            if (!accepted)
            {
                failures.Add(
                    $"#{i} security: [] written for a catalog the generator refuses: {text}"
                );
            }
            else if (open != MarkedRestOperations(text))
            {
                failures.Add($"#{i} {open} open operations, not the marked ones: {text}");
            }

            if (openWithRoles > 0)
            {
                failures.Add($"#{i} an open operation has x-roles: {text}");
            }
        }

        Console.WriteLine(
            $"anonymous fuzz: {DOCUMENTS} documents, {generatorAccepted} accepted by the generator, {written} written, {refused} refused by the emitter, {writtenOpen} written with security: []"
        );
        Expect.That(
            failures.Count == 0,
            failures.Count + " failures:\n" + string.Join("\n", failures.Take(10))
        );
        Expect.That(
            generatorAccepted > 300 && refused > 2000 && writtenOpen > 300,
            $"the corpus is too narrow: {generatorAccepted} accepted, {refused} refused, {writtenOpen} open"
        );
    }

    private static string Document(Splitmix random)
    {
        // nine in ten picks come from the first entries of a pool, the forms a valid catalog has, so that many documents are
        // accepted by the generator and the rest differ from them in one or two places
        string Pick(string[] pool, int valid) =>
            random.Next(10) < 9 ? pool[random.Next(valid)] : pool[random.Next(pool.Length)];
        string Security(string value) =>
            value.Length == 0 ? string.Empty : ", \"security\": " + value;
        string Op(string head) => "{ " + head + Security(Pick(OperationSecurity, 9)) + " }";

        var open = Op(
            "\"name\": \"Open\", \"pattern\": \"open/{id}\", \"shape\": \"duplex\", \"transports\": [\"websocket\", \"webtransport\"], \"parameters\": [{ \"name\": \"id\", \"type\": \"uuid\" }], \"request\": \"ItemPatch\", \"response\": \"Item\", \"problems\": [401]"
        );
        var get = Op(
            "\"name\": \"Get\", \"pattern\": \"get\", \"shape\": \"unary\", \"method\": \"GET\", \"transports\": [\"rest\", \"websocket\", \"webtransport\"], \"parameters\": [], \"response\": \"string\", \"problems\": []"
        );
        var tell = Op(
            "\"name\": \"Tell\", \"pattern\": \"tell\", \"shape\": \"push\", \"transports\": [\"websocket\", \"webtransport\"], \"parameters\": [], \"response\": \"string\", \"problems\": []"
        );
        var ping = Op(
            "\"name\": \"Ping\", \"pattern\": \"ping\", \"shape\": \"unary\", \"method\": \"GET\", \"transports\": [\"rest\"], \"parameters\": [], \"response\": \"string\", \"problems\": []"
        );
        var record = Pick(Record, 5);
        var text =
            "{ \"format\": \"1.0\", \"info\": { \"title\": \"F\", \"version\": \"1.0\" }, \"types\": ["
            + TYPES
            + "], \"services\": [{ \"id\": \"s\", \"pattern\": \"s\", \"mount\": \"s\""
            + Security(Pick(Gate, 6))
            + ", \"hubs\": [{ \"id\": \"h\", \"pattern\": \"h\""
            + Security(Pick(Gate, 6))
            + (record.Length == 0 ? string.Empty : ", \"record\": " + record)
            + ", \"operations\": ["
            + open
            + ", "
            + get
            + ", "
            + tell
            + "] }], \"operations\": ["
            + ping
            + "] }] }";
        if (random.Next(100) < 8)
        {
            text = text.Replace(
                "\"roles\": null",
                "\"roles\": [], \"roles\": null",
                StringComparison.Ordinal
            );
        }

        if (random.Next(100) < 5)
        {
            text = text.Replace(
                "\"roles\": [\"Admin\"]",
                "\"roles\": [\"Admin\"], \"roles\": []",
                StringComparison.Ordinal
            );
        }

        return text;
    }

    /// <summary>The operations of the document with <c>security: []</c>, and how many of them have <c>x-roles</c>.</summary>
    private static int OpenOperations(byte[] emitted, out int withRoles)
    {
        var open = 0;
        withRoles = 0;
        var paths = JsonNode.Parse(emitted)!["paths"]!.AsObject();
        foreach (var (_, item) in paths)
        {
            foreach (var (_, node) in item!.AsObject())
            {
                if (
                    node is JsonObject { } operation
                    && operation["security"] is JsonArray { Count: 0 }
                )
                {
                    open++;
                    withRoles += operation["x-roles"] is null ? 0 : 1;
                }
            }
        }

        return open;
    }

    /// <summary>The operations of the catalog that carry the marker and list rest.</summary>
    private static int MarkedRestOperations(string text)
    {
        using var document = JsonDocument.Parse(text);
        var count = 0;
        foreach (var service in document.RootElement.GetProperty("services"u8).EnumerateArray())
        {
            var operations = service.GetProperty("operations"u8).EnumerateArray().ToList();
            foreach (var hub in service.GetProperty("hubs"u8).EnumerateArray())
            {
                operations.AddRange(hub.GetProperty("operations"u8).EnumerateArray());
            }

            count += operations.Count(o =>
                o.TryGetProperty("security"u8, out var security)
                && security.ValueKind == JsonValueKind.Object
                && security.TryGetProperty("roles"u8, out var roles)
                && roles.ValueKind == JsonValueKind.Null
                && o.GetProperty("transports"u8).EnumerateArray().Any(t => t.GetString() == "rest")
            );
        }

        return count;
    }

    /// <summary>Prints the document an unexpected exception came from, then lets the exception end the test.</summary>
    private static bool Unexpected(int index, string text, Exception e)
    {
        Console.WriteLine($"anonymous fuzz #{index}: {e.GetType().Name}: {e.Message}\n{text}");
        return true;
    }

    /// <summary>A small deterministic generator (SplitMix64): the corpus is the same on every run and host.</summary>
    private sealed class Splitmix(ulong seed)
    {
        private ulong _state = seed;

        internal Splitmix(int seed)
            : this((ulong)seed) { }

        internal int Next(int exclusiveMax)
        {
            _state += 0x9E3779B97F4A7C15UL;
            var z = _state;
            z = (z ^ (z >> 30)) * 0xBF58476D1CE4E5B9UL;
            z = (z ^ (z >> 27)) * 0x94D049BB133111EBUL;
            z ^= z >> 31;
            return (int)(z % (ulong)exclusiveMax);
        }
    }
}
