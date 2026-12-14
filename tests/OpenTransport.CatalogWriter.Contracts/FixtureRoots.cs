// Copyright (c) 2026 Objective Holdings Inc.
// SPDX-License-Identifier: LicenseRef-Objective-Holdings-SAL-1.0
// Source-available, not open source. Use is subject to LICENSE.md in the repository root.
namespace OpenTransport.Serialization.Tests.Contracts;

/// <summary>The three closed uses of <c>Page&lt;T&gt;</c> that no member of the fixture names: the vectors ask for their codecs.</summary>
internal abstract class FixtureRoots
{
    [OpenTransport.Serialization.Generated.WireRoots]
    public abstract void Of(Page<int> numbers, Page<string> texts, Page<Flat5> rows);
}
