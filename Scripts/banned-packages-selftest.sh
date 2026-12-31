#!/usr/bin/env bash
# Copyright (c) 2026 Objective Holdings Inc.
# SPDX-License-Identifier: LicenseRef-Objective-Holdings-SAL-1.0
# Source-available, not open source. Use is subject to LICENSE.md in the repository root.
# Self-check of Scripts/BannedTerms.cs: the banned-package scan and the banned-term scan. It builds throwaway git
# repositories under a temporary folder, one per form, runs the gate in each and checks its exit code and its file:line
# output:
#   each reference form is a hit (exit 1), a clean repository passes, and a missing OT_BANNED_TERMS neither skips
#   the package scan (a hit still exits 1) nor passes a clean run (exit 2); --packages-only needs no pattern.
#   the term cases: a term is a hit in a text file, with or without a NUL byte, in a file of a binary extension that
#   holds no NUL byte, split by a NUL byte, and in UTF-16 with and without a byte order mark; a binary file with a NUL
#   byte is skipped, but a UTF-16 or UTF-32 file with its byte order mark is scanned whatever its extension; a non-ASCII
#   term is a hit in Latin-1, in Windows-1252 and in UTF-16 without a byte order mark; a file that is not valid UTF-8 and
#   holds no term passes; a UTF-16 file without a byte order mark and with CRLF line breaks reports its term once,
#   on the line the term is on.
# Usage: Scripts/banned-packages-selftest.sh     exit 0 when every case holds.
set -u
script="$(cd "$(dirname "$0")" && pwd)/BannedTerms.cs"
root=$(mktemp -d)
trap 'rm -rf "$root"' EXIT
failures=0

# new_repo <name>: an empty git repository holding a copy of the gate. Project files of a case go in their own
# folders: `dotnet <file>.cs` refuses to run in a folder that holds two project files.
new_repo() {
  local dir="$root/$1"
  mkdir -p "$dir/Scripts"
  cp "$script" "$dir/Scripts/BannedTerms.cs"
  git -C "$dir" init -q
  echo "$dir"
}

# expect <name> <dir> <exit> <output-grep> <args...>
expect() {
  local name=$1 dir=$2 want=$3 match=$4
  shift 4
  local out got
  out=$(cd "$dir" && git add -A && dotnet Scripts/BannedTerms.cs "$@" 2>&1)
  got=$?
  if [ "$got" != "$want" ] || ! grep -q -- "$match" <<<"$out"; then
    echo "FAIL $name: exit $got (want $want), output: $out"
    failures=$((failures + 1))
  else
    echo "ok   $name"
  fi
}

export OT_BANNED_TERMS='no-such-term-in-the-selftest'

d=$(new_repo multiline)
printf '<Project>\n  <ItemGroup>\n    <PackageReference\n      Version="8.0.0"\n      Include="FluentAssertions" />\n  </ItemGroup>\n</Project>\n' > "$d/A.csproj"
expect "element over lines, Include after Version" "$d" 1 "A.csproj:5: banned package FluentAssertions"

d=$(new_repo list)
printf "<Project><ItemGroup><PackageReference Include='xunit;FluentAssertions' /></ItemGroup></Project>\n" > "$d/A.csproj"
expect "a ; list in single quotes" "$d" 1 "banned package FluentAssertions"

d=$(new_repo prefix)
printf '<Project><ItemGroup><PackageVersion Include="FluentAssertions.Json" Version="8" /></ItemGroup></Project>\n' > "$d/Directory.Packages.props"
expect "an id that starts with the banned id" "$d" 1 "banned package FluentAssertions.Json"

d=$(new_repo update)
printf '<Project><ItemGroup><GlobalPackageReference Update="fluentassertions" /></ItemGroup></Project>\n' > "$d/A.targets"
expect "Update, lower case, GlobalPackageReference" "$d" 1 "A.targets:1: banned package fluentassertions"

d=$(new_repo fsproj)
mkdir -p "$d/fs" "$d/vb"
printf '<Project><ItemGroup><PackageReference Include="FluentAssertions" /></ItemGroup></Project>\n' > "$d/fs/A.fsproj"
printf '<Project><ItemGroup><PackageReference Include="FluentAssertions" /></ItemGroup></Project>\n' > "$d/vb/B.vbproj"
expect "fsproj and vbproj" "$d" 1 "banned-packages: 2 hit(s)"

