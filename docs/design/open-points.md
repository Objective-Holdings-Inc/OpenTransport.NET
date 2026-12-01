# Open points of slices S1a and S1b

The S1a points come first, the S1b points follow under their own headings. Each point is a place where `OpenTransport` (the spec text, `slots.json` or the vectors) does not decide, or where this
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
  nullables; slice S1b runs every one of them (see the S1b points below).
- **Both gaps above were closed by the spec** (`bc417a9`): the boundary non-shortest vectors and the digit-count ids are
  in the vector files now.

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

## S1b: choices the spec leaves open

### S1b-1. The first fault in a JSON string decides, and an invalid escape is `syntax`

- **Spec.** OT-WIRE-022 refuses "every other escape" with `non-canonical-text` and a raw control character with
  `syntax`; OT-WIRE-014 and OT-WIRE-024 refuse invalid UTF-8 with `invalid-utf8`. Which wins when a string has two
  faults, and what `\x` or `\u12` is, is not said.
- **Choice.** The reader scans in text order and the first fault decides. An escape that RFC 8259 defines but
  OT-WIRE-022 does not write (`\/`, `\u0041`, `\u001F`, `\ud800`) is `non-canonical-text`; a backslash followed by a
  byte that is no JSON escape (`\x`), or `\u` without four hex digits, is `syntax` (it is not JSON); a text that ends
  inside an escape, inside a UTF-8 sequence or before its closing quote is `under-read`.
- **Why.** `non-canonical-text` means "valid, but not the one text"; `\x` is not valid. Covered by
  `StringAndBytesTests.JsonReaderJudgesBadEscapesAndTruncationInTextOrder`.

### S1b-2. A JSON map key that is not a string is `syntax`

- **Spec.** OT-WIRE-511 says a key of another kind is `wrong-type`; that is a MessagePack statement (`810101`, an
  integer key, is `wrong-type` and the vector says so).
- **Choice.** On JSON `{1:2}` is not JSON at all, so `syntax`. Nothing in the vectors covers it.

### S1b-3. A repeated key that is not adjacent is `unsorted-key`

- **Spec.** OT-WIRE-021 says a repeated key is `duplicate-key`, OT-WIRE-511 that keys out of order are
  `unsorted-key`. `a, b, a` is both.
- **Choice.** The reader keeps no set of the keys it has read (it allocates nothing), so it compares each key with the
  one before: equal is `duplicate-key`, lower is `unsorted-key`. `a, b, a` is therefore `unsorted-key`. Any map that
  passes the order check has no repeat. Covered by `ContainerTests.ARepeatedKeyThatIsNotAdjacentIsAnOrderFault`; a vector
  for it would settle the other reading.

### S1b-4. The order of header checks, and when depth is judged

- **Spec.** OT-WIRE-521 says the length is judged "after the header checks of OT-WIRE-011 and OT-WIRE-601"; OT-WIRE-600
  says a value deeper than 64 is refused "before it reads the 65th level's contents".
- **Choice.** A header is judged in this order: the token (`wrong-type`, `null-not-allowed`, `syntax`), a cut header
  (`under-read`), the shortest form (`non-shortest`), the count against the bytes left (`under-read`), then depth.
  On JSON the `[` or `{` of the 65th level is `depth` whether or not the container is empty.

### S1b-5. A cut JSON literal is `under-read`

- **Spec.** P17 leaves a truncated JSON text open (`under-read` or `syntax`).
- **Choice.** In the structural reader a text that ends while a literal or string is still a prefix of a valid one
  (`tru`, `nul`, `"abc`) is `under-read`; any byte that cannot continue it (`trux`, `nulx`) is `syntax`.
  `JsonNumbers.Parse*` takes a slice that is the whole value, so `tru` there stays `syntax` (S1a).
- **Superseded in S1c-json for a slot that does not take the token.** The spec then settled point P24 (OT-WIRE-007): a
  token that starts another kind of token is `wrong-type` at its first byte, `null-not-allowed` for one that starts
  `null`, whatever else is wrong inside it. `tru` and `trux` in a string, number or object slot are `wrong-type`,
  `nul` and `nulx` `null-not-allowed`; in a boolean or nullable slot (which takes the token) the choice above stands.
  No vector covers it; `StringAndBytesTests.JsonReaderJudgesBadEscapesAndTruncationInTextOrder` and
  `ObjectTests.TheFirstFaultInTheTextDecidesWhichRuleIsBroken` pin it.

### S1b-6. Escapes in the text of bytes, uuids, dates and times are `non-canonical-text`

