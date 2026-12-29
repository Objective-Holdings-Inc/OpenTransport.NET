// Copyright (c) 2026 Objective Holdings Inc.
// SPDX-License-Identifier: LicenseRef-Objective-Holdings-SAL-1.0
// Source-available, not open source. Use is subject to LICENSE.md in the repository root.
using System.Collections.Generic;
using Microsoft.CodeAnalysis;

namespace OpenTransport.Serialization.Generator;

/// <summary>
/// The <c>OTS</c> diagnostics. Every one is an error. Each message starts with the code name (<c>duplicate-order:</c>),
/// which is the name <c>vectors/generator-diagnostics.json</c> uses for the faults it pins; <c>docs/diagnostics.md</c>
/// lists cause and fix of each id. Ids 0005, 0007, 0009 and 0021 are retired and never reused.
/// </summary>
public static class OtsDiagnostics
{
    private const string CATEGORY = "OpenTransport.Serialization";
    private static readonly List<DiagnosticDescriptor> _all = [];

    /// <summary>A reachable type has no <c>[DataContract]</c>.</summary>
    public static readonly DiagnosticDescriptor ContractMissing = Create(
        "OTS0001",
        "A type that crosses the wire is not a contract type",
        "contract-missing: '{0}' ({1}) has no [DataContract]; every type that crosses the wire is a contract type"
    );

    /// <summary><c>[DataContract]</c> carries an argument.</summary>
    public static readonly DiagnosticDescriptor ContractArgument = Create(
        "OTS0002",
        "[DataContract] takes no argument",
        "contract-argument: [DataContract] of '{0}' sets {1}; the type id is the C# type name and no argument changes a form"
    );

    /// <summary>A public property is neither marked nor ignored.</summary>
    public static readonly DiagnosticDescriptor MemberUnmarked = Create(
        "OTS0003",
        "A public property is neither a data member nor ignored",
        "member-unmarked: public property '{0}.{1}' has neither [DataMember] nor [IgnoreDataMember]; with a positional record write [property: DataMember]"
    );

    /// <summary><c>DataMember.Name</c> is refused.</summary>
    public static readonly DiagnosticDescriptor MemberName = Create(
        "OTS0004",
        "[DataMember(Name = ...)] is refused",
        "member-name: [DataMember(Name = ...)] on '{0}.{1}' is refused; the wire name is the C# name with its first character lowered ('{2}')"
    );

    /// <summary><c>IsRequired</c> or <c>EmitDefaultValue</c> on a data member.</summary>
    public static readonly DiagnosticDescriptor MemberArgument = Create(
        "OTS0006",
        "[DataMember] takes only Order",
        "member-argument: [DataMember({2})] on '{0}.{1}' is refused; every member is always written and always required"
    );

    /// <summary>A misuse of <c>[KnownType]</c> or of an abstract contract.</summary>
    public static readonly DiagnosticDescriptor KnownType = Create(
        "OTS0008",
        "A union is declared wrongly",
        "known-type: {1} ('{0}')"
    );

    /// <summary><c>[EnumMember(Value = ...)]</c>.</summary>
    public static readonly DiagnosticDescriptor EnumMemberValue = Create(
        "OTS0010",
        "[EnumMember(Value = ...)] is refused",
        "enum-member-value: [EnumMember(Value = ...)] on '{0}.{1}' is refused; an enum is written as its integer"
    );

    /// <summary><c>[CollectionDataContract]</c>.</summary>
    public static readonly DiagnosticDescriptor CollectionContract = Create(
        "OTS0011",
        "[CollectionDataContract] is refused",
        "collection-contract: [CollectionDataContract] on '{0}' is refused; collections are the list and map kinds"
    );

    /// <summary>A serializer attribute of another library.</summary>
    public static readonly DiagnosticDescriptor ForeignAttribute = Create(
        "OTS0012",
        "An attribute of another serializer is refused",
        "foreign-attribute: {1} on '{0}' is refused; nothing but the contract attributes may change a wire form"
    );

    /// <summary>A type that has no slot.</summary>
    public static readonly DiagnosticDescriptor NoSlot = Create(
        "OTS0013",
        "A type has no wire kind",
        "no-slot: '{0}' at {1} has no wire kind; {2}"
    );

