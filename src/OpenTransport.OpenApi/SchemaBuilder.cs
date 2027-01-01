// Copyright (c) 2026 Objective Holdings Inc.
// SPDX-License-Identifier: LicenseRef-Objective-Holdings-SAL-1.0
// Source-available, not open source. Use is subject to LICENSE.md in the repository root.
using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Text.Json.Nodes;

namespace OpenTransport.OpenApi;

internal sealed class SchemaBuilder
{
    private static readonly int[] ProblemStatuses =
    [
        400,
        401,
        403,
        404,
        405,
        409,
        413,
        422,
        429,
        500,
        503,
    ];

    private readonly Catalog _catalog;
    private readonly Dictionary<string, JsonObject> _schemas = new(StringComparer.Ordinal);
    private readonly HashSet<string> _closed = new(StringComparer.Ordinal);

    // The id of each closed use by its structure, so a reach or a reference of a closed type never builds its id again
    // (review S1, #173). The text of a closing can be millions of characters long.
    private readonly Dictionary<TypeExpr, string> _closedIds = new(StructuralComparer.Instance);
    private IReadOnlySet<string> _openParameters = new HashSet<string>(StringComparer.Ordinal);

    internal SchemaBuilder(Catalog catalog, long documentBytes)
    {
        _catalog = catalog;
        _maxBytes = documentBytes;
    }

    public JsonObject Components()
    {
        foreach (var type in _catalog.Types.OrderBy(t => t.Name, StringComparer.Ordinal))
        {
            EmitDeclared(type);
        }

        foreach (var use in _catalog.ClosedUses)
        {
            Reach(use);
        }

        foreach (var type in _catalog.Types)
        {
            // A member of a generic template names the template's own parameters (Page<T> in Foo<T>): those
            // are open there, not closed uses (OpenTransport.NET-archive#115).
            _openParameters = new HashSet<string>(type.Parameters, StringComparer.Ordinal);
            foreach (var member in type.Members)
            {
                Reach(member.Type);
            }
        }

        _openParameters = new HashSet<string>(StringComparer.Ordinal);

        foreach (var service in _catalog.Services)
        {
            foreach (var op in service.Operations)
            {
                ReachOperation(op);
            }

            foreach (var hub in service.Hubs)
            {
                foreach (var op in hub.Operations)
                {
                    ReachOperation(op);
                }
            }
        }

        InstallProtocol("ProblemError", ProblemError(), MatchesProblemError);
        InstallProtocol("Problem", Problem(), MatchesProblem);
        var schemas = new JsonObject();
        foreach (var key in _schemas.Keys.OrderBy(k => k, StringComparer.Ordinal))
        {
            schemas[key] = _schemas[key];
        }

        return Nodes.Obj(("schemas", schemas));
    }

    public JsonNode SchemaOf(TypeExpr expression) => Inline(expression);

    // Counts text the document will hold, before the text is built. A count past the emit's budget is refused as
    // document-size-limit (#173). PathBuilder charges the paths, roles and operation ids it builds to the same budget.
    internal void Charge(long bytes)
    {
        CheckRoom(bytes);
        _documentBytes += bytes;
    }

    // Refuses, without charging, a text of the given bytes that would not fit the budget that is left. A temporary is
    // checked this way before it is built, and only what the document keeps is charged.
    internal void CheckRoom(long bytes)
    {
        if (bytes > _maxBytes - _documentBytes)
        {
            throw new OpenApiException(
                "invalid-catalog",
                "document-size-limit: the emitted document holds more than "
                    + _maxBytes
                    + " bytes of text"
            );
        }
    }

    // A schema that the document writes twice (application/json and application/msgpack, or the two frame media types).
    // Inline charges the one tree it builds; the second copy the document holds is charged before it is made.
    internal JsonObject SchemaWrittenTwice(TypeExpr expression)
    {
        var before = _documentBytes;
        var schema = Inline(expression);
        Charge(_documentBytes - before);
        return schema;
    }

    private void ReachOperation(CatalogOperation op)
    {
        foreach (var p in op.Parameters)
        {
            Reach(p.Type);
        }

        if (op.Request is not null)
        {
            Reach(op.Request);
        }

        if (op.Response is not null)
        {
            Reach(op.Response);
        }
    }

