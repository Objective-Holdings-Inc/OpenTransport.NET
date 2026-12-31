// Copyright (c) 2026 Objective Holdings Inc.
// SPDX-License-Identifier: LicenseRef-Objective-Holdings-SAL-1.0
// Source-available, not open source. Use is subject to LICENSE.md in the repository root.

namespace OpenTransport.Session.AspNetCore;

/// <summary>
/// Endpoint metadata that makes ASP.NET's CORS middleware step aside for an OpenTransport endpoint. OpenTransport
/// answers the preflight and every origin refusal itself (OT-SES-832), so the middleware must not answer first.
/// </summary>
internal sealed class OpenTransportEndpointMarker
{
    internal static readonly OpenTransportEndpointMarker Instance = new();

    private OpenTransportEndpointMarker() { }
}
