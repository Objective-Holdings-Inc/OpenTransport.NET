// Copyright (c) 2026 Objective Holdings Inc.
// SPDX-License-Identifier: LicenseRef-Objective-Holdings-SAL-1.0
// Source-available, not open source. Use is subject to LICENSE.md in the repository root.
using System;
using System.Buffers;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using OpenTransport.Serialization;
using TUnit.Core;

namespace OpenTransport.Session.Tests;

/// <summary>
/// Contract suite for <see cref="SubjectRevoker"/> over <see cref="InMemoryBackplane"/> (#251 slice 5).
/// Recording targets stand in for WebSocket, WebTransport, and REST hosts attached on two servers.
/// </summary>
internal sealed class SubjectRevokerTests
{
    private static readonly TimeSpan Bound = TimeSpan.FromSeconds(10);

    [Test]
    public async Task CrossServerRevocationCoversWebSocketWebTransportAndRestHosts()
    {
        var backplane = new InMemoryBackplane();
        await using var server1 = new SubjectRevoker(
            backplane,
            static (_, _, _) => ValueTask.FromResult(false)
        );
        await using var server2 = new SubjectRevoker(
            backplane,
            static (_, _, _) => ValueTask.FromResult(false)
        );
        await server1.StartAsync();
        await server2.StartAsync();

        var s1Ws = new RecordingRevocationTarget("ws");
        var s1Wt = new RecordingRevocationTarget("wt");
        var s1Rest = new RecordingRevocationTarget("rest");
        var s2Ws = new RecordingRevocationTarget("ws");
        var s2Wt = new RecordingRevocationTarget("wt");
        var s2Rest = new RecordingRevocationTarget("rest");
        using var a1 = server1.Attach(s1Ws);
        using var a2 = server1.Attach(s1Wt);
        using var a3 = server1.Attach(s1Rest);
        using var b1 = server2.Attach(s2Ws);
        using var b2 = server2.Attach(s2Wt);
        using var b3 = server2.Attach(s2Rest);

        foreach (var host in new[] { s1Ws, s1Wt, s1Rest, s2Ws, s2Wt, s2Rest })
        {
            host.Add("alice", "https://issuer.example");
            host.Add("bob", "https://issuer.example");
        }

        var remoteClosed = Task.WhenAll(
            s2Ws.WaitRevokedAsync("alice", "https://issuer.example"),
            s2Wt.WaitRevokedAsync("alice", "https://issuer.example"),
            s2Rest.WaitRevokedAsync("alice", "https://issuer.example")
        );

        await server1.RevokeBySubjectAsync("alice", "https://issuer.example");

        Expect.That(
            s1Ws.IsRevoked("alice", "https://issuer.example"),
            "server1 ws closed locally first"
        );
        Expect.That(
            s1Wt.IsRevoked("alice", "https://issuer.example"),
            "server1 wt closed locally first"
        );
        Expect.That(
            s1Rest.IsRevoked("alice", "https://issuer.example"),
            "server1 rest closed locally first"
        );
        await remoteClosed.WaitAsync(Bound);
        Expect.That(
            s2Ws.IsRevoked("alice", "https://issuer.example"),
            "server2 ws closed via backplane"
        );
        Expect.That(
            s2Wt.IsRevoked("alice", "https://issuer.example"),
            "server2 wt closed via backplane"
        );
        Expect.That(
            s2Rest.IsRevoked("alice", "https://issuer.example"),
            "server2 rest closed via backplane"
        );
        Expect.That(
            !s2Ws.IsRevoked("bob", "https://issuer.example"),
            "non-matching subject stayed open"
        );
    }

    [Test]
    public async Task RemoteRevocationClosesHandshakeInProgressSessions()
    {
        var backplane = new InMemoryBackplane();
        await using var server1 = new SubjectRevoker(
            backplane,
            static (_, _, _) => ValueTask.FromResult(false)
        );
        await using var server2 = new SubjectRevoker(
            backplane,
            static (_, _, _) => ValueTask.FromResult(false)
        );
        await server1.StartAsync();
        await server2.StartAsync();

        var local = new RecordingRevocationTarget("ws");
        var remote = new RecordingRevocationTarget("wt");
        remote.PendingHandshakeSubjects.Add(("alice", "https://issuer.example"));
        using var a = server1.Attach(local);
        using var b = server2.Attach(remote);

        var pendingClosed = remote.WaitPendingRevokedAsync("alice", "https://issuer.example");
        await server1.RevokeBySubjectAsync("alice", "https://issuer.example");
        await pendingClosed.WaitAsync(Bound);
        Expect.That(
            remote.PendingRevoked.Contains(("alice", "https://issuer.example")),
            "handshake-in-progress subject closed on remote"
        );
    }

    [Test]
    public async Task LocalCloseRunsBeforePublishFailureAndIsIdempotent()
    {
        var backplane = new PublishFailsBackplane();
        await using var revoker = new SubjectRevoker(
            backplane,
            static (_, _, _) => ValueTask.FromResult(false)
        );
        await revoker.StartAsync();
        var host = new RecordingRevocationTarget("rest");
        host.Add("alice", "https://issuer.example");
        using var reg = revoker.Attach(host);

        await ExpectThrowsAsync<InvalidOperationException>(() =>
            revoker.RevokeBySubjectAsync("alice", "https://issuer.example").AsTask()
        );
        Expect.That(
            host.IsRevoked("alice", "https://issuer.example"),
            "local sessions closed even when publish failed"
        );

        await ExpectThrowsAsync<InvalidOperationException>(() =>
            revoker.RevokeBySubjectAsync("alice", "https://issuer.example").AsTask()
        );
        Expect.That(host.RevokeCount == 2, "repeating revoke is idempotent and safe");
    }

