# OpenTransport.OpenApi

Turns an OpenTransport catalog (format 1.0 or 1.1) into an OpenAPI 3.2 JSON document. The mapping is
`docs/design/openapi.md`. Native AOT and trim clean, no reflection, deterministic bytes.

```csharp
var bytes = OpenApiEmitter.Emit(catalogUtf8, new OpenApiEmitOptions { Servers = ["/"] });
```

A consuming project sets `OpenTransportOpenApiOutput` (a path relative to the project). After
the catalog extract, `opentransport-gen emit-openapi` writes the file. Nothing of this runs
inside a started service. `GetOpenTransportOpenApi` returns that file after the build.
`MapOpenTransportDocument` / `MapOpenTransportDocumentFile` on
`OpenTransport.Session.WebSocket` serve it with a SHA-256 ETag.

## License

`OpenTransport.OpenApi` is **source-available** under the
[Objective Holdings Source-Available License 1.0](https://github.com/Objective-Holdings-Inc/OpenTransport.NET/blob/main/LICENSE.md) (`LicenseRef-Objective-Holdings-SAL-1.0`). It is not open
source.

- **Free to use** as a dependency of your own product or service, for individuals and for organizations whose group
  (the organization plus every company it controls, is controlled by, or shares control with), in its last completed
  fiscal year, had gross revenue of US$30 million or less **and** raised US$30 million or less in equity or debt
  financing.
- **Commercial license required** if either figure is above US$30 million. You have 90 days after the end of the fiscal
  year in which you crossed it. Contact `licensing@git.objective.holdings`.
- **No forks, ports or competing libraries**, for anyone, except a temporary fork used only to send us a pull request.
- **Contributions welcome** under our [Contributor License Agreement](https://github.com/Objective-Holdings-Inc/OpenTransport.NET/blob/main/CLA.md). See [CONTRIBUTING.md](https://github.com/Objective-Holdings-Inc/OpenTransport.NET/blob/main/CONTRIBUTING.md).

This summary is not the license. [LICENSE.md](https://github.com/Objective-Holdings-Inc/OpenTransport.NET/blob/main/LICENSE.md) is the binding text.

Versions published before 2026-12-29 (up to commit `8456708382b5a5109acb736523b5cb148bc617fe`) were released under the MIT License and remain
under it, for those versions only.
