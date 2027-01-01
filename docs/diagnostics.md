# OTS diagnostics

Every diagnostic of the generator is an error and has the id `OTS####`. The message starts with a code name
(`duplicate-order:`), which is the name `vectors/generator-diagnostics.json` uses for the faults it pins. A
walk that reports an error emits no code, so one mistake gives one diagnostic and no cascade of compile errors.

The ids 0005, 0007, 0009 and 0021 are retired and never reused: `Order` is legal since design lock D17 (0005), `required`
is not enforced because a positional record cannot be `required` (0007), every enum constant is declared (0009), and `invalid-position` (0021) is a fault of a catalog that states positions, which a C# contract cannot do, because the generator computes every position; the catalog reader of a later slice judges it with `MemberOrdering.PositionsAgree`, and the two `invalid-position` cases of the vector file stay catalog-only.

Rules 0022 to 0025 follow the owner's ruling of 2026-12-01: DTOs are immutable records (`init` only, read-only
collections), and the generated read builds them through the constructor and the `init` accessors, never through
reflection.

## OTS0001

`contract-missing`. A type that crosses the wire has no `[DataContract]`: a member type, a list element, a union case, a base type of a contract, or an enum.

Fix: Mark it `[DataContract]` (an enum too), or replace it with a type that has a slot. Types of other libraries cannot cross the wire.

```csharp
public sealed record Inner { public int X { get; init; } }  // no [DataContract]
```

## OTS0002

`contract-argument`. `[DataContract]` sets `Name`, `Namespace` or `IsReference`. The type id is the C# type name; nothing else changes a form (design lock D1).

Fix: Write `[DataContract]` with no argument.

```csharp
[DataContract(Name = "x")]
```

## OTS0003

`member-unmarked`. A public instance property has neither `[DataMember]` nor `[IgnoreDataMember]`, so it would be on or off the wire by accident. On a positional record the attribute must reach the property.

Fix: Mark it `[DataMember]` or `[IgnoreDataMember]`. In a positional record write `[property: DataMember]`.

```csharp
public int Y { get; init; }  // unmarked
```

## OTS0004

`member-name`. `[DataMember(Name = ...)]`. The wire name is fixed: the C# name with its first character lowered (`Id` is `id`, `AIInstructions` is `aIInstructions`).

Fix: Remove `Name`; rename the C# member if the wire name must differ.

```csharp
[DataMember(Name = "ex")]
```

## OTS0006

`member-argument`. `[DataMember(IsRequired = ...)]` or `EmitDefaultValue`. Every member is always written and always read; presence is not a second form of null (OT-WIRE-551, 552).

Fix: Remove the argument. Only `Order` is legal.

```csharp
[DataMember(IsRequired = true)]
```

## OTS0008

`known-type`. A union is declared wrongly: an abstract contract that is used as a type and declares no `[KnownType]` case, a `[KnownType]` on a type that is not abstract, or a case that is abstract or does not derive from the base.

Fix: Declare every case with `[KnownType(typeof(Case))]` on the abstract record; each case is a sealed record that derives from it.

```csharp
[DataContract] public abstract record Base;  // no cases
```

## OTS0010

`enum-member-value`. `[EnumMember(Value = ...)]`. An enum is written as its declared integer (OT-WIRE-500).

Fix: Remove `Value`; a bare `[EnumMember]` is accepted and ignored, every constant is declared.

```csharp
[EnumMember(Value = "x")]
```

## OTS0011

`collection-contract`. `[CollectionDataContract]`. Collections are the `list` and `map` kinds, never named types.

Fix: Use `IReadOnlyList<T>` or `IReadOnlyDictionary<string, V>` as the member type.

```csharp
[CollectionDataContract]
```

## OTS0012

`foreign-attribute`. An attribute of another serializer (`System.Text.Json`, `MessagePack`, `Newtonsoft.Json`, `System.Xml.Serialization`, `[Serializable]`) on a contract type or member, or a contract type that implements `ISerializable` or `IXmlSerializable`. Nothing but the contract attributes may change a wire form.

Fix: Remove the attribute.

```csharp
[JsonPropertyName("x")]
```

## OTS0013

`no-slot`. A type that has no wire kind. The message names the replacement: `DateTime` (use `DateTimeOffset`, or `DateOnly`), `char` (use `string`), `BigInteger`, `object` and `dynamic` (use `JsonNode` or a union), tuples, `Memory<T>`, `Stream`, sets (`IReadOnlySet<T>` has no wire kind, point P30), a struct, an interface.

Fix: Use the replacement the message names.

```csharp
public DateTime At { get; init; }
```

## OTS0014

`duplicate-type-name`. Two contract types of one walk have the same namespace and name; a type id is its namespace and name.

Fix: Rename one of them.

```csharp
namespace One; class Outer { public record Dup; } record Dup;
```

## OTS0015

`not-sealed`. A contract record that is neither `sealed` nor an abstract union base or hierarchy base, so a subclass could hide behind a declared type.

