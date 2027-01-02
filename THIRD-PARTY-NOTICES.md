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

## Unicode Character Database 17.0.0 (the joiner sets of the catalog text rule)

- File: `src/OpenTransport.ClientGenerator/Catalog/JoinerContexts.cs` (the sets of code points of `spec/free-text-joiners.json`
  of the OpenTransport specification, derived from `UnicodeData.txt` (Canonical_Combining_Class 9),
  `extracted/DerivedJoiningType.txt` (Joining_Type) and `emoji/emoji-data.txt` (Extended_Pictographic))
- Source: <https://www.unicode.org/Public/17.0.0/ucd/>
- Licence: Unicode License V3 (SPDX Unicode-3.0), the text of <https://www.unicode.org/license.txt>:

```text
UNICODE LICENSE V3

COPYRIGHT AND PERMISSION NOTICE

Copyright © 1991-2026 Unicode, Inc.

NOTICE TO USER: Carefully read the following legal agreement. BY
DOWNLOADING, INSTALLING, COPYING OR OTHERWISE USING DATA FILES, AND/OR
SOFTWARE, YOU UNEQUIVOCALLY ACCEPT, AND AGREE TO BE BOUND BY, ALL OF THE
TERMS AND CONDITIONS OF THIS AGREEMENT. IF YOU DO NOT AGREE, DO NOT
DOWNLOAD, INSTALL, COPY, DISTRIBUTE OR USE THE DATA FILES OR SOFTWARE.

Permission is hereby granted, free of charge, to any person obtaining a
copy of data files and any associated documentation (the "Data Files") or
software and any associated documentation (the "Software") to deal in the
Data Files or Software without restriction, including without limitation
the rights to use, copy, modify, merge, publish, distribute, and/or sell
copies of the Data Files or Software, and to permit persons to whom the
Data Files or Software are furnished to do so, provided that either (a)
this copyright and permission notice appear with all copies of the Data
Files or Software, or (b) this copyright and permission notice appear in
associated Documentation.

THE DATA FILES AND SOFTWARE ARE PROVIDED "AS IS", WITHOUT WARRANTY OF ANY
KIND, EXPRESS OR IMPLIED, INCLUDING BUT NOT LIMITED TO THE WARRANTIES OF
MERCHANTABILITY, FITNESS FOR A PARTICULAR PURPOSE AND NONINFRINGEMENT OF
THIRD PARTY RIGHTS.

IN NO EVENT SHALL THE COPYRIGHT HOLDER OR HOLDERS INCLUDED IN THIS NOTICE
BE LIABLE FOR ANY CLAIM, OR ANY SPECIAL INDIRECT OR CONSEQUENTIAL DAMAGES,
OR ANY DAMAGES WHATSOEVER RESULTING FROM LOSS OF USE, DATA OR PROFITS,
WHETHER IN AN ACTION OF CONTRACT, NEGLIGENCE OR OTHER TORTIOUS ACTION,
ARISING OUT OF OR IN CONNECTION WITH THE USE OR PERFORMANCE OF THE DATA
FILES OR SOFTWARE.

Except as contained in this notice, the name of a copyright holder shall
not be used in advertising or otherwise to promote the sale, use or other
dealings in these Data Files or Software without prior written
authorization of the copyright holder.
```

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

## AG-UI 1.0 invalid fixtures (`tests/OpenTransport.AGUI.Tests/Fixtures/ag-ui`)

- Project: <https://github.com/ag-ui-protocol/ag-ui>
- Licence: MIT
- Copyright: Copyright (c) 2025
- Base: commit `3cd41f922185583e56930bae48e1f56b68e21747`
  (`spec/1.0/fixtures/{RunAgentInput,UserMessage,ToolMessage,ResumeEntry,Tool}/invalid/*.json`,
  excluding `*.expect.json`).

Copied into the test project to prove the server adapter refuses schema-invalid `RunAgentInput` with
400 before the agent handler starts. They are a Third-Party Component and stay under the MIT License
below (same text as published in the upstream repository).

## AG-UI 1.0 conformance streams (`tests/OpenTransport.AGUI.Tests/Fixtures/ag-ui/conformance/streams`)

- Project: <https://github.com/ag-ui-protocol/ag-ui>
- Licence: MIT
- Copyright: Copyright (c) 2025
- Base: commit `3cd41f922185583e56930bae48e1f56b68e21747`
  (`spec/1.0/conformance/streams/*.json`, including `MANIFEST.txt`).

Copied into the test project to replay the 68 shared conformance streams through a real OpenTransport
session into `AGUIChatClient` / `AGUISessionTransport`. They are a Third-Party Component and stay
under the same MIT License text as the invalid fixtures above:

```text
MIT License

Copyright (c) 2025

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
