# OpenAPI 3.2 emitter

Status: built (slice C1). The catalog writer (S2b) already emits format 1.0 JSON at build
time. This package turns that catalog into an OpenAPI 3.2 document, also at build time,
with no service running. OpenEndpoints.Merge later joins that document with REST
documents; this repository ships no merge logic.

## Writer: `System.Text.Json.Nodes`, not Microsoft.OpenApi

The library depends on `System.Text.Json.Nodes` only. Microsoft.OpenApi 3.x was considered
for writing 3.2 and rejected:

1. OpenEndpoints.Merge reads and writes `JsonNode` trees so unknown `x-` members survive
   and numbers keep their text. Matching that form is what the merge uses to de-duplicate
   schemas by name and canonical JSON.
2. The OpenTransport plan (section 4.3) left Microsoft.OpenApi's 3.2 *write* support
   unverified. A hand-written `JsonObject` has a known 3.2 shape.
3. Deterministic bytes (ordinal keys, `\n`, UTF-8 without a BOM, no timestamps) are an
   insertion-order walk of `JsonObject`. The Microsoft.OpenApi writer does not guarantee
   that.
4. The packable library is Native AOT and trim clean. `System.Text.Json.Nodes` is in the
   shared framework; Microsoft.OpenApi is another package and a reflection-friendly DOM.

Tests vendor the official OpenAPI 3.2 JSON Schema
(`https://spec.openapis.org/oas/3.2/schema/2025-09-17`, Apache-2.0) and evaluate each
emitted document against it. That schema describes documents *without* nested Schema
Object validation; it proves the document grammar (info, paths, operations, components,
extensions), not that every nested schema is a valid 2020-12 schema.

## Mapping tables

Slot forms come from `spec/slots.json` `openapi.schema`. Every one of the 27 leaf kinds
has a REST form. Unions, lists, maps, objects, generics, flags, enums and nullable are
the composite rows of the same table. No slot is unmapped.

### Leaf kinds (`components.schemas` inline, or a path-parameter schema)

| Catalog kind | OpenAPI schema (the slot table, abbreviated) |
| --- | --- |
| `int8` … `int64`, `uint8` … `uint64` | `type: integer`, `format` the kind, `minimum`/`maximum`, `x-opentransport-kind`, `x-opentransport-exact` |
| `int128`, `uint128` | `type: integer`, min/max as JSON numbers (not text), `x-opentransport-kind`, `x-opentransport-exact` |
| `binary16`, `binary128`, `decimal32`, `decimal64` | `type: number`, `x-opentransport-kind`, `x-opentransport-exact` |
| `binary32` | `type: number`, `format: float` |
| `binary64` | `type: number`, `format: double` |
| `decimal128` | `type: number`, `format: decimal128` |
| `boolean` | `type: boolean` |
| `string` | `type: string` |
| `bytes` | `type: string`, `contentEncoding: base64` |
| `uuid` | `type: string`, `format: uuid`, lowercase canonical pattern |
| `uri` | `type: string`, `format: uri`, `maxLength: 8192` and the exact ECMA-262 `pattern` of the grammar (OT-WIRE-420; the pattern needs lookahead) |
| `datetime` | `type: string`, `format: date-time`, RFC 3339 six-fraction pattern |
| `date` | `type: string`, `format: date` |
| `time` | `type: string`, `format: time`, six-fraction pattern |
| `duration` | `type: integer`, `format: int64` (microseconds; OT-WIRE duration) |
| `json` | `{ "x-opentransport-kind": "json" }` only (empty schema = any) |

### Composites

