# Open points of slices S1a, S1b and S1c

The S1a points come first, the S1b and S1c points follow under their own headings. Each point is a place where `OpenTransport` (the spec text, `slots.json` or the vectors) does not decide, or where this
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
- **Quic checkout of the WebTransport binding.** The same shape: `OPENTRANSPORT_QUIC`, else a folder
  `OpenTransport.Quic` searched upward from the binding project. The pin and the replacement are in
  `docs/design/session-webtransport.md`.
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

### S1c-1. An integral number beyond `int64` has a text no reader accepts (resolved by OT-WIRE-542)

- **Resolved.** The spec settled point P25 as OT-WIRE-542: a writer refuses every whole `binary64` of magnitude 2^63 or
  more in a `json` tree with `range`, on both wires, the values from 1e21 up (text `1e+21`, which would read back) and the
  largest finite value included, so that the numbers of a tree are the same set on both wires. The order is non-finite,
  whole within `int64` (`integral-double`), whole beyond it (`range`). The first choice of this implementation refused
  only the band whose text has no `.`, `e` or `E` (2^63 up to just below 1e21); it is widened to the whole range and
  `JsonWriter.WriteJsonValue` no longer looks at the text. The vectors `json.write-refuse.integral-1e21-first-exponent-text`
  and `json.write-refuse.integral-largest-finite` hold the widened rule, and `JsonTreeTests.TheWriterRefusesWhatTheWireCannotCarry`
  covers both signs.
- **Readers: the P25 default did not hold (S1c).** The spec's default was that readers are unchanged, so a reader would
  accept `1e+21` and, on MessagePack, `cb` with a whole value of 2^63 or more, which no writer produces. S1c built the
  MessagePack reader and the property test of OT-WIRE-001 (whatever a reader accepts, the writer writes back byte for
  byte) failed on the first damaged float: the reader accepted what the writer refuses. Both readers now refuse such a
  value with `range`; see S1c-10 below.

### S1c-2. `integral-double` is unreachable on JSON

- **Spec.** P17 already says it: a JSON token that holds an integer-valued float is `non-canonical-text` (`1.0`) and `-0`
  is an integer token that is `non-canonical-text`. A canonical float text of a value that is an integer within `int64`
  has neither `.` nor `e`, so such a token is read as an integer.
- **Choice.** The reader does not test for it; only a writer refuses `integral-double` (zero of either sign included).

### S1c-3. An integer outside `int64` in a `json` tree: `range` or `too-long`

- **Spec.** OT-WIRE-541 says `range`, and (since P25) says that a token longer than 20 bytes (`100000000000000000000`) is
  `too-long` first, as OT-WIRE-103 (and `number-text.md`) refuse it before it is parsed.
- **Choice.** The integer text goes through `JsonNumbers.ParseInt64`, so `9223372036854775808` (19 digits) is `range` and
  `100000000000000000000` (21 digits) is `too-long`. The vectors `json.refuse.integer-*-json` hold both.

### S1c-4. A member name with an escape: which fault wins (resolved by OT-WIRE-023, P27)

- **Spec.** OT-WIRE-023 now says what this implementation had chosen: any escape OT-WIRE-027 admits in a member name
  (`\n`, `\"`, `\/`, every `\u` escape, `\ud800` included) is `escaped-name`, even one that decodes to the expected name;
  the first escape decides and nothing after it is judged; a malformed escape is `syntax`, a cut one `under-read`; a
  fault before the first escape (a raw control character, invalid UTF-8) comes first. The `$type` key is a member name.
- **Implementation.** No change was needed; the eight `ref.refuse.json-*escape*` vectors and `ObjectTests` hold it.

### S1c-5. A name that is not a string, and a trailing comma (resolved by OT-WIRE-020, 526, P27)

- **Spec.** OT-WIRE-526 and OT-WIRE-020 now say it: a token that is not a string where a member name begins (`{1:2}`,
  `{null:1}`, `{a:1}`) is `syntax`, and so is a trailing comma, at the byte after the comma (`[1,]`, `{"a":1,}`).
- **Implementation.** No change was needed; `ref.refuse.json-name-is-*`, `ref.refuse.json-trailing-comma`,
  `json.refuse.trailing-comma-*-json` and `json.refuse.name-is-*-json` hold it.

### S1c-6. The tag of a union (resolved by OT-WIRE-531, P26)

- **Spec.** OT-WIRE-531 now says it: a first key that is not `$type`, an absent `$type` (`{}` included) and a case id the
  union does not declare are `union-tag`; the value of `$type` is a `string` slot judged by OT-WIRE-007, so a number,
  `true`, an array or an object is `wrong-type` and `null` is `null-not-allowed`, never `union-tag`; a string that is no
  valid case id (`Square`, the empty string) names no declared case and is `union-tag`; a second `$type` is
  `unknown-member`.
- **Implementation.** The reader already did this; the case id is read as a string, so an escape that OT-WIRE-022 does
  not write is `non-canonical-text`. The vectors are the `union.refuse.json-*` cases.
- **A case id is a wire name (OT-WIRE-527, P26).** `UnionShape` takes only ids that match `^[a-z][A-Za-z0-9]*$`, as
  `ObjectShape` does for member names, and throws `ArgumentException` for any other (`Square`, `élan`, `a_b`, `1a`, the
  empty string): a defect of the generator, never of an input. The generator refuses such an id with `invalid-case-id`
  (five vectors of `generator-diagnostics.json`).

### S1c-7. Diagnostics of the generator: which wins when a catalog has several faults

- **Spec.** OT-WIRE-523 lists `duplicate-order`, `negative-order`, `duplicate-member-name`; OT-WIRE-524
  `invalid-position`; OT-WIRE-527 `invalid-member-name` and `invalid-case-id`. Every vector has exactly one fault.
- **Choice.** `MemberOrder.Diagnose` (a test-project function, not the generator) checks in the order `negative-order`,
  `duplicate-order`, `duplicate-member-name`, `invalid-member-name`, `invalid-case-id`, `invalid-position`. A type of
  `generator-diagnostics.json` is an object type (`members`) or a union (`entry`, `cases`; the schema allows only one
  of the two), and the runner hands the unions to `Diagnose` as their case ids.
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

- **The vectors added after the first S1c pass** (the spec at `0ba2b1b`: objects 179, generator diagnostics 21) cover an
  escape in a member name, a name that is not a string, a trailing comma, a `$type` that is not a string, `{}` as a
  union, a second `$type`, an integer outside `int64` on the JSON wire and the whole-number write refusals of
  OT-WIRE-542; every one of them ran here or was reported by id as `pending-owner` (at the time of S1c-json). Still without a vector:
  `-0.0` in a tree (a writer refuses it as `integral-double`; `JsonTreeTests` covers it).
- **Superseded by S1c.** The 62 `pending-owner` vectors and the `json-half` outcome of that pass are gone: the spec at
  `5d9716f` marks none, and every case of `objects.json` runs on both wires (S1c below).

## S1c-json: spec findings

### S1c-F1. The S1b reader disagreed with OT-WIRE-007 and point P24

