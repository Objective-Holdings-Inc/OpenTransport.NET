// Copyright (c) 2026 Objective Holdings Inc.
// SPDX-License-Identifier: LicenseRef-Objective-Holdings-SAL-1.0
// Source-available, not open source. Use is subject to LICENSE.md in the repository root.
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;

namespace OpenTransport.Serialization.Generator.Tests;

/// <summary>The contracts the catalog format refuses and the exact diagnostics each must raise; shared with the tests that hold them against the reference check.</summary>
internal static class CatalogDiagnosticCases
{
    private const string USINGS = "using System.ComponentModel;\n";

    /// <summary>The case: an id, a name, the contract source and every diagnostic it must raise, as <c>OTS####|message</c>, in order.</summary>
    internal static IEnumerable<(string Id, string Name, string Source, string[] Expected)> All()
    {
        yield return (
            "OTS0030",
            "invalid-type-name",
            "[DataContract] public sealed record my_type { [DataMember] public required int X { get; init; } }",
            [
                "OTS0030|invalid-type-name: type name 'my_type' does not match ^[A-Z][A-Za-z0-9]*$ (OT-CAT-010); rename the type",
            ]
        );
        yield return (
            "OTS0030",
            "reserved-type-name",
            "[DataContract] public sealed record Duration { [DataMember] public required int X { get; init; } }",
            [
                "OTS0030|reserved-type-name: 'Duration' shadows a core type of C# or Dart in generated code (OT-CAT-091); rename the type",
            ]
        );
        yield return (
            "OTS0030",
            "name-case-collision of types",
            """
            [DataContract] public sealed record Foo { [DataMember] public required int X { get; init; } }
            [DataContract] public sealed record FOO { [DataMember] public required int X { get; init; } }
            """,
            [
                "OTS0030|name-case-collision: type name 'Foo' differs from 'FOO' only in case: both would be one file or one identifier in generated code (OT-CAT-010)",
            ]
        );
        yield return (
            "OTS0030",
            "reserved-word as a type",
            "[DataContract] public sealed record Function { [DataMember] public required int X { get; init; } }",
            [
                "OTS0030|reserved-word: 'Function' is a built-in identifier of Dart and cannot be declared as a type (OT-CAT-093)",
            ]
        );
        yield return (
            "OTS0030",
            "reserved-word as a member",
            "[DataContract] public sealed record A { [DataMember] public required int Class { get; init; } }",
            [
                "OTS0030|reserved-word: 'A.Class' (wire name 'class') is a reserved word of Dart, which has no escape (OT-CAT-093); rename the member",
            ]
        );
        yield return (
            "OTS0030",
            "reserved-word as a core type of Dart",
            "[DataContract] public sealed record A { [DataMember] public required int Int { get; init; } }",
            [
                "OTS0030|reserved-word: 'A.Int' (wire name 'int') has the name of a core type of Dart, which a field of that name hides inside its class (OT-CAT-093); rename the member",
            ]
        );
        yield return (
            "OTS0030",
            "reserved-member-name",
            "[DataContract] public sealed record A { [DataMember] public required int HashCode { get; init; } }",
            [
                "OTS0030|reserved-member-name: 'A.HashCode' (wire name 'hashCode') is a member that C# or Dart defines on every object (OT-CAT-092); rename the member",
            ]
        );
        yield return (
            "OTS0030",
            "member-named-as-its-type",
            "[DataContract] public sealed record Foo { [DataMember] public required int foo { get; init; } }",
            [
                "OTS0030|member-named-as-its-type: 'Foo.foo' (wire name 'foo') has the name of its enclosing type in another first-letter case (OT-CAT-092); rename the member",
            ]
        );
        yield return (
            "OTS0030",
            "member-named-as-type-parameter",
            """
            [DataContract] public sealed record Box<T> { [DataMember] public required T t { get; init; } }
            [DataContract] public sealed record Holder { [DataMember] public required Box<int> B { get; init; } }
            """,
            [
                "OTS0030|member-named-as-type-parameter: 'Box.t' (wire name 't') has the name of a type parameter of 'Box' in another first-letter case (OT-CAT-092); rename the member",
            ]
        );
        yield return (
            "OTS0030",
            "parameter-shadows-type",
            """
            [DataContract] public sealed record Item { [DataMember] public required int X { get; init; } }
            [DataContract] public sealed record Page<Item> { [DataMember] public required Item Value { get; init; } }
            [DataContract] public sealed record Holder { [DataMember] public required Page<int> P { get; init; } }
            """,
            [
                "OTS0030|parameter-shadows-type: type parameter 'Item' of 'Page' has the name of a declared type (OT-CAT-010); name it T, TValue or similar",
            ]
        );
        yield return (
            "OTS0030",
            "reserved-type-parameter-name",
            """
            [DataContract] public sealed record Page<String> { [DataMember] public required IReadOnlyList<String> Items { get; init; } }
            [DataContract] public sealed record Holder { [DataMember] public required Page<int> P { get; init; } }
            """,
            [
                "OTS0030|reserved-type-parameter-name: type parameter 'String' of 'Page' has the name of a type that generated code uses unqualified (OT-CAT-094)",
            ]
        );
        yield return (
            "OTS0030",
            "invalid-name of a type parameter",
            """
            [DataContract] public sealed record Page<t> { [DataMember] public required IReadOnlyList<t> Items { get; init; } }
            [DataContract] public sealed record Holder { [DataMember] public required Page<int> P { get; init; } }
            """,
            [
                "OTS0030|invalid-name: type parameter 't' of 'Page' does not match ^[A-Z][A-Za-z0-9]*$ (OT-CAT-010)",
            ]
        );
        yield return (
            "OTS0030",
            "invalid-name of an enum member",
            "[DataContract] public enum E { [EnumMember] Not_Set = 0 }",
            [
                "OTS0030|invalid-name: 'E.Not_Set' does not match ^[A-Za-z][A-Za-z0-9]*$ (OT-CAT-010); rename the constant",
            ]
        );
        yield return (
            "OTS0030",
            "reserved-word as an enum member",
            "[DataContract] public enum E { [EnumMember] Default = 0 }",
            [
                "OTS0030|reserved-word: 'E.Default' is, with its first letter lowered, a reserved word of Dart (OT-CAT-093); rename the constant",
            ]
        );
        yield return (
            "OTS0030",
            "reserved-word as an enum member of a core type of Dart",
            "[DataContract] public enum E { [EnumMember] Int = 0 }",
            [
                "OTS0030|reserved-word: 'E.Int' is, with its first letter lowered, the name of a core type of Dart (OT-CAT-093); rename the constant",
            ]
        );
        yield return (
            "OTS0030",
            "reserved-member-name of an enum",
            "[DataContract] public enum E { [EnumMember] Name = 0 }",
            [
                "OTS0030|reserved-member-name: 'E.Name' is a member that a Dart enum defines itself (OT-CAT-092); rename the constant",
            ]
        );
        yield return (
            "OTS0030",
            "name-case-collision of enum members",
            "[DataContract] public enum E { [EnumMember] Red = 0, [EnumMember] RED = 1 }",
            [
                "OTS0030|name-case-collision: 'E.RED' differs from 'Red' only in case: both would be one identifier in generated code (OT-CAT-010)",
            ]
        );
        yield return (
            "OTS0031",
            "duplicate-enum-value",
            "[DataContract] public enum E { [EnumMember] A = 1, [EnumMember] B = 1 }",
            [
                "OTS0031|duplicate-enum-value: 'E.B' has the value 1 of 'E.A'; an alias is a second name for one value",
            ]
        );
        yield return (
            "OTS0031",
            "flags-negative-value",
            "[DataContract] [System.Flags] public enum F { [EnumMember] Neg = -1 }",
            [
                "OTS0031|flags-negative-value: 'F.Neg' = -1 is negative: a flags value is a set of bits",
            ]
        );
        yield return (
            "OTS0031",
            "an enum with no member",
            "[DataContract] public enum E { }",
            ["OTS0031|schema: enum 'E' has no member; an enum entry needs at least one"]
        );
        yield return (
            "OTS0032",
            "a description with a format character",
            USINGS
                + "[DataContract] [Description(\"a\\u200Bb\")] public sealed record A { [DataMember] public required int X { get; init; } }",
            [
                "OTS0032|invalid-text: the [Description] of 'A' has U+200B at index 1, a format character (invisible or bidirectional control) (OT-CAT-011)",
            ]
        );
        yield return (
            "OTS0032",
            "an empty description",
            USINGS
                + "[DataContract] public sealed record A { [Description(\"\")] [DataMember] public required int X { get; init; } }",
            [
                "OTS0032|invalid-text: the [Description] of 'A.X' is empty: a description is a non-empty string",
            ]
        );
        yield return (
            "OTS0032",
            "a description of a carriage return",
            USINGS + "[DataContract] public enum E { [EnumMember] [Description(\"a\\rb\")] A = 0 }",
            [
                "OTS0032|invalid-text: the [Description] of 'E.A' has U+000D at index 1, a control character (OT-CAT-011)",
            ]
        );
        yield return (
            "OTS0032",
            "a description that is too long",
            USINGS
                + "[DataContract] [Description(\""
                + new string('x', 4097)
                + "\")] public sealed record A { [DataMember] public required int X { get; init; } }",
            [
                "OTS0032|invalid-text: the [Description] of 'A' is 4097 UTF-16 code units long and the limit is 4096 (OT-CAT-011)",
            ]
        );
        // the review's inputs, verbatim (S2b round 1, B1 and B2)
        yield return (
            "OTS0033",
            "B1 a contract nested in a generic type",
            """
            internal static class Outer<T> { [DataContract] public sealed record Inner { [DataMember] public required T Value { get; init; } } }
            [DataContract] internal sealed record Holder { [DataMember] public required Outer<int>.Inner Item { get; init; } }
            """,
            [
                "OTS0033|schema: 'Inner' is nested in the generic type 'Outer<T>', and a catalog type has no containing type arguments (a closed 'Outer<...>.Inner' would be written as 'Inner' and lose them); move 'Inner' out of the generic type",
            ]
        );
        yield return (
            "OTS0033",
            "B1 an enum nested in a generic type",
            """
            internal static class Outer<T> { [DataContract] public enum E { [EnumMember] A = 0 } }
            [DataContract] internal sealed record Holder { [DataMember] public required Outer<int>.E Item { get; init; } }
            """,
            [
                "OTS0033|schema: 'E' is nested in the generic type 'Outer<T>', and a catalog type has no containing type arguments (a closed 'Outer<...>.E' would be written as 'E' and lose them); move 'E' out of the generic type",
            ]
        );
        yield return (
            "OTS0033",
            "B1 an abstract base nested in a generic type",
            """
            internal static class Outer<T> { [DataContract] public abstract record Base { [DataMember] public required T Value { get; init; } } }
            [DataContract] internal sealed record Derived : Outer<int>.Base { [DataMember] public required int Other { get; init; } }
            """,
            [
                "OTS0033|schema: 'Base' is nested in the generic type 'Outer<T>', and a catalog type has no containing type arguments (a closed 'Outer<...>.Base' would be written as 'Base' and lose them); move 'Base' out of the generic type",
            ]
        );
        yield return (
            "OTS0033",
            "B1 a union nested in a generic type",
            """
            internal static class Outer<T> { [DataContract] [KnownType(typeof(Case))] public abstract record U { [DataMember] public required T Value { get; init; } } }
            [DataContract] internal sealed record Case : Outer<int>.U { [DataMember] public required int Other { get; init; } }
            """,
            [
                "OTS0033|schema: 'U' is nested in the generic type 'Outer<T>', and a catalog type has no containing type arguments (a closed 'Outer<...>.U' would be written as 'U' and lose them); move 'U' out of the generic type",
            ]
        );
        yield return (
            "OTS0033",
            "B1 a type nested in a generic type that is closed twice",
            """
            internal static class Outer<T> { [DataContract] public sealed record Inner { [DataMember] public required T Value { get; init; } } }
            [DataContract] internal sealed record Holder { [DataMember] public required Outer<int>.Inner A { get; init; } [DataMember] public required Outer<string>.Inner B { get; init; } }
            """,
            [
                "OTS0033|schema: 'Inner' is nested in the generic type 'Outer<T>', and a catalog type has no containing type arguments (a closed 'Outer<...>.Inner' would be written as 'Inner' and lose them); move 'Inner' out of the generic type",
            ]
        );
        yield return (
            "OTS0033",
            "B2 a map keyed by a type parameter, closed to Guid",
            """
            [DataContract] public sealed record Bag<TKey, TValue> { [DataMember] public required IReadOnlyDictionary<TKey, TValue> Items { get; init; } }
            [DataContract] public sealed record Holder { [DataMember] public required Bag<Guid, int> Bag { get; init; } }
            """,
            [
                "OTS0033|invalid-map-key: map key 'TKey' in the type of 'Bag.Items' is not a string or a uuid; a type parameter is refused as a key too, because a template is written once (OT-CAT-051, OT-WIRE-514); use a string or System.Guid key, or wrap the map in a contract type",
            ]
        );
        yield return (
            "OTS0033",
            "B2 a map keyed by a type parameter, closed to string",
            """
            [DataContract] public sealed record Bag<TKey, TValue> { [DataMember] public required IReadOnlyDictionary<TKey, TValue> Items { get; init; } }
            [DataContract] public sealed record Holder { [DataMember] public required Bag<string, int> Bag { get; init; } }
            """,
            [
                "OTS0033|invalid-map-key: map key 'TKey' in the type of 'Bag.Items' is not a string or a uuid; a type parameter is refused as a key too, because a template is written once (OT-CAT-051, OT-WIRE-514); use a string or System.Guid key, or wrap the map in a contract type",
            ]
        );
        yield return (
            "OTS0030",
            "N7 a Windows device name",
            "[DataContract] public sealed record Aux { [DataMember] public required int X { get; init; } }",
            [
                "OTS0030|reserved-type-name: 'Aux' is a Windows device name that a file <Name>.g.cs would open, which the C# contract-type generator refuses; rename the type",
            ]
        );
        yield return (
            "OTS0030",
            "N7 the name of the closed use roots type",
            "[DataContract] public sealed record ClosedUseRoots { [DataMember] public required int X { get; init; } }",
            [
                "OTS0030|reserved-type-name: 'ClosedUseRoots' is the name of a type that the C# contract-type generator writes for closed uses; rename the type",
            ]
        );
        yield return (
            "OTS0030",
            "N8 two abstract bases with one name",
            """
            namespace A { [DataContract] public abstract record Base { [DataMember] public required int X { get; init; } } [DataContract] public sealed record One : Base { [DataMember] public required int Y { get; init; } } }
            namespace B { [DataContract] public abstract record Base { [DataMember] public required int X { get; init; } } [DataContract] public sealed record Two : Base { [DataMember] public required int Y { get; init; } } }
            """,
            [
                "OTS0030|duplicate-type-name: type name 'Base' is declared twice (OT-CAT-010): two contract types, or two closures of one, have the simple name 'Base'; a catalog type is named by its simple name, so rename one of them",
            ]
        );
        yield return (
            "OTS0033",
            "generic-argument-is-collection",
            """
            [DataContract] public sealed record Page<T> { [DataMember] public required T Value { get; init; } }
            [DataContract] public sealed record A { [DataMember] public required Page<IReadOnlyList<int>> P { get; init; } }
            """,
            [
                "OTS0033|generic-argument-is-collection: 'list<int32>' in the type of 'A.P' is a collection and cannot be an argument of 'Page': a generated DTO owns and freezes its collections, which it cannot do for a member typed by a type parameter; wrap the collection in a contract type (OT-CAT-054)",
            ]
        );
        yield return (
            "OTS0033",
            "nullable-type-parameter",
            """
            [DataContract] public sealed record Box<T> { [DataMember] public T? Maybe { get; init; } }
            [DataContract] public sealed record A { [DataMember] public required Box<int> B { get; init; } }
            """,
            [
                "OTS0033|nullable-type-parameter: the type of 'Box.Maybe' makes the type parameter 'T' nullable; in C# 'T?' on an unconstrained type parameter is no Nullable<T>, so the argument itself must say it is nullable, as in Box<int?> (OT-CAT-055)",
            ]
        );
        yield return (
            "OTS0033",
            "type-nesting-too-deep",
            "[DataContract] public sealed record A { [DataMember] public required "
                + string.Concat(Enumerable.Repeat("IReadOnlyList<", 65))
                + "int"
                + new string('>', 65)
                + " X { get; init; } }",
            [
                "OTS0033|type-nesting-too-deep: the type of 'A.X' nests 65 levels and the most is 64, the depth limit of a value (OT-CAT-053)",
            ]
        );
        yield return (
            "OTS0033",
            "non-regular-generic",
            """
            [DataContract] public sealed record Node<T> { [DataMember] public Node<int>? Next { get; init; } [DataMember] public required T Value { get; init; } }
            [DataContract] public sealed record A { [DataMember] public required Node<string> N { get; init; } }
            """,
            [
                "OTS0033|non-regular-generic: 'Node' names 'Node<int32>' on a path back to itself with arguments other than its own parameters <T>: closing it would never end (OT-CAT-022)",
            ]
        );
        yield return (
            "OTS0033",
            "generic-instantiation-limit",
            FanSource(513),
            [
                "OTS0033|generic-instantiation-limit: closing 'Fan<int32>' leads to more than 512 closed types or an expression of more than 1024 parts (OT-CAT-022)",
            ]
        );
        yield return (
            "OTS0034",
            "a generic union",
            """
            [DataContract] [KnownType(typeof(C))] public abstract record U<T> { [DataMember] public required T Value { get; init; } }
            [DataContract] public sealed record C : U<int> { [DataMember] public required int X { get; init; } }
            [DataContract] public sealed record A { [DataMember] public required U<int> V { get; init; } }
            """,
            [
                "OTS0034|schema: union 'U' cannot be written: a union entry has no type parameters and no parent, so a generic union and a union that derives from another contract are refused; declare the shared members in the union itself",
            ]
        );
        yield return (
            "OTS0034",
            "a union with a parent",
            """
            [DataContract] public abstract record Base { [DataMember] public required int Id { get; init; } }
            [DataContract] [KnownType(typeof(C))] public abstract record U : Base;
            [DataContract] public sealed record C : U { [DataMember] public required int X { get; init; } }
            """,
            [
                "OTS0034|schema: union 'U' cannot be written: a union entry has no type parameters and no parent, so a generic union and a union that derives from another contract are refused; declare the shared members in the union itself",
            ]
        );
        yield return (
            "OTS0034",
            "case-not-object",
            """
            [DataContract] [KnownType(typeof(Gen<int>))] public abstract record U;
            [DataContract] public sealed record Gen<T> : U { [DataMember] public required T Value { get; init; } }
            """,
            [
                "OTS0034|case-not-object: case type 'Gen' of union 'U' is a closed generic; a case is a concrete, non-generic object type",
            ]
        );
        yield return (
            "OTS0034",
            "union-subtype-not-case",
            """
            [DataContract] [KnownType(typeof(A))] public abstract record U;
            [DataContract] public sealed record A : U { [DataMember] public required int X { get; init; } }
            [DataContract] public sealed record B : U { [DataMember] public required int Y { get; init; } }
            """,
            [
                "OTS0034|union-subtype-not-case: 'B' derives from the union 'U' and is not one of its [KnownType] cases; a slot of the union that holds it would have no tag to write",
            ]
        );
        yield return (
            "OTS0035",
            "uninhabitable-type through a closed generic",
            """
            [DataContract] public sealed record Box<T> { [DataMember] public required T Value { get; init; } }
            [DataContract] public sealed record Bad { [DataMember] public required Box<Bad> B { get; init; } }
            """,
            [
                "OTS0035|uninhabitable-type: 'Bad' has no finite value: its required members lead back to itself; make one of them nullable or a list",
            ]
        );
        yield return (
            "OTS0035",
            "uninhabitable-type of a union whose only case needs the union",
            """
            [DataContract] [KnownType(typeof(C))] public abstract record U;
            [DataContract] public sealed record C : U { [DataMember] public required U Next { get; init; } }
            """,
            [
                "OTS0035|uninhabitable-type: 'C' has no finite value: its required members lead back to itself; make one of them nullable or a list",
                "OTS0035|uninhabitable-type: 'U' has no finite value: none of its cases has one",
            ]
        );
        yield return (
            "OTS0035",
            "uninhabitable-type",
            "[DataContract] public sealed record A { [DataMember] public required A Self { get; init; } }",
            [
                "OTS0035|uninhabitable-type: 'A' has no finite value: its required members lead back to itself; make one of them nullable or a list",
            ]
        );
        yield return (
            "OTS0036",
            "client-default-missing",
            "[DataContract] public sealed record A { [DataMember, ClientDefault] public required int X { get; init; } }",
            [
                "OTS0036|client-default-missing: 'A.X' is marked with [ClientDefault] and has no constant default (OT-CAT-110)",
            ]
        );
        yield return (
            "OTS0036",
            "client-default-not-constant",
            "[DataContract] public sealed record A { [DataMember, ClientDefault] public required int X { get; init; } = Environment.ProcessorCount; }",
            [
                "OTS0036|client-default-not-constant: 'A.X' clientDefault is not a compile-time constant of the slot (OT-CAT-110)",
            ]
        );
        yield return (
            "OTS0036",
            "client-default-not-constant.sources-differ",
            """
            [DataContract] public sealed record A
            {
                [DataMember, ClientDefault]
                public required int X { get; init; } = 7;
                public A(int X = 1) { }
            }
            """,
            [
                "OTS0036|client-default-not-constant: 'A.X' has more than one constant default (constructor parameter 1, property initializer 7) (OT-CAT-110)",
            ]
        );
        yield return (
            "OTS0036",
            "client-default-not-constant.two-constructors",
            """
            [DataContract] public sealed record A
            {
                [DataMember, ClientDefault]
                public required int X { get; init; }
                public A(int X = 1) { }
                public A(string name, int X = 2) { }
            }
            """,
            [
                "OTS0036|client-default-not-constant: 'A.X' has more than one constant default (constructor parameter 1, constructor parameter 2) (OT-CAT-110)",
            ]
        );
        yield return (
            "OTS0036",
            "client-default-ineligible.flags",
            """
            [DataContract] [System.Flags] public enum F { [EnumMember] None = 0, [EnumMember] A = 1 }
            [DataContract] public sealed record Holder { [DataMember, ClientDefault] public required F X { get; init; } = F.None; }
            """,
            [
                "OTS0036|client-default-ineligible: 'Holder.X' is not a slot a client default can carry: clientDefault is a boolean, an integer, a plain enum integer, a string, or null of one of those, and not a flags member (OT-CAT-110)",
            ]
        );
        yield return (
            "OTS0036",
            "client-default-ineligible.list",
            "[DataContract] public sealed record A { [DataMember, ClientDefault] public required IReadOnlyList<int> X { get; init; } }",
            [
                "OTS0036|client-default-ineligible: 'A.X' is not a slot a client default can carry: clientDefault is a boolean, an integer, a plain enum integer, a string, or null of one of those, and not a flags member (OT-CAT-110)",
            ]
        );
        yield return (
            "OTS0036",
            "client-default-ineligible.object",
            """
            [DataContract] public sealed record Inner { [DataMember] public required int X { get; init; } }
            [DataContract] public sealed record A { [DataMember, ClientDefault] public required Inner Y { get; init; } }
            """,
            [
                "OTS0036|client-default-ineligible: 'A.Y' is not a slot a client default can carry: clientDefault is a boolean, an integer, a plain enum integer, a string, or null of one of those, and not a flags member (OT-CAT-110)",
            ]
        );
        yield return (
            "OTS0036",
            "client-default-ineligible.uuid",
            "[DataContract] public sealed record A { [DataMember, ClientDefault] public required Guid X { get; init; } }",
            [
                "OTS0036|client-default-ineligible: 'A.X' is not a slot a client default can carry: clientDefault is a boolean, an integer, a plain enum integer, a string, or null of one of those, and not a flags member (OT-CAT-110)",
            ]
        );
        yield return (
            "OTS0036",
            "client-default-ineligible.uri",
            "[DataContract] public sealed record A { [DataMember, ClientDefault] public required Uri X { get; init; } }",
            [
                "OTS0036|client-default-ineligible: 'A.X' is not a slot a client default can carry: clientDefault is a boolean, an integer, a plain enum integer, a string, or null of one of those, and not a flags member (OT-CAT-110)",
            ]
        );
        yield return (
            "OTS0036",
            "client-default-ineligible.datetime",
            "[DataContract] public sealed record A { [DataMember, ClientDefault] public required DateTimeOffset X { get; init; } }",
            [
                "OTS0036|client-default-ineligible: 'A.X' is not a slot a client default can carry: clientDefault is a boolean, an integer, a plain enum integer, a string, or null of one of those, and not a flags member (OT-CAT-110)",
            ]
        );
        yield return (
            "OTS0036",
            "client-default-ineligible.decimal",
            "using System.Numerics;\n[DataContract] public sealed record A { [DataMember, ClientDefault] public required Decimal128 X { get; init; } }",
            [
                "OTS0036|client-default-ineligible: 'A.X' is not a slot a client default can carry: clientDefault is a boolean, an integer, a plain enum integer, a string, or null of one of those, and not a flags member (OT-CAT-110)",
            ]
        );
        yield return (
            "OTS0036",
            "client-default-ineligible.union",
            """
            [DataContract] [KnownType(typeof(C))] public abstract record U { [DataMember, ClientDefault] public required int X { get; init; } = 1; }
            [DataContract] public sealed record C : U { [DataMember] public required int Y { get; init; } }
            """,
            [
                "OTS0036|client-default-ineligible: 'U.X' is a member of a union or of a union case, and a client default stops at the case constructor, so it is not eligible in v1 (OT-CAT-110)",
            ]
        );
        yield return (
            "OTS0036",
            "client-default-ineligible.union-case",
            """
            [DataContract] [KnownType(typeof(C))] public abstract record U;
            [DataContract] public sealed record C : U { [DataMember, ClientDefault] public required int Y { get; init; } = 1; }
            """,
            [
                "OTS0036|client-default-ineligible: 'C.Y' is a member of a union or of a union case, and a client default stops at the case constructor, so it is not eligible in v1 (OT-CAT-110)",
            ]
        );
        yield return (
            "OTS0036",
            "client-default-undeclared.enum",
            """
            [DataContract] public enum Color { [EnumMember] Red = 0, [EnumMember] Blue = 1 }
            [DataContract] public sealed record A { [DataMember, ClientDefault] public required Color Hue { get; init; } = (Color)99; }
            """,
            [
                "OTS0036|client-default-undeclared: 'A.Hue' clientDefault 99 is not a declared value of Color (OT-CAT-110)",
            ]
        );
        yield return (
            "OTS0032",
            "invalid-text of a string clientDefault that is too long",
            "[DataContract] public sealed record A { [DataMember, ClientDefault] public required string X { get; init; } = \""
                + new string('a', 257)
                + "\"; }",
            [
                "OTS0032|invalid-text: the clientDefault of 'A.X' is 257 UTF-16 code units long and the limit is 256 (OT-CAT-011)",
            ]
        );
        yield return (
            "OTS0032",
            "invalid-text of a string clientDefault with a line feed",
            """
            [DataContract] public sealed record A { [DataMember, ClientDefault] public required string X { get; init; } = "hi\n"; }
            """,
            [
                "OTS0032|invalid-text: the clientDefault of 'A.X' has U+000A at index 2, a line feed in a field of one line (OT-CAT-011)",
            ]
        );
        yield return (
            "OTS0032",
            "invalid-text of a string clientDefault with a tab",
            """
            [DataContract] public sealed record A { [DataMember, ClientDefault] public required string X { get; init; } = "\t"; }
            """,
            [
                "OTS0032|invalid-text: the clientDefault of 'A.X' has U+0009 at index 0, a control character (OT-CAT-011)",
            ]
        );
        yield return (
            "OTS0032",
            "invalid-text of a string clientDefault with a lone surrogate",
            """
            [DataContract] public sealed record A { [DataMember, ClientDefault] public required string X { get; init; } = "\uD800"; }
            """,
            [
                "OTS0032|invalid-text: the clientDefault of 'A.X' has a lone surrogate at index 0 (OT-CAT-011)",
            ]
        );
    }

    /// <summary>A template with <paramref name="count"/> members that each name another template: closing it leads to <c>count + 1</c> closed uses.</summary>
    private static string FanSource(int count)
    {
        var source = new StringBuilder();
        source.AppendLine("[DataContract] public sealed record Fan<T> {");
        for (var i = 0; i < count; i++)
        {
            source.AppendLine(
                CultureInfo.InvariantCulture,
                $"    [DataMember] public required P{i}<T> M{i} {{ get; init; }}"
            );
        }

        source.AppendLine("}");
        for (var i = 0; i < count; i++)
        {
            source.AppendLine(
                CultureInfo.InvariantCulture,
                $"[DataContract] public sealed record P{i}<T> {{ [DataMember] public required T V {{ get; init; }} }}"
            );
        }

        source.AppendLine(
            "[DataContract] public sealed record Holder { [DataMember] public required Fan<int> F { get; init; } }"
        );
        return source.ToString();
    }
}