    // The bounds of OT-CAT-022 and OT-CAT-053 that the catalog check holds an expression to: at most 1,024 parts, at most
    // 64 levels and at most 512 closed types for one use site. A closed use that the check accepts stays within them, so
    // they refuse none; an open expression of a template that is never closed and has more parts is refused here and not
    // by the check (OT-CAT-022: a generator that closes templates stops for any input). A catalog nobody checked cannot make one closing grow without end (Node<Box<T>>,
    // Dup<Pair<T,T>>) or one use site close without end (a template that closes the next with two arguments at every step)
    // (#89, #159). The count of closed types is of the ones a use site closes for the first time; the check counts every
    // closed type its use site reaches through the members and the parent of a template, so the check's count is the
    // larger one.
    private const int MaxParts = 1024;

    private const int MaxNesting = 64;

    private const int MaxClosed = 512;

    // Total budgets per emit, so an unchecked catalog cannot grow memory across many use sites or large ancestor chains
    // (#173). The closed-type total repeats the catalog-wide closed-use bound of OT-CAT-022 (MAX_CLOSED_USES in
    // TypeRules.Generics.cs, 16,384) and is refused as generic-instantiation-limit. The property total and the byte total
    // are this emitter's own limits, refused as document-size-limit: OT-CAT-022 never counts the inherited members of
    // ordinary types. The property total has the value of MAX_CLOSED_PARTS too, but it is a different bound. The byte total
    // is the text of the document, charged as it is built (_documentBytes, #173). The copies are not shared because the
    // generator project references this one, not the reverse.
    private const int MaxTotalClosed = 16_384;

    private const int MaxTotalProperties = 1_048_576;

    // A closing is emitted from a worklist, not from the call that found it: a chain of closings, each in a member of the
    // one before, would spend a frame for every link and every level between them. It is queued with its id, the name it is
    // written under, so the id is built once.
    private readonly Queue<(string Id, NamedExpr Named)> _pending = new();
    private bool _draining;
    private int _closedAtThisUse;
    private int _totalProperties;

    // The text the document holds so far, in UTF-8 bytes, against the budget this emit was given (MaxDocumentBytes for the
    // public entry points). Strings are charged before they are built and nodes before they are added, so a closing, a path
    // or a long description that would pass the budget is refused before its text exists. A closed type's id is built once,
    // after its text length is checked against the budget that is left (CheckRoom of TextLength), and kept in _closedIds;
    // the id set charges it when the type first closes. A reference to a closed type is charged as Inline writes it, at the
    // length of the kept id.
    //
    // A node is charged the compact JSON it writes around its text, without the indentation the writer adds: the skeletons
    // below are the literals the emitter writes, and a leaf is charged its own compact JSON (SlotSchemas.LeafBytes). The
    // writer counts the written document, indentation included, and that count stays the exact bound.
    private readonly long _maxBytes;
    private long _documentBytes;

    private static readonly long ListBytes = Utf8Bytes(
        "{\"type\":\"array\",\"items\":,\"x-opentransport-kind\":\"list\"}"
    );

    private static readonly long MapBytes = Utf8Bytes(
        "{\"type\":\"object\",\"additionalProperties\":,\"x-opentransport-kind\":\"map\"}"
    );

    private static readonly long UuidKeysBytes =
        Utf8Bytes(",\"propertyNames\":")
        + Utf8Bytes(SlotSchemas.UuidPropertyNames().ToJsonString());

    private static readonly long NullableBytes = Utf8Bytes("{\"anyOf\":[,{\"type\":\"null\"}]}");

    private static readonly long RefBytes = Utf8Bytes("{\"$ref\":\"\"}");

    private static readonly long DynamicRefBytes = Utf8Bytes("{\"$dynamicRef\":\"\"}");

    private static readonly long ObjectBytes = Utf8Bytes(
        "{\"type\":\"object\",\"properties\":{},\"required\":[],\"additionalProperties\":false,\"x-opentransport-member-order\":[]}"
    );

    private static readonly long GenericBytes = Utf8Bytes(
        ",\"x-opentransport-generic\":{\"template\":\"\",\"args\":[]}"
    );

    private const string SchemaRef = "#/components/schemas/";

    private static long Utf8Bytes(string json) => Encoding.UTF8.GetByteCount(json);