- `tru` in a string, number or object slot was `under-read` and `trux` `syntax`; the spec (OT-WIRE-007, first bullet, and
  P24) says `wrong-type` at the first byte, and `null-not-allowed` for a token that starts `null`. The reader is changed
  (S1b-5 above) and the two tests that pinned the older choice now pin the rule. `JsonNumbers.Parse*` takes the exact
  bytes of one number slot and still says `syntax` for `tru`; no number token reaches it.

### S1c-F2. Counts at the spec head used

- The first S1c pass used the spec at `fe43dc9` (2026-11-30): `ieee.json` 488, `decimal.json` 180, `json-numbers.json` 170,
  `decimal-arith.json` 114, `wire.json` 269, `objects.json` 139 (47 marked `pending-owner`), `generator-diagnostics.json` 16.
- The spec at `0ba2b1b` (OT-WIRE-542, 541, 531, 527, 023, 020, 526) has `objects.json` 179 (62 marked `pending-owner`) and
  `generator-diagnostics.json` 21; the other files are unchanged.
- The spec at `5d9716f` (design lock D19, P15 approved) has the same counts and marks no case `pending-owner`.
- The spec at `85ec7c5` (OT-WIRE-542 binds readers, point P28) has `objects.json` 188; the other files are unchanged.

## S1c: choices the spec leaves open

The spec at `5d9716f` (design lock v9, D19). The MessagePack layout of objects, unions and `json` trees is built on
`MessagePackReader` and `MessagePackWriter` (`api-shape.md`, section S1c). All 188 cases of `objects.json` (spec `85ec7c5`) run on both
wires and pass; no case is `pending-owner`, `json-half` or out of scope.

### S1c-10. A reader refuses a whole number of 2^63 or more, on both wires (now spec: OT-WIRE-542, P25 reader flip)

- **Spec.** OT-WIRE-542 makes the writer refuse every whole `binary64` of magnitude 2^63 or more in a `json` tree
  (`range`), and says the numbers of a tree are "the same set on both wires: the `int64` integers and the finite binary64
  values that are not whole". The non-normative P25 default (`s0-open-points.md`) adds "readers are unchanged: a reader
  still accepts `1e+21` and a MessagePack float of 2^63 or more". OT-WIRE-001 says `write(read(bytes)) == bytes` holds for
  every accepted input.
- **Conflict.** The two cannot both hold: a reader that accepts `cb 43e0000000000000` returns a tree that the writer then
  refuses, so the accepted input has no written form. `ObjectFuzzTests.WhatTheObjectMessagePackReadersAcceptIsWhatTheWritersWrite`
  found it on the first damaged float (`cb 49e2ea4e6b2e2227`, about 1.4e19). The same is true on JSON for `1e+21`, which the
  JSON fuzz had not drawn yet.
- **Resolved by the spec (head `85ec7c5`).** The coordinator adopted this finding: OT-WIRE-542 now also binds readers, the
  P25 reader default is flipped, and `objects.json` holds nine more vectors (`json.refuse.whole-*`, 188 cases): `range`
  for each, except `cb c3e0000000000000` (-2^63), which is `integral-double`. All nine pass; `JsonNode.CheckNumber` already
  judged in the spec's order (non-finite, integral-double, range). What follows is the reasoning that led there.
- **Choice.** The reader refuses the same set the writer refuses, with the same reason: `JsonNode.CheckNumber` is the one
  judgement for both readers and both writers (non-finite, whole within `int64` is `integral-double`, whole beyond is
  `range`). On JSON this changes the reading of a token whose canonical text has an exponent and a whole value (`1e+21`
  and up) from accepted to `range`; the nine `json.refuse.whole-*` vectors and `JsonTreeTests` pin the refusals. The question to the owner is answered:
  the spec adopted this rule.

### S1c-11. The depth of an object or union array is judged before its length (spec point P28)

- **Spec.** OT-WIRE-521 says the length is judged "after the header checks of OT-WIRE-011 and OT-WIRE-601"; OT-WIRE-603 says
  the depth of a container is judged where it opens, after the header checks and before the contents. The two do not say
  which of the length and the depth wins when an array is both a wrong length and the 65th level.
- **Spec.** Written down as default in point P28 of `s0-open-points.md` (depth first), without a vector yet.
- **Choice.** Depth wins: `ReadObjectBegin` and `ReadUnionBegin` open the level with `ReadArrayHeader`, which judges the
  depth, and then compare the length. An empty union array at the 65th level is therefore `depth`, not `union-tag`. No
  vector; `ObjectMessagePackTests.TheDepthOfAnObjectIsJudgedBeforeItsLength` pins it.

### S1c-12. Which token a union tag may be, and what each other token is (spec point P28)

- **Spec.** OT-WIRE-531 says a reader refuses "an empty array, a tag of another kind, and a tag that names no declared case
  (`union-tag`)". The vector has a string tag (`union.refuse.string-tag`). On JSON the same rule says `$type: null` is
  `null-not-allowed` and never `union-tag`, so the two wires differ for nil.
- **Spec.** Point P28 records the same defaults (nil tag `union-tag`, other tokens as below, tag before length), without
  vectors yet; the question below is P28's "a nil union tag" line.
- **Choice.** On MessagePack every token that is not an integer is `union-tag` (a string, `c0`, a boolean, a float, an
  ext, a container), and so is a negative integer or one that names no case. The faults of the token's own bytes keep their
  reason (OT-WIRE-007): a cut tag is `under-read`, `c1` `syntax`, a tag not in its shortest form `non-shortest`. The tag is
  judged before the length of the case array, so `93 05 00 00` is `union-tag`. **Question for the spec:** is `c0` as a tag
  `union-tag` (as built, "another kind") or `null-not-allowed` (as `$type: null` on JSON)? Either is one line.

### S1c-13. API choices the spec does not make

- **`ObjectShape` is unchanged.** On MessagePack only `Count` is used; `ReadObjectBegin(shape)` and `WriteObjectBegin(shape)`
  take the shape so that the generated code names the type and the count cannot be mistyped. The array is closed with
  the existing `EndContainer()`.
- **`UnionShape` computes the tag.** The rank of each case id by UTF-8 bytes is computed once in the constructor; the
  index of a case is still its position in the ids as given, which is what JSON uses. A generator may give the ids in any
  order; the fixture's `tag` is checked against the rank by the runner (`WireKindCodecs.UnionCodec`).
- **`ReadUnionBegin` takes the case shapes.** The reader has to judge the length of the case array (1 plus the case's
  members) before any member is read, and it knows the case only after the tag. The span of `ObjectShape` (one per case,
  in the order of the ids) is therefore a parameter, `scoped` so that a collection expression can be passed; the writer
  takes the one shape of the case it writes. The alternative, keeping the count in the reader between two calls, would hide
  state across a call that the generated code can see.
- **The test interpreter holds no state of its own** for MessagePack: `ObjectElement`, `UnionElement` and `JsonTreeElement`
  gained the MessagePack methods, and `MsgPackSupported` and the `json-half` and `MsgPackPending` outcomes of the runner are
  deleted. The runner keeps one count for a case the file marks `pending-owner` (the schema still allows the marker) and the
  tests assert it is zero.
- **Test counts.** `EveryFileRunsItsCountedCases` now pins the exact count of every file of the pinned spec (ieee 488,
  decimal 180, json-numbers 170, decimal-arith 114, wire 269, objects 188 at spec `85ec7c5`) and that none has a pending-owner, out-of-scope or
  failed case. The earlier pin was a lower bound with the counts of an older spec; a new spec head needs a deliberate edit.

