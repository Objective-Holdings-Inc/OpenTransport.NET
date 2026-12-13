// Copyright (c) 2026 Objective Holdings Inc.
// SPDX-License-Identifier: LicenseRef-Objective-Holdings-SAL-1.0
// Source-available, not open source. Use is subject to LICENSE.md in the repository root.
namespace OpenTransport.ClientGenerator.Emit;

/// <summary>
/// The most characters one run may generate. The emitter charges every type as it writes it and stops writing the moment the
/// budget is spent, so a hostile catalog (a type per list nested 64 deep) is refused after the first tens of megabytes, not
/// after all of it is in memory.
/// </summary>
internal sealed class SizeBudget(long limit)
{
    private long _used;

    /// <summary>The limit in characters.</summary>
    public long Limit { get; } = limit;

    /// <summary>True once what was written, and what is pending, is more than the limit.</summary>
    public bool Exceeded(int pending) => _used + pending > Limit;

    /// <summary>True once the budget has been spent.</summary>
    public bool IsSpent => Exceeded(0);

    /// <summary>Charges <paramref name="characters"/>; returns false when that spends the budget.</summary>
    public bool Charge(int characters)
    {
        _used += characters;
        return !IsSpent;
    }
}