    // One use site: an expression of the catalog (a member, a parameter, a request, a response, a closed use). What its
    // closings reach in turn is part of it.
    private void Reach(TypeExpr expression)
    {
        if (_draining)
        {
            ReachCore(expression);
            return;
        }

        _closedAtThisUse = 0;
        ReachCore(expression);
        _draining = true;
        while (_pending.TryDequeue(out var closed))
        {
            EmitClosed(closed);
        }

        _draining = false;
    }

    // The id of a closed use. A structure seen before has its id already, so nothing is built. A new one is built only after
    // its length is checked against the budget that is left: TextLength is no shorter than the id (a list is written List_ and
    // a map Map_, both shorter than their text), and it stops at the budget. The id is kept in _closedIds.
    private string ClosedId(NamedExpr named)
    {
        if (_closedIds.TryGetValue(named, out var known))
        {
            return known;
        }

        CheckRoom(TypeExpressions.TextLength(named, _maxBytes - _documentBytes));
        var id = SchemaNamer.Of(named);
        _closedIds[named] = id;
        return id;
    }

    private void ReachCore(TypeExpr expression)
    {
        switch (expression)
        {
            case NamedExpr named when named.Args.Count > 0:
                // The parts first, before the expression is walked, named or printed: an argument used twice doubles the
                // text at every closing (Dup<Pair<T,T>>) and at every level of a chain of parents, and the count stops the
                // walk at the limit. It holds an open expression too, which the test below would walk in full.
                if (TypeExpressions.Parts(named, MaxParts) > MaxParts)
                {
                    throw new OpenApiException(
                        "invalid-catalog",
                        "generic-instantiation-limit: a closed use of more than "
                            + MaxParts
                            + " parts"
                    );
                }

                // A generic that mentions an open parameter of the template being emitted, as a whole argument or inside
                // one (Box<T> as the parent of Derived<T>, Page<T>, Pair<T,int32> or Page<list<T>> as a member of Foo<T>),
                // is no closed type: Inline refers to the template schema, and a component for it would hold a $ref to "T"
                // (OpenTransport.NET-archive#115, #81).
                if (IsOpen(named))
                {
                    break;
                }

                // ClosedId builds the id once per closed type, after checking its text length against the budget that is left:
                // the text is no shorter than the id. The set records each closed type once, so a type that is reached again
                // is not charged again.
                var id = ClosedId(named);
                if (_closed.Add(id))
                {
                    if (++_closedAtThisUse > MaxClosed)
                    {
                        throw new OpenApiException(
                            "invalid-catalog",
                            "generic-instantiation-limit: a use site closes more than "
                                + MaxClosed
                                + " types"
                        );
                    }

                    if (_closed.Count > MaxTotalClosed)
                    {
                        throw new OpenApiException(
                            "invalid-catalog",
                            "generic-instantiation-limit: the emitted document closes more than "
                                + MaxTotalClosed
                                + " types"
                        );
                    }

                    // Names are ASCII here: the parser admits letters, digits and dots only.
                    Charge(id.Length);

                    // A closing that makes a closed member type nest more than 64 levels (a template whose member closes it
                    // again with a larger argument, Node<Box<T>>) is refused (OT-CAT-053).
                    if (TypeExpressions.Depth(named) > MaxNesting)
                    {
                        throw new OpenApiException(
                            "invalid-catalog",
                            "type-nesting-too-deep: closing '"
                                + named.Text
                                + "' nests more than "
                                + MaxNesting
                                + " levels"
                        );
                    }

                    foreach (var arg in named.Args)
                    {
                        ReachCore(arg);
                    }

                    _pending.Enqueue((id, named));
                }

                break;
            case ListExpr list:
                ReachCore(list.Item);
                break;
            case MapExpr map:
                ReachCore(map.Value);
                break;
            case NullableExpr nullable:
                ReachCore(nullable.Inner);
                break;
            case NamedExpr { Args.Count: 0 }:
                break;
        }
    }

    // The same test as Inline's: an argument names an open parameter, however deep, so the schema is the template's.
    private bool IsOpen(NamedExpr named) => named.Args.Any(MentionsOpenParameter);