d=$(new_repo lock)
printf '{\n  "dependencies": {\n    "net11.0": {\n      "FluentAssertions": { "type": "Direct" }\n    }\n  }\n}\n' > "$d/packages.lock.json"
expect "a lock file key" "$d" 1 "packages.lock.json:4: banned package FluentAssertions"

d=$(new_repo directive)
printf '#:package FluentAssertions@8.0.0\nConsole.WriteLine(1);\n' > "$d/app.cs"
expect "a #:package directive" "$d" 1 "app.cs:1: banned package FluentAssertions"

d=$(new_repo jsoneverything)
mkdir -p "$d/a" "$d/b" "$d/c"
printf '<Project><ItemGroup><PackageReference Include="JsonSchema.Net" Version="9.7.1" /></ItemGroup></Project>\n' > "$d/a/A.csproj"
printf '<Project><ItemGroup><PackageVersion Include="jsonpointer.net" Version="7.1.0" /></ItemGroup></Project>\n' > "$d/b/Directory.Packages.props"
printf '{\n  "dependencies": {\n    "net11.0": {\n      "Json.More.Net": { "type": "Transitive" }\n    }\n  }\n}\n' > "$d/c/packages.lock.json"
expect "JsonSchema.Net, in a project" "$d" 1 "a/A.csproj:1: banned package JsonSchema.Net"
expect "JsonPointer.Net, lower case, in a props file" "$d" 1 "b/Directory.Packages.props:1: banned package jsonpointer.net"
expect "Json.More.Net, as a lock file key" "$d" 1 "c/packages.lock.json:4: banned package Json.More.Net"
expect "the three json-everything packages" "$d" 1 "banned-packages: 3 hit(s)"

d=$(new_repo gt-in-attribute)
printf '<Project>\n  <ItemGroup>\n    <PackageReference Condition="$(A) > 1" Include="FluentAssertions" Version="8.0.0" />\n  </ItemGroup>\n</Project>\n' > "$d/A.csproj"
expect "a > inside an attribute before Include" "$d" 1 "A.csproj:3: banned package FluentAssertions"

d=$(new_repo proj)
printf '<Project><ItemGroup><PackageReference Include="JsonSchema.Net" Version="9.0.0" /></ItemGroup></Project>\n' > "$d/Build.proj"
expect "a .proj file" "$d" 1 "Build.proj:1: banned package JsonSchema.Net"

d=$(new_repo packagedownload)
printf '<Project><ItemGroup><PackageDownload Include="Json.More.Net" Version="[3.0.0]" /></ItemGroup></Project>\n' > "$d/A.csproj"
expect "a PackageDownload item" "$d" 1 "A.csproj:1: banned package Json.More.Net"

d=$(new_repo lowercase)
printf '<Project><ItemGroup><packagereference include="FluentAssertions" version="8.0.0" /></ItemGroup></Project>\n' > "$d/A.csproj"
expect "lower-case element and attribute names" "$d" 1 "A.csproj:1: banned package FluentAssertions"

d=$(new_repo namespace)
printf '<Project xmlns="http://schemas.microsoft.com/developer/msbuild/2003"><ItemGroup><PackageReference Include="FluentAssertions" /></ItemGroup></Project>\n' > "$d/A.csproj"
expect "a project with the MSBuild xmlns" "$d" 1 "A.csproj:1: banned package FluentAssertions"

d=$(new_repo malformed)
printf '<Project><ItemGroup><PackageReference Include="FluentAssertions"></ItemGroup></Project>\n' > "$d/A.csproj"
expect "a project file that cannot be read as XML" "$d" 2 "A.csproj:1: could not be read as XML"

d=$(new_repo entity)
printf '<Project><ItemGroup><PackageReference Include="&#70;luentAssertions" /></ItemGroup></Project>\n' > "$d/A.csproj"
expect "an id written with a character reference" "$d" 1 "A.csproj:1: banned package FluentAssertions"

d=$(new_repo updategp)
printf '<Project><ItemGroup><GlobalPackageReference Update="JsonPointer.Net" /></ItemGroup></Project>\n' > "$d/Directory.Packages.props"
expect "an Update attribute on a GlobalPackageReference" "$d" 1 "Directory.Packages.props:1: banned package JsonPointer.Net"

