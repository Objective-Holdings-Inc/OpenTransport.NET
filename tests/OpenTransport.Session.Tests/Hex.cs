// Copyright (c) 2026 Objective Holdings Inc.
// SPDX-License-Identifier: LicenseRef-Objective-Holdings-SAL-1.0
// Source-available, not open source. Use is subject to LICENSE.md in the repository root.
using System;

namespace OpenTransport.Session.Tests;

internal static class Hex
{
    internal static byte[] Parse(string hex)
    {
        ArgumentNullException.ThrowIfNull(hex);
        return Convert.FromHexString(hex);
    }

    internal static string Format(ReadOnlySpan<byte> bytes) => Convert.ToHexStringLower(bytes);
}