    /// <summary>Two contract types with one namespace and name.</summary>
    public static readonly DiagnosticDescriptor DuplicateTypeName = Create(
        "OTS0014",
        "Two contract types have the same name",
        "duplicate-type-name: '{0}' and '{1}' are both named '{2}'; a type id is its namespace and name"
    );

    /// <summary>A contract record that is not sealed.</summary>
    public static readonly DiagnosticDescriptor NotSealed = Create(
        "OTS0015",
        "A contract record is not sealed",
        "not-sealed: contract record '{0}' must be sealed; only an abstract union base is not"
    );

    /// <summary>Two members of one level share an order.</summary>
    public static readonly DiagnosticDescriptor DuplicateOrder = Create(
        "OTS0016",
        "Two members of one level have the same order",
        "duplicate-order: members {1} of '{0}' declare the same Order {2} at inheritance level {3}; a tie is never broken (OT-WIRE-523)"
    );

    /// <summary>A member has a negative order.</summary>
    public static readonly DiagnosticDescriptor NegativeOrder = Create(
        "OTS0017",
        "A member has a negative order",
        "negative-order: member '{1}' of '{0}' declares Order {2}; an order is 0 or more (OT-WIRE-523)"
    );

    /// <summary>A wire name occurs twice in a chain.</summary>
    public static readonly DiagnosticDescriptor DuplicateMemberName = Create(
        "OTS0018",
        "A wire name occurs twice in a hierarchy",
        "duplicate-member-name: wire name '{1}' occurs twice in the chain of '{0}' ({2}); hiding a base member and names that differ only in the first letter's case are included (OT-WIRE-523)"
    );

    /// <summary>A wire name that is not a wire name.</summary>
    public static readonly DiagnosticDescriptor InvalidMemberName = Create(
        "OTS0019",
        "A wire name is not valid",
        "invalid-member-name: wire name '{1}' of '{0}' does not match ^[a-z][A-Za-z0-9]*$ (OT-WIRE-527)"
    );

    /// <summary>A case id that is not a wire name.</summary>
    public static readonly DiagnosticDescriptor InvalidCaseId = Create(
        "OTS0020",
        "A union case id is not valid",
        "invalid-case-id: case id '{1}' of union '{0}' does not match ^[a-z][A-Za-z0-9]*$ (OT-WIRE-527)"
    );

    /// <summary>A data member that is not an init-only property.</summary>
    public static readonly DiagnosticDescriptor NotImmutableMember = Create(
        "OTS0022",
        "A contract member is not immutable",
        "not-immutable-member: '{0}.{1}' {2}; a contract member is an init-only property"
    );

    /// <summary>A mutable collection or array.</summary>
    public static readonly DiagnosticDescriptor MutableCollection = Create(
        "OTS0023",
        "A contract uses a mutable collection",
        "mutable-collection: '{0}' at {1} is a mutable collection; use {2}"
    );

    /// <summary>A contract class that is not a record.</summary>
    public static readonly DiagnosticDescriptor NotARecord = Create(
        "OTS0024",
        "A contract type is not a record",
        "not-a-record: contract type '{0}' must be a record; a DTO is immutable"
    );

    /// <summary>A contract the generated code cannot construct.</summary>
    public static readonly DiagnosticDescriptor NotConstructible = Create(
        "OTS0025",
        "A contract cannot be constructed by the generated code",
        "not-constructible: '{0}' {1}"
    );

    /// <summary>A map whose key is not a string or a uuid.</summary>
    public static readonly DiagnosticDescriptor InvalidMapKey = Create(
        "OTS0026",
        "A map key is not a string or a uuid",
        "invalid-map-key: map key '{0}' at {1} is refused; a map key is a string or a uuid, System.Guid (OT-WIRE-514)"
    );

    /// <summary>A defect of the generator itself.</summary>
    public static readonly DiagnosticDescriptor InternalError = Create(
        "OTS0027",
        "The generator failed",
        "internal-error: the generator failed and emitted nothing: {0}; this is a defect of the generator, not of the contract"
    );

