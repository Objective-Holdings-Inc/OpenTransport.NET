// Copyright (c) 2026 Objective Holdings Inc.
// SPDX-License-Identifier: LicenseRef-Objective-Holdings-SAL-1.0
// Source-available, not open source. Use is subject to LICENSE.md in the repository root.
namespace OpenTransport.ClientGenerator.Catalog;

/// <summary>
/// What to do with the <c>services</c> section of a catalog. The default validates the semantic rules of services, hubs
/// and operations (OT-CAT-060 to 080) and the generator writes stubs and clients from them. <see cref="Ignored"/> still
/// generates the types of a catalog that has services, without those rules and without those files.
/// </summary>
internal enum ServicesMode
{
    /// <summary>Validate services, hubs and operations, and generate stubs and clients from them.</summary>
    Generate,

    /// <summary>The services are neither validated nor generated; the types are.</summary>
    Ignored,
}
