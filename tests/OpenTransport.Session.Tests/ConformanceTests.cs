using System.Collections.Generic;
using System.IO;
using System.Text.Json;
using TUnit.Core;

namespace OpenTransport.Session.Tests;

internal sealed class ConformanceTests
{
    private static readonly HashSet<string> SessionInSlice = new(System.StringComparer.Ordinal)
    {
        "ready",
        "connect-json-codec",
        "connect-without-protocol",
        "connect-unknown-protocol",
        "connect-answer-not-offered",
        "connect-query-refused",
        "authorization-header-refused",
        "connect-path-case",
        "connect-origin-refused",
        "hello-version-mismatch",
        "hello-minor-differs",
        "hello-malformed-version",
        "first-stream-not-hello",
        "second-hello-stream",
        "authenticate-refused",
        "handshake-timeout",
        "stream-before-ready",
        "second-authenticate",
        "auth-expired",
        "revoked",
        "drain",
        "control-stream-ended",
        "control-stream-unknown-frame",
        "datagram-refused",
    };

    private static readonly HashSet<string> SessionLaterSlice = new(System.StringComparer.Ordinal)
    {
        "client-close",
        "unidirectional-stream-refused",
        "server-opened-stream-refused",
        "anonymous-session",
        "server-keep-alive",
    };

    private static readonly HashSet<string> RefreshInSlice = new(System.StringComparer.Ordinal)
    {
        "refresh-keeps-session-hot",
        "expiry-without-refresh",
        "refresh-within-grace",
        "refresh-other-subject-closes",
        "refresh-other-issuer-closes",
        "refresh-stale-token",
        "refresh-replayed-token",
        "refresh-expired-token",
        "refresh-policy-refused",
        "refresh-during-unary",
        "refresh-promotes-roles",
        "refresh-too-soon",
        "refresh-flood",
        "refresh-before-ready",
        "token-without-expiry-gets-the-cap",
        "client-schedules-refresh",
        "client-refresh-failed",
        "refresh-old-iat",
        "client-refresh-backoff",
        "client-new-token-after-stale",
    };

    private static readonly HashSet<string> RefreshLaterSlice = new(System.StringComparer.Ordinal)
    {
        "refresh-websocket-fallback",
        "refresh-during-record-stream",
        "refresh-demotes-ends-stream",
        "refresh-expired-in-tolerance",
        "refresh-zero-lifetime",
        "authenticate-expired-in-tolerance",
        "authenticate-zero-lifetime",
        "refresh-demote-unary-finishes",
    };

    [Test]
    public void OtSes_SessionJsonInSliceIdsAreKnown()
    {
        AssertFile("session.json", SessionInSlice, SessionLaterSlice);
    }

    [Test]
    public void OtSes_RefreshJsonInSliceIdsAreKnown()
    {
        AssertFile("refresh.json", RefreshInSlice, RefreshLaterSlice);
    }

    private static void AssertFile(string file, HashSet<string> inSlice, HashSet<string> laterSlice)
    {
        using var document = JsonDocument.Parse(
            File.ReadAllBytes(Path.Combine(SpecLocator.Find(), "conformance", "scenarios", file))
        );
        var ids = new HashSet<string>(System.StringComparer.Ordinal);
        foreach (var scenario in document.RootElement.GetProperty("scenarios").EnumerateArray())
        {
            ids.Add(scenario.GetProperty("id").GetString()!);
        }

        foreach (var id in ids)
        {
            Expect.That(
                inSlice.Contains(id) || laterSlice.Contains(id),
                $"{file}::{id} is not classified for this slice"
            );
        }

        foreach (var id in inSlice)
        {
            Expect.That(ids.Contains(id), $"{file} is missing in-slice id {id}");
        }

        foreach (var id in laterSlice)
        {
            Expect.That(ids.Contains(id), $"{file} is missing later-slice id {id}");
        }
    }
}
