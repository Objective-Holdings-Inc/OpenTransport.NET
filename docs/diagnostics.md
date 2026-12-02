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

`no-slot`. A type that has no wire kind. The message names the replacement: `DateTime` (use `DateTimeOffset`, or `DateOnly`), `decimal` (use `Decimal128`), `char` (use `string`), `BigInteger`, `object` and `dynamic` (use `JsonNode` or a union), tuples, `Memory<T>`, `Stream`, sets (`IReadOnlySet<T>` has no wire kind, point P30), a struct, an interface.

Fix: Use the replacement the message names.

```csharp
public DateTime At { get; init; }
```

## OTS0014

`duplicate-type-name`. Two contract types of one walk have the same simple name; a type id is its simple name.

Fix: Rename one of them.

```csharp
namespace One { record Dup } namespace Two { record Dup }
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
integer, `bytes`, `json`, a nullable `Guid` or `string?`, a list, a contract type, a `DateOnly`, a type argument of a closed generic that closes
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

## OTG diagnostics (`opentransport-gen`)

The C# contract-type generator (`src/OpenTransport.ClientGenerator`) reports **catalog faults** with the codes of
`spec/catalog.md` section 12 (`invalid-position`, `unknown-type`, `invalid-text`, `type-nesting-too-deep`,
`generic-argument-is-collection`, `nullable-type-parameter`, `redundant-closed-use` and the rest; the format owns them since
spec `8d0c55b`) and the JSON pointer of the faulty element, as `<catalog>#<pointer>: error <code>: <message>`. Faults that are not catalog faults carry the ids below, in the same line format. The ids are never reused: OTG0004 and OTG0006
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

`output-too-large`. The generated text of one run is more than 64 Mi characters. The emitter counts what it writes and stops at
the limit, so memory stays bounded (a catalog of 300 types of lists nested 64 deep peaks at about 190 MiB). With a type nesting
of at most 64 (OT-CAT-053) only a hostile catalog gets there.

Fix: Split the catalog.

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

### services-not-validated (catalog code, no OTG id)

`services-not-validated` at `/services`. The catalog has services, hubs or operations, and the semantic rules for those are
validated by `tools/CatalogCheck` and generated by the client generator (S7b), not by this phase.

Fix: Validate the catalog with `CatalogCheck`, then add `"services": "ignored"` to the config (or `--services ignored`) to
generate its types; the output says `services: not validated` in its header and the tool says so on stdout.
