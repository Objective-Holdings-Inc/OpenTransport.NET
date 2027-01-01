// Copyright (c) 2026 Objective Holdings Inc.
// SPDX-License-Identifier: LicenseRef-Objective-Holdings-SAL-1.0
// Source-available, not open source. Use is subject to LICENSE.md in the repository root.
using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text.RegularExpressions;
using OpenTransport.ClientGenerator.Json;

namespace OpenTransport.ClientGenerator.Catalog;

/// <summary>
/// The shape of a catalog document: <c>spec/catalog.schema.json</c> written out by hand. Every object is closed (an
/// unknown key is a fault, OT-CAT-001), required keys, JSON types, patterns, lengths and enumerations are checked, and a
/// name that breaks its pattern carries the code of its pattern (<c>invalid-type-name</c> and the others).
/// </summary>
internal sealed partial class CatalogShape
{
    private const string SCHEMA = "schema";
    private const string INVALID_NAME = "invalid-name";
    private const int MAX_EXPRESSION_LENGTH = 4096;

    /// <summary>OT-CAT-071: the most code points of the <c>pattern</c> of a service, a hub and an operation.</summary>
    private const int MAX_PATTERN_LENGTH = 8192;
    private const int MAX_CLOSED_USES = 1024;

    private static readonly string[] _transports = ["rest", "websocket", "webtransport"];
    private static readonly string[] _shapes =
    [
        "unary",
        "server-stream",
        "client-stream",
        "duplex",
        "push",
    ];
    private static readonly string[] _shapes11 =
    [
        "unary",
        "server-stream",
        "client-stream",
        "duplex",
        "push",
        "file-download",
        "file-upload",
    ];
    private static readonly string[] _dispositions = ["attachment", "inline"];
    private static readonly HashSet<string> _activeMediaTypes = new(StringComparer.Ordinal)
    {
        "application/ecmascript",
        "application/javascript",
        "application/x-ecmascript",
        "application/x-javascript",
        "application/xhtml+xml",
        "application/xml",
        "image/svg+xml",
        "multipart/x-mixed-replace",
        "text/ecmascript",
        "text/html",
        "text/javascript",
        "text/javascript1.0",
        "text/javascript1.1",
        "text/javascript1.2",
        "text/javascript1.3",
        "text/javascript1.4",
        "text/javascript1.5",
        "text/jscript",
        "text/livescript",
        "text/x-ecmascript",
        "text/x-javascript",
        "text/xml",
        "text/xsl",
    };

    [GeneratedRegex(
        @"^[a-z0-9][a-z0-9!#$&^_.+-]{0,126}/[a-z0-9][a-z0-9!#$&^_.+-]{0,126}\z",
        RegexOptions.CultureInvariant
    )]
    private static partial Regex MediaTypePattern();

    private static readonly string[] _methods = ["GET", "DELETE", "POST", "PATCH"];
    private static readonly string[] _underlying =
    [
        "int8",
        "int16",
        "int32",
        "int64",
        "uint8",
        "uint16",
        "uint32",
        "uint64",
    ];
    private static readonly string[] _entryKinds = ["object", "enum", "union"];
    private static readonly int[] _problems = [400, 401, 403, 404, 409, 413, 422, 429, 503];

    private readonly List<Finding> _findings = [];

    /// <summary>OT-CAT-097: the most characters of a namespace.</summary>
    private const int MAX_NAMESPACE_LENGTH = 256;

    /// <summary>True for format 1.1, false for 1.0, null for a format text that is neither.</summary>
    private readonly bool? _namespaced;

    private CatalogShape(bool? namespaced) => _namespaced = namespaced;

    /// <summary>The faults of the document against the schema, sorted by pointer, then code; empty when it conforms.</summary>
    public static IReadOnlyList<Finding> Validate(JsonValue document, bool? namespaced)
    {
        var shape = new CatalogShape(namespaced);
        shape.Document(document);
        return Sort(shape._findings);
    }