Fix: Add `sealed`, or make it `abstract` if it is a base.

```csharp
public record A
```

## OTS0016

`duplicate-order`. Two members of one inheritance level declare the same `Order`. A tie is never broken (OT-WIRE-523; vector `duplicate-order`).

Fix: Give each member of a level its own `Order`, or none.

```csharp
[DataMember(Order = 1)] X; [DataMember(Order = 1)] Y
```

## OTS0017

`negative-order`. A member declares an `Order` below 0 (OT-WIRE-523; vector `negative-order`).

Fix: Use 0 or more.

```csharp
[DataMember(Order = -1)]
```

## OTS0018

`duplicate-member-name`. A wire name occurs twice in the chain of a type: two members of a level, a derived member that hides a base member, names that differ only in the case of the first letter (OT-WIRE-523; vector `duplicate-member-name`).

Fix: Rename one of the members.

```csharp
int X; int x;
```

## OTS0019

`invalid-member-name`. A wire name does not match `^[a-z][A-Za-z0-9]*$`: a C# name with an underscore or a non-ASCII letter (OT-WIRE-527; vector `invalid-member-name`).

Fix: Rename the member.

```csharp
public int A_b { get; init; }
```

## OTS0020

`invalid-case-id`. A union case id (the case type name with its first character lowered) does not match `^[a-z][A-Za-z0-9]*$` (OT-WIRE-527; vector `invalid-case-id`).

Fix: Rename the case type.

```csharp
record Élan : U
```

## OTS0022

`not-immutable-member`. A data member is not an init-only property: it has a `set` accessor, no `get` accessor, or it is a field; or a contract type has a public mutable field. A DTO is immutable (the owner, 2026-12-01).

Fix: Use `{ get; init; }`, or bind the member through the primary constructor of a record. Make a field private or `readonly` and keep it out of the contract.

```csharp
public int X { get; set; }
```

## OTS0023

`mutable-collection`. A data member, a list element or a map value is typed as an array (other than `byte[]`, which is `bytes`), `List<T>`, `Dictionary<K, V>`, `ICollection<T>`, `IList<T>` or `IDictionary<K, V>`. A DTO is immutable (the owner, 2026-12-01).

Fix: Use `IReadOnlyList<T>`, `IReadOnlyCollection<T>` or `IReadOnlyDictionary<string, V>`. A generated read returns a `ReadOnlyCollection<T>` or a `ReadOnlyDictionary<string, V>`.

```csharp
public List<int> L { get; init; }
```

## OTS0024

`not-a-record`. A contract type is a class that is not a record. A record gives value equality and `init` construction, and records inherit from records, so no class is needed for a hierarchy or a union (the owner, 2026-12-01).

Fix: Declare it `record`.

```csharp
[DataContract] public sealed class A
```

## OTS0025

`not-constructible`. The generated read cannot build the type: no accessible parameterless constructor with `init` accessors for every member, and no accessible constructor whose parameters name data members (and `init` accessors for the rest), or a member is not accessible to the generated code; also a contract type the generated code cannot name: private or protected nested, file-local, or internal to another assembly.

Fix: Give every member an `init` accessor, or a positional record whose parameters name the members.

```csharp
public int X { get; }
```

## OTS0026

`invalid-map-key`. A map has a key of any kind other than `string` or `uuid` (OT-WIRE-514; vectors `invalid-map-key.*`): an
integer, `bytes`, `json`, a nullable `Guid` or `string?`, a list, a contract type, a `DateOnly`, a `Uri`, a type argument of a closed generic that closes
to one of those. It is checked wherever a map occurs: in a member, a list element, a map value, a closed generic.

Fix: key the map by `string`, or by `System.Guid` (a `uuid`: the canonical text on JSON, ext `0x11` on MessagePack, ascending by the
16 bytes, OT-WIRE-513). A map with another key is a list of entries of a contract type.

```csharp
public IReadOnlyDictionary<int, string> ById { get; init; }
```

## OTS0027

`internal-error`. The generator itself failed (an unexpected exception, a root that failed without a diagnostic, two classes that still
share a name after the hash suffix). Nothing is emitted. This is a defect of the generator, not of the contract: report it with the
message. It is the only diagnostic that is not about a contract.

Ids that are this repository's: the first design table of the serialization notes gave `OTS0016` to "a hand-written codec outside generated
code"; here it is `duplicate-order`, and the ids above are the ones that ship.

```csharp
// nothing to change in the contract
```

## OTS0028

`generic-too-deep`. A closed generic nests its type arguments more than 16 deep, or one generic definition has more than 256 closures
in one walk. This is what an expanding generic does: `Box<T>` with a member `Box<Box<T>>` has a new, larger closure at every step, so
the walk would never end. Legitimate nesting (`Page<Page<IReadOnlyList<Page<int>>>>`) is far below the bound.

Fix: do not use a larger version of the generic inside it; give the recursion a type of its own.

