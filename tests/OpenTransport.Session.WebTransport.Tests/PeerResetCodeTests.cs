// Copyright (c) 2026 Objective Holdings Inc.
// SPDX-License-Identifier: LicenseRef-Objective-Holdings-SAL-1.0
// Source-available, not open source. Use is subject to LICENSE.md in the repository root.
using System.Threading.Tasks;
using OpenTransport.Session;
using OpenTransport.WebTransport;
using TUnit.Core;

namespace OpenTransport.Session.WebTransport.Tests;

/// <summary>
/// OT-SES-500: a peer abort with a code the table does not hold is <c>internal-error</c>. That includes an abort
/// whose HTTP/3 code has no WebTransport code (a reserved code point, or a code outside the WebTransport range such
/// as <c>H3_REQUEST_CANCELLED</c>), which the WebTransport layer reports with no stream error code. The public
/// client cannot send such a code, so the mapping is tested here; the loopback tests send codes 200 and 300.
/// </summary>
internal sealed class PeerResetCodeTests
{
    [Test]
    [Arguments(0u, StreamResetCode.Cancel)]
    [Arguments(1u, StreamResetCode.Refused)]
    [Arguments(6u, StreamResetCode.InternalError)]
    [Arguments(7u, StreamResetCode.InternalError)]
    [Arguments(255u, StreamResetCode.InternalError)]
    [Arguments(256u, StreamResetCode.InternalError)]
    [Arguments(uint.MaxValue, StreamResetCode.InternalError)]
    public Task OtSes500_APeerAbortCarriesItsCode(uint code, StreamResetCode expected)
    {
        var reset = WebTransportFrameStream.PeerResetCode(
            new WebTransportException(WebTransportError.StreamAborted, "aborted", null)
            {
                StreamErrorCode = code,
            }
        );
        Expect.That(reset == expected, $"{code}: {reset?.ToString() ?? "null"}");
        return Task.CompletedTask;
    }

    [Test]
    public Task OtSes500_APeerAbortWithNoWebTransportCodeIsInternalError()
    {
        var reset = WebTransportFrameStream.PeerResetCode(
            new WebTransportException(WebTransportError.StreamAborted, "aborted", null)
        );
        Expect.That(reset == StreamResetCode.InternalError, reset?.ToString() ?? "null");
        return Task.CompletedTask;
    }

    [Test]
    [Arguments(WebTransportError.SessionClosed)]
    [Arguments(WebTransportError.SessionReset)]
    [Arguments(WebTransportError.OperationAborted)]
    [Arguments(WebTransportError.ConnectionFailed)]
    public Task OtSes501_AnEndThatIsNotAPeerAbortIsNoReset(WebTransportError error)
    {
        var reset = WebTransportFrameStream.PeerResetCode(
            new WebTransportException(error, "ended", null) { StreamErrorCode = 0 }
        );
        Expect.That(reset is null, $"{error}: {reset}");
        return Task.CompletedTask;
    }
}
