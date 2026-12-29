# The build-time generator and the OTS analyzer (slice S2)

Status: built (slice S2, branch `wp/s2-generator`); the design note was written first and this text follows what was
built. Open questions are `S2-Qn` in `open-points.md`, with the numbers of the proof (counts, allocation, benchmarks).

## What it does

The generator reads `[DataContract]` types and writes, for each type, a static codec class: strict JSON and strict
MessagePack, reader and writer, calling the runtime of `OpenTransport.Serialization` (S1) and nothing else. There is
no options type, resolver, context, naming policy or switch (design lock D1; OpenTransport D10, D13, D16), no reflection
and no `System.Text.Json` (D3). The wire forms are the spec's (`spec/protocol.md` section 4; vectors); the generator
decides none of them, it only chooses which runtime call each member takes and in which order (OT-WIRE-523, 524).

## Projects

| Project | Target | Role |
| --- | --- | --- |
| `src/OpenTransport.Serialization.Generator.Core` | `netstandard2.0` | The type walk, the model (the walk result), the diagnostics and the JSON and MessagePack emitters. Roslyn symbols only, no reflection, no file or process access. A normal project (it builds, has a PublicAPI baseline, and the generator tests call it); its sources are also compiled into the generator. |
| `src/OpenTransport.Serialization.Generator` | `netstandard2.0` | The Roslyn incremental generator and the `OTS` analyzer: finds the roots (every `[DataContract]` type of the compilation), calls Core, adds the sources and reports the diagnostics. Ships as its own analyzer-only package `OpenTransport.Serialization.Generator` (see Packages). |
| `tests/OpenTransport.Serialization.Generator.Tests` | `net11.0` | Roslyn generator-driver tests: every diagnostic, the emitted source shape, 0 warnings under warnings-as-errors. |
| `tests/OpenTransport.Serialization.Tests` | `net11.0` | Gains C# contract types that mirror `vectors/fixture.opentransport.json`; their generated codecs run all of `objects.json`. |

