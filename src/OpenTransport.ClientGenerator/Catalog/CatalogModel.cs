// Copyright (c) 2026 Objective Holdings Inc.
// SPDX-License-Identifier: LicenseRef-Objective-Holdings-SAL-1.0
// Source-available, not open source. Use is subject to LICENSE.md in the repository root.
using System;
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
        bool namespaced,
        string? typesNamespace = null
    )
    {
        Namespaced = namespaced;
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

    /// <summary>
    /// True for format 1.1, whose types are identified by namespace and name: every <c>Name</c> of a declaration is then
    /// the qualified name (OT-CAT-097).
    /// </summary>
    public bool Namespaced { get; }

    private HashSet<string>? _sharedSimpleNames;

    /// <summary>
    /// The start of the codec class name of a declared type, as the serialization generator writes it: the simple name, or
    /// the namespace and name joined by <c>_</c> when a type of another namespace has the simple name too.
    /// </summary>
    public string CodecStem(string name)
    {
        _sharedSimpleNames ??= SharedSimpleNames();
        var simple = TypeNames.Simple(name);
        return _sharedSimpleNames.Contains(simple) ? name.Replace('.', '_') : simple;
    }

    /// <summary>
    /// The simple names that two types with a codec have: enums, unions, the concrete objects, and the templates that a
    /// member, a parent, an abstract non-generic base, a service expression or a closed use closes (a template nothing closes
    /// has no codec).
    /// </summary>
    private HashSet<string> SharedSimpleNames()
    {
        var templates = Objects
            .Where(o => o.Parameters.Count > 0)
            .ToDictionary(o => o.Name, StringComparer.Ordinal);
        var abstractBases = Objects
            .Where(o => o.Abstract && o.Parameters.Count == 0)
            .ToDictionary(o => o.Name, StringComparer.Ordinal);
        var pending = new Stack<TypeExpr>();

        void Read(IEnumerable<string?> expressions)
        {
            foreach (var text in expressions.OfType<string>())
            {
                pending.Push(TypeExpressions.TryParse(text, out _)!);
            }
        }

        var concrete = Objects.Where(o => !o.Abstract && o.Parameters.Count == 0).ToList();
        Read(concrete.SelectMany(o => o.Members.Select(m => m.Type).Append(o.Parent)));
        Read(Unions.SelectMany(u => u.Members.Select(m => m.Type)));
        Read(ServiceExpressions);
        Read(ClosedUses);
        var closed = new HashSet<string>(StringComparer.Ordinal);
        var visitedBases = new HashSet<string>(StringComparer.Ordinal);
        while (pending.Count > 0)
        {
            switch (pending.Pop())
            {
                case ListExpr list:
                    pending.Push(list.Item);
                    break;
                case MapExpr map:
                    pending.Push(map.Value);
                    break;
                case NullableExpr nullable:
                    pending.Push(nullable.Inner);
                    break;
                case NamedExpr named:
                    foreach (var argument in named.Args)
                    {
                        pending.Push(argument);
                    }

                    if (
                        templates.TryGetValue(named.Name, out var template)
                        && closed.Add(named.Name)
                    )
                    {
                        Read(template.Members.Select(m => m.Type).Append(template.Parent));
                    }
                    else if (
                        abstractBases.TryGetValue(named.Name, out var baseObj)
                        && visitedBases.Add(named.Name)
                    )
                    {
                        Read(baseObj.Members.Select(m => m.Type).Append(baseObj.Parent));
                    }

                    break;
                default:
                    break;
            }
        }

        return new HashSet<string>(
            concrete
                .Select(o => o.Name)
                .Concat(closed)
                .Concat(Unions.Select(u => u.Name))
                .Concat(Enums.Select(e => e.Name))
                .GroupBy(TypeNames.Simple, StringComparer.Ordinal)
                .Where(g => g.Count() > 1)
                .Select(g => g.Key),
            StringComparer.Ordinal
        );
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
            Namespaced,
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
                [],
                Objects,
                Enums,
                Unions,
                Namespaced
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
            var name = entry.Get("namespace") is { } ns
                ? ns.Text + "." + entry.Get("name")!.Text
                : entry.Get("name")!.Text;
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
            unions,
            catalog.Get("format")!.Text != "1.0"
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
