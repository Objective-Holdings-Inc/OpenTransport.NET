---
lockVersion: 5
date: 2026-12-06
owner: the repository owner
built: false
---

# OpenTransport.NET design lock

Decisions here change only with the owner's say-so. The language-neutral decisions (wire forms, slot
table, hard-coded serialization, IEEE decimals, member order, JSON numbers) are locked in the
`OpenTransport` repository (`DESIGN-LOCK.md` D4 and D9 to D17); this file records only the decisions
that are specific to the .NET implementation and points at those. A change needs `lockVersion + 1`, a
change record with the owner's quoted instruction, and the guard tests kept. `built: false` means no
guard exists yet.

## Locked decisions

### D1. Serializers are generated, hard-coded, and carry no configuration

- Decision: the MessagePack and JSON serializers are generated at build time from the catalog and the contract types; there is no user-visible option, resolver, converter, naming policy, context or switch on client or server. An analyzer and a local drift guard forbid configuration points in the serialization packages.
- Owner words: "We want hard coded always consistent serialization and deserialization. No flexibility in how it's done on client or server. So we need these libraries to force it to our standard." (relayed by the Orchestrator, 2026-11-30)
- Date: 2026-11-30
- Ports: `OpenTransport` DESIGN-LOCK D10
- Guard: `tests/OpenTransport.Serialization.Tests/NoConfigurationPointsTests.cs::SerializationSurfaceHasNoOptions`
- Status: LOCKED

### D2. The shared vectors are the proof

- Decision: every wire behaviour is proven by the vectors of the pinned `OpenTransport` spec tag; the vector runner in this repository passes every vector that is not marked `pending-owner`, and a failure is a bug here or a spec error, never a reason to relax a reader.
- Owner words: "It's perfect or refused." (relayed by the Orchestrator, 2026-12-01)
- Date: 2026-12-01
- Ports: `OpenTransport` DESIGN-LOCK D16
- Guard: `tests/OpenTransport.Serialization.Tests/VectorRunnerTests.cs::EveryVectorPasses`
- Status: LOCKED

### D3. Fully Native AOT compatible, usable as a library

- Decision: every library is fully Native AOT and trimming compatible and usable as a library built into other projects, with extension-method setup.
- Owner words: "every Open* library must be FULLY NATIVE-AOT compatible (trimming/AOT analyzers on, AOT publish test in CI, no reflection-only paths: source generators instead) and must be usable as a LIBRARY built into other projects" (relayed by the Orchestrator, 2026-11-30)
- Date: 2026-11-30
- Ports: `OpenTransport` DESIGN-LOCK D9
- Guard: `tests/AotSmoke::PublishAotAndRun`
- Status: LOCKED

### D4. IEEE decimals and the full IEEE type set

- Decision: the decimal slot is IEEE 754 decimal (`Decimal128` general, `Decimal32` and `Decimal64` as their own kinds); `System.Decimal` is not a wire type; a C# `decimal` is a second C# type of the `decimal128` slot, converted at the edge under the `fixed96` convert (spec P81), and has no form of its own; the type set follows `OpenTransport` `spec/slots.json`.
- Owner words: "No. Use Decimal128, support all of the DecimalXX for ieee standards. You'll have to convert for RavenDb." (relayed by the Orchestrator, 2026-11-30)
- Date: 2026-11-30
- Ports: `OpenTransport` DESIGN-LOCK D11
- Guard: `tests/OpenTransport.Serialization.Tests/VectorRunnerTests.cs::EveryDecimalVectorPasses`
- Status: LOCKED

### D5. A uuid is `System.Guid`, a map may have uuid keys