d=$(new_repo percent-escape)
printf '<Project><ItemGroup><PackageReference Include="%%46luentAssertions" /></ItemGroup></Project>\n' > "$d/A.csproj"
expect "an id written with a %XX escape, which MSBuild decodes" "$d" 1 "A.csproj:1: banned package FluentAssertions"

d=$(new_repo sdk-attribute)
printf '<Project Sdk="FluentAssertions.Sdk/1.0"></Project>\n' > "$d/A.csproj"
expect "the Sdk attribute of a project, Id/version" "$d" 1 "A.csproj:1: banned package FluentAssertions.Sdk"

d=$(new_repo sdk-import)
printf '<Project>\n  <Import Project="x.props" Sdk="JsonSchema.Net.Sdk" />\n</Project>\n' > "$d/A.csproj"
expect "the Sdk attribute of an Import" "$d" 1 "A.csproj:2: banned package JsonSchema.Net.Sdk"

d=$(new_repo sdk-element)
printf '<Project>\n  <Sdk Name="Json.More.Net.Sdk" Version="1.0" />\n</Project>\n' > "$d/A.csproj"
expect "an Sdk element" "$d" 1 "A.csproj:2: banned package Json.More.Net.Sdk"

d=$(new_repo msbuild-sdks)
printf '{\n  "sdk": { "version": "11.0.100" },\n  "msbuild-sdks": {\n    "FluentAssertions.Sdk": "1.0.0"\n  }\n}\n' > "$d/global.json"
expect "msbuild-sdks in global.json" "$d" 1 "global.json:4: banned package FluentAssertions.Sdk"

d=$(new_repo file-based-sdk)
printf '#:sdk FluentAssertions.Sdk@1.0.0\nConsole.WriteLine(1);\n' > "$d/app.cs"
expect "a #:sdk directive" "$d" 1 "app.cs:1: banned package FluentAssertions.Sdk"

d=$(new_repo tool-manifest)
mkdir -p "$d/.config"
printf '{\n  "version": 1,\n  "isRoot": true,\n  "tools": {\n    "fluentassertions.cli": { "version": "1.0.0", "commands": ["fa"] }\n  }\n}\n' > "$d/.config/dotnet-tools.json"
expect "a tool of dotnet-tools.json" "$d" 1 ".config/dotnet-tools.json:5: banned package fluentassertions.cli"

d=$(new_repo packages-config)
printf '<packages>\n  <package id="FluentAssertions" version="8.0.0" />\n</packages>\n' > "$d/packages.config"
expect "packages.config" "$d" 1 "packages.config:2: banned package FluentAssertions"

d=$(new_repo nuspec)
printf '<package><metadata><id>Acme.Lib</id><dependencies><group><dependency id="JsonPointer.Net" version="7.0.0" /></group></dependencies></metadata></package>\n' > "$d/Acme.Lib.nuspec"
expect "a dependency of a nuspec" "$d" 1 "Acme.Lib.nuspec:1: banned package JsonPointer.Net"

d=$(new_repo tool-reference)
mkdir -p "$d/sub"
printf '<Project><ItemGroup><DotNetCliToolReference Include="FluentAssertions.Tool" Version="1" /></ItemGroup></Project>\n' > "$d/sub/A.csproj"
expect "a DotNetCliToolReference item" "$d" 1 "sub/A.csproj:1: banned package FluentAssertions.Tool"

d=$(new_repo imported-file)
printf '<Project>\n  <Import Project="$(MSBuildThisFileDirectory)deps.xml" />\n</Project>\n' > "$d/A.csproj"
printf '<Project>\n  <ItemGroup>\n    <!-- line 3 -->\n    <PackageReference Include="FluentAssertions" />\n  </ItemGroup>\n</Project>\n' > "$d/deps.xml"
expect "a file with another extension that a project imports reports the imported file and line" "$d" 1 "deps.xml:4: banned package FluentAssertions"

d=$(new_repo property-id)
printf '<Project>\n  <PropertyGroup><Pkg>Safe.Lib</Pkg></PropertyGroup>\n  <ItemGroup><PackageReference Include="$(Pkg)" /></ItemGroup>\n</Project>\n' > "$d/A.csproj"
expect "an id that names a property is an error: MSBuild takes the value from other files, the command line, the environment" "$d" 2 "A.csproj:3: package id '\$(Pkg)' names a property"

