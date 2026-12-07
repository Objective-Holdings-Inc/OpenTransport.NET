# API shape of the strict core (slices S1a, S1b and S1c)

Status: decided for `OpenTransport.Serialization` 0.1; the numeric kinds (S1a), the non-numeric scalars, lists, maps
and nullables (S1b) and objects, unions and `json` trees on both wires (S1c-json for JSON, S1c for the MessagePack
positional layout of design lock D19) are below; the shape is the same throughout.

## The decision

A refusal is a value, not an exception. Every read and every write that can fail returns a `WireReason`:
`WireReason.None` for success, otherwise exactly one of the 28 reason codes of `spec/slots.json`. The result goes
out through an `out` parameter, and a refused read leaves it at its default.

```csharp
var reader = new MessagePackReader(bytes);
var reason = reader.ReadDecimal128(out var price);
if (reason == WireReason.None) { reason = reader.Finish(); }   // trailing-bytes
```

Why:

- Refusing hostile or damaged input is the ordinary case on a server, not an exceptional one. An exception costs
  thousands of nanoseconds and an allocation; a returned enum costs nothing, so a flood of bad bodies cannot become a
  denial of service.
- The vectors assert the exact reason code, so the code must be a first-class result. A caller that wants an
  exception writes it once, at its own outermost layer. The generated codecs of slice S2 return the same `WireReason`
  (`Write(T, IBufferWriter<byte>)`, `Read(ReadOnlySequence<byte>, out T)`), and a refused write has already advanced the
  buffer, so a caller buffers. The core never throws for a refusal.
- `out` plus an enum composes with `ref struct` readers, spans and `stackalloc` without allocation.

Exceptions remain only for programmer errors: `ArgumentNullException` for a null `IBufferWriter<byte>` and
`ArgumentException` for a destination span shorter than the longest text of its kind (`JsonNumbers.MaxLength`, 44 bytes, is enough for every kind).

## The types

| Type | Role |
| --- | --- |
| `WireReason` | the result of every read and write; `None` is success; members follow the order of `slots.json` `reasons` and a test pins them to the table; `ToCode()` gives the code string |
| `MessagePackReader` | `ref struct` over a `ReadOnlySpan<byte>`; `ReadInt8` to `ReadInt128`, `ReadUInt8` to `ReadUInt128`, `ReadBinary16/32/64/128`, `ReadDecimal32/64/128`, `Finish()` |
| `MessagePackWriter` | `readonly ref struct` over an `IBufferWriter<byte>`; the matching `Write*`; integers cannot fail and return nothing, floats and decimals return a `WireReason` |
| `JsonNumbers` | static: `Format*` writes the canonical text into a span, `Parse*` reads the exact bytes of one JSON value |
| `Binary128` | `readonly struct` over the `UInt128` bits; exact widening from `Half`, `float`, `double`; `TryTo*` narrowing only when exact |
| `OtDecimal` | static: the datum (sign, coefficient, exponent) of a BCL decimal, exact conversions, exact arithmetic with one rounding |
| `WireDuration` | static: `TimeSpan` and nanosecond counts to and from the int64 microseconds of the `duration` kind |

