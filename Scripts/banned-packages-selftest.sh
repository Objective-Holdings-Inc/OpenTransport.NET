#!/usr/bin/env bash
# Self-check of the banned-package scan of Scripts/BannedTerms.cs. It builds throwaway git repositories under a
# temporary folder, one per form, runs the gate in each and checks its exit code and its file:line output:
#   each reference form is a hit (exit 1), a clean repository passes, and a missing OT_BANNED_TERMS neither skips
#   the package scan (a hit still exits 1) nor passes a clean run (exit 2); --packages-only needs no pattern.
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
expect "a project file that cannot be read as XML" "$d" 2 "A.csproj: could not be read as XML"

d=$(new_repo entity)
printf '<Project><ItemGroup><PackageReference Include="&#70;luentAssertions" /></ItemGroup></Project>\n' > "$d/A.csproj"
expect "an id written with a character reference" "$d" 1 "A.csproj:1: banned package FluentAssertions"

d=$(new_repo updategp)
printf '<Project><ItemGroup><GlobalPackageReference Update="JsonPointer.Net" /></ItemGroup></Project>\n' > "$d/Directory.Packages.props"
expect "an Update attribute on a GlobalPackageReference" "$d" 1 "Directory.Packages.props:1: banned package JsonPointer.Net"

d=$(new_repo comment)
printf '<Project>\n  <!-- <PackageReference Include="FluentAssertions" /> -->\n</Project>\n' > "$d/A.csproj"
expect "a reference inside an XML comment is no reference" "$d" 0 "banned-packages: ok"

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
