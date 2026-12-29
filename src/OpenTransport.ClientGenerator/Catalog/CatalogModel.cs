// Copyright (c) 2026 Objective Holdings Inc.
// SPDX-License-Identifier: LicenseRef-Objective-Holdings-SAL-1.0
// Source-available, not open source. Use is subject to LICENSE.md in the repository root.
using System.Collections.Generic;
using System.Linq;
using System.Numerics;
using OpenTransport.ClientGenerator.Json;

namespace OpenTransport.ClientGenerator.Catalog;

/// <summary>A member of an object or union entry, as stated; <see cref="Index"/> is its place in the entry's array.</summary>
internal sealed record MemberDecl(
    int Index,
    string Name,
    string Type,
    int? Order,
    int Position,
    string? Description,
    string? Obsolete,
    JsonValue? ClientDefault
)
{
    /// <summary>True when the catalog writes the <c>clientDefault</c> key, JSON null included (OT-CAT-110).</summary>
    internal bool HasClientDefault => ClientDefault is not null;
}

/// <summary>An object entry: its own members, its parent expression and its type parameters.</summary>
internal sealed record ObjectDecl(
    int Index,
    string Name,
    string? Parent,
    IReadOnlyList<string> Parameters,
    bool Abstract,
    IReadOnlyList<MemberDecl> Members,
    string? Description,
    string? Obsolete
);

/// <summary>A declared value of an enum entry.</summary>
internal sealed record EnumValueDecl(
    int Index,
    string Name,
    BigInteger Value,
    string? Description,
    string? Obsolete
);

/// <summary>An enum entry.</summary>
internal sealed record EnumDecl(
    int Index,
    string Name,
    string Underlying,
    bool Flags,
    IReadOnlyList<EnumValueDecl> Members,
    string? Description,
    string? Obsolete
);

/// <summary>A case of a union entry.</summary>
internal sealed record CaseDecl(int Index, string Id, string Type, int Tag);

/// <summary>A union entry.</summary>
internal sealed record UnionDecl(
    int Index,
    string Name,
    IReadOnlyList<CaseDecl> Cases,
    IReadOnlyList<MemberDecl> Members,
    string? Description,
    string? Obsolete
);

/// <summary>The type entries of a catalog that conforms to the schema, in document order.</summary>
internal sealed class CatalogModel
{
    private CatalogModel(
        string title,
        string version,
        bool servicesNotValidated,
        IReadOnlyList<ServiceDecl> services,
        IReadOnlyList<string> closedUses,
        IReadOnlyList<string> serviceExpressions,
        IReadOnlyList<ObjectDecl> objects,
        IReadOnlyList<EnumDecl> enums,
        IReadOnlyList<UnionDecl> unions,
        string? typesNamespace = null
    )
    {
        Title = title;
        Version = version;
        ServicesNotValidated = servicesNotValidated;
        Services = services;
        ClosedUses = closedUses;
        ServiceExpressions = serviceExpressions;
        Objects = objects;
        Enums = enums;
        Unions = unions;
        TypesNamespace = typesNamespace;
    }

    /// <summary><c>info.title</c>: free text, checked like every other.</summary>
    public string Title { get; }

    /// <summary><c>info.version</c>: the API version the session writes in <c>HELLO</c>.</summary>
    public string Version { get; }

    /// <summary>True when the catalog has services that were not validated (config <c>services: ignored</c>).</summary>
    public bool ServicesNotValidated { get; }

    /// <summary>The services, empty when they were ignored or the catalog lists none.</summary>
    public IReadOnlyList<ServiceDecl> Services { get; }

    /// <summary>The <c>closedUses</c> of the catalog (OT-CAT-004), in the order written.</summary>
    public IReadOnlyList<string> ClosedUses { get; }

    /// <summary>The parameter, request and response types of every operation: what the closed-use check reads of the services.</summary>
    public IReadOnlyList<string> ServiceExpressions { get; }

    /// <summary>The object entries.</summary>
    public IReadOnlyList<ObjectDecl> Objects { get; }

    /// <summary>The enum entries.</summary>
    public IReadOnlyList<EnumDecl> Enums { get; }

    /// <summary>The union entries.</summary>
    public IReadOnlyList<UnionDecl> Unions { get; }

    /// <summary>
    /// The C# namespace of the contract types when they already exist and the generator writes none (config
    /// <c>typesNamespace</c>), else <see langword="null"/>: the generated code then names every catalog type
    /// <c>global::&lt;namespace&gt;.&lt;Name&gt;</c>.
    /// </summary>
    public string? TypesNamespace { get; }

