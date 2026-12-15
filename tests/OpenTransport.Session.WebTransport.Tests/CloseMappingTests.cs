using OpenTransport.WebTransport;
using TUnit.Core;

namespace OpenTransport.Session.WebTransport.Tests;

/// <summary>OT-SES-242, OT-SES-240: how a WebTransport close is reported.</summary>
internal sealed class CloseMappingTests
{
    [Test]
    [Arguments(0u, "", SessionCloseCode.GoingAway)]
    [Arguments(0u, "done", SessionCloseCode.Done)]
    [Arguments(7u, "overloaded", SessionCloseCode.Overloaded)]
    [Arguments(2u, "done", SessionCloseCode.ProtocolViolation)]
    [Arguments(7u, "", SessionCloseCode.ProtocolViolation)]
    [Arguments(10u, "done", SessionCloseCode.ProtocolViolation)]
    [Arguments(4_000_000u, "protocol-violation", SessionCloseCode.ProtocolViolation)]
    public void OtSes242_AnEmptyReasonWithCodeZeroIsGoingAwayAndAWrongReasonOrCodeIsProtocolViolation(
        uint code,
        string reason,
        SessionCloseCode expected
    )
    {
        var mapped = WebTransportCloseCodes.Map(new WebTransportCloseInfo(code, reason));
        Expect.That(mapped == expected, $"{code} '{reason}' mapped to {mapped.ToReason()}");
    }
}
