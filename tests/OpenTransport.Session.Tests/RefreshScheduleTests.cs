// Copyright (c) 2026 Objective Holdings Inc.
// SPDX-License-Identifier: LicenseRef-Objective-Holdings-SAL-1.0
// Source-available, not open source. Use is subject to LICENSE.md in the repository root.
using System;
using TUnit.Core;

namespace OpenTransport.Session.Tests;

internal sealed class RefreshScheduleTests
{
    [Test]
    public void OtSes258_ThreeHundredSecondsSchedulesAtHalf()
    {
        var delay = RefreshSchedule.Delay(TimeSpan.FromSeconds(300), TimeSpan.FromMinutes(5));
        Expect.That(delay == TimeSpan.FromSeconds(150), $"{delay.TotalSeconds}");
    }

    [Test]
    public void OtSes258_HourUsesMargin()
    {
        var delay = RefreshSchedule.Delay(TimeSpan.FromHours(1), TimeSpan.FromMinutes(5));
        Expect.That(delay == TimeSpan.FromMinutes(48), $"{delay.TotalMinutes}");
    }

    [Test]
    public void OtSes258_BackoffIsFiveTenTwentyFortyThenSixty()
    {
        Expect.That(RefreshSchedule.Backoff(1) == TimeSpan.FromSeconds(5), "1");
        Expect.That(RefreshSchedule.Backoff(2) == TimeSpan.FromSeconds(10), "2");
        Expect.That(RefreshSchedule.Backoff(3) == TimeSpan.FromSeconds(20), "3");
        Expect.That(RefreshSchedule.Backoff(4) == TimeSpan.FromSeconds(40), "4");
        Expect.That(RefreshSchedule.Backoff(5) == TimeSpan.FromSeconds(60), "5");
        Expect.That(RefreshSchedule.Backoff(9) == TimeSpan.FromSeconds(60), "9");
    }
}
