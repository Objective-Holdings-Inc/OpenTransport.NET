// Copyright (c) 2026 Objective Holdings Inc.
// SPDX-License-Identifier: LicenseRef-Objective-Holdings-SAL-1.0
// Source-available, not open source. Use is subject to LICENSE.md in the repository root.
using System.Collections.Generic;

namespace OpenTransport.OpenApi;

/// <summary>Build-time configuration that is not in the catalog: the document's <c>servers</c>.</summary>
public sealed class OpenApiEmitOptions
{
    /// <summary>
    /// Server URLs, in the order given, written as <c>servers[].url</c>. Empty (the default) omits
    /// <c>servers</c> so a later merge can set them.
    /// </summary>
    public IReadOnlyList<string> Servers { get; init; } = [];
}