    private bool MentionsOpenParameter(TypeExpr expression) =>
        expression switch
        {
            NamedExpr named when named.Args.Count == 0 => _openParameters.Contains(named.Name),
            NamedExpr named => named.Args.Any(MentionsOpenParameter),
            ListExpr list => MentionsOpenParameter(list.Item),
            MapExpr map => MentionsOpenParameter(map.Value),
            NullableExpr nullable => MentionsOpenParameter(nullable.Inner),
            _ => false,
        };

    private void EmitDeclared(CatalogType type)
    {
        Charge(Encoding.UTF8.GetByteCount(type.Name));
        _schemas[type.Name] = type.Entry switch
        {
            "enum" => EnumSchema(type),
            "union" => UnionSchema(type),
            _ => ObjectSchema(
                type,
                new Dictionary<string, TypeExpr>(StringComparer.Ordinal),
                type.Parameters
            ),
        };
    }

    private void EmitClosed((string Id, NamedExpr Named) closed)
    {
        var (id, named) = closed;
        if (!_catalog.ByName.TryGetValue(named.Name, out var type))
        {
            return;
        }

        var map = new Dictionary<string, TypeExpr>(StringComparer.Ordinal);
        for (var i = 0; i < type.Parameters.Count && i < named.Args.Count; i++)
        {
            map[type.Parameters[i]] = named.Args[i];
        }

        var schema = ObjectSchema(type, map, []);
        Charge(GenericBytes + Encoding.UTF8.GetByteCount(type.Name));
        schema["x-opentransport-generic"] = Nodes.Obj(
            ("template", JsonValue.Create(type.Name)),
            ("args", ArgsArray(named.Args))
        );
        _schemas[id] = schema;
    }

    private JsonArray ArgsArray(IReadOnlyList<TypeExpr> args)
    {
        var array = new JsonArray();
        foreach (var arg in args)
        {
            Nodes.Push(array, Inline(arg));
        }

        return array;
    }

    private JsonObject ObjectSchema(
        CatalogType type,
        Dictionary<string, TypeExpr> map,
        IReadOnlyList<string> openParameters
    )
    {
        Charge(ObjectBytes);
        var properties = new JsonObject();
        var required = new JsonArray();
        var order = new JsonArray();
        var previousOpen = _openParameters;
        _openParameters = new HashSet<string>(openParameters, StringComparer.Ordinal);
        var ancestors = Ancestors(type, map);
        var union = ancestors.Select(a => a.Type).FirstOrDefault(t => t.Entry == "union");
        if (union is not null && union.Cases.Any(c => c.Type == type.Name))
        {
            var id = union.Cases.First(c => c.Type == type.Name).Id;
            properties["$type"] = Nodes.Obj(
                ("type", JsonValue.Create("string")),
                ("const", JsonValue.Create(id))
            );
            Nodes.Push(required, JsonValue.Create("$type"));
            Nodes.Push(order, JsonValue.Create("$type"));
        }

        foreach (var (ancestor, ancestorMap) in ancestors)
        {
            AddMembers(ancestor, ancestorMap, properties, required, order);
        }

        AddMembers(type, map, properties, required, order);

        var result = Nodes.Obj(
            ("type", JsonValue.Create("object")),
            ("properties", properties),
            ("required", required),
            ("additionalProperties", JsonValue.Create(false)),
            ("x-opentransport-member-order", order)
        );
        if (type.Description is not null)
        {
            Charge(Encoding.UTF8.GetByteCount(type.Description));
            result["description"] = type.Description;
        }

        if (type.Obsolete)
        {
            result["deprecated"] = true;
        }

        if (type.Parameters.Count > 0 && map.Count == 0)
        {
            var defs = new JsonObject();
            var parameters = new JsonArray();
            foreach (var parameter in type.Parameters)
            {
                defs[parameter] = Nodes.Obj(("$dynamicAnchor", JsonValue.Create(parameter)));
                Nodes.Push(parameters, Nodes.Obj(("name", JsonValue.Create(parameter))));
            }

            result["$defs"] = defs;
            result["x-opentransport-generic-template"] = Nodes.Obj(("parameters", parameters));
        }

        _openParameters = previousOpen;
        return result;
    }

