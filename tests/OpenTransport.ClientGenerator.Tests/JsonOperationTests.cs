// Copyright (c) 2026 Objective Holdings Inc.
// SPDX-License-Identifier: LicenseRef-Objective-Holdings-SAL-1.0
// Source-available, not open source. Use is subject to LICENSE.md in the repository root.
using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using OpenTransport.ClientGenerator.Catalog;
using OpenTransport.ClientGenerator.Emit;
using OpenTransport.Serialization.Tests;
using TUnit.Core;

namespace OpenTransport.ClientGenerator.Tests;

/// <summary>
/// A session-only operation whose request and response are <c>json</c>: the generator accepts it, emits one
/// deduplicated <c>Write</c>/<c>Read</c> helper pair matching the server generator's wire rules, compiles cleanly, and
/// round-trips across both MessagePack and JSON codecs while still refusing <c>duration</c> with <c>OTG0012</c>.
/// </summary>
internal sealed class JsonOperationTests
{
    private const string NAMESPACE = "Acme.JsonOps";

    private const string JSON_CATALOG = """
        {
          "format": "1.0",
          "info": { "title": "Json", "version": "1.0" },
          "types": [],
          "services": [
            {
              "id": "echo",
              "pattern": "v1",
              "mount": "echo/session",
              "hubs": [
                {
                  "id": "values",
                  "pattern": "values",
                  "security": { "roles": ["User"] },
                  "operations": [
                    {
                      "name": "RoundTrip",
                      "pattern": "round-trip",
                      "shape": "unary",
                      "transports": ["websocket", "webtransport"],
                      "parameters": [],
                      "request": "json",
                      "response": "json",
                      "problems": [400]
                    }
                  ]
                }
              ],
              "operations": []
            }
          ]
        }
        """;

    private const string DURATION_CATALOG = """
        {
          "format": "1.0",
          "info": { "title": "Duration", "version": "1.0" },
          "types": [],
          "services": [
            {
              "id": "echo",
              "pattern": "v1",
              "mount": "echo/session",
              "hubs": [
                {
                  "id": "values",
                  "pattern": "values",
                  "security": { "roles": ["User"] },
                  "operations": [
                    {
                      "name": "RoundTrip",
                      "pattern": "round-trip",
                      "shape": "unary",
                      "transports": ["websocket", "webtransport"],
                      "parameters": [],
                      "request": "duration",
                      "response": "duration",
                      "problems": [400]
                    }
                  ]
                }
              ],
              "operations": []
            }
          ]
        }
        """;

    private const string SCENARIO = """
        using System;
        using System.Collections.Generic;
        using System.Threading;
        using System.Threading.Tasks;
        using OpenTransport.Serialization;
        using OpenTransport.Session;

        namespace Acme.JsonOps
        {
            internal static class JsonOperationScenario
            {
                private static readonly TimeSpan Bound = TimeSpan.FromSeconds(30);

                internal static async Task<IReadOnlyList<string>> RunAsync(CancellationToken cancellationToken)
                {
                    var failures = new List<string>();
                    foreach (var codec in new[] { SessionCodecKind.MessagePack, SessionCodecKind.Json })
                    {
                        await RoundTripAsync(codec, failures, cancellationToken).ConfigureAwait(false);
                    }

                    return failures;
                }

                private static async Task RoundTripAsync(
                    SessionCodecKind codec,
                    List<string> failures,
                    CancellationToken cancellationToken
                )
                {
                    using var bound = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                    bound.CancelAfter(Bound);
                    var ct = bound.Token;

                    var pair = new MemoryDuplexPair(SessionTransportKind.WebTransport, codec);
                    var stub = new EchoStub();
                    var (catalog, handler, records) = EchoBindings.Bind(stub);
                    await using var server = new SessionServer(
                        pair.Server,
                        new SessionOptions(),
                        new UserTokens(),
                        catalog,
                        handler,
                        records
                    );
                    await using var client = new SessionClient(
                        pair.Client,
                        new SessionClientOptions
                        {
                            CatalogVersion = EchoCatalog.Version,
                            EnableAutoRefresh = false,
                        },
                        (_, _) => ValueTask.FromResult<string?>("user")
                    );
                    server.Start();
                    await client.HandshakeAsync(ct).ConfigureAwait(false);
                    var hub = new ValuesHubClient(client);

                    var reason = JsonNode.TryFromObject(
                        [
                            new KeyValuePair<string, JsonNode>(
                                "arr",
                                JsonNode.FromArray([JsonNode.FromInteger(1), JsonNode.FromString("two")])
                            ),
                            new KeyValuePair<string, JsonNode>("flag", JsonNode.FromBoolean(true)),
                            new KeyValuePair<string, JsonNode>("n", JsonNode.FromInteger(42)),
                            new KeyValuePair<string, JsonNode>("none", JsonNode.Null),
                            new KeyValuePair<string, JsonNode>("text", JsonNode.FromString("hello")),
                        ],
                        out var sample
                    );
                    if (reason != WireReason.None || sample is null)
                    {
                        failures.Add($"{codec}: failed to build sample JsonNode ({reason}).");
                        return;
                    }

                    var echoed = await hub.RoundTripAsync(sample, ct).ConfigureAwait(false);
                    if (!sample.Equals(echoed))
                    {
                        failures.Add($"{codec}: round-tripped object did not equal input.");
                    }

                    var nullEchoed = await hub.RoundTripAsync(JsonNode.Null, ct).ConfigureAwait(false);
                    if (!JsonNode.Null.Equals(nullEchoed))
                    {
                        failures.Add($"{codec}: JsonNode.Null did not round-trip.");
                    }

                    var refused = false;
                    try
                    {
                        _ = await hub
                            .RoundTripAsync(JsonNode.FromString("a\uD800b"), ct)
                            .ConfigureAwait(false);
                    }
                    catch (InvalidOperationException ex)
                        when (string.Equals(
                            ex.Message,
                            WireReason.UnpairedSurrogate.ToCode(),
                            StringComparison.Ordinal
                        ))
                    {
                        refused = true;
                    }

                    if (!refused)
                    {
                        failures.Add($"{codec}: unpaired surrogate was not refused before OPEN.");
                    }
                }

                private sealed class EchoStub : ValuesHub
                {
                    public override Task<JsonNode> RoundTripAsync(
                        JsonNode request,
                        OperationCall call,
                        CancellationToken cancellationToken
                    ) => Task.FromResult(request);
                }

                private sealed class UserTokens : ICredentialValidator
                {
                    public ValueTask<CredentialValidation> ValidateAsync(
                        string token,
                        DateTimeOffset now,
                        CancellationToken cancellationToken
                    )
                    {
                        _ = cancellationToken;
                        if (string.Equals(token, "user", StringComparison.Ordinal))
                        {
                            return ValueTask.FromResult(
                                CredentialValidation.Accept(
                                    new SessionPrincipal("owner", "https://issuer.example", ["User"], now),
                                    now.AddSeconds(300)
                                )
                            );
                        }

                        return ValueTask.FromResult(CredentialValidation.Refused);
                    }
                }
            }
        }
        """;

