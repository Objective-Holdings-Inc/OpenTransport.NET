// Copyright (c) 2026 Objective Holdings Inc.
// SPDX-License-Identifier: LicenseRef-Objective-Holdings-SAL-1.0
// Source-available, not open source. Use is subject to LICENSE.md in the repository root.
using System;
using System.Collections.Generic;
using System.Linq;
using OpenTransport.Serialization.Tests;
using TUnit.Core;

namespace OpenTransport.Serialization.Generator.Tests;

/// <summary>The text of every message, exactly: the code name, the type and member it names, the replacement it proposes.</summary>
internal sealed class MessageTests
{
    private static readonly Dictionary<string, string> _expected = new(StringComparer.Ordinal)
    {
        ["OTS0028|an expanding generic"] =
            "generic-too-deep: closed generic 'Box' nests its type arguments more than 16 deep or has more than 256 closures; a generic whose member uses a larger version of itself (Box<Box<T>>) cannot be generated",
        ["OTS0001|member type without a contract"] =
            "contract-missing: 'Inner' (A.Item) has no [DataContract]; every type that crosses the wire is a contract type",
        ["OTS0001|enum without a contract"] =
            "contract-missing: 'E' (A.Item) has no [DataContract]; every type that crosses the wire is a contract type",
        ["OTS0002|DataContract Name"] =
            "contract-argument: [DataContract] of 'A' sets Name; the type id is the C# type name and no argument changes a form",
        ["OTS0002|DataContract Namespace"] =
            "contract-argument: [DataContract] of 'A' sets Namespace; the type id is the C# type name and no argument changes a form",
        ["OTS0003|unmarked property"] =
            "member-unmarked: public property 'A.Y' has neither [DataMember] nor [IgnoreDataMember]; with a positional record write [property: DataMember]",
        ["OTS0003|unmarked positional parameter"] =
            "member-unmarked: public property 'A.X' has neither [DataMember] nor [IgnoreDataMember]; with a positional record write [property: DataMember]",
        ["OTS0004|DataMember Name"] =
            "member-name: [DataMember(Name = ...)] on 'A.X' is refused; the wire name is the C# name with its first character lowered ('x')",
        ["OTS0006|IsRequired"] =
            "member-argument: [DataMember(IsRequired)] on 'A.X' is refused; every member is always written and always required",
        ["OTS0006|EmitDefaultValue"] =
            "member-argument: [DataMember(EmitDefaultValue)] on 'A.X' is refused; every member is always written and always required",
        ["OTS0008|abstract contract without cases"] =
            "known-type: an abstract contract is a union and declares its cases with [KnownType]; none is declared ('Base')",
        ["OTS0008|KnownType on a concrete record"] =
            "known-type: [KnownType] is only for an abstract union base ('A')",
        ["OTS0008|case that does not derive from the base"] =
            "known-type: case 'Other' must be a sealed record that derives from the union base ('Base')",
        ["OTS0010|EnumMember Value"] =
            "enum-member-value: [EnumMember(Value = ...)] on 'E.X' is refused; an enum is written as its integer",
        ["OTS0011|CollectionDataContract"] =
            "collection-contract: [CollectionDataContract] on 'A' is refused; collections are the list and map kinds",
        ["OTS0012|System.Text.Json attribute"] =
            "foreign-attribute: [JsonPropertyName] on 'A.X' is refused; nothing but the contract attributes may change a wire form",
        ["OTS0013|DateTime"] =
            "no-slot: 'DateTime' at A.X has no wire kind; use DateTimeOffset, or DateOnly for a date",
        ["OTS0013|char"] = "no-slot: 'char' at A.X has no wire kind; use string",
        ["OTS0013|object"] = "no-slot: 'object' at A.X has no wire kind; use JsonNode, or a union",
        ["OTS0013|tuple"] =
            "no-slot: '(int, int)' at A.X has no wire kind; use a [DataContract] record",
        ["OTS0013|Stream"] = "no-slot: 'Stream' at A.X has no wire kind; use a bytes body (byte[])",
        ["OTS0013|Memory"] = "no-slot: 'Memory<byte>' at A.X has no wire kind; use byte[]",
        ["OTS0013|HashSet"] =
            "no-slot: 'HashSet<int>' at A.X has no wire kind; a set is not a kind; use IReadOnlyList<T> (or IReadOnlyCollection<T>)",
        ["OTS0013|IReadOnlySet (point P30)"] =
            "no-slot: 'IReadOnlySet<int>' at A.X has no wire kind; a set is not a kind; use IReadOnlyList<T> (or IReadOnlyCollection<T>)",
        ["OTS0013|ISet"] =
            "no-slot: 'ISet<int>' at A.X has no wire kind; a set is not a kind; use IReadOnlyList<T> (or IReadOnlyCollection<T>)",
        ["OTS0013|IEnumerable"] =
            "no-slot: 'IEnumerable<int>' at A.X has no wire kind; use IReadOnlyList<T> (or IReadOnlyCollection<T>)",
        ["OTS0013|ImmutableArray"] =
            "no-slot: 'ImmutableArray<int>' at A.X has no wire kind; use IReadOnlyList<T> (or IReadOnlyCollection<T>)",
        ["OTS0012|ISerializable"] =
            "foreign-attribute: ISerializable on 'A' is refused; nothing but the contract attributes may change a wire form",
        ["OTS0012|IXmlSerializable"] =
            "foreign-attribute: IXmlSerializable on 'A' is refused; nothing but the contract attributes may change a wire form",
        ["OTS0026|string? key"] =
            "invalid-map-key: map key 'string?' at A.X is refused; a map key is a string or a uuid, System.Guid (OT-WIRE-514)",
        ["OTS0025|file-local type"] =
            "not-constructible: 'F' is not accessible to the generated code (it is private, protected or file-local, or internal to another assembly)",
        ["OTS0025|private nested enum"] =
            "not-constructible: 'Hidden' is not accessible to the generated code (it is private, protected or file-local, or internal to another assembly)",
        ["OTS0022|private getter"] =
            "not-immutable-member: 'A.X' has no accessible get accessor; a contract member is an init-only property",
        ["OTS0017|a derived negative order that hides a base member"] =
            "negative-order: member 'x' of 'A' declares Order -1; an order is 0 or more (OT-WIRE-523)",
        ["OTS0026|dictionary with an int key"] =
            "invalid-map-key: map key 'int' at A.X is refused; a map key is a string or a uuid, System.Guid (OT-WIRE-514)",
        ["OTS0026|read-only dictionary with an int key"] =
            "invalid-map-key: map key 'int' at A.X is refused; a map key is a string or a uuid, System.Guid (OT-WIRE-514)",
        ["OTS0026|key of bytes"] =
            "invalid-map-key: map key 'byte[]' at A.X is refused; a map key is a string or a uuid, System.Guid (OT-WIRE-514)",
        ["OTS0026|key of a uri"] =
            "invalid-map-key: map key 'Uri' at A.X is refused; a map key is a string or a uuid, System.Guid (OT-WIRE-514)",
        ["OTS0026|key of a nullable uuid"] =
            "invalid-map-key: map key 'Guid?' at A.X is refused; a map key is a string or a uuid, System.Guid (OT-WIRE-514)",
        ["OTS0026|key of a list"] =
            "invalid-map-key: map key 'IReadOnlyList<string>' at A.X is refused; a map key is a string or a uuid, System.Guid (OT-WIRE-514)",
        ["OTS0026|key of a date"] =
            "invalid-map-key: map key 'DateOnly' at A.X is refused; a map key is a string or a uuid, System.Guid (OT-WIRE-514)",
        ["OTS0026|int key inside a list"] =
            "invalid-map-key: map key 'long' at A.X[] is refused; a map key is a string or a uuid, System.Guid (OT-WIRE-514)",
        ["OTS0026|int key inside a map value"] =
            "invalid-map-key: map key 'int' at A.X{} is refused; a map key is a string or a uuid, System.Guid (OT-WIRE-514)",
        ["OTS0026|key of a contract type"] =
            "invalid-map-key: map key 'Key' at A.Item is refused; a map key is a string or a uuid, System.Guid (OT-WIRE-514)",
        ["OTS0026|key that is the argument of a closed generic"] =
            "invalid-map-key: map key 'int' at Registry.ById is refused; a map key is a string or a uuid, System.Guid (OT-WIRE-514)",
        ["OTS0013|struct"] = "no-slot: 'S' at A.Item has no wire kind; use a sealed record",
        ["OTS0013|interface"] =
            "no-slot: 'IDisposable' at A.X has no wire kind; use a sealed [DataContract] record",
        ["OTS0014|two types named alike"] =
            "duplicate-type-name: 'One.Holder.Dup' and 'One.Dup' are both named 'One.Dup'; a type id is its namespace and name",
        ["OTS0015|record that is not sealed"] =
            "not-sealed: contract record 'A' must be sealed; only an abstract union base is not",
        ["OTS0016|same order in a level"] =
            "duplicate-order: members 'x', 'y' of 'A' declare the same Order 1 at inheritance level 0; a tie is never broken (OT-WIRE-523)",
        ["OTS0017|negative order"] =
            "negative-order: member 'x' of 'A' declares Order -1; an order is 0 or more (OT-WIRE-523)",
        ["OTS0018|names that differ in the first letter"] =
            "duplicate-member-name: wire name 'x' occurs twice in the chain of 'A' (A.X, A.x); hiding a base member and names that differ only in the first letter's case are included (OT-WIRE-523)",
        ["OTS0018|a base member hidden"] =
            "duplicate-member-name: wire name 'x' occurs twice in the chain of 'A' (Base.X, A.x); hiding a base member and names that differ only in the first letter's case are included (OT-WIRE-523)",
        ["OTS0019|underscore in a wire name"] =
            "invalid-member-name: wire name 'a_b' of 'A' does not match ^[a-z][A-Za-z0-9]*$ (OT-WIRE-527)",
        ["OTS0019|non-ASCII wire name"] =
            "invalid-member-name: wire name 'élan' of 'A' does not match ^[a-z][A-Za-z0-9]*$ (OT-WIRE-527)",
        ["OTS0020|non-ASCII case id"] =
            "invalid-case-id: case id 'élan' of union 'U' does not match ^[a-z][A-Za-z0-9]*$ (OT-WIRE-527)",
        ["OTS0022|set accessor"] =
            "not-immutable-member: 'A.X' has a set accessor; a contract member is an init-only property",
        ["OTS0022|DataMember on a field"] =
            "not-immutable-member: 'A.X' is a field; a contract member is an init-only property",
        ["OTS0022|mutable public field"] =
            "not-immutable-member: 'A.Counter' is a mutable field; a contract member is an init-only property",
        ["OTS0022|readonly field with DataMember"] =
            "not-immutable-member: 'A.X' is a field; a contract member is an init-only property",
        ["OTS0023|List"] =
            "mutable-collection: 'List<int>' at A.X is a mutable collection; use IReadOnlyList<T> (or IReadOnlyCollection<T>)",
        ["OTS0023|array"] =
            "mutable-collection: 'int[]' at A.X is a mutable collection; use IReadOnlyList<T> (or IReadOnlyCollection<T>)",
        ["OTS0023|Dictionary"] =
            "mutable-collection: 'Dictionary<string, int>' at A.X is a mutable collection; use IReadOnlyDictionary<string, V>",
        ["OTS0023|IList"] =
            "mutable-collection: 'IList<int>' at A.X is a mutable collection; use IReadOnlyList<T> (or IReadOnlyCollection<T>)",
        ["OTS0023|ICollection"] =
            "mutable-collection: 'ICollection<int>' at A.X is a mutable collection; use IReadOnlyList<T> (or IReadOnlyCollection<T>)",
        ["OTS0023|IDictionary"] =
            "mutable-collection: 'IDictionary<string, int>' at A.X is a mutable collection; use IReadOnlyDictionary<string, V>",
        ["OTS0023|list of arrays"] =
            "mutable-collection: 'int[]' at A.X[] is a mutable collection; use IReadOnlyList<T> (or IReadOnlyCollection<T>)",
        ["OTS0024|class"] = "not-a-record: contract type 'A' must be a record; a DTO is immutable",
        ["OTS0025|get-only property"] =
            "not-constructible: 'A' has no accessible constructor whose parameters name data members, and init accessors, that cover every data member; give each member an init accessor, or write a positional record",
        ["OTS0025|private set"] =
            "not-constructible: 'A' has no accessible constructor whose parameters name data members, and init accessors, that cover every data member; give each member an init accessor, or write a positional record",
        ["OTS0025|constructor that names no member"] =
            "not-constructible: 'A' has no accessible constructor whose parameters name data members, and init accessors, that cover every data member; give each member an init accessor, or write a positional record",
    };

