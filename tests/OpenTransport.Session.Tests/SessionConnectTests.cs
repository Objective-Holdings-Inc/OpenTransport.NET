// Copyright (c) 2026 Objective Holdings Inc.
// SPDX-License-Identifier: LicenseRef-Objective-Holdings-SAL-1.0
// Source-available, not open source. Use is subject to LICENSE.md in the repository root.
using TUnit.Core;

namespace OpenTransport.Session.Tests;

internal sealed class SessionConnectTests
{
    private const string MOUNT = "desk/.well-known/desk";
    private static readonly string[] ORIGINS = ["https://app.example"];
    private static readonly string[] MSGPACK = [ProtocolTokens.MessagePack];

    [Test]
    public void OtSes001_ExactMountIsAccepted()
    {
        var wt = SessionConnect.Accept(
            new SessionConnectRequest(
                SessionTransportKind.WebTransport,
                "/" + MOUNT,
                MSGPACK,
                "https://app.example",
                false
            ),
            MOUNT,
            ORIGINS
        );
        Expect.That(wt.Status == 200, $"wt {wt.Status}");
        Expect.That(wt.Protocol == ProtocolTokens.MessagePack, wt.Protocol ?? "null");

        var ws = SessionConnect.Accept(
            new SessionConnectRequest(
                SessionTransportKind.WebSocket,
                "/" + MOUNT + "-ws",
                MSGPACK,
                "https://app.example",
                false
            ),
            MOUNT,
            ORIGINS
        );
        Expect.That(ws.Status == 101, $"ws {ws.Status}");
    }

    [Test]
    public void OtSes001_OtherCaseAndTrailingSlashAre404()
    {
        var otherCase = SessionConnect.Accept(
            new SessionConnectRequest(
                SessionTransportKind.WebTransport,
                "/Desk/.well-known/desk",
                MSGPACK,
                null,
                false
            ),
            MOUNT,
            ORIGINS
        );
        Expect.That(otherCase.Status == 404, $"case {otherCase.Status}");

        var slash = SessionConnect.Accept(
            new SessionConnectRequest(
                SessionTransportKind.WebSocket,
                "/" + MOUNT + "-ws/",
                MSGPACK,
                null,
                false
            ),
            MOUNT,
            ORIGINS
        );
        Expect.That(slash.Status == 404, $"slash {slash.Status}");
    }

    [Test]
    public void OtSes005_010_NoProtocolIs400()
    {
        var response = SessionConnect.Accept(
            new SessionConnectRequest(
                SessionTransportKind.WebTransport,
                "/" + MOUNT,
                [],
                null,
                false
            ),
            MOUNT,
            ORIGINS
        );
        Expect.That(response.Status == 400, $"{response.Status}");
    }

    [Test]
    public void OtSes005_010_UnknownProtocolIs400()
    {
        var response = SessionConnect.Accept(
            new SessionConnectRequest(
                SessionTransportKind.WebTransport,
                "/" + MOUNT,
                ["opentransport.2.msgpack"],
                null,
                false
            ),
            MOUNT,
            ORIGINS
        );
        Expect.That(response.Status == 400, $"{response.Status}");
    }

    [Test]
    public void OtSes010_FirstSupportedTokenWins()
    {
        var response = SessionConnect.Accept(
            new SessionConnectRequest(
                SessionTransportKind.WebTransport,
                "/" + MOUNT,
                [ProtocolTokens.Json, ProtocolTokens.MessagePack],
                null,
                false
            ),
            MOUNT,
            ORIGINS
        );
        Expect.That(response.Protocol == ProtocolTokens.Json, response.Protocol ?? "null");
        Expect.That(response.Codec == SessionCodecKind.Json, $"{response.Codec}");
    }

    [Test]
    public void OtSes010_AnswerNotOfferedIsRefusedByClient()
    {
        Expect.That(
            !SessionConnect.TryAcceptAnswer(MSGPACK, ProtocolTokens.Json, out _),
            "client accepted a token it did not offer"
        );
    }

    [Test]
    public void OtSes012_UnknownOriginIs403()
    {
        var response = SessionConnect.Accept(
            new SessionConnectRequest(
                SessionTransportKind.WebTransport,
                "/" + MOUNT,
                MSGPACK,
                "https://elsewhere.example",
                false
            ),
            MOUNT,
            ORIGINS
        );
        Expect.That(response.Status == 403, $"{response.Status}");
    }

    [Test]
    public void OtSes012_MissingOriginIsAccepted()
    {
        var response = SessionConnect.Accept(
            new SessionConnectRequest(
                SessionTransportKind.WebTransport,
                "/" + MOUNT,
                MSGPACK,
                null,
                false
            ),
            MOUNT,
            ORIGINS
        );
        Expect.That(response.Accepted, $"{response.Status}");
    }

    [Test]
    public void OtSes013_QueryStringIs400()
    {
        var request = new SessionConnectRequest(
            SessionTransportKind.WebTransport,
            "/" + MOUNT + "?access_token=abc",
            MSGPACK,
            null,
            false
        );
        Expect.That(request.HasQuery, "query parsed");
        var response = SessionConnect.Accept(request, MOUNT, ORIGINS);
        Expect.That(response.Status == 400, $"{response.Status}");
    }

    [Test]
    public void OtSes013_AuthorizationHeaderIs400()
    {
        var response = SessionConnect.Accept(
            new SessionConnectRequest(
                SessionTransportKind.WebTransport,
                "/" + MOUNT,
                MSGPACK,
                null,
                true
            ),
            MOUNT,
            ORIGINS
        );
        Expect.That(response.Status == 400, $"{response.Status}");
    }

    [Test]
    public void OtSes005_NotTakingSessionsIs503()
    {
        var response = SessionConnect.Accept(
            new SessionConnectRequest(
                SessionTransportKind.WebTransport,
                "/" + MOUNT,
                MSGPACK,
                null,
                false
            ),
            MOUNT,
            ORIGINS,
            takingSessions: false
        );
        Expect.That(response.Status == 503, $"{response.Status}");
    }
}
