#!/usr/bin/env bash
# Copyright (c) 2026 Objective Holdings Inc.
# SPDX-License-Identifier: LicenseRef-Objective-Holdings-SAL-1.0
# Source-available, not open source. Use is subject to LICENSE.md in the repository root.
# Self-check of Scripts/PackAll.cs, the package-consumer smoke included. It runs PackAll twice in this checkout (which
# must be clean, with the spec and the pinned Quic checkout found as PackAll finds them):
#   1. --output to a folder outside the repository, whose name holds a space, while .artifacts/packages does not exist:
#      the consumer restores from that folder only, so a consumer that reads another folder fails;
#   2. the default output folder.
# Each run must exit 0, record smoke_exit=0 in .artifacts/pack-evidence.txt (written with \n line ends on every host),
# and leave a consumer nuget.config that maps OpenTransport.* to the local folder only. Each run packs every package,
# so this is a heavy run. First, an output folder whose path holds '%' is refused before anything is packed: NuGet
# expands %NAME% in a nuget.config value and has no escape for it.
# Usage: Scripts/packall-selftest.sh     exit 0 when every case holds.
set -u
repo="$(cd "$(dirname "$0")/.." && pwd)"
tmp=$(mktemp -d)
trap 'rm -rf "$tmp"' EXIT
failures=0

fail() {
  echo "FAIL $1"
  failures=$((failures + 1))
}

# pack <name> <args...>: runs PackAll, checks the exit code and the smoke line of the evidence.
pack() {
  local name=$1
  shift
  rm -f "$repo/.artifacts/pack-evidence.txt"
  (cd "$repo" && dotnet Scripts/PackAll.cs "$@") >"$tmp/$name.log" 2>&1
  local got=$?
  if [ "$got" != 0 ]; then
    fail "$name: exit $got, last lines of the output:"
    tail -n 40 "$tmp/$name.log"
    return 1
  fi

  if grep -q $'\r' "$repo/.artifacts/pack-evidence.txt"; then
    fail "$name: the evidence has a carriage return"
    return 1
  fi

  if ! grep -qx "smoke_exit=0" "$repo/.artifacts/pack-evidence.txt"; then
    fail "$name: the evidence has no smoke_exit=0"
    return 1
  fi

  # OpenTransport.* restores from the local folder only; everything else from nuget.org.
  local config="$repo/.artifacts/consumer/nuget.config"
  if ! tr -d '\r' <"$config" | tr -s ' \n' ' ' | grep -q '<packageSourceMapping> <packageSource key="local"> <package pattern="OpenTransport.\*" /> </packageSource> <packageSource key="nuget.org"> <package pattern="\*" /> </packageSource> </packageSourceMapping>'; then
    fail "$name: the consumer nuget.config does not map OpenTransport.* to the local folder only"
    cat "$config"
    return 1
  fi

  echo "ok   $name"
}

refused=$(cd "$repo" && dotnet Scripts/PackAll.cs --output "$tmp/a%b%" 2>&1)
got=$?
if [ "$got" = 2 ] && grep -q "holds '%'" <<<"$refused"; then
  echo "ok   an output path with '%' is refused"
else
  fail "an output path with '%': exit $got (want 2), output: $refused"
fi
[ ! -e "$tmp/a%b%" ] || fail "an output path with '%' was created"

out="$tmp/output folder"
rm -rf "$repo/.artifacts/packages"
if pack "output elsewhere" --output "$out"; then
  [ -n "$(find "$out" -name 'OpenTransport.ClientGenerator.*.nupkg')" ] || fail "output elsewhere: no package in $out"
  [ ! -e "$repo/.artifacts/packages" ] || fail "output elsewhere: .artifacts/packages was written"
fi

pack "default output"

echo "selftest: $failures failure(s)"
[ "$failures" = 0 ]