    /// <summary>The findings without a second one for the same pointer and code, in pointer order, then code order.</summary>
    internal static IReadOnlyList<Finding> Sort(IEnumerable<Finding> findings) =>
        [
            .. findings
                .GroupBy(f => (f.Path, f.Code))
                .Select(g => g.First())
                .OrderBy(f => f.Path, StringComparer.Ordinal)
                .ThenBy(f => f.Code, StringComparer.Ordinal)
                .ThenBy(f => f.Message, StringComparer.Ordinal),
        ];

    [GeneratedRegex(@"^(0|[1-9][0-9]*)\.(0|[1-9][0-9]*)\z", RegexOptions.CultureInvariant)]
    private static partial Regex VersionPattern();

    [GeneratedRegex(@"^[A-Z][A-Za-z0-9]*\z", RegexOptions.CultureInvariant)]
    private static partial Regex UpperName();

    [GeneratedRegex(@"^[A-Z][A-Za-z0-9]*(\.[A-Z][A-Za-z0-9]*)*\z", RegexOptions.CultureInvariant)]
    private static partial Regex DottedName();

    [GeneratedRegex(@"^[A-Za-z0-9<>,.]+\z", RegexOptions.CultureInvariant)]
    private static partial Regex QualifiedExpressionCharacters();

    [GeneratedRegex(@"^[a-z][A-Za-z0-9]*\z", RegexOptions.CultureInvariant)]
    private static partial Regex LowerName();

    [GeneratedRegex(@"^[A-Za-z][A-Za-z0-9]*\z", RegexOptions.CultureInvariant)]
    private static partial Regex EnumMemberName();

    [GeneratedRegex(@"^[a-z][a-z0-9]*(-[a-z0-9]+)*\z", RegexOptions.CultureInvariant)]
    private static partial Regex IdPattern();

    [GeneratedRegex(@"^[A-Za-z][A-Za-z0-9._-]*\z", RegexOptions.CultureInvariant)]
    private static partial Regex RolePattern();

    [GeneratedRegex(@"^[A-Za-z0-9<>,]+\z", RegexOptions.CultureInvariant)]
    private static partial Regex ExpressionCharacters();

    private void Add(string code, string path, string message) =>
        _findings.Add(new Finding(code, path, message));

    private void Document(JsonValue document)
    {
        if (!Closed(document, ["format", "info", "types", "services"], out var keys))
        {
            return;
        }

        foreach (var (name, value) in keys)
        {
            switch (name)
            {
                case "$schema":
                    Text(value, 0);
                    break;
                case "format":
                    Pattern(value, VersionPattern(), SCHEMA, "a version \"<major>.<minor>\"");
                    break;
                case "info":
                    Info(value);
                    break;
                case "types":
                    Array(value, 0, TypeEntry);
                    break;
                case "services":
                    Array(value, 0, Service);
                    break;
                case "closedUses":
                    ClosedUses(value);
                    break;
                default:
                    Unknown(document, name);
                    break;
            }
        }
    }

    private void ClosedUses(JsonValue uses)
    {
        if (!Array(uses, 1, Expression))
        {
            return;
        }

        if (uses.Items.Count > MAX_CLOSED_USES)
        {
            Add(SCHEMA, uses.Path, $"at most {MAX_CLOSED_USES} closed uses (OT-CAT-004)");
        }

        Unique(uses, "duplicate-closed-use", "the closed uses are not unique (OT-CAT-004)");
    }

    private void Info(JsonValue info)
    {
        if (!Closed(info, ["title", "version"], out var keys))
        {
            return;
        }

        foreach (var (name, value) in keys)
        {
            switch (name)
            {
                case "title":
                    Text(value, 1);
                    break;
                case "version":
                    Pattern(value, VersionPattern(), SCHEMA, "a version \"<major>.<minor>\"");
                    break;
                default:
                    Unknown(info, name);
                    break;
            }
        }
    }

    private void TypeEntry(JsonValue entry)
    {
        if (entry.Kind != JsonValueKind.Object)
        {
            Add(SCHEMA, entry.Path, "a type entry must be an object");
            return;
        }

        var kind = entry.Get("entry");
        if (kind is null)
        {
            Add(SCHEMA, entry.Path, "the required key 'entry' is missing");
            return;
        }

        if (kind.Kind != JsonValueKind.String || !_entryKinds.Contains(kind.Text))
        {
            Add(SCHEMA, kind.Path, "'entry' must be one of object, enum, union");
            return;
        }

        switch (kind.Text)
        {
            case "object":
                ObjectEntry(entry);
                break;
            case "enum":
                EnumEntry(entry);
                break;
            default:
                UnionEntry(entry);
                break;
        }
    }