d=$(new_repo property-unknown)
printf '<Project><ItemGroup><PackageReference Include="Fluent$(Rest)" /></ItemGroup></Project>\n' > "$d/A.csproj"
expect "an id built from a property is an error, not a pass" "$d" 2 "A.csproj:1: package id 'Fluent\$(Rest)' names a property"

d=$(new_repo import-in-folder)
mkdir -p "$d/sub"
printf '<Project>\n  <Import Project="$(MSBuildThisFileDirectory)deps.xml" />\n</Project>\n' > "$d/sub/A.csproj"
printf '<Project><ItemGroup><PackageReference Include="FluentAssertions" /></ItemGroup></Project>\n' > "$d/sub/deps.xml"
expect "an import through MSBuildThisFileDirectory from a folder" "$d" 1 "sub/deps.xml:1: banned package FluentAssertions"

d=$(new_repo import-parent)
mkdir -p "$d/sub"
printf '<Project>\n  <Import Project="..\\deps.xml" />\n</Project>\n' > "$d/sub/A.csproj"
printf '<Project><ItemGroup><PackageReference Include="FluentAssertions" /></ItemGroup></Project>\n' > "$d/deps.xml"
expect "an import with a backslash and .." "$d" 1 "deps.xml:1: banned package FluentAssertions"

d=$(new_repo import-nuspec-name)
printf '<Project>\n  <Import Project="build/a.nuspec" />\n</Project>\n' > "$d/A.csproj"
mkdir -p "$d/build"
printf '<Project><ItemGroup><PackageReference Include="FluentAssertions" /></ItemGroup></Project>\n' > "$d/build/a.nuspec"
expect "a file named like a nuspec that a project imports is read as a project" "$d" 1 "build/a.nuspec:1: banned package FluentAssertions"

d=$(new_repo import-unresolved)
printf '<Project>\n  <Import Project="$(Where)/deps.xml" />\n</Project>\n' > "$d/A.csproj"
expect "an import the gate cannot resolve is an error, not a pass" "$d" 2 "A.csproj:2: import '\$(Where)/deps.xml' names a file that is not one tracked file"

d=$(new_repo import-wildcard)
printf '<Project>\n  <Import Project="deps/*.pkgs" />\n</Project>\n' > "$d/A.csproj"
expect "an import with a wildcard is an error, not a pass" "$d" 2 "A.csproj:2: import 'deps/\*.pkgs' names a file that is not one tracked file"

d=$(new_repo import-project-extension)
printf '<Project>\n  <Import Project="$([MSBuild]::GetPathOfFileAbove('"'"'Directory.Build.props'"'"', '"'"'$(MSBuildThisFileDirectory)../'"'"'))" />\n</Project>\n' > "$d/A.csproj"
expect "the search for Directory.Build.props above the folder, as the repository's own projects write it, is accepted" "$d" 0 "banned-packages: ok"

d=$(new_repo import-semicolon)
printf '<Project>\n  <Import Project="deps.xml;Directory.Build.props" />\n</Project>\n' > "$d/A.csproj"
printf '<Project><ItemGroup><PackageReference Include="FluentAssertions" /></ItemGroup></Project>\n' > "$d/deps.xml"
printf '<Project />\n' > "$d/Directory.Build.props"
expect "an import is split on ';' and every item is read" "$d" 1 "deps.xml:1: banned package FluentAssertions"

d=$(new_repo import-smuggle)
printf '<Project>\n  <Import Project="smuggle.txt;a.props" />\n</Project>\n' > "$d/A.csproj"
printf '<Project><ItemGroup><PackageReference Include="FluentAssertions" /></ItemGroup></Project>\n' > "$d/smuggle.txt"
expect "a project extension in a later item does not hide the file before it" "$d" 1 "smuggle.txt:1: banned package FluentAssertions"

d=$(new_repo import-unresolved-then-props)
printf '<Project>\n  <Import Project="$(X)/deps.xml;a.props" />\n</Project>\n' > "$d/A.csproj"
expect "an unresolvable item is an error although a later item names a project file" "$d" 2 "A.csproj:2: import '\$(X)/deps.xml' names a file that is not one tracked file"

d=$(new_repo import-function)
printf '<Project>\n  <Import Project="$([MSBuild]::ValueOrDefault('"'"'deps.xml'"'"','"'"'x.props'"'"'))" />\n</Project>\n' > "$d/A.csproj"
expect "a property function that mentions a project extension is an error" "$d" 2 "A.csproj:2: import "

