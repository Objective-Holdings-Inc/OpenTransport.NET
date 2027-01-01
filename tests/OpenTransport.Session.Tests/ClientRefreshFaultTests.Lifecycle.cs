// Copyright (c) 2026 Objective Holdings Inc.
// SPDX-License-Identifier: LicenseRef-Objective-Holdings-SAL-1.0
// Source-available, not open source. Use is subject to LICENSE.md in the repository root.
using System;
using System.Collections.Generic;
using System.Diagnostics.CodeAnalysis;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;
using OpenTransport.Serialization;
using TUnit.Core;

namespace OpenTransport.Session.Tests;

/// <summary>
/// The lifecycle probes of the PR OpenTransport.NET-archive#181 review (OpenTransport.NET-archive#88, OpenTransport.NET-archive#176): each scenario of a refresh, a close and a dispose runs 50
/// times on pool threads, with a forced full GC and the finalizers every 10 iterations, and fails on any unobserved
/// task exception, a hang (each wait is bounded) or an exception other than the one the client promises.
/// </summary>
[SuppressMessage(
    "Design",
    "CA1031:Do not catch general exception types",
    Justification = "The probes assert which exception comes out; a wrong one must be reported, not thrown past the assertion."
)]
[SuppressMessage(
    "Reliability",
    "CA2000:Dispose objects before losing scope",
    Justification = "Each probe disposes or closes the client itself: that is what it observes."
)]
internal sealed partial class ClientRefreshFaultTests
{
    private const int ProbeIterations = 50;
    private static readonly TimeSpan ProbeBound = TimeSpan.FromSeconds(10);