The decimal values are the BCL types `Decimal32`, `Decimal64` and `Decimal128`. A `System.Decimal` member is the
`decimal128` slot (OpenTransport.NET-archive#180): `WriteSystemDecimal` and `ReadSystemDecimal` convert at the edge with
`OtDecimal.FromSystemDecimal` (exact) and `ToSystemDecimal` (a value no `decimal` holds is `range`,
OT-WIRE-700). `System.Decimal` is a second C# type of `decimal128` under the `fixed96` conversion by the spec
amendment of `spec/slots.json`, OT-WIRE-700 and P81 (OpenTransport e01caee). `duration` is an `int64`
count of microseconds on both wires: it is read and written with `ReadInt64`, `WriteInt64`, `JsonNumbers.FormatInt64`
and `ParseInt64`, and `WireDuration` bridges the host duration types.

## Reader rules

- **After a refusal the reader is finished.** The read of the body has failed; the position is unspecified and the
  reader must not be used again. This is what keeps a refusal free (no state to roll back).
- **The header decides before the payload.** A fixext header names its code and width in two bytes. The reader
  judges the code first (`ext-mismatch`), then the width (`length`), then whether the payload is complete
  (`under-read`).
- **Shortest form is judged before range.** `d3 ff..ff` in a `uint64` slot is `non-shortest`, not `range`.
- **`Finish()` is separate.** A caller decides when the top-level value is complete (`trailing-bytes`).
- **A JSON parser takes one value.** `JsonNumbers.Parse*` takes the exact bytes of one JSON value. The structural
  JSON reader of the next slice finds the extent of a value and hands that slice over; it never trims whitespace
  (design lock D16), so a space in the slice is `syntax`.

## Writer rules

- A value outside the kind is refused and nothing is written (`non-finite` for NaN and infinities, `range` for a
  BID pattern that holds no datum, `sub-microsecond` for a duration finer than a microsecond).
- The one replacement a writer makes is the decimal negative-zero fold (OT-WIRE-305).
- Writers never round and never choose between forms: there is one form per value.

## No configuration

There is no options type, resolver, converter, naming policy, context, switch or attribute in the surface, and no
`IFormatProvider` or `CultureInfo` parameter. `NoConfigurationPointsTests.SerializationSurfaceHasNoOptions` reads the
public surface and fails on any of them. Internally, text formatting and parsing use the invariant culture and
UTF-8 spans; nothing allocates (`AllocationTests`).

## Native AOT

No reflection, no dynamic code, no generic virtual methods. The library is analyzed with the AOT, trim and single-file
analyzers (`src/Directory.Build.props`) and `tests/AotSmoke` publishes with `PublishAot` and runs a self-check of the
numeric codecs on linux-x64 with zero IL warnings.

## Slice S1b: strings, bytes, ids, dates, lists, maps and nullables

The shape of S1a holds: every read and write that can fail returns a `WireReason`, the value goes out through an
`out` parameter, a refused read leaves it at its default, and a refusal writes nothing.

### Types and members added

| Type | Role |
| --- | --- |
| `MessagePackReader`, `MessagePackWriter` | gain `Boolean`, `Null`/`Nullable`, `String`, `Bytes`, `Uuid`, `Date`, `Time`, `DateTime`, `ArrayHeader`, `MapHeader`, `MapKey` and `EndContainer`; the writer is now a mutable `ref struct` because it counts nesting |
| `JsonReader` | `ref struct` over a `ReadOnlySpan<byte>`: the structural reader of one JSON text; it hands a number's exact token to the `JsonNumbers` parser of the slot's kind |
| `JsonWriter` | `ref struct` over an `IBufferWriter<byte>`; it places commas and colons itself and writes no whitespace |
| `WireString` | `readonly ref struct` that a string read returns: the UTF-8 bytes or the escaped JSON text still in the input, decoded only when asked (`Utf8Length`, `TryGetUtf8`, `TryCopyTo`, `CompareTo`, `Equals`, `ToString`) |
| `WireTimes` | static: the text of `date`, `time` and `datetime` (`FormatDate`, `ParseDate`, ...), shared by both wires and by URLs |
| `WireUuid` | static: the lowercase RFC 9562 text of a `uuid` (`Format`, `Parse`), shared by JSON and URLs |
| `WireEnums` | static: `CheckEnum` and `CheckFlags` judge the integer of an enum or flags value against a declared span |
| `MapKeyOrder` | static: `Compare` orders UTF-16 keys by their UTF-8 bytes, so a writer sorts a `Dictionary` the way the wire says |

### Containers

A list or map is a header, its items, and a close. MessagePack knows the count first, JSON finds the end, so the two
wires differ in shape and agree in rules:

```csharp
// MessagePack                                     // JSON
reader.ReadArrayHeader(out var count);             reader.ReadArrayStart(out var hasItems);
for (i < count) { /* read item */ }                while (hasItems) { /* read item */ reader.ReadArrayNext(out hasItems); }
reader.EndContainer();                             // ReadArrayNext closes the list at `]`
```