d=$(new_repo nuspec-token)
printf '<package><metadata><id>Acme.Lib</id><dependencies><group><dependency id="$fa$" version="8.0.0" /></group></dependencies></metadata></package>\n' > "$d/Acme.Lib.nuspec"
expect "a nuspec dependency id that is a token is an error" "$d" 2 "Acme.Lib.nuspec:1: dependency id '\$fa\$' is a token"

d=$(new_repo directive-escape)
printf '#:package %%46luentAssertions@8.0.0\nConsole.WriteLine(1);\n' > "$d/app.cs"
expect "a #:package id with a %XX escape" "$d" 1 "app.cs:1: banned package FluentAssertions"

d=$(new_repo directive-property)
printf '#:property Fa=FluentAssertions\n#:package $(Fa)@8.0.0\nConsole.WriteLine(1);\n' > "$d/app.cs"
expect "a #:package id that names a property is an error" "$d" 2 "app.cs:2: package id '\$(Fa)' names a property"

d=$(new_repo import-absolute-decoy)
mkdir -p "$d/src/tmp/x"
printf '<Project>\n  <Import Project="/tmp/x/deps.txt" />\n</Project>\n' > "$d/src/A.csproj"
printf '<Project />\n' > "$d/src/tmp/x/deps.txt"
expect "a rooted import path is not read as relative (a decoy file would stand in for the real one)" "$d" 2 "src/A.csproj:2: import '/tmp/x/deps.txt' names a file that is not one tracked file"

d=$(new_repo project-reference-nonproject)
printf '<Project>\n  <ItemGroup><ProjectReference Include="deps.txt" /></ItemGroup>\n</Project>\n' > "$d/A.csproj"
printf '<Project><ItemGroup><PackageReference Include="FluentAssertions" /></ItemGroup></Project>\n' > "$d/deps.txt"
expect "a ProjectReference to a tracked file of another extension is read as a project" "$d" 1 "deps.txt:1: banned package FluentAssertions"

d=$(new_repo project-reference-property)
printf '<Project>\n  <ItemGroup><ProjectReference Include="$(Root)/src/X/X.csproj" /></ItemGroup>\n</Project>\n' > "$d/A.csproj"
expect "a ProjectReference to a project file under a property is accepted: the scan reads that file itself" "$d" 0 "banned-packages: ok"

d=$(new_repo project-reference-property-nonproject)
printf '<Project>\n  <ItemGroup><ProjectReference Include="$(Root)/deps.txt" /></ItemGroup>\n</Project>\n' > "$d/A.csproj"
expect "a ProjectReference to a file of another extension under a property is an error" "$d" 2 "A.csproj:2: import '\$(Root)/deps.txt' names a file that is not one tracked file"

d=$(new_repo import-cycle)
printf '<Project>\n  <Import Project="a.xml" />\n</Project>\n' > "$d/A.csproj"
printf '<Project><Import Project="b.xml" /></Project>\n' > "$d/a.xml"
printf '<Project><Import Project="a.xml" /><ItemGroup><PackageReference Include="FluentAssertions" /></ItemGroup></Project>\n' > "$d/b.xml"
expect "an import cycle ends" "$d" 1 "b.xml:1: banned package FluentAssertions"

d=$(new_repo clean-new-forms)
printf '<Project Sdk="Microsoft.NET.Sdk"><ItemGroup><PackageReference Include="TUnit" Version="1" /></ItemGroup></Project>\n' > "$d/A.csproj"
printf '{\n  "sdk": { "version": "11.0.100" },\n  "msbuild-sdks": { "Microsoft.Build.NoTargets": "3.7.0" }\n}\n' > "$d/global.json"
printf '<packages>\n  <package id="Newtonsoft.Json" version="13.0.0" />\n</packages>\n' > "$d/packages.config"
printf '#:sdk Microsoft.NET.Sdk@11.0.100\nConsole.WriteLine(1);\n' > "$d/app.cs"
expect "the new forms hold no banned id: a clean repository" "$d" 0 "banned-packages: ok"

d=$(new_repo json-malformed)
printf '{ "dependencies": \n' > "$d/packages.lock.json"
expect "a lock file that is not JSON" "$d" 2 "packages.lock.json:1: could not be read as JSON"

d=$(new_repo comment)
printf '<Project>\n  <!-- <PackageReference Include="FluentAssertions" /> -->\n</Project>\n' > "$d/A.csproj"
expect "a reference inside an XML comment is no reference" "$d" 0 "banned-packages: ok"

