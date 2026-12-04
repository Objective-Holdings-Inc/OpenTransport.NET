# Vendored OpenAPI 3.2 JSON Schema

These files are the official OpenAPI 3.2 schemas, retrieved on 2026-12-04 from
`spec.openapis.org`. They are **not** authored here.

| File | Source |
| --- | --- |
| `openapi-3.2-schema.json` | <https://spec.openapis.org/oas/3.2/schema/2025-09-17> |
| `openapi-3.2-dialect.json` | <https://spec.openapis.org/oas/3.2/dialect/2025-09-17> |
| `openapi-3.2-meta.json` | <https://spec.openapis.org/oas/3.2/meta/2025-09-17> |

Licence: Apache License 2.0 (the OpenAPI Specification). See
`THIRD-PARTY-NOTICES.md` at the repository root.

The document schema describes OpenAPI 3.2 documents **without** nested Schema
Object validation. Tests that evaluate an emitted document against
`openapi-3.2-schema.json` prove the document grammar (info, paths, operations,
components, specification extensions), not that every nested schema is a valid
JSON Schema 2020-12 document.