## S1c: gaps in the vectors found while testing

Everything below is covered by `ObjectMessagePackTests` and the property tests, and is reported for the spec to decide on
adding.

- **Union tags other than a string.** The only tag refusal vectors are a string (`92 a6 ...`) and an undeclared integer.
  Missing: `c0`, a negative integer, a float, an ext, `c1`, a cut tag, a tag not in its shortest form (`cc 00`), and the
  tag judged before the length of the case array (S1c-12).
- **A union with more than 128 cases** (the tag in the uint 8 format `cc 80`), and a union whose ids are not given in tag
  order. Both fixture unions have two cases whose ids are in rank order.
- **Depth against length** of an object or union array at the 65th level (S1c-11), and an empty union array at the 65th level.
- **Whole floats of 2^63 or more on read** now have vectors (`json.refuse.whole-*`, spec `85ec7c5`). Still without one: `-0.0` as `cb 8000000000000000` in a tree; `float 32` (`ca`) and an ext in a tree (only `bin` has a vector).
- **A `map` key in a tree that is `c0` or an integer** (`wrong-type` and `null-not-allowed` by OT-WIRE-512); the vectors
  have repeated and unsorted keys only.
- **A swapped pair of members of one kind** (`Pair2`) has a golden but no refusal, because the layout cannot see it; the
  layout note names this cost, and a vector that states it as accepted would make it a decision.

## S1c: measured

Release, `tests/Benchmarks`, a shared 32-core machine at load 4 to 9 (other agents), best of three alternating runs of
five rounds of 200,000 operations. Before is `main` at `8f91ff8` (JSON only), after is this slice. The JSON rows are
unchanged within the noise of the machine, except the first row (see the note below the table); the MessagePack rows
did not exist before.

| Operation | before ns/op | after ns/op | bytes/op before | bytes/op after |
| --- | ---: | ---: | ---: | ---: |
| 5 members, write, JSON | 228 | 256 | 0 | 0 |
| 5 members, read, JSON | 258 | 252 | 96 | 96 |
| 20 members, write, JSON | 688 | 701 | 0 | 0 |
| 20 members, read, JSON | 696 | 682 | 472 | 472 |
| 15 `int8` members, write, JSON | 383 | 380 | 0 | 0 |
| 15 `int8` members, read into instance, JSON | 270 | 269 | 0 | 0 |
| union circle, write, JSON | 93 | 98 | 0 | 0 |
| union circle, read, JSON | 164 | 155 | 56 | 56 |
| union square, write, JSON | 61 | 61 | 0 | 0 |
| union square, read, JSON | 58 | 54 | 24 | 24 |
| `json` tree of 131 nodes, write, JSON | 7,357 | 7,380 | 0 | 0 |
| `json` tree of 131 nodes, read, JSON | 11,922 | 11,773 | 17,032 | 17,032 |
| object refused for an extra member, read, JSON | 267 | 267 | 48 | 48 |
| 5 members, write, MessagePack | - | 37 | - | 0 |
| 5 members, read, MessagePack | - | 67 | - | 96 |
| 20 members, write, MessagePack | - | 156 | - | 0 |
| 20 members, read, MessagePack | - | 261 | - | 472 |
| 15 `int8` members, write, MessagePack | - | 78 | - | 0 |
| 15 `int8` members, read into instance, MessagePack | - | 40 | - | 0 |
| union circle, write, MessagePack | - | 50 | - | 0 |
| union circle, read, MessagePack | - | 68 | - | 56 |
| union square, write, MessagePack | - | 39 | - | 0 |
| union square, read, MessagePack | - | 42 | - | 24 |
| `json` tree of 131 nodes, write, MessagePack | - | 3,107 | - | 0 |
| `json` tree of 131 nodes, read, MessagePack | - | 5,638 | - | 10,304 |
| object refused for an extra item, read, MessagePack | - | 10 | - | 0 |

MessagePack objects write 4.5 to 7 times faster than JSON (the tree 2.4 times) and read 2.6 to 6.7 times faster, in 12 to
41 percent of the bytes (`Flat5` 11 bytes against 56, the 20-member object 105 against 258, `Wide15` 19 against 141, the
circle 5 against 41). Both wires still allocate only the values a read returns, and the MessagePack read of text members
is bounded by the one `string` each makes.

The 5-member JSON write read 256 ns after against 228 before in every alternating run (four runs each), on code that this
slice did not touch. With `DOTNET_TieredPGO=0` the two binaries measure 352.0 and 350.5 ns (and 1,057 and 1,044 ns for the
20-member write; a second pair 352.3 against 352.3 and 1,093 against 1,075), so the difference is the inlining that
dynamic profile-guided optimisation chose for a harness with more methods, not a change of the JSON writer.

## S2-R1. The generator core also returns the walk result (request of the OpenEndpoints owner, 2026-12-01)

**Superseded (2026-12-31).** The owner decided that OpenEndpoints gets no tie to OpenTransport (recorded in `CHANGELOG.md`, entry "OpenEndpoints leaves the release train"). This request is kept as written; it no longer binds this repository.

For S2 (on hold): `OpenTransport.Serialization.Generator.Core` takes `IEnumerable<ITypeSymbol> roots` and also returns,
per root, the slot-kind tree it walked, so a second consumer (the OpenEndpoints OpenAPI schema writer) reuses the
same walk instead of walking twice. Agreed in principle; decide the shape of the public model when S2 starts. REST
DTOs need no catalog entry (JSON codec only); the read entry is `Read(ReadOnlySequence<byte>)` and the write entry
takes an `IBufferWriter<byte>`. The consumer pins `OpenTransport` main at `85ec7c5` for `spec/slots.json`.

## ST1: uuid map keys (spec `OpenTransport` lock 11, D20 and D21)

Evidence at spec `wp/st1-strong-types`: `wire.json` 314 and `objects.json` 192 of their cases pass, `generator-diagnostics.json` 30 of
30 are judged as the file says, `tests/AotSmoke` is published with `PublishAot` and prints "all checks passed" (native binary).

- **ST1-1, the key API takes the previous key, as the string one does.** `ReadMapUuidKey(index, previous, out key)` and
  `WriteMapUuidKey(index, previous, key)` on the readers and writers: the caller holds the previous `Guid`, nothing is kept
  in the reader or writer, and nothing allocates. A key is judged as a uuid is (`ReadUuid`), then against the previous key:
  equal is `duplicate-key`, lower is `unsorted-key`; a refused key writes nothing. JSON judges the order before the colon.
- **ST1-2, `WireUuid.Compare`.** Compares by the 16 big-endian bytes, unsigned from the first, which is also the order of the
  canonical texts (OT-WIRE-513). On .NET `Guid.CompareTo` gives the same order for a `Guid` built with `bigEndian: true`
  (checked on 200,000 random pairs, none differ), but the rule is the bytes, so the library does not depend on how
  `Guid` compares its fields. A byte above `0x7f` sorts after one below it (vectors on both wires).
