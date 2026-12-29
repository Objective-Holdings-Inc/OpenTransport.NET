// Copyright (c) 2026 Objective Holdings Inc.
// SPDX-License-Identifier: LicenseRef-Objective-Holdings-SAL-1.0
// Source-available, not open source. Use is subject to LICENSE.md in the repository root.
using System;
using System.Threading;
using System.Threading.Tasks;

namespace OpenTransport.Session;

/// <summary>
/// A stream write whose bytes are already on the session buffer. The transport must not hold them again
/// (OT-SES-950, one cap).
/// </summary>
internal interface IPrechargedWrite
{
    /// <summary>
    /// Writes <paramref name="frame"/>. The frame counts its payload plus 64 bytes against the session buffer
    /// (OT-SES-930); <paramref name="charged"/> of those bytes are already on it and stay there until this write
    /// returns, and the transport holds the rest.
    /// </summary>
    ValueTask WriteChargedAsync(
        ReadOnlyMemory<byte> frame,
        int charged,
        CancellationToken cancellationToken
    );
}