- A JSON string that holds an escape where the kind's text allows none (`"QQ==\u0041"`, `"2026-11-15\n"`) is refused
  as `non-canonical-text` before the kind's grammar is looked at. A control character in it is `syntax` first, as
  in any string.

### S1b-7. Base64 strictness beyond P8

- OT-WIRE-403 lists unpadded text, the URL-safe alphabet, whitespace and non-zero unused bits. The strict decoder
  also refuses: padding anywhere but the last group, `x===` and `====`, and `xx=x` (all `non-canonical-text`).
  Every length that is not a multiple of 4 is `non-canonical-text`, an empty string is the empty byte array.

### S1b-8. Date and datetime fault order

- Text faults (the grammar, an offset of `+00:00`, a day that does not exist, year 0000) are
  `non-canonical-text`; only a well-formed text whose UTC instant leaves years 1 to 9999 is `range` (P7). A local year
  of 0000 is a text fault, not a range fault, as the vector `date.refuse.year-zero` shows for dates.
- The offset `+14:00` and `-14:00` are the only offsets of 14 hours; `+14:30` is refused. An offset's minutes are 00 to 59.

### S1b-9. API decisions the spec does not make

- **`EndContainer` is the caller's duty.** MessagePack counts, so the reader and writer cannot see the end of a
  container; the generated code calls `EndContainer()` after the last item. An unbalanced call throws
  `InvalidOperationException`, a negative count `ArgumentOutOfRangeException`, a null buffer `ArgumentNullException`.
- **A writer refuses what no reader would accept:** a depth over 64, an unpaired surrogate, a map key that is not in
  order (`duplicate-key`, `unsorted-key` on write), a sub-microsecond time. The map writer therefore takes the previous
  key; sorting a `Dictionary` is the generated code's job, with `MapKeyOrder.Compare`.
- **`JsonWriter.WriteNumber`** writes a canonical text that a `JsonNumbers` formatter made; it refuses (`syntax`) a text
  that is not made of the bytes of a number token, but does not judge it further.
- **`WireEnums`** takes the declared values as a span of the underlying integer type; it does not know the member names.
- **Duration** needs no new reader or writer: `ReadInt64`, `WriteInt64`, `JsonNumbers.ParseInt64` and `FormatInt64`
  already are the duration codec, and `WireDuration` holds the `TimeSpan` bridge with its `range` refusal (S1a-8).
- **A `string` read returns a `WireString`**, not a `string`: the caller decides whether to allocate (`ToString()`), copy
  or compare. For JSON bytes the read returns a `byte[]`, because base64 has to be decoded somewhere.

## S1b: spec findings

### S1b-F1. Design lock D18 says the first adopter's Dart code takes `DateOnly` and `TimeOnly` "as integers"

- **Text.** D18 (design lock v7): "the Dart regeneration of the date and time properties (DateOnly and TimeOnly as
  integers, TimeSpan as microsecond integers) ... the readers take the integer only and refuse every other form".
- **Conflict.** `date` and `time` are text on both wires (OT-WIRE-412, OT-WIRE-413, `slots.json`), and a reader refuses
  an integer there (OT-WIRE-414, the vectors `date.refuse.day-number-integer` and `time.refuse.tick-count-integer`).
  This implementation follows section 4 and the vectors. **Question for the owner:** is D18 about the Dart *field
  types* that hold these values (a day number inside the Dart type) and not about the wire form?

### S1b-F2. Spec and vector counts moved while the slice was built

- The slice was briefed with `ieee.json` 265 and `wire.json` 138 cases. The spec repository moved to `bc417a9` (1,197
  cases; non-shortest vectors at every integer and header edge, `ieee.json` 486, `wire.json` 152) while this slice
  was built. Everything passes at that head; `VectorRunnerTests.EveryFileRunsItsCountedCases` asserts at least those
  counts and that every case passed.

## S1b: gaps in the vectors found while testing

- **No JSON depth refusal.** `list.refuse.depth-65` is MessagePack only; 65 nested JSON arrays and 65 nested objects
  have no vector, and neither has depth on a `map` of either wire.
- **No vector for a cut text, `\x`, `\u12`, or a text with two faults** (S1b-1); none for a non-string JSON key
  (S1b-2) or a non-adjacent repeated key (S1b-3).
- **Base64** has no vector for `=` in the middle, for `xx=x`, or for a character outside the alphabet that is not
  `-` or `_`; **uuid** has none for a non-hex lowercase letter (`g`) or a wrong length.
- **Datetime** has no vector for the upper edge of the instant range (`9999-12-31T23:59:59.999999-00:01`), for the
  century leap rule (`1900-02-29`), or for `+14:30`.