- **ST1-3, `Guid` is the one type.** The runtime already held `System.Guid` for the `uuid` kind; nothing about the single-value
  API changes. Generated clients (slice S2) hold `IReadOnlyDictionary<Guid, V>`; this slice adds the codecs they call.
- **ST1-4, the test interpreter.** `UuidMapElement` reads and writes `map<uuid,V>` slots (entries are `KeyValuePair<Guid, object>`),
  the fuzz test of `WireFuzzTests` covers `map<uuid,int32>` and `map<uuid,string>` on both wires, and `MemberOrder.Diagnose` judges
  `invalid-map-key`. The files of slice S2 were not touched; the shared test files this change edits (`WireKindCodecs.cs`,
  `MemberOrder.cs`, `DiagnosticsRunner.cs`, `FixtureCatalog.cs`, `VectorRunnerTests.cs`, `WireFuzzTests.cs`) are small additions.

## S2: choices the spec and the brief leave open

The design is `generator.md`. Each point has a recommended default that is built in; a different answer is a small
edit named in the point.

### S2-Q1. A refusal is a `WireReason` value, not an exception

- **Question.** OpenEndpoints asked for `Read(ReadOnlySequence<byte>)` and `Write(T, IBufferWriter<byte>)`;
  `api-shape.md` once said that a later slice would throw a single `WireException`; it now says the generated entry points return the reason.
- **Default (built).** `Write(T value, IBufferWriter<byte> output)` and `Read(ReadOnlySequence<byte> input, out T value)`
  return a `WireReason`, as the runtime does: a server that is flooded with bad bodies pays no exception. A caller that
  wants an exception writes it once at its outermost layer. A read leaves `value` at its default on a refusal.
- **If flipped.** The generated entry points throw one `WireException(WireReason)`; the building blocks stay as they are.

### S2-Q2. `byte[]` stays the one array a contract keeps

- **Question.** The owner (2026-12-01): DTOs are immutable, collections are `IReadOnly*`. `bytes` is `byte[]` in
  `slots.json`, and `ReadOnlyMemory<byte>` is on the owner's banned list (`OTS0013`).
- **Default (built).** `byte[]` is allowed as `bytes`; every other array is `OTS0023`. A generated read returns a fresh
  `byte[]` that nothing else holds.
- **If flipped.** The spec adds `ReadOnlyMemory<byte>` as a second C# type of `bytes` (no wire change) and the
  generator accepts it; one more row of the walk.

### S2-Q3. A null in a non-nullable slot

- **Default (built).** A writer refuses it (`null-not-allowed`, OT-WIRE-551 and the vector
  `ref.write-refuse.null-in-non-nullable`) before it writes the object; a reference-typed non-nullable member is
  checked where it is written, so a value that lies about its annotations cannot reach the wire.

### S2-Q4. How a value is constructed

- **Default (built).** A parameterless accessible constructor and `init` accessors (an object initializer), else the
  one accessible constructor whose parameters name data members (the primary constructor of a positional record),
  with the remaining members through `init`. A contract with neither is `OTS0025`.

### S2-Q5. Spec gaps found while building S2

- `generator-diagnostics.json` pins catalog code names, not message texts; the `OTS` ids and messages are this
  repository's. The spec could pin the code names as the leading token of a message.
- `slots.json` lists `T[]`, `List<T>` and `Dictionary<string, V>` as C# types of `list` and `map`; the owner's immutability
  rule (2026-12-01) makes them `OTS0023` in this generator. The column could name the read-only forms only.

### S2-Q6. Roots that are not contract types: `[WireRoots]`

- **Question.** The brief says the analyzer's roots are every `[DataContract]` type. A codec for `IReadOnlyList<Dto>`, `Page<int>`
  or a nullable enum has no contract type to start from, and `typeof(...)` cannot carry a nullable reference type.
- **Default (built).** OpenEndpoints does not need this: it calls Core with its own roots. The generator adds an internal `WireRootsAttribute` to the compilation (post-initialization source, so the
  runtime package has no attribute and `NoConfigurationPointsTests` holds). The type of every parameter and of the return value of a
  method marked `[WireRoots]` is a root, which is also how the operations of a hub will name theirs. It changes no wire form.
- **Superseded (2026-12-31).** The owner decided that OpenEndpoints gets no tie to OpenTransport (recorded in `CHANGELOG.md`, entry "OpenEndpoints leaves the release train"). The OpenEndpoints sentence above is kept as written and no longer binds this repository.
- **If flipped.** Delete the attribute source and the second pipeline of `SerializationGenerator`; the vector tests then need another way
  to ask for the codecs of the non-contract slots of `objects.json`.

### S2-Q7. A hierarchy base is abstract; a union is an abstract record with `[KnownType]` cases

- **Default (built).** A base of a hierarchy must be `abstract` (or the type is `OTS0015`, so no subclass hides behind a declared
  type); an abstract record with `[KnownType]` cases is a union, whose case ids are the case type names with the first character
  lowered; an abstract record without cases is only a base and is no root. The members of the union base belong to every case.

### S2-Q8. The generator is not incremental below the compilation

- **Default (built).** The pipeline combines the compilation with the collected roots, so Core reruns when the compilation changes.
  A walk model of symbols is not equatable; a value model, which makes edits cheap in an IDE, is slice S3.

### S2-Q9. Uuid keys and sets (spec lock 11, points P29 and P30)

- **Built.** `IReadOnlyDictionary<Guid, V>` is a `uuid`-keyed map: keys sorted with `WireUuid.Compare`, written with
  `WriteMapUuidKey` and read with `ReadMapUuidKey` on both wires. Any other key kind is `OTS0026` (`invalid-map-key`, OT-WIRE-514),
  wherever the map occurs (member, list element, map value, closed generic). `IReadOnlySet<T>` has no wire kind (P30): it is
  `OTS0013` with `IReadOnlyList<T>` named.

### S2-Q10. Equality of a DTO with a collection

- OT-WIRE-408 asks that a generated DTO compare its collection members by their items. The contracts of S2 are written by the
  user; a `record` compares an `IReadOnlyList<T>` member by reference unless the user overrides `Equals`. The generator cannot
  change that for a type it does not write; the generated clients of S7 can, and should.

## S2: what was built and measured

Spec `OpenTransport` at `2d81d3a` (lock 11; the S7 work runs against spec `4a4a000`); runtime of `OpenTransport.NET` at `d093071` (ST1) merged.

### Proof counts

| Proof | Result |
| --- | --- |
| `objects.json` through the generated codecs, both wires | 192 of 192 passed, 0 failed (enum 7, flags 6, generic 7, json 79, nullable 8, ref 59, union 26) |
| generated against the interpreter (the oracle) | the same outcome for every one of the 192 cases (the reason of a refusal, the bytes of a golden, the reasons of both writers for a write refusal) |
| `generator-diagnostics.json`, Core `MemberOrdering` | 22 of 30 cases (the 8 `invalid-map-key` cases are judged on type expressions, by the walk) |
| `generator-diagnostics.json`, Roslyn generator driver | 23 cases, as C# contracts built from the catalog; 7 are catalog-only (a name no C# identifier spells: `1a`, the empty case id, an upper-case first letter; and the two `invalid-position` cases, which a generator cannot raise because it computes every position) |
| other vector files (runtime, S1, unchanged) | ieee 488, decimal 180, json-numbers 170, decimal-arith 114, wire 314, all passed |
| `OpenTransport.Serialization.Tests` | 162 tests, 0 failed (136 of the runtime, S1 and ST1, 26 of the generated codecs and the number members) |
| `OpenTransport.Serialization.Generator.Tests` | 38 tests, 0 failed (every OTS id fires on a source and its message is asserted to the letter, none fires on the contract written right, the 30 vector cases, the review round 1 blockers, the two packages) |
| Native AOT | `tests/AotSmoke` published with `PublishAot` (linux-x64, 0 warnings, 1.9 MB), prints `AotSmoke: all checks passed`; it runs the generated codecs of `AotContracts.cs`: an object, a union, a closed generic, an enum, lists, maps (string and uuid keys), a duration, a decimal, read-only collections, a multi-segment sequence |