    private List<(CatalogType Type, Dictionary<string, TypeExpr> Map)> Ancestors(
        CatalogType type,
        Dictionary<string, TypeExpr> map
    )
    {
        var chain = new List<(CatalogType Type, Dictionary<string, TypeExpr> Map)>();
        var seen = new HashSet<string>(StringComparer.Ordinal) { type.Name };
        var current = type;
        var currentMap = map;
        while (current.Parent is not null)
        {
            if (current.Parent is not NamedExpr named)
            {
                throw new OpenApiException(
                    "invalid-catalog",
                    "unresolved parent '" + current.Parent.Text + "' of '" + current.Name + "'"
                );
            }

            if (!_catalog.ByName.TryGetValue(named.Name, out var parent))
            {
                throw new OpenApiException(
                    "invalid-catalog",
                    "unresolved parent '" + named.Text + "' of '" + current.Name + "'"
                );
            }

            if (parent.Entry is not "object" and not "union")
            {
                throw new OpenApiException(
                    "invalid-catalog",
                    "parent '"
                        + named.Text
                        + "' of '"
                        + current.Name
                        + "' is not an object or a union"
                );
            }

            if (named.Args.Count != parent.Parameters.Count)
            {
                throw new OpenApiException(
                    "invalid-catalog",
                    "parent '" + named.Text + "' of '" + current.Name + "' has the wrong arity"
                );
            }

            if (!seen.Add(parent.Name))
            {
                throw new OpenApiException(
                    "invalid-catalog",
                    "parent cycle at '" + parent.Name + "'"
                );
            }

            var args = named.Args.Select(a => TypeExpressions.Substitute(a, currentMap)).ToArray();
            if (args.Length > 0)
            {
                Reach(new NamedExpr(named.Name, args));
            }

            var parentMap = Bind(parent, args);
            chain.Insert(0, (parent, parentMap));
            current = parent;
            currentMap = parentMap;
        }

        return chain;
    }

    private static Dictionary<string, TypeExpr> Bind(CatalogType type, TypeExpr[] args)
    {
        var map = new Dictionary<string, TypeExpr>(StringComparer.Ordinal);
        for (var i = 0; i < type.Parameters.Count && i < args.Length; i++)
        {
            map[type.Parameters[i]] = args[i];
        }

        return map;
    }

    private void AddMembers(
        CatalogType type,
        Dictionary<string, TypeExpr> map,
        JsonObject properties,
        JsonArray required,
        JsonArray order
    )
    {
        foreach (var member in type.Members)
        {
            if (++_totalProperties > MaxTotalProperties)
            {
                throw new OpenApiException(
                    "invalid-catalog",
                    "document-size-limit: the emitted document has more than "
                        + MaxTotalProperties
                        + " properties"
                );
            }

            // The name is written three times (the key, required, x-opentransport-member-order), each in quotes, and the
            // description as it is. The type is charged where Inline writes it, so its text is not built here.
            Charge(
                3L * (Encoding.UTF8.GetByteCount(member.Name) + 2)
                    + (
                        member.Description is null
                            ? 0
                            : Encoding.UTF8.GetByteCount(member.Description)
                    )
            );
            var substituted = TypeExpressions.Substitute(member.Type, map);
            // Reach checks the parts of the type before anything walks or builds its text (a closed use of more than 1,024).
            Reach(substituted);
            var schema = Inline(substituted);
            if (member.Description is not null)
            {
                schema["description"] = member.Description;
            }

            if (member.Deprecated)
            {
                schema["deprecated"] = true;
            }

            properties[member.Name] = schema;
            Nodes.Push(required, JsonValue.Create(member.Name));
            Nodes.Push(order, JsonValue.Create(member.Name));
        }
    }

    private static JsonObject EnumSchema(CatalogType type)
    {
        var values = new JsonArray();
        var names = new JsonArray();
        var flags = new JsonObject();
        foreach (var member in type.EnumMembers)
        {
            Nodes.Push(values, member.Value.DeepClone());
            Nodes.Push(names, JsonValue.Create(member.Name));
            flags[member.Name] = member.Value.DeepClone();
        }

        var schema = SlotSchemas.IsLeaf(type.Underlying ?? "int32")
            ? (JsonObject)SlotSchemas.Leaf(type.Underlying ?? "int32")
            : Nodes.Obj(("type", JsonValue.Create("integer")));
        if (type.Flags)
        {
            schema["x-opentransport-flags"] = flags;
            schema["x-opentransport-kind"] = "flags";
        }
        else
        {
            schema["enum"] = values;
            schema["x-enum-varnames"] = names;
            schema["x-opentransport-kind"] = "enum";
        }

        if (type.Description is not null)
        {
            schema["description"] = type.Description;
        }

        if (type.Obsolete)
        {
            schema["deprecated"] = true;
        }

        return schema;
    }

