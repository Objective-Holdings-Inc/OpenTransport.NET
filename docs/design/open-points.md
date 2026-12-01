# Open points of slice S1a

Each point is a place where `OpenTransport` (the spec text, `slots.json` or the vectors) does not decide, or where this
implementation had to choose. The spec repository was not edited. Every choice below is built in and covered by a test
unless it says otherwise; a different answer is a small edit named in the point.

## Choices the spec leaves open

### S1a-1. A syntax error is judged before the length bound (JSON numbers)

- **Spec.** `number-text.md` section 0 lists the length check (`too-long`) before the grammar check, and says `+1` and
  `01` fail JSON itself (`syntax`). The reference codec of `VectorGen` parses the JSON first and judges the length of a
  number token after.
- **Options.** (a) Length first: `+11111` in an int8 slot is `too-long`. (b) Syntax first: it is `syntax`.
- **Choice.** (b), as the reference codec. The token scan is linear and cheap, so the bound still protects the
  value parse. No vector has a text that is both malformed and too long.

### S1a-2. Bytes after a JSON value are `syntax`, never `trailing-bytes`

- **Spec.** P17 of the S0 points leaves this open; `trailing-bytes` is a MessagePack concept (OT-WIRE-004).
- **Choice.** `JsonNumbers.Parse*` takes the exact bytes of one value, and any byte that does not belong to the number
  token (whitespace included, design lock D16) is `syntax`. `1` is `syntax` in the vectors already.

### S1a-3. Empty input is `under-read`

- **Spec.** OT-WIRE-003 says input that ends before a value is complete is `under-read`; an empty body is the extreme
  case. Both wires use `under-read`.

### S1a-4. An ext token in a slot that is not an ext slot is `wrong-type`

- **Spec.** OT-WIRE-010 says `fixext 1`, `ext 8/16/32` and the timestamp extension are `ext-mismatch`; P17 notes that
  `slots.json` lists `ext-mismatch` only for the ext kinds.
- **Choice.** In an ext slot (int128, uint128, binary16, binary128, the decimals) those formats are `ext-mismatch`.
  In any other numeric slot (an int, a float 32 or 64) any ext is `wrong-type`, as every other token of another type.
  `c1` is `syntax` and nil is `null-not-allowed` in every slot.

### S1a-5. The order of header refusals in a fixext slot

- **Spec.** OT-WIRE-012 names `ext-mismatch` for another code and `length` for the right code in another width, and
  does not say which wins when both are wrong.
- **Choice.** The code wins: `d7 12 ..` in a decimal64 slot (the decimal128 code in a fixext 8) is `ext-mismatch`.
  A header the vectors show: `d6 ff ..` (the timestamp) in a decimal128 slot is `ext-mismatch`. The header is judged
  before the payload, so a short payload under a wrong header is `ext-mismatch` or `length`, not `under-read`.

### S1a-6. Non-shortest is judged before range

- **Spec.** OT-WIRE-100 and OT-WIRE-101 both apply to `d3 ff ff ff ff ff ff ff ff` in a `uint64` slot.
- **Choice.** `non-shortest`, as the vector `uint64.refuse.non-shortest-wider-format` shows. `ff` (the same value in
  its shortest form) is `range`.

### S1a-7. Decimal arithmetic: clamping, zero, and which refusal wins

The vectors fix the preferred exponents and the refusals; these cases they do not cover:

- A result whose exponent is above 6111 is brought into range by adding zeros to the coefficient when it still fits
  34 digits (IEEE clamping, an exact change of datum, never of value); a result below -6176 drops zeros only when the
  coefficient ends in them, otherwise `range`.
- A zero result takes the preferred exponent, clamped into range, and is always positive zero. The same holds for a
  quantize or divide whose rounded value is zero (a rounded `-0.4` is `0`, not `-0`), because the wire folds a negative
  zero anyway.
- When a result is both above the largest value and needs more than 34 digits, `non-finite` wins
  (`add-overflow` in the vectors).
- `Compare` is by value; a negative zero and a positive zero compare equal. `OtDecimal.GetDatum` treats a negative zero
  as a datum (the BCL type can hold it) and the writers fold it.
- `Round` takes a negative digit count and then rounds to tens, hundreds and so on; a count that puts the exponent
  outside -6176..6111 is `range`.
- Conversions between decimal widths, to and from `System.Decimal`, and from integers keep the datum, a negative
  zero included. `System.Decimal` keeps its coefficient and scale, so `1.50m` converts to the datum (150, -2).

### S1a-8. `TimeSpan` cannot hold the whole `duration` range

- **Spec.** `duration` is an int64 count of microseconds; `slots.json` names `System.TimeSpan` for C#. A `TimeSpan`
  holds only about 29,000 years in either direction (int64 ticks of 100 ns), so the vector `duration.golden.max`
  (`9223372036854775807` microseconds) has no `TimeSpan`.