### Allocation (Debug, 2,000 rounds, after warm-up; `GeneratedAllocationTests`)

| Operation | Bytes per operation |
| --- | ---: |
| write of `Flat5`, `Wide15`, a union case, `Holder` (a list of objects), a `json` tree; JSON and MessagePack | 0 |
| a refused write (a null in a non-nullable slot) | 0 |
| read of `Flat5`, JSON and MessagePack (the object 48, two strings 24 each) | 96, the same as the hand-written shape of S1c |
| read of `Wide15`, MessagePack (the object only) | 32 |
| read of `Holder` (three `Flat5` objects, two in a list), JSON / MessagePack | 368 / 352 (a list read grows lazily on both wires, see B1) |

The read-only backing of a list or map (the owner, 2026-12-01), measured on a two-item list and a two-entry map with the object kept
alive: the array of items 40 bytes, a `ReadOnlyCollection<T>` over it +24, a boxed `ImmutableArray<T>` +24, a `List<T>` copy +72;
a `Dictionary` wrapped in a `ReadOnlyDictionary` +40, a `FrozenDictionary` copy 176. The generated read uses `ReadOnlyCollection<T>`
over the array (MessagePack, the count is known) or over the `List<T>` (JSON, it is not) and `ReadOnlyDictionary<K, V>` over the
`Dictionary<K, V>`: one small wrapper, no copy of the items, no `ImmutableArray` box, and not `FrozenDictionary`, whose construction copies
and hashes every entry on the hot path. All are in the base library, AOT and trim clean. `AGeneratedReadHasNoMutableCollection` casts
a read value to `IList<T>`, `System.Collections.IList` and `IDictionary<K, V>` and calls `Add`, the indexer, `Clear` and `Remove`:
every route throws `NotSupportedException`, and the value is neither a `List<T>`, an array nor a `Dictionary<,>`.

### Benchmarks, S1c rows before and after

Release, `tests/Benchmarks`, a shared 32-core machine at load 10 to 20 (other agents), the best of three runs of five rounds of
200,000 operations; each row runs the hand-written codec of S1c (before) and the generated codec (after) in alternation. The last
column is one run with `DOTNET_TieredPGO=0`, which removes the profile-guided inlining that the earlier notes of S1c named as the cause
of differences between two builds of the same code. The generator checks first that both write the same bytes.

| Operation | before ns/op | after ns/op | before B/op | after B/op | PGO off before / after ns |
| --- | ---: | ---: | ---: | ---: | ---: |
| 5 members, write | 233 | 211 | 0 | 0 | 348 / 356 |
| 5 members, read | 251 | 248 | 96 | 96 | 417 / 412 |
| 20 members, write | 700 | 704 | 0 | 0 | 1,064 / 1,074 |
| 20 members, read | 772 | 886 | 472 | 376 | 1,082 / 1,007 |
| 15 int8 members, write | 458 | 478 | 0 | 0 | 746 / 732 |
| 15 int8 members, read (after: a new record) | 274 | 416 | 0 | 32 | 621 / 551 |
| union circle, write | 104 | 106 | 0 | 0 | 171 / 166 |
| union circle, read | 97 | 85 | 56 | 56 | 161 / 160 |
| union square, write | 74 | 66 | 0 | 0 | 112 / 113 |
| union square, read | 74 | 53 | 24 | 24 | 98 / 106 |
| `json` tree of 131 nodes, write | 7,395 | 7,389 | 0 | 0 | 12,719 / 12,809 |
| `json` tree of 131 nodes, read | 12,505 | 12,576 | 17,032 | 17,032 | 17,557 / 17,152 |
| object refused (unknown member) | 272 | 264 | 48 | 48 | 421 / 407 |
| msgpack 5 members, write | 37 | 37 | 0 | 0 | 94 / 98 |
| msgpack 5 members, read | 70 | 69 | 96 | 96 | 119 / 120 |
| msgpack 20 members, write | 157 | 201 | 0 | 0 | 299 / 306 |
| msgpack 20 members, read | 290 | 285 | 472 | 376 | 383 / 362 |
| msgpack 15 int8 members, write | 77 | 84 | 0 | 0 | 139 / 155 |
| msgpack 15 int8 members, read (after: a new record) | 39 | 63 | 0 | 32 | 59 / 78 |
| msgpack union circle, write | 51 | 55 | 0 | 0 | 79 / 59 |
| msgpack union circle, read | 48 | 48 | 56 | 56 | 68 / 71 |
| msgpack union square, write | 49 | 62 | 0 | 0 | 37 / 33 |
| msgpack union square, read | 22 | 28 | 24 | 24 | 27 / 37 |
| msgpack `json` tree of 131 nodes, write | 3,247 | 3,288 | 0 | 0 | 6,786 / 6,750 |
| msgpack `json` tree of 131 nodes, read | 5,886 | 5,866 | 10,304 | 10,304 | 8,864 / 9,039 |
| msgpack object refused (extra item) | 10 | 11 | 0 | 0 | 12 / 13 |

The generated code writes the same bytes and allocates the same bytes as the hand-written shapes (the 20-member read allocates less: the
members are fields, not arrays). Where the default run differs by more than the noise (the MessagePack 20-member write, 157 against
201, and the 15-member read, whose after row allocates the record that the hand-written row reuses), the run without dynamic PGO gives
299 against 306: the generated code is straight-line calls, the hand-written code a loop, and PGO inlines the loop better. A reader
that can reuse an instance is not what a record DTO offers; the allocation is the price of immutability.

### Deviations from the brief

- Refusals are returned (`WireReason`), not thrown (S2-Q1).
- The diagnostics file pins code names, not message texts; the ids and texts are this repository's (`docs/diagnostics.md`).
- The `OTS` analyzer is the generator's own diagnostics, not a second analyzer project (one walk).
- `TimeSpan` is the `duration` kind (point P21), not banned; `DateTime` and the rest of the owner's list are `OTS0013`; a C# `decimal` is the `decimal128` slot (OpenTransport.NET-archive#180).
- The vector `ref.write-refuse.null-in-non-nullable` states a null in an `int32` member, which C# cannot hold; the test runs the
  typed equivalent, a null in a non-nullable `string` member, and the interpreter runs the vector as written.
- The hand-written shapes of S1c moved to the namespace `OpenTransport.Serialization.Tests.HandWritten` (`HandWrittenShapes.cs`): they
  are the before of the benchmarks and the oracle of the allocation tests, and their names would clash with the contracts.