    [Test]
    public void JsonIsAcceptedAndEmitsDeduplicatedWriteAndReadHelpers()
    {
        var bytes = Encoding.UTF8.GetBytes(JSON_CATALOG);
        var read = CatalogReader.Read(bytes);
        Expect.That(
            read.Model is not null && read.Findings.Count == 0,
            string.Join("; ", read.Findings.Select(f => f.Code + " " + f.Path))
        );
        var findings = ServiceEmitter.Findings(read.Model!);
        Expect.That(
            findings.Count == 0,
            string.Join("; ", findings.Select(f => f.Code + " " + f.Path + " " + f.Message))
        );

        var files = Workspace.GenerateServices(bytes, NAMESPACE);
        foreach (var fileName in new[] { "EchoDispatcher.g.cs", "ValuesHubClient.g.cs" })
        {
            var text = files.Single(f => f.Name == fileName).Text;
            var writeCount = CountOccurrences(
                text,
                "private static global::OpenTransport.Serialization.WireReason Write("
            );
            var readCount = CountOccurrences(
                text,
                "private static global::OpenTransport.Serialization.WireReason Read("
            );
            Expect.That(
                writeCount == 1 && readCount == 1,
                $"{fileName}: expected 1 Write and 1 Read overload, got {writeCount} and {readCount}."
            );
            Expect.That(
                text.Contains("WriteJsonValue(node)", StringComparison.Ordinal)
                    && text.Contains("ReadJsonValue(out var decoded)", StringComparison.Ordinal)
                    && text.Contains("reader.Finish()", StringComparison.Ordinal)
                    && text.Contains("WireReason.NullNotAllowed", StringComparison.Ordinal),
                $"{fileName}: missing expected PrimitiveJsonWrite / PrimitiveJsonRead guards."
            );
        }
    }

    [Test]
    public void DurationIsStillRefusedWithOtg0012()
    {
        var bytes = Encoding.UTF8.GetBytes(DURATION_CATALOG);
        var read = CatalogReader.Read(bytes);
        Expect.That(
            read.Model is not null && read.Findings.Count == 0,
            string.Join("; ", read.Findings.Select(f => f.Code + " " + f.Path))
        );
        var findings = ServiceEmitter.Findings(read.Model!);
        Expect.That(
            findings.Any(f =>
                f.Code == ServiceEmitter.UNSUPPORTED_CODE
                && f.Message.Contains("duration", StringComparison.Ordinal)
            ),
            string.Join("; ", findings.Select(f => f.Code + " " + f.Message))
        );
    }

    [Test]
    public async Task GeneratedJsonOperationCompilesAndRoundTripsBothCodecs()
    {
        var (assembly, problems) = S2Compiler.Load(
            Workspace.GenerateServices(Encoding.UTF8.GetBytes(JSON_CATALOG), NAMESPACE),
            SCENARIO
        );
        Expect.That(assembly is not null, string.Join("\n", problems.Take(20)));
        var run = assembly!
            .GetType(NAMESPACE + ".JsonOperationScenario")!
            .GetMethod("RunAsync", BindingFlags.NonPublic | BindingFlags.Static)!;
        var failures = await (
            (Task<IReadOnlyList<string>>)run.Invoke(null, [CancellationToken.None])!
        ).ConfigureAwait(false);
        Expect.That(failures.Count == 0, string.Join("\n", failures));
    }

    private static int CountOccurrences(string text, string value)
    {
        var count = 0;
        var index = 0;
        while ((index = text.IndexOf(value, index, StringComparison.Ordinal)) >= 0)
        {
            count++;
            index += value.Length;
        }

        return count;
    }
}
