# OpenTransport.OpenApi

Turns an OpenTransport catalog (format 1.0) into an OpenAPI 3.2 JSON document. The mapping is
`docs/design/openapi.md`. Native AOT and trim clean, no reflection, deterministic bytes.

```csharp
var bytes = OpenApiEmitter.Emit(catalogUtf8, new OpenApiEmitOptions { Servers = ["/"] });
```

A consuming project sets `OpenTransportOpenApiOutput` (a path relative to the project). After
the catalog extract, `opentransport-gen emit-openapi` writes the file. Nothing of this runs
inside a started service. `GetOpenTransportOpenApi` returns that file after the build.
`MapOpenTransportDocument` / `MapOpenTransportDocumentFile` on
`OpenTransport.Session.WebSocket` serve it with a SHA-256 ETag.