- **Depth.** Every array and map opens one level; the 65th is `depth` (OT-WIRE-600), on read before its contents and
  on write with nothing written. MessagePack counts with `EndContainer()`, JSON closes at `]` and `}`. An
  `EndContainer()` or `WriteArrayEnd()` with nothing open throws `InvalidOperationException`: that is a caller bug,
  not an input.
- **Counts.** A header whose count needs more bytes than remain (1 per array item, 2 per map entry) is `under-read`
  before the caller allocates anything (OT-WIRE-601). Negative counts throw `ArgumentOutOfRangeException`.
- **Map keys.** `ReadMapKey(index, previous, out key)` and `WriteMapKey(index, previous, key)` take the previous key
  (ignored for index 0) instead of keeping a set: a key equal to it is `duplicate-key`, a lower one `unsorted-key`.
  On JSON the key read also consumes the `:`. A writer that holds a `Dictionary` sorts with `MapKeyOrder.Compare`.
  A map with uuid keys (OT-WIRE-513) uses `ReadMapUuidKey(index, previous, out key)` and `WriteMapUuidKey(index, previous, key)`
  with `Guid` keys the same way; a writer that holds a `Dictionary<Guid, V>` sorts with `WireUuid.Compare`.
- **Nullable.** `ReadNullable(out isNull)` consumes `nil` or `null` and leaves any other token to the inner kind's
  reader; `WriteNull()` writes it. Nullable does not nest, and nothing here can express a nullable of a nullable.
- **JSON structure.** There is no whitespace in a text (design lock D16), so a space anywhere outside a string is
  `syntax`. A byte after the top-level value is `syntax` (`Finish()`, open point S1a-2). An empty or cut text is
  `under-read`.

### Strings

