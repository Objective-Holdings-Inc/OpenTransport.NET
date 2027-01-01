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
    public void AnonymousRolesOnServiceAreAccepted()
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
                        new CatalogSecurityInput(["User"])
                    ),
                ],
                new CatalogSecurityInput(null)
            ),
        };
        var result = Generate(compilation, ack, services);
        Expect.That(
            result.Diagnostics.All(d => d.Id != "OTS0039"),
            "null roles on a service is anonymous in format 1.1 (OT-CAT-120)"
        );
    }

    [Test]
    public void MissingRolesAcrossServiceAndOperationRaisesOts0039()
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
                security: null
            ),
        };
        AssertId(Generate(compilation, ack, services), "OTS0039", "roles-missing");
    }

    [Test]
    public void MissingRolesOnPushHubRaisesOts0039()
    {
        var (compilation, ack) = CompileAck();
        var services = new[]
        {
            new CatalogServiceInput(
                "demo",
                "api",
                "demo/session",
                [
                    new CatalogHubInput(
                        "events",
                        "events",
                        [
                            new CatalogOperationInput(
                                "Notify",
                                "notify",
                                "push",
                                null,
                                ["websocket"],
                                [],
                                null,
                                ack,
                                [],
                                new CatalogSecurityInput(["User"])
                            ),
                        ],
                        security: null
                    ),
                ],
                [],
                security: null
            ),
        };
        AssertId(Generate(compilation, ack, services), "OTS0039", "roles-missing");
    }

    [Test]
    public void AnonymousPushHubInheritingFromServiceRaisesOts0039()
    {
        var (compilation, ack) = CompileAck();
        var services = new[]
        {
            new CatalogServiceInput(
                "demo",
                "api",
                "demo/session",
                [
                    new CatalogHubInput(
                        "events",
                        "events",
                        [
                            new CatalogOperationInput(
                                "Notify",
                                "notify",
                                "push",
                                null,
                                ["websocket"],
                                [],
                                null,
                                ack,
                                [],
                                new CatalogSecurityInput(["User"])
                            ),
                        ],
                        security: null
                    ),
                ],
                [],
                new CatalogSecurityInput(null)
            ),
        };
        AssertId(Generate(compilation, ack, services), "OTS0039", "anonymous-on-push");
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

    // OT-CAT-095: a file-upload operation's generated method has its own file and files parameters, so a path parameter of
    // either name is refused here as on the client; the server accepted both before this rule followed the client's.
    [Test]
    [Arguments("file")]
    [Arguments("files")]
    public void FileUploadPathParameterNamedAsItsOwnFileParameterRaisesOts0037(string name)
    {
        var (compilation, ack) = CompileAck();
        var text = compilation.GetSpecialType(SpecialType.System_String);
        var upload = new CatalogOperationInput(
            "Import",
            "imports/{" + name + "}",
            "file-upload",
            "POST",
            ["rest"],
            [new CatalogPathParameterInput(name, text)],
            null,
            ack,
            [],
            new CatalogSecurityInput(["User"]),
            file: new CatalogFileInput(["application/pdf"], 1_024, 1_024)
        );
        var services = new[]
        {
            new CatalogServiceInput(
                "imports",
                "v1",
                "imports/session",
                [],
                [upload],
                new CatalogSecurityInput(["User"])
            ),
        };
        AssertId(Generate(compilation, ack, services), "OTS0037", "reserved-parameter-name");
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