    private JsonObject UnionSchema(CatalogType type)
    {
        var oneOf = new JsonArray();
        var mapping = new JsonObject();
        string? first = null;
        foreach (var kase in type.Cases.OrderBy(c => c.Tag))
        {
            first ??= kase.Id;
            Charge(RefBytes + SchemaRef.Length + Encoding.UTF8.GetByteCount(kase.Type));
            var reference = SchemaRef + kase.Type;
            Nodes.Push(oneOf, Nodes.Obj(("$ref", JsonValue.Create(reference))));
            mapping[kase.Id] = reference;
        }

        var schema = Nodes.Obj(
            ("oneOf", oneOf),
            (
                "discriminator",
                Nodes.Obj(
                    ("propertyName", JsonValue.Create("$type")),
                    ("mapping", mapping),
                    ("defaultMapping", JsonValue.Create(first ?? ""))
                )
            ),
            ("x-opentransport-kind", JsonValue.Create("union"))
        );
        if (type.Description is not null)
        {
            schema["description"] = type.Description;
        }

        return schema;
    }

    // Every node Inline writes is charged: its fixed cost, and the text of a reference, charged before the reference is built.
    private JsonObject Inline(TypeExpr expression)
    {
        switch (expression)
        {
            case KindExpr kind:
                Charge(SlotSchemas.LeafBytes(kind.Kind));
                return (JsonObject)SlotSchemas.Leaf(kind.Kind);
            case ListExpr list:
                Charge(ListBytes);
                return Nodes.Obj(
                    ("type", JsonValue.Create("array")),
                    ("items", Inline(list.Item)),
                    ("x-opentransport-kind", JsonValue.Create("list"))
                );
            case MapExpr mapExpr:
                Charge(MapBytes + (mapExpr.UuidKeys ? UuidKeysBytes : 0));
                var mapped = Nodes.Obj(
                    ("type", JsonValue.Create("object")),
                    ("additionalProperties", Inline(mapExpr.Value)),
                    ("x-opentransport-kind", JsonValue.Create("map"))
                );
                if (mapExpr.UuidKeys)
                {
                    mapped["propertyNames"] = SlotSchemas.UuidPropertyNames();
                }

                return mapped;
            case NullableExpr nullable:
                Charge(NullableBytes);
                return Nodes.Obj(
                    (
                        "anyOf",
                        Nodes.Arr(
                            Inline(nullable.Inner),
                            Nodes.Obj(("type", JsonValue.Create("null")))
                        )
                    )
                );
            case NamedExpr named when named.Args.Count == 0 && _openParameters.Contains(named.Name):
                Charge(DynamicRefBytes + 1 + named.Name.Length);
                return Nodes.Obj(("$dynamicRef", JsonValue.Create("#" + named.Name)));
            case NamedExpr named when named.Args.Count > 0 && IsOpen(named):
                Charge(RefBytes + SchemaRef.Length + named.Name.Length);
                return Nodes.Obj(("$ref", JsonValue.Create(SchemaRef + named.Name)));
            case NamedExpr named:
                // A known id is charged at its length; a new one at most its text length, which is walked, not built.
                _closedIds.TryGetValue(named, out var known);
                Charge(
                    RefBytes
                        + SchemaRef.Length
                        + (known?.Length ?? TypeExpressions.TextLength(named, _maxBytes))
                );
                return Nodes.Obj(
                    ("$ref", JsonValue.Create(SchemaRef + (known ?? ClosedId(named))))
                );
            default:
                throw new OpenApiException("invalid-catalog", "unknown type " + expression.Text);
        }
    }

    private void InstallProtocol(string name, JsonObject protocol, Func<CatalogType, bool> same)
    {
        if (_catalog.ByName.TryGetValue(name, out var declared) && !same(declared))
        {
            throw new OpenApiException(
                "invalid-catalog",
                "catalog type '" + name + "' is not the protocol " + name + " object"
            );
        }

        _schemas[name] = protocol;
    }