### Spec gaps found

- `generator-diagnostics.json` has no message texts (above), and no case for the immutability rules (OT-WIRE-408), which are tests of
  each generator by `generator-requirements.md`: `OTS0022` to `OTS0025` are this repository's.
- `slots.json` lists `T[]`, `List<T>` and `Dictionary<string, V>` among the C# types of `list` and `map`; OT-WIRE-408 and the owner's rule
  make them refused (`OTS0023`). The column should name the read-only forms only.
- `ref.write-refuse.null-in-non-nullable` is not expressible in a typed language (above); a vector on a `string` member would be.

## S2: review round 1 (quality and design and security), what changed

Ledgers: `reviews/s2-quality.md` and `reviews/s2-opus.md` of the coordination notes. Each blocker has a test that failed before the fix.

| Finding | Fix | Test |
| --- | --- | --- |
| B1, a claimed count is storage (256 times the body) | a MessagePack list or map starts at 256 entries at most and grows as items are read; the runtime `json` tree arrays grow by doubling up to the claim | `HostileInputTests`: a 256 KiB body of nested `91 dd <u32>` allocates under 16 times its size for a list, a map, a json array and a json object; a 5000-item list still reads |
| B2, `Page<string>` and `Page<string?>` shared a codec | the walk caches by identity, the full name with the nullable annotations of type arguments | `Round2Tests.PageOfStringAndPageOfNullableStringAreTwoCodecsInEitherOrder`: refuses and accepts null as its type says, in both declaration orders, 0 warnings |
| B3, class names collided and `AddSource` threw | names are readable, and a name shared by two identities gets a hash suffix of the identity; `Mangle` tells list from collection and string from uuid keys; the entry never throws: a failure is `OTS0027` | four collision cases, two roots of one DTO, and a null root |
| B4, a recursive union generated nothing | a union is registered before its cases are walked; a failed walk without a diagnostic is itself `OTS0027` | `ARecursiveUnionGeneratesAndRoundTrips` (`Add(Lit, Add(Lit, Lit))`, both wires, 65 levels refused), a union reached through an object in both orders |
| B5, code that did not compile | keyword names escaped; constructor parameters bound by name and type, recorded in the model; private, protected and file-local types, and a getter that is not accessible, are diagnostics; a required member is always set in the initializer; every library name is aliased inside the namespace or written with `global::`; the member lookup of a negative order uses the member index | one test each, 0 warnings, and a user type named `Array`, `Guid`, `List` and `WireReason` |
| B6, generated internal types collided under `InternalsVisibleTo` | every generated type is `[EmbeddedAttribute]`; the number helpers moved into the runtime (`JsonWriter.WriteInt32`, `JsonReader.ReadBinary64`, ...), no discarded reason | `TwoAssembliesWithInternalsVisibleToBothUseTheGeneratorWithoutAWarning`, `JsonNumberMemberTests` |
| B7, the rented copy of the body went back to the pool uncleared | `Return(rented, clearArray: true)` on every path | `TheRentedCopyOfAMultiSegmentBodyIsClearedBeforeItGoesBackToThePool`, valid and refused body |
| Package layout | the runtime package carries no analyzer; `OpenTransport.Serialization.Generator` is an analyzer-only package; one generator per compilation | `PackageTests` packs both and builds a consumer from the nupkgs |
| N2, `OTS0021` could never fire | retired; `invalid-position` stays catalog-only and is judged by `MemberOrdering.PositionsAgree` | `VectorDiagnosticsTests` |
| N5, N8 | `ISerializable`, `IXmlSerializable` and `string?` map keys are diagnostics; `MessageTests` asserts the exact text of every message, and `IReadOnlySet<T>` (P30) is `OTS0013` | |

Not done in this round, for the owner thread to file as issues: the writers trust `Count` against what enumeration yields; the pipeline
holds symbols (S2-Q8); a non-ASCII first character can fold to an ASCII wire name; a hard check against the 16 MiB ceiling in the
sequence entry point; one stack frame per object grows with its member count; reference equality of collections in user records
(S2-Q10); `byte[]` (S2-Q2); `[WireRoots]` is used only by tests and benchmarks.

## S7: choices the spec and the brief leave open (C# contract types from a catalog)

The design is `client-generator.md`. Each point has a recommended default that is built in; a different answer is a small
edit named in the point.

### S7-Q1. The config file is JSON

- **Question.** The brief allows JSON or YAML "without new heavy dependencies".
- **Default (built).** JSON, read by the strict reader that reads the catalog (no duplicate or unknown key). The SDK
  needs no package for it, and a YAML reader would be the only dependency of the tool.
- **If flipped.** A YAML reader adds a package and a second reader that must refuse duplicate keys.

### S7-Q2. Every member is `required`, a nullable one included (settled by the spec: `generator-requirements.md`, spec `4a4a000`)

- **Question.** The generator requirements said "a member the catalog requires is `required`"; the catalog has no
  optional member (OT-WIRE-551, 552), only nullable ones. The spec now says every member is `required`, a nullable one included.
- **Built.** `required` on every property, so a value cannot be built without saying each member
  (`required int? Zoom`). The fixture contracts of S2 leave a nullable member unrequired; both pass S2.
- **If flipped.** A nullable member is a plain `init` property that defaults to null.

### S7-Q3. `nullable<T>` of a bare type parameter: the format refuses it (decided, round 1 B5)

- **Question.** `Box<T>` with a member `nullable<T>` has no C# form that keeps the null for a value-type argument: `T?`
  of an unconstrained `T` is `int` in `Box<int>`. The base catalog of `refusals.json` declares `Slot<T> { value: nullable<T> }`.
- **Decision (the owner, round 1), landed in the spec.** The format refuses it (`nullable-type-parameter`, OT-CAT-055 of spec
  `4a4a000`, with its vectors; the base catalogs of `refusals.json` no longer have it). The catalog reader reports it at the
  pointer of the type expression, and the message says to declare the member as `T` and close the
  template with `nullable<...>` (`Box<nullable<int32>>` is `Box<int?>`). `nullable<list<T>>` and `nullable<Chain<T>>` stay valid.
- **Test.** `GenericArgumentTests` for every place it can occur; a base catalog of `refusals.json` now generates and passes S2.

### S7-Q4. A closed use may not take a collection as a type argument (decided, round 1 B3)

- **Question.** A generic record cannot know that its `T` is a list or a map, so it could neither own nor compare by items a
  `Page<list<uuid>>`.
- **Decision (the owner, round 1), landed in the spec.** The format refuses it (`generic-argument-is-collection`, OT-CAT-054 of
  spec `4a4a000`): a list, a map, `bytes` or a nullable of one, in a member type, a `parent` and every other place a closed use is
  written. The by-reference limit of the first design no longer exists. The rich catalog of the spec was changed to wrap the list
  (`Page<IdList>`), and the E2E project builds it directly (no copy).

### S7-Q5. A `json` member compares by value (decided, round 1 B3)

- **Decision.** `OpenTransport.Serialization.JsonNode` is immutable (its members are copied on construction), so it has value
  equality in the runtime (`Equals`, `GetHashCode`, iterative, PublicAPI updated, tests in `JsonNodeEqualityTests`). The
  generated code uses the default comparer and needed no change.