- **Empty and special keys:** no map vector has the empty string as a key or a key with an escape.

## S1c-json: choices the spec leaves open

### S1c-1. An integral number beyond `int64` has a text no reader accepts

- **Spec.** OT-WIRE-540 lets a `json` number be any `binary64`; OT-WIRE-541 refuses a float that holds an integer within
  `int64` and reads a token without `.`, `e` or `E` as an integer (a value beyond `int64` is `range`). The canonical
  float text of an integral `binary64` with a magnitude from 2^63 up to 1e21 has no exponent and no point (`number-text.md`
  section 3.3: `100000000000000000000`, `123456789012345680000`). `slots.json` says the value set is "int64 integers and
  finite binary64 non-integral values".
- **The gap.** A writer that follows OT-WIRE-540 writes `123456789012345680000`, and every reader (the reference codec of
  `VectorGen` included) refuses it as an integer outside `int64` (`too-long`, `range`), so the value cannot round-trip.
  A value of 1e21 or more has an exponent in its text (`1e+21`) and is fine. No vector reaches the band.
- **Options.** (a) The writer refuses such a number with `range` (built). (b) The spec adds the band to the refusals of
  the `json` kind and says which reason. (c) The spec makes a reader accept digits beyond `int64` as a float, which makes
  `9223372036854775808` ambiguous.
- **Choice.** (a), with the test `JsonTreeTests.TheWriterRefusesWhatTheWireCannotCarry`. A flip changes
  `JsonWriter.WriteJsonValue` only.

### S1c-2. `integral-double` is unreachable on JSON

- **Spec.** P17 already says it: a JSON token that holds an integer-valued float is `non-canonical-text` (`1.0`) and `-0`
  is an integer token that is `non-canonical-text`. A canonical float text of a value that is an integer within `int64`
  has neither `.` nor `e`, so such a token is read as an integer.
- **Choice.** The reader does not test for it; only a writer refuses `integral-double` (zero of either sign included).

### S1c-3. An integer outside `int64` in a `json` tree: `range` or `too-long`

- **Spec.** OT-WIRE-541 says `range`; OT-WIRE-103 (and `number-text.md`) refuse a token longer than 20 bytes `too-long`
  before it is parsed.
- **Choice.** The integer text goes through `JsonNumbers.ParseInt64`, so `9223372036854775808` (19 digits) is `range` and
  `100000000000000000000` (21 digits) is `too-long`. No vector covers the JSON wire.

### S1c-4. A member name with an escape: which fault wins

- **Spec.** OT-WIRE-023: any escape in a member name is `escaped-name`, "even one that decodes to the expected name".
  OT-WIRE-027 says a malformed escape is `syntax` and a cut one `under-read`; OT-WIRE-007 says the first fault in the
  text decides. It does not say what an escape that is well-formed but not canonical (`\u0061`, `\/`, `\ud800`) is in a
  name, nor whether a fault after the first escape is judged.
- **Choice.** The first escape in a name that is well-formed JSON (any of the RFC 8259 escapes) is `escaped-name` and the
  rest of the name is not read; a malformed escape is `syntax`, a cut one `under-read`; a fault before the escape (a raw
  control character, invalid UTF-8) comes first. The reference codec of `VectorGen` does the same for a well-formed escape.
  The only vector is `\u0061lpha`.

### S1c-5. A name that is not a string, and a trailing comma

- **Spec.** OT-WIRE-512 says a key that is not a string is `syntax` on JSON for a `map`; OT-WIRE-526 does not repeat it
  for an object.
- **Choice.** The same: `{1:2}`, `{null:1}`, `{alpha:1}` and `{"alpha":1,}` are `syntax` (the text is not JSON), and a
  separator where a member should start (`{,}`) too.

### S1c-6. The tag of a union

- **Spec.** OT-WIRE-531 on JSON: a first key that is not `$type`, a missing `$type` and an undeclared case are `union-tag`.
  A `$type` whose value is not a string is not named (the MessagePack sentence "a tag of another kind" is `union-tag`).