- MessagePack: `str` in the shortest header, payload well-formed UTF-8 (`invalid-utf8`), a `bin` is `wrong-type`.
- JSON: the writer escapes `"`, `\` and U+0000 to U+001F (`\b \t \n \f \r`, else `\u00xx` in lowercase) and writes
  every other character raw, DEL, `/` and U+2028 included. The reader scans in text order, so the first fault decides:
  a raw control character is `syntax`, a canonical-form escape violation (`\/`, `\u0041`, `\u001F`, `\ud800`) is
  `non-canonical-text`, bytes that are not UTF-8 are `invalid-utf8`, a cut text is `under-read`.
- A writer takes a `ReadOnlySpan<char>` and refuses an unpaired surrogate (`unpaired-surrogate`) with nothing written.
  It writes long strings in chunks, so the buffer is never asked for a worst case.
- Dates, uuids and bytes are JSON strings whose text must hold no escape at all: an escape there is
  `non-canonical-text`.

### Bytes, uuid, dates

- `bytes`: MessagePack `bin`; JSON padded RFC 4648 base64, decoded by a strict decoder of our own because
  `Convert.FromBase64String` accepts whitespace (P8). `QR==`, `QQ`, `QQ==QQ==` and a `=` anywhere but the end are
  `non-canonical-text`. The JSON read returns a new `byte[]` (the one allocation of that path); the MessagePack read
  returns a span into the input.
- `uuid`: `fixext 16`, code `0x11`, the 16 bytes in RFC 9562 order (`TryWriteBytes(bigEndian: true)` and
  `new Guid(bytes, bigEndian: true)`, never `ToByteArray`); JSON and URLs the lowercase hyphenated text.
- `date`, `time`, `datetime`: the same text on both wires (`WireTimes`). `FormatTime` and `FormatDateTime` refuse a value
  finer than a microsecond (`sub-microsecond`); `ParseDateTime` refuses `+00:00`, `-00:00`, an offset beyond 14:00, a
  missing offset or fraction, and a UTC instant outside years 1 to 9999 (`range`, OT-WIRE-411). A reader that gets an
  integer or the timestamp extension where a date or time is expected says `wrong-type` (OT-WIRE-414).
- `duration` is an `int64` of microseconds, read with `ReadInt64` and written with `WriteInt64` on MessagePack and
  `JsonNumbers.ParseInt64` and `FormatInt64` on JSON, as in S1a. `WireDuration` bridges `TimeSpan`, with `range` for
  a count a `TimeSpan` cannot hold (open point S1a-8).

### Enums and flags

An enum or flags value is its underlying integer on the wire. The generated code reads it with the underlying kind's
reader (`ReadInt32`, `ReadUInt8`, ...), then calls `WireEnums.CheckEnum(value, declared)` (`undeclared-enum`) or
`CheckFlags(value, declared)` (`flags-mask`; zero is legal) with the declared values as a span; a writer makes the
same call before it writes. A member name as text never gets that far: it is `wrong-type` from the integer read.

### Ref-struct safety

A method of a `ref struct` that takes a span the caller may have `stackalloc`ed marks it `scoped`
(`JsonWriter.WriteNumber`), so the span cannot be stored. `WireString` and the spans it holds point into the reader's
input and live no longer than it.

### Allocation

Every read and write above allocates nothing (`AllocationTests.NonNumericKindsAllocateNothing`) except the results
that are objects by nature: `WireString.ToString()` and the JSON `ReadBytes` array. Hot paths avoid generic span
helpers that box when the JIT has not tiered up (`IndexOfAnyInRange<char>` did, and the allocation test found it).

## Slice S1c: objects, unions and `json` trees (S1c-json: the JSON wire; S1c: the MessagePack layout)

S1c-json built the JSON side. S1c adds the MessagePack side on the layout the owner approved (design lock D19, spec
`OpenTransport` OT-WIRE-520, 521, 530, 531): an object is an `array` of exactly N items, one per member in position order,
with no names and no holes; a union is an `array` whose first item is the case tag and whose other items are that case's
members; a `json` tree is a MessagePack value tree. All of `objects.json` runs on both wires. The shape of S1a holds:
every read and write that can fail returns a `WireReason`, a refused read leaves its `out` value at the default, and no
input throws.

### Types and members added in S1c-json

| Type | Role |
| --- | --- |
| `ObjectShape` | the member names of one object type in position order (OT-WIRE-523, 524), built once by the generated code in a `static readonly` field; names are checked against OT-WIRE-527 at construction (`ArgumentException`: a generator defect, never an input) |
| `UnionShape` | the case ids of one union type; a case's members are read and written with that case's own `ObjectShape` |
| `JsonNode`, `JsonKind` | the immutable value tree of the `json` kind: null, boolean, `int64` integer (`WholeNumber`), `binary64` `Number`, `Text`, `Array`, `Record` (an object) |
| `JsonReader` | gains `ReadObjectBegin`, `ReadMemberName`, `ReadObjectEnd`, `ReadUnionBegin`, `ReadJsonValue` |
| `JsonWriter` | gains `WriteMemberName`, `WriteUnionBegin`, `WriteJsonValue`; `WriteObjectStart` and `WriteObjectEnd` open and close an object as they do a map |
| `MessagePackReader` (S1c) | gains `ReadObjectBegin(shape)`, `ReadUnionBegin(cases, caseShapes, out index)`, `ReadJsonValue`; the members are read with the readers of their kinds and `EndContainer()` closes the array |
| `MessagePackWriter` (S1c) | gains `WriteObjectBegin(shape)`, `WriteUnionBegin(cases, index, caseShape)`, `WriteJsonValue`; the members are written with the writers of their kinds and `EndContainer()` closes the array |

### How generated code reads and writes an object

```csharp
// one per type, built once
static readonly ObjectShape Shape = new("alpha", "beta", "delta", "epsilon", "gamma");