How Core is embedded: Core is compiled **as source** into the generator (a linked `Compile Include` of Core's files).
No second assembly has to sit beside the analyzer, so the analyzer loads in every host (compiler server, IDE, `dotnet
build`) without dependency resolution. OpenEndpoints embeds Core the same way (agreed with its owner, 2026-12-01).

## Entry point and the walk result (S2-R1)

```csharp
public static class WireGenerator
{
    public static GenerationResult Generate(Compilation compilation, IEnumerable<ITypeSymbol> roots);
}
```

`roots` is any set of type symbols, not "every `[DataContract]`": a `List<Foo>` or a single DTO works. The analyzer
passes every `[DataContract]` type, the types of the parameters and the return value of every method marked
`[WireRoots]` (an attribute the generator itself adds to the compilation as an internal type, so the runtime package
has no attribute; it is how a codec for `IReadOnlyList<Dto>` or `Page<int>` is asked for, as the operations of a hub
will), and skips an abstract record that has no `[KnownType]` (only a base) and an open generic (checked where it is
closed). OpenEndpoints passes its endpoint graph. One call walks once and returns:

| Member | Content |
| --- | --- |
| `Roots` | per root, a `RootWalk`: the root symbol and its `WireNode`, the slot-kind tree the walk built (the model below) |
| `Sources` | the emitted files (`HintName`, `Text`); empty when the walk reported an error, so one mistake gives the OTS diagnostics and no cascade |
| `Diagnostics` | `OTS####` Roslyn `Diagnostic`s with the location of the symbol, in a stable order |

The model mirrors `spec/slots.json` kinds, so a second consumer (the OpenAPI schema writer) reads it instead of
walking again, and the same slot table drives both:

```text
WireKind  Boolean Int8..Int128 UInt8..UInt128 Binary16 Binary32 Binary64 Binary128 Decimal32 Decimal64 Decimal128
          String Bytes Uuid Uri DateTime Date Time Duration Enum Flags List Map Ref Generic Union Json Nullable
WireNode      Kind, Type (the C# type with its nullable annotation), Item (List element, Map value, Nullable inner),
              Object (Ref and Generic), Union, Enum
WireObject    Id (the C# type name), Symbol, Arguments (the closed type arguments, as nodes), Members in wire order
WireMember    WireName, PropertyName, Level, Order, Position, Node
WireUnion     Id, Cases in tag order: Id, Tag, Object
WireEnum      Id, Underlying kind, IsFlags, declared values (name and literal)
```

A closed generic is one `WireObject` per closed use (`Page<int>`, `Page<Flat5>`), found by the walk (OT-WIRE-522);
nothing is emitted for an open generic. An object type met twice is one `WireObject` (the walk caches by symbol, which
also makes recursive types terminate). Every `Position` is computed here by rank (OT-WIRE-524), never read from a source.

## The walk

1. Classify the type: nullable (`T?` of a value type, or an annotated reference type); array of `byte` is `bytes`;
   the scalar kinds by metadata name (`slots.json` csharp column); `JsonNode` is `json` (a C# null is `JsonNode.Null`);
   `System.Uri` is `uri` (OT-WIRE-420 to 422: the generated reader judges the text with the grammar before it builds the `Uri` from it, and the writer writes `OriginalString`; it is no map key and no `[ClientDefault]`); `TimeSpan` is `duration` (point P21: a count a `TimeSpan` cannot hold is refused with `range` on read);
   `IReadOnlyList<T>` and `IReadOnlyCollection<T>` are `list`; `IReadOnlyDictionary<string, V>` and `IReadOnlyDictionary<Guid, V>` are `map` (a key of any other kind is `invalid-map-key`, OT-WIRE-514; uuid keys are sorted with `WireUuid.Compare`); an enum is
   `enum`, or `flags` with `[Flags]`; a `[DataContract]` record is an object, or a union when it is abstract and has
   `[KnownType]` cases.
2. For an object: the chain root first (level 0 is the root); per level the public instance properties marked
   `[DataMember]` (`[IgnoreDataMember]` ones are skipped, an unmarked public property is `OTS0003`); wire name is the
   C# name with the first character lowered (`Id` is `id`, `AIInstructions` is `aIInstructions`); order is the key of
   OT-WIRE-523 (level, then `Order` ascending, then the rest by ordinal UTF-8 name); the rank is the position.
3. For a union: the `[KnownType]` cases; the case id is the case type's name with the first character lowered; the tag
   is the rank of the id by bytes (OT-WIRE-530), which is the order the ids go to `UnionShape`.
4. Anything else is a diagnostic naming the member path and the replacement (`OTS0013`).

## What the emitted code looks like

One file per type, `internal static class <Id>Codec` in `OpenTransport.Serialization.Generated`. Every generated type
carries `[Microsoft.CodeAnalysis.EmbeddedAttribute]` (the host adds the attribute definition once,
`WireGenerator.EmbeddedAttributeSource`), so another assembly that sees this one's internals never sees a generated type and
two assemblies that both use the generator do not collide (CS0436). The generated code uses the number members of
`JsonWriter` and `JsonReader` (`WriteInt32`, `ReadBinary64`, ...), a runtime API, and carries no helper of its own; every
runtime and base library name in it is spelled through an alias inside the namespace or with `global::`, so a contract
type named `Array` or `Guid` cannot capture it. Each class has the shape fields built once, and one nested static class per wire:

```csharp
internal static class Flat5Codec
{
    internal static readonly ObjectShape Shape = new("alpha", "beta", "delta", "epsilon", "gamma");

    internal static class Json
    {
        internal static WireReason Write(ref JsonWriter writer, Flat5 value) { /* composition, used by other codecs */ }
        internal static WireReason Read(ref JsonReader reader, out Flat5? value) { /* ... */ }
        internal static WireReason Write(Flat5 value, IBufferWriter<byte> output) { /* new JsonWriter(output) */ }
        internal static WireReason Read(ReadOnlySequence<byte> input, out Flat5? value) { /* one segment: zero copy */ }
        internal static WireReason Read(ReadOnlySpan<byte> input, out Flat5? value) { /* reader + Finish() */ }
    }

    internal static class MessagePack { /* the same five, on the positional array (D19) */ }
}
```

- **Object.** `Write` opens with `WriteObjectStart` (JSON) or `WriteObjectBegin(Shape)` (MessagePack), writes each
  member in position order (`WriteMemberName(Shape, i)` then the value on JSON; the value only on MessagePack), and
  closes; a null in a slot that is not nullable is `null-not-allowed` where the member is written. `Read` opens, reads
  each member (`ReadMemberName(Shape, i)` then the value on JSON), closes with `ReadObjectEnd(Shape)` or
  `EndContainer()`, then builds the value. A refusal returns at once with the reason and the value at its default. The
  members are inline in `Write` and `Read`; a type that a union lists as a case gets them as `WriteMembers` and
  `ReadMembers` too, which the union calls after its own head.
- **Union.** `Cases = new UnionShape("circle", "square")` and the case shapes; `Write` switches on the runtime type
  (`case Circle circle:`, a type test, no reflection) and calls `WriteUnionBegin(Cases, index[, shape])`, then the
  case's members (the `WriteMembers` function of the case's own codec), then the close; `Read` calls `ReadUnionBegin`
  and builds the case. A value of no declared case is `union-tag`.
- **Generic.** One class per closed use, named `PageOfInt32Codec`, `PageOfFlat5Codec`: the generator monomorphises, so
  there is no generic virtual method and nothing for the AOT compiler to guess.
- **Lists, maps, nullable.** A list is `WriteArrayStart` / items / `WriteArrayEnd` (JSON) or `WriteArrayHeader(count)` /
  items / `EndContainer()`; a map is written in `MapKeyOrder` order with the runtime checking the order; a nullable is
  `WriteNull()` or the inner write. Each container shape used in a class is one private method pair there, so a root
  of 64 nested lists is 64 small methods, not 64 nested blocks.
- **Enums.** An enum is its underlying integer; the class holds the declared values and calls
  `WireEnums.CheckEnum` or `CheckFlags` before a write and after a read; `[Flags]` on the enum is what picks `CheckFlags`.
  The class says which it picked as `internal const bool IsFlags`, so that the checks `opentransport-gen` writes for existing
  types (`client-generator.md`) can compare it with the catalog at compile time.
- **Entry points.** `Read(ReadOnlySequence<byte>)` takes the span of a single segment as it is; several segments are
  one contiguous copy in an `ArrayPool<byte>` array, which is cleared and returned in `finally` on every path (the body
  is untrusted and may hold credentials). The caller enforces the body limit before it reads (OpenEndpoints does, with
  `413`).
- **Counts are claims.** A MessagePack list or map header can claim as many entries as the whole body has bytes, at every
  nesting level. A read never sizes storage from the claim: it starts small and grows as items are really read.

Refusals are values, not exceptions (the rule of `api-shape.md`): `Write` and `Read` return a `WireReason`, and a read
leaves the value at its default (open point S2-Q1). A writer that refuses has already advanced
the `IBufferWriter<byte>` past the bytes before the fault, and cannot take them back: a caller that writes straight into
a pipe has sent a partial body. A handler must write into a buffer it can discard, and send it only when `Write` returned
`WireReason.None`.

### Reading builds an immutable value (the owner, 2026-12-01)

A DTO is a `record`, its data members are `init` properties (or bound by the primary constructor), its collections are
`IReadOnlyList<T>`, `IReadOnlyCollection<T>` and `IReadOnlyDictionary<string, V>`. The generated read builds the value
through the constructor and the `init` accessors (never reflection; `required` members stay required) and gives each
collection a read-only backing: a list is a `ReadOnlyCollection<T>` over the array (MessagePack, the count is known) or
the `List<T>` (JSON, it is not), a map a `ReadOnlyDictionary<string, V>`. Casting such a value to `IList<T>`,
`ICollection<T>` or `IDictionary<string, V>` and calling `Add` throws `NotSupportedException`; casting it to `List<T>`,
`T[]` or `Dictionary<,>` fails. Why these types: all three are in the BCL base library (no `ImmutableArray` boxing, no
dependency), AOT and trim clean, one wrapper object each, no copy of the items, and no `FrozenDictionary`, whose
construction copies and hashes every entry on the hot path. The allocation numbers go into the S2 notes of
`open-points.md`.

## Diagnostics

Every `OTS` id is an error. The seven codes of `vectors/generator-diagnostics.json` are the ones a catalog reader shares;
the file pins the code names and the catalogs, not message texts, so each message starts with the code name
(`duplicate-order: ...`) and the tests assert the id, the code name and the names it must contain (spec gap, to report).

| Id | Code | Cause | Vector cases |
| --- | --- | --- | --- |
| OTS0001 | contract-missing | a reachable class, record or enum has no `[DataContract]` | |
| OTS0002 | contract-argument | `Name`, `Namespace` or `IsReference` on `[DataContract]` | |
| OTS0003 | member-unmarked | a public instance property with neither `[DataMember]` nor `[IgnoreDataMember]` | |
| OTS0004 | member-name | `[DataMember(Name = ...)]` (the wire name is fixed: first character lowered, D10) | |
| OTS0005 | retired | `Order` is legal since D17 | |
| OTS0006 | member-argument | `IsRequired` or `EmitDefaultValue` on `[DataMember]` | |
| OTS0007 | retired | `required` is not enforced (a positional record cannot be `required`) | |
| OTS0008 | known-type | `[KnownType]` outside an abstract record, an abstract contract with no cases, a case that is abstract or does not derive from the base | |
| OTS0009 | retired | every enum constant is declared; no `[EnumMember]` inclusion rule | |
| OTS0010 | enum-member-value | `[EnumMember(Value = ...)]` (enums are integers) | |
| OTS0011 | collection-contract | `[CollectionDataContract]` | |
| OTS0012 | foreign-attribute | `System.Text.Json`, `MessagePack`, `[JsonConverter]`, `[Serializable]` attributes on a contract type or member | |
| OTS0013 | no-slot | a type with no slot, with the replacement named (`DateTime`, `char`, `BigInteger`, `object`, `dynamic`, tuples, `Memory<T>`, `Stream`, sets, structs, interfaces) | |
| OTS0014 | duplicate-type-name | two contract types of the walk with one namespace and name | |
| OTS0015 | not-sealed | a contract record that is neither `sealed` nor an abstract union base | |
| OTS0016 | duplicate-order | two members of one level with the same `Order` | `duplicate-order.*` (2) |
| OTS0017 | negative-order | `Order` below 0 | `negative-order.minus-one` |
| OTS0018 | duplicate-member-name | a wire name twice in the chain, hiding a base member and names differing only in the first letter's case included | `duplicate-member-name.*` (3) |
| OTS0019 | invalid-member-name | a wire name outside `^[a-z][A-Za-z0-9]*$` | `invalid-member-name.*` (4) |
| OTS0020 | invalid-case-id | a case id outside the pattern | `invalid-case-id.*` (5) |
| OTS0022 | not-immutable-member | a data member with a `set` accessor, a field, or a public mutable field of a contract type | |
| OTS0023 | mutable-collection | a data member, element or root typed as an array (other than `byte[]`), `List<T>`, `Dictionary<K, V>`, `ICollection<T>`, `IList<T>`, `IDictionary<K, V>`; the replacement is named | |
| OTS0024 | not-a-record | a contract class that is not a `record` | |
| OTS0025 | not-constructible | no accessible constructor and `init` accessors that cover every member | |
| OTS0028 | generic-too-deep | a closed generic that nests its type arguments more than 16 deep or has more than 256 closures (an expanding generic such as `Box<T>` with a `Box<Box<T>>` member) | |
| OTS0026 | invalid-map-key | a map key that is not `string` or `System.Guid` (OT-WIRE-514), wherever the map occurs | `invalid-map-key.*` (8) |
| OTS0029 to OTS0035 | catalog-info, catalog-name, catalog-enum, invalid-text, catalog-generic, catalog-union, uninhabitable-type | a contract the catalog format refuses; raised only when a catalog is wanted (`catalog-writer.md`) | |

The four `accept.*` cases give the positions the walk must produce; the test builds C# contracts from each case and
compares them with the walk result. The vector names are catalog names; a C# member name is lowered at its first
character, so the cases whose name no C# identifier can produce (`1a`, the empty id, `Alpha` as an already-wrong wire
name) are run against Core's `MemberOrdering` (the function the walk itself calls) instead of the Roslyn driver, and the
test table says which is which.