    [Test]
    public async Task HostLevelRevokeStaysLocalOnly()
    {
        var inner = new InMemoryBackplane();
        var backplane = new CountingBackplane(inner);
        await using var server1 = new SubjectRevoker(
            backplane,
            static (_, _, _) => ValueTask.FromResult(false)
        );
        await using var server2 = new SubjectRevoker(
            backplane,
            static (_, _, _) => ValueTask.FromResult(false)
        );
        await server1.StartAsync();
        await server2.StartAsync();
        var publishesAfterStart = backplane.PublishCount;

        var local = new RecordingRevocationTarget("ws");
        var remote = new RecordingRevocationTarget("ws");
        local.Add("alice", "https://issuer.example");
        remote.Add("alice", "https://issuer.example");
        using var a = server1.Attach(local);
        using var b = server2.Attach(remote);

        _ = await local.RevokeBySubjectAsync("alice", "https://issuer.example");
        Expect.That(
            local.IsRevoked("alice", "https://issuer.example"),
            "local host revoke closed local"
        );
        Expect.That(
            !remote.IsRevoked("alice", "https://issuer.example"),
            "host-level revoke did not close server 2"
        );
        Expect.That(
            backplane.PublishCount == publishesAfterStart,
            "host-level revoke published nothing on the backplane"
        );
    }

    [Test]
    public async Task OutageRecoveryChecksDistinctSubjectsAndRevokesOnlyRevoked()
    {
        var backplane = new InMemoryBackplane();
        var checks = new ConcurrentQueue<(string Subject, string Issuer)>();
        var revokedStore = new HashSet<(string, string)>();
        await using var revoker = new SubjectRevoker(
            backplane,
            (subject, issuer, _) =>
            {
                checks.Enqueue((subject, issuer));
                return ValueTask.FromResult(revokedStore.Contains((subject, issuer)));
            }
        );
        await revoker.StartAsync();

        var ws = new RecordingRevocationTarget("ws");
        var wt = new RecordingRevocationTarget("wt");
        var rest = new RecordingRevocationTarget("rest");
        ws.Add("alice", "https://issuer.example");
        wt.Add("alice", "https://issuer.example");
        rest.Add("bob", "https://issuer.example");
        using var a = revoker.Attach(ws);
        using var b = revoker.Attach(wt);
        using var c = revoker.Attach(rest);

        var aliceClosed = Task.WhenAll(
            ws.WaitRevokedAsync("alice", "https://issuer.example"),
            wt.WaitRevokedAsync("alice", "https://issuer.example")
        );
        backplane.Cut(BackplaneCodec.REVOCATION_CHANNEL);
        revokedStore.Add(("alice", "https://issuer.example"));
        backplane.Restore(BackplaneCodec.REVOCATION_CHANNEL);

        await aliceClosed.WaitAsync(Bound);
        await WaitUntilAsync(() => checks.Count >= 2, Bound);

        Expect.That(
            checks.Count == 2,
            "isRevokedAsync invoked once per distinct connected subject"
        );
        Expect.That(
            checks.Any(x => x.Subject == "alice") && checks.Any(x => x.Subject == "bob"),
            "both WS/WT alice and REST bob were checked"
        );
        Expect.That(
            ws.IsRevoked("alice", "https://issuer.example"),
            "revoked subject closed on ws"
        );
        Expect.That(
            wt.IsRevoked("alice", "https://issuer.example"),
            "revoked subject closed on wt"
        );
        Expect.That(
            !rest.IsRevoked("bob", "https://issuer.example"),
            "non-revoked subject stayed open"
        );
    }

    [Test]
    public async Task OverlappingReconnectRunsFollowUpPassAndCorruptMessageTriggersRecovery()
    {
        var backplane = new InMemoryBackplane();
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var passCount = 0;
        await using var revoker = new SubjectRevoker(
            backplane,
            async (subject, issuer, ct) =>
            {
                Interlocked.Increment(ref passCount);
                entered.TrySetResult();
                await gate.Task.WaitAsync(ct);
                return subject == "alice";
            }
        );
        await revoker.StartAsync();
        var host = new RecordingRevocationTarget("ws");
        host.Add("alice", "https://issuer.example");
        host.Add("bob", "https://issuer.example");
        using var reg = revoker.Attach(host);

        backplane.Cut(BackplaneCodec.REVOCATION_CHANNEL);
        backplane.Restore(BackplaneCodec.REVOCATION_CHANNEL);
        await entered.Task.WaitAsync(Bound);

        // Second gap while recovery is held: must schedule a follow-up pass.
        backplane.Cut(BackplaneCodec.REVOCATION_CHANNEL);
        backplane.Restore(BackplaneCodec.REVOCATION_CHANNEL);
        gate.TrySetResult();

        await host.WaitRevokedAsync("alice", "https://issuer.example").WaitAsync(Bound);
        await WaitUntilAsync(() => Volatile.Read(ref passCount) >= 3, Bound);
        Expect.That(
            Volatile.Read(ref passCount) >= 3,
            "overlapping OnReconnected ran a follow-up recovery pass"
        );

        // Corrupt / unreadable revocation envelope also triggers recovery (not ignored).
        var before = Volatile.Read(ref passCount);
        await backplane.PublishAsync(
            BackplaneCodec.REVOCATION_CHANNEL,
            new byte[] { 0xFF, 0x00, 0x01 },
            CancellationToken.None
        );
        await WaitUntilAsync(() => Volatile.Read(ref passCount) > before, Bound);
    }