    private static bool MatchesProblem(CatalogType type) =>
        MatchesProtocol(
            type,
            ("detail", "nullable<string>", 0),
            ("errors", "list<ProblemError>", 1),
            ("status", "int32", 2),
            ("title", "string", 3),
            ("type", "string", 4)
        );

    private static bool MatchesProblemError(CatalogType type) =>
        MatchesProtocol(type, ("message", "string", 0), ("path", "string", 1));

    private static bool MatchesProtocol(
        CatalogType type,
        params (string Name, string Type, int Position)[] members
    )
    {
        if (type.Entry != "object" || type.Parent is not null || type.Parameters.Count != 0)
        {
            return false;
        }

        if (type.Members.Count != members.Length)
        {
            return false;
        }

        for (var i = 0; i < members.Length; i++)
        {
            var member = type.Members[i];
            var expected = members[i];
            if (
                member.Name != expected.Name
                || member.Type.Text != expected.Type
                || member.Position != expected.Position
            )
            {
                return false;
            }
        }

        return true;
    }

    internal static JsonObject ProblemError() =>
        Nodes.Obj(
            ("type", JsonValue.Create("object")),
            (
                "properties",
                Nodes.Obj(
                    ("message", SlotSchemas.Leaf("string")),
                    ("path", SlotSchemas.Leaf("string"))
                )
            ),
            ("required", Nodes.Arr(JsonValue.Create("message"), JsonValue.Create("path"))),
            ("additionalProperties", JsonValue.Create(false)),
            (
                "x-opentransport-member-order",
                Nodes.Arr(JsonValue.Create("message"), JsonValue.Create("path"))
            )
        );

    internal static JsonObject Problem()
    {
        var status = (JsonObject)SlotSchemas.Leaf("int32");
        var values = new JsonArray();
        foreach (var code in ProblemStatuses)
        {
            Nodes.Push(values, JsonValue.Create(code));
        }

        status["enum"] = values;
        var detail = Nodes.Obj(
            (
                "anyOf",
                Nodes.Arr(SlotSchemas.Leaf("string"), Nodes.Obj(("type", JsonValue.Create("null"))))
            )
        );
        var errors = Nodes.Obj(
            ("type", JsonValue.Create("array")),
            ("items", Nodes.Obj(("$ref", JsonValue.Create("#/components/schemas/ProblemError")))),
            ("x-opentransport-kind", JsonValue.Create("list"))
        );
        return Nodes.Obj(
            ("type", JsonValue.Create("object")),
            (
                "properties",
                Nodes.Obj(
                    ("detail", detail),
                    ("errors", errors),
                    ("status", status),
                    ("title", SlotSchemas.Leaf("string")),
                    ("type", SlotSchemas.Leaf("string"))
                )
            ),
            (
                "required",
                Nodes.Arr(
                    JsonValue.Create("detail"),
                    JsonValue.Create("errors"),
                    JsonValue.Create("status"),
                    JsonValue.Create("title"),
                    JsonValue.Create("type")
                )
            ),
            ("additionalProperties", JsonValue.Create(false)),
            (
                "x-opentransport-member-order",
                Nodes.Arr(
                    JsonValue.Create("detail"),
                    JsonValue.Create("errors"),
                    JsonValue.Create("status"),
                    JsonValue.Create("title"),
                    JsonValue.Create("type")
                )
            ),
            ("x-opentransport-kind", JsonValue.Create("problem"))
        );
    }
}

internal static class Nodes
{
    public static JsonObject Obj(params (string Key, JsonNode? Value)[] pairs)
    {
        var obj = new JsonObject();
        foreach (var (key, value) in pairs)
        {
            if (value is not null)
            {
                obj[key] = value;
            }
        }

        return obj;
    }

    public static JsonArray Arr(params JsonNode?[] items)
    {
        var array = new JsonArray();
        foreach (var item in items)
        {
            Push(array, item);
        }

        return array;
    }

    public static void Push(JsonArray array, JsonNode? item) => array.Add(item);

    public static JsonObject Sorted(JsonObject source)
    {
        var keys = source.Select(p => p.Key).OrderBy(k => k, StringComparer.Ordinal).ToArray();
        var ordered = new JsonObject();
        foreach (var key in keys)
        {
            source.Remove(key, out var node);
            ordered[key] = node;
        }

        return ordered;
    }
}
