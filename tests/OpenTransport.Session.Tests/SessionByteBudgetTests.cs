// Copyright (c) 2026 Objective Holdings Inc.
// SPDX-License-Identifier: LicenseRef-Objective-Holdings-SAL-1.0
// Source-available, not open source. Use is subject to LICENSE.md in the repository root.
using System;
using TUnit.Core;

namespace OpenTransport.Session.Tests;

/// <summary>The count of bytes a binding holds for a session (section 12, OT-SES-950).</summary>
internal sealed class SessionByteBudgetTests
{
    private const int Cap = 100;

    /// <summary>
    /// A release of more than is held is a fault of the caller and throws before it subtracts, so the count stays
    /// what it was and no later hold fits past the cap.
    /// </summary>
    [Test]
    public void OtSes950_AReleaseOfMoreThanIsHeldThrowsAndLeavesTheCountAlone()
    {
        var budget = new SessionByteBudget(Cap);
        Expect.That(budget.TryHold(30), "the first hold");

        Expect.Throws<InvalidOperationException>(() => budget.Release(31));

        Expect.That(budget.Held == 30, $"held {budget.Held}");
        Expect.That(budget.TryHold(Cap - 30), "the rest of the cap");
        Expect.That(!budget.TryHold(1), "a hold past the cap");
    }
}
