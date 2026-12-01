---
lockVersion: 1
date: 2026-12-01
owner: James Hancock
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

- Decision: the decimal slot is IEEE 754 decimal (`Decimal128` general, `Decimal32` and `Decimal64` as their own kinds); `System.Decimal` is not a wire type; the type set follows `OpenTransport` `spec/slots.json`.
- Owner words: "No. Use Decimal128, support all of the DecimalXX for ieee standards. You'll have to convert for RavenDb." (relayed by the Orchestrator, 2026-11-30)
- Date: 2026-11-30
- Ports: `OpenTransport` DESIGN-LOCK D11
- Guard: `tests/OpenTransport.Serialization.Tests/VectorRunnerTests.cs::EveryDecimalVectorPasses`
- Status: LOCKED

## Change records

### C1. Initial lock

- Date: 2026-12-01
- Owner instruction: the quotations under D1 to D4.
- Evidence: none (pre-build)