    private void ObjectEntry(JsonValue entry)
    {
        if (!Closed(entry, Required(["name", "entry", "members"]), out var keys))
        {
            return;
        }

        foreach (var (name, value) in keys)
        {
            switch (name)
            {
                case "name":
                    Pattern(
                        value,
                        UpperName(),
                        "invalid-type-name",
                        "a type name ^[A-Z][A-Za-z0-9]*$"
                    );
                    break;
                case "namespace" when _namespaced != false:
                    Namespace(value);
                    break;
                case "entry":
                    break;
                case "parent":
                    Expression(value);
                    break;
                case "parameters":
                    if (Array(value, 1, ParameterName))
                    {
                        Unique(value, "duplicate-parameter", "the type parameters are not unique");
                    }

                    break;
                case "abstract":
                    ConstTrue(value);
                    break;
                case "members":
                    Array(value, 0, Member);
                    break;
                case "description" or "obsolete":
                    Text(value, 1);
                    break;
                default:
                    Unknown(entry, name);
                    break;
            }
        }
    }

    private string[] Required(string[] keys) => _namespaced == true ? [.. keys, "namespace"] : keys;

    private void Namespace(JsonValue value)
    {
        Pattern(value, DottedName(), INVALID_NAME, "a namespace of segments ^[A-Z][A-Za-z0-9]*$");
        if (value.Kind == JsonValueKind.String && value.Text.Length > MAX_NAMESPACE_LENGTH)
        {
            Add(SCHEMA, value.Path, "a namespace is at most 256 characters (OT-CAT-097)");
        }
    }

    /// <summary>A place that holds the name of a declared type: qualified in format 1.1 (OT-CAT-097).</summary>
    private void TypeReference(JsonValue value) =>
        Pattern(
            value,
            _namespaced != false ? DottedName() : UpperName(),
            "invalid-type-name",
            "a type name"
        );

    private void ParameterName(JsonValue value) =>
        Pattern(value, UpperName(), INVALID_NAME, "a type parameter ^[A-Z][A-Za-z0-9]*$");

    private void Member(JsonValue member)
    {
        if (!Closed(member, ["name", "type", "position"], out var keys))
        {
            return;
        }

        foreach (var (name, value) in keys)
        {
            switch (name)
            {
                case "name":
                    Pattern(
                        value,
                        LowerName(),
                        "invalid-member-name",
                        "a wire name ^[a-z][A-Za-z0-9]*$"
                    );
                    break;
                case "type":
                    Expression(value);
                    break;
                case "position":
                    Integer(value, 0, SCHEMA, "invalid-position");
                    break;
                case "order":
                    Integer(value, 0, "negative-order", SCHEMA);
                    break;
                case "description" or "obsolete":
                    Text(value, 1);
                    break;
                case "clientDefault":
                    break;
                default:
                    Unknown(member, name);
                    break;
            }
        }
    }

    private void EnumEntry(JsonValue entry)
    {
        if (!Closed(entry, Required(["name", "entry", "underlying", "members"]), out var keys))
        {
            return;
        }

        foreach (var (name, value) in keys)
        {
            switch (name)
            {
                case "name":
                    Pattern(
                        value,
                        UpperName(),
                        "invalid-type-name",
                        "a type name ^[A-Z][A-Za-z0-9]*$"
                    );
                    break;
                case "namespace" when _namespaced != false:
                    Namespace(value);
                    break;
                case "entry":
                    break;
                case "underlying":
                    OneOf(value, _underlying);
                    break;
                case "flags":
                    ConstTrue(value);
                    break;
                case "members":
                    Array(value, 1, EnumMember);
                    break;
                case "description" or "obsolete":
                    Text(value, 1);
                    break;
                default:
                    Unknown(entry, name);
                    break;
            }
        }
    }