    [Test]
    public async Task ThrowingCheckRaisesRecoveryFailedFailsClosedAndContinues()
    {
        var backplane = new InMemoryBackplane();
        var seen = new ConcurrentQueue<string>();
        await using var revoker = new SubjectRevoker(
            backplane,
            (subject, issuer, _) =>
            {
                seen.Enqueue(subject);
                if (subject == "alice")
                {
                    throw new InvalidOperationException("credential-store fault");
                }

                return ValueTask.FromResult(false);
            }
        );
        var failed = new TaskCompletionSource<Exception>(
            TaskCreationOptions.RunContinuationsAsynchronously
        );
        revoker.RecoveryFailed += ex => failed.TrySetResult(ex);
        await revoker.StartAsync();

        var host = new RecordingRevocationTarget("rest");
        host.Add("alice", "https://issuer.example");
        host.Add("bob", "https://issuer.example");
        using var reg = revoker.Attach(host);

        backplane.Cut(BackplaneCodec.REVOCATION_CHANNEL);
        backplane.Restore(BackplaneCodec.REVOCATION_CHANNEL);

        var fault = await failed.Task.WaitAsync(Bound);
        Expect.That(
            fault is InvalidOperationException,
            "RecoveryFailed raised for throwing isRevokedAsync"
        );
        await host.WaitRevokedAsync("alice", "https://issuer.example").WaitAsync(Bound);
        await WaitUntilAsync(() => seen.Contains("bob"), Bound);
        Expect.That(
            host.IsRevoked("alice", "https://issuer.example"),
            "fail closed for throwing subject"
        );
        Expect.That(
            !host.IsRevoked("bob", "https://issuer.example"),
            "remaining subjects still checked"
        );
    }

    [Test]
    public async Task NullCallbackDisposedAndCodecRefusals()
    {
        try
        {
            await using var _ = new SubjectRevoker(new InMemoryBackplane(), null!);
            Expect.That(false, "null isRevokedAsync must throw ArgumentNullException");
        }
        catch (ArgumentNullException)
        {
            // expected
        }

        await using var revoker = new SubjectRevoker(
            new InMemoryBackplane(),
            static (_, _, _) => ValueTask.FromResult(false)
        );
        await revoker.DisposeAsync();
        await ExpectThrowsAsync<ObjectDisposedException>(() => revoker.StartAsync().AsTask());
        await ExpectThrowsAsync<ObjectDisposedException>(() =>
            revoker.RevokeBySubjectAsync("a", "b").AsTask()
        );
        try
        {
            _ = revoker.Attach(new RecordingRevocationTarget("ws"));
            Expect.That(false, "disposed revoker rejects Attach");
        }
        catch (ObjectDisposedException)
        {
            // expected
        }

        var buffer = new ArrayBufferWriter<byte>();
        Expect.That(
            BackplaneCodec.WriteRevocationEnvelope(buffer, "alice", "https://issuer.example")
                == WireReason.None,
            "revocation envelope encodes"
        );
        Expect.That(
            BackplaneCodec.TryReadRevocationEnvelope(
                buffer.WrittenSpan,
                out var subject,
                out var issuer
            )
                && subject == "alice"
                && issuer == "https://issuer.example",
            "revocation envelope round-trips"
        );
        Expect.That(
            !BackplaneCodec.TryReadRevocationEnvelope(buffer.WrittenSpan[..^1], out _, out _),
            "truncated envelope refused"
        );
        Expect.That(
            !BackplaneCodec.TryReadRevocationEnvelope(
                new byte[BackplaneCodec.MAX_REVOCATION_ENVELOPE_BYTES + 1],
                out _,
                out _
            ),
            "oversized envelope refused"
        );
        Expect.That(
            !BackplaneCodec.REVOCATION_CHANNEL.StartsWith("hub:", StringComparison.Ordinal),
            "revocation channel is distinct from hub: channels"
        );
    }

    [Test]
    public async Task EmptySubjectOrIssuerRefusedBeforePublish()
    {
        var inner = new InMemoryBackplane();
        var backplane = new CountingBackplane(inner);
        await using var revoker = new SubjectRevoker(
            backplane,
            static (_, _, _) => ValueTask.FromResult(false)
        );
        await revoker.StartAsync();
        var before = backplane.PublishCount;
        await ExpectThrowsAsync<ArgumentException>(() =>
            revoker.RevokeBySubjectAsync("", "https://issuer.example").AsTask()
        );
        await ExpectThrowsAsync<ArgumentException>(() =>
            revoker.RevokeBySubjectAsync("alice", "").AsTask()
        );
        Expect.That(backplane.PublishCount == before, "empty subject/issuer never published");
    }