```csharp
[DataContract] public sealed record Box<T>([property: DataMember] T Value, [property: DataMember] Box<Box<T>>? Next);
```

## Catalog diagnostics (OTS0029 to OTS0040)

`OTS0029` is raised only when a catalog is wanted (the MSBuild property `OpenTransportCatalog` is `true`, or `OpenTransportCatalogOutput` is
set; see `docs/design/catalog-writer.md`). `OTS0030` to `OTS0040` run whenever a catalog is wanted or the project declares any
`[OpenTransportService]`, so server dispatch and REST generation enforce the same catalog and security rules even when no catalog file is
emitted. The catalog format (`spec/catalog.md`) refuses things S2 accepts, and the generator never emits a catalog or server dispatch that
the format refuses: the fault is an error, at the symbol, and nothing is generated. The message starts with the code of `spec/catalog.md`
section 12 (`reserved-word:`), so one id covers a family and each message names its code. A serialization-only contract with no
`[OpenTransportService]` that publishes no catalog is not affected.

## OTS0029

`catalog-info`. The catalog is wanted and `OpenTransportCatalogTitle` or `OpenTransportCatalogVersion` is missing or malformed. The
title is one line of 1 to 256 UTF-16 code units (OT-CAT-011); the version is `<major>.<minor>` with decimal integers and no leading
zero (OT-CAT-003).

A title or version that holds `;`, `#`, a line break (CR, LF, U+0085, U+2028, U+2029) or a space at either end, or an
`OpenTransportCatalogTargetFramework` that is not one of `TargetFrameworks`, is the same error, raised by the package's targets
before the compile (the generator would otherwise read a title cut at the first of those characters).

Fix: Set both properties in the project file.

```xml
<OpenTransportCatalogTitle>Notes API</OpenTransportCatalogTitle>
<OpenTransportCatalogVersion>1.0</OpenTransportCatalogVersion>
```

## OTS0030

`catalog-name`. A name the format refuses (OT-CAT-010, 091 to 097). The message starts with one of `invalid-type-name` (a type name
outside `^[A-Z][A-Za-z0-9]*$`), `invalid-name` (a namespace segment outside that pattern, the global namespace included; a type
parameter that is not `^[A-Z][A-Za-z0-9]*$`; an enum constant with an underscore), `reserved-type-name` (a type named `Guid`,
`Duration`, `List`, ...: the list is OT-CAT-091), `name-case-collision` (two type names of one namespace, two namespaces or
prefixes of namespaces, or two enum constants, that differ only in ASCII case), `generated-name-collision` (a type named, ignoring
case, like a namespace or a prefix of one), `reserved-word` (a type `Function`; the other reserved words of Dart are accepted, the
Dart generator escapes them, OT-CAT-098), `reserved-member-name` (a member that C# or Dart defines on every object, such as
`HashCode`, `ToString`, `RuntimeType`), `member-named-as-its-type` (a member `foo` in `Foo`), `member-named-as-type-parameter` (a
member `t` in `Box<T>`), `parameter-shadows-type` (a type parameter named like a contract type), `reserved-type-parameter-name` (a
type parameter named `String`, `List`, ...) and `duplicate-type-name` (two types with one namespace and name, whatever their
arity). Two names that the format accepts but the C# contract-type generator refuses are refused here too, as
`reserved-type-name`, so the loop through that tool never breaks: `ClosedUseRoots` and the Windows device names (`CON`, `AUX`,
`NUL`, `COMn`, `LPTn`, compared after upper-casing: `Aux` counts).

Fix: Rename the type, the member, the constant or the type parameter; the message names it.

```csharp
[DataContract] public sealed record A { [DataMember] public required int Class { get; init; } }  // reserved-word
```

## OTS0031

`catalog-enum`. An enum the format refuses: `duplicate-enum-value` (two constants with one value: an alias is a second name for one
value), `flags-negative-value` (a `[Flags]` enum with a negative value: a flags value is a set of bits) or `schema` (an enum with no
constant: an enum entry needs at least one).

Fix: Give each constant its own value, keep a flags enum non-negative, declare at least one constant.

```csharp
[DataContract] public enum E { [EnumMember] A = 1, [EnumMember] B = 1 }
```

## OTS0032

`invalid-text`. A `[System.ComponentModel.Description]` that the format refuses (OT-CAT-011): more than 4,096 UTF-16 code units, no
text at all, a control character other than a line feed and a tab (a carriage return, NEL, an escape), U+2028 or U+2029, a format
character (zero width, bidirectional marks, a byte-order mark), a private-use or non-character code point, or a lone surrogate. A
description is **refused, never stripped**: the writer does not change what its author wrote. `obsolete` is not written (S2b-Q2).

Fix: Write the description as plain text; use a line feed for a line break.

```csharp
[DataContract, Description("a\u200Bb")] public sealed record A { }
```

## OTS0033