d=$(new_repo nul-in-text)
export OT_BANNED_TERMS='forbidden-selftest-token'
printf 'header\0padding\nforbidden-selftest-token\n' > "$d/notes.txt"
expect "a NUL byte in a text file does not hide a banned term" "$d" 1 "notes.txt:2: banned term"

d=$(new_repo nul-same-line)
printf 'before\0forbidden-selftest-token\n' > "$d/same.txt"
expect "a NUL byte before a banned term on the same line does not hide it" "$d" 1 "same.txt:1: banned term"

d=$(new_repo nul-clean)
printf 'hello\0world\n' > "$d/clean.txt"
expect "a clean text file with a NUL byte passes" "$d" 0 "banned-terms: ok"

d=$(new_repo utf16-term)
python3 -c 'import pathlib, sys; pathlib.Path(sys.argv[1]).write_bytes("forbidden-selftest-token\n".encode("utf-16"))' "$d/wide.txt"
expect "a UTF-16 text file with a BOM is scanned" "$d" 1 "wide.txt:1: banned term"

d=$(new_repo binary-extension)
printf '\0forbidden-selftest-token\0' > "$d/icon.png"
expect "a binary extension file is skipped by the term scan" "$d" 0 "banned-terms: ok"

d=$(new_repo text-dat)
printf 'forbidden-selftest-token\n' > "$d/notes.dat"
expect "a text file with the .dat extension is scanned" "$d" 1 "notes.dat:1: banned term"

d=$(new_repo text-crt)
printf -- '-----BEGIN CERTIFICATE-----\nforbidden-selftest-token\n-----END CERTIFICATE-----\n' > "$d/ca.crt"
expect "a PEM certificate, text with the .crt extension, is scanned" "$d" 1 "ca.crt:2: banned term"

d=$(new_repo text-bin)
printf 'forbidden-selftest-token\n' > "$d/notes.bin"
expect "a text file with a listed binary extension, and no NUL byte, is scanned" "$d" 1 "notes.bin:1: banned term"

d=$(new_repo nul-split)
printf 'forbidden-self\0test-token\n' > "$d/split.txt"
expect "a NUL byte inside a banned term does not hide it" "$d" 1 "split.txt:1: banned term"

d=$(new_repo utf16-le-no-bom)
python3 -c 'import pathlib, sys; pathlib.Path(sys.argv[1]).write_bytes("forbidden-selftest-token\n".encode("utf-16-le"))' "$d/wide-le.txt"
expect "a UTF-16 little-endian text file without a BOM is scanned" "$d" 1 "wide-le.txt:1: banned term"

d=$(new_repo utf16-be-no-bom)
python3 -c 'import pathlib, sys; pathlib.Path(sys.argv[1]).write_bytes("forbidden-selftest-token\n".encode("utf-16-be"))' "$d/wide-be.txt"
expect "a UTF-16 big-endian text file without a BOM is scanned" "$d" 1 "wide-be.txt:1: banned term"

d=$(new_repo wide-bom-png)
python3 -c 'import pathlib, sys; pathlib.Path(sys.argv[1]).write_bytes("forbidden-selftest-token\n".encode("utf-16"))' "$d/icon.png"
expect "a UTF-16 file with a byte order mark is scanned whatever its binary extension" "$d" 1 "icon.png:1: banned term"

d=$(new_repo utf32-bom-bin)
python3 -c 'import pathlib, sys; pathlib.Path(sys.argv[1]).write_bytes("forbidden-selftest-token\n".encode("utf-32"))' "$d/icon.bin"
expect "a UTF-32 file with a byte order mark is scanned whatever its binary extension" "$d" 1 "icon.bin:1: banned term"

d=$(new_repo utf16-be-bom-exe)
python3 -c 'import pathlib, sys; pathlib.Path(sys.argv[1]).write_bytes(b"\xfe\xff" + "forbidden-selftest-token\n".encode("utf-16-be"))' "$d/tool.exe"
expect "a UTF-16 big-endian file with a byte order mark is scanned whatever its binary extension" "$d" 1 "tool.exe:1: banned term"

