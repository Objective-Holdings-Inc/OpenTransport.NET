# The catalog writer (slice S2b)

Status: built (slice S2b, branch `wp/s2b-catalog-writer`); the design note was written first and this text follows what was
built, with the deviations at the end. Open questions are `S2b-Qn` in `open-points.md`, each with a recommended default that is
built in.

## What it does

S2 walks the C# contract types and writes codecs. S7 reads a catalog and writes C# contract types. S2b is the producer
that closes the loop:

```text
C# contract types --S2b--> catalog.json --S7--> C# contract types --S2--> codecs
                              |
                              +--> OpenTransport.OpenApi (OpenAPI 3.2 at build time, docs/design/openapi.md)
                              +--> any other language's generator
```

A server project publishes its catalog the way the old product writer did, and every generator in any language reads it.
The writer decides no wire form. It takes the facts the S2 walk already holds (kinds, wire names, orders, ranks, case ids,
enum values) and writes them in the format of `spec/catalog.md` (format 1.1: every entry has the `namespace` of its C# type).

## Where it lives

| Piece | Where | Why |
| --- | --- | --- |
| The model of the document, the rules, the JSON text, the catalog class | `src/OpenTransport.Serialization.Generator.Core/Catalog*.cs` | The writer reads Roslyn symbols and the walk result, as the codec emitters do. It is compiled as source into the generator, so OpenEndpoints embeds it the same way. |
| The entry | `WireGenerator.Generate(compilation, roots, catalog)` (the third parameter is optional: a caller of the two-argument call recompiles unchanged, and Core is compiled as source into each analyzer, so there is no binary to break) | One walk gives codecs and catalog. A second walk would report every diagnostic twice. `GenerationResult.Catalog` holds the text. |
| The build integration | `SerializationGenerator` reads the MSBuild properties through `AnalyzerConfigOptionsProvider` and adds the class | A source generator can add source and diagnostics and nothing else. |
| The file at build time | the command `opentransport-gen extract-catalog` (S7 tool) and `build/OpenTransport.Serialization.Generator.targets` | See "Mechanism". |

The `OTS` analyzer stays the generator's diagnostics: no second analyzer.

## Mechanism: a constant in a generated class, and a file written from the built assembly

A Roslyn source generator cannot write a file: it returns source text and diagnostics, and `File` access is banned in
analyzers (RS1035; Core's own rule is "no file or process access"). So:

1. **The catalog is a string constant** in a generated class, `OpenTransport.Serialization.Generated.OpenTransportCatalog`:

   ```csharp
   [global::Microsoft.CodeAnalysis.EmbeddedAttribute]
   internal static class OpenTransportCatalog
   {
       internal const string Json = """
   {
     "format": "1.1",
   ...
   """;
   }
   ```

   It is plain data: no reflection, no `System.Text.Json`, AOT and trim clean (a const field costs nothing at run time; an
   unused one is metadata only). The application serves it (`GET /catalog.json`), writes it, or hands it to the merge tool.
   `internal`, like every generated type (so two assemblies that use the generator never collide, CS0436); an assembly that
   wants to expose it writes one line.
2. **A file at build time.** `opentransport-gen extract-catalog --assembly <dll> --output <file>` reads the constant out of
   the built assembly with `System.Reflection.Metadata` (the field's default value in the metadata tables: nothing is loaded
   or run, no reflection), and replaces the file, through a temporary file of the same folder, only when its bytes differ.
   `build/OpenTransport.Serialization.Generator.targets` runs it after `CoreCompile` when `OpenTransportCatalogOutput` is set.
   `OpenTransportGenCommand` names the command (default `dotnet tool run opentransport-gen`); the repository's own tests set it
   to the tool built in the tree. How the target runs (review round 1):
   - **No shell sees a path.** The arguments go to the tool in a response file (`@obj/.../opentransport-catalog.rsp`, one
     argument per line, written by `WriteLinesToFile` from escaped items), never in the command line. A path with a space, a
     `$`, a backtick, `&`, `;` or a quote reaches the tool as it is; the test builds with such a path.
   - **Never in a design-time build** (`DesignTimeBuild`, `SkipCompilerExecution`, `BuildingProject=false`), so an IDE starts no
     process and a clean checkout does not fail there.
   - **Only when the assembly changed**: `Inputs` is the intermediate assembly and `Outputs` a stamp in `obj`, so a build that
     changed nothing starts nothing; a deleted catalog file removes the stamp, so it is written again.
   - **One framework writes it.** A project with `TargetFrameworks` writes the file from the first framework, or from
     `OpenTransportCatalogTargetFramework`, so the inner builds never write one file at once. `TargetFrameworks` is read as
     people write it (across lines, with space around the semicolons, with a trailing semicolon: MSBuild trims none of it), and
     a writer that is not one of the frameworks is an `OTS0029` error in every inner build, never a build that writes
     nothing and leaves an old catalog in place. A framework that does not write says so at low importance
     (`dotnet build -v:d`) and names the one that does. A catalog that differs by framework
     is the author's to separate (give each build its own `OpenTransportCatalogOutput`).
   - **A link is refused.** A file or folder that is a symbolic link, or a folder where the file goes, is `OTG0009`; the
     replacement of a name never writes through a link.

Rejected: writing the file from the generator (banned, and the incremental pipeline may run it any number of times, in an IDE
too); `EmitCompilerGeneratedFiles` with the JSON as a generated "source" (the file is parsed as C#); an `AdditionalFile`
round trip (an additional file is an input); a build task that runs the built assembly (executes user code at build time,
needs a reflection-free entry anyway); an inline MSBuild task (a second compiler of C# in the build).

### The options

Three MSBuild properties, made visible to the generator by `CompilerVisibleProperty` in the package's `build/*.targets`; there is
no attribute (an attribute in the contract assembly would be one more thing to reference). The generator reads them from the
editorconfig the SDK writes, where `;` and `#` start a comment and the value is trimmed, so a title or version that holds
`;`, `#`, a line break (CR, LF, U+0085, U+2028 and U+2029: the editorconfig reader of Roslyn breaks lines at all five) or a space at either end is an MSBuild error `OTS0029` before the compile, never a title cut in silence:

| Property | Rule |
| --- | --- |
| `OpenTransportCatalog` | `true` turns the catalog on; default `false`; defaults to `true` when `OpenTransportCatalogOutput` is set. Off, nothing changes for an S2 consumer. |
| `OpenTransportCatalogTitle` | required when on: the `info.title`, a line of 1 to 256 UTF-16 code units under OT-CAT-011 |
| `OpenTransportCatalogVersion` | required when on: the `info.version`, `<major>.<minor>` without a leading zero |
| `OpenTransportCatalogOutput` | optional path of the file the extract step writes |
| `OpenTransportCatalogTargetFramework` | optional: the framework of a multi-targeting project that writes the file (default: the first) |

`GetOpenTransportCatalog` returns that file (full path) after a build. `GetOpenTransportOpenApi` is the same for
`OpenTransportOpenApiOutput`. Both live in the shared `OpenTransport.DocumentOutput.targets`. A user-chosen output is
copied to the build output and publish directories.

A missing or malformed value is `OTS0029 catalog-info`, an error. The catalog is opt in because the catalog format refuses
names that S2 accepts (a type named `Guid`, a member named `class`); an S2 consumer that does not publish a catalog must not
start to fail.

## The walk model grows

S2 keeps one `WireObject` per closed use, with the members of the whole chain, and nothing for an open generic, an abstract
base or a union's own members. The catalog needs each of those. The growth is internal to Core (the public walk result of
S2-R1 is unchanged except for `GenerationResult.Catalog`):

- **Definitions, one per declared type** (`CatalogObject`, `CatalogUnion`, `CatalogEnum`): the own members of the type only,
  the parent as a type expression, and for a template its `parameters` and member types in terms of those parameters. A
  definition is built from the **original definition** symbol (`Page<T>`), never from a closure, so a template is written
  once.
- **Closed uses, separately**: the closed generics the walk found are the `WireObject`s it already has. They give each
  member its `position` (computed once by the walk, by rank, OT-WIRE-524; positions never depend on an argument, so the
  closure and the template agree), and they are the proof that the template's member types are valid (a closure that holds
  a `List<T>` is `OTS0023` already, so the template is checked through its uses).
- **Type expressions** (`TypeExpr`: a kind, a name with arguments, `list`, `map`, `map<uuid,V>`, `nullable`, a type
  parameter) are built from the member's `ITypeSymbol` by one function. They have two operations the rules need, rendering
  (the only text form, `spec/catalog.md` section 5) and substitution of the arguments of a closed use.
- **Abstract bases and union bases** are definitions too: every non-leaf level of the chain of a walked object. A level that
  is a walked union is the `union` entry (with its `members`: the union's own level); any other abstract level is an
  `object` entry with `abstract: true`.
- **A template is in the catalog when a closed use of it is reached** (S2b-Q3): a codec exists only for closed uses, and a
  catalog type without one would claim a type that S2 cannot read or write.

## Roots map to catalog types

| Root of the walk | Catalog |
| --- | --- |
| a `[DataContract]` record, enum or union base | its type entry |
| an open generic | nothing by itself (checked where it is closed) |
| `Page<int>` or a `[WireRoots]` parameter such as `IReadOnlyList<Page<int>>` | every closed generic use inside the type is a candidate for `closedUses` |

`closedUses` is the **minimal** set (OT-CAT-004): a candidate is dropped when the catalog already names it (a member, a
`parent`) or reaches it (closing a template that something names makes it), and of two candidates that reach each other the
later one is dropped. The algorithm runs on the document model with substitution, not on Roslyn, so two producers of one API
write one catalog and the test can run it on the spec fixtures.

## What the document holds

- `format: "1.1"`, `info{title, version}` from the options, `types`, `services: []`, `closedUses` when not empty.
  **Services, hubs and operations are out of scope** (S6, OpenEndpoints): the catalog the writer emits has no service. A
  merge adds them.
- **Types** sorted ascending by the UTF-8 bytes of the namespace and then of the name (ordinal), as the format recommends; members in position order,
  one per line; cases in tag order.
- **Object**: `name`, `entry`, `abstract` (only `true`), `parent`, `parameters`, `members`. A member is `name` (the wire name:
  the C# name with its first letter lowered), `type`, `order` (only when the `[DataMember(Order = n)]` says so), `position`.
  Every member is written and required, so nothing says so (OT-WIRE-551).
- **Enum**: `underlying` always written (the C# enum's base type: eight kinds exist and all are legal), `flags: true` only for
  `[Flags]`, members `name` (the C# name with its first letter lowered, as section 10 derives the C# name back) and `value`
  as a JSON integer (64-bit values exactly). Declaration order is kept; the format says any order.
- **Union**: the abstract base with `[KnownType]` cases: `members` (its own level) and `cases` `{id, type, tag}` ascending by
  `tag`, where the id is the case type's name with the first letter lowered and the tag is the rank of the id by its UTF-8
  bytes (OT-CAT-040). A case's `parent` is the union.
- **Descriptions** come from `[System.ComponentModel.Description]` on a type, a property or an enum constant (S2b-Q2). They
  are checked under OT-CAT-011 and **refused, never stripped**, when they do not conform (`OTS0032`): stripping would change
  what the author wrote without telling them. `obsolete` is not written (S2b-Q2): `[Obsolete]` on a data member makes the
  generated S2 code warn (CS0618), which is an error under warnings as errors, so it cannot be used with S2.
- **Determinism**: no timestamp, tool version or path; `\n`; UTF-8 without a byte-order mark; the text is a function of the
  contract types and the three properties only. The walk is deterministic (symbol order within one compilation is source
  order; the writer sorts everything the format lets it sort and keeps the rest in the rank order the walk computed).

## Rules: a catalog is never invalid

The format refuses things S2 accepts. Each such fault is an `OTS` error at generation time, with the symbol's location, and
**nothing is emitted** (the S2 rule: a walk that reports an error emits no code). The ids are `OTS0029` to `OTS0036`; the
message starts with the code of `spec/catalog.md` section 12, so one id covers a family:

| Id | Family | Codes of the format |
| --- | --- | --- |
| OTS0029 | `catalog-info` | the options are missing or malformed |
| OTS0030 | `catalog-name` | `invalid-type-name`, `reserved-type-name`, `reserved-type-parameter-name`, `name-case-collision`, `parameter-shadows-type`, `reserved-member-name`, `reserved-word`, `member-named-as-its-type`, `member-named-as-type-parameter`, `invalid-name` (an enum member), `duplicate-type-name` (two types with one namespace and name), `invalid-name` (a namespace), `generated-name-collision` (a type named like a namespace), and the two names that only the C# contract-type generator refuses (`ClosedUseRoots` and the Windows device names, S2b-Q6) as `reserved-type-name` |
| OTS0031 | `catalog-enum` | `duplicate-enum-value`, `flags-negative-value`, an enum with no member (`schema`) |
| OTS0032 | `invalid-text` | OT-CAT-011 on a description, and on a string `clientDefault` (one line, 256 UTF-16 code units, no TAB) |
| OTS0033 | `catalog-generic` | `generic-argument-is-collection`, `nullable-type-parameter`, `type-nesting-too-deep`, `non-regular-generic`, `generic-instantiation-limit`, an expression longer than 4,096 characters (`schema`), more than 1,024 closed uses (`schema`), `invalid-map-key` (a key that is not `string` or `System.Guid`; a type parameter is refused as a key even when every closure gives a Guid, because the template is written once), `invalid-type-expression` (a type with no expression), and a type nested in a generic type (`schema`: the closed use `Outer<int>.Inner` would be written as `Inner` and lose `T`) |
| OTS0034 | `catalog-union` | a generic union or a union with a parent (`schema`), `case-not-object` (a generic case), `union-subtype-not-case`, `case-of-two-unions` |
| OTS0035 | `uninhabitable-type` | OT-CAT-023 |
| OTS0036 | `client-default` | OT-CAT-110: `client-default-missing`, `client-default-not-constant`, `client-default-ineligible`, `client-default-undeclared`, `client-default-kind`, `client-default-range`. `[ClientDefault]` (`OpenTransport.Serialization.ClientDefaultAttribute`, no arguments) marks a request member whose initializer is the catalog `clientDefault`. Reachability (OT-CAT-111) is CatalogCheck's. |

`parent-not-abstract` needs no id of its own: S2 already refuses a contract record that is not sealed and not an abstract union
base (`OTS0015`), and a parent has to be a contract record. `non-regular-generic` is reachable (`Node<T>` naming `Node<int>` is finite
for S2, which closes `Node<string>`, then `Node<int>`, and the format refuses it); a template that grows (`Node<T>` naming `Node<List<T>>`)
is stopped by S2 first (`OTS0028`).

Faults the C# language cannot produce (`duplicate-parameter`, `parent-cycle`, `unknown-type`, `arity-mismatch`,
`duplicate-case-id`, `invalid-position`, `case-order`, `union-tag`, `duplicate-closed-use`, `closed-use-order`,
`redundant-closed-use`) are impossible by construction and are guarded by the CatalogCheck proof, not by a diagnostic. The
service rules have nothing to check (no service). The name lists of OT-CAT-091 to 094 are copied into Core, with a test that
fails when they differ from the reader of S7 (S2b-Q7).

## Proof

1. **CatalogCheck**: every catalog the tests emit (the objects mirror, the rich round trip, a catalog of every kind, the AOT
   smoke contracts) is run through the spec repository's `tools/CatalogCheck` CLI (`file <catalog>`), built from a
   `git archive` of the spec checkout (`OPENTRANSPORT_SPEC`, else the sibling checkout) into the worktree's ignored
   `artifacts`, never in the spec checkout. The S7 strict reader accepts the same files (`services` empty).
2. **Parity**: the C# mirror of `vectors/fixture.opentransport.json` (the contracts of `FixtureContracts.cs`) yields a
   catalog equal to `conformance/catalog/objects.catalog.json`, compared as JSON documents after canonical ordering. For
   `rich.catalog.json` the mirror is the S7 output of that very catalog (the contract types of `E2E.Rich`, written by the
   independent tool from the fixture): the writer's catalog of those types equals the fixture's types and `closedUses`;
   `services` are out of scope and `description` and `obsolete` are compared separately (S2b-Q2).
3. **Round trip**: contracts, catalog (S2b, a file written at build time by the mechanism above), DTO source (S7 from the
   tree), compile with S2, and all 192 cases of `objects.json` run on both wires through the regenerated DTOs and codecs.
4. **Determinism**: two runs, byte-identical; the same contracts under other file names and paths, in another assembly and with
   the declarations in the reverse order, write the same text.
5. **AOT**: `tests/AotSmoke` sets the options and `OpenTransportCatalog.Json` is read in the published binary; 0 warnings.
6. **Diagnostics**: every `OTS0029` to `OTS0036` code with its exact message and a positive source that is accepted; every code
   the writer reports is a code of `refusals.json`, and the reference check refuses the format's own case for each of them, so
   the diagnostic is the format's rule and not the writer's taste (a catalog that the writer would have written for a contract
   nested in a generic type is refused by CatalogCheck too).
7. **No invalid catalog, no defect** (round 1): a corpus of the suite's contracts, the plausible ones and every refused one runs
   through the generator; each gives a catalog that CatalogCheck and the strict reader accept, or an `OTS` error and no catalog,
   and none gives `OTS0027`.

## What was built, against this note

| Piece | Where |
| --- | --- |
| `TypeExpr`, the document model, the builder, the rules, the JSON text, the emitter | `src/OpenTransport.Serialization.Generator.Core/Type*.cs`, `Catalog*.cs` |
| `WireGenerator.Generate(compilation, roots, catalog)`, `CatalogInfo`, `CatalogOutput`, `GenerationResult.Catalog`, `OTS0029` to `OTS0036` | Core (PublicAPI baseline) |
| The options, `CompilerVisibleProperty`, the extract target | `src/OpenTransport.Serialization.Generator/build/OpenTransport.Serialization.Generator.targets` (in the package) |
| `opentransport-gen extract-catalog` | `src/OpenTransport.ClientGenerator/Emit/CatalogExtractor.cs`, `OTG0010 no-catalog` |
| The loop as a build | `tests/OpenTransport.CatalogWriter.Contracts` (contracts, catalog file) and `tests/OpenTransport.CatalogWriter.E2E` (contract types from that file, 192 of 192) |

### Deviations from the note

- The model of the document (`CatalogObject`, `CatalogUnion`, `CatalogEnum`, `CatalogMember`) is internal to Core and the public walk
  result (`WireObject`, `WireNode`, `WireKind`) did not change: the type expressions are built from the member symbols
  (`TypeExpressions.From`), so no open-generic node kind is needed in the walk. Positions and orders still come from the walk.
- The raw-string delimiter is always three quotes (the text cannot hold a run of three, see `CatalogEmitter`).
- `OTS0034` has no `parent-not-abstract` (above); `OTS0033` also reports `schema` for a catalog of more than 1,024 closed uses.
- The shipped file is one `.targets` (properties, items and target), not a props and a targets.