    [Test]
    public async Task StrictCodecRefusalsForTrailingBytesWrongShapeAndEmptyFields()
    {
        var ok = new ArrayBufferWriter<byte>();
        Expect.That(
            BackplaneCodec.WriteRevocationEnvelope(ok, "alice", "iss") == WireReason.None,
            "encode"
        );
        var withTrailing = new byte[ok.WrittenCount + 1];
        ok.WrittenSpan.CopyTo(withTrailing);
        withTrailing[^1] = 0xC0;
        Expect.That(
            !BackplaneCodec.TryReadRevocationEnvelope(withTrailing, out _, out _),
            "trailing bytes refused"
        );

        // A bare MessagePack nil / wrong map is never a revocation envelope.
        Expect.That(!BackplaneCodec.TryReadRevocationEnvelope([0xC0], out _, out _), "nil refused");
        Expect.That(
            !BackplaneCodec.TryReadRevocationEnvelope([0x82, 0xA1, 0x61, 0xA1, 0x62], out _, out _),
            "wrong shape/map refused"
        );

        // MessagePack fixarray(2) with empty / nil subject or issuer must be refused.
        Expect.That(
            !BackplaneCodec.TryReadRevocationEnvelope(
                [0x92, 0xA0, 0xA3, (byte)'i', (byte)'s', (byte)'s'],
                out _,
                out _
            ),
            "empty-string subject array refused"
        );
        Expect.That(
            !BackplaneCodec.TryReadRevocationEnvelope(
                [0x92, 0xC0, 0xA3, (byte)'i', (byte)'s', (byte)'s'],
                out _,
                out _
            ),
            "nil subject array refused"
        );
        Expect.That(
            !BackplaneCodec.TryReadRevocationEnvelope(
                [0x92, 0xA5, (byte)'a', (byte)'l', (byte)'i', (byte)'c', (byte)'e', 0xA0],
                out _,
                out _
            ),
            "empty-string issuer array refused"
        );
        Expect.That(
            !BackplaneCodec.TryReadRevocationEnvelope(
                [0x92, 0xA5, (byte)'a', (byte)'l', (byte)'i', (byte)'c', (byte)'e', 0xC0],
                out _,
                out _
            ),
            "nil issuer array refused"
        );

        await ExpectThrowsAsync<ArgumentException>(() =>
        {
            BackplaneCodec.WriteRevocationEnvelope(new ArrayBufferWriter<byte>(), "", "iss");
            return Task.CompletedTask;
        });
        await ExpectThrowsAsync<ArgumentException>(() =>
        {
            BackplaneCodec.WriteRevocationEnvelope(new ArrayBufferWriter<byte>(), "alice", "");
            return Task.CompletedTask;
        });
    }

    [Test]
    public async Task OversizedOnMessageTriggersRecovery()
    {
        var backplane = new InMemoryBackplane();
        var checks = 0;
        await using var revoker = new SubjectRevoker(
            backplane,
            (_, _, _) =>
            {
                Interlocked.Increment(ref checks);
                return ValueTask.FromResult(false);
            }
        );
        await revoker.StartAsync();
        var host = new RecordingRevocationTarget("ws");
        host.Add("alice", "https://issuer.example");
        using var reg = revoker.Attach(host);

        var oversized = new byte[BackplaneCodec.MAX_REVOCATION_ENVELOPE_BYTES + 1];
        oversized.AsSpan().Fill(0xA1);
        await backplane.PublishAsync(
            BackplaneCodec.REVOCATION_CHANNEL,
            oversized,
            CancellationToken.None
        );
        await WaitUntilAsync(() => Volatile.Read(ref checks) >= 1, Bound);
        Expect.That(Volatile.Read(ref checks) >= 1, "oversized OnMessage triggered recovery");
    }

    [Test]
    public async Task RevocationStormOverflowTriggersRecoveryWithoutTaskFlood()
    {
        var backplane = new InMemoryBackplane();
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var revokedStore = new HashSet<(string Subject, string Issuer)>();
        var recoveryChecks = new ConcurrentQueue<(string Subject, string Issuer)>();
        await using var revoker = new SubjectRevoker(
            backplane,
            (subject, issuer, _) =>
            {
                recoveryChecks.Enqueue((subject, issuer));
                return ValueTask.FromResult(revokedStore.Contains((subject, issuer)));
            }
        );
        await revoker.StartAsync();

        var host = new GatedRecordingTarget(gate);
        host.Add("dropped", "iss");
        for (var i = 0; i < SubjectRevoker.MAX_PENDING_REVOCATIONS + 64; i++)
        {
            host.Add($"s{i}", "iss");
        }

        using var reg = revoker.Attach(host);

        var first = new ArrayBufferWriter<byte>();
        Expect.That(
            BackplaneCodec.WriteRevocationEnvelope(first, "s0", "iss") == WireReason.None,
            "encode first"
        );
        await backplane.PublishAsync(
            BackplaneCodec.REVOCATION_CHANNEL,
            first.WrittenMemory,
            CancellationToken.None
        );
        await WaitUntilAsync(() => host.InFlight >= 1, Bound);

        for (var i = 0; i < SubjectRevoker.MAX_PENDING_REVOCATIONS + 32; i++)
        {
            var buf = new ArrayBufferWriter<byte>();
            Expect.That(
                BackplaneCodec.WriteRevocationEnvelope(buf, $"s{i}", "iss") == WireReason.None,
                "encode storm envelope"
            );
            await backplane.PublishAsync(
                BackplaneCodec.REVOCATION_CHANNEL,
                buf.WrittenMemory,
                CancellationToken.None
            );
        }

        revokedStore.Add(("dropped", "iss"));
        gate.TrySetResult();
        await WaitUntilAsync(() => host.IsRevoked("dropped", "iss"), Bound);
        Expect.That(host.MaxInFlight == 1, "single worker: at most one host revoke in flight");
        Expect.That(
            host.RevokeCount < SubjectRevoker.MAX_PENDING_REVOCATIONS,
            "overflow cleared the pending queue instead of draining every envelope"
        );
        Expect.That(
            recoveryChecks.Any(pair => pair.Subject == "dropped" && pair.Issuer == "iss"),
            "overflow recovery checked the dropped subject"
        );
        Expect.That(
            host.IsRevoked("dropped", "iss"),
            "overflow recovery revoked the dropped subject"
        );
    }