## Proof

1. Generator-driver tests: each OTS id with a positive and a negative source, the 30 cases of the vector file, the
   emitted source of the fixture contracts compiled with warnings as errors (0 diagnostics).
2. The fixture contracts (C# records mirroring `fixture.opentransport.json`) with generated codecs run all 192
   `objects.json` cases on both wires; the catalog-driven interpreter of the test project stays as the oracle and a test
   asserts that generated and interpreted agree on every case (the same reason for a refusal, the same bytes for a
   golden).
3. Allocation tests (0 bytes to write `Flat5` on both wires; a read allocates the returned values), the S1c benchmark
   rows rerun on generated code, and a test that a generated read cannot be mutated through a cast.
4. `tests/AotSmoke` round-trips generated codecs under `PublishAot`.

## Packages

`OpenTransport.Serialization` is the runtime and carries no analyzer. `OpenTransport.Serialization.Generator` is the generator
and the `OTS` analyzer as an analyzer-only package (no `lib`, no dependencies, a development dependency: reference it with
`PrivateAssets="all"`). A project references both. **Reference exactly one generator per compilation**: this one, or the one
OpenEndpoints builds from Core. Two generators in one compilation would emit the same class names. `PackageTests` packs both
packages into `artifacts/test-packages` (never published) and builds and runs a consumer from them.

## Deliberately not done

- A second analyzer project: the `OTS` analyzer is the generator's diagnostics (one walk, no duplicated logic).
- Incremental caching by model equality: the generator reruns Core when the compilation changes. A symbol model is not
  equatable; S3 (lock enforcement) can add a value model if build time needs it.
- Open generic contracts nothing closes (no codec, no diagnostics for their members).
- OpenAPI output (S8 reads the walk result). The catalog JSON is slice S2b (`catalog-writer.md`): it reads the same walk.
- `OTS0007`/`OTS0009`: `required` on every member and the `[EnumMember]` inclusion rule are not enforced.
- Packing Core as a source package for OpenEndpoints (a packaging decision; default: `contentFiles`).
- `OTL` lock analyzer, banned API lists, drift guard (S3).

## Open questions (recommended defaults, built in)

See `open-points.md` S2-Q1 to S2-Q5: the shape of `Read` and `Write` results (value, not exception), `byte[]` as the one
mutable array a contract keeps, a null in a non-nullable slot, the construction rule, and the spec gaps found.