    private void EnumMember(JsonValue member)
    {
        if (!Closed(member, ["name", "value"], out var keys))
        {
            return;
        }

        foreach (var (name, value) in keys)
        {
            switch (name)
            {
                case "name":
                    Pattern(
                        value,
                        EnumMemberName(),
                        INVALID_NAME,
                        "an enum member name ^[A-Za-z][A-Za-z0-9]*$"
                    );
                    break;
                case "value":
                    if (value.Kind != JsonValueKind.Integer)
                    {
                        Add(
                            SCHEMA,
                            value.Path,
                            "an enum value is a JSON integer in canonical text, never text"
                        );
                    }

                    break;
                case "description" or "obsolete":
                    Text(value, 1);
                    break;
                default:
                    Unknown(member, name);
                    break;
            }
        }
    }

    private void UnionEntry(JsonValue entry)
    {
        if (!Closed(entry, Required(["name", "entry", "cases"]), out var keys))
        {
            return;
        }

        foreach (var (name, value) in keys)
        {
            switch (name)
            {
                case "name":
                    Pattern(
                        value,
                        UpperName(),
                        "invalid-type-name",
                        "a type name ^[A-Z][A-Za-z0-9]*$"
                    );
                    break;
                case "namespace" when _namespaced != false:
                    Namespace(value);
                    break;
                case "entry":
                    break;
                case "members":
                    Array(value, 0, Member);
                    break;
                case "cases":
                    Array(value, 1, UnionCase);
                    break;
                case "description" or "obsolete":
                    Text(value, 1);
                    break;
                default:
                    Unknown(entry, name);
                    break;
            }
        }
    }

    private void UnionCase(JsonValue unionCase)
    {
        if (!Closed(unionCase, ["id", "type", "tag"], out var keys))
        {
            return;
        }

        foreach (var (name, value) in keys)
        {
            switch (name)
            {
                case "id":
                    Pattern(value, LowerName(), "invalid-case-id", "a case id ^[a-z][A-Za-z0-9]*$");
                    break;
                case "type":
                    TypeReference(value);
                    break;
                case "tag":
                    Integer(value, 0, SCHEMA, "union-tag");
                    break;
                default:
                    Unknown(unionCase, name);
                    break;
            }
        }
    }

    private void Service(JsonValue service)
    {
        if (!Closed(service, ["id", "hubs", "operations"], out var keys))
        {
            return;
        }

        foreach (var (name, value) in keys)
        {
            switch (name)
            {
                case "id":
                    Pattern(
                        value,
                        IdPattern(),
                        INVALID_NAME,
                        "an id ^[a-z][a-z0-9]*(-[a-z0-9]+)*$"
                    );
                    break;
                case "pattern":
                    Text(value, 1, MAX_PATTERN_LENGTH);
                    break;
                case "mount":
                    Text(value, 1);
                    break;
                case "security":
                    Security(value, allowNull: _namespaced == true);
                    break;
                case "hubs":
                    Array(value, 0, Hub);
                    break;
                case "operations":
                    Array(value, 0, Operation);
                    break;
                case "description" or "obsolete":
                    Text(value, 1);
                    break;
                default:
                    Unknown(service, name);
                    break;
            }
        }
    }

    /// <summary>Unified <c>security</c> object: <c>{ "roles": [...] }</c>, or also <c>{ "roles": null }</c> on operations (OT-CAT-120).</summary>
    private void Security(JsonValue security, bool allowNull)
    {
        if (!Closed(security, ["roles"], out var keys))
        {
            return;
        }

        foreach (var (name, value) in keys)
        {
            if (name == "roles")
            {
                if (allowNull && value.Kind == JsonValueKind.Null)
                {
                    continue;
                }

                if (
                    Array(value, 0, Role)
                    && value.Items.All(item => item.Kind == JsonValueKind.String)
                )
                {
                    Unique(value, SCHEMA, "the roles are not unique");
                }
            }
            else
            {
                Unknown(security, name);
            }
        }
    }

    private void Role(JsonValue role) =>
        Pattern(role, RolePattern(), INVALID_NAME, "a role ^[A-Za-z][A-Za-z0-9._-]*$");

