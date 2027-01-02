// Copyright (c) 2026 Objective Holdings Inc.
// SPDX-License-Identifier: LicenseRef-Objective-Holdings-SAL-1.0
// Source-available, not open source. Use is subject to LICENSE.md in the repository root.
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using OpenTransport.Session;
using StackExchange.Redis;
using TUnit.Core;

namespace OpenTransport.Session.StackExchangeRedis.Tests;

/// <summary>
/// Live Valkey contract coverage for <see cref="SubjectRevoker"/> (#251 slice 5), including
/// <c>CLIENT KILL</c> outage recovery. Serialized with the other Redis suite tests.
/// </summary>
[NotInParallel("session-redis")]
internal sealed class RedisSubjectRevokerContractTests
{
    private static readonly TimeSpan Bound = TimeSpan.FromSeconds(20);

    private static ConfigurationOptions CreateServerOptions(
        int database,
        string prefix,
        bool allowAdmin = false
    )
    {
        var options = ConfigurationOptions.Parse(ValkeyTestContainerHost.SharedConnectionString);
        options.DefaultDatabase = database;
        options.ChannelPrefix = RedisChannel.Literal(prefix);
        options.AbortOnConnectFail = false;
        if (allowAdmin)
        {
            options.AllowAdmin = true;
        }

        return options;
    }

    private static string UniquePrefix(int database) => $"ot-revok:{database}:{Guid.NewGuid():N}:";

    [Test]
    public async Task CrossServerRevocationOverValkeyClosesRemoteHosts()
    {
        var database = ValkeyTestContainerHost.ReserveSharedDatabase();
        var prefix = UniquePrefix(database);
        await using var backplaneA = new RedisBackplane(
            new RedisOptions { Configuration = CreateServerOptions(database, prefix) }
        );
        await using var backplaneB = new RedisBackplane(
            new RedisOptions { Configuration = CreateServerOptions(database, prefix) }
        );
        await using var serverA = new SubjectRevoker(
            backplaneA,
            static (_, _, _) => ValueTask.FromResult(false)
        );
        await using var serverB = new SubjectRevoker(
            backplaneB,
            static (_, _, _) => ValueTask.FromResult(false)
        );
        await serverA.StartAsync();
        await serverB.StartAsync();

        var localWs = new RecordingTarget();
        var localWt = new RecordingTarget();
        var localRest = new RecordingTarget();
        var remoteWs = new RecordingTarget();
        var remoteWt = new RecordingTarget();
        var remoteRest = new RecordingTarget();
        foreach (var host in new[] { localWs, localWt, localRest, remoteWs, remoteWt, remoteRest })
        {
            host.Add("alice", "https://issuer.example");
        }

        using var a1 = serverA.Attach(localWs);
        using var a2 = serverA.Attach(localWt);
        using var a3 = serverA.Attach(localRest);
        using var b1 = serverB.Attach(remoteWs);
        using var b2 = serverB.Attach(remoteWt);
        using var b3 = serverB.Attach(remoteRest);

        var remoteDone = Task.WhenAll(
            remoteWs.WaitRevokedAsync("alice", "https://issuer.example"),
            remoteWt.WaitRevokedAsync("alice", "https://issuer.example"),
            remoteRest.WaitRevokedAsync("alice", "https://issuer.example")
        );
        await serverA.RevokeBySubjectAsync("alice", "https://issuer.example");
        Expect.That(localWs.IsRevoked("alice", "https://issuer.example"), "local ws closed first");
        await remoteDone.WaitAsync(Bound);
        Expect.That(
            remoteRest.IsRevoked("alice", "https://issuer.example"),
            "remote rest via Valkey"
        );
    }

    [Test]
    public async Task PubSubDisconnectRunsRecoveryCallbackAcrossHosts()
    {
        var database = ValkeyTestContainerHost.ReserveSharedDatabase();
        var prefix = UniquePrefix(database);
        var adminOptions = CreateServerOptions(database, prefix, allowAdmin: true);
        await using var multiplexer = await ConnectionMultiplexer.ConnectAsync(adminOptions);
        await using var backplane = new RedisBackplane(multiplexer);
        var checks = new ConcurrentQueue<string>();
        var store = new HashSet<(string, string)>();
        await using var revoker = new SubjectRevoker(
            backplane,
            (subject, issuer, _) =>
            {
                checks.Enqueue(subject);
                return ValueTask.FromResult(store.Contains((subject, issuer)));
            }
        );
        await revoker.StartAsync();

        var ws = new RecordingTarget();
        var wt = new RecordingTarget();
        var rest = new RecordingTarget();
        ws.Add("alice", "https://issuer.example");
        wt.Add("alice", "https://issuer.example");
        rest.Add("bob", "https://issuer.example");
        using var a = revoker.Attach(ws);
        using var b = revoker.Attach(wt);
        using var c = revoker.Attach(rest);

        store.Add(("alice", "https://issuer.example"));
        // Terminate only pub/sub connections to force a real subscription disconnect/reconnect.
        _ = await multiplexer.GetDatabase().ExecuteAsync("CLIENT", "KILL", "TYPE", "pubsub");

        await ws.WaitRevokedAsync("alice", "https://issuer.example").WaitAsync(Bound);
        await WaitUntilAsync(() => checks.Contains("bob") && checks.Contains("alice"), Bound);
        Expect.That(
            checks.Count == 2,
            "one check per distinct connected subject after Valkey reconnect"
        );
        Expect.That(
            wt.IsRevoked("alice", "https://issuer.example"),
            "revoked subject closed on wt"
        );
        Expect.That(!rest.IsRevoked("bob", "https://issuer.example"), "non-revoked stayed open");
    }

    private static async Task WaitUntilAsync(Func<bool> predicate, TimeSpan bound)
    {
        using var cts = new CancellationTokenSource(bound);
        while (!predicate())
        {
            cts.Token.ThrowIfCancellationRequested();
            await Task.Delay(20, cts.Token);
        }
    }

    private sealed class RecordingTarget : IOpenTransportRevocationTarget
    {
        private readonly object _gate = new();
        private readonly HashSet<(string Subject, string Issuer)> _active = [];
        private readonly HashSet<(string Subject, string Issuer)> _revoked = [];
        private readonly Dictionary<
            (string Subject, string Issuer),
            TaskCompletionSource
        > _waiters = new();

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

        public ValueTask<int> RevokeBySubjectAsync(
            string subject,
            string issuer,
            CancellationToken cancellationToken = default
        )
        {
            lock (_gate)
            {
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
            lock (_gate)
            {
                foreach (var pair in _active)
                {
                    destination.Add(pair);
                }
            }
        }
    }
}