    [Test]
    public async Task StartAsyncFailsThenSucceedsOnRetry()
    {
        var backplane = new FailOnceSubscribeBackplane();
        await using var revoker = new SubjectRevoker(
            backplane,
            static (_, _, _) => ValueTask.FromResult(false)
        );
        await ExpectThrowsAsync<InvalidOperationException>(() => revoker.StartAsync().AsTask());
        await revoker.StartAsync();
        Expect.That(backplane.SubscribeAttempts == 2, "second StartAsync retried subscribe");
    }

    [Test]
    public async Task DisposeAsyncCancelsInFlightRecoveryCheckWithoutRecoveryFailed()
    {
        var backplane = new InMemoryBackplane();
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var failures = 0;
        await using var revoker = new SubjectRevoker(
            backplane,
            async (_, _, ct) =>
            {
                entered.TrySetResult();
                await Task.Delay(Timeout.InfiniteTimeSpan, ct);
                return true;
            }
        );
        revoker.RecoveryFailed += _ => Interlocked.Increment(ref failures);
        await revoker.StartAsync();
        var host = new RecordingRevocationTarget("ws");
        host.Add("alice", "https://issuer.example");
        using var reg = revoker.Attach(host);
        revoker.RequestRecovery();
        await entered.Task.WaitAsync(Bound);
        await revoker.DisposeAsync();
        Expect.That(
            Volatile.Read(ref failures) == 0,
            "shutdown cancel must not raise RecoveryFailed"
        );
    }

    [Test]
    public async Task StartAsyncDisposeAsyncRaceThrowsObjectDisposed()
    {
        var backplane = new HangSubscribeBackplane();
        await using var revoker = new SubjectRevoker(
            backplane,
            static (_, _, _) => ValueTask.FromResult(false)
        );
        var starting = revoker.StartAsync().AsTask();
        await backplane.SubscribeEntered.Task.WaitAsync(Bound);
        var disposing = revoker.DisposeAsync().AsTask();
        backplane.ReleaseSubscribe.TrySetResult();
        await ExpectThrowsAsync<ObjectDisposedException>(() => starting);
        await disposing;
    }

    [Test]
    public async Task DisposeAsyncAwaitsSubscriptionTeardownFaultOnStartRace()
    {
        var disposeFault = new InvalidOperationException("subscription dispose failed");
        var backplane = new HangSubscribeBackplane
        {
            DisposeEntered = new(TaskCreationOptions.RunContinuationsAsynchronously),
            ReleaseDispose = new(TaskCreationOptions.RunContinuationsAsynchronously),
            DisposeFault = disposeFault,
        };
        var revoker = new SubjectRevoker(
            backplane,
            static (_, _, _) => ValueTask.FromResult(false)
        );
        var starting = revoker.StartAsync().AsTask();
        await backplane.SubscribeEntered.Task.WaitAsync(Bound).ConfigureAwait(false);
        var disposing = revoker.DisposeAsync().AsTask();
        backplane.ReleaseSubscribe.TrySetResult();
        await ExpectThrowsAsync<ObjectDisposedException>(() => starting).ConfigureAwait(false);
        await backplane.DisposeEntered!.Task.WaitAsync(Bound).ConfigureAwait(false);
        Expect.That(
            !disposing.IsCompleted,
            "DisposeAsync must await subscription.DisposeAsync on the disposeNow race"
        );
        backplane.ReleaseDispose!.TrySetResult();
        try
        {
            await disposing.ConfigureAwait(false);
            Expect.That(false, "DisposeAsync must propagate subscription.DisposeAsync fault");
        }
        catch (InvalidOperationException ex)
        {
            Expect.That(
                ex.Message.Contains("subscription dispose failed", StringComparison.Ordinal),
                ex.Message
            );
        }
    }

