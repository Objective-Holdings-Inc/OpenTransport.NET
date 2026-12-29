# File header (Objective Holdings Source-Available License 1.0)

Put this header at the top of every source file this repository owns.

Never put it on a third-party file (vendored or copied code, copied agent skills, `.editorconfig`): those keep their original header
unchanged and are listed in `THIRD-PARTY-NOTICES.md`. Keep a generated file's generator banner; add the header to the
generator template instead, so generated output carries it.

C# (and Dart, Rust, Swift, Kotlin, C, C++, Objective-C, TypeScript, JavaScript):

```text
// Copyright (c) <year> Objective Holdings Inc.
// SPDX-License-Identifier: LicenseRef-Objective-Holdings-SAL-1.0
// Source-available, not open source. Use is subject to LICENSE.md in the repository root.
```

Shell, PowerShell, YAML, TOML, CMake, GN, Dockerfile:

```text
# Copyright (c) <year> Objective Holdings Inc.
# SPDX-License-Identifier: LicenseRef-Objective-Holdings-SAL-1.0
# Source-available, not open source. Use is subject to LICENSE.md in the repository root.
```

XML, MSBuild (`.props`, `.targets`, `.csproj`), `.slnx`, XAML, HTML:

```text
<!--
  Copyright (c) <year> Objective Holdings Inc.
  SPDX-License-Identifier: LicenseRef-Objective-Holdings-SAL-1.0
  Source-available, not open source. Use is subject to LICENSE.md in the repository root.
-->
```

## Rules

- The year is the year the file was first created. Do not change it when the file is edited.
- In a file with a shebang (`#!`), the header goes on the line after the shebang. In a `Dockerfile` with a leading
  `# syntax=` parser directive, the header goes on the line after that directive.
- In a C# file, the header goes before `#nullable`, `#pragma` and every `using`. In a file-based app, it goes before every
  `#:` directive.
- Files that cannot carry a comment (JSON, lock files, `PublicAPI.*.txt`) carry no header; documents (Markdown) carry no
  header by choice.
- The SPDX identifier is `LicenseRef-Objective-Holdings-SAL-1.0`. SPDX has no identifier for this license, so a
  `LicenseRef-` reference is the only correct form. Third-party files keep their own identifiers.