export OT_BANNED_TERMS='forbidden-selftest-caf\u00e9'
d=$(new_repo latin1)
python3 -c 'import pathlib, sys; pathlib.Path(sys.argv[1]).write_bytes("forbidden-selftest-café\n".encode("latin-1"))' "$d/latin1.txt"
expect "a Latin-1 text file that is not valid UTF-8 is scanned" "$d" 1 "latin1.txt:1: banned term"

export OT_BANNED_TERMS='forbidden-selftest-\u20ac'
d=$(new_repo windows1252)
python3 -c 'import pathlib, sys; pathlib.Path(sys.argv[1]).write_bytes("forbidden-selftest-€\n".encode("cp1252"))' "$d/cp1252.txt"
expect "a Windows-1252 text file that is not valid UTF-8 is scanned" "$d" 1 "cp1252.txt:1: banned term"

export OT_BANNED_TERMS='forbidden-selftest-caf\u00e9'
d=$(new_repo utf16-le-accent)
python3 -c 'import pathlib, sys; pathlib.Path(sys.argv[1]).write_bytes("forbidden-selftest-café\n".encode("utf-16-le"))' "$d/accent-le.txt"
expect "a UTF-16 little-endian file without a BOM, with a non-ASCII term, is scanned" "$d" 1 "accent-le.txt:1: banned term"

d=$(new_repo utf16-be-accent)
python3 -c 'import pathlib, sys; pathlib.Path(sys.argv[1]).write_bytes("forbidden-selftest-café\n".encode("utf-16-be"))' "$d/accent-be.txt"
expect "a UTF-16 big-endian file without a BOM, with a non-ASCII term, is scanned" "$d" 1 "accent-be.txt:1: banned term"

export OT_BANNED_TERMS='forbidden-selftest-token'
d=$(new_repo crlf-utf16)
python3 -c 'import pathlib, sys; pathlib.Path(sys.argv[1]).write_bytes("one\r\nforbidden-selftest-token\r\nthree\r\n".encode("utf-16-le"))' "$d/crlf.txt"
expect "a UTF-16 little-endian file without a BOM and with CRLF reports the term on line 2" "$d" 1 "crlf.txt:2: banned term"
reports=$(cd "$d" && git add -A && dotnet Scripts/BannedTerms.cs 2>&1 | grep -c "crlf.txt:")
if [ "$reports" = 1 ]; then
  echo "ok   the CRLF file's term is reported once, not once per decoding"
else
  echo "FAIL the CRLF file's term is reported $reports times (want 1)"
  failures=$((failures + 1))
fi

d=$(new_repo invalid-utf8-clean)
python3 -c 'import pathlib, sys; pathlib.Path(sys.argv[1]).write_bytes(b"bad \xc3\x28 bytes\n")' "$d/bad.txt"
expect "a file that is not valid UTF-8 and holds no term still passes" "$d" 0 "banned-terms: ok"
export OT_BANNED_TERMS='no-such-term-in-the-selftest'

d=$(new_repo clean)
printf '<Project><ItemGroup><PackageReference Include="TUnit" Version="1" /><PackageReference Include="Corvus.Text.Json.Validator" Version="[5.8.14]" /></ItemGroup></Project>\n' > "$d/A.csproj"
expect "a clean repository" "$d" 0 "banned-packages: ok"
expect "a clean repository, packages only" "$d" 0 "banned-packages: ok" --packages-only

unset OT_BANNED_TERMS
expect "no pattern, clean: the package scan runs, then usage" "$d" 2 "banned-packages: ok"
d=$(new_repo nopattern)
printf '<Project><ItemGroup><PackageReference Include="FluentAssertions" /></ItemGroup></Project>\n' > "$d/A.csproj"
expect "no pattern does not skip the package scan" "$d" 1 "A.csproj:1: banned package FluentAssertions"
expect "packages only needs no pattern" "$d" 1 "banned package FluentAssertions" --packages-only

d="$root/notgit"
mkdir -p "$d/Scripts" && cp "$script" "$d/Scripts/BannedTerms.cs"
out=$(cd "$d" && GIT_CEILING_DIRECTORIES="$root" dotnet Scripts/BannedTerms.cs --packages-only 2>&1)
got=$?
if [ "$got" = 2 ] && grep -q "git ls-files failed" <<<"$out"; then echo "ok   git ls-files failing is an error"; else echo "FAIL git ls-files: exit $got, output: $out"; failures=$((failures + 1)); fi

echo "selftest: $failures failure(s)"
[ "$failures" = 0 ]