    [Test]
    public async Task LocalHostFaultStillPublishesAndAggregates()
    {
        var inner = new InMemoryBackplane();
        var backplane = new CountingBackplane(inner);
        await using var server1 = new SubjectRevoker(
            backplane,
            static (_, _, _) => ValueTask.FromResult(false)
        );
        await using var server2 = new SubjectRevoker(
            backplane,
            static (_, _, _) => ValueTask.FromResult(false)
        );
        await server1.StartAsync();
        await server2.StartAsync();

        var failing = new ThrowingRevocationTarget();
        var ok = new RecordingRevocationTarget("ws");
        ok.Add("alice", "https://issuer.example");
        var remote = new RecordingRevocationTarget("ws");
        remote.Add("alice", "https://issuer.example");
        using var a = server1.Attach(failing);
        using var b = server1.Attach(ok);
        using var c = server2.Attach(remote);

        var remoteClosed = remote.WaitRevokedAsync("alice", "https://issuer.example");
        await ExpectThrowsAsync<InvalidOperationException>(() =>
            server1.RevokeBySubjectAsync("alice", "https://issuer.example").AsTask()
        );
        Expect.That(
            ok.IsRevoked("alice", "https://issuer.example"),
            "non-throwing local host still revoked"
        );
        await remoteClosed.WaitAsync(Bound);
        Expect.That(backplane.PublishCount >= 1, "publish ran despite local host fault");
    }

    [Test]
    public async Task DuplicateAttachIsReferenceCounted()
    {
        var backplane = new InMemoryBackplane();
        await using var revoker = new SubjectRevoker(
            backplane,
            static (_, _, _) => ValueTask.FromResult(false)
        );
        var host = new RecordingRevocationTarget("ws");
        host.Add("alice", "https://issuer.example");
        var first = revoker.Attach(host);
        var second = revoker.Attach(host);
        await revoker.RevokeBySubjectAsync("alice", "https://issuer.example");
        Expect.That(host.RevokeCount == 1, "duplicate Attach invokes host once");
        first.Dispose();
        host.Add("bob", "https://issuer.example");
        await revoker.RevokeBySubjectAsync("bob", "https://issuer.example");
        Expect.That(host.RevokeCount == 2, "host stays attached until all registrations dispose");
        second.Dispose();
        host.Add("carol", "https://issuer.example");
        await revoker.RevokeBySubjectAsync("carol", "https://issuer.example");
        Expect.That(host.RevokeCount == 2, "fully detached host is not invoked");
        Expect.That(!host.IsRevoked("carol", "https://issuer.example"), "carol stayed open");
    }

    [Test]
    public async Task RecoveryFailedAndPublishedEnvelopeNeverExposeSubjectOrIssuerInLogs()
    {
        var failures = new ConcurrentQueue<string>();
        var backplane = new InMemoryBackplane();
        await using var revoker = new SubjectRevoker(
            backplane,
            static (subject, issuer, _) =>
                throw new InvalidOperationException("check-failed-without-identity")
        );
        revoker.RecoveryFailed += ex =>
        {
            failures.Enqueue(ex.ToString());
            Expect.That(
                !ex.ToString().Contains("alice", StringComparison.Ordinal)
                    && !ex.ToString().Contains("https://issuer.example", StringComparison.Ordinal),
                "RecoveryFailed must not carry subject or issuer"
            );
        };
        await revoker.StartAsync();
        var host = new RecordingRevocationTarget("ws");
        host.Add("alice", "https://issuer.example");
        using var reg = revoker.Attach(host);

        revoker.RequestRecovery();
        await WaitUntilAsync(() => !failures.IsEmpty, Bound);
        Expect.That(
            SessionCloseCode.AuthExpired.ToReason() == "auth-expired",
            "client wire close reason is the fixed token, never subject/issuer text"
        );
        Expect.That(
            !failures.TryPeek(out var first) || !first.Contains("alice", StringComparison.Ordinal),
            "logged RecoveryFailed text omitted subject"
        );
    }

    [Test]
    public async Task PendingPrincipalIsVisibleToRecoveryCollect()
    {
        var pair = new MemoryDuplexPair();
        var hold = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var options = new SessionOptions
        {
            TimeProvider = new ManualTimeProvider(SessionHarness.Start),
            HoldAuthentication = hold.Task,
        };
        await using var server = new SessionServer(
            pair.Server,
            options,
            new FixtureValidator(),
            new DeskCatalog()
        );
        server.Start();

        await pair.Client.Control.WriteAsync(
            FrameBytes.Encode(
                FrameType.Hello,
                pair.Client.Codec,
                (c, o) => ProtocolCodec.WriteHello(c, o, new Hello("2.1"))
            ),
            CancellationToken.None
        );
        _ = await pair.Client.Control.ReadAsync(CancellationToken.None);
        await pair.Client.Control.WriteAsync(
            FrameBytes.Encode(
                FrameType.Authenticate,
                pair.Client.Codec,
                (c, o) => ProtocolCodec.WriteAuthenticate(c, o, new Authenticate("member"))
            ),
            CancellationToken.None
        );

        await WaitUntilAsync(
            () =>
                server.TryGetAuthenticatedSubject(out var subject, out var issuer)
                && subject == "s1"
                && issuer == FixtureValidator.ISSUER,
            Bound
        );
        Expect.That(
            server.TryGetAuthenticatedSubject(out var s, out var i)
                && s == "s1"
                && i == FixtureValidator.ISSUER,
            "pending principal collected during HoldAuthentication"
        );
        hold.TrySetResult();
    }