`catalog-generic`. A generic or a type expression the format refuses: `generic-argument-is-collection` (a `list`, `map` or `byte[]`
as a type argument, or a nullable of one; wrap it in a contract type), `nullable-type-parameter` (`T?` of an unconstrained type
parameter has no faithful C# form, so a closed use says `Box<int?>` itself), `type-nesting-too-deep` (more than 64 levels of
`list`, `map` and closed generics, OT-CAT-053), `non-regular-generic` (a template that names itself, or a template on a path back to
it, with arguments other than its own parameters in order: `Node<T>` naming `Node<int>` or `Node<List<T>>`), `generic-instantiation-limit`
(closing one use leads to more than 512 closed uses or an expression of more than 1,024 parts), `invalid-map-key` (a map key that is
not `string` or `System.Guid`; a **type parameter is refused as a key even if every closed use gives a Guid or a string**, because
a template is written once and OT-CAT-051 refuses a parameter as a key), `invalid-type-expression` (a type with no expression, such
as an array of a type parameter) and `schema` (a type expression longer than 4,096 characters, more than 1,024 `closedUses`, or a
type nested in a generic type: `Outer<T>.Inner` has the type parameters of `Outer` in its members, and the closed use
`Outer<int>.Inner` would be written as `Inner` without them; move it out of the generic type).

Fix: Wrap the collection, close the template with `nullable` arguments, flatten the nesting, or name the recursion with the
template's own parameters.

```csharp
[DataContract] public sealed record A { [DataMember] public required Page<IReadOnlyList<int>> P { get; init; } }
```

## OTS0034

`catalog-union`. A union the format cannot express (OT-CAT-040): `schema` (a generic union, or a union base that derives from another
contract: a `union` entry has no `parameters` and no `parent`; declare the shared members in the union itself), `case-not-object`
(a `[KnownType]` that names a closed generic: a case is a concrete, non-generic object type), `union-subtype-not-case` (a concrete
contract that derives from a union and is not one of its `[KnownType]` cases) and `case-of-two-unions` (a type with two unions in
its chain).

Fix: List every concrete subtype as a `[KnownType]` of its union, and keep a union at the root of its hierarchy.

```csharp
[DataContract] [KnownType(typeof(A))] public abstract record U;
[DataContract] public sealed record B : U { }  // union-subtype-not-case
```

## OTS0035

`uninhabitable-type`. A type has no finite value (OT-CAT-023): its required members, outside lists, maps and nullable slots, lead back
to the type itself, so no value of it can ever be built. A union has a value when one of its cases has.

Fix: Make one member on the cycle nullable or a list.

```csharp
[DataContract] public sealed record A { [DataMember] public required A Self { get; init; } }
```

## OTS0036

`client-default`. A `[ClientDefault]` marker the catalog format refuses (OT-CAT-110). The message starts with one of
`client-default-missing` (no initializer), `client-default-not-constant` (the initializer is not a compile-time constant,
or more than one constant source disagrees and the message names every source),
`client-default-ineligible` (flags, a collection, an object, a decimal, a date, a uuid, a union member, a union-case member,
or another slot that is not a boolean, an integer, a plain enum or a string), `client-default-undeclared` (an enum integer
that is not a declared member), `client-default-kind` or `client-default-range`. A string default that breaks OT-CAT-011
(more than 256 UTF-16 code units, a control character including TAB and LF, a lone surrogate) is `OTS0032` `invalid-text`.
Reachability (OT-CAT-111: `client-default-on-read`, `client-default-not-request`) is CatalogCheck's job: this writer does
not emit services.

The attribute takes no argument. The constant is the property initializer, a field initializer of the same name, or a
non-implicit constructor parameter of that name (the primary / positional parameter included). Two sources with the same
constant are one default; two sources with different constants are `client-default-not-constant`.
The wire is unchanged: the member stays required and is always written.

Fix: Give the marked member a constant default of an eligible slot on a request-only type, or drop the marker.

```csharp
[DataContract] public sealed record Draft
{
    [DataMember, ClientDefault]
    public required int Level { get; init; } = 7;
}
```

## OTS0037

`catalog-service`. A service, hub, mount, path pattern or generated client name the catalog format refuses (OT-CAT-061, OT-CAT-070, OT-CAT-071, OT-CAT-091, OT-CAT-095): `duplicate-service-id`, `duplicate-hub-id`, `duplicate-operation-name`, `duplicate-path`, `path-case-collision`, `duplicate-mount`, `mount-required`, `invalid-pattern`, `reserved-pattern`, `generated-name-collision`, `reserved-parameter-name`, or `schema` (a pattern over 8,192 code points, or a hub with no operations).

Fix: Use unique valid ids, patterns and mounts, avoid `<hub>/client` and `-ws` collisions, and avoid reserved parameter and client names.

## OTS0038