// write: every member, in position order, a null member as null (OT-WIRE-551)
var reason = writer.WriteObjectStart();                 // depth (OT-WIRE-604) is judged here
writer.WriteMemberName(Shape, 0);  /* the value of alpha, with the writer of its kind */
writer.WriteMemberName(Shape, 1);  /* ... */
writer.WriteObjectEnd();

// read: each name is asked for by position, then its value, then the end
reason = reader.ReadObjectBegin();                      // wrong-type, null-not-allowed, depth
reason = reader.ReadMemberName(Shape, 0);               // the separator, the name, the colon
/* read the value of alpha with the reader of its kind */
reason = reader.ReadMemberName(Shape, 1);
/* ... */
reason = reader.ReadObjectEnd(Shape);                   // the closing brace, or the extra entry that is refused
```

- **A nullable object member** is `ReadNullable(out isNull)` and, if not null, the object's own read. A **list of objects**
  is `ReadArrayStart`, the object reads and `ReadArrayNext`. A **closed generic** is the object it denotes, with its own
  shape (OT-WIRE-522); nothing on the wire names the arguments.
- **A union** is `WriteUnionBegin(cases, index)` (which writes `{"$type":"id"`), the members of the case with the case's
  shape, and `WriteObjectEnd()`; it is read with `ReadUnionBegin(cases, out index)`, the members, and `ReadObjectEnd`.
  `$type` counts as the first entry of the object, so the first member of a case follows a comma.
- **The fast path** of `ReadMemberName` is one comparison of the input with the prepared `"name":` bytes; the shape is
  looked at only when the input differs, to say which rule the name breaks.

### How generated code reads and writes an object on MessagePack

```csharp
// write: the array header carries the member count of the shape, then every member in position order
var reason = writer.WriteObjectBegin(Shape);            // depth (OT-WIRE-604) is judged here, nothing is written on a refusal
writer.WriteInt32(value.Alpha);                         // item 0
writer.WriteNull();                                     // item 1, a null member is c0 (OT-WIRE-551)
/* ... one item per member ... */
writer.EndContainer();

// read
reason = reader.ReadObjectBegin(Shape);                 // wrong-type, null-not-allowed, header faults, depth, then the length
reason = reader.ReadInt32(out var alpha);               // item 0: each item is judged by its own reader
reason = reader.ReadNullable(out var isNull);           // item 1: c0 is consumed, any other token is left to the inner reader
/* ... */
reader.EndContainer();
```

- **`ObjectShape` carries only the count here.** Nothing names a member on MessagePack, so the position is the order of the
  calls and the length of the array is the whole check: fewer items than `shape.Count` is `missing-member`, more is
  `unknown-member`, judged where the array opens and after the header checks (a cut or not shortest header, a count the
  bytes cannot hold, the 65th level), so `90` at the 65th level is `depth`. A nil item in a member that is not nullable
  is `null-not-allowed` from the member's own reader; a swapped pair of members of the same kind cannot be seen (the
  cost the layout note names, `Pair2`).
- **A union** is `WriteUnionBegin(cases, index, caseShape)` (the array header of 1 plus the case's members, then the tag
  as an unsigned integer in its shortest form), the members of the case, `EndContainer()`. It is read with
  `ReadUnionBegin(cases, caseShapes, out index)`, the members, `EndContainer()`; `caseShapes` holds one shape per case in
  the order the ids were given to the `UnionShape`, because the reader must know the member count of the case before it
  reads any member. The span is `scoped` so that a caller may pass a collection expression.
- **The tag is the rank, not the index.** A case is named by its index in the order the ids were given to `UnionShape`
  (JSON needs no order); the tag on MessagePack is the rank of the id among all the ids by UTF-8 bytes (OT-WIRE-530), which
  `UnionShape` computes once, so the ids may be given in any order and generated code never counts.
- **Union faults.** An empty array, a tag that is not an integer (a string, `c0`, an ext, a float, a negative number) and
  a tag that names no case are `union-tag`; a tag that is cut, not in its shortest form or `c1` keeps its own reason
  (`under-read`, `non-shortest`, `syntax`); then the length of the case's array is judged as for an object.
- **A `json` tree** is `nil`, `c2`/`c3`, the int family within `int64`, `float 64`, `str`, `array` and `map` with `str`
  keys that are unique and ascending by UTF-8 bytes. `bin`, every ext and `float 32` are `wrong-type`; a float that is an
  integer within `int64` is `integral-double`; NaN and the infinities are `non-finite`. The writer's refusals are the
  JSON writer's (one shared check, `JsonNode.CheckNumber`).

### Reader rules (OT-WIRE-007, 023, 526, 531, 600)

The reader goes entry by entry and the first fault in the text decides, so a body that has several faults gets the
reason of the first (point P16, P20):

1. `ReadObjectBegin`: any token but `{` is `wrong-type` (an array included), `null` is `null-not-allowed`; the 65th level
   is `depth` where it opens, an empty `{}` included.
2. `ReadMemberName(shape, e)`: the object ends here (`}`) is `missing-member`; a name that is not a string is `syntax`
   (`{1:2}`, a trailing comma); a name with any escape is `escaped-name` at its first escape, whatever it decodes to and
   whatever follows it (a malformed escape is `syntax`, a cut one `under-read`); a name that is not declared is
   `unknown-member` (a name that differs in case included); a declared name at a lower position is `duplicate-key`, at a
   higher position `member-order`. The colon is read last.
3. `ReadObjectEnd(shape)`: `}` closes the object; an entry after the last member is `unknown-member` or, for a declared
   name, `duplicate-key`, judged by its name before its value is read.
4. `ReadUnionBegin`: `{}` and any first key but `$type` is `union-tag`, a `$type` that is not a string is `wrong-type`
   (`null`: `null-not-allowed`), a case id the union does not declare is `union-tag`; then the members follow rule 2 and 3.
5. A value is judged by its own reader: `null` in a member that is not nullable is `null-not-allowed`, and a token that
   starts another kind of token is `wrong-type` at its first byte, cut or not (`tru` in an `int32` slot is `wrong-type`,
   OT-WIRE-007, P24).

### `json` trees (OT-WIRE-540, 541, 512)

- A tree is made with the factories of `JsonNode` or read with `ReadJsonValue`; it is immutable. An object's keys are
  kept in the order of the wire. `JsonNode.TryFromObject` sorts the members it is given by UTF-8 bytes (like the writer of
  a `Dictionary`) and refuses a key twice (`duplicate-key`); the reader needs no sort, because it refuses a key out of
  order (`unsorted-key`) and a key twice (`duplicate-key`) against its predecessor only (OT-WIRE-512).
- **Reading a number.** A token with no `.`, `e` or `E` is an integer: its canonical integer text (`ParseInt64`: `-0`,
  `01`, `1.0` are refused, outside `int64` is `range`, longer than 20 bytes `too-long`). Any other token is a `binary64`
  in its canonical float text (`ParseBinary64`: `1.0`, `1e3`, `-0.0` are `non-canonical-text`). An integer-valued number is
  therefore never read as a float on JSON, as OT-WIRE-541 wants. A whole number of magnitude 2^63 or more (`1e+21` and
  up, the only whole values whose canonical text has an exponent) is `range` on both wires, because no writer writes it
  (OT-WIRE-542) and a reader must not accept what its writer refuses (OT-WIRE-001; open point S1c-10).
- **Writing a number.** NaN and the infinities are `non-finite`; a number that is an integer within `int64` (zero of
  either sign included) is `integral-double`; a whole number of magnitude 2^63 or more, 1e21 and the largest finite value
  included, is `range` (OT-WIRE-542, open point S1c-1). The order is non-finite, whole within `int64`, whole beyond it.
- **Depth.** Every array and object of the tree is one level, together with the typed containers around it (a tree of 63
  nested arrays inside an object is 64 levels). The writer refuses the 65th level where it opens; a refusal inside a
  compound value leaves the bytes of the values before it in the output, so the caller discards the output and does not
  use the writer again.
- A C# `null` is not a tree: generated code maps it to `JsonNode.Null`. A tree can hold what the wire cannot carry (a NaN,
  an unpaired surrogate); the writer refuses it.

### Programmer errors

`ArgumentException` (a shape built from a name that is not a wire name, a name or case twice), `ArgumentNullException` (a
null shape or tree), `ArgumentOutOfRangeException` (a position or case index outside the shape) and
`InvalidOperationException` (a member name read with no object open, a wrong accessor on a `JsonNode`) are defects of the
caller. A text, however damaged, never throws.

### Allocation of objects, unions and trees

Writing an object, a union or a tree allocates nothing on either wire; reading an object into an existing instance (the
fifteen `int8` members of `Wide15`) allocates nothing, and a read allocates only the values it returns (strings, the
object, the nodes of a tree). `AllocationTests.ObjectsAndUnionsAllocateNothingToWriteAndNothingToReadIntoAnInstance` and
`ObjectsAndUnionsAllocateNothingOnMessagePackToo` pin it. A scratch measurement (`tests/Benchmarks`, Release, a shared
32-core machine at load 4 to 9, the best of three alternating runs of five rounds of 200,000 each; the JSON rows are the
same before and after S1c within the noise of the machine, except the 5-member write, whose 12 percent is a profile-guided
inlining artifact of the harness, see `open-points.md`, S1c measured):

| Operation | JSON ns/op | MessagePack ns/op | bytes/op (read) |
| --- | ---: | ---: | ---: |
| 5 members (`int32`, `string?`, `binary16`, `int32?`, `string`), write / read | 256 / 252 | 37 / 67 | 0 / 96 |
| 20 members (10 `int32`, 4 `int32?`, 6 `string`), write / read | 701 / 682 | 156 / 261 | 0 / 472 |
| 15 `int8` members, write / read into an instance | 380 / 269 | 78 / 40 | 0 / 0 |
| union circle, write / read | 98 / 155 | 50 / 68 | 0 / 56 |
| union square, write / read | 61 / 54 | 39 / 42 | 0 / 24 |
| `json` tree of 131 nodes, write / read | 7,380 / 11,773 | 3,107 / 5,638 | 0 / 17,032 JSON, 10,304 MessagePack |
| an object refused (JSON: an extra member, after the members; MessagePack: an extra item, at the header), read | 267 | 10 | 48 / 0 |

The encoded size follows the layout: the 5-member object is 56 bytes of JSON and 11 of MessagePack, the 20-member one 258
and 105, `Wide15` 141 and 19, the circle 41 and 5, the tree 1,299 and 987.

### The runner

`objects.json` is run by a catalog-driven interpreter in the test project (`ObjectElements.cs`, `FixtureCatalog.cs`): it
reads `vectors/fixture.opentransport.json`, computes the rank of every member from level, order and name (OT-WIRE-523)
and the rank of every union case id (OT-WIRE-530) and refuses a fixture whose stated `position` or `tag` differs
(OT-WIRE-524), then drives the library primitives above on both wires for each type. `MemberOrder.cs` is a
straightforward implementation of OT-WIRE-523, 524 and 527 that also runs `generator-diagnostics.json`; it is not the
generator. Every case ends in one outcome: `passed`, `pending-owner` (marked in the file; the pinned spec has none and
the tests assert it), `out-of-scope` (none) or `failed`; every golden runs both of its wires and every refusal the wire it
names, so there is no half pass.