- **Choice.** The wire value is the `long`. `WireDuration.TryToTimeSpan` returns `range` for a count a `TimeSpan` cannot
  hold; the typed layer of a later slice decides whether a contract member is a `TimeSpan` (refusing such a count at
  read) or a `long`. **Question for the owner** if `TimeSpan` members must read the full range: it cannot be exact.
- The vector `duration.write-refuse.sub-microsecond-negative` (-999 ns) has no `TimeSpan` either (a tick is 100 ns), so
  the runner checks the nanosecond conversion (`WireDuration.TryFromNanoseconds`) for the two nanosecond vectors.

### S1a-9. Non-datum BID bits on write are `range`

- **Spec.** `slots.json` lists `non-finite` and `range` as decimal write refusals. A BCL decimal built from invalid
  bits (a coefficient of 10^p or more) is a value outside the kind.
- **Choice.** `range`. NaN and the infinities are `non-finite`.

### S1a-10. Float text filter: the grammar is a filter, the equality decides

- `number-text.md` section 3.3 gives `small-frac = "0." *5"0" *digit nzdigit`, which does not bound the leading zeros
  at five. The reader implements the grammar as written and then compares with the writer's text, so
  `0.0000001` is `non-canonical-text` either way. No reason code depends on the difference.

### S1a-11. `default(Decimal128)` is not the value zero

- The BCL decimal structs hold the BID bits, so `default(Decimal32/64/128)` is the datum `0E-101`, `0E-398` or
  `0E-6176` (all-zero bits), while `Decimal128.Zero` is `0E+0`. The writers carry the cohort faithfully (OT-WIRE-303),
  so a member that was never assigned is written as `0E-6176`. This is the BCL's choice, not one this slice can undo;
  the generator of a later slice should initialise decimal members with `Zero` or refuse default values (OT-WIRE-552:
  there are no default values on the wire).

## Gaps in the vectors found while testing

- **Few non-shortest vectors, none at the format boundaries.** The refusal vectors use `d0 05`, `cd 00 05`,
  `ce 00 00 00 05`, `cf 00 .. 05`, `d1 00 05`, `d2 7f ff ff ff` and `d3 ff .. ff`. None is the first value that the
  next-shorter format holds: `cc 7f`, `cd 00 ff`, `ce 00 00 ff ff`, `cf 00 00 00 00 ff ff ff ff`, `d0 e0`, `d1 ff 80`,
  `d2 ff ff 80 00` and `d3 ff ff ff ff 80 00 00 00`. A mutation that makes the reader accept `cc 7f` passes every
  vector. `IntegerCodecTests` covers them (every value near every boundary, in every format that can hold it); suggest
  adding them to `ieee.json`.
- **Cosmetic ids.** `decimal32.refuse.text.thirty-five-digits` and the `decimal64` twin hold 8 and 17 digits.
- **`wire.json` holds no numeric kind.** It has booleans, strings, bytes, uuids, dates, times, lists, maps and
  nullables (138 cases), all out of scope for this slice; the runner counts them per kind and reports them as
  out-of-scope.

## Implementation choices that are not spec questions

- **Floats of 16, 32 and 64 bits** take their shortest digits from the runtime's formatter and their value from the
  runtime's parser (correctly rounded). Both are checked against the spec algorithm written again with exact rationals:
  every finite binary16, 40,000 random binary32, 20,000 random binary64 and every power of two of binary64.
  Binary128 uses the big-integer search of `BinaryFloatText`, which also runs at 11, 24 and 53 bits in the tests
  against the runtime. If a future runtime changes its formatter, those tests fail.
- **Public length constants.** `JsonNumbers.MaxLength` is the one public constant (44). The per-kind bounds are
  internal constants, because the repository's naming rule (`SCREAMING_SNAKE` for const) and the `CA1707` rule of the
  `latest-all` analysis level cannot both hold on a public constant. No analyzer rule was relaxed.
- **`Binary128` can hold NaN and infinity bits** (it is the bits); the writers and readers refuse them, and `TryTo*`
  narrowing never converts them.
- **Spec lookup of the runner.** `OPENTRANSPORT_SPEC`, else the folder `OpenTransport` beside the repository root,
  searched upward from the root so that a worktree under `.worktrees` finds the sibling of the main checkout. A missing
  spec fails with every path tried.
- **Design lock `built`.** `DESIGN-LOCK.md` still says `built: false`; the guards named in it now exist
  (`VectorRunnerTests.EveryVectorPasses`, `EveryDecimalVectorPasses`, `NoConfigurationPointsTests.SerializationSurfaceHasNoOptions`;
  `PublishAotAndRun` is the AOT publish step). Flipping the flag is the owner's change record.
