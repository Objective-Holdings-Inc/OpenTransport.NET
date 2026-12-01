# API shape of the strict core (slices S1a and S1b)

Status: decided for `OpenTransport.Serialization` 0.1; the numeric kinds (S1a) and the non-numeric scalars, lists, maps
and nullables (S1b) are below; the object and union layers of the next slice follow the same shape.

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
  exception writes it once, at the outermost typed API (the generated serializers of a later slice throw a single
  `WireException` that carries the reason). The core never throws for a refusal.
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

The decimal values are the BCL types `Decimal32`, `Decimal64` and `Decimal128`; the wire never sees `System.Decimal`
(`OtDecimal.ToSystemDecimal` and `FromSystemDecimal` are explicit, exact conversions). `duration` is an `int64`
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