`catalog-operation`. An operation shape, HTTP method, transport set, path parameter, problem status or frame type the catalog format refuses (OT-CAT-060 to OT-CAT-064): `invalid-method`, `request-not-allowed`, `request-required`, `invalid-transports`, `push-outside-hub`, `duplicate-path-parameter`, `path-parameter-mismatch`, `invalid-parameter-type`, `nullable-operation-type`, `abstract-type-used`, or `schema` (unsupported or duplicate problem status, including implied 405 and 500).

Fix: Match the method and request to the shape and transports, declare only valid OT-CAT-063 problem statuses, use concrete non-nullable request/response types, and match path parameters in order.

## OTS0039

`catalog-security`. A `security.roles` declaration the catalog format refuses (OT-CAT-120 to OT-CAT-122): `roles-missing` (an operation or push hub states no roles on itself, its hub, or its service in format `1.1`), `anonymous-on-push` (`roles: null` on a push operation or a hub that declares a push, including when inherited from its service), `anonymous-on-record` (`roles: null` on a record hub or its operation, including when inherited from its service), or `schema` (duplicate or invalid role names).

Fix: State roles on the service, hub, or operation (using `Roles = null` only on non-push, non-record-hub scopes), and list unique valid role names.

## OTS0040

`catalog-record-hub`. A record-hub declaration the catalog format refuses (OT-CAT-080): `invalid-record-type` (record or patch type is not a concrete non-generic object, record root ancestor lacks `id: uuid`, or patch equals record), `record-operation-missing` (no duplex `Open` operation), or `invalid-record-operation` (`Open` does not take `id: uuid` or its request/response does not match the patch/record type or a union containing it).

Fix: Declare distinct concrete record and patch types with a root `Guid Id` on the record, and provide a duplex `Open(Guid id, ...)` operation.

## OTSV diagnostics (`OpenTransport.Server.Generator`)

### OTSV0001

`double-generator-reference`. Both `OpenTransport.Serialization.Generator` and `OpenTransport.Server.Generator` are referenced in the same project. `OpenTransport.Server.Generator` already emits all serialization codecs and the catalog in one pass.

Fix: Remove the `OpenTransport.Serialization.Generator` reference from the project.

### OTSV0002

`invalid-server-attribute`. An OpenTransport server authoring attribute is misplaced or carries a non-constant or invalid argument: `[OpenTransportEndpoint]` referencing a type without `[OpenTransportService]`, combined with `[OpenTransportService]`/`[OpenTransportHub]`/`[OpenTransportRecordHub]`, or placed on a static/abstract/generic class; `[OpenTransportRecordHub]` on a class without `[OpenTransportHub]`, `[OpenTransportRecordHub]` on a hub that does not implement `IRecordHubHandler<TRequest, TResponse>`, `[OpenTransportOperation]` on a service class (use `[OpenTransportEndpoint]` with a public `HandleAsync` method instead), `[OpenTransportOperation]` or `[OpenTransportPush]` on an `[OpenTransportEndpoint]` class or on a class that is neither a hub nor a public non-sealed base class, both `[OpenTransportOperation]` and `[OpenTransportPush]` on one method, conflicting `[OpenTransportOperation]` or `[OpenTransportPush]` attributes on an override chain, `[OpenTransportHub]` referencing a type without `[OpenTransportService]`, a non-class type (interface, struct, or record struct), a non-public type or method, missing constructor arguments, or a non-constant attribute argument. From an imported assembly the host reads only the classes that carry `[OpenTransportEndpoint]` or `[OpenTransportHub]` for the importing service, and the operation and push methods of those hubs (including methods inherited from base classes). What it reads is held to the same rules: for example, a non-public endpoint or hub, and a non-public method of an imported hub or base class that carries `[OpenTransportOperation]` or `[OpenTransportPush]`, is this error, with the symbol and its assembly in the message. An `[OpenTransportOperation]` or `[OpenTransportPush]` on an imported endpoint class or on a class that is not a hub, and an `[OpenTransportRecordHub]` on a class with neither `[OpenTransportHub]` nor `[OpenTransportEndpoint]`, is not read by the host: it adds nothing to the composition and is not reported there. The build of the assembly that declares it reports it when that build runs `OpenTransport.Server.Generator`.

Fix: Place attributes on public classes and public methods with compile-time constant arguments. Declare single service operations as public `[OpenTransportEndpoint]` classes with a single public `HandleAsync` method; keep `[OpenTransportOperation]` and `[OpenTransportPush]` on `[OpenTransportHub]` classes or public non-sealed base classes they inherit from, with at most one attribute per override chain. Record classes are classes and are accepted.

### OTSV0003

`invalid-operation-signature`. An operation or push method signature cannot be analyzed statically: missing or duplicate public `HandleAsync` method on an `[OpenTransportEndpoint]` class, static, abstract or generic method, unsupported return type (operations and `HandleAsync` require `Task<T>`, `ValueTask<T>` or `IAsyncEnumerable<T>`; pushes require `ValueTask<ClientPushResult>`), unexpected parameter count, invalid enum constant, or missing push payload parameter.

