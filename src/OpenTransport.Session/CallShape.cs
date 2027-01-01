// Copyright (c) 2026 Objective Holdings Inc.
// SPDX-License-Identifier: LicenseRef-Objective-Holdings-SAL-1.0
// Source-available, not open source. Use is subject to LICENSE.md in the repository root.
namespace OpenTransport.Session;

/// <summary>The operation shapes of spec/session.md section 5.3.</summary>
public enum CallShape
{
    /// <summary>A unary call.</summary>
    Unary = 0,

    /// <summary>A server stream.</summary>
    ServerStream = 1,

    /// <summary>A client stream.</summary>
    ClientStream = 2,

    /// <summary>A duplex call, a record hub's <c>Open</c> included.</summary>
    Duplex = 3,

    /// <summary>A <c>push</c> operation; an <c>OPEN</c> of it is 405 (OT-SES-310).</summary>
    Push = 4,

    /// <summary>A hub's client channel, key <c>&lt;hub path&gt;/client</c>.</summary>
    ClientChannel = 5,

    /// <summary>A streamed file download (OT-CAT-065, OT-SES-324).</summary>
    FileDownload = 6,

    /// <summary>A streamed file upload (OT-CAT-066, OT-SES-323).</summary>
    FileUpload = 7,
}