    private void Hub(JsonValue hub)
    {
        if (!Closed(hub, ["id", "pattern", "operations"], out var keys))
        {
            return;
        }

        foreach (var (name, value) in keys)
        {
            switch (name)
            {
                case "id":
                    Pattern(
                        value,
                        IdPattern(),
                        INVALID_NAME,
                        "an id ^[a-z][a-z0-9]*(-[a-z0-9]+)*$"
                    );
                    break;
                case "pattern":
                    Text(value, 1, MAX_PATTERN_LENGTH);
                    break;
                case "security":
                    Security(value, allowNull: _namespaced == true);
                    break;
                case "record":
                    Record(value);
                    break;
                case "operations":
                    Array(value, 1, Operation);
                    break;
                case "description" or "obsolete":
                    Text(value, 1);
                    break;
                default:
                    Unknown(hub, name);
                    break;
            }
        }
    }

    private void Record(JsonValue record)
    {
        if (!Closed(record, ["type", "patch"], out var keys))
        {
            return;
        }

        foreach (var (name, value) in keys)
        {
            if (name is "type" or "patch")
            {
                TypeReference(value);
            }
            else
            {
                Unknown(record, name);
            }
        }
    }

    private void Operation(JsonValue operation)
    {
        var shapeValue = operation.Get("shape");
        var shapeText =
            _namespaced == true && shapeValue is { Kind: JsonValueKind.String } s ? s.Text : null;
        var isDownload = shapeText == "file-download";
        var isUpload = shapeText == "file-upload";
        var isFile = isDownload || isUpload;
        string[] required =
            isDownload
                ? ["name", "pattern", "shape", "transports", "parameters", "file", "problems"]
            : isUpload
                ?
                [
                    "name",
                    "pattern",
                    "shape",
                    "transports",
                    "parameters",
                    "response",
                    "file",
                    "problems",
                ]
            : ["name", "pattern", "shape", "transports", "parameters", "response", "problems"];
        if (!Closed(operation, required, out var keys))
        {
            return;
        }

        foreach (var (name, value) in keys)
        {
            switch (name)
            {
                case "name":
                    Pattern(
                        value,
                        UpperName(),
                        INVALID_NAME,
                        "an operation name ^[A-Z][A-Za-z0-9]*$"
                    );
                    break;
                case "pattern":
                    Text(value, 0, MAX_PATTERN_LENGTH);
                    break;
                case "shape":
                    OneOf(value, _namespaced == true ? _shapes11 : _shapes);
                    break;
                case "method":
                    OneOf(value, _methods);
                    break;
                case "transports":
                    Transports(value);
                    break;
                case "parameters":
                    Array(value, 0, PathParameter);
                    break;
                case "request":
                    Expression(value);
                    break;
                case "response" when !isDownload:
                    Expression(value);
                    break;
                case "file" when isFile:
                    FileSpec(value, isDownload);
                    break;
                case "problems":
                    Problems(value);
                    break;
                case "security":
                    Security(value, allowNull: true);
                    break;
                case "summary" or "description" or "obsolete":
                    Text(value, 1);
                    break;
                default:
                    Unknown(operation, name);
                    break;
            }
        }
    }

    private void FileSpec(JsonValue file, bool isDownload)
    {
        string[] required = isDownload
            ? ["mediaTypes", "maxBytes"]
            : ["mediaTypes", "maxFileBytes", "maxTotalBytes"];
        if (!Closed(file, required, out var keys))
        {
            return;
        }

        foreach (var (name, value) in keys)
        {
            switch (name)
            {
                case "mediaTypes":
                    if (Array(value, 1, MediaType))
                    {
                        Unique(value, SCHEMA, "mediaTypes must be unique (OT-CAT-067)");
                    }

                    break;
                case "maxBytes" when isDownload:
                    PositiveInt(value, long.MaxValue);
                    break;
                case "disposition" when isDownload:
                    OneOf(value, _dispositions);
                    break;
                case "maxFileBytes" or "maxTotalBytes" when !isDownload:
                    PositiveInt(value, long.MaxValue);
                    break;
                case "minFiles" or "maxFiles" when !isDownload:
                    PositiveInt(value, int.MaxValue);
                    break;
                default:
                    Unknown(file, name);
                    break;
            }
        }
    }

