// Copyright (c) 2026 Objective Holdings Inc.
// SPDX-License-Identifier: LicenseRef-Objective-Holdings-SAL-1.0
// Source-available, not open source. Use is subject to LICENSE.md in the repository root.
namespace OpenTransport.ClientGenerator.Emit;

/// <summary>
/// The most characters one run may generate, including output folder paths and a fixed charge per distinct folder
/// (<see cref="OutputFolder.FOLDER_BUDGET_COST"/>). The emitter charges every type and distinct folder and stops the moment
/// the budget is spent, so a hostile catalog (deeply nested types or millions of distinct namespaces) is refused before it
/// fills memory or the disk.
/// </summary>
internal sealed class SizeBudget(long limit)
{
    private long _used;

    /// <summary>The limit in characters.</summary>
    public long Limit { get; } = limit;

    /// <summary>The amount charged so far.</summary>
    public long Used => _used;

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
