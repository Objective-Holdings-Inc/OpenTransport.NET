using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using OpenTransport.Serialization.Generator;
using OpenTransport.Serialization.Tests;
using TUnit.Core;

namespace OpenTransport.Serialization.Generator.Tests;

/// <summary>
/// Positive catalog-format faults for services, operations, security and record hubs
/// (<c>OTS0037</c> to <c>OTS0040</c>) through <see cref="WireGenerator.Generate"/>.
/// </summary>
internal sealed class ServiceCatalogDiagnosticTests
{
    internal static readonly string[] RaisedIds = ["OTS0037", "OTS0038", "OTS0039", "OTS0040"];

    [Test]
    public void DuplicateServiceIdRaisesOts0037()
    {
        var (compilation, ack) = CompileAck();
        var services = new[]
        {
            Service("demo", "api", "demo/session", ack),
            Service("demo", "other", "other/session", ack),
        };
        AssertId(Generate(compilation, ack, services), "OTS0037", "duplicate-service-id");
    }

    [Test]
    public void SessionOnlyGetRaisesOts0038()
    {
        var (compilation, ack) = CompileAck();
        var operation = new CatalogOperationInput(
            "Health",
            "health",
            "unary",
            "GET",
            ["websocket"],
            [],
            null,
            ack,
            [],
            new CatalogSecurityInput(["User"])
        );
        var services = new[]
        {
            new CatalogServiceInput(
                "demo",
                "api",
                "demo/session",
                [],
                [operation],
                new CatalogSecurityInput(["User"])
            ),
        };
        AssertId(Generate(compilation, ack, services), "OTS0038", "invalid-method");
    }

    [Test]
    public void NullRolesOnServiceAreAnonymousAndDoNotRaiseOts0039()
    {
        var (compilation, ack) = CompileAck();
        var services = new[]
        {
            new CatalogServiceInput(
                "demo",
                "api",
                "demo/session",
                [],
                [
                    new CatalogOperationInput(
                        "Health",
                        "health",
                        "unary",
                        "GET",
                        ["rest"],
                        [],
                        null,
                        ack,
                        [],
                        security: null
                    ),
                ],
                new CatalogSecurityInput(null)
            ),
        };
        var result = Generate(compilation, ack, services);
        Expect.That(
            result.Diagnostics.All(d => d.Id != "OTS0039"),
            string.Join("; ", result.Diagnostics.Select(d => d.Id + ": " + d.GetMessage(null)))
        );
    }

    [Test]
    public void RecordTypeWithoutRootUuidIdRaisesOts0040()
    {
        var compilation = Harness.Compile(
            Harness.Prelude
                + """
                [DataContract] public sealed record Note { [DataMember] public required string Title { get; init; } }
                [DataContract] public sealed record NotePatch { [DataMember] public required string Title { get; init; } }
                """
        );
        var note = compilation.GetTypeByMetadataName("Note")!;
        var patch = compilation.GetTypeByMetadataName("NotePatch")!;
        var guid =
            compilation.GetTypeByMetadataName("System.Guid")
            ?? throw new InvalidOperationException("System.Guid was not found.");
        var open = new CatalogOperationInput(
            "Open",
            "open/{id}",
            "duplex",
            null,
            ["websocket", "webtransport"],
            [new CatalogPathParameterInput("id", guid)],
            patch,
            note,
            [401, 403, 404],
            new CatalogSecurityInput(["User"])
        );
        var hub = new CatalogHubInput(
            "notes",
            "notes",
            [open],
            new CatalogSecurityInput(["User"]),
            new CatalogRecordHubInput(note, patch)
        );
        var services = new[]
        {
            new CatalogServiceInput(
                "records",
                "v1",
                "records/session",
                [hub],
                [],
                new CatalogSecurityInput(["User"])
            ),
        };
        AssertId(Generate(compilation, note, services), "OTS0040", "invalid-record-type");
    }

    private static (CSharpCompilation Compilation, INamedTypeSymbol Ack) CompileAck()
    {
        var compilation = Harness.Compile(
            Harness.Prelude
                + "[DataContract] public sealed record Ack { [DataMember] public required int X { get; init; } }"
        );
        return (compilation, compilation.GetTypeByMetadataName("Ack")!);
    }

    private static CatalogServiceInput Service(
        string id,
        string pattern,
        string mount,
        INamedTypeSymbol ack
    ) =>
        new(
            id,
            pattern,
            mount,
            [],
            [
                new CatalogOperationInput(
                    "Health",
                    "health",
                    "unary",
                    "GET",
                    ["rest"],
                    [],
                    null,
                    ack,
                    [],
                    new CatalogSecurityInput(["User"])
                ),
            ],
            new CatalogSecurityInput(["User"])
        );

    private static GenerationResult Generate(
        Compilation compilation,
        ITypeSymbol root,
        IReadOnlyList<CatalogServiceInput> services
    ) => WireGenerator.Generate(compilation, [root], new CatalogInfo("Test API", "1.0"), services);

    private static void AssertId(GenerationResult result, string id, string code)
    {
        var match = result.Diagnostics.FirstOrDefault(d =>
            d.Id == id
            && d.GetMessage(CultureInfo.InvariantCulture).Contains(code, StringComparison.Ordinal)
        );
        Expect.That(
            match is not null,
            $"expected {id} containing '{code}', got: "
                + string.Join(
                    " | ",
                    result.Diagnostics.Select(d =>
                        $"{d.Id}: {d.GetMessage(CultureInfo.InvariantCulture)}"
                    )
                )
        );
    }
}