    private static async Task ExpectThrowsAsync<TException>(Func<Task> action)
        where TException : Exception
    {
        try
        {
            await action();
            Expect.That(false, $"expected {typeof(TException).Name}");
        }
        catch (TException)
        {
            // expected
        }
    }

    private static async Task WaitUntilAsync(Func<bool> predicate, TimeSpan bound)
    {
        using var cts = new CancellationTokenSource(bound);
        while (!predicate())
        {
            cts.Token.ThrowIfCancellationRequested();
            await Task.Delay(10, cts.Token);
        }
    }

    private sealed class RecordingRevocationTarget(string kind) : IOpenTransportRevocationTarget
    {
        private readonly object _gate = new();
        private readonly HashSet<(string Subject, string Issuer)> _active = [];
        private readonly HashSet<(string Subject, string Issuer)> _revoked = [];
        private readonly Dictionary<
            (string Subject, string Issuer),
            TaskCompletionSource
        > _waiters = new();
        private readonly Dictionary<
            (string Subject, string Issuer),
            TaskCompletionSource
        > _pendingWaiters = new();

        internal string Kind { get; } = kind;
        internal int RevokeCount { get; private set; }
        internal HashSet<(string Subject, string Issuer)> PendingHandshakeSubjects { get; } = [];
        internal HashSet<(string Subject, string Issuer)> PendingRevoked { get; } = [];

        internal void Add(string subject, string issuer)
        {
            lock (_gate)
            {
                _active.Add((subject, issuer));
            }
        }

        internal bool IsRevoked(string subject, string issuer)
        {
            lock (_gate)
            {
                return _revoked.Contains((subject, issuer));
            }
        }

        internal Task WaitRevokedAsync(string subject, string issuer)
        {
            lock (_gate)
            {
                if (_revoked.Contains((subject, issuer)))
                {
                    return Task.CompletedTask;
                }

                if (!_waiters.TryGetValue((subject, issuer), out var tcs))
                {
                    tcs = new TaskCompletionSource(
                        TaskCreationOptions.RunContinuationsAsynchronously
                    );
                    _waiters[(subject, issuer)] = tcs;
                }

                return tcs.Task;
            }
        }

        internal Task WaitPendingRevokedAsync(string subject, string issuer)
        {
            lock (_gate)
            {
                if (PendingRevoked.Contains((subject, issuer)))
                {
                    return Task.CompletedTask;
                }

                if (!_pendingWaiters.TryGetValue((subject, issuer), out var tcs))
                {
                    tcs = new TaskCompletionSource(
                        TaskCreationOptions.RunContinuationsAsynchronously
                    );
                    _pendingWaiters[(subject, issuer)] = tcs;
                }

                return tcs.Task;
            }
        }

        public ValueTask<int> RevokeBySubjectAsync(
            string subject,
            string issuer,
            CancellationToken cancellationToken = default
        )
        {
            ArgumentNullException.ThrowIfNull(subject);
            ArgumentNullException.ThrowIfNull(issuer);
            cancellationToken.ThrowIfCancellationRequested();
            lock (_gate)
            {
                RevokeCount++;
                if (PendingHandshakeSubjects.Remove((subject, issuer)))
                {
                    PendingRevoked.Add((subject, issuer));
                    if (_pendingWaiters.TryGetValue((subject, issuer), out var pending))
                    {
                        pending.TrySetResult();
                    }
                }

                if (!_active.Remove((subject, issuer)))
                {
                    return ValueTask.FromResult(0);
                }

                _revoked.Add((subject, issuer));
                if (_waiters.TryGetValue((subject, issuer), out var tcs))
                {
                    tcs.TrySetResult();
                }

                return ValueTask.FromResult(1);
            }
        }

        public void CollectActiveSubjects(ISet<(string Subject, string Issuer)> destination)
        {
            ArgumentNullException.ThrowIfNull(destination);
            lock (_gate)
            {
                foreach (var pair in _active)
                {
                    destination.Add(pair);
                }
            }
        }
    }

    private sealed class ThrowingRevocationTarget : IOpenTransportRevocationTarget
    {
        public ValueTask<int> RevokeBySubjectAsync(
            string subject,
            string issuer,
            CancellationToken cancellationToken = default
        ) => throw new InvalidOperationException("host fault");

        public void CollectActiveSubjects(ISet<(string Subject, string Issuer)> destination) =>
            ArgumentNullException.ThrowIfNull(destination);
    }