    [Test]
    public void EveryDiagnosticHasTheExactMessageOfItsCase()
    {
        var failures = new List<string>();
        var checkedKeys = new HashSet<string>(StringComparer.Ordinal);
        foreach (var (id, name, source) in DiagnosticTests.Positive())
        {
            var key = id + "|" + name;
            var diagnostic = Harness
                .Generate(source)
                .GeneratorDiagnostics.FirstOrDefault(d => d.Id == id);
            if (!_expected.TryGetValue(key, out var expected))
            {
                failures.Add(key + ": no expected message");
            }
            else if (diagnostic is null)
            {
                failures.Add(key + ": not reported");
            }
            else if (
                diagnostic.GetMessage(System.Globalization.CultureInfo.InvariantCulture) != expected
            )
            {
                failures.Add(
                    key
                        + ":\n  got      "
                        + diagnostic.GetMessage(System.Globalization.CultureInfo.InvariantCulture)
                        + "\n  expected "
                        + expected
                );
            }

            checkedKeys.Add(key);
        }

        failures.AddRange(
            _expected
                .Keys.Where(k => !checkedKeys.Contains(k))
                .Select(k => k + ": expected message of a case that is gone")
        );
        Expect.That(failures.Count == 0, string.Join("\n", failures));
    }

    [Test]
    public void TheInternalErrorMessageNamesTheFailure()
    {
        var compilation = Harness.Compile(
            Harness.Prelude + "[DataContract] public sealed record A([property: DataMember] int X);"
        );
        var diagnostic = WireGenerator.Generate(compilation, [null!]).Diagnostics.Single();
        var message = diagnostic.GetMessage(System.Globalization.CultureInfo.InvariantCulture);
        Expect.That(
            diagnostic.Id == "OTS0027"
                && message.StartsWith(
                    "internal-error: the generator failed and emitted nothing: ",
                    StringComparison.Ordinal
                )
                && message.EndsWith(
                    "; this is a defect of the generator, not of the contract",
                    StringComparison.Ordinal
                ),
            message
        );
    }
}
