# API shape of the strict numeric core (slice S1a)

Status: decided for `OpenTransport.Serialization` 0.1; the object, string and collection layers of later slices follow
the same shape.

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
