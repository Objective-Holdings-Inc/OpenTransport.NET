# OpenTransport.NET

The .NET implementation of [OpenTransport](https://github.com/Objective-Holdings-Inc/OpenTransport):
strict, hard-coded serialization (MessagePack and JSON), the server pipeline, the client and the
generators. Fully Native AOT compatible; usable as a library built into other projects.

Status: **pre-release**. The source is public under the MIT license; no package is published yet. Packages are published by the release process in [docs/release.md](docs/release.md).

## Layout

| Path | What |
| --- | --- |
| `src/OpenTransport.Serialization` | the strict readers and writers for every slot kind (no options), the IEEE number types, the vector runner support |
| `src/OpenTransport.Session` | session protocol 1: frame codec, control handshake and refresh, abstract duplex transport (no QUIC) |
| `src/OpenTransport.Session.WebTransport` | that session over WebTransport; this repo compiles it against a sibling OpenTransport.Quic checkout (`docs/design/session-webtransport.md`). An adopter uses the local folder from `Scripts/PackAll.cs` (`docs/adoption.md`) |
| `src/OpenTransport.Session.WebSocket` | that session over a WebSocket (`docs/design/session-websocket.md`). The core session project stays free of ASP.NET Core |
| `src/OpenTransport.Session.Rest` | REST projection of session protocol 1 (OT-SES-800 to OT-SES-840). References ASP.NET Core; does not reference OpenTransport.Quic or WebTransport |
| `src/OpenTransport.Serialization.Generator` | the build-time generator of the strict JSON and MessagePack codecs of `[DataContract]` types, and, when asked, of their catalog (analyzer-only package; `docs/design/catalog-writer.md`) |
| `src/OpenTransport.OpenApi` | OpenAPI 3.2 document from a catalog of format 1.0 (`docs/design/openapi.md`); Native AOT, no reflection |
| `src/OpenTransport.ClientGenerator` | `opentransport-gen`: the C# contract types (immutable records) of a catalog, for the generator above, `extract-catalog`, and `emit-openapi`; see its README |
| `samples/Notes` | a notes service and client: the pieces an adopter wires (`docs/adoption.md`) |
| `Scripts/PackAll.cs` | packs the pinned libraries into `.artifacts/packages`. It does not publish |
| `tests/` | TUnit tests, the shared vector runner, `AotSmoke` |
| `DESIGN-LOCK.md` | decisions that change only with the owner's say-so |

The spec, the slot table and the vectors live in the sibling repository `OpenTransport`
(`/repos/OpenTransport` beside this clone; the vector runner finds it through the `OPENTRANSPORT_SPEC`
environment variable or the sibling folder). The tests are written against the spec commit in
`build/spec-pin.txt`, and a sibling checkout at another commit, or at that commit with edited files, fails
with that commit named (older, newer, diverged or modified).

## Publishing a catalog from contract types

```xml
<PropertyGroup>
  <OpenTransportCatalogTitle>Notes API</OpenTransportCatalogTitle>
  <OpenTransportCatalogVersion>1.0</OpenTransportCatalogVersion>
  <OpenTransportCatalogOutput>wwwroot/help/v1/spec.json</OpenTransportCatalogOutput>
  <OpenTransportOpenApiOutput>wwwroot/help/v1/openapi.json</OpenTransportOpenApiOutput>
</PropertyGroup>
```

With `OpenTransport.Serialization.Generator` referenced, the catalog of every `[DataContract]` type is the constant
`OpenTransport.Serialization.Generated.OpenTransportCatalog.Json` (serve it or write it; no reflection), and the file is written after
the compile by `opentransport-gen extract-catalog` (a local tool). A contract the catalog format refuses is an `OTS0029` to
`OTS0036` error, never an invalid catalog. Services are not in this catalog (`services` is `[]`; the server generator adds them).
A `[ClientDefault]` marker (OT-CAT-110) writes `clientDefault` from the member's constant initializer; it changes no wire form.
`GetOpenTransportCatalog` and `GetOpenTransportOpenApi` return the emitted files. Serve them with
`MapOpenTransportDocument` / `MapOpenTransportDocumentFile` (`OpenTransport.Session.WebSocket`).

## Build

```text
dotnet tool restore
dotnet csharpier check .
dotnet build
dotnet test --max-parallel-test-modules 1
```

Every gate runs in CI and locally. Licence: MIT.