Fix: Declare a single public instance non-generic `HandleAsync` method on each `[OpenTransportEndpoint]` class, and instance non-generic methods on hubs matching the supported operation or push signature shape.

### OTSV0004

`invalid-import`. An `[assembly: OpenTransportImport(typeof(Service), typeof(Marker))]` is not valid: an argument is null, unresolved or an open generic type, the service type has no `[OpenTransportService]`, or the marker type is declared in the compilation that carries the attribute (a self-import).

Fix: Name a service type, and a type of the referenced assembly to import.

### OTSV0005

`dead-import`. The imported assembly declares no `[OpenTransportEndpoint]` or `[OpenTransportHub]` of the imported service. An import of the service's own assembly is how a host composes its local endpoints on a service of a contracts assembly, so it is dead only when the whole composition of the service is empty.

Fix: Remove the import, or import the assembly that declares the endpoints or hubs.

### OTSV0006

`duplicate-import`. One service imports one assembly twice, also when the two attributes name different marker types of that assembly.

Fix: Keep one of the two attributes.

### OTSV0007

`ambiguous-type-name`. Generated code names every type as `global::Namespace.Type`, and that name does not mean the intended type: two referenced assemblies declare it, a source type of the compilation shadows it, or its assembly is referenced only through an `extern alias`. It is also reported when a class the generator would write (`{Service}Catalog`, `{Service}Dispatcher`, `{Service}Bindings`, `{Service}Rest`, `{Hub}RecordHub`) already exists in a referenced assembly. Nothing is generated.

Fix: Give the types distinct full names, or reference the assembly in the `global` alias. A duplicate generated class means two assemblies compose one service: only the host composes it (see below).

### OTSV0008

`unbound-push-hub`. A hub that declares pushes cannot be bound to a session: an imported hub does not implement `IOpenTransportPushHub`, or a hub of a service that is not composed here is neither partial (with partial, non-generic containing types) nor an implementer of that interface, or a hub derives from another push hub, a base class declaring a `partial` `[OpenTransportPush]` method, or an `IOpenTransportPushHub` base class while declaring its own `partial` `[OpenTransportPush]` method.

Fix: Declare the hub `partial` and build its assembly with `OpenTransport.Server.Generator`, which implements the interface. Inherited pushes on a shared base class must be non-partial methods on a non-hub base class.

### OTSV0009

`unimported-assembly` (warning). A referenced assembly declares `[OpenTransportEndpoint]` or `[OpenTransportHub]` classes of a service, and nothing composes them: neither an import here nor a referenced assembly that already composes the service from them (by its own import, or because the classes are its own). It is reported once for each such assembly and service, and only by a host: a compilation that has an import, declares a service, or is an executable. A library that only declares endpoints and hubs is not told, and neither is anyone about an assembly without any.

Fix: Add the import the message names. It names one only when this project can name the service and a public endpoint or hub of it. When a referenced library already composes the service, add the import in that library instead of the host — adding it in the host composes the service a second time and fails with `OTSV0007`. When the unimported assembly references that composing library, neither library nor host can take the import directly: if the composing library declares the service, move its endpoints and hubs to an assembly that does not declare the service so that only the host composes; otherwise remove the composing library's imports of the service, move any endpoints and hubs of its own out if it has them, and import from the host. The warning sees a reference only when a type of the library is used, so when the unimported project references the composing library without using it, follow the advice for a referenced composer. When the assembly is left out on purpose, add `OTSV0009` to `NoWarn` of the project; the warning has no source location, so `#pragma warning` does not reach it.

### OTSV0010

`uninherited-hub-member` (warning). A public non-sealed class without `[OpenTransportHub]` declares an `[OpenTransportOperation]` or `[OpenTransportPush]` method, and no `[OpenTransportHub]` in the compilation derives from it.

Fix: Add `[OpenTransportHub]` if the class was meant to be a hub, or suppress `OTSV0010` if the assembly intentionally defines a shared base class consumed by hubs in other assemblies.

## Cross-assembly composition

- A service declared in the compilation is composed from the local endpoints and hubs, plus the assemblies its imports name.
- A service of a referenced assembly is composed only when an import names it: from the local endpoints and hubs, plus the imported assemblies only. A host that has only local endpoints on a service of a contracts assembly imports that assembly: `[assembly: OpenTransportImport(typeof(DemoService), typeof(DemoService))]`.
- A local endpoint or hub of a referenced service that no import names makes the assembly a contributor: its declarations are checked and its hubs get their push bodies, but no catalog entry, dispatcher, bindings or REST mapping is generated.
- An assembly that no import names is never composed from, even when it is referenced. A host is warned about its endpoints and hubs (`OTSV0009`).
- Imported endpoints, hubs and methods must be public. A method is read from the reference the host compiles against: an MSBuild reference assembly (`ProduceReferenceAssembly`) drops private members, and internal members without `InternalsVisibleTo`, so such a method is not visible to the host and is not reported there. The contributor's own build reports it.
- A contributor writes the composed path of each push into its own code. Rebuild it when the pattern of the service changes.