    private void MediaType(JsonValue value)
    {
        if (value.Kind != JsonValueKind.String || value.Text.Length is < 3 or > 255)
        {
            Add(
                SCHEMA,
                value.Path,
                "a lower-case media type type/subtype with no parameter or wildcard (OT-CAT-067)"
            );
            return;
        }

        Pattern(
            value,
            MediaTypePattern(),
            SCHEMA,
            "a lower-case media type type/subtype with no parameter or wildcard (OT-CAT-067)"
        );
    }

    private void PositiveInt(JsonValue value, long max)
    {
        if (value.Kind != JsonValueKind.Integer || value.Integer < 1 || value.Integer > max)
        {
            Add(
                SCHEMA,
                value.Path,
                $"expected an integer from 1 to {max.ToString(CultureInfo.InvariantCulture)} (OT-CAT-068)"
            );
        }
    }

    internal static bool IsActiveMediaType(string mediaType) =>
        _activeMediaTypes.Contains(mediaType)
        || mediaType.EndsWith("+xml", StringComparison.Ordinal);

    private void Transports(JsonValue transports)
    {
        if (transports.Kind != JsonValueKind.Array)
        {
            Add("invalid-transports", transports.Path, "the transports are an array (OT-CAT-061)");
            return;
        }

        var unique =
            transports.Items.All(i => i.Kind == JsonValueKind.String)
            && transports.Items.Select(i => i.Text).Distinct(StringComparer.Ordinal).Count()
                == transports.Items.Count;
        var valid = transports.Items.All(i =>
            i.Kind == JsonValueKind.String && _transports.Contains(i.Text)
        );
        if (transports.Items.Count == 0 || !unique || !valid)
        {
            Add(
                "invalid-transports",
                transports.Path,
                "the transports are not a non-empty unique list of rest, websocket and webtransport (OT-CAT-061)"
            );
        }
    }

    private void Problems(JsonValue problems)
    {
        if (problems.Kind != JsonValueKind.Array)
        {
            Add(SCHEMA, problems.Path, "must be an array");
            return;
        }

        foreach (var item in problems.Items)
        {
            if (item.Kind != JsonValueKind.Integer || !_problems.Any(p => p == item.Integer))
            {
                Add(
                    SCHEMA,
                    item.Path,
                    "a problem status is one of 400, 401, 403, 404, 409, 413, 422, 429, 503 (OT-CAT-063)"
                );
            }
        }

        Unique(problems, SCHEMA, "the problem statuses are not unique");
    }

    private void PathParameter(JsonValue parameter)
    {
        if (!Closed(parameter, ["name", "type"], out var keys))
        {
            return;
        }

        foreach (var (name, value) in keys)
        {
            switch (name)
            {
                case "name":
                    Pattern(
                        value,
                        LowerName(),
                        INVALID_NAME,
                        "a path parameter name ^[a-z][A-Za-z0-9]*$"
                    );
                    break;
                case "type":
                    Expression(value);
                    break;
                case "description":
                    Text(value, 1);
                    break;
                default:
                    Unknown(parameter, name);
                    break;
            }
        }
    }

    private void Expression(JsonValue value)
    {
        if (value.Kind != JsonValueKind.String)
        {
            Add(SCHEMA, value.Path, "a type expression is a string");
        }
        else if (value.Text.Length == 0)
        {
            Add(SCHEMA, value.Path, "a type expression is not empty");
        }
        else if (value.Text.Length > MAX_EXPRESSION_LENGTH)
        {
            Add(SCHEMA, value.Path, "a type expression is at most 4096 characters (OT-CAT-052)");
        }
        else if (
            !(
                _namespaced != false ? QualifiedExpressionCharacters() : ExpressionCharacters()
            ).IsMatch(value.Text)
        )
        {
            Add(
                SCHEMA,
                value.Path,
                "a type expression holds only letters, digits, '<', '>', ',' and in format 1.1 '.' (OT-CAT-050)"
            );
        }
    }

