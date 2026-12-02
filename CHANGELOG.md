# Changelog

All notable changes to this repository. Nothing is published yet; the entries follow the slices of the work plan.

## Unreleased

### Added

- `opentransport-gen` (`src/OpenTransport.ClientGenerator`, slice S7 phase 1): reads an OpenTransport catalog (format 1.0)
  and writes immutable C# contract types (sealed records with `[DataContract]` and `[DataMember]`, `required` init-only
  members, `System.Guid` for every `uuid`, `IReadOnlyList` and `IReadOnlyDictionary` collections, item-wise `Equals` and
  `GetHashCode` for collection members) for the S2 serialization generator to write the codecs of. One command, one JSON config
  file, deterministic output (a second run changes nothing), a strict catalog reader (lossless integers, no unknown or repeated
  key) that reports the codes of `catalog.md` at the JSON pointers of `refusals.json`, and the generator's own `OTG` ids
  (`docs/diagnostics.md`). Design: `docs/design/client-generator.md`; open points `S7-Q1` to `S7-Q10`.
- Tests: golden output, `refusals.json` (225 of 294 cases refused with exactly their findings, 69 as `services-not-validated`), determinism and immutability guards, the CLI in process and as a process, the output compiled with the S2 generator
  (no `OTS` diagnostic, no warning), the DTOs of `objects.catalog.json` and `rich.catalog.json` generated during the build with
  all 192 cases of `objects.json` on both wires, and a generated DTO round trip in `tests/AotSmoke` published with `PublishAot`.

### Review round 1 (blockers B1 to B6)

- Catalog free text never leaves its comment and never reaches the terminal raw (one writer for descriptions, obsolete messages and
  the title; control and invisible format characters are refused).
- No input ends in a stack trace: integer ranges, NUL paths, an `internal-error` boundary.
- A generated DTO owns its collections (a copying `init`), maps compare symmetrically, a closed use takes no collection as a
  type argument, and `OpenTransport.Serialization.JsonNode` has value equality.
- The build target passes paths as arguments (Windows paths and awkward folder names work) and finds the tool from its project.
- `nullable<T>` of a bare type parameter is refused as `nullable-type-parameter`.
- A catalog with services is refused unless `"services": "ignored"`, and every output then says services were not validated.
- Output hardening: manifest-based cleanup, no links, drift-checking `check`, device names, nesting depth 64, an output size limit.

### Round 3 (spec `8d0c55b`)

- The catalog reader implements the new rules of the format: free text (OT-CAT-011, exactly), nesting (053), no collection as a type
  argument (054), no `nullable` of a type parameter (055), `closedUses` (004, given to the serialization generator as roots), the
  new reserved names; `refusals.json` is read as 294 cases. The E2E rich catalog copy is gone: the spec's own catalog builds with
  documentation generated and warnings as errors.
- A CR, U+0085, U+2028 or U+2029 in free text is refused, not split.
- The manifest cannot make the tool delete outside the output folder; a named pipe in the folder is never opened; the emitter stops
  at the output size limit while it writes; an `ArgumentException` is an internal error.

### Changed

- `OpenTransport.Serialization.JsonNode` implements `IEquatable<JsonNode>` (structural equality, new public API). The S2
  generator is unchanged.