- Decision: the .NET type of the `uuid` kind is `System.Guid`, converted with `bigEndian: true` in both directions; the strict readers accept the ext `0x11` and the canonical lowercase text only. A map has `string` or `uuid` keys (`OpenTransport` OT-WIRE-513): `ReadMapUuidKey` and `WriteMapUuidKey` on `MessagePackReader`, `MessagePackWriter`, `JsonReader` and `JsonWriter` judge the key as a uuid, then its order by the 16 bytes (`WireUuid.Compare`), as the generator output of the later slices holds `IReadOnlyDictionary<System.Guid, V>`.
- Owner words: "It's non-optional. String over the wire but strong types in every client that can represent them." and "it also means that C# gets Guids, of course, not strings, on clients that are generated from the spec file." and "OpenTransport has both Dart and C# client implementations that read the spec JSON file and generate clients from it. Both use UuidValue and Guid respectively automatically as the deserialization types." and "The OpenTransport code should require strong types where the language supports it. Dart and C# do." (relayed by the Orchestrator, 2026-12-01; owner words as relayed; `OpenTransport` D20)
- Date: 2026-12-01
- Ports: `OpenTransport` DESIGN-LOCK D20, D21 (generated DTOs are immutable: the runtime's value types stay immutable, `Guid` and the wrappers, and nothing else changes here)
- Guard: `tests/OpenTransport.Serialization.Tests/UuidKeyedMapTests.cs`; `tests/OpenTransport.Serialization.Tests/VectorRunnerTests.cs::WireJsonRunsEveryCase`
- Status: LOCKED

### D6. The contract types are generated from the catalog, immutable and without options

- Decision: `opentransport-gen` writes the C# contract types of a catalog as sealed records with init-only, `required` members, `System.Guid` for every `uuid` (never a string), read-only collection types that the record owns (the `init` accessor copies what it is given) and equality that compares collection members by their items; its config holds no option that reaches a wire form (no prefix, naming policy or serializer choice), its output holds no `#pragma`, and the S2 generator writes the codecs of those types without a diagnostic.
- Owner words: "All DTOs in all languages that can should be records: on C# IReadOnlyCollection<> (IReadOnlyList/IReadOnlyDictionary as the shape needs) and init-only fields. ... DTOs are always immutable." and "The OpenTransport code should require strong types where the language supports it. Dart and C# do." (relayed by the Orchestrator, 2026-12-01; owner words as relayed; `OpenTransport` D20 and D21)
- Exception, recorded: a `bytes` member. The spec's slot table pins the C# type of `bytes` to `byte[]` (and S2 reads and writes that), and a `byte[]` getter returns the private array: the `init` accessor clones what it is given, so a value never aliases the caller's array, but `dto.Bytes[0] = 1` changes the value and its hash code. "Owns its collections" holds for lists and maps and does not hold for `bytes`. **Owner question (a spec decision):** `ReadOnlyMemory<byte>` or `ImmutableArray<byte>` in the slot table (and S2), or an explicit exception for `bytes` in OT-WIRE-408.
- Date: 2026-12-01
- Ports: `OpenTransport` DESIGN-LOCK D10, D20, D21 and `docs/design/generator-requirements.md`
- Guard: `tests/OpenTransport.ClientGenerator.Tests/EmitTests.cs::ADtoHasNoSetterNoFieldAndNoMutableCollection`; `::EveryUuidSlotIsAGuidAndNeverAString`; `tests/OpenTransport.ClientGenerator.E2E.Rich/RichEqualityTests.cs`; `tests/OpenTransport.ClientGenerator.E2E.Objects/GeneratedDtoVectorTests.cs`
- Status: LOCKED

## Change records

### C1. Initial lock

- Date: 2026-12-01
- Owner instruction: the quotations under D1 to D4.
- Evidence: none (pre-build)

### C2. `System.Guid` map keys

- Date: 2026-12-01
- Owner instruction: the four sentences quoted under D5 (`OpenTransport` lock 11, change record C11; relayed by the Orchestrator, 2026-12-01).
- Change: adds D5. The runtime reads and writes maps with uuid keys; the test interpreter parses `map<uuid,V>`.
- Evidence: `wire.json` 314 of 314, `objects.json` 192 of 192, the other files unchanged, 0 pending-owner, 0 failed; `generator-diagnostics.json` 30 of 30; `tests/AotSmoke` published with `PublishAot` and run.

### C3. The generated contract types

- Date: 2026-12-01
- Owner instruction: the sentences quoted under D6 (the spec's D20 and D21, relayed by the Orchestrator, 2026-12-01).
- Change: adds D6. The generator that reads a catalog and writes the C# contract types is built (slice S7 phase 1); the runtime and the S2 generator are unchanged.
- Evidence: `objects.json` 192 of 192 on both wires through the generated DTOs of `objects.catalog.json` and the S2 codecs, agreeing with the interpreter; `rich.catalog.json` generated, built with 0 warnings and round-tripped; `refusals.json` 294 of 294 cases (225 with exactly their findings, 69 as `services-not-validated` by default and with their type findings when services are ignored) against spec `8d0c55b`; `tests/AotSmoke` published with `PublishAot` and run with the generated DTOs.

### C4. The `byte[]` exception

- Date: 2026-12-02
- Owner instruction: "write the `byte[]` exception into DESIGN-LOCK.md D6 (the spec's slot table pins C# bytes to byte[]: DTO members of kind bytes expose the private array through the getter; document that and mark the owner question: an `ImmutableArray<byte>`/ReadOnlyMemory slot change would be a spec decision)" (relayed by the Orchestrator, 2026-12-02).
- Change: D6 records the exception and the owner question. No code changes.
- Evidence: `docs/design/open-points.md` S7-Q10 and S7-Q11; `tests/OpenTransport.ClientGenerator.E2E.Rich/RichOwnershipTests.cs` pins that a `bytes` member is a `byte[]` and that the `init` accessor clones.

### C5. Publication bump

- Date: 2026-12-06
- Owner instruction: owner decision, 2026-12-06: `lockVersion` moves once, at publication, with every change accepted since the last bump (lockVersion 4, 2026-12-01).
- Change: `lockVersion` 4 to 5. The text of D1 to D6 is unchanged except the clause of D4 on `System.Decimal` (item 3). The one bump covers these accepted changes, all built on main: (1) `OpenTransport` D21 amended on 2026-12-02 (spec C13, OT-CAT-110, OT-CAT-111): `[ClientDefault]` marks a request-only member whose initializer is a client constructor constant, the catalog writer emits `clientDefault` and the client generator writes the constant, the writer still writes the member and the reader still refuses a missing one (OpenTransport.NET-archive#55, 1e639de); D6 ports D21 and is unchanged. (2) The anonymous operation marker `security.anonymous`, spec C14 (owner decision, 2026-12-06, spec issue OpenTransport-archive#80; OT-CAT-120, OT-CAT-121, OT-SES-316; spec `4e2fc8f`): the catalog reader and the generated descriptor take the one form of the marker and refuse `anonymous-on-push`, `anonymous-on-record` and `anonymous-with-roles`, the session server lets an anonymous session open a marked operation, and the OpenAPI document writes `security: []` for it (OpenTransport.NET-archive#193, 43faf25, issue OpenTransport.NET-archive#189). (3) A C# `decimal` is a second C# type of the `decimal128` slot (spec P81, `ac15fd8`, confirmed by the owner on 2026-12-06): D4's clause on `System.Decimal` is clarified by this owner confirmation (2026-12-06), its wire rule unchanged: the wire type stays `decimal128` and `System.Decimal` is converted at the edge and is never a form of its own (OpenTransport.NET-archive#180, in the first surface 5b83309, OpenTransport.NET-archive#181). (4) The five record-hub scenarios of `record-hub.json` and `hub-state-per-session` of `hubs.json` are in slice on the memory transport and both loopbacks (OpenTransport.NET-archive#83, cc5aa40), and two session rules are built, with no change to a decision of this lock: OT-SES-261, the refresh validation deadline (spec P79, owner ruling 2026-12-04; OpenTransport.NET-archive#123, db27ce1), and OT-SES-227, a fault in the validation of `AUTHENTICATE` (spec P80, owner decision 2026-12-06): the handshake credential validator runs off the control loop and is bounded by the handshake budget (OpenTransport.NET-archive#126, 5c44b2c), and the three handshake scenarios run in slice on both transports (OpenTransport.NET-archive#133, 835849b). Not included: the other commits since lockVersion 4 build or fix decisions that are already locked or rules already in the spec (the session layers over WebTransport and WebSocket, the adoption kit, the OpenAPI document, hardening and flaky-test fixes, the package gate and the Corvus test dependency, OpenTransport.NET-archive#192). The owner decision of 2026-12-04 that the client generator consumes a catalog with services (`docs/design/open-points.md` S7-Q6) changes no decision D1 to D6 and no wire form, so it stays an open-points record.
- Evidence: none to run: no test pins `lockVersion`, and the guards of D1 to D6 are unchanged. Each cited commit carries its own tests.