| Catalog | OpenAPI |
| --- | --- |
| `enum` | `type: integer`, `enum` the values, `x-enum-varnames` the names, underlying min/max |
| `flags` | `type: integer`, `x-opentransport-flags` the members, `x-opentransport-kind: flags` |
| `list<T>` | `type: array`, `items` the inner schema, `x-opentransport-kind: list` |
| `map<V>` | `type: object`, `additionalProperties` the value schema |
| `map<uuid,V>` | the map schema plus `propertyNames` equal to the uuid leaf schema |
| `object` | `$ref` to `#/components/schemas/{Name}`; the schema has every member of the parent chain in position order (`$type` first on a union case), `required` every member, `additionalProperties: false`, `x-opentransport-member-order` |
| `union` | `oneOf` of the cases, `discriminator.propertyName: $type`, `mapping`, 3.2 `defaultMapping` (first case id). Union `members` are the first level of every case |
| protocol `Problem` | `detail` (`anyOf` string and null), `errors` (`list` of `ProblemError`), `status` (int32 plus the OT-SES-401 enum), `title` string, `type` string; every member required; `additionalProperties: false`. A catalog type of the same name is refused unless it is this object |
| protocol `ProblemError` | `message` string, `path` string; same closed-object rules as `Problem` |
| closed generic | expanded schema named `Name_Arg_Arg`, plus `x-opentransport-generic: { template, args }` |
| open generic template | `components.schemas.{Name}` with `$defs` / `$dynamicAnchor` / `$dynamicRef` for each parameter and `x-opentransport-generic-template` |
| `nullable<T>` | `anyOf: [ inner, { "type": "null" } ]` (the slot table; OpenEndpoints' `type: ["string","null"]` is not used) |

Nullable follows **slots.json**, not OpenEndpoints section 2.2. Merge de-duplicates by
schema *name* of DTOs; nullable is inline, so the two forms never collide on a named
schema. Named DTO schemas stay `Name_Arg_Arg` so merge can de-dupe them.

### REST projection (`spec/session.md` §10, OT-SES-800 to 840)

| Shape | REST | OpenAPI |
| --- | --- | --- |
| `unary` listing `rest` | `<method> /<composed path>` | that method, JSON and MessagePack bodies |
| `server-stream` listing `rest` | POST or PATCH | request is the item (JSON/MessagePack); response is frames |
| `client-stream` listing `rest` | POST or PATCH | request is frames; response is the item (JSON/MessagePack) |
| `duplex` | not projected (405) | path item, no HTTP method, `x-opentransport.sessionKey` |
| `push` | not projected (405) | path item, no HTTP method, `x-opentransport.sessionKey` |
| `unary`, `server-stream` or `client-stream` of a hub listing the session pair only (OT-CAT-061) | not projected (405) | omitted: no path item, and no tag for a hub with nothing else written (`session.md` 10.7) |
| client channel `<hub>/client` | protocol, not an operation | omitted |

Unprojected path items exist so a reader of the document sees every duplex and push operation of the catalog; a
session-only operation of a hub is the exception, since it is not part of the REST surface the document describes.
405 is implied and never listed as a method or a response (OT-CAT-063, OT-SES-800).
The session key is the operation key: the composed path
`join(service.pattern, hub.pattern, operation.pattern)`.

Media types (OT-SES-810):

| Body | Types |
| --- | --- |
| one value | `application/json`, `application/msgpack` |
| a direction of frames | `application/vnd.opentransport.json-frames`, `application/vnd.opentransport.msgpack-frames` |
| a problem | `application/problem+json`, `application/problem+msgpack` |

A frames media type carries the item schema only in `x-opentransport-frames.item`. It
does not set `schema`. A server-stream request and a client-stream response stay
`application/json` and `application/msgpack`.
GET and DELETE have no request body. Success is **200** for every method (OT-SES-820;
OpenEndpoints' 202 for POST does not apply here). Problems: every listed status plus
400, 401, 403, 404, 413, 429, 500 and 503, protocol `Problem` / `ProblemError`
(`session.md` section 3.3). A catalog type named `Problem` or `ProblemError` is
refused unless it is that protocol object.

Path parameters are the kinds with a canonical URL text (OT-CAT-062): integers,
`boolean`, `string`, `uuid`, `date`, `time`, `datetime`, enum names. No query, header,
cookie or form parameters.

### Security

Every projected operation has `security: [{ bearer: [] }]`, except an operation the catalog marks
anonymous (`security.anonymous`, OT-CAT-120): it has the empty requirement `security: []` and no
`x-roles`, since an anonymous operation has no roles (OT-CAT-121; `session.md` 10.7). `x-roles` is
the effective role list when it is present and non-empty. Absent roles = authenticated, no role
gate. Empty `roles` = no role gate (OT-CAT-8.2). The marker is read from the operation only; an
operation with no `security` is never written as `security: []`.

### Names

| Thing | Rule |
| --- | --- |
| schema | the type `name`; closed generic `Name_Arg_Arg` (`Page_Note`, `QueryResultDto_ContactDto_ContactFields`) |
| `operationId` | `Pascal(service.id)_Pascal(hub.id)_{name}` for a hub operation, else `Pascal(service.id)_{name}` |
| tags | the hub id, else the service id |
| generic extension key | `x-opentransport-generic` (not `x-openendpoints-generic`); merge treats both as one concept |

`Pascal(s)` splits on `-`, uppercases the first letter of each part, joins.

`info.title` and `info.version` come from the catalog. `servers` come from
`OpenTransportOpenApiServers` (semicolon-separated URLs); with none set the document has no
`servers` and names no host or port. The document is
`openapi: "3.2.0"` with `jsonSchemaDialect` the OAS 3.2 dialect URI.

## Build

A project that sets `OpenTransportOpenApiOutput` (a path relative to the project, for
example `wwwroot/help/v1/openapi.json`) gets the file after the catalog extract.
The path is confined to the project directory (a `..` escape is `OTG0009`). The same
confinement applies to `OpenTransportCatalogOutput`. Confinement matches
`DocumentPath.Inside` (trailing separators trimmed, ordinal-ignore-case on Windows).
`opentransport-gen emit-openapi` is the tool the target runs.

`OpenTransport.DocumentOutput.targets` is shared by `OpenTransport.Serialization.Generator`
and `OpenTransport.Server.Generator`. `GetOpenTransportCatalog` and `GetOpenTransportOpenApi`
return the emitted files for a multi-service merge. User-chosen catalog and OpenAPI files
are copied to the build output and publish directories.

A host that already references `OpenTransport.Session.WebSocket` can serve those files with
`MapOpenTransportDocument(pattern, json)` or `MapOpenTransportDocumentFile(pattern, filePath)`:
the bytes are loaded once, hashed with SHA-256, and sent with `Cache-Control: no-cache` and a
strong ETag. A matching `If-None-Match` is 304. Nothing is generated while the service runs.

## What is unprojected

Duplex operations, push operations, the client channel, and the unary, server-stream and
client-stream operations of a hub that list the session pair only. They are in the catalog
and, for duplex and push, in the OpenAPI document as path items without methods; a session-only
operation is not in the document. The client channel is protocol and is not an OpenAPI path.
