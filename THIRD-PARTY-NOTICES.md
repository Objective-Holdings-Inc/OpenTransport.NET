# Third-party notices

## OpenAPI Specification 3.2 JSON Schema

- Files: `tests/OpenTransport.OpenApi.Tests/Vendor/openapi-3.2-schema.json`,
  `openapi-3.2-dialect.json`, `openapi-3.2-meta.json`
- Source: <https://spec.openapis.org/oas/3.2/schema/2025-09-17> and the dialect
  and meta documents of the same date
- Licence: Apache License 2.0
- Copyright: The Linux Foundation / OpenAPI Initiative

Used only as the instance schema for tests of emitted OpenAPI 3.2 documents.
The emitter does not ship these files in the `OpenTransport.OpenApi` package.

## Vendored process skills (`.agents/skills`)

- Project: <https://github.com/mattpocock/skills>
- Licence: MIT
- Copyright: Copyright (c) 2026 Matt Pocock
- Base: commit `abeeaf95660ba9e8b7c753eb38f441ca707a8823` (recorded per skill in `skills-lock.json`).

These 24 skills are copies of the upstream files, byte for byte (checked against the git tree of that commit):
`ask-matt`, `code-review`, `codebase-design`, `diagnosing-bugs`, `domain-modeling`, `grill-me`, `grill-with-docs`, `grilling`, `handoff`, `implement`, `improve-codebase-architecture`, `prototype`, `research`, `setup-matt-pocock-skills`, `tdd`, `teach`, `to-questionnaire`, `to-spec`, `to-tickets`, `triage`, `wait-what`, `wayfinder`, `wizard`, `writing-for-agents`.
They are not part of the Software under the Objective Holdings Source-Available License (`LICENSE.md`, Section 11), carry
no header of ours, and stay under the MIT License below. The other skills in the folder
(`ot-review-quality`, `ot-review-security`) were written by Objective Holdings Inc. and are under `LICENSE.md`.

The licence text of the upstream project, as published in its repository:

```text
MIT License

Copyright (c) 2026 Matt Pocock

Permission is hereby granted, free of charge, to any person obtaining a copy
of this software and associated documentation files (the "Software"), to deal
in the Software without restriction, including without limitation the rights
to use, copy, modify, merge, publish, distribute, sublicense, and/or sell
copies of the Software, and to permit persons to whom the Software is
furnished to do so, subject to the following conditions:

The above copyright notice and this permission notice shall be included in all
copies or substantial portions of the Software.

THE SOFTWARE IS PROVIDED "AS IS", WITHOUT WARRANTY OF ANY KIND, EXPRESS OR
IMPLIED, INCLUDING BUT NOT LIMITED TO THE WARRANTIES OF MERCHANTABILITY,
FITNESS FOR A PARTICULAR PURPOSE AND NONINFRINGEMENT. IN NO EVENT SHALL THE
AUTHORS OR COPYRIGHT HOLDERS BE LIABLE FOR ANY CLAIM, DAMAGES OR OTHER
LIABILITY, WHETHER IN AN ACTION OF CONTRACT, TORT OR OTHERWISE, ARISING FROM,
OUT OF OR IN CONNECTION WITH THE SOFTWARE OR THE USE OR OTHER DEALINGS IN THE
SOFTWARE.
```