    /// <summary>This catalog, for stubs that refer to the existing types of <paramref name="typesNamespace"/>.</summary>
    internal CatalogModel ForExistingTypes(string typesNamespace) =>
        new(
            Title,
            Version,
            ServicesNotValidated,
            Services,
            ClosedUses,
            ServiceExpressions,
            Objects,
            Enums,
            Unions,
            typesNamespace
        );

    /// <summary>The types of this catalog with services dropped, for <see cref="ServicesMode.Ignored"/>.</summary>
    internal CatalogModel ForIgnoredServices() =>
        Services.Count == 0
            ? this
            : new CatalogModel(
                Title,
                Version,
                true,
                [],
                ClosedUses,
                ServiceExpressions,
                Objects,
                Enums,
                Unions
            );

    /// <summary>Reads the type entries of a document that passed <see cref="CatalogShape"/>.</summary>
    public static CatalogModel Read(JsonValue catalog)
    {
        var objects = new List<ObjectDecl>();
        var enums = new List<EnumDecl>();
        var unions = new List<UnionDecl>();
        var types = catalog.Get("types")!.Items;
        for (var i = 0; i < types.Count; i++)
        {
            var entry = types[i];
            var name = entry.Get("name")!.Text;
            var description = entry.Get("description")?.Text;
            var obsolete = entry.Get("obsolete")?.Text;
            switch (entry.Get("entry")!.Text)
            {
                case "object":
                    objects.Add(
                        new ObjectDecl(
                            i,
                            name,
                            entry.Get("parent")?.Text,
                            [.. (entry.Get("parameters")?.Items ?? []).Select(p => p.Text)],
                            entry.Get("abstract") is not null,
                            ReadMembers(entry),
                            description,
                            obsolete
                        )
                    );
                    break;
                case "enum":
                    enums.Add(
                        new EnumDecl(
                            i,
                            name,
                            entry.Get("underlying")!.Text,
                            entry.Get("flags") is not null,
                            [
                                .. entry
                                    .Get("members")!
                                    .Items.Select(
                                        (m, j) =>
                                            new EnumValueDecl(
                                                j,
                                                m.Get("name")!.Text,
                                                m.Get("value")!.Integer,
                                                m.Get("description")?.Text,
                                                m.Get("obsolete")?.Text
                                            )
                                    ),
                            ],
                            description,
                            obsolete
                        )
                    );
                    break;
                default:
                    unions.Add(
                        new UnionDecl(
                            i,
                            name,
                            [
                                .. entry
                                    .Get("cases")!
                                    .Items.Select(
                                        (c, j) =>
                                            new CaseDecl(
                                                j,
                                                c.Get("id")!.Text,
                                                c.Get("type")!.Text,
                                                (int)c.Get("tag")!.Integer
                                            )
                                    ),
                            ],
                            ReadMembers(entry),
                            description,
                            obsolete
                        )
                    );
                    break;
            }
        }

        var info = catalog.Get("info")!;
        return new CatalogModel(
            info.Get("title")!.Text,
            info.Get("version")!.Text,
            false,
            ServiceModel.Read(catalog),
            [.. (catalog.Get("closedUses")?.Items ?? []).Select(u => u.Text)],
            ServiceTypes(catalog),
            objects,
            enums,
            unions
        );
    }

    private static List<string> ServiceTypes(JsonValue catalog) =>
        [
            .. catalog
                .Get("services")!
                .Items.SelectMany(service =>
                    service
                        .Get("operations")!
                        .Items.Concat(
                            service
                                .Get("hubs")!
                                .Items.SelectMany(hub => hub.Get("operations")!.Items)
                        )
                )
                .SelectMany(operation =>
                    new[] { operation.Get("request")?.Text, operation.Get("response")?.Text }
                        .Concat(operation.Get("parameters")!.Items.Select(p => p.Get("type")?.Text))
                        .OfType<string>()
                ),
        ];

    private static List<MemberDecl> ReadMembers(JsonValue entry) =>
        [
            .. (entry.Get("members")?.Items ?? []).Select(
                (m, j) =>
                    new MemberDecl(
                        j,
                        m.Get("name")!.Text,
                        m.Get("type")!.Text,
                        m.Get("order") is { } order ? (int)order.Integer : null,
                        (int)m.Get("position")!.Integer,
                        m.Get("description")?.Text,
                        m.Get("obsolete")?.Text,
                        m.Get("clientDefault")
                    )
            ),
        ];
}