## OTG diagnostics (`opentransport-gen`)

The C# contract-type generator (`src/OpenTransport.ClientGenerator`) reports **catalog faults** with the codes of
`spec/catalog.md` section 12 (`invalid-position`, `unknown-type`, `invalid-text`, `type-nesting-too-deep`,
`generic-argument-is-collection`, `nullable-type-parameter`, `redundant-closed-use` and the rest; the format owns them since
spec `4a4a000`) and the JSON pointer of the faulty element, as `<catalog>#<pointer>: error <code>: <message>`. Faults that are not catalog faults carry the ids below, in the same line format. The ids are never reused: OTG0004 and OTG0006
are retired (the format refuses invalid text, and an `ArgumentException` is an internal error). Exit codes: 0 ok, 1 the catalog
or its output is refused, 2 usage or config fault, 3 a file could not be read or written.

### OTG0002

`config`. The config file is not valid: not JSON, a key twice, an unknown key (`prefix`, `serializer`, any option that would
change a wire form), a key reserved for the client generator (`client`), a missing key, a value of the wrong kind, or a
namespace that is not a C# namespace. The pointer is into the config file.

Fix: Write the keys of `src/OpenTransport.ClientGenerator/README.md`: `catalog`, `output`, `namespace`, and optionally `layout`
and `visibility`.

### OTG0003

`io`. A file could not be read or written: the catalog does not exist, the output folder is not writable.

Fix: Fix the path or the permissions; the message carries the operating system's text.

### OTG0005

`internal-error`. An exception that nothing in the generator expects (a defect). The process ends with one finding that names
the exception type and its message, a non-zero exit, and no stack trace on the terminal; `--verbose` writes the stack to
`opentransport-gen.log` in the working folder.

Fix: Report it with the catalog and the command line; the log has the stack.

### OTG0007

`output-too-large`. The budget for one run is 64 Mi characters. The emitter counts the generated text it writes (including
`ClosedUseRoots.g.cs`) and, in format 1.1, both the relative path length and a fixed 256-character charge for every distinct
output folder it would create, stopping the moment the limit is spent so memory and directory count stay bounded (a catalog of
300 types of lists nested 64 deep peaks at about 190 MiB; at 256 per folder, a run creates at most 262,144 directories even
with single-letter segments, keeping worst-case inode usage around 1 GiB at 4 KiB per directory while leaving realistic
catalogs unaffected). With a type nesting of at most 64 (OT-CAT-053) only a hostile catalog gets there. Format 1.0 catalogs
create no namespace folders, so folder charging does not affect them; a format 1.0 catalog with `closedUses` or validated
service-named closed generics now charges `ClosedUseRoots.g.cs` against the budget. A format 1.1 catalog with extreme
namespace depth or breadth is refused too.

Fix: Split the catalog or shorten the namespaces.

### OTG0008

`output-stale`. `check` found that the output folder is not what `generate` would write: a file that differs or is missing, or a
generated file that a catalog without it would remove. It lists the first ten.

Fix: Run `generate` and commit the result.

### OTG0009

`unsafe-output`. The output folder or a file in it is a symbolic link or not a regular file (a named pipe, a socket or a device
reports length 0 and is never opened), the folder holds the output of another namespace (its `.opentransport-generated.json`), the
manifest cannot be read, or the manifest lists something that is not a plain `<Name>.g.cs` file name of the folder (a separator,
`..`, a drive or an absolute path): a manifest is a file that people and merges edit, so no entry is trusted to be a path. Nothing
is written or removed.

Fix: Use a real folder of its own for the namespace; delete a manifest that cannot be read.

### OTG0010

`no-catalog`. `opentransport-gen extract-catalog` found no `OpenTransport.Serialization.Generated.OpenTransportCatalog.Json` in the
assembly: the project did not turn the catalog on, or the assembly is not the output of a project that references
`OpenTransport.Serialization.Generator`. Nothing is written. Exit code 1.

Fix: Set `OpenTransportCatalog` to `true` (or `OpenTransportCatalogOutput`) and the title and version, and build.

### OTG0011

`not-an-assembly`. `opentransport-gen extract-catalog` was given a file that is not a readable .NET assembly: an empty file, a text
file, a truncated one, or one whose metadata headers are damaged (a stream that claims more bytes than an int holds, which the metadata reader reports as an overflow). It is a finding about the input, not a defect of the tool. Nothing is written. Exit code 1.

Fix: Give it the `.dll` that the compiler wrote (`@(IntermediateAssembly)`), not a copy that was cut short.

### OTG0012

`unsupported-construct`. A session operation uses a request, response or path type this generator cannot emit faithfully
(a list, map, nullable, closed generic, `duration` or `json` body, or a path kind the session cannot slot). The run writes
nothing and exits 1. CatalogCheck still accepts the catalog: this code is generator-only.