    /// <summary>A generic that grows without bound.</summary>
    public static readonly DiagnosticDescriptor GenericTooDeep = Create(
        "OTS0028",
        "A generic grows without bound",
        "generic-too-deep: closed generic '{0}' nests its type arguments more than {1} deep or has more than {2} closures; a generic whose member uses a larger version of itself (Box<Box<T>>) cannot be generated"
    );

    /// <summary>The options of the catalog are missing or malformed.</summary>
    public static readonly DiagnosticDescriptor CatalogInfoFault = Create(
        "OTS0029",
        "The catalog options are not valid",
        "catalog-info: {0}"
    );

    /// <summary>A name the catalog format refuses.</summary>
    public static readonly DiagnosticDescriptor CatalogName = Create(
        "OTS0030",
        "A name is refused by the catalog format",
        "{0}: {1}"
    );

    /// <summary>An enum the catalog format refuses.</summary>
    public static readonly DiagnosticDescriptor CatalogEnum = Create(
        "OTS0031",
        "An enum is refused by the catalog format",
        "{0}: {1}"
    );

    /// <summary>A description the catalog format refuses (OT-CAT-011).</summary>
    public static readonly DiagnosticDescriptor InvalidText = Create(
        "OTS0032",
        "A description is refused by the catalog format",
        "invalid-text: {1}"
    );

    /// <summary>A generic or a type expression the catalog format refuses.</summary>
    public static readonly DiagnosticDescriptor CatalogGeneric = Create(
        "OTS0033",
        "A generic or a type expression is refused by the catalog format",
        "{0}: {1}"
    );

    /// <summary>A union the catalog format cannot express.</summary>
    public static readonly DiagnosticDescriptor CatalogUnion = Create(
        "OTS0034",
        "A union is refused by the catalog format",
        "{0}: {1}"
    );

    /// <summary>A type that has no finite value (OT-CAT-023).</summary>
    public static readonly DiagnosticDescriptor UninhabitableType = Create(
        "OTS0035",
        "A type has no finite value",
        "uninhabitable-type: {1}"
    );

    /// <summary>A <c>[ClientDefault]</c> the catalog format refuses (OT-CAT-110).</summary>
    public static readonly DiagnosticDescriptor ClientDefault = Create(
        "OTS0036",
        "A client default is refused by the catalog format",
        "{0}: {1}"
    );

    /// <summary>A service, hub, mount, pattern or generated name the catalog format refuses (OT-CAT-070, 071, 091, 095).</summary>
    public static readonly DiagnosticDescriptor CatalogService = Create(
        "OTS0037",
        "A service or hub is refused by the catalog format",
        "{0}: {1}"
    );

    /// <summary>An operation shape, method, transport, parameter, problem or type the catalog format refuses (OT-CAT-060 to 064).</summary>
    public static readonly DiagnosticDescriptor CatalogOperation = Create(
        "OTS0038",
        "An operation is refused by the catalog format",
        "{0}: {1}"
    );

    /// <summary>A security roles declaration the catalog format refuses (OT-CAT-120 to 122).</summary>
    public static readonly DiagnosticDescriptor CatalogSecurity = Create(
        "OTS0039",
        "A security roles declaration is refused by the catalog format",
        "{0}: {1}"
    );

    /// <summary>A record hub declaration the catalog format refuses (OT-CAT-080).</summary>
    public static readonly DiagnosticDescriptor CatalogRecordHub = Create(
        "OTS0040",
        "A record hub is refused by the catalog format",
        "{0}: {1}"
    );

    /// <summary>Every descriptor, in id order.</summary>
    public static IReadOnlyList<DiagnosticDescriptor> All => _all;

    private static DiagnosticDescriptor Create(string id, string title, string messageFormat)
    {
        var descriptor = new DiagnosticDescriptor(
            id,
            title,
            messageFormat,
            CATEGORY,
            DiagnosticSeverity.Error,
            isEnabledByDefault: true,
            helpLinkUri: "https://github.com/Objective-Holdings-Inc/OpenTransport.NET/blob/main/docs/diagnostics.md#"
                + "ots"
                + id.Substring(3)
        );
        _all.Add(descriptor);
        return descriptor;
    }
}
