// Copyright (c) 2026 Objective Holdings Inc.
// SPDX-License-Identifier: LicenseRef-Objective-Holdings-SAL-1.0
// Source-available, not open source. Use is subject to LICENSE.md in the repository root.
using System;

namespace OpenTransport.Serialization.Tests;

/// <summary>A small deterministic generator (SplitMix64), so every property test replays the same inputs.</summary>
internal sealed class Prng(ulong seed)
{
    private ulong _state = seed;

    internal ulong NextUInt64()
    {
        _state += 0x9E3779B97F4A7C15UL;
        var z = _state;
        z = (z ^ (z >> 30)) * 0xBF58476D1CE4E5B9UL;
        z = (z ^ (z >> 27)) * 0x94D049BB133111EBUL;
        return z ^ (z >> 31);
    }

    internal UInt128 NextUInt128() => ((UInt128)NextUInt64() << 64) | NextUInt64();

    /// <summary>A value in [0, bound).</summary>
    internal int Next(int bound) => (int)(NextUInt64() % (ulong)bound);

    /// <summary>A value in [min, max].</summary>
    internal int Between(int min, int max) => min + Next(max - min + 1);
}