Fix: Use a named object, union or enum, or a primitive the session slots (OT-CAT-062 kinds including integers, boolean,
string, uuid, date, time, datetime, and enums as their underlying integer).

### OTG0013

`generated-identifier-collision`. A generated constant, push method, or a path parameter named like a generated local
(`call`, `request`, `cancellationToken`, `operation`, `stream`, `item`, `bytes`, `message`, `end`, `outgoing`,
`outgoingItem`, and the other dispatcher locals) would not compile or would shadow another generated name. The run writes
nothing and exits 1. CatalogCheck still accepts the catalog: this code is generator-only. A clash of a generated type
name with a catalog type is `generated-name-collision` (OT-CAT-091).

Fix: Rename the operation, hub, or parameter.

### OTG0014

`unsupported-format` or `invalid-catalog`. `opentransport-gen emit-openapi` refused the catalog: it is not format 1.0 or 1.1, or it is not JSON the OpenAPI emitter can read. Nothing is written. Exit code 1. The check `generate` runs comes first: a catalog it refuses is reported with its own finding codes, not with OTG0014.

Fix: Emit from a catalog the serialization generator wrote (format 1.0 or 1.1).

`OpenApiEmitter.Emit` called directly on a catalog the CLI has not checked (the CLI refuses a duplicate route earlier, through `CatalogReader`) refuses two operations whose composed paths are one route template, with `invalid-catalog`, `duplicate-path` (OT-CAT-070). It writes nothing.

`emit-openapi` also refuses a catalog that exceeds the emitter's own limits. Each refusal is `invalid-catalog` with the message
prefix shown, writes nothing and exits 1 (OTG0014):

- `generic-instantiation-limit`: a closed use has more than 1,024 parts, one use site closes more than 512 types, or the
  document closes more than 16,384 types (the generic bounds of OT-CAT-022).
- `type-nesting-too-deep`: a closed type nests more than 64 levels (OT-CAT-053).
- `document-size-limit`: the document has more than 1,048,576 properties, or the text it holds is more than 64 MiB (67,108,864
  bytes), or the document as written is more than 64 MiB. The text counts the names, descriptions, schema ids and references,
  generic arguments, paths, operation ids, roles, tags, parameters and problem responses as the emitter builds them, and the
  compact JSON each schema node writes, without indentation (a leaf such as `int32` is 138 bytes). A composed path counts
  once for its key. These are the emitter's own limits; OT-CAT-022 does not count inherited members. Each type that copies
  an inherited member counts it again.

Fix for `document-size-limit`: Shorten the descriptions, or move members out of a base type that many subtypes copy, or
close fewer generic types with large arguments.

OTG0009 also covers:

- a catalog or OpenAPI output path that resolves outside the project directory (`escapes the project directory`) when `OpenTransportCatalogOutput` or `OpenTransportOpenApiOutput` is set, or when `emit-openapi --project` is given (matching `DocumentPath.Inside`);
- a file in the output folder that differs from the generated bytes and does not carry this generator's marker line (move the hand-written file out of the output folder, or pick an empty output folder);
- a namespace folder that holds another run's `.opentransport-generated.json` manifest (give each generated namespace its own folder);
- a path segment that is a Windows reserved device name (`CON`, `PRN`, `AUX`, `NUL`, `COM1`–`COM9`, `LPT1`–`LPT9`) or longer than 255 UTF-8 bytes (rename the namespace segment or type in the catalog);
- two output file names that are equal ignoring ASCII case (rename one namespace or type so they stay distinct on case-insensitive file systems).

### OTG0013 (format 1.1 name collisions)

`OTG0013` refuses a qualified catalog type or namespace prefix that collides with a library type (or a type colliding with a library namespace prefix) referenced by emitted code (such as `System.HashCode`, `System.StringComparer`, `System.Threading`, or `OpenTransport.Session.SessionClient`), a qualified catalog type that collides with the configured output namespace or one of its prefixes (catalog namespaces themselves may equal or nest below it), or a catalog type or namespace prefix that collides with a generated class actually emitted for this run (`<Namespace>.<Service>Catalog`, `<Namespace>.<Service>Dispatcher`, `<Namespace>.<Service>Bindings`, `<Namespace>.<Service>Service`, `<Namespace>.<Service>Client`, `<Namespace>.<Hub>Hub`, `<Namespace>.<Hub>HubClient`, `<Namespace>.<Hub>RecordHub`, `<Namespace>.<Hub>RecordHandle`, `ClosedUseRoots`, or `ExistingTypeChecks`). Fix: rename the colliding type/namespace or choose a different `--namespace`.

### services-not-validated (catalog code, no OTG id)

This code is no longer emitted on the default path: the client generator validates services, hubs and operations
(OT-CAT-060 to 080, 091 to 094) and writes stubs and clients from them. `"services": "ignored"` (or `--services ignored`)
still generates only the types of a catalog that has services; every file then carries `// services: not validated` on
the second line, and the tool says so on stdout. The semantic findings of services stay those of `tools/CatalogCheck`.