### S7-Q11. A generated DTO owns its collections (decided, round 1 B3; OT-WIRE-408, D21)

- **Decision.** The `init` accessor of every list, map and `bytes` member (also nullable, also nested) copies what it is given
  into a read-only backing: a `ReadOnlyCollection<T>` over a private array, a `ReadOnlyDictionary<K, V>` over a private
  `Dictionary<K, V>` with the default comparer, a cloned `byte[]`; nested collections are copied by the emitter, which knows the
  static type. A value built by hand never aliases the caller's collection, a cast to `IList<T>` or `IDictionary<K, V>` throws
  `NotSupportedException`, and equality and the hash code cannot change after construction. Equality of maps is by key set and
  values (order does not matter, the hash is a sum) and symmetric because every map has the generator's comparer. It costs one
  copy on the S2 read path (S2 builds through the `init` accessors).
- **The one exception** is `byte[]`: the getter returns the private array (S2-Q2 keeps `byte[]` as the one array a contract
  has), so a caller that writes into `dto.Bytes[0]` changes the value and its hash. The `init` accessor still clones what it is
  given. A `ReadOnlyMemory<byte>` form would close it (S2-Q2 flipped).

### S7-Q6. A catalog with services is refused unless services are ignored (closed, S7b)

- **Question.** About a third of the findings of `refusals.json` are the semantic rules of services (OT-CAT-060 to 080,
  091 to 094). `generator-requirements.md` says a generator reports the codes of that file.
- **Decision (the owner, 2026-12-04).** The client generator consumes a catalog that has services: it validates
  OT-CAT-060 to 080 and 091 to 094 (the same semantic rules as `tools/CatalogCheck`) and writes typed hub stubs,
  a dispatcher, record hubs and session clients. `"services": "ignored"` (option `--services ignored`) still generates
  only the types. The S2b catalog writer stays types-only (`"services": []`).
- **Test.** `RefusalTests` asserts every case of `refusals.json` (327) is refused with exactly its findings on the
  default path. Goldens and a Roslyn compile cover each call shape. The Notes sample is generated from
  `samples/Notes/catalog.json`.

### S7-Q7. Members are written in position order

- **Question.** The catalog lists a type's members "in any order".
- **Default (built).** The generated record lists its own members in position order (the wire order), so two catalogs that
  differ only in the order of the `members` array give identical output.

### S7-Q8. No prefix option

- **Question.** swagger_parser has a prefix option for generated names.
- **Default (built).** None. A union case's wire id is its type name with the first letter lowered (OT-CAT-040) and S2 derives
  it from the C# name, so a prefix would change a wire form. A `namespace` alters no wire form and is a key.

### S7-Q9. An `obsolete` message is documentation, not `[Obsolete]` (settled by the spec: `generator-requirements.md`, spec `4a4a000`)

- **Question.** `obsolete` in the catalog names the replacement of a member or type. The spec now says: a `<remarks>` element
  that names the replacement, XML-escaped, and no `[Obsolete]` attribute.
- **Built.** It becomes a `<remarks>Obsolete: ...</remarks>` line. `[Obsolete]` is not written: the S2 codec of a type
  names every member, so `[Obsolete]` raises CS0618 in generated code, `required` plus `[Obsolete]` raises CS9042 in the DTO,
  warnings are errors, and a `#pragma` is forbidden in generated code (`EmittedSourceTests` pins that for S2; the same rule
  holds for this generator).

### S7-Q10. Spec gaps found while building S7 (round 3: most are fixed in spec `4a4a000`)

- **Fixed by the spec:** the C# type names of `binary128` and `json` in `slots.json`; `Null` and `Never` in the list of OT-CAT-091
  (and the other names it added); the sentence that said a member is `required` "where the catalog requires it" (every member is);
  `nullable<T>` of a bare type parameter (OT-CAT-055); a collection as a type argument (OT-CAT-054); the `obsolete` mapping
  (a remark, never an attribute); free text (OT-CAT-011); the nesting limit (OT-CAT-053); `closedUses` (OT-CAT-004).
- **Open, an owner question: `bytes` in a DTO.** `slots.json` pins the C# type of `bytes` to `byte[]` (S2-Q2), and
  `generator-requirements.md` says nothing in a generated DTO exposes a mutable value. A `byte[]` getter hands out the private array,
  so `dto.Bytes[0] = 1` changes the value and its hash code. A fix is a spec decision: `ReadOnlyMemory<byte>` or
  `ImmutableArray<byte>` as the C# slot (and S2 reading and writing it), or an explicit exception for `bytes` in OT-WIRE-408.
  Recorded in `DESIGN-LOCK.md` D6 and C4. The `init` accessor still clones what it is given.
- `catalog.md` section 10 says a C# keyword wire name is written with `@` where a generator uses it as an identifier; a generator
  that uppercases the first letter (every member and enum member) never needs it, and the section could say so.

### S7-Q12. The text rule of the generator is the rule of the format (round 3)

- **Decision.** The generator holds free text to OT-CAT-011 exactly, in the catalog reader (`Catalog/TextRules.cs`, the rule of
  `tools/CatalogCheck`): only a line feed and a tab among the control characters, no format character, no private use, no
  noncharacter, no lone surrogate, at most 4,096 UTF-16 code units (`description`, `obsolete`) or 256 (`title`, `summary`,
  `$schema`, one line). A CR, NEL, U+2028 or U+2029 is refused, not split. The writer (`Emit/FreeText.cs`) still splits at every
  C# line terminator, a second line of defence that the format makes unreachable; it escapes `&`, `<`, `>`.

### S7-Q13. Closed uses are given to the serialization generator as roots (round 3)

- **Question.** `closedUses` (OT-CAT-004) lists closed generic uses that no member names; S2 finds closed uses from members only.
- **Decision.** When a catalog has `closedUses` or validated service operations that name closed generic uses (formats 1.0 and
  1.1), the generator writes `ClosedUseRoots.g.cs`: an internal abstract class with one method marked `[WireRoots]` whose
  parameters have the closed uses as types, so S2 writes a codec for each (and for the uses that closing it leads to). Members,
  parents and the uses closing leads to need no root. The type name `ClosedUseRoots` is reserved for the generator
  (`reserved-type-name`). Ignored services (`--services ignored`) do not root service expressions.

## S2b: choices the spec and the brief leave open (the catalog writer)

Design note: `docs/design/catalog-writer.md`. Each question has a recommended default that is built in.

### S2b-Q1. How a catalog leaves the build

- **Question.** A source generator cannot write a file. Which mechanism publishes the catalog?
- **Decision.** The generator adds `OpenTransport.Serialization.Generated.OpenTransportCatalog.Json`, an `internal const string`
  (AOT clean, no reflection), and `opentransport-gen extract-catalog` writes `<assembly>.catalog.json` from the built assembly by
  reading the constant out of the metadata (no code runs). `build/OpenTransport.Serialization.Generator.targets` calls it after
  `CoreCompile` when `OpenTransportCatalogOutput` is set. The class is `internal`: expose it with one line if a service wants
  to serve it.

### S2b-Q2. Descriptions and `obsolete`