    private sealed class GatedRecordingTarget(TaskCompletionSource gate)
        : IOpenTransportRevocationTarget
    {
        private readonly object _gate = new();
        private readonly HashSet<(string Subject, string Issuer)> _active = [];
        private readonly HashSet<(string Subject, string Issuer)> _revoked = [];
        private int _inFlight;
        private int _maxInFlight;

        internal int InFlight => Volatile.Read(ref _inFlight);
        internal int MaxInFlight => Volatile.Read(ref _maxInFlight);
        internal int RevokeCount { get; private set; }

        internal void Add(string subject, string issuer)
        {
            lock (_gate)
            {
                _active.Add((subject, issuer));
            }
        }

        internal bool IsRevoked(string subject, string issuer)
        {
            lock (_gate)
            {
                return _revoked.Contains((subject, issuer));
            }
        }

        public async ValueTask<int> RevokeBySubjectAsync(
            string subject,
            string issuer,
            CancellationToken cancellationToken = default
        )
        {
            var n = Interlocked.Increment(ref _inFlight);
            var snapshot = Volatile.Read(ref _maxInFlight);
            while (
                n > snapshot
                && Interlocked.CompareExchange(ref _maxInFlight, n, snapshot) != snapshot
            )
            {
                snapshot = Volatile.Read(ref _maxInFlight);
            }

            try
            {
                await gate.Task.WaitAsync(cancellationToken).ConfigureAwait(false);
                lock (_gate)
                {
                    RevokeCount++;
                    if (!_active.Remove((subject, issuer)))
                    {
                        return 0;
                    }

                    _revoked.Add((subject, issuer));
                    return 1;
                }
            }
            finally
            {
                Interlocked.Decrement(ref _inFlight);
            }
        }

        public void CollectActiveSubjects(ISet<(string Subject, string Issuer)> destination)
        {
            lock (_gate)
            {
                foreach (var pair in _active)
                {
                    destination.Add(pair);
                }

                foreach (var pair in _revoked)
                {
                    // Dropped subjects that were already revoked stay invisible to recovery.
                    _ = pair;
                }
            }
        }
    }

    private sealed class FailOnceSubscribeBackplane : IOpenTransportBackplane
    {
        private int _attempts;

        internal int SubscribeAttempts => Volatile.Read(ref _attempts);

        public ValueTask PublishAsync(
            string channel,
            ReadOnlyMemory<byte> message,
            CancellationToken cancellationToken
        ) => default;

        public ValueTask<IAsyncDisposable> SubscribeAsync(
            string channel,
            IOpenTransportBackplaneSubscriber subscriber,
            CancellationToken cancellationToken
        )
        {
            _ = channel;
            _ = subscriber;
            _ = cancellationToken;
            if (Interlocked.Increment(ref _attempts) == 1)
            {
                throw new InvalidOperationException("subscribe failed once");
            }

            return new ValueTask<IAsyncDisposable>(Noop.Instance);
        }

        private sealed class Noop : IAsyncDisposable
        {
            internal static readonly Noop Instance = new();

            public ValueTask DisposeAsync() => default;
        }
    }

    private sealed class HangSubscribeBackplane : IOpenTransportBackplane
    {
        internal TaskCompletionSource SubscribeEntered { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal TaskCompletionSource ReleaseSubscribe { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal TaskCompletionSource? DisposeEntered { get; init; }
        internal TaskCompletionSource? ReleaseDispose { get; init; }
        internal Exception? DisposeFault { get; init; }

        public ValueTask PublishAsync(
            string channel,
            ReadOnlyMemory<byte> message,
            CancellationToken cancellationToken
        ) => default;

        public async ValueTask<IAsyncDisposable> SubscribeAsync(
            string channel,
            IOpenTransportBackplaneSubscriber subscriber,
            CancellationToken cancellationToken
        )
        {
            _ = channel;
            _ = subscriber;
            _ = cancellationToken;
            SubscribeEntered.TrySetResult();
            // Ignore cancellation so DisposeAsync observes the disposeNow ObjectDisposedException path.
            await ReleaseSubscribe.Task.ConfigureAwait(false);
            return new Subscription(this);
        }

        private sealed class Subscription(HangSubscribeBackplane owner) : IAsyncDisposable
        {
            public async ValueTask DisposeAsync()
            {
                owner.DisposeEntered?.TrySetResult();
                if (owner.ReleaseDispose is not null)
                {
                    await owner.ReleaseDispose.Task.ConfigureAwait(false);
                }

                if (owner.DisposeFault is not null)
                {
                    throw owner.DisposeFault;
                }
            }
        }
    }

    private sealed class CountingBackplane(IOpenTransportBackplane inner) : IOpenTransportBackplane
    {
        private int _publishCount;

        internal int PublishCount => Volatile.Read(ref _publishCount);

        public ValueTask PublishAsync(
            string channel,
            ReadOnlyMemory<byte> message,
            CancellationToken cancellationToken
        )
        {
            Interlocked.Increment(ref _publishCount);
            return inner.PublishAsync(channel, message, cancellationToken);
        }

        public ValueTask<IAsyncDisposable> SubscribeAsync(
            string channel,
            IOpenTransportBackplaneSubscriber subscriber,
            CancellationToken cancellationToken
        ) => inner.SubscribeAsync(channel, subscriber, cancellationToken);
    }

    private sealed class PublishFailsBackplane : IOpenTransportBackplane
    {
        public ValueTask PublishAsync(
            string channel,
            ReadOnlyMemory<byte> message,
            CancellationToken cancellationToken
        ) => throw new InvalidOperationException("publish failed");

        public ValueTask<IAsyncDisposable> SubscribeAsync(
            string channel,
            IOpenTransportBackplaneSubscriber subscriber,
            CancellationToken cancellationToken
        )
        {
            _ = channel;
            _ = subscriber;
            _ = cancellationToken;
            return new ValueTask<IAsyncDisposable>(NoopSubscription.Instance);
        }

        private sealed class NoopSubscription : IAsyncDisposable
        {
            internal static readonly NoopSubscription Instance = new();

            public ValueTask DisposeAsync() => default;
        }
    }
}