    /// <summary>The object must be an object and hold every required key; returns its members, in document order.</summary>
    private bool Closed(
        JsonValue value,
        string[] required,
        out IReadOnlyList<JsonProperty> properties
    )
    {
        properties = value.Properties;
        if (value.Kind != JsonValueKind.Object)
        {
            Add(SCHEMA, value.Path, "must be an object");
            return false;
        }

        var missing = required.Where(r => value.Get(r) is null).ToList();
        if (missing.Count > 0)
        {
            Add(
                SCHEMA,
                value.Path,
                "the required key(s) are missing: " + string.Join(", ", missing)
            );
        }

        return true;
    }

    private void Unknown(JsonValue owner, string key) =>
        Add(SCHEMA, StrictJson.Child(owner.Path, key), "this key is not allowed here (OT-CAT-001)");

    private bool Array(JsonValue value, int minItems, Action<JsonValue> item)
    {
        if (value.Kind != JsonValueKind.Array)
        {
            Add(SCHEMA, value.Path, "must be an array");
            return false;
        }

        if (value.Items.Count < minItems)
        {
            Add(
                SCHEMA,
                value.Path,
                "must have at least " + minItems.ToString(CultureInfo.InvariantCulture) + " item(s)"
            );
        }

        foreach (var child in value.Items)
        {
            item(child);
        }

        return true;
    }

    private void Unique(JsonValue array, string code, string message)
    {
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var item in array.Items)
        {
            var key =
                item.Kind == JsonValueKind.Integer
                    ? item.Integer.ToString(CultureInfo.InvariantCulture)
                    : item.Text;
            if (!seen.Add(key))
            {
                Add(code, array.Path, message);
                return;
            }
        }
    }

    private void Text(JsonValue value, int minLength, int maxCodePoints = int.MaxValue)
    {
        if (value.Kind != JsonValueKind.String)
        {
            Add(SCHEMA, value.Path, "must be a string");
        }
        else if (value.Text.Length < minLength)
        {
            Add(SCHEMA, value.Path, "must not be empty");
        }
        else if (value.Text.Length > maxCodePoints && CodePoints(value.Text) > maxCodePoints)
        {
            // A surrogate pair is one code point, as maxLength of JSON Schema counts (OT-CAT-071).
            Add(
                SCHEMA,
                value.Path,
                $"is at most {maxCodePoints.ToString(CultureInfo.InvariantCulture)} code points (OT-CAT-071)"
            );
        }
    }

    private static int CodePoints(string text)
    {
        return text.EnumerateRunes().Count();
    }

    private void Pattern(JsonValue value, Regex pattern, string code, string described)
    {
        if (value.Kind != JsonValueKind.String)
        {
            Add(SCHEMA, value.Path, "must be a string");
        }
        else if (!pattern.IsMatch(value.Text))
        {
            Add(code, value.Path, $"'{value.Text}' is not {described}");
        }
    }

    /// <summary>
    /// An integer of at least <paramref name="minimum"/> and at most <see cref="int.MaxValue"/> (every position, order and
    /// tag becomes a C# <c>int</c>, so a larger one cannot be a rank or an <c>Order</c>); a fault carries the code of its side.
    /// </summary>
    private void Integer(JsonValue value, int minimum, string belowCode, string aboveCode)
    {
        if (value.Kind != JsonValueKind.Integer)
        {
            Add(SCHEMA, value.Path, "must be an integer in canonical text (OT-CAT-001)");
        }
        else if (value.Integer < minimum)
        {
            Add(
                belowCode,
                value.Path,
                $"{value.Integer} is below {minimum.ToString(CultureInfo.InvariantCulture)}"
            );
        }
        else if (value.Integer > int.MaxValue)
        {
            Add(
                aboveCode,
                value.Path,
                $"{value.Integer} is above {int.MaxValue.ToString(CultureInfo.InvariantCulture)}, the largest rank, order or tag of a C# int"
            );
        }
    }

    private void ConstTrue(JsonValue value)
    {
        if (value.Kind != JsonValueKind.Boolean || !value.Boolean)
        {
            Add(SCHEMA, value.Path, "is present only as true");
        }
    }

    private void OneOf(JsonValue value, string[] allowed)
    {
        if (value.Kind != JsonValueKind.String || !allowed.Contains(value.Text))
        {
            Add(SCHEMA, value.Path, "must be one of " + string.Join(", ", allowed));
        }
    }
}