- **Question.** Where does a `description` come from: `[DataMember]` metadata, XML documentation, or an attribute?
- **Decision.** `[System.ComponentModel.Description]` on a type, a property or an enum constant. XML documentation would make
  the catalog depend on whether the compilation parses documentation (`GenerateDocumentationFile`), so one source text would
  give two catalogs. A description that breaks OT-CAT-011 is refused (`OTS0032`), never stripped. S7 does not write
  `[Description]` yet, so a catalog read by S7 and written back by S2b loses its descriptions; the recommended follow-up is that
  S7 writes `[Description]` next to the summary.
- **`obsolete` is a documented limit (round 1, N6): `[Obsolete]` is not read and nothing is written for it.** The review asked for
  `obsolete` from `[Obsolete(message)]`. The reason it is not done here is S2's own rule: S2 and S7 emit no `#pragma`, and
  `[Obsolete]` on a data member makes the generated codec code warn (CS0618), which is an error under warnings as errors; S7
  therefore writes an obsolete message as a remark, never as `[Obsolete]`, and a contract with `[Obsolete]` on a member cannot
  use S2 in a warnings-as-errors build today. A default consumer builds such a contract and the catalog says nothing about it.
  **Owner question:** may S2 write `#pragma warning disable CS0618` around its generated code (a change to the no-`#pragma`
  rule of S2 and S7) so that `[Obsolete(message)]` can map to `obsolete` (message checked under OT-CAT-011, an empty message
  refused)? Until then the limit stands; the coordinator files the issue.

### S2b-Q3. Which templates are in the catalog

- **Decision.** A generic template is written when a closed use of it is reached (a member, a parent, a root). An open generic
  that nothing closes has no codec, so it is not a catalog type. Recommended: keep it, so catalog and codecs name one set.

### S2b-Q4. The catalog is opt in; a catalog fault emits nothing

- **Decision.** `OpenTransportCatalog=true` (or `OpenTransportCatalogOutput`) turns it on, because the format refuses names S2
  accepts. A fault of the catalog is an `OTS` error and the walk emits no source at all (the S2 rule), so a contract the format
  refuses never ships a catalog that a client generator would reject.

### S2b-Q5. Services

- **Decision.** `services` is `[]`. Hubs and operations are S6 (OpenEndpoints), whose merge adds them.
- **Superseded (2026-12-31).** The owner decided that OpenEndpoints gets no tie to OpenTransport (recorded in `CHANGELOG.md`, entry "OpenEndpoints leaves the release train"). The S6 reference above is kept as written and no longer binds this repository.

### S2b-Q6. Name lists are copied, with a drift test

- **Decision.** The reserved names of OT-CAT-091 to 093 and the text rule of OT-CAT-011 are written into Core (netstandard2.0:
  no `IReadOnlySet`, no `Rune`) next to the same lists in the S7 reader, and a test fails when they differ. Recommended: when S7
  next changes, both read one source (a shared file compiled into both).

### S2b-Q7. `ClosedUseRoots` and `closedUses` from roots

- **Decision.** The candidates for `closedUses` are the closed generic uses inside the roots of the walk (a `[WireRoots]`
  method's parameter types too: that is how S7 hands closed uses back to S2), reduced to the minimal set of OT-CAT-004.

### S2b-Q8. The catalog text

- **Decision.** Indented by two spaces, one member, case or enum member per line, keys in the order of the spec's examples,
  `\n` line ends, UTF-8 without a byte-order mark, a final line feed. Types ascending by the UTF-8 bytes of the name.

### S2b-Q6 (round 1). Two names that only the C# generator refuses

- `ClosedUseRoots` and the Windows device names are refused by the reader of S7 (the file `<Name>.g.cs` would open a device, and
  `ClosedUseRoots` is a type S7 writes) and not by the format. The writer mirrors them as `reserved-type-name`, and the drift
  test compares both sets, so a contract named `Aux` never gives a catalog that S7 then refuses. The simplest way to keep both in
  sync was a copy and a test, as for the other lists; one shared file compiled into both is still the better end state. The device
  names are a property of one generator's file names, not of the format: raise them with the spec owner.

### S2b-Q9. The name lists of the writer and the reader are tied by a test, for every code point

- `tests/OpenTransport.ClientGenerator.Tests/WriterDriftTests.cs` compares the six lists and runs the text rule of both for every
  code point (1,114,112) with and without the one-line flag: they agree. Recommended: when S7 next changes, compile one file into both.

### S2b: what was built and measured

| Proof | Result |
| --- | --- |
| `tools/CatalogCheck` (spec `4a4a000`, built from a `git archive` into `artifacts/catalogcheck/<sha>`) accepts | the objects mirror, the rich round trip, the objects round trip, the kitchen sink, the minimal catalog, the AotSmoke contracts: `catalog-check: ok` for each; the strict reader of S7 accepts the same six |
| Parity, objects | the hand-written mirror (`FixtureContracts.cs`) writes `objects.catalog.json`: same types, members, positions, orders, ids, tags, enum values, `closedUses`; compared as documents after canonical ordering, 0 differences |
| Parity, rich | the S7 types of `rich.catalog.json` write back its 37 types and its two `closedUses`; `services` are out of scope; the 25 descriptions are the one difference (S7 writes a summary, the writer reads `[Description]`: S2b-Q2); no `obsolete` exists in the fixture |
| Round trip | contracts, catalog (a file written at build time), contract types (S7), codecs (S2): `objects.json` 192 of 192 on both wires (enum 7, flags 6, generic 7, json 79, nullable 8, ref 59, union 26), failed 0 |
| Determinism | two runs and the declarations in the reverse order write one text (compared byte for byte, and with a golden file of every kind) |
| AOT | `tests/AotSmoke` published with `PublishAot`, 0 warnings, all checks passed, including the catalog constant read in the binary |
| Diagnostics | 36 cases with exact messages for `OTS0030` to `OTS0035` (every code of the format that a C# contract can break) and 5 for the options (`OTS0029`), nothing emitted after a fault, every code is a code of `refusals.json`, a contract written right is accepted |

### S2b: gaps found in the spec (for its owner; nothing was edited there)

- `catalog.md` has no way to say `obsolete` for a producer that writes C#: `[Obsolete]` on a data member makes the S2 codecs warn
  (CS0618), so no C# contract can state it (S2b-Q2). A mapping for producers, or an `[Obsolete]`-free convention, is a spec decision.
- A union cannot derive from an object type (`union` has no `parent`), so a C# hierarchy `abstract record U : Base` with `[KnownType]`
  cases is not expressible: a producer must move the shared members into the union (`OTS0034`). The text says a union is an abstract
  base, but not why it has no base of its own.
- OT-CAT-004 and OT-CAT-022 count "closed uses" per use site (S7 counts per seed); the text does not say whether the 512 of a catalog
  are per use site or per catalog. The writer follows the reader of S7 (per seed).
- OT-CAT-092 compares a member with the name of its type "in another first-letter case" for C# and Dart together; a C# property may be
  `foo` in `Foo`, and its wire name `foo` is then refused for a Dart reason, which a C# author cannot see. The message names the rule.
- Section 10 derives the C# name from the catalog name (first letter up) and not the other way: a C# enum constant `red` and `Red`
  give catalog names that fold (`name-case-collision`), and a C# constant `red` comes back as `Red`; no wire form changes.