- **Choice.** `$type` is a string slot, so OT-WIRE-002 and 007 apply: a number or array is `wrong-type`, `null` is
  `null-not-allowed` (the reference codec says `wrong-type` for `null`); the case id is read as a string, so an escape
  that OT-WIRE-022 does not write is `non-canonical-text`. An empty object `{}` is `union-tag`. A second `$type` after the
  tag is `unknown-member` (the case's own shape does not declare it).
- **A case id** has no syntax in the spec. `UnionShape` takes any non-empty well-formed string and the writer escapes it
  like any string; the generator may restrict ids to the wire-name pattern later without a change here.

### S1c-7. Diagnostics of the generator: which wins when a catalog has several faults

- **Spec.** OT-WIRE-523 lists `duplicate-order`, `negative-order`, `duplicate-member-name`; OT-WIRE-524
  `invalid-position`; OT-WIRE-527 `invalid-member-name`. Every vector has exactly one fault.
- **Choice.** `MemberOrder.Diagnose` (a test-project function, not the generator) checks in the order `negative-order`,
  `duplicate-order`, `duplicate-member-name`, `invalid-member-name`, `invalid-position`.
- **Redundancy.** "Names that differ only in the case of the first letter" are duplicates (OT-WIRE-523), but a name must
  start with a lowercase letter (OT-WIRE-527), so one of the two is an `invalid-member-name` anyway. `Diagnose` folds the
  first letter when it looks for a duplicate, so the pair `Alpha`, `alpha` is `duplicate-member-name`. No vector.

### S1c-8. Member names, shapes and positions are the generator's constants

- `ObjectShape` checks only that each name matches OT-WIRE-527 and none is repeated; it cannot check that the names are in
  the rank order of OT-WIRE-523 (it does not know levels or orders), so a generator that passes them in another order
  writes a text a conformant reader refuses. `MemberOrder` of the test project is the check that the runner makes against
  the fixture; the generator of S2 owns it for real types.

### S1c-9. API choices the spec does not make

- **`JsonNode`** is an own tree, not a `System.Text.Json` document, and `slots.json` names `JsonNode?` of `System.Text.Json`
  for C#: the tree is an own type in this library because the library has no serializer dependency (a test pins it) and
  the document type has options (number handling, depth, duplicate keys) that the wire forbids. **Question for the owner**
  if the C# column must stay `System.Text.Json.Nodes.JsonNode?`: a conversion to and from it is a few lines in a later
  package, and it would carry the options this library refuses.
- **`JsonKind`** names `WholeNumber`, `Text` and `Record` instead of `Integer`, `String` and `Object`, because the
  analyzer rule CA1720 (identifiers that contain a type name) is on for the whole repository and is not relaxed.
- **`JsonNode.TryFromObject`** sorts and refuses a repeat; a tree is always canonical, so a writer cannot meet an unsorted
  object. A caller that holds a `Dictionary` needs no sort of its own.
- **`ReadMemberName` takes the position** (and a shape) so that the generated code names the member it expects; the
  separator is tracked by the reader (a bit per level), so a union case's first member follows `$type` without the
  generated code counting.

## S1c-json: gaps in the vectors found while testing

- **No JSON vector for** an escape in a member name other than `\u0061`, a name that is not a string, a trailing comma, a
  `$type` that is not a string, `{}` as a union, or a second `$type`; the tests in `ObjectTests` cover them.
- **No vector for the integral band of S1c-1** (2^63 up to 1e21), for an integer outside `int64` on the JSON wire, or for
  `-0.0` in a tree.
- **The 47 `pending-owner` vectors** hold the JSON side of the object, generic and union goldens as well; they are not run,
  so the JSON side of those goldens is proven here only by the hand-written codecs of `GeneratedShapes.cs`, which do not
  use the vector texts. If the owner confirms that the JSON half of a `pending-owner` case is decided (D17), splitting the
  marker per wire in the vector format would let a runner count it.
- **`json.refuse.*` MessagePack vectors and the `json.golden` / `json.write-refuse` vectors** carry both wires in one
  case, so a runner without the MessagePack json tree can run only half of them (reported as `json-half`).

## S1c-json: spec findings

### S1c-F1. The S1b reader disagreed with OT-WIRE-007 and point P24

- `tru` in a string, number or object slot was `under-read` and `trux` `syntax`; the spec (OT-WIRE-007, first bullet, and
  P24) says `wrong-type` at the first byte, and `null-not-allowed` for a token that starts `null`. The reader is changed
  (S1b-5 above) and the two tests that pinned the older choice now pin the rule. `JsonNumbers.Parse*` takes the exact
  bytes of one number slot and still says `syntax` for `tru`; no number token reaches it.

### S1c-F2. Counts at the spec head used

- The spec repository was at `fe43dc9` (2026-11-30): `ieee.json` 488, `decimal.json` 180, `json-numbers.json` 170,
  `decimal-arith.json` 114, `wire.json` 269, `objects.json` 139 (47 marked `pending-owner`), `generator-diagnostics.json` 16.
