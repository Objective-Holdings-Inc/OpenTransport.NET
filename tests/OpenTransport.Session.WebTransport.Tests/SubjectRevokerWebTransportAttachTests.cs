// Copyright (c) 2026 Objective Holdings Inc.
// SPDX-License-Identifier: LicenseRef-Objective-Holdings-SAL-1.0
// Source-available, not open source. Use is subject to LICENSE.md in the repository root.
using System;
using System.Threading.Tasks;
using OpenTransport.Session;
using TUnit.Core;

namespace OpenTransport.Session.WebTransport.Tests;

[NotInParallel("session-webtransport")]
internal sealed class SubjectRevokerWebTransportAttachTests
{
    private static readonly TimeSpan Bound = TimeSpan.FromSeconds(30);

    [Test]
    public async Task AttachSubjectRevokerRejectsSecondDistinctRevokerAndIsIdempotent()
    {
        await using var a = new SubjectRevoker(
            new InMemoryBackplane(),
            static (_, _, _) => ValueTask.FromResult(false)
        );
        await using var b = new SubjectRevoker(
            new InMemoryBackplane(),
            static (_, _, _) => ValueTask.FromResult(false)
        );
        await using var loop = await Loopback.StartAsync().ConfigureAwait(false);
        loop.Host.AttachSubjectRevoker(a);
        try
        {
            loop.Host.AttachSubjectRevoker(b);
            Expect.That(false, "second distinct revoker must throw");
        }
        catch (InvalidOperationException)
        {
            // expected
        }

        loop.Host.AttachSubjectRevoker(a);
    }

    [Test]
    public async Task SubjectRevokerRevokesReadyWebTransportSession()
    {
        var backplane = new InMemoryBackplane();
        await using var revoker = new SubjectRevoker(
            backplane,
            static (_, _, _) => ValueTask.FromResult(false)
        );
        await revoker.StartAsync();

        await using var loop = await Loopback.StartAsync().ConfigureAwait(false);
        loop.Host.AttachSubjectRevoker(revoker);
        loop.Tokens.Next = "member";
        await using var session = await loop.OpenAsync().ConfigureAwait(false);

        await revoker.RevokeBySubjectAsync("s1", FixtureValidator.Issuer).ConfigureAwait(false);
        await session.Server.Transport.WhenClosed.WaitAsync(Bound).ConfigureAwait(false);
        Expect.That(
            session.Server.Server.CloseCode == SessionCloseCode.AuthExpired,
            $"wt close {session.Server.Server.CloseCode}"
        );
        Expect.That(
            SessionCloseCode.AuthExpired.ToReason() == "auth-expired",
            "wire close reason is the fixed auth-expired token without subject/issuer"
        );
        Expect.That(revoker.AttachedHostCount == 1, "wt host attached");
        await loop.DisposeHostAsync().ConfigureAwait(false);
        Expect.That(revoker.AttachedHostCount == 0, "wt host dispose detached");
    }
}