    private static ManualTimeProvider Clock() =>
        new(new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero));

    private static MemoryDuplexPair Pair() =>
        new(SessionTransportKind.WebTransport, SessionCodecKind.MessagePack);

    private static SessionClient Client(
        MemoryDuplexPair pair,
        ManualTimeProvider time,
        bool auto,
        AccessTokenProvider tokens
    ) =>
        new(
            pair.Client,
            new SessionClientOptions
            {
                CatalogVersion = "2.1",
                TimeProvider = time,
                EnableAutoRefresh = auto,
            },
            tokens
        );

    private static async Task<Exception?> Catch(Task t)
    {
        try
        {
            await t.WaitAsync(ProbeBound).ConfigureAwait(false);
            return null;
        }
        catch (Exception ex)
        {
            return ex;
        }
    }

    private static async Task<Exception?> Catch(ValueTask t) =>
        await Catch(t.AsTask()).ConfigureAwait(false);

    private static void Fail(int i, string what) =>
        throw new InvalidOperationException($"iteration {i}: {what}");

    private static string D(Exception? e) =>
        e is null ? "none" : e.GetType().Name + ": " + e.Message;

    // ---- harness: run N iterations on pool threads, collecting every unobserved task exception ----
    private static async Task Loop(string name, Func<int, Task> body)
    {
        ProbeCollect();
        var unobserved = new List<string>();
        void On(object? s, UnobservedTaskExceptionEventArgs a)
        {
            lock (unobserved)
            {
                unobserved.Add(
                    string.Join(
                        " | ",
                        a.Exception.InnerExceptions.Select(x => x.GetType().Name + ": " + x.Message)
                    )
                );
            }
        }

        TaskScheduler.UnobservedTaskException += On;
        try
        {
            for (var i = 0; i < ProbeIterations; i++)
            {
                await ProbeRun(body, i).ConfigureAwait(false);
                if (i % 10 == 9)
                {
                    ProbeCollect();
                }
            }

            ProbeCollect();
        }
        finally
        {
            TaskScheduler.UnobservedTaskException -= On;
        }

        lock (unobserved)
        {
            Expect.That(
                unobserved.Count == 0,
                $"{name}: unobserved: {string.Join(" || ", unobserved.Distinct())}"
            );
        }
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static Task ProbeRun(Func<int, Task> body, int i) => Task.Run(() => body(i));

    private static void ProbeCollect()
    {
        for (var i = 0; i < 2; i++)
        {
            GC.Collect(GC.MaxGeneration, GCCollectionMode.Forced, blocking: true, compacting: true);
            GC.WaitForPendingFinalizers();
        }
    }

    // a) refresh in the provider during DisposeAsync
    [Test]
    public Task P1_RefreshInProviderDuringDispose() =>
        Loop(
            nameof(P1_RefreshInProviderDuringDispose),
            async i =>
            {
                var time = Clock();
                var pair = Pair();
                var calls = 0;
                var entered = new TaskCompletionSource(
                    TaskCreationOptions.RunContinuationsAsynchronously
                );
                var release = new TaskCompletionSource(
                    TaskCreationOptions.RunContinuationsAsynchronously
                );
                var client = Client(
                    pair,
                    time,
                    false,
                    async (_, _) =>
                    {
                        if (Interlocked.Increment(ref calls) == 1)
                        {
                            return "m1";
                        }

                        entered.TrySetResult();
                        await release.Task.ConfigureAwait(false);
                        return "m" + calls;
                    }
                );
                await HandshakeAsync(pair, client, TimeSpan.FromSeconds(300)).ConfigureAwait(false);
                var refresh = client.RefreshAuthenticationAsync(CancellationToken.None).AsTask();
                await entered.Task.WaitAsync(ProbeBound).ConfigureAwait(false);
                var d = await Catch(client.DisposeAsync()).ConfigureAwait(false);
                if (d is not null)
                {
                    Fail(i, "dispose raised " + D(d));
                }

                release.TrySetResult();
                var e = await Catch(refresh).ConfigureAwait(false);
                if (e is not SessionClosedException)
                {
                    Fail(i, "refresh ended " + D(e));
                }
            }
        );

    // refresh waiting for its answer during DisposeAsync; the awaited wait gets SessionClosedException
    [Test]
    public Task P2_RefreshAwaitingAnswerDuringDispose() =>
        Loop(
            nameof(P2_RefreshAwaitingAnswerDuringDispose),
            async i =>
            {
                var time = Clock();
                var pair = Pair();
                var client = Client(
                    pair,
                    time,
                    false,
                    (_, _) => new ValueTask<string?>("m" + Guid.NewGuid())
                );
                await HandshakeAsync(pair, client, TimeSpan.FromSeconds(300)).ConfigureAwait(false);
                var refresh = client.RefreshAuthenticationAsync(CancellationToken.None).AsTask();
                var sent = await ReadServerControlAsync(pair).ConfigureAwait(false);
                if (sent.Type != FrameType.Refresh)
                {
                    Fail(i, "no REFRESH");
                }

                var d = await Catch(client.DisposeAsync()).ConfigureAwait(false);
                if (d is not null)
                {
                    Fail(i, "dispose raised " + D(d));
                }

                var e = await Catch(refresh).ConfigureAwait(false);
                if (e is not SessionClosedException)
                {
                    Fail(i, "refresh ended " + D(e));
                }
            }
        );

    // awaited wait, server closes with a code: SessionClosedException carries it
    [Test]
    public Task P2b_AwaitedWaitGetsCloseCode() =>
        Loop(
            nameof(P2b_AwaitedWaitGetsCloseCode),
            async i =>
            {
                var time = Clock();
                var pair = Pair();
                var client = Client(
                    pair,
                    time,
                    false,
                    (_, _) => new ValueTask<string?>("m" + Guid.NewGuid())
                );
                await HandshakeAsync(pair, client, TimeSpan.FromSeconds(300)).ConfigureAwait(false);
                var refresh = client.RefreshAuthenticationAsync(CancellationToken.None).AsTask();
                _ = await ReadServerControlAsync(pair).ConfigureAwait(false);
                await pair
                    .Server.CloseAsync(SessionCloseCode.SubjectChanged, CancellationToken.None)
                    .ConfigureAwait(false);
                var e = await Catch(refresh).ConfigureAwait(false);
                if (e is not SessionClosedException { CloseCode: SessionCloseCode.SubjectChanged })
                {
                    Fail(i, "refresh ended " + D(e));
                }

                var d = await Catch(client.DisposeAsync()).ConfigureAwait(false);
                if (d is not null)
                {
                    Fail(i, "dispose raised " + D(d));
                }
            }
        );

    // refresh waiting for the gate during CloseAsync
    [Test]
    public Task P3_RefreshWaitingForGateDuringClose() =>
        Loop(
            nameof(P3_RefreshWaitingForGateDuringClose),
            async i =>
            {
                var time = Clock();
                var pair = Pair();
                var client = Client(
                    pair,
                    time,
                    false,
                    (_, _) => new ValueTask<string?>("m" + Guid.NewGuid())
                );
                await HandshakeAsync(pair, client, TimeSpan.FromSeconds(300)).ConfigureAwait(false);
                var first = client.RefreshAuthenticationAsync(CancellationToken.None).AsTask();
                _ = await ReadServerControlAsync(pair).ConfigureAwait(false);
                var second = client.RefreshAuthenticationAsync(CancellationToken.None).AsTask();
                var c = await Catch(client.CloseAsync(CancellationToken.None))
                    .ConfigureAwait(false);
                if (c is not null)
                {
                    Fail(i, "close raised " + D(c));
                }

                var e1 = await Catch(first).ConfigureAwait(false);
                var e2 = await Catch(second).ConfigureAwait(false);
                if (e1 is not SessionClosedException)
                {
                    Fail(i, "first ended " + D(e1));
                }

                if (e2 is not SessionClosedException)
                {
                    Fail(i, "second ended " + D(e2));
                }

                var d = await Catch(client.DisposeAsync()).ConfigureAwait(false);
                if (d is not null)
                {
                    Fail(i, "dispose raised " + D(d));
                }
            }
        );

    // auto refresh whose provider throws during dispose: dispose raises the provider's exception
    [Test]
    public Task P4_AutoRefreshProviderThrowsDuringDispose() =>
        Loop(
            nameof(P4_AutoRefreshProviderThrowsDuringDispose),
            async i =>
            {
                var time = Clock();
                var pair = Pair();
                var calls = 0;
                var entered = new TaskCompletionSource(
                    TaskCreationOptions.RunContinuationsAsynchronously
                );
                var release = new TaskCompletionSource(
                    TaskCreationOptions.RunContinuationsAsynchronously
                );
                var client = Client(
                    pair,
                    time,
                    true,
                    async (_, _) =>
                    {
                        if (Interlocked.Increment(ref calls) == 1)
                        {
                            return "m1";
                        }

                        entered.TrySetResult();
                        await release.Task.ConfigureAwait(false);
                        throw new System.Net.Http.HttpRequestException("down");
                    }
                );
                await HandshakeAsync(pair, client, TimeSpan.FromSeconds(300)).ConfigureAwait(false);
                time.Advance(TimeSpan.FromSeconds(150));
                await entered.Task.WaitAsync(ProbeBound).ConfigureAwait(false);
                var disposing = client.DisposeAsync().AsTask();
                if (i % 2 == 0)
                {
                    await Task.Yield();
                }

                release.TrySetResult();
                var d = await Catch(disposing).ConfigureAwait(false);
                if (d is not System.Net.Http.HttpRequestException)
                {
                    Fail(i, "dispose raised " + D(d));
                }

                var again = await Catch(client.DisposeAsync()).ConfigureAwait(false);
                if (again is not null)
                {
                    Fail(i, "second dispose raised " + D(again));
                }
            }
        );

    // DisposeAsync racing a refresh that is completing normally
    [Test]
    public Task P5_DisposeRacesNormalCompletion() =>
        Loop(
            nameof(P5_DisposeRacesNormalCompletion),
            async i =>
            {
                var time = Clock();
                var pair = Pair();
                var client = Client(
                    pair,
                    time,
                    false,
                    (_, _) => new ValueTask<string?>("m" + Guid.NewGuid())
                );
                await HandshakeAsync(pair, client, TimeSpan.FromSeconds(300)).ConfigureAwait(false);
                var refresh = client.RefreshAuthenticationAsync(CancellationToken.None).AsTask();
                _ = await ReadServerControlAsync(pair).ConfigureAwait(false);
                var answer = Task.Run(() =>
                    WriteServerControlAsync(
                        pair,
                        FrameType.Refreshed,
                        (c, o) => ProtocolCodec.WriteRefreshed(c, o, new Refreshed(300_000_000))
                    )
                );
                var dispose = Task.Run(async () =>
                    await client.DisposeAsync().ConfigureAwait(false)
                );
                var d = await Catch(dispose).ConfigureAwait(false);
                if (d is not null)
                {
                    Fail(i, "dispose raised " + D(d));
                }

                _ = await Catch(answer).ConfigureAwait(false);
                var e = await Catch(refresh).ConfigureAwait(false);
                if (e is not null and not SessionClosedException)
                {
                    Fail(i, "refresh ended " + D(e));
                }
            }
        );

    // a refresh faulted by session end exactly as it exits: provider returns at a random moment around dispose;
    // the refresh task itself is observed, the internal wait must not leak
    [Test]
    public Task P6_FaultedAsItExits() =>
        Loop(
            nameof(P6_FaultedAsItExits),
            async i =>
            {
                var time = Clock();
                var pair = Pair();
                var calls = 0;
                var go = new TaskCompletionSource(
                    TaskCreationOptions.RunContinuationsAsynchronously
                );
                var entered = new TaskCompletionSource(
                    TaskCreationOptions.RunContinuationsAsynchronously
                );
                var client = Client(
                    pair,
                    time,
                    false,
                    async (_, _) =>
                    {
                        if (Interlocked.Increment(ref calls) == 1)
                        {
                            return "m1";
                        }

                        entered.TrySetResult();
                        await go.Task.ConfigureAwait(false);
                        Thread.SpinWait(i * 37 % 2000);
                        return "m" + calls;
                    }
                );
                await HandshakeAsync(pair, client, TimeSpan.FromSeconds(300)).ConfigureAwait(false);
                var refresh = client.RefreshAuthenticationAsync(CancellationToken.None).AsTask();
                await entered.Task.WaitAsync(ProbeBound).ConfigureAwait(false);
                var p = Task.Run(() => go.TrySetResult());
                Thread.SpinWait(i * 53 % 2000);
                var d = await Catch(client.DisposeAsync()).ConfigureAwait(false);
                if (d is not null)
                {
                    Fail(i, "dispose raised " + D(d));
                }

                await p.ConfigureAwait(false);
                var e = await Catch(refresh).ConfigureAwait(false);
                if (e is not null and not SessionClosedException)
                {
                    Fail(i, "refresh ended " + D(e));
                }
            }
        );

    // the same with the server close as the ending, no dispose until the end
    [Test]
    public Task P6b_ServerCloseAsRefreshExits() =>
        Loop(
            nameof(P6b_ServerCloseAsRefreshExits),
            async i =>
            {
                var time = Clock();
                var pair = Pair();
                var calls = 0;
                var go = new TaskCompletionSource(
                    TaskCreationOptions.RunContinuationsAsynchronously
                );
                var entered = new TaskCompletionSource(
                    TaskCreationOptions.RunContinuationsAsynchronously
                );
                var client = Client(
                    pair,
                    time,
                    false,
                    async (_, _) =>
                    {
                        if (Interlocked.Increment(ref calls) == 1)
                        {
                            return "m1";
                        }

                        entered.TrySetResult();
                        await go.Task.ConfigureAwait(false);
                        Thread.SpinWait(i * 37 % 2000);
                        return "m" + calls;
                    }
                );
                await HandshakeAsync(pair, client, TimeSpan.FromSeconds(300)).ConfigureAwait(false);
                var refresh = client.RefreshAuthenticationAsync(CancellationToken.None).AsTask();
                await entered.Task.WaitAsync(ProbeBound).ConfigureAwait(false);
                var p = Task.Run(() => go.TrySetResult());
                Thread.SpinWait(i * 53 % 2000);
                await pair
                    .Server.CloseAsync(SessionCloseCode.SubjectChanged, CancellationToken.None)
                    .ConfigureAwait(false);
                await p.ConfigureAwait(false);
                var e = await Catch(refresh).ConfigureAwait(false);
                if (e is not null and not SessionClosedException)
                {
                    Fail(i, "refresh ended " + D(e));
                }

                if (e is null)
                {
                    // the REFRESH went out before the close: no answer will come; dispose ends nothing more
                }

                var d = await Catch(client.DisposeAsync()).ConfigureAwait(false);
                if (d is not null)
                {
                    Fail(i, "dispose raised " + D(d));
                }
            }
        );

    // kept rules: a callback fault is raised once by the next refresh; dispose afterwards raises nothing
    [Test]
    public Task P7_CallbackFaultRaisedOnce() =>
        Loop(
            nameof(P7_CallbackFaultRaisedOnce),
            async i =>
            {
                var time = Clock();
                var pair = Pair();
                var client = Client(
                    pair,
                    time,
                    false,
                    (_, _) => new ValueTask<string?>("m" + Guid.NewGuid())
                );
                client.AuthenticationRefreshed += _ =>
                    throw new ArgumentOutOfRangeException("x", "cb");
                await HandshakeAsync(pair, client, TimeSpan.FromSeconds(300)).ConfigureAwait(false);
                var r = client.RefreshAuthenticationAsync(CancellationToken.None).AsTask();
                _ = await ReadServerControlAsync(pair).ConfigureAwait(false);
                await WriteServerControlAsync(
                        pair,
                        FrameType.Refreshed,
                        (c, o) => ProtocolCodec.WriteRefreshed(c, o, new Refreshed(300_000_000))
                    )
                    .ConfigureAwait(false);
                var e = await Catch(r).ConfigureAwait(false);
                if (e is not null)
                {
                    Fail(i, "refresh ended " + D(e));
                }

                var next = await Catch(
                        client.RefreshAuthenticationAsync(CancellationToken.None).AsTask()
                    )
                    .ConfigureAwait(false);
                if (next is not ArgumentOutOfRangeException)
                {
                    Fail(i, "next refresh " + D(next));
                }

                var d = await Catch(client.DisposeAsync()).ConfigureAwait(false);
                if (d is not null)
                {
                    Fail(i, "dispose raised after taken " + D(d));
                }
            }
        );

    // kept rule: untaken callback fault raised by dispose
    [Test]
    public Task P7b_CallbackFaultRaisedByDispose() =>
        Loop(
            nameof(P7b_CallbackFaultRaisedByDispose),
            async i =>
            {
                var time = Clock();
                var pair = Pair();
                var client = Client(
                    pair,
                    time,
                    false,
                    (_, _) => new ValueTask<string?>("m" + Guid.NewGuid())
                );
                client.AuthenticationRefreshed += _ =>
                    throw new ArgumentOutOfRangeException("x", "cb");
                await HandshakeAsync(pair, client, TimeSpan.FromSeconds(300)).ConfigureAwait(false);
                var r = client.RefreshAuthenticationAsync(CancellationToken.None).AsTask();
                _ = await ReadServerControlAsync(pair).ConfigureAwait(false);
                await WriteServerControlAsync(
                        pair,
                        FrameType.Refreshed,
                        (c, o) => ProtocolCodec.WriteRefreshed(c, o, new Refreshed(300_000_000))
                    )
                    .ConfigureAwait(false);
                _ = await Catch(r).ConfigureAwait(false);
                var d = await Catch(client.DisposeAsync()).ConfigureAwait(false);
                if (d is not ArgumentOutOfRangeException)
                {
                    Fail(i, "dispose raised " + D(d));
                }

                var d2 = await Catch(client.DisposeAsync()).ConfigureAwait(false);
                if (d2 is not null)
                {
                    Fail(i, "second dispose " + D(d2));
                }
            }
        );

    // NEW: an auto refresh waiting for the gate behind a user refresh in its provider, when DisposeAsync runs.
    // The auto refresh's own stop must be dropped: dispose raises nothing.
    [Test]
    public Task P8_AutoRefreshWaitingForGateDuringDispose() =>
        Loop(
            nameof(P8_AutoRefreshWaitingForGateDuringDispose),
            async i =>
            {
                var time = Clock();
                var pair = Pair();
                var calls = 0;
                var entered = new TaskCompletionSource(
                    TaskCreationOptions.RunContinuationsAsynchronously
                );
                var release = new TaskCompletionSource(
                    TaskCreationOptions.RunContinuationsAsynchronously
                );
                var client = Client(
                    pair,
                    time,
                    true,
                    async (_, _) =>
                    {
                        if (Interlocked.Increment(ref calls) == 1)
                        {
                            return "m1";
                        }

                        entered.TrySetResult();
                        await release.Task.ConfigureAwait(false);
                        return "m" + calls;
                    }
                );
                await HandshakeAsync(pair, client, TimeSpan.FromSeconds(300)).ConfigureAwait(false);
                var user = client.RefreshAuthenticationAsync(CancellationToken.None).AsTask();
                await entered.Task.WaitAsync(ProbeBound).ConfigureAwait(false);
                time.Advance(TimeSpan.FromSeconds(150)); // the auto refresh starts and waits for the gate
                // Widens the window in which the automatic refresh waits for the gate; it provokes the race, it
                // does not hide one: the assertions hold whichever side wins.
                await Task.Delay(5).ConfigureAwait(false);
                var d = await Catch(client.DisposeAsync()).ConfigureAwait(false);
                release.TrySetResult();
                var e = await Catch(user).ConfigureAwait(false);
                if (e is not SessionClosedException)
                {
                    Fail(i, "user refresh ended " + D(e));
                }

                if (d is not null)
                {
                    Fail(i, "dispose raised " + D(d));
                }
            }
        );

    // (b) idempotence
    [Test]
    public Task P9_Idempotence() =>
        Loop(
            nameof(P9_Idempotence),
            async i =>
            {
                var time = Clock();
                var pair = Pair();
                var client = Client(
                    pair,
                    time,
                    i % 2 == 0,
                    (_, _) => new ValueTask<string?>("m" + Guid.NewGuid())
                );
                await HandshakeAsync(pair, client, TimeSpan.FromSeconds(300)).ConfigureAwait(false);
                Exception? e;
                switch (i % 4)
                {
                    case 0:
                        e =
                            await Catch(client.DisposeAsync()).ConfigureAwait(false)
                            ?? await Catch(client.DisposeAsync()).ConfigureAwait(false);
                        break;
                    case 1:
                        e =
                            await Catch(client.CloseAsync(CancellationToken.None))
                                .ConfigureAwait(false)
                            ?? await Catch(client.DisposeAsync()).ConfigureAwait(false);
                        break;
                    case 2:
                        e =
                            await Catch(client.DisposeAsync()).ConfigureAwait(false)
                            ?? await Catch(client.CloseAsync(CancellationToken.None))
                                .ConfigureAwait(false);
                        break;
                    default:
                        var c = Task.Run(async () =>
                            await client.CloseAsync(CancellationToken.None).ConfigureAwait(false)
                        );
                        var d = Task.Run(async () =>
                            await client.DisposeAsync().ConfigureAwait(false)
                        );
                        e =
                            await Catch(c).ConfigureAwait(false)
                            ?? await Catch(d).ConfigureAwait(false)
                            ?? await Catch(client.DisposeAsync()).ConfigureAwait(false);
                        break;
                }

                if (e is not null)
                {
                    Fail(i, "raised " + D(e));
                }
            }
        );

    [Test]
    public Task P9b_DisposeCloseConcurrent() =>
        Loop(
            nameof(P9b_DisposeCloseConcurrent),
            async i =>
            {
                var time = Clock();
                var pair = Pair();
                var client = Client(
                    pair,
                    time,
                    false,
                    (_, _) => new ValueTask<string?>("m" + Guid.NewGuid())
                );
                await HandshakeAsync(pair, client, TimeSpan.FromSeconds(300)).ConfigureAwait(false);
                using var start = new Barrier(3);
                var c = Task.Run(async () =>
                {
                    start.SignalAndWait();
                    await client.CloseAsync(CancellationToken.None).ConfigureAwait(false);
                });
                var d = Task.Run(async () =>
                {
                    start.SignalAndWait();
                    await client.DisposeAsync().ConfigureAwait(false);
                });
                var d2 = Task.Run(async () =>
                {
                    start.SignalAndWait();
                    await client.DisposeAsync().ConfigureAwait(false);
                });
                var e = await Catch(Task.WhenAll(c, d, d2)).ConfigureAwait(false);
                if (e is not null)
                {
                    Fail(i, "raised " + D(e));
                }
            }
        );
}
