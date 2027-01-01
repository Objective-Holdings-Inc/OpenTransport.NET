// Copyright (c) 2026 Objective Holdings Inc.
// SPDX-License-Identifier: LicenseRef-Objective-Holdings-SAL-1.0
// Source-available, not open source. Use is subject to LICENSE.md in the repository root.
using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using OpenTransport.Serialization.Tests;
using TUnit.Core;

namespace OpenTransport.ClientGenerator.Tests;

/// <summary>
/// What a caller of a generated hub client sees when the server answers a call with a <c>PROBLEM</c> (OT-SES-400): the
/// session <c>RemoteProblemException</c> carrying the problem, for every call shape. The catalog has every shape (unary,
/// server stream, client stream, duplex, the client channel and a record hub) and the problem statuses 401 and 422; the
/// role gate answers 403 itself. The scenario is typed code compiled next to the generated output and run over the
/// in-memory session transport, with the generated stubs, bindings and clients. A probe decorates the session where a
/// test needs what the real transports do and the in-memory one does not: a write after the peer stopped reading fails
/// with a cancellation, and a server can send a frame the real server never writes.
/// The scenario is compiled with Roslyn while the test runs, so the test finds its <c>RunAsync</c> by reflection, as
/// <see cref="HubRound1Tests"/> does (OpenTransport.NET-archive#131). That is a harness calling code it just built, which has no compile-time
/// reference; it is not the reflection into runtime internals that the repository contract forbids.
/// </summary>
internal sealed class ClientProblemTests
{
    private const string NAMESPACE = "Acme.Problems";

    private static readonly byte[] _catalog = Encoding.UTF8.GetBytes(
        """
        {
          "format": "1.0",
          "info": { "title": "Problems", "version": "1.0" },
          "types": [
            { "name": "Empty", "entry": "object", "members": [] },
            {
              "name": "Note",
              "entry": "object",
              "members": [
                { "name": "id", "type": "uuid", "position": 0 },
                { "name": "text", "type": "string", "position": 1 }
              ]
            },
            {
              "name": "Labelled",
              "entry": "object",
              "members": [{ "name": "labels", "type": "map<int32>", "position": 0 }]
            },
            {
              "name": "NotePatch",
              "entry": "object",
              "members": [{ "name": "text", "type": "string", "position": 0 }]
            }
          ],
          "services": [
            {
              "id": "demo",
              "pattern": "v1",
              "mount": "demo",
              "security": { "roles": ["reader"] },
              "hubs": [
                {
                  "id": "calls",
                  "pattern": "calls",
                  "operations": [
                    {
                      "name": "Get",
                      "pattern": "get/{id}",
                      "shape": "unary",
                      "method": "GET",
                      "transports": ["rest", "websocket", "webtransport"],
                      "parameters": [{ "name": "id", "type": "uuid" }],
                      "response": "Note",
                      "problems": [401, 422]
                    },
                    {
                      "name": "Watch",
                      "pattern": "watch/{id}",
                      "shape": "server-stream",
                      "method": "POST",
                      "transports": ["rest", "websocket", "webtransport"],
                      "parameters": [{ "name": "id", "type": "uuid" }],
                      "request": "Empty",
                      "response": "Note",
                      "problems": [401, 422]
                    },
                    {
                      "name": "Upload",
                      "pattern": "upload",
                      "shape": "client-stream",
                      "method": "POST",
                      "transports": ["rest", "websocket", "webtransport"],
                      "parameters": [],
                      "request": "Note",
                      "response": "Empty",
                      "problems": [401, 422]
                    },
                    {
                      "name": "Update",
                      "pattern": "update",
                      "shape": "unary",
                      "method": "POST",
                      "transports": ["rest", "websocket", "webtransport"],
                      "parameters": [],
                      "request": "Note",
                      "response": "Note",
                      "problems": [401, 422]
                    },
                    {
                      "name": "Label",
                      "pattern": "label",
                      "shape": "client-stream",
                      "method": "POST",
                      "transports": ["rest", "websocket", "webtransport"],
                      "parameters": [],
                      "request": "Labelled",
                      "response": "Empty",
                      "problems": [401, 422]
                    },
                    {
                      "name": "Chat",
                      "pattern": "chat/{id}",
                      "shape": "duplex",
                      "transports": ["websocket", "webtransport"],
                      "parameters": [{ "name": "id", "type": "uuid" }],
                      "request": "Note",
                      "response": "Note",
                      "problems": [401, 422]
                    },
                    {
                      "name": "Notify",
                      "pattern": "notify",
                      "shape": "push",
                      "transports": ["websocket", "webtransport"],
                      "parameters": [],
                      "response": "string",
                      "problems": []
                    }
                  ]
                },
                {
                  "id": "notes",
                  "pattern": "notes",
                  "record": { "type": "Note", "patch": "NotePatch" },
                  "operations": [
                    {
                      "name": "Open",
                      "pattern": "open/{id}",
                      "shape": "duplex",
                      "transports": ["websocket", "webtransport"],
                      "parameters": [{ "name": "id", "type": "uuid" }],
                      "request": "NotePatch",
                      "response": "Note",
                      "problems": [401, 403, 404]
                    }
                  ]
                }
              ],
              "operations": []
            }
          ]
        }
        """
    );

    private const string SCENARIO = """
        using System;
        using System.Buffers;
        using System.Collections.Generic;
        using System.Linq;
        using System.Runtime.CompilerServices;
        using System.Text;
        using System.Threading;
        using System.Threading.Tasks;
        using OpenTransport.Serialization;
        using OpenTransport.Session;

        namespace Acme.Problems
        {
            internal static class ClientProblemScenario
            {
                private static readonly Guid _id = Guid.Parse("5f0c8a1e-2b3d-4c5e-8f9a-0b1c2d3e4f50");

                private static readonly Problem _unauthenticated = ProblemCodes.Unauthenticated;

                // A validation problem with errors, listed by the operations (OT-CAT-063).
                private static readonly Problem _validation = new(
                    "the note is refused",
                    [
                        new ProblemError("must not be empty", "/text"),
                        new ProblemError("must be a uuid", "/id"),
                    ],
                    422,
                    "invalid-note",
                    "https://accounts.example/problems/invalid-note"
                );

                // What another server says: text of its own, which no caller of this server may be shown.
                private static readonly Problem _foreign = new(
                    "the other server's detail",
                    [new ProblemError("the other server's error", "/other")],
                    401,
                    "other-server-title",
                    "https://other.example/problems/other-type"
                );

                // A fault of an open record; the Open operation lists 401, 403 and 404 (OT-CAT-063).
                private static readonly Problem _locked = new(
                    "the note is locked",
                    [],
                    403,
                    "note-locked",
                    "https://accounts.example/problems/note-locked"
                );

                // The walk the generated dispatcher charges a kept message with, for the test that runs the vectors (OT-SES-354).
                internal static long CountOf(SessionCodecKind codec, byte[] payload) => EmittedWalk.CountValues(codec, payload);

                internal static async Task<IReadOnlyList<string>> RunAsync(
                    string name,
                    CancellationToken cancellationToken
                )
                {
                    var failures = new List<string>();
                    foreach (var codec in new[] { SessionCodecKind.MessagePack, SessionCodecKind.Json })
                    {
                        if (cancellationToken.IsCancellationRequested)
                        {
                            failures.Add(codec + " did not run: the run bound was canceled");
                            break;
                        }

                        switch (name)
                        {
                            case "EveryShape":
                                await EveryShapeAsync(codec, failures, cancellationToken).ConfigureAwait(false);
                                break;
                            case "ForwardedProblem":
                                await ForwardedProblemAsync(codec, failures, cancellationToken).ConfigureAwait(false);
                                break;
                            case "ServerEndedTheCall":
                                await ServerEndedTheCallAsync(codec, failures, cancellationToken).ConfigureAwait(false);
                                break;
                            case "UnobservedRecordFault":
                                await UnobservedRecordFaultAsync(codec, failures, cancellationToken).ConfigureAwait(false);
                                break;
                            case "CallerEnumerableFaults":
                                await CallerEnumerableFaultsAsync(codec, failures, cancellationToken)
                                    .ConfigureAwait(false);
                                break;
                            case "RefusedProblems":
                                await RefusedProblemsAsync(codec, failures, cancellationToken).ConfigureAwait(false);
                                break;
                            case "DuplexEarlyEnd":
                                await DuplexEarlyEndAsync(codec, failures, cancellationToken).ConfigureAwait(false);
                                break;
                            case "OversizedMessage":
                                await OversizedMessageAsync(codec, failures, cancellationToken).ConfigureAwait(false);
                                await OversizedOtherFrameAsync(codec, failures, cancellationToken).ConfigureAwait(false);
                                break;
                            case "EncodingFaultIsTheServers":
                                await EncodingFaultIsTheServersAsync(codec, failures, cancellationToken).ConfigureAwait(false);
                                break;
                            case "RefusedPatch":
                                await RefusedPatchAsync(codec, failures, cancellationToken).ConfigureAwait(false);
                                break;
                            case "RequestOverTheBudget":
                                await RequestOverTheBudgetAsync(codec, failures, cancellationToken).ConfigureAwait(false);
                                break;
                            case "RequestWithinTheBudget":
                                await RequestWithinTheBudgetAsync(codec, failures, cancellationToken).ConfigureAwait(false);
                                break;
                            case "IdleDuplexHoldsNothing":
                                await IdleDuplexHoldsNothingAsync(codec, failures, cancellationToken).ConfigureAwait(false);
                                break;
                            case "RequestChargeEndsAtHandOff":
                                await RequestChargeEndsAtHandOffAsync(codec, failures, cancellationToken).ConfigureAwait(false);
                                break;
                            case "RequestsHeldUntilTheEnd":
                                await RequestsHeldUntilTheEndAsync(codec, failures, cancellationToken).ConfigureAwait(false);
                                break;
                            case "RecordStopsListening":
                                await RecordStopsListeningAsync(codec, failures, cancellationToken).ConfigureAwait(false);
                                break;
                            case "EmptyClientStreamMessage":
                                await EmptyClientStreamMessageAsync(codec, failures, cancellationToken).ConfigureAwait(false);
                                break;
                            case "RefusedClientStreamMessages":
                                await RefusedMessagesAsync(codec, failures, cancellationToken).ConfigureAwait(false);
                                break;
                            case "ClientStreamBudget":
                                await ClientStreamBudgetAsync(codec, failures, cancellationToken).ConfigureAwait(false);
                                break;
                            case "RefusedRequest":
                                await RefusedRequestAsync(codec, failures, cancellationToken).ConfigureAwait(false);
                                break;
                            case "RecordReaderEnds":
                                await RecordReaderEndsAsync(codec, failures, cancellationToken).ConfigureAwait(false);
                                break;
                            case "FinishAfterEnd":
                                await FinishAfterEndAsync(codec, failures, cancellationToken).ConfigureAwait(false);
                                break;
                            default:
                                throw new ArgumentException(name, nameof(name));
                        }
                    }

                    return failures;
                }

                private static async Task EveryShapeAsync(
                    SessionCodecKind codec,
                    List<string> failures,
                    CancellationToken cancellationToken
                )
                {
                    await GuestIsForbiddenAsync(codec, failures, cancellationToken).ConfigureAwait(false);
                    await ListedProblemsAsync(codec, failures, cancellationToken).ConfigureAwait(false);
                    await RecordProblemsAsync(codec, failures, cancellationToken).ConfigureAwait(false);
                }

                // The role gate answers 403 forbidden before any stub runs, on every shape.
                private static async Task GuestIsForbiddenAsync(
                    SessionCodecKind codec,
                    List<string> failures,
                    CancellationToken cancellationToken
                )
                {
                    var stub = new Calls();
                    await using var guest = await ConnectAsync(codec, "guest", stub, new Notes(), cancellationToken)
                        .ConfigureAwait(false);
                    var hub = new CallsHubClient(guest.Client);
                    var label = codec + " guest ";
                    var forbidden = ProblemCodes.Forbidden;
                    await Expects(
                            failures,
                            label + "unary",
                            forbidden,
                            () => hub.GetAsync(_id, cancellationToken)
                        )
                        .ConfigureAwait(false);
                    await Expects(
                            failures,
                            label + "server stream",
                            forbidden,
                            () => Drain(hub.WatchAsync(_id, new Empty(), cancellationToken))
                        )
                        .ConfigureAwait(false);
                    await Expects(
                            failures,
                            label + "client stream",
                            forbidden,
                            () => hub.UploadAsync(Notes3(), cancellationToken)
                        )
                        .ConfigureAwait(false);
                    await Expects(
                            failures,
                            label + "duplex",
                            forbidden,
                            () => Drain(hub.ChatAsync(_id, Notes3(), cancellationToken))
                        )
                        .ConfigureAwait(false);
                    await Expects(
                            failures,
                            label + "client channel",
                            forbidden,
                            () => ReadNotify(hub, cancellationToken)
                        )
                        .ConfigureAwait(false);
                    await Expects(
                            failures,
                            label + "record open",
                            forbidden,
                            () => OpenRecord(guest.Client, cancellationToken)
                        )
                        .ConfigureAwait(false);
                    if (stub.Ran != 0)
                    {
                        failures.Add(label + "the stub ran " + stub.Ran + " time(s)");
                    }
                }

                // A listed problem of the stub: 422 with errors, and 401 without; a problem after an item too.
                private static async Task ListedProblemsAsync(
                    SessionCodecKind codec,
                    List<string> failures,
                    CancellationToken cancellationToken
                )
                {
                    var label = codec + " user ";
                    await using (
                        var user = await ConnectAsync(
                                codec,
                                "user",
                                new Calls { Fail = _validation },
                                new Notes(),
                                cancellationToken
                            )
                            .ConfigureAwait(false)
                    )
                    {
                        var hub = new CallsHubClient(user.Client);
                        await Expects(
                                failures,
                                label + "unary 422",
                                _validation,
                                () => hub.GetAsync(_id, cancellationToken)
                            )
                            .ConfigureAwait(false);
                        await Expects(
                                failures,
                                label + "server stream 422 before the first item",
                                _validation,
                                () => Drain(hub.WatchAsync(_id, new Empty(), cancellationToken))
                            )
                            .ConfigureAwait(false);
                        await Expects(
                                failures,
                                label + "client stream 422",
                                _validation,
                                () => hub.UploadAsync(Notes3(), cancellationToken)
                            )
                            .ConfigureAwait(false);
                        await Expects(
                                failures,
                                label + "duplex 422 before the first item",
                                _validation,
                                () => Drain(hub.ChatAsync(_id, Notes3(), cancellationToken))
                            )
                            .ConfigureAwait(false);
                    }

                    await using (
                        var user = await ConnectAsync(
                                codec,
                                "user",
                                new Calls { Fail = _validation, FailAfterItems = 1 },
                                new Notes(),
                                cancellationToken
                            )
                            .ConfigureAwait(false)
                    )
                    {
                        var hub = new CallsHubClient(user.Client);
                        var seen = new List<Note>();
                        await Expects(
                                failures,
                                label + "server stream 422 after an item",
                                _validation,
                                () => Collect(hub.WatchAsync(_id, new Empty(), cancellationToken), seen)
                            )
                            .ConfigureAwait(false);
                        CheckCount(failures, label + "server stream", seen, 1);
                        seen.Clear();
                        await Expects(
                                failures,
                                label + "duplex 422 after an item",
                                _validation,
                                () => Collect(hub.ChatAsync(_id, Notes3(), cancellationToken), seen)
                            )
                            .ConfigureAwait(false);
                        CheckCount(failures, label + "duplex", seen, 1);
                    }

                    await using (
                        var user = await ConnectAsync(
                                codec,
                                "user",
                                new Calls { Fail = _unauthenticated },
                                new Notes(),
                                cancellationToken
                            )
                            .ConfigureAwait(false)
                    )
                    {
                        var hub = new CallsHubClient(user.Client);
                        await Expects(
                                failures,
                                label + "unary 401",
                                _unauthenticated,
                                () => hub.GetAsync(_id, cancellationToken)
                            )
                            .ConfigureAwait(false);
                        await Expects(
                                failures,
                                label + "duplex 401",
                                _unauthenticated,
                                () => Drain(hub.ChatAsync(_id, Notes3(), cancellationToken))
                            )
                            .ConfigureAwait(false);
                    }
                }

                // The record hub: an id that does not exist is 404 record-not-found; a fault after the open ends the stream.
                private static async Task RecordProblemsAsync(
                    SessionCodecKind codec,
                    List<string> failures,
                    CancellationToken cancellationToken
                )
                {
                    var label = codec + " user record ";
                    await using (
                        var user = await ConnectAsync(
                                codec,
                                "user",
                                new Calls(),
                                new Notes { Missing = true },
                                cancellationToken
                            )
                            .ConfigureAwait(false)
                    )
                    {
                        await Expects(
                                failures,
                                label + "open 404",
                                ProblemCodes.Create(404, "record-not-found"),
                                () => OpenRecord(user.Client, cancellationToken)
                            )
                            .ConfigureAwait(false);
                    }

                    await using (
                        var user = await ConnectAsync(
                                codec,
                                "user",
                                new Calls(),
                                new Notes { ApplyFault = _locked },
                                cancellationToken
                            )
                            .ConfigureAwait(false)
                    )
                    {
                        var notes = new NotesHubClient(user.Client);
                        var handle = await notes.OpenAsync(_id, cancellationToken).ConfigureAwait(false);
                        await using (handle.ConfigureAwait(false))
                        {
                            var first = handle.Snapshot;
                            await handle.ApplyAsync(new NotePatch { Text = "x" }, cancellationToken).ConfigureAwait(false);

                            // The bound only ends a wait that a missing fault would leave open for ever.
                            using var bound = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                            bound.CancelAfter(TimeSpan.FromSeconds(30));
                            var wait = () => handle.WaitSnapshotAsync(first, bound.Token);
                            await Expects(
                                    failures,
                                    label + "fault after the open",
                                    _locked,
                                    wait
                                )
                                .ConfigureAwait(false);
                            await Expects(
                                    failures,
                                    label + "fault, a second wait",
                                    _locked,
                                    wait
                                )
                                .ConfigureAwait(false);
                        }
                    }
                }

                // A stub that calls another server through a generated client and lets the problem escape is answered 500.
                private static async Task ForwardedProblemAsync(
                    SessionCodecKind codec,
                    List<string> failures,
                    CancellationToken cancellationToken
                )
                {
                    var upstreams = new[]
                    {
                        (Name: "listed 401", Token: "user", Stub: new Calls { Fail = _foreign }),
                        (Name: "403 forbidden", Token: "guest", Stub: new Calls()),
                    };
                    foreach (var upstream in upstreams)
                    {
                        await using var inner = await ConnectAsync(
                                codec,
                                upstream.Token,
                                upstream.Stub,
                                new Notes(),
                                cancellationToken
                            )
                            .ConfigureAwait(false);
                        var forwarding = new Forwarding(new CallsHubClient(inner.Client));
                        await using var outer = await ConnectAsync(codec, "user", forwarding, new Notes(), cancellationToken)
                            .ConfigureAwait(false);
                        var caught = await Caught(() => new CallsHubClient(outer.Client).GetAsync(_id, cancellationToken))
                            .ConfigureAwait(false);
                        Check(failures, codec + " forwarded " + upstream.Name, ProblemCodes.InternalError, caught);
                    }
                }

                // A write that fails because the server stopped reading is not the answer: the server's PROBLEM is.
                private static async Task ServerEndedTheCallAsync(
                    SessionCodecKind codec,
                    List<string> failures,
                    CancellationToken cancellationToken
                )
                {
                    var label = codec + " ";

                    // The server refuses the OPEN and stops reading before the client writes its request.
                    await using (
                        var guest = await ConnectAsync(
                                codec,
                                "guest",
                                new Calls(),
                                new Notes(),
                                cancellationToken,
                                new Probe { GateAfterWrites = 1 }
                            )
                            .ConfigureAwait(false)
                    )
                    {
                        var hub = new CallsHubClient(guest.Client);
                        await Expects(
                                failures,
                                label + "client stream refused at the open",
                                ProblemCodes.Forbidden,
                                () => hub.UploadAsync(Notes3(), cancellationToken)
                            )
                            .ConfigureAwait(false);
                    }

                    await using (
                        var guest = await ConnectAsync(
                                codec,
                                "guest",
                                new Calls(),
                                new Notes(),
                                cancellationToken,
                                new Probe { GateAfterWrites = 1 }
                            )
                            .ConfigureAwait(false)
                    )
                    {
                        var hub = new CallsHubClient(guest.Client);
                        await Expects(
                                failures,
                                label + "unary refused at the open",
                                ProblemCodes.Forbidden,
                                () => hub.GetAsync(_id, cancellationToken)
                            )
                            .ConfigureAwait(false);
                    }

                    await using (
                        var guest = await ConnectAsync(
                                codec,
                                "guest",
                                new Calls(),
                                new Notes(),
                                cancellationToken,
                                new Probe { GateAfterWrites = 1 }
                            )
                            .ConfigureAwait(false)
                    )
                    {
                        var hub = new CallsHubClient(guest.Client);
                        await Expects(
                                failures,
                                label + "server stream refused at the open",
                                ProblemCodes.Forbidden,
                                () => Drain(hub.WatchAsync(_id, new Empty(), cancellationToken))
                            )
                            .ConfigureAwait(false);
                    }

                    // The client channel: the END after the OPEN fails once the server refused the open (OpenTransport.NET-archive#135).
                    await using (
                        var guest = await ConnectAsync(
                                codec,
                                "guest",
                                new Calls(),
                                new Notes(),
                                cancellationToken,
                                new Probe { GateAfterWrites = 1 }
                            )
                            .ConfigureAwait(false)
                    )
                    {
                        var hub = new CallsHubClient(guest.Client);
                        await Expects(
                                failures,
                                label + "client channel refused at the open",
                                ProblemCodes.Forbidden,
                                () => hub.OpenClientChannelAsync(cancellationToken).AsTask()
                            )
                            .ConfigureAwait(false);
                    }

                    // A long upload: the first item is written before the call is found over, the second is not.
                    await using (
                        var guest = await ConnectAsync(
                                codec,
                                "guest",
                                new Calls(),
                                new Notes(),
                                cancellationToken,
                                new Probe { GateAfterWrites = 2 }
                            )
                            .ConfigureAwait(false)
                    )
                    {
                        var hub = new CallsHubClient(guest.Client);
                        await Expects(
                                failures,
                                label + "client stream refused during the upload",
                                ProblemCodes.Forbidden,
                                () => hub.UploadAsync(Notes3(), cancellationToken)
                            )
                            .ConfigureAwait(false);
                    }

                    // A cancellation the caller asked for stays a cancellation.
                    var probe = new Probe { GateAfterWrites = 1 };
                    await using (
                        var user = await ConnectAsync(
                                codec,
                                "user",
                                new Calls(),
                                new Notes(),
                                cancellationToken,
                                probe
                            )
                            .ConfigureAwait(false)
                    )
                    {
                        using var cancel = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                        var hub = new CallsHubClient(user.Client);
                        var upload = Caught(() => hub.UploadAsync(Notes3(), cancel.Token));
                        await probe.GateReached.Task.WaitAsync(cancellationToken).ConfigureAwait(false);
                        await cancel.CancelAsync().ConfigureAwait(false);
                        var caught = await upload.ConfigureAwait(false);
                        if (caught is not OperationCanceledException)
                        {
                            failures.Add(label + "caller cancel: " + (caught?.GetType().Name ?? "no exception"));
                        }
                    }
                }

                // OpenTransport.NET-archive#158: leaving the duplex enumeration early (a break, or the caller's cancel) stops the send and
                // disposes the caller's request sequence before the enumeration returns.
                private static async Task DuplexEarlyEndAsync(
                    SessionCodecKind codec,
                    List<string> failures,
                    CancellationToken cancellationToken
                )
                {
                    await using (
                        var user = await ConnectAsync(codec, "user", new Calls(), new Notes(), cancellationToken)
                            .ConfigureAwait(false)
                    )
                    {
                        var hub = new CallsHubClient(user.Client);
                        var request = new EndlessNotes();
                        await foreach (var _ in hub.ChatAsync(_id, request.Run(), cancellationToken).ConfigureAwait(false))
                        {
                            break;
                        }

                        if (!request.Disposed)
                        {
                            failures.Add(codec + " break: the request sequence was not disposed when the loop returned");
                        }
                    }

                    await using (
                        var user = await ConnectAsync(codec, "user", new Calls(), new Notes(), cancellationToken)
                            .ConfigureAwait(false)
                    )
                    {
                        var hub = new CallsHubClient(user.Client);
                        var request = new EndlessNotes();
                        using var cancel = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                        var caught = await Caught(async () =>
                            {
                                await foreach (var _ in hub.ChatAsync(_id, request.Run(), cancel.Token).ConfigureAwait(false))
                                {
                                    await cancel.CancelAsync().ConfigureAwait(false);
                                }
                            })
                            .ConfigureAwait(false);
                        if (caught is not OperationCanceledException)
                        {
                            failures.Add(codec + " cancel: " + (caught?.GetType().Name ?? "no exception"));
                        }

                        if (!request.Disposed)
                        {
                            failures.Add(codec + " cancel: the request sequence was not disposed when the call returned");
                        }
                    }
                }

                /// <summary>A request sequence that yields notes until its token is cancelled, and notes its disposal.</summary>
                private sealed class EndlessNotes
                {
                    private int _disposed;

                    internal bool Disposed => Volatile.Read(ref _disposed) == 1;

                    internal async IAsyncEnumerable<Note> Run([EnumeratorCancellation] CancellationToken cancellationToken = default)
                    {
                        try
                        {
                            while (true)
                            {
                                cancellationToken.ThrowIfCancellationRequested();
                                yield return new Note { Id = _id, Text = "again" };
                                await Task.Yield();
                            }
                        }
                        finally
                        {
                            Volatile.Write(ref _disposed, 1);
                        }
                    }
                }

                // OT-SES-330: the client ends its direction with END and finishes it right after, on every shape that
                // sends END. The probe records what the client does on each call stream.
                private static async Task FinishAfterEndAsync(
                    SessionCodecKind codec,
                    List<string> failures,
                    CancellationToken cancellationToken
                )
                {
                    var probe = new Probe();
                    await using (
                        var user = await ConnectAsync(codec, "user", new Calls(), new Notes(), cancellationToken, probe)
                            .ConfigureAwait(false)
                    )
                    {
                        var hub = new CallsHubClient(user.Client);
                        _ = await hub.GetAsync(_id, cancellationToken).ConfigureAwait(false);
                        await Drain(hub.WatchAsync(_id, new Empty(), cancellationToken)).ConfigureAwait(false);
                        _ = await hub.UploadAsync(Notes3(), cancellationToken).ConfigureAwait(false);
                        await Drain(hub.ChatAsync(_id, Notes3(), cancellationToken)).ConfigureAwait(false);
                        _ = await hub.OpenClientChannelAsync(cancellationToken).ConfigureAwait(false);
                    }

                    string[] shapes = ["unary", "server stream", "client stream", "duplex", "client channel"];
                    var logs = probe.ClientLogs();
                    if (logs.Count != shapes.Length)
                    {
                        failures.Add(codec + ": " + logs.Count + " client streams, expected " + shapes.Length);
                        return;
                    }

                    for (var i = 0; i < shapes.Length; i++)
                    {
                        var log = string.Join(" ", logs[i]);
                        if (!log.EndsWith("End Finish", StringComparison.Ordinal) || log.IndexOf("Finish", StringComparison.Ordinal) != log.Length - "Finish".Length)
                        {
                            failures.Add(codec + " " + shapes[i] + ": the client did " + log);
                        }
                    }
                }

                // A record that faults while nobody waits leaves no task exception for the finalizer to report.
                private static async Task UnobservedRecordFaultAsync(
                    SessionCodecKind codec,
                    List<string> failures,
                    CancellationToken cancellationToken
                )
                {
                    var unobserved = new List<string>();
                    void OnUnobserved(object? sender, UnobservedTaskExceptionEventArgs e)
                    {
                        foreach (var inner in e.Exception.InnerExceptions)
                        {
                            if (inner is RemoteProblemException or ProblemException)
                            {
                                lock (unobserved)
                                {
                                    unobserved.Add(inner.GetType().Name);
                                }
                            }
                        }
                    }

                    TaskScheduler.UnobservedTaskException += OnUnobserved;
                    try
                    {
                        await FaultARecordNobodyWaitsForAsync(codec, cancellationToken).ConfigureAwait(false);
                        GC.Collect();
                        GC.WaitForPendingFinalizers();
                        GC.Collect();
                        GC.WaitForPendingFinalizers();
                    }
                    finally
                    {
                        TaskScheduler.UnobservedTaskException -= OnUnobserved;
                    }

                    lock (unobserved)
                    {
                        if (unobserved.Count != 0)
                        {
                            failures.Add(codec + " record fault: unobserved " + string.Join(", ", unobserved));
                        }
                    }
                }

                [MethodImpl(MethodImplOptions.NoInlining)]
                private static async Task FaultARecordNobodyWaitsForAsync(
                    SessionCodecKind codec,
                    CancellationToken cancellationToken
                )
                {
                    var probe = new Probe();
                    var notes = new Notes { ApplyFault = _locked };
                    await using var user = await ConnectAsync(codec, "user", new Calls(), notes, cancellationToken, probe)
                        .ConfigureAwait(false);
                    var client = new NotesHubClient(user.Client);
                    var handle = await client.OpenAsync(_id, cancellationToken).ConfigureAwait(false);
                    await handle.ApplyAsync(new NotePatch { Text = "x" }, cancellationToken).ConfigureAwait(false);

                    // The loop processes a frame it has read to the end, so the dispose finds the fault stored.
                    await probe.ProblemDelivered.Task.WaitAsync(cancellationToken).ConfigureAwait(false);
                    await handle.DisposeAsync().ConfigureAwait(false);
                }

                // An exception of the caller's own request enumerable is not the server ending the call: it surfaces
                // unchanged and at once. The call token stays uncancelled; the wait only bounds a failure.
                private static async Task CallerEnumerableFaultsAsync(
                    SessionCodecKind codec,
                    List<string> failures,
                    CancellationToken cancellationToken
                )
                {
                    var label = codec + " client stream, ";
                    await using var user = await ConnectAsync(codec, "user", new Calls(), new Notes(), cancellationToken)
                        .ConfigureAwait(false);
                    var hub = new CallsHubClient(user.Client);

                    var cancelled = await CaughtWithin(
                            () => hub.UploadAsync(OwnCancellation(), CancellationToken.None),
                            failures,
                            label + "own cancellation"
                        )
                        .ConfigureAwait(false);
                    if (cancelled is not null && cancelled is not OperationCanceledException)
                    {
                        failures.Add(label + "own cancellation: " + cancelled.GetType().Name + " " + cancelled.Message);
                    }

                    var broken = await CaughtWithin(
                            () => hub.UploadAsync(Broken(), CancellationToken.None),
                            failures,
                            label + "own exception"
                        )
                        .ConfigureAwait(false);
                    if (broken is not null && broken is not InvalidOperationException { Message: "the producer failed" })
                    {
                        failures.Add(label + "own exception: " + broken.GetType().Name + " " + broken.Message);
                    }
                }

                private static async Task<Exception?> CaughtWithin(Func<Task> call, List<string> failures, string name)
                {
                    var caught = Caught(call);
                    try
                    {
                        var seen = await caught.WaitAsync(TimeSpan.FromSeconds(10)).ConfigureAwait(false);
                        if (seen is null)
                        {
                            failures.Add(name + ": no exception");
                        }

                        return seen;
                    }
                    catch (TimeoutException)
                    {
                        failures.Add(name + ": the call did not end");
                        return null;
                    }
                }

                // The producer is cancelled by a token of its own, not by the call's.
                private static async IAsyncEnumerable<Note> OwnCancellation()
                {
                    await Task.CompletedTask.ConfigureAwait(false);
                    yield return new Note { Id = _id, Text = "one" };
                    using var own = new CancellationTokenSource();
                    await own.CancelAsync().ConfigureAwait(false);
                    own.Token.ThrowIfCancellationRequested();
                }

                private static async IAsyncEnumerable<Note> Broken()
                {
                    await Task.CompletedTask.ConfigureAwait(false);
                    yield return new Note { Id = _id, Text = "one" };
                    throw new InvalidOperationException("the producer failed");
                }

                // A PROBLEM the client refuses (OT-SES-401) is a failed call with the wire reason, not a problem.
                private static async Task RefusedProblemsAsync(
                    SessionCodecKind codec,
                    List<string> failures,
                    CancellationToken cancellationToken
                )
                {
                    var teapot = Encode(codec, new Problem(null, [], 418, "teapot", "https://example.org/problems/teapot"));
                    var garbage = codec == SessionCodecKind.Json ? new byte[] { (byte)'{' } : new byte[] { 0xC1 };
                    var reserved = Encode(codec, new Problem(null, [], 503, "token-provider-failed", "https://opentransport.dev/problems/token-provider-failed"));
                    var refused = new[]
                    {
                        (Name: "status 418", Payload: teapot, Reason: WireReason.Range),
                        (Name: "reserved type (OT-SES-412)", Payload: reserved, Reason: WireReason.Range),
                        (Name: "unreadable", Payload: garbage, Reason: Reason(codec, garbage)),
                    };
                    foreach (var transport in new[] { SessionTransportKind.WebSocket, SessionTransportKind.WebTransport })
                    {
                        foreach (var refusal in refused)
                        {
                            var probe = new Probe
                            {
                                ReplaceProblem = refusal.Payload,
                                WaitServerFinishOnProblem = transport == SessionTransportKind.WebTransport,
                            };
                            await using var guest = await ConnectAsync(
                                    codec,
                                    "guest",
                                    new Calls(),
                                    new Notes(),
                                    cancellationToken,
                                    probe,
                                    transport: transport
                                )
                                .ConfigureAwait(false);
                            var hub = new CallsHubClient(guest.Client);
                            var label = transport + " " + codec + " refused " + refusal.Name;
                            var caught = await Caught(() => hub.GetAsync(_id, cancellationToken)).ConfigureAwait(false);
                            if (caught is null || caught.GetType() != typeof(InvalidOperationException))
                            {
                                failures.Add(label + ": " + (caught?.GetType().Name ?? "no exception"));
                            }
                            else if (caught.Message != refusal.Reason.ToString())
                            {
                                failures.Add(label + ": the reason is " + caught.Message + ", not " + refusal.Reason);
                            }

                            if (refusal.Reason == WireReason.None)
                            {
                                failures.Add(label + ": the payload reads");
                            }

                            // OT-SES-342: client already sent END (+ FIN on WT) and server ended with terminal + FIN -> no reset.
                            ExpectNoReset(failures, label, probe, transport == SessionTransportKind.WebSocket);

                            // The same payload as the PROBLEM that answers the open of the client channel: the client already
                            // wrote END (+ FIN), so the stream is over and no reset is sent.
                            var pushProbe = new Probe
                            {
                                ReplaceProblem = refusal.Payload,
                                WaitServerFinishOnProblem = transport == SessionTransportKind.WebTransport,
                            };
                            await using var pushGuest = await ConnectAsync(
                                    codec,
                                    "guest",
                                    new Calls(),
                                    new Notes(),
                                    cancellationToken,
                                    pushProbe,
                                    transport: transport
                                )
                                .ConfigureAwait(false);
                            var pushLabel = label + " (push read)";
                            var pushCaught = await Caught(() => ReadNotify(new CallsHubClient(pushGuest.Client), cancellationToken))
                                .ConfigureAwait(false);
                            if (pushCaught is null || pushCaught.GetType() != typeof(InvalidOperationException))
                            {
                                failures.Add(pushLabel + ": " + (pushCaught?.GetType().Name ?? "no exception"));
                            }
                            else if (pushCaught.Message != refusal.Reason.ToString())
                            {
                                failures.Add(pushLabel + ": the reason is " + pushCaught.Message + ", not " + refusal.Reason);
                            }

                            ExpectNoReset(failures, pushLabel, pushProbe, transport == SessionTransportKind.WebSocket);
                        }

                        // Half-open record open (client direction has not sent END): PROBLEM 418 resets frame-error (OT-SES-342).
                        var openProbe = new Probe
                        {
                            ReplaceProblem = teapot,
                            WaitServerFinishOnProblem = transport == SessionTransportKind.WebTransport,
                        };
                        await using var openGuest = await ConnectAsync(
                                codec,
                                "guest",
                                new Calls(),
                                new Notes(),
                                cancellationToken,
                                openProbe,
                                transport: transport
                            )
                            .ConfigureAwait(false);
                        var openLabel = transport + " " + codec + " refused record open";
                        var openCaught = await Caught(() => new NotesHubClient(openGuest.Client).OpenAsync(_id, cancellationToken))
                            .ConfigureAwait(false);
                        if (openCaught is not InvalidOperationException { Message: "Range" })
                        {
                            failures.Add(openLabel + ": " + (openCaught?.GetType().Name + " " + openCaught?.Message));
                        }

                        ExpectFrameErrorReset(failures, openLabel, openProbe);
                    }

                    // OT-SES-342: a MESSAGE whose value does not read is refused: after END on unary it calls StopSending
                    // (never RESET_STREAM); on an open record (client direction still open) it calls Reset.
                    var unreadable = codec == SessionCodecKind.Json ? new byte[] { (byte)'{' } : new byte[] { 0xC1 };
                    var callProbe = new Probe { ReplaceMessage = unreadable };
                    await using (
                        var user = await ConnectAsync(codec, "user", new Calls(), new Notes(), cancellationToken, callProbe)
                            .ConfigureAwait(false)
                    )
                    {
                        var label = codec + " refused message";
                        var caught = await Caught(() => new CallsHubClient(user.Client).GetAsync(_id, cancellationToken))
                            .ConfigureAwait(false);
                        if (caught is not InvalidOperationException { Message: "invalid-data" })
                        {
                            failures.Add(label + ": " + (caught?.GetType().Name + " " + caught?.Message));
                        }

                        ExpectFrameErrorStopSending(failures, label, callProbe);
                    }

                    var recordProbe = new Probe { ReplaceMessage = unreadable, ReplaceMessagesFrom = 2 };
                    await using (
                        var user = await ConnectAsync(codec, "user", new Calls(), new Notes(), cancellationToken, recordProbe)
                            .ConfigureAwait(false)
                    )
                    {
                        var label = codec + " refused record snapshot";
                        await using var handle = await new NotesHubClient(user.Client)
                            .OpenAsync(_id, cancellationToken)
                            .ConfigureAwait(false);
                        var first = handle.Snapshot;
                        await handle.ApplyAsync(new NotePatch { Text = "next" }, cancellationToken).ConfigureAwait(false);
                        // A reader that ends in silence leaves this wait open; the bound turns that into a failure.
                        using var bound = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                        bound.CancelAfter(TimeSpan.FromSeconds(10));
                        var caught = await Caught(() => handle.WaitSnapshotAsync(first, bound.Token))
                            .ConfigureAwait(false);
                        if (caught is not InvalidOperationException { Message: "invalid-data" })
                        {
                            failures.Add(label + ": " + (caught?.GetType().Name + " " + caught?.Message));
                        }

                        ExpectFrameErrorReset(failures, label, recordProbe);
                    }
                }

                private static void ExpectNoReset(List<string> failures, string label, Probe probe, bool checkClientLog)
                {
                    var resets = probe.ServerPeerResets();
                    if (resets.Any(r => r is not null))
                    {
                        failures.Add(label + ": server observed unexpected reset: " + string.Join(", ", resets));
                    }

                    if (checkClientLog)
                    {
                        var logs = probe.ClientLogs();
                        if (logs.Count != 1 || logs[0].Any(s => s.StartsWith("Reset:", StringComparison.Ordinal) || s.StartsWith("StopSending:", StringComparison.Ordinal)))
                        {
                            failures.Add(
                                label + ": the client called reset/stop-sending on an over stream: "
                                    + string.Join(" | ", logs.Select(log => string.Join(" ", log)))
                            );
                        }
                    }
                }

                private static void ExpectFrameErrorStopSending(List<string> failures, string label, Probe probe)
                {
                    var logs = probe.ClientLogs();
                    if (logs.Count != 1 || !logs[0].Contains("StopSending:FrameError") || logs[0].Contains("Reset:FrameError"))
                    {
                        failures.Add(
                            label + ": expected StopSending:FrameError without Reset: "
                                + string.Join(" | ", logs.Select(log => string.Join(" ", log)))
                        );
                    }
                }

                private static void ExpectFrameErrorReset(List<string> failures, string label, Probe probe)
                {
                    var logs = probe.ClientLogs();
                    if (logs.Count != 1 || !logs[0].Contains("Reset:FrameError"))
                    {
                        failures.Add(
                            label + ": the client did not reset frame-error: "
                                + string.Join(" | ", logs.Select(log => string.Join(" ", log)))
                        );
                    }
                }

                private static byte[] Encode(SessionCodecKind codec, Problem problem)
                {
                    var writer = new ArrayBufferWriter<byte>();
                    if (ProtocolCodec.WriteProblem(codec, writer, problem) != WireReason.None)
                    {
                        throw new InvalidOperationException("the problem does not write");
                    }

                    return writer.WrittenMemory.ToArray();
                }

                private static WireReason Reason(SessionCodecKind codec, byte[] payload) =>
                    ProtocolCodec.ReadProblem(codec, payload, out _);

                private static async IAsyncEnumerable<Note> Notes3()
                {
                    await Task.CompletedTask.ConfigureAwait(false);
                    yield return new Note { Id = _id, Text = "one" };
                    yield return new Note { Id = _id, Text = "two" };
                    yield return new Note { Id = _id, Text = "three" };
                }

                private static async Task Drain(IAsyncEnumerable<Note> items)
                {
                    await foreach (var _ in items.ConfigureAwait(false))
                    {
                    }
                }

                private static async Task Collect(IAsyncEnumerable<Note> items, List<Note> into)
                {
                    await foreach (var note in items.ConfigureAwait(false))
                    {
                        into.Add(note);
                    }
                }

                private static async Task ReadNotify(CallsHubClient hub, CancellationToken cancellationToken)
                {
                    var channel = await hub.OpenClientChannelAsync(cancellationToken).ConfigureAwait(false);
                    _ = await hub.ReadNotifyAsync(channel, cancellationToken).ConfigureAwait(false);
                }

                private static async Task OpenRecord(SessionClient client, CancellationToken cancellationToken)
                {
                    await using var handle = await new NotesHubClient(client).OpenAsync(_id, cancellationToken)
                        .ConfigureAwait(false);
                }

                private static async Task Expects(
                    List<string> failures,
                    string name,
                    Problem expected,
                    Func<Task> call
                )
                {
                    Check(failures, name, expected, await Caught(call).ConfigureAwait(false));
                }

                private static async Task<Exception?> Caught(Func<Task> call)
                {
                    try
                    {
                        await call().ConfigureAwait(false);
                        return null;
                    }
                    catch (Exception ex)
                    {
                        return ex;
                    }
                }

                private static void CheckCount(List<string> failures, string name, List<Note> seen, int expected)
                {
                    if (seen.Count != expected)
                    {
                        failures.Add(name + ": " + seen.Count + " item(s) before the problem, not " + expected);
                    }
                }

                // The exception is a RemoteProblemException with the problem the server wrote, member by member, and a
                // message that holds no text of the server.
                private static void Check(List<string> failures, string name, Problem expected, Exception? caught)
                {
                    if (caught is not RemoteProblemException { Problem: { } actual })
                    {
                        var seen = caught is null ? "no exception" : caught.GetType().Name + " " + caught.Message;
                        failures.Add(name + ": " + seen);
                        return;
                    }

                    if (actual.Status != expected.Status
                        || actual.Type != expected.Type
                        || actual.Title != expected.Title
                        || actual.Detail != expected.Detail)
                    {
                        failures.Add(
                            name + ": problem " + actual.Status + " " + actual.Type + " " + actual.Title + " " + actual.Detail
                        );
                    }

                    if (actual.Errors.Count != expected.Errors.Count)
                    {
                        failures.Add(name + ": " + actual.Errors.Count + " error(s), not " + expected.Errors.Count);
                        return;
                    }

                    for (var i = 0; i < expected.Errors.Count; i++)
                    {
                        if (actual.Errors[i].Message != expected.Errors[i].Message
                            || actual.Errors[i].Path != expected.Errors[i].Path)
                        {
                            failures.Add(
                                name + ": error " + i + " is " + actual.Errors[i].Path + " " + actual.Errors[i].Message
                            );
                        }
                    }

                    // OT-SES-404: the status and, for a protocol type, its table code; nothing else of the problem. The one
                    // protocol problem these scenarios send is 401 unauthenticated.
                    var named = expected.Type switch
                    {
                        ProblemCodes.TypePrefix + "unauthenticated" => " unauthenticated",
                        ProblemCodes.TypePrefix + "forbidden" => " forbidden",
                        ProblemCodes.TypePrefix + "internal-error" => " internal-error",
                        ProblemCodes.TypePrefix + "record-not-found" => " record-not-found",
                        _ => "",
                    };
                    if (caught.Message != "The server answered the call with the problem " + expected.Status + named + ".")
                    {
                        failures.Add(name + ": the exception message is " + caught.Message);
                    }
                }

                // OT-WIRE-602, OT-SES-101: a MESSAGE whose length header is over the operation's limit is refused from the
                // header, before its payload is read: PROBLEM 413 payload-too-large, then STOP_SENDING too-large.
                private static async Task OversizedMessageAsync(
                    SessionCodecKind codec,
                    List<string> failures,
                    CancellationToken cancellationToken
                )
                {
                    var id = new OpenParameter("id", new SlotValue.UuidValue(_id));
                    var calls = new (string Shape, string Key, OpenParameter[] Parameters)[]
                    {
                        ("client stream", "v1/calls/upload", []),
                        ("duplex", "v1/calls/chat/{id}", [id]),
                        ("server stream", "v1/calls/watch/{id}", [id]),
                    };
                    foreach (var (shape, key, parameters) in calls)
                    {
                        var label = codec + " " + shape + " ";
                        var probe = new Probe();
                        await using var user = await ConnectAsync(
                                codec,
                                "user",
                                new Calls(),
                                new Notes(),
                                cancellationToken,
                                probe
                            )
                            .ConfigureAwait(false);
                        var stream = await user.Client.OpenCallAsync(new Open(key, parameters), cancellationToken)
                            .ConfigureAwait(false);
                        // The header alone: type MESSAGE, length 4 MiB + 1.
                        await stream.WriteAsync(new byte[] { 0x11, 0x80, 0x40, 0x00, 0x01 }, cancellationToken)
                            .ConfigureAwait(false);
                        var raw = await stream.ReadAsync(cancellationToken).ConfigureAwait(false);
                        var reason = FrameCodec.TryRead(
                            raw.Span,
                            SessionTransportKind.WebTransport,
                            SessionLimits.MessagePayload,
                            out var frame,
                            out _
                        );
                        if (reason != FrameReason.None || frame is not { Type: FrameType.Problem })
                        {
                            failures.Add(label + "the first frame was " + (frame?.Type.ToString() ?? reason.ToString()));
                            continue;
                        }

                        var read = ProtocolCodec.ReadProblem(codec, frame.Payload.Span, out var problem);
                        if (read != WireReason.None || problem is not { Status: 413, Title: "payload-too-large" })
                        {
                            failures.Add(label + "the problem was " + (problem?.Status.ToString() ?? read.ToString()));
                        }

                        var end = await stream.ReadAsync(cancellationToken).ConfigureAwait(false);
                        if (end.Length != 0)
                        {
                            failures.Add(label + "a frame followed the PROBLEM");
                        }

                        // The server's STOP_SENDING has gone out once the probe saw it; the client's stream carries its code
                        // at that moment on the in-memory transport (a real one delivers it later).
                        var stopped = await probe
                            .StopSent.Task.WaitAsync(TimeSpan.FromSeconds(5), cancellationToken)
                            .ConfigureAwait(false);
                        if (stopped != StreamResetCode.TooLarge || stream.PeerReset != StreamResetCode.TooLarge)
                        {
                            failures.Add(label + "STOP_SENDING was " + stopped + ", the client saw " + (stream.PeerReset?.ToString() ?? "none"));
                        }
                    }
                }

                // Scenario client-stream-empty-message-refused-at-once (OT-SES-341, OT-WIRE-003): a MESSAGE with an empty
                // payload is a well-formed frame whose value is refused when the frame is read, before the client's END:
                // PROBLEM 400 invalid-data with detail under-read, then STOP_SENDING cancel (OT-SES-332).
                private static async Task EmptyClientStreamMessageAsync(
                    SessionCodecKind codec,
                    List<string> failures,
                    CancellationToken cancellationToken
                )
                {
                    var label = codec + " ";
                    var probe = new Probe();
                    await using var user = await ConnectAsync(codec, "user", new Calls(), new Notes(), cancellationToken, probe)
                        .ConfigureAwait(false);
                    var stream = await user.Client.OpenCallAsync(new Open("v1/calls/upload", []), cancellationToken)
                        .ConfigureAwait(false);
                    await stream.WriteAsync(new byte[] { 0x11, 0x00 }, cancellationToken).ConfigureAwait(false);
                    var raw = await stream.ReadAsync(cancellationToken)
                        .AsTask()
                        .WaitAsync(TimeSpan.FromSeconds(5), cancellationToken)
                        .ConfigureAwait(false);
                    var reason = FrameCodec.TryRead(
                        raw.Span,
                        SessionTransportKind.WebTransport,
                        SessionLimits.MessagePayload,
                        out var frame,
                        out _
                    );
                    if (reason != FrameReason.None || frame is not { Type: FrameType.Problem })
                    {
                        failures.Add(label + "the first frame was " + (frame?.Type.ToString() ?? reason.ToString()));
                        return;
                    }

                    var read = ProtocolCodec.ReadProblem(codec, frame.Payload.Span, out var problem);
                    if (read != WireReason.None || problem is not { Status: 400, Title: "invalid-data", Detail: "under-read" })
                    {
                        failures.Add(label + "the problem was " + (problem is null ? read.ToString() : problem.Status + " " + problem.Title + " " + problem.Detail));
                    }

                    var stopped = await probe
                        .StopSent.Task.WaitAsync(TimeSpan.FromSeconds(5), cancellationToken)
                        .ConfigureAwait(false);
                    if (stopped != StreamResetCode.Cancel)
                    {
                        failures.Add(label + "STOP_SENDING was " + stopped);
                    }
                }

                // Scenario client-stream-collected-messages-are-charged-to-the-budget (OT-SES-353): the dispatcher keeps the
                // messages of a client stream until the handler runs and charges each its payload plus 64 bytes for each value
                // in it, counted by the walk of OT-SES-354. A note holds three on MessagePack (the record and its two members) and
                // five on JSON (its two member names count too); {"labels": {"a": 1, "b": 2}} holds six and seven (a map entry
                // counts two). A budget that holds as many as fit lets the call complete; one more closes the session
                // overloaded before the client's END.
                private static async Task ClientStreamBudgetAsync(
                    SessionCodecKind codec,
                    List<string> failures,
                    CancellationToken cancellationToken
                )
                {
                    // The budget holds <fit> kept messages and the 64 bytes of the END that follows them: the scenario's 4,096
                    // bytes hold 31 messages of 130 bytes with 66 over, here the budget is built the same way for a note.
                    var note = Encoded(codec, new Note { Id = _id, Text = "x" });
                    await BudgetOfAsync(codec, "v1/calls/upload", note, codec == SessionCodecKind.MessagePack ? 3 : 5, 30, failures, cancellationToken)
                        .ConfigureAwait(false);
                    var labelled = Encoded(
                        codec,
                        new Labelled { Labels = new Dictionary<string, int> { ["a"] = 1, ["b"] = 2 } }
                    );
                    await BudgetOfAsync(codec, "v1/calls/label", labelled, codec == SessionCodecKind.MessagePack ? 6 : 7, 3, failures, cancellationToken)
                        .ConfigureAwait(false);
                }

                private static byte[] Encoded(SessionCodecKind codec, Note note)
                {
                    var bytes = new ArrayBufferWriter<byte>();
                    _ = codec == SessionCodecKind.MessagePack
                        ? OpenTransport.Serialization.Generated.NoteCodec.MessagePack.Write(note, bytes)
                        : OpenTransport.Serialization.Generated.NoteCodec.Json.Write(note, bytes);
                    return bytes.WrittenMemory.ToArray();
                }

                private static byte[] Encoded(SessionCodecKind codec, Empty empty)
                {
                    var bytes = new ArrayBufferWriter<byte>();
                    _ = codec == SessionCodecKind.MessagePack
                        ? OpenTransport.Serialization.Generated.EmptyCodec.MessagePack.Write(empty, bytes)
                        : OpenTransport.Serialization.Generated.EmptyCodec.Json.Write(empty, bytes);
                    return bytes.WrittenMemory.ToArray();
                }

                private static byte[] Encoded(SessionCodecKind codec, Labelled labelled)
                {
                    var bytes = new ArrayBufferWriter<byte>();
                    _ = codec == SessionCodecKind.MessagePack
                        ? OpenTransport.Serialization.Generated.LabelledCodec.MessagePack.Write(labelled, bytes)
                        : OpenTransport.Serialization.Generated.LabelledCodec.Json.Write(labelled, bytes);
                    return bytes.WrittenMemory.ToArray();
                }

                // The budget holds exactly <fit> kept messages and the END that follows them (a frame is charged its
                // payload plus 64 bytes while it is queued): <fit> messages complete the call, one more closes the
                // session overloaded with no END sent.
                private static async Task BudgetOfAsync(
                    SessionCodecKind codec,
                    string key,
                    byte[] payload,
                    int values,
                    int fit,
                    List<string> failures,
                    CancellationToken cancellationToken
                )
                {
                    var label = codec + " " + key + " ";
                    var message = new ArrayBufferWriter<byte>();
                    FrameCodec.Write(message, new SessionFrame(FrameType.Message, payload));
                    var end = new ArrayBufferWriter<byte>();
                    FrameCodec.Write(end, new SessionFrame(FrameType.End, ReadOnlyMemory<byte>.Empty));
                    var charge = payload.Length + (values * 64);
                    var options = new SessionOptions { SessionBufferBytes = (fit * charge) + 64 };

                    await using (
                        var kept = await ConnectAsync(codec, "user", new Calls(), new Notes(), cancellationToken, null, options)
                            .ConfigureAwait(false)
                    )
                    {
                        var stream = await kept.Client.OpenCallAsync(new Open(key, []), cancellationToken)
                            .ConfigureAwait(false);
                        for (var i = 0; i < fit; i++)
                        {
                            await stream.WriteAsync(message.WrittenMemory, cancellationToken).ConfigureAwait(false);
                        }

                        await stream.WriteAsync(end.WrittenMemory, cancellationToken).ConfigureAwait(false);
                        try
                        {
                            var raw = await stream.ReadAsync(cancellationToken)
                                .AsTask()
                                .WaitAsync(TimeSpan.FromSeconds(5), cancellationToken)
                                .ConfigureAwait(false);
                            var reason = FrameCodec.TryRead(
                                raw.Span,
                                SessionTransportKind.WebTransport,
                                SessionLimits.MessagePayload,
                                out var frame,
                                out _
                            );
                            if (reason != FrameReason.None || frame is not { Type: FrameType.Message })
                            {
                                failures.Add(label + fit + " messages of " + charge + " bytes did not complete the call: " + (frame?.Type.ToString() ?? reason.ToString()) + ", session " + kept.ServerSide.CloseCode);
                            }
                            else if (kept.ServerSide.CloseCode is not null)
                            {
                                failures.Add(label + "the session closed " + kept.ServerSide.CloseCode);
                            }
                        }
                        catch (TimeoutException)
                        {
                            failures.Add(label + fit + " messages of " + charge + " bytes: no answer, session " + kept.ServerSide.CloseCode);
                        }
                    }

                    await using var over = await ConnectAsync(codec, "user", new Calls(), new Notes(), cancellationToken, null, options)
                        .ConfigureAwait(false);
                    var overStream = await over.Client.OpenCallAsync(new Open(key, []), cancellationToken)
                        .ConfigureAwait(false);
                    for (var i = 0; i < fit + 1; i++)
                    {
                        await overStream.WriteAsync(message.WrittenMemory, cancellationToken).ConfigureAwait(false);
                    }

                    try
                    {
                        await over.ServerSide.WhenClosed.WaitAsync(TimeSpan.FromSeconds(5), cancellationToken)
                            .ConfigureAwait(false);
                        if (over.ServerSide.CloseCode != SessionCloseCode.Overloaded)
                        {
                            failures.Add(label + "message " + (fit + 1) + " closed the session " + over.ServerSide.CloseCode);
                        }
                    }
                    catch (TimeoutException)
                    {
                        failures.Add(label + "message " + (fit + 1) + " did not close the session");
                    }
                }

                // OT-SES-341: the value of a MESSAGE is judged when its frame is read, so a message the codec refuses ends the
                // call at once with 400 invalid-data and the reason code as the detail. The charge of OT-SES-353 is taken from
                // the bytes before the codec reads them, so a header that promises more than the payload holds (a cut map)
                // runs through the scanner too: it must answer the 400 and not a 500 from a negative charge.
                private static async Task RefusedMessagesAsync(
                    SessionCodecKind codec,
                    List<string> failures,
                    CancellationToken cancellationToken
                )
                {
                    var cases = codec == SessionCodecKind.MessagePack
                        ? new (string Name, byte[] Payload, string Detail)[]
                        {
                            ("a cut array", [0x91], "under-read"),
                            ("a cut map", [0x91, 0x82], "under-read"),
                            ("a map32 that promises more entries than the payload holds", [0x91, 0xdf, 0x7f, 0xff, 0xff, 0xf0], "under-read"),
                            ("an array16 that promises more items than the payload holds", [0xdc, 0xff, 0xff], "under-read"),
                            ("a map where the record is", [0x82], "wrong-type"),
                        }
                        : new (string Name, byte[] Payload, string Detail)[]
                        {
                            ("a cut string", "{\"labels\":{\"a"u8.ToArray(), "under-read"),
                            ("a name that ends in a backslash", "{\"labels\":{\"a\\"u8.ToArray(), "under-read"),
                        };
                    foreach (var (name, payload, detail) in cases)
                    {
                        var label = codec + " " + name + " ";
                        var probe = new Probe();
                        await using var user = await ConnectAsync(codec, "user", new Calls(), new Notes(), cancellationToken, probe)
                            .ConfigureAwait(false);
                        var stream = await user.Client.OpenCallAsync(new Open("v1/calls/label", []), cancellationToken)
                            .ConfigureAwait(false);
                        var message = new ArrayBufferWriter<byte>();
                        FrameCodec.Write(message, new SessionFrame(FrameType.Message, payload));
                        await stream.WriteAsync(message.WrittenMemory, cancellationToken).ConfigureAwait(false);
                        var raw = await stream.ReadAsync(cancellationToken)
                            .AsTask()
                            .WaitAsync(TimeSpan.FromSeconds(5), cancellationToken)
                            .ConfigureAwait(false);
                        var reason = FrameCodec.TryRead(
                            raw.Span,
                            SessionTransportKind.WebTransport,
                            SessionLimits.MessagePayload,
                            out var frame,
                            out _
                        );
                        if (reason != FrameReason.None || frame is not { Type: FrameType.Problem })
                        {
                            failures.Add(label + "the first frame was " + (frame?.Type.ToString() ?? reason.ToString()));
                            continue;
                        }

                        var read = ProtocolCodec.ReadProblem(codec, frame.Payload.Span, out var problem);
                        if (read != WireReason.None || problem is not { Status: 400, Title: "invalid-data" } || problem.Detail != detail)
                        {
                            failures.Add(label + "the problem was " + (problem is null ? read.ToString() : problem.Status + " " + problem.Title + " " + problem.Detail));
                        }

                        if (user.ServerSide.CloseCode is not null)
                        {
                            failures.Add(label + "the session closed " + user.ServerSide.CloseCode);
                        }
                    }
                }

                // Another frame over its limit is not a MESSAGE: no PROBLEM, the reset too-large (OT-SES-340). An OPEN of
                // 20 KiB on an open call stream is over the 16 KiB of a control frame.
                private static async Task OversizedOtherFrameAsync(
                    SessionCodecKind codec,
                    List<string> failures,
                    CancellationToken cancellationToken
                )
                {
                    await using var user = await ConnectAsync(codec, "user", new Calls(), new Notes(), cancellationToken)
                        .ConfigureAwait(false);
                    var stream = await user.Client.OpenCallAsync(new Open("v1/calls/upload", []), cancellationToken)
                        .ConfigureAwait(false);
                    await stream.WriteAsync(new byte[] { 0x10, 0x80, 0x00, 0x50, 0x00 }, cancellationToken)
                        .ConfigureAwait(false);
                    var raw = await stream.ReadAsync(cancellationToken).ConfigureAwait(false);
                    if (raw.Length != 0 || stream.PeerReset != StreamResetCode.TooLarge)
                    {
                        failures.Add(
                            codec + " an OPEN over its limit: " + raw.Length + " byte(s) read, reset "
                                + (stream.PeerReset?.ToString() ?? "none")
                        );
                    }
                }

                // A message the writer refuses (a lone surrogate in a string) leaves no opened call behind: the client gives
                // the call up with cancel before it raises (the reset table of section 7.1). On the duplex the send task
                // resets and the reader may too; the caller is told the reason code of the write refusal either way (OT-SES-343).
                // A unary call and a server stream encode their request before they open a stream: that is the order of the
                // generated code, checked in HubGeneratorTests.
                private static async Task RefusedRequestAsync(
                    SessionCodecKind codec,
                    List<string> failures,
                    CancellationToken cancellationToken
                )
                {
                    var probe = new Probe();
                    await using var user = await ConnectAsync(codec, "user", new Calls(), new Notes(), cancellationToken, probe)
                        .ConfigureAwait(false);
                    var hub = new CallsHubClient(user.Client);
                    var bad = new Note { Id = _id, Text = "\ud800" };
                    var calls = new (string Shape, Func<Task> Call)[]
                    {
                        ("client stream", () => hub.UploadAsync(OneNote(bad), cancellationToken)),
                        ("duplex", () => Drain(hub.ChatAsync(_id, OneNote(bad), cancellationToken))),
                    };
                    foreach (var (shape, call) in calls)
                    {
                        var label = codec + " " + shape + " ";
                        var fault = await CaughtWithin(call, failures, label + "refused request").ConfigureAwait(false);
                        if (fault is not InvalidOperationException { Message: "unpaired-surrogate" })
                        {
                            failures.Add(label + "raised " + (fault?.GetType().Name ?? "nothing") + " " + fault?.Message);
                        }
                    }

                    var logs = probe.ClientLogs();
                    for (var i = 0; i < logs.Count; i++)
                    {
                        if (!logs[i].Contains("Reset:Cancel"))
                        {
                            failures.Add(codec + " call " + i + " was left open: " + string.Join(",", logs[i]));
                        }
                    }

                    if (logs.Count != calls.Length)
                    {
                        failures.Add(codec + " the client opened " + logs.Count + " call(s)");
                    }
                }

                private static async IAsyncEnumerable<Note> OneNote(Note note)
                {
                    await Task.CompletedTask.ConfigureAwait(false);
                    yield return note;
                }

                // The transport ends under an open record and a reset of the stream fails with the cancellation of a closed
                // wire (the first run); a read of the transport fails (the second): a wait for a snapshot raises why the
                // record ended and does not wait for ever, and disposing the handle raises nothing.
                private static async Task RecordReaderEndsAsync(
                    SessionCodecKind codec,
                    List<string> failures,
                    CancellationToken cancellationToken
                )
                {
                    foreach (var (name, probe, expected) in new (string, Probe, Func<Exception?, bool>)[]
                    {
                        (
                            "end of the transport",
                            new Probe { ResetThrows = true, EndReadsFrom = 2 },
                            fault => fault is InvalidOperationException { Message: "missing-end" }
                        ),
                        (
                            "read failure",
                            new Probe { FailReadsFrom = 2 },
                            fault => fault is System.IO.IOException
                        ),
                    })
                    {
                        await using var user = await ConnectAsync(codec, "user", new Calls(), new Notes(), cancellationToken, probe)
                            .ConfigureAwait(false);
                        var handle = await new NotesHubClient(user.Client).OpenAsync(_id, cancellationToken)
                            .ConfigureAwait(false);
                        var fault = await CaughtWithin(
                                () => handle.WaitSnapshotAsync(handle.Snapshot, CancellationToken.None),
                                failures,
                                codec + " record reader, " + name
                            )
                            .ConfigureAwait(false);
                        if (!expected(fault))
                        {
                            failures.Add(codec + " " + name + ": the wait raised " + (fault?.GetType().Name ?? "nothing"));
                        }

                        await handle.DisposeAsync().ConfigureAwait(false);
                    }
                }

                // OT-SES-353, OT-SES-354: every request message is charged from its bytes before it is decoded and judged. A
                // note whose id is an array of <count> ones where a uuid is expected has <count> + 3 values: 59 ones charge
                // 65 + 62 x 64 = 4,033 bytes, 60 ones 66 + 63 x 64 = 4,098, either side of a budget of 4,096.
                private static byte[] BadNote(int ones)
                {
                    var payload = new List<byte> { 0x92, 0xdc, 0x00, (byte)ones };
                    for (var i = 0; i < ones; i++)
                    {
                        payload.Add(0x01);
                    }

                    payload.AddRange(new byte[] { 0xa1, (byte)'x' });
                    return payload.ToArray();
                }

                private static byte[] MessageFrame(byte[] payload)
                {
                    var frame = new ArrayBufferWriter<byte>();
                    FrameCodec.Write(frame, new SessionFrame(FrameType.Message, payload));
                    return frame.WrittenMemory.ToArray();
                }

                private static byte[] ValidNote(SessionCodecKind codec, string text) => Encoded(codec, new Note { Id = _id, Text = text });

                private static async Task<Problem?> ReadProblemAsync(IDuplexStream stream, SessionCodecKind codec, List<string> failures, string label)
                {
                    var raw = await stream.ReadAsync(CancellationToken.None).AsTask().WaitAsync(TimeSpan.FromSeconds(30)).ConfigureAwait(false);
                    var reason = FrameCodec.TryRead(raw.Span, SessionTransportKind.WebTransport, SessionLimits.MessagePayload, out var frame, out _);
                    if (reason != FrameReason.None || frame is not { Type: FrameType.Problem })
                    {
                        failures.Add(label + "the answer was " + (frame?.Type.ToString() ?? reason.ToString()));
                        return null;
                    }

                    var read = ProtocolCodec.ReadProblem(codec, frame.Payload.Span, out var problem);
                    if (read != WireReason.None)
                    {
                        failures.Add(label + "the problem was " + read);
                    }

                    return problem;
                }

                // OT-SES-410: a value the server cannot write itself (a handler returned a string the encoder refuses) is the
                // server's fault: PROBLEM 500 internal-error with no detail, never a 400 that blames the request, for a unary
                // response and for the item of a server stream alike.
                private static async Task EncodingFaultIsTheServersAsync(
                    SessionCodecKind codec,
                    List<string> failures,
                    CancellationToken cancellationToken
                )
                {
                    var id = new OpenParameter("id", new SlotValue.UuidValue(_id));
                    var end = new ArrayBufferWriter<byte>();
                    FrameCodec.Write(end, new SessionFrame(FrameType.End, ReadOnlyMemory<byte>.Empty));
                    foreach (var (shape, key, request) in new (string, string, bool)[] { ("unary", "v1/calls/get/{id}", false), ("server stream", "v1/calls/watch/{id}", true) })
                    {
                        var label = codec + " " + shape + " ";
                        await using var user = await ConnectAsync(codec, "user", new Calls { ReturnText = "\ud800", FailAfterItems = 1 }, new Notes(), cancellationToken)
                            .ConfigureAwait(false);
                        var stream = await user.Client.OpenCallAsync(new Open(key, [id]), cancellationToken).ConfigureAwait(false);
                        if (request)
                        {
                            await stream.WriteAsync(MessageFrame(Encoded(codec, new Empty())), cancellationToken).ConfigureAwait(false);
                        }

                        await stream.WriteAsync(end.WrittenMemory, cancellationToken).ConfigureAwait(false);
                        var problem = await ReadProblemAsync(stream, codec, failures, label).ConfigureAwait(false);
                        if (problem is not { Status: 500, Detail: null } || !string.Equals(problem.Title, "internal-error", StringComparison.Ordinal))
                        {
                            failures.Add(label + "the answer was " + problem?.Status + " " + problem?.Title + " " + problem?.Detail);
                        }
                    }
                }

                // OT-SES-341: a patch of an open record that its codec refuses ends the stream with PROBLEM 400 invalid-data and the
                // reason code as the detail, and the hub never sees it.
                private static async Task RefusedPatchAsync(
                    SessionCodecKind codec,
                    List<string> failures,
                    CancellationToken cancellationToken
                )
                {
                    var id = new OpenParameter("id", new SlotValue.UuidValue(_id));
                    var notes = new Notes();
                    await using var user = await ConnectAsync(codec, "user", new Calls(), notes, cancellationToken)
                        .ConfigureAwait(false);
                    var stream = await user.Client.OpenCallAsync(new Open("v1/notes/open/{id}", [id]), cancellationToken)
                        .ConfigureAwait(false);
                    var snapshot = await stream.ReadAsync(cancellationToken).ConfigureAwait(false);
                    if (snapshot.Length == 0)
                    {
                        failures.Add(codec + " the record sent no snapshot");
                        return;
                    }

                    // A record is an array on MessagePack, so a map is wrong-type; a record is an object on JSON, so an array is.
                    var refused = codec == SessionCodecKind.MessagePack ? new byte[] { 0x82 } : "[]"u8.ToArray();
                    await stream.WriteAsync(MessageFrame(refused), cancellationToken).ConfigureAwait(false);
                    var problem = await ReadProblemAsync(stream, codec, failures, codec + " patch ").ConfigureAwait(false);
                    if (problem is not { Status: 400, Title: "invalid-data", Detail: "wrong-type" })
                    {
                        failures.Add(codec + " the patch was refused with " + problem?.Status + " " + problem?.Title + " " + problem?.Detail);
                    }

                    if (notes.Applied != 0)
                    {
                        failures.Add(codec + " the hub saw the refused patch");
                    }
                }

                // A record of one member that is an array of <ones> ones where a map is expected: Labelled as the scenarios
                // of operations.json have it. 61 ones are 65 bytes and 63 values, 4,097 bytes against a budget of 4,096; 60
                // ones are 4,032.
                private static byte[] BadLabelled(int ones)
                {
                    var payload = new List<byte> { 0x91, 0xdc, 0x00, (byte)ones };
                    payload.AddRange(Enumerable.Repeat((byte)0x01, ones));
                    return payload.ToArray();
                }

                // Over the budget: the session closes overloaded, no PROBLEM is written and the handler is never called, for
                // a client stream, a unary request and a duplex message alike, whether or not the value would be refused.
                private static async Task RequestOverTheBudgetAsync(
                    SessionCodecKind codec,
                    List<string> failures,
                    CancellationToken cancellationToken
                )
                {
                    if (codec != SessionCodecKind.MessagePack)
                    {
                        return;
                    }

                    var options = new SessionOptions { SessionBufferBytes = 4096 };
                    var id = new OpenParameter("id", new SlotValue.UuidValue(_id));
                    var calls = new (string Shape, string Key, OpenParameter[] Parameters, byte[] Payload)[]
                    {
                        ("client stream", "v1/calls/label", [], BadLabelled(61)),
                        ("unary", "v1/calls/update", [], BadNote(60)),
                        ("duplex", "v1/calls/chat/{id}", [id], BadNote(60)),
                        // 65 nested one-item arrays and a nil: 66 values, 66 + 66 x 64 = 4,290 bytes; deeper than 64 levels.
                        ("a value deeper than 64 levels", "v1/calls/label", [], Enumerable.Repeat((byte)0x91, 65).Append((byte)0xc0).ToArray()),
                    };
                    foreach (var (shape, key, parameters, payload) in calls)
                    {
                        var label = codec + " " + shape + " ";
                        var stub = new Calls();
                        var probe = new Probe();
                        await using var user = await ConnectAsync(codec, "user", stub, new Notes(), cancellationToken, probe, options)
                            .ConfigureAwait(false);
                        var stream = await user.Client.OpenCallAsync(new Open(key, parameters), cancellationToken)
                            .ConfigureAwait(false);
                        await stream.WriteAsync(MessageFrame(payload), cancellationToken).ConfigureAwait(false);
                        try
                        {
                            await user.ServerSide.WhenClosed.WaitAsync(TimeSpan.FromSeconds(30), cancellationToken)
                                .ConfigureAwait(false);
                        }
                        catch (TimeoutException)
                        {
                            failures.Add(label + "the session did not close");
                            continue;
                        }

                        if (user.ServerSide.CloseCode != SessionCloseCode.Overloaded)
                        {
                            failures.Add(label + "the session closed " + user.ServerSide.CloseCode);
                        }

                        if (!string.Equals(shape, "duplex", StringComparison.Ordinal) && stub.Ran != 0)
                        {
                            failures.Add(label + "the handler ran");
                        }

                        var written = probe.ServerWritten();
                        if (written.Contains("Problem", StringComparer.Ordinal))
                        {
                            failures.Add(label + "a PROBLEM was written: " + string.Join(",", written));
                        }
                    }

                    // The OPEN of get/{id} whose id is an array of 60 ones where a uuid is expected: 83 bytes and 64 values,
                    // 4,179 bytes. The session closes overloaded before it decodes the parameters, with no PROBLEM.
                    var open = new List<byte> { 0x92, 0xb1 };
                    open.AddRange(Encoding.ASCII.GetBytes("v1/calls/get/{id}"));
                    open.AddRange(new byte[] { 0x91, 0xdc, 0x00, 0x3c });
                    open.AddRange(Enumerable.Repeat((byte)0x01, 60));
                    var openFrame = new ArrayBufferWriter<byte>();
                    FrameCodec.Write(openFrame, new SessionFrame(FrameType.Open, open.ToArray()));
                    var openProbe = new Probe();
                    await using var opener = await ConnectAsync(codec, "user", new Calls(), new Notes(), cancellationToken, openProbe, options)
                        .ConfigureAwait(false);
                    var second = await opener.ClientSide.OpenStreamAsync(cancellationToken).ConfigureAwait(false);
                    await second.WriteAsync(openFrame.WrittenMemory, cancellationToken).ConfigureAwait(false);
                    try
                    {
                        await opener.ServerSide.WhenClosed.WaitAsync(TimeSpan.FromSeconds(30), cancellationToken)
                            .ConfigureAwait(false);
                        if (opener.ServerSide.CloseCode != SessionCloseCode.Overloaded)
                        {
                            failures.Add(codec + " an OPEN over the budget closed the session " + opener.ServerSide.CloseCode);
                        }

                        if (openProbe.ServerWritten().Contains("Problem", StringComparer.Ordinal))
                        {
                            failures.Add(codec + " an OPEN over the budget was answered with a PROBLEM");
                        }
                    }
                    catch (TimeoutException)
                    {
                        failures.Add(codec + " an OPEN over the budget did not close the session");
                    }

                    // The request of a unary call, 4 MiB of one-byte items, is about 273 MB of charge against 16 MiB: the
                    // session closes overloaded before the array is decoded.
                    var million = new byte[SessionLimits.MessagePayload];
                    million[0] = 0xdd;
                    million[1] = 0x00;
                    million[2] = 0x3f;
                    million[3] = 0xff;
                    million[4] = 0xfb;
                    Array.Fill(million, (byte)0x01, 5, million.Length - 5);
                    var big = new Calls();
                    var bigProbe = new Probe();
                    await using var heavy = await ConnectAsync(codec, "user", big, new Notes(), cancellationToken, bigProbe).ConfigureAwait(false);
                    var heavyStream = await heavy.Client.OpenCallAsync(new Open("v1/calls/update", []), cancellationToken)
                        .ConfigureAwait(false);
                    await heavyStream.WriteAsync(MessageFrame(million), cancellationToken).ConfigureAwait(false);
                    try
                    {
                        await heavy.ServerSide.WhenClosed.WaitAsync(TimeSpan.FromSeconds(30), cancellationToken)
                            .ConfigureAwait(false);
                        if (heavy.ServerSide.CloseCode != SessionCloseCode.Overloaded || big.Ran != 0 || bigProbe.ServerWritten().Contains("Problem", StringComparer.Ordinal))
                        {
                            failures.Add(codec + " 4 MiB of values closed the session " + heavy.ServerSide.CloseCode + ", handler ran " + big.Ran);
                        }
                    }
                    catch (TimeoutException)
                    {
                        failures.Add(codec + " 4 MiB of values did not close the session");
                    }
                }

                // Within the budget: the value is judged and refused with PROBLEM 400 invalid-data wrong-type at once (before
                // the client's END for a client stream, when its END is read for a unary call), the session stays open, the
                // handler is not called, and the message is released before the PROBLEM is queued, so that later calls fit.
                private static async Task RequestWithinTheBudgetAsync(
                    SessionCodecKind codec,
                    List<string> failures,
                    CancellationToken cancellationToken
                )
                {
                    if (codec != SessionCodecKind.MessagePack)
                    {
                        return;
                    }

                    var options = new SessionOptions { SessionBufferBytes = 4096 };
                    var stub = new Calls();
                    await using var user = await ConnectAsync(codec, "user", stub, new Notes(), cancellationToken, null, options)
                        .ConfigureAwait(false);
                    var end = new ArrayBufferWriter<byte>();
                    FrameCodec.Write(end, new SessionFrame(FrameType.End, ReadOnlyMemory<byte>.Empty));
                    foreach (var (shape, key, payload) in new[] { ("client stream", "v1/calls/label", BadLabelled(60)), ("unary", "v1/calls/update", BadNote(59)) })
                    {
                        var label = codec + " " + shape + " ";
                        var stream = await user.Client.OpenCallAsync(new Open(key, []), cancellationToken).ConfigureAwait(false);
                        await stream.WriteAsync(MessageFrame(payload), cancellationToken).ConfigureAwait(false);
                        if (string.Equals(shape, "unary", StringComparison.Ordinal))
                        {
                            // A unary request is judged when its END is read; a client stream's message at once.
                            await stream.WriteAsync(end.WrittenMemory, cancellationToken).ConfigureAwait(false);
                        }

                        var problem = await ReadProblemAsync(stream, codec, failures, label).ConfigureAwait(false);
                        if (problem is not { Status: 400, Title: "invalid-data", Detail: "wrong-type" })
                        {
                            failures.Add(label + "the problem was " + problem?.Status + " " + problem?.Title + " " + problem?.Detail);
                        }
                    }

                    if (user.ServerSide.CloseCode is not null || stub.Ran != 0)
                    {
                        failures.Add(codec + " the session closed " + user.ServerSide.CloseCode + ", handler ran " + stub.Ran);
                    }

                    // What the two messages were charged (4,032 and 4,033 bytes) is released: 30 messages of 130 bytes fit
                    // (3,900 bytes) and are answered, which they do only if the refused ones are gone.
                    var upload = await user.Client.OpenCallAsync(new Open("v1/calls/label", []), cancellationToken).ConfigureAwait(false);
                    var small = MessageFrame([0x91, 0x80]);
                    for (var i = 0; i < 30; i++)
                    {
                        await upload.WriteAsync(small, cancellationToken).ConfigureAwait(false);
                    }

                    await upload.WriteAsync(end.WrittenMemory, cancellationToken).ConfigureAwait(false);
                    var answer = await upload.ReadAsync(CancellationToken.None).AsTask().WaitAsync(TimeSpan.FromSeconds(30)).ConfigureAwait(false);
                    var read = FrameCodec.TryRead(answer.Span, SessionTransportKind.WebTransport, SessionLimits.MessagePayload, out var frame, out _);
                    if (read != FrameReason.None || frame is not { Type: FrameType.Message })
                    {
                        failures.Add(codec + " the next call was answered with " + (frame?.Type.ToString() ?? read.ToString()));
                    }
                }

                // A unary request is charged from its bytes until the handler has it and no longer (OT-SES-353): the dispatcher
                // keeps the charge through the read of the END and the decode, and gives it back as it hands the request on.
                // The budget holds the request and 600 bytes more; the handler of the first call is held, and a second call
                // whose request is larger than the 600 is answered, because the first request is the handler's now.
                private static async Task RequestChargeEndsAtHandOffAsync(
                    SessionCodecKind codec,
                    List<string> failures,
                    CancellationToken cancellationToken
                )
                {
                    var payload = ValidNote(codec, new string('y', 20_000));
                    var charge = payload.Length + (64 * CountOf(codec, payload));
                    var options = new SessionOptions { SessionBufferBytes = (int)charge + 600 };
                    var stub = new Calls { UpdateHold = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously) };
                    await using var user = await ConnectAsync(codec, "user", stub, new Notes(), cancellationToken, null, options)
                        .ConfigureAwait(false);
                    var end = new ArrayBufferWriter<byte>();
                    FrameCodec.Write(end, new SessionFrame(FrameType.End, ReadOnlyMemory<byte>.Empty));
                    var phase = "start";
                    IDuplexStream? first = null;
                    IDuplexStream? second = null;
                    try
                    {
                        // No time-based wait: each step is a signal of the server's own, and the bound of the run ends a
                        // regression that would wait for ever, with the phase it stood in.
                        phase = "the first request is with its handler";
                        first = await user.Client.OpenCallAsync(new Open("v1/calls/update", []), cancellationToken).ConfigureAwait(false);
                        await first.WriteAsync(MessageFrame(payload), cancellationToken).ConfigureAwait(false);
                        await first.WriteAsync(end.WrittenMemory, cancellationToken).ConfigureAwait(false);
                        var entered = await Task.WhenAny(stub.UpdateEntered.Task, user.ServerSide.WhenClosed)
                            .WaitAsync(cancellationToken)
                            .ConfigureAwait(false);
                        if (!ReferenceEquals(entered, stub.UpdateEntered.Task))
                        {
                            failures.Add(codec + " the session closed " + user.ServerSide.CloseCode + " before the first request reached its handler");
                            return;
                        }

                        // The first request is the handler's now: the second, which the budget holds only without it, is
                        // read, handed to its own handler and answered, and the session stays open.
                        phase = "the second request reaches its handler";
                        second = await user.Client.OpenCallAsync(new Open("v1/calls/update", []), cancellationToken).ConfigureAwait(false);
                        await second.WriteAsync(MessageFrame(ValidNote(codec, new string('z', 1_000))), cancellationToken).ConfigureAwait(false);
                        await second.WriteAsync(end.WrittenMemory, cancellationToken).ConfigureAwait(false);
                        var reached = await Task.WhenAny(stub.SecondEntered.Task, user.ServerSide.WhenClosed)
                            .WaitAsync(cancellationToken)
                            .ConfigureAwait(false);
                        if (!ReferenceEquals(reached, stub.SecondEntered.Task))
                        {
                            failures.Add(codec + " the session closed " + user.ServerSide.CloseCode + " before the second request reached its handler");
                            return;
                        }

                        phase = "the second request is answered";
                        var answer = await second.ReadAsync(cancellationToken).ConfigureAwait(false);
                        var read = FrameCodec.TryRead(answer.Span, SessionTransportKind.WebTransport, SessionLimits.MessagePayload, out var frame, out _);
                        if (read != FrameReason.None || frame is not { Type: FrameType.Message } || user.ServerSide.CloseCode is not null)
                        {
                            failures.Add(codec + " the second request was not answered: " + (frame?.Type.ToString() ?? read.ToString()) + ", session " + user.ServerSide.CloseCode);
                        }
                    }
                    catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                    {
                        failures.Add(
                            codec
                                + " nothing happened at: "
                                + phase
                                + "; session "
                                + (user.ServerSide.CloseCode?.ToString() ?? "open")
                                + ", handlers run "
                                + stub.Ran
                                + ", first reset "
                                + (first?.PeerReset?.ToString() ?? "none")
                                + ", second reset "
                                + (second?.PeerReset?.ToString() ?? "none")
                        );
                    }
                    finally
                    {
                        stub.UpdateHold.TrySetResult();
                    }
                }

                // An idle duplex call holds no charge for the last message it handed to its handler (OT-SES-353): the budget
                // holds one note of 20,000 bytes and 600 more; the first call echoes such a note and waits for the next, and
                // the second call sends a note larger than the 600 and is answered, which it is only if the first call's last
                // message is no longer charged.
                private static async Task IdleDuplexHoldsNothingAsync(
                    SessionCodecKind codec,
                    List<string> failures,
                    CancellationToken cancellationToken
                )
                {
                    var id = new OpenParameter("id", new SlotValue.UuidValue(_id));
                    var big = ValidNote(codec, new string('y', 20_000));
                    var charge = big.Length + (64 * CountOf(codec, big));
                    var options = new SessionOptions { SessionBufferBytes = (int)charge + 600 };
                    var stub = new Calls();
                    await using var user = await ConnectAsync(codec, "user", stub, new Notes(), cancellationToken, null, options)
                        .ConfigureAwait(false);
                    var phase = "start";
                    IDuplexStream? first = null;
                    IDuplexStream? second = null;
                    try
                    {
                        phase = "the first call echoes its message";
                        first = await user.Client.OpenCallAsync(new Open("v1/calls/chat/{id}", [id]), cancellationToken).ConfigureAwait(false);
                        await first.WriteAsync(MessageFrame(big), cancellationToken).ConfigureAwait(false);
                        var echo = await first.ReadAsync(cancellationToken).ConfigureAwait(false);
                        if (echo.Length == 0)
                        {
                            failures.Add(codec + " the first call echoed nothing");
                            return;
                        }

                        // The first call is idle, waiting for its next message: the second is read and answered only if the
                        // last message of the first is no longer charged.
                        phase = "the second call is answered";
                        second = await user.Client.OpenCallAsync(new Open("v1/calls/chat/{id}", [id]), cancellationToken).ConfigureAwait(false);
                        await second.WriteAsync(MessageFrame(ValidNote(codec, new string('z', 1_000))), cancellationToken).ConfigureAwait(false);
                        var reading = second.ReadAsync(cancellationToken).AsTask();
                        var reached = await Task.WhenAny(reading, user.ServerSide.WhenClosed).WaitAsync(cancellationToken).ConfigureAwait(false);
                        if (!ReferenceEquals(reached, reading) || (await reading.ConfigureAwait(false)).Length == 0 || user.ServerSide.CloseCode is not null)
                        {
                            failures.Add(codec + " the second call was not answered, session " + user.ServerSide.CloseCode);
                        }
                    }
                    catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                    {
                        failures.Add(
                            codec
                                + " nothing happened at: "
                                + phase
                                + "; session "
                                + (user.ServerSide.CloseCode?.ToString() ?? "open")
                                + ", handlers run "
                                + stub.Ran
                                + ", first reset "
                                + (first?.PeerReset?.ToString() ?? "none")
                                + ", second reset "
                                + (second?.PeerReset?.ToString() ?? "none")
                        );
                    }
                }

                // A unary request is held while its END is awaited (OT-SES-353): a client that sends the message of each of
                // several calls and never its END holds it, and the charge lasts with it, so the budget ends it. Each of
                // these notes holds 20,000 bytes: three fit a budget of 64 KiB, a small call is still answered, and the
                // fourth closes the session.
                private static async Task RequestsHeldUntilTheEndAsync(
                    SessionCodecKind codec,
                    List<string> failures,
                    CancellationToken cancellationToken
                )
                {
                    var options = new SessionOptions { SessionBufferBytes = 64 * 1024 };
                    var message = MessageFrame(ValidNote(codec, new string('y', 20_000)));
                    await using var user = await ConnectAsync(codec, "user", new Calls(), new Notes(), cancellationToken, null, options)
                        .ConfigureAwait(false);
                    for (var call = 1; call <= 3; call++)
                    {
                        var stream = await user.Client.OpenCallAsync(new Open("v1/calls/update", []), cancellationToken)
                            .ConfigureAwait(false);
                        await stream.WriteAsync(message, cancellationToken).ConfigureAwait(false);
                    }

                    // The three are read and held, and the session is open: a small call is answered.
                    var end = new ArrayBufferWriter<byte>();
                    FrameCodec.Write(end, new SessionFrame(FrameType.End, ReadOnlyMemory<byte>.Empty));
                    var small = await user.Client.OpenCallAsync(new Open("v1/calls/update", []), cancellationToken).ConfigureAwait(false);
                    await small.WriteAsync(MessageFrame(ValidNote(codec, "x")), cancellationToken).ConfigureAwait(false);
                    await small.WriteAsync(end.WrittenMemory, cancellationToken).ConfigureAwait(false);
                    try
                    {
                        var answer = await small.ReadAsync(CancellationToken.None).AsTask().WaitAsync(TimeSpan.FromSeconds(30)).ConfigureAwait(false);
                        var read = FrameCodec.TryRead(answer.Span, SessionTransportKind.WebTransport, SessionLimits.MessagePayload, out var frame, out _);
                        if (read != FrameReason.None || frame is not { Type: FrameType.Message })
                        {
                            failures.Add(codec + " the small call was answered with " + (frame?.Type.ToString() ?? read.ToString()));
                        }
                    }
                    catch (TimeoutException)
                    {
                        failures.Add(codec + " three held requests of 20,000 bytes left no room for a small call");
                        return;
                    }

                    var fourth = await user.Client.OpenCallAsync(new Open("v1/calls/update", []), cancellationToken).ConfigureAwait(false);
                    await fourth.WriteAsync(message, cancellationToken).ConfigureAwait(false);
                    try
                    {
                        await user.ServerSide.WhenClosed.WaitAsync(TimeSpan.FromSeconds(30), cancellationToken).ConfigureAwait(false);
                        if (user.ServerSide.CloseCode != SessionCloseCode.Overloaded)
                        {
                            failures.Add(codec + " the fourth held request closed the session " + user.ServerSide.CloseCode);
                        }
                    }
                    catch (TimeoutException)
                    {
                        failures.Add(codec + " four held requests of 20,000 bytes did not close a session of 64 KiB");
                    }
                }

                // Scenario record-client-stops-listening-and-keeps-following (OT-SES-705, OT-SES-701): an application that
                // stops waiting for the changes of a record does not reset the stream; the handle keeps reading, so the
                // snapshot is the last state the server sent when the application looks again, and only disposing the
                // handle resets the stream with cancel.
                private static async Task RecordStopsListeningAsync(
                    SessionCodecKind codec,
                    List<string> failures,
                    CancellationToken cancellationToken
                )
                {
                    var probe = new Probe();
                    await using var user = await ConnectAsync(codec, "user", new Calls(), new Notes(), cancellationToken, probe)
                        .ConfigureAwait(false);
                    var handle = await new NotesHubClient(user.Client).OpenAsync(_id, cancellationToken)
                        .ConfigureAwait(false);
                    var seen = handle.Snapshot;
                    await handle.ApplyAsync(new NotePatch { Text = "one" }, cancellationToken).ConfigureAwait(false);
                    await handle.ApplyAsync(new NotePatch { Text = "two" }, cancellationToken).ConfigureAwait(false);
                    while (seen.Text != "two")
                    {
                        seen = await handle.WaitSnapshotAsync(seen, cancellationToken)
                            .WaitAsync(TimeSpan.FromSeconds(5), cancellationToken)
                            .ConfigureAwait(false);
                    }

                    var logs = probe.ClientLogs();
                    if (logs.Count != 1 || logs[0].Contains("Reset:Cancel"))
                    {
                        failures.Add(codec + " the stream was reset before the handle ended: " + string.Join(",", logs.SelectMany(l => l)));
                    }

                    await handle.DisposeAsync().ConfigureAwait(false);
                    logs = probe.ClientLogs();
                    if (logs.Count != 1 || !logs[0].Contains("Reset:Cancel"))
                    {
                        failures.Add(codec + " ending the handle did not reset with cancel: " + string.Join(",", logs.SelectMany(l => l)));
                    }
                }

                private static async Task<Connected> ConnectAsync(
                    SessionCodecKind codec,
                    string token,
                    CallsHub calls,
                    NotesRecordHub notes,
                    CancellationToken cancellationToken,
                    Probe? probe = null,
                    SessionOptions? options = null,
                    SessionTransportKind transport = SessionTransportKind.WebTransport
                )
                {
                    var pair = new MemoryDuplexPair(transport, codec);
                    IDuplexSession clientSide = pair.Client;
                    IDuplexSession serverSide = pair.Server;
                    if (probe is not null)
                    {
                        clientSide = new ProbeSession(pair.Client, probe, server: false);
                        serverSide = new ProbeSession(pair.Server, probe, server: true);
                    }

                    var (catalog, handler, records) = DemoBindings.Bind(calls, notes);
                    var client = new SessionClient(
                        clientSide,
                        new SessionClientOptions { CatalogVersion = DemoCatalog.Version, EnableAutoRefresh = false },
                        (_, _) => ValueTask.FromResult<string?>(token)
                    );
                    var server = new SessionServer(
                        serverSide,
                        options ?? new SessionOptions(),
                        new Tokens(),
                        catalog,
                        handler,
                        records
                    );
                    var connected = new Connected(client, server, pair.Server, pair.Client);
                    try
                    {
                        server.Start();
                        await client.HandshakeAsync(cancellationToken).ConfigureAwait(false);
                    }
                    catch
                    {
                        await connected.DisposeAsync().ConfigureAwait(false);
                        throw;
                    }

                    return connected;
                }

                private sealed class Connected(SessionClient client, SessionServer server, IDuplexSession serverSide, IDuplexSession clientSide)
                    : IAsyncDisposable
                {
                    internal SessionClient Client { get; } = client;

                    internal SessionServer Server { get; } = server;

                    /// <summary>The server's end of the in-memory transport, whose close the test awaits.</summary>
                    internal IDuplexSession ServerSide { get; } = serverSide;

                    /// <summary>The client's end of the in-memory transport, where a test opens a stream of its own.</summary>
                    internal IDuplexSession ClientSide { get; } = clientSide;

                    public async ValueTask DisposeAsync()
                    {
                        await Client.DisposeAsync().ConfigureAwait(false);
                        await Server.DisposeAsync().ConfigureAwait(false);
                    }
                }

                /// <summary>"user" holds the role of the service, "guest" holds none.</summary>
                private sealed class Tokens : ICredentialValidator
                {
                    public ValueTask<CredentialValidation> ValidateAsync(
                        string token,
                        DateTimeOffset now,
                        CancellationToken cancellationToken
                    ) =>
                        ValueTask.FromResult(
                            token switch
                            {
                                "user" => Accept(["reader"], now),
                                "guest" => Accept([], now),
                                _ => CredentialValidation.Refused,
                            }
                        );

                    private static CredentialValidation Accept(string[] roles, DateTimeOffset now) =>
                        CredentialValidation.Accept(
                            new SessionPrincipal("account-owner", "https://issuer.example", roles, now),
                            now.AddSeconds(300)
                        );
                }

                /// <summary>The stub: raises <see cref="Fail"/> after <see cref="FailAfterItems"/> items, or answers.</summary>
                private sealed class Calls : CallsHub
                {
                    private int _ran;

                    internal int Ran => Volatile.Read(ref _ran);

                    internal Problem? Fail { get; init; }

                    /// <summary>The text of the note a call answers with, when it is not the default.</summary>
                    internal string? ReturnText { get; init; }

                    internal int FailAfterItems { get; init; }

                    public override Task<Note> GetAsync(Guid id, OperationCall call, CancellationToken cancellationToken)
                    {
                        _ = Interlocked.Increment(ref _ran);
                        return Fail is null
                            ? Task.FromResult(new Note { Id = id, Text = ReturnText ?? "ok" })
                            : Task.FromException<Note>(new ProblemException(Fail));
                    }

                    public override async IAsyncEnumerable<Note> WatchAsync(
                        Guid id,
                        Empty request,
                        OperationCall call,
                        [EnumeratorCancellation] CancellationToken cancellationToken
                    )
                    {
                        _ = Interlocked.Increment(ref _ran);
                        for (var i = 0; i < FailAfterItems; i++)
                        {
                            await Task.CompletedTask.ConfigureAwait(false);
                            yield return new Note { Id = id, Text = ReturnText ?? "item" };
                        }

                        if (Fail is not null)
                        {
                            throw new ProblemException(Fail);
                        }
                    }

                    internal TaskCompletionSource? UpdateHold { get; init; }

                    internal TaskCompletionSource UpdateEntered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

                    internal TaskCompletionSource SecondEntered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

                    public override async Task<Note> UpdateAsync(
                        Note request,
                        OperationCall call,
                        CancellationToken cancellationToken
                    )
                    {
                        // Hold strictly the first call (entered == 1) and arm its wait before signaling UpdateEntered,
                        // so a second call opened after UpdateEntered can never race ahead and claim the hold itself.
                        var entered = Interlocked.Increment(ref _ran);
                        if (entered == 1)
                        {
                            var hold = UpdateHold?.Task.WaitAsync(cancellationToken);
                            UpdateEntered.TrySetResult();
                            if (hold is not null)
                            {
                                await hold.ConfigureAwait(false);
                            }
                        }
                        else if (entered == 2)
                        {
                            SecondEntered.TrySetResult();
                        }

                        return request;
                    }

                    public override async Task<Empty> LabelAsync(
                        IAsyncEnumerable<Labelled> request,
                        OperationCall call,
                        CancellationToken cancellationToken
                    )
                    {
                        _ = Interlocked.Increment(ref _ran);
                        await foreach (var _ in request.WithCancellation(cancellationToken).ConfigureAwait(false))
                        {
                        }

                        return new Empty();
                    }

                    public override async Task<Empty> UploadAsync(
                        IAsyncEnumerable<Note> request,
                        OperationCall call,
                        CancellationToken cancellationToken
                    )
                    {
                        _ = Interlocked.Increment(ref _ran);
                        if (Fail is not null && FailAfterItems == 0)
                        {
                            throw new ProblemException(Fail);
                        }

                        var count = 0;
                        await foreach (var _ in request.WithCancellation(cancellationToken).ConfigureAwait(false))
                        {
                            count++;
                            if (Fail is not null && count >= FailAfterItems)
                            {
                                throw new ProblemException(Fail);
                            }
                        }

                        return new Empty();
                    }

                    public override async IAsyncEnumerable<Note> ChatAsync(
                        Guid id,
                        IAsyncEnumerable<Note> request,
                        OperationCall call,
                        [EnumeratorCancellation] CancellationToken cancellationToken
                    )
                    {
                        _ = Interlocked.Increment(ref _ran);
                        if (Fail is not null && FailAfterItems == 0)
                        {
                            throw new ProblemException(Fail);
                        }

                        var count = 0;
                        await foreach (var note in request.WithCancellation(cancellationToken).ConfigureAwait(false))
                        {
                            yield return note;
                            if (Fail is not null && ++count >= FailAfterItems)
                            {
                                throw new ProblemException(Fail);
                            }
                        }
                    }
                }

                /// <summary>A stub that answers <c>Get</c> with what another server answers its own client.</summary>
                private sealed class Forwarding(CallsHubClient upstream) : CallsHub
                {
                    public override Task<Note> GetAsync(Guid id, OperationCall call, CancellationToken cancellationToken) =>
                        upstream.GetAsync(id, cancellationToken);

                    public override IAsyncEnumerable<Note> WatchAsync(
                        Guid id,
                        Empty request,
                        OperationCall call,
                        CancellationToken cancellationToken
                    ) => throw new NotSupportedException();

                    public override Task<Empty> UploadAsync(
                        IAsyncEnumerable<Note> request,
                        OperationCall call,
                        CancellationToken cancellationToken
                    ) => throw new NotSupportedException();

                    public override Task<Empty> LabelAsync(
                        IAsyncEnumerable<Labelled> request,
                        OperationCall call,
                        CancellationToken cancellationToken
                    ) => throw new NotSupportedException();

                    public override Task<Note> UpdateAsync(
                        Note request,
                        OperationCall call,
                        CancellationToken cancellationToken
                    ) => throw new NotSupportedException();

                    public override IAsyncEnumerable<Note> ChatAsync(
                        Guid id,
                        IAsyncEnumerable<Note> request,
                        OperationCall call,
                        CancellationToken cancellationToken
                    ) => throw new NotSupportedException();
                }

                /// <summary>The record hub: <see cref="Missing"/> answers 404 on open, <see cref="ApplyFault"/> ends the stream on a patch.</summary>
                private sealed class Notes : NotesRecordHub
                {
                    internal bool Missing { get; init; }

                    private int _applied;

                    internal int Applied => Volatile.Read(ref _applied);

                    internal Problem? ApplyFault { get; init; }

                    public override ValueTask<RecordOpenResult> OpenAsync(
                        Guid? id,
                        SessionPrincipal principal,
                        SessionCodecKind codec,
                        CancellationToken cancellationToken
                    )
                    {
                        var opened = id ?? Guid.NewGuid();
                        return ValueTask.FromResult(
                            Missing
                                ? RecordOpenResult.NotFound()
                                : RecordOpenResult.Opened(opened, Encode(new Note { Id = opened, Text = "start" }, codec))
                        );
                    }

                    public override ValueTask<RecordApplyResult> ApplyAsync(
                        Guid id,
                        NotePatch patch,
                        SessionPrincipal principal,
                        SessionCodecKind codec,
                        CancellationToken cancellationToken
                    )
                    {
                        _ = Interlocked.Increment(ref _applied);
                        return ValueTask.FromResult(
                            ApplyFault is not null
                                ? RecordApplyResult.Fault(ApplyFault)
                                : RecordApplyResult.Snapshot(Encode(new Note { Id = id, Text = patch.Text }, codec))
                        );
                    }

                    public override bool MayRead(Guid id, SessionPrincipal principal) => true;
                }

                /// <summary>What a test needs from the transport that the in-memory one does not do by itself.</summary>
                private sealed class Probe
                {
                    /// <summary>
                    /// The client writes after this many wait until the server has ended the call and then fail with
                    /// the cancellation the real transports raise; negative leaves the writes alone.
                    /// </summary>
                    internal int GateAfterWrites { get; init; } = -1;

                    /// <summary>Replaces the payload of every PROBLEM frame the client reads.</summary>
                    internal byte[]? ReplaceProblem { get; init; }

                    /// <summary>Waits for the server's finish before returning a replaced PROBLEM (mirrors atomic terminal + FIN on WebTransport).</summary>
                    internal bool WaitServerFinishOnProblem { get; init; }

                    /// <summary>Replaces the payload of the MESSAGE frames the client reads from the one numbered <see cref="ReplaceMessagesFrom"/> (1 is the first) on.</summary>
                    internal byte[]? ReplaceMessage { get; init; }

                    internal int ReplaceMessagesFrom { get; init; } = 1;

                    /// <summary>The code of the first STOP_SENDING the server's stream sent, once it has gone out.</summary>
                    internal TaskCompletionSource<StreamResetCode> StopSent { get; } =
                        new(TaskCreationOptions.RunContinuationsAsynchronously);

                    /// <summary>The client's reset of a stream fails with the cancellation a real transport raises once its wire is closed.</summary>
                    internal bool ResetThrows { get; init; }

                    /// <summary>The client's reads of a stream from the one numbered this (1 is the first) on return the end of the stream, as a transport that closed does; negative leaves them alone.</summary>
                    internal int EndReadsFrom { get; init; } = -1;

                    /// <summary>The client's reads of a stream from the one numbered this (1 is the first) on fail with an I/O error; negative leaves them alone.</summary>
                    internal int FailReadsFrom { get; init; } = -1;

                    private readonly List<string> _serverWrites = [];

                    internal void NoteServerWrite(string frame)
                    {
                        lock (_serverWrites)
                        {
                            _serverWrites.Add(frame);
                        }
                    }

                    /// <summary>The types of the frames the server wrote on call streams, in order.</summary>
                    internal IReadOnlyList<string> ServerWritten()
                    {
                        lock (_serverWrites)
                        {
                            return _serverWrites.ToArray();
                        }
                    }

                    internal TaskCompletionSource Ended { get; } = NewSignal();

                    internal TaskCompletionSource GateReached { get; } = NewSignal();

                    internal TaskCompletionSource ProblemDelivered { get; } = NewSignal();

                    private readonly List<List<string>> _clientLogs = [];

                    private readonly List<IDuplexStream> _serverStreams = [];

                    internal void TrackServerStream(IDuplexStream stream)
                    {
                        lock (_serverStreams)
                        {
                            _serverStreams.Add(stream);
                        }
                    }

                    internal IReadOnlyList<StreamResetCode?> ServerPeerResets()
                    {
                        lock (_serverStreams)
                        {
                            return _serverStreams.ConvertAll(s => s.PeerReset);
                        }
                    }

                    /// <summary>A new log of what the client does on one call stream, in the order of the opens.</summary>
                    internal List<string> NewClientLog()
                    {
                        var log = new List<string>();
                        lock (_clientLogs)
                        {
                            _clientLogs.Add(log);
                        }

                        return log;
                    }

                    internal IReadOnlyList<IReadOnlyList<string>> ClientLogs()
                    {
                        lock (_clientLogs)
                        {
                            return _clientLogs.ConvertAll(log =>
                            {
                                lock (log)
                                {
                                    return (IReadOnlyList<string>)log.ToArray();
                                }
                            });
                        }
                    }

                    private static TaskCompletionSource NewSignal() =>
                        new(TaskCreationOptions.RunContinuationsAsynchronously);
                }

                private sealed class ProbeSession(IDuplexSession inner, Probe probe, bool server) : IDuplexSession
                {
                    public SessionTransportKind Transport => inner.Transport;

                    public SessionCodecKind Codec => inner.Codec;

                    public IDuplexStream Control => inner.Control;

                    public SessionCloseCode? CloseCode => inner.CloseCode;

                    public Task WhenClosed => inner.WhenClosed;

                    public event Action<ReadOnlyMemory<byte>>? DatagramReceived
                    {
                        add => inner.DatagramReceived += value;
                        remove => inner.DatagramReceived -= value;
                    }

                    public async ValueTask<IDuplexStream> OpenStreamAsync(CancellationToken cancellationToken)
                    {
                        var stream = await inner.OpenStreamAsync(cancellationToken).ConfigureAwait(false);
                        return new ProbeStream(stream, probe, this, server);
                    }

                    public async IAsyncEnumerable<IDuplexStream> AcceptStreamsAsync(
                        [EnumeratorCancellation] CancellationToken cancellationToken
                    )
                    {
                        await foreach (var stream in inner.AcceptStreamsAsync(cancellationToken).ConfigureAwait(false))
                        {
                            if (server)
                            {
                                probe.TrackServerStream(stream);
                            }

                            yield return new ProbeStream(stream, probe, this, server);
                        }
                    }

                    public ValueTask SendDatagramAsync(ReadOnlyMemory<byte> payload, CancellationToken cancellationToken) =>
                        inner.SendDatagramAsync(payload, cancellationToken);

                    public void ObservePeerClose(SessionCloseCode code) => inner.ObservePeerClose(code);

                    public ValueTask CloseAsync(SessionCloseCode code, CancellationToken cancellationToken) =>
                        inner.CloseAsync(code, cancellationToken);
                }

                private sealed class ProbeStream(
                    IDuplexStream inner,
                    Probe probe,
                    IDuplexSession session,
                    bool server
                ) : IDuplexStream
                {
                    private readonly List<string>? _log = server ? null : probe.NewClientLog();

                    private int _writes;

                    private int _messages;

                    private int _reads;

                    public StreamResetCode? PeerReset => inner.PeerReset;

                    private void Note(string step)
                    {
                        if (server)
                        {
                            probe.NoteServerWrite(step);
                        }

                        if (_log is not null)
                        {
                            lock (_log)
                            {
                                _log.Add(step);
                            }
                        }
                    }

                    public async ValueTask WriteAsync(ReadOnlyMemory<byte> frame, CancellationToken cancellationToken)
                    {
                        var written = FrameCodec.TryRead(
                            frame.Span,
                            session.Transport,
                            SessionLimits.MessagePayload,
                            out var sent,
                            out _
                        );
                        Note(written == FrameReason.None && sent is not null ? sent.Type.ToString() : "Invalid");
                        var number = Interlocked.Increment(ref _writes);
                        if (!server && probe.GateAfterWrites >= 0 && number > probe.GateAfterWrites)
                        {
                            probe.GateReached.TrySetResult();
                            await probe.Ended.Task.WaitAsync(cancellationToken).ConfigureAwait(false);
                            throw new OperationCanceledException("The stream write ended with the peer.");
                        }

                        await inner.WriteAsync(frame, cancellationToken).ConfigureAwait(false);
                    }

                    public async ValueTask<ReadOnlyMemory<byte>> ReadAsync(CancellationToken cancellationToken)
                    {
                        if (!server && (probe.EndReadsFrom > 0 || probe.FailReadsFrom > 0))
                        {
                            var number = Interlocked.Increment(ref _reads);
                            if (probe.FailReadsFrom > 0 && number >= probe.FailReadsFrom)
                            {
                                throw new System.IO.IOException("The transport failed.");
                            }

                            if (probe.EndReadsFrom > 0 && number >= probe.EndReadsFrom)
                            {
                                return ReadOnlyMemory<byte>.Empty;
                            }
                        }

                        var raw = await inner.ReadAsync(cancellationToken).ConfigureAwait(false);
                        if (server || raw.Length == 0)
                        {
                            return raw;
                        }

                        var reason = FrameCodec.TryRead(
                            raw.Span,
                            session.Transport,
                            SessionLimits.MessagePayload,
                            out var frame,
                            out _
                        );
                        if (
                            reason == FrameReason.None
                            && frame is { Type: FrameType.Message }
                            && probe.ReplaceMessage is { } message
                            && Interlocked.Increment(ref _messages) >= probe.ReplaceMessagesFrom
                        )
                        {
                            var garbled = new ArrayBufferWriter<byte>();
                            FrameCodec.Write(garbled, new SessionFrame(FrameType.Message, message));
                            return garbled.WrittenMemory.ToArray();
                        }

                        if (reason != FrameReason.None || frame is not { Type: FrameType.Problem })
                        {
                            return raw;
                        }

                        probe.ProblemDelivered.TrySetResult();
                        if (probe.WaitServerFinishOnProblem)
                        {
                            await probe.Ended.Task.WaitAsync(cancellationToken).ConfigureAwait(false);
                        }

                        if (probe.ReplaceProblem is not { } payload)
                        {
                            return raw;
                        }

                        var replaced = new ArrayBufferWriter<byte>();
                        FrameCodec.Write(replaced, new SessionFrame(FrameType.Problem, payload));
                        return replaced.WrittenMemory.ToArray();
                    }

                    // The server finishing its direction ends the call: its PROBLEM is written, and a refusal before the
                    // handler has stopped reading too (OT-SES-332).
                    public async ValueTask FinishAsync(CancellationToken cancellationToken)
                    {
                        Note("Finish");
                        await inner.FinishAsync(cancellationToken).ConfigureAwait(false);
                        if (server)
                        {
                            probe.Ended.TrySetResult();
                        }
                    }

                    public ValueTask ResetAsync(StreamResetCode code, CancellationToken cancellationToken)
                    {
                        Note("Reset:" + code);
                        if (!server && probe.ResetThrows)
                        {
                            throw new OperationCanceledException("The wire is closed.");
                        }

                        return inner.ResetAsync(code, cancellationToken);
                    }

                    public async ValueTask StopSendingAsync(StreamResetCode code, CancellationToken cancellationToken)
                    {
                        if (!server)
                        {
                            Note("StopSending:" + code);
                            if (probe.ResetThrows)
                            {
                                throw new OperationCanceledException("The wire is closed.");
                            }
                        }

                        await inner.StopSendingAsync(code, cancellationToken).ConfigureAwait(false);
                        if (server)
                        {
                            probe.StopSent.TrySetResult(code);
                        }
                    }
                }
            }
        }
        """;

    private static readonly Lazy<(Assembly? Assembly, IReadOnlyList<string> Problems)> _loaded =
        new(() =>
            S2Compiler.Load(
                Workspace.GenerateServices(_catalog, NAMESPACE),
                // The walk the dispatcher carries, compiled as its own class so that the test runs the emitted text itself.
                SCENARIO
                    + "\nnamespace Acme.Problems\n{\n    internal static class EmittedWalk\n    {\n"
                    + OpenTransport.ClientGenerator.Emit.ServiceEmitter.ValueWalk.Replace(
                        "private static",
                        "internal static",
                        StringComparison.Ordinal
                    )
                    + "\n    }\n}\n"
            )
        );

    [Test]
    public Task ACallThatTheServerAnswersWithAProblemRaisesTheProblemOnEveryShape() =>
        Run("EveryShape");

    [Test]
    public Task AStubThatLetsTheProblemOfAnotherServerEscapeIsAnsweredInternalError() =>
        Run("ForwardedProblem");

    [Test]
    public Task AWriteThatFailsBecauseTheServerEndedTheCallRaisesTheProblemOfTheServer() =>
        Run("ServerEndedTheCall");

    [Test]
    public Task ARecordThatFaultsWhileNobodyWaitsLeavesNoUnobservedTaskException() =>
        Run("UnobservedRecordFault");

    [Test]
    public Task AProblemWithAStatusOutsideTheSpecOrThatDoesNotReadIsRefused() =>
        Run("RefusedProblems");

    [Test]
    public Task AnExceptionOfTheCallersOwnRequestSequenceSurfacesUnchangedAndAtOnce() =>
        Run("CallerEnumerableFaults");

    [Test]
    public Task ADuplexEnumerationLeftEarlyStopsTheSendAndDisposesTheRequest() =>
        Run("DuplexEarlyEnd");

    [Test]
    public Task OtSes101_AMessageOverTheOperationLimitIsRefusedFromItsHeaderWithProblem413() =>
        Run("OversizedMessage");

    [Test]
    public Task OtSes705_AClientThatStopsWaitingForARecordKeepsFollowingAndResetsOnlyWhenTheHandleEnds() =>
        Run("RecordStopsListening");

    [Test]
    public void OtSes354_TheWalkOfTheGeneratedDispatcherCountsEveryPayloadOfTheVectors()
    {
        var (assembly, problems) = _loaded.Value;
        Expect.That(assembly is not null, string.Join("\n", problems.Take(20)));
        var count = assembly!
            .GetType(NAMESPACE + ".ClientProblemScenario")!
            .GetMethod("CountOf", BindingFlags.NonPublic | BindingFlags.Static)!;
        using var document = System.Text.Json.JsonDocument.Parse(
            System.IO.File.ReadAllBytes(
                System.IO.Path.Combine(
                    SpecLocator.Find(),
                    "conformance",
                    "session",
                    "message-values.json"
                )
            )
        );
        var ran = 0;
        foreach (var element in document.RootElement.GetProperty("cases"u8).EnumerateArray())
        {
            var codec = element.GetProperty("codec"u8).GetString() switch
            {
                "msgpack" => OpenTransport.Session.SessionCodecKind.MessagePack,
                "json" => OpenTransport.Session.SessionCodecKind.Json,
                var unknown => throw new InvalidOperationException("the vector codec " + unknown),
            };
            var payload = element.TryGetProperty("hex"u8, out var hex)
                ? Convert.FromHexString(hex.GetString()!)
                : Encoding.UTF8.GetBytes(element.GetProperty("text"u8).GetString()!);
            var counted = (long)count.Invoke(null, [codec, payload])!;
            var expected = element.GetProperty("values"u8).GetInt64();
            Expect.That(
                counted == expected,
                element.GetProperty("id"u8).GetString()
                    + ": the dispatcher counted "
                    + counted
                    + ", the vector says "
                    + expected
            );
            ran++;
        }

        Expect.That(ran == 33, $"expected 33 vectors, ran {ran}");
    }

    [Test]
    public Task OtSes410_AValueTheServerCannotWriteIsAnInternalErrorAndNotABadRequest() =>
        Run("EncodingFaultIsTheServers");

    [Test]
    public Task OtSes341_APatchTheCodecRefusesEndsTheRecordWithTheReasonCode() =>
        Run("RefusedPatch");

    [Test]
    public Task OtSes353_ARequestWhoseChargePassesTheBudgetClosesTheSessionOverloadedBeforeItIsDecodedOrJudged() =>
        Run("RequestOverTheBudget");

    [Test]
    public Task OtSes353_ARequestWithinTheBudgetThatIsRefusedIsAnsweredAndItsChargeIsReleased() =>
        Run("RequestWithinTheBudget");

    [Test]
    public Task OtSes353_AnIdleDuplexCallHoldsNoChargeForItsLastMessage() =>
        Run("IdleDuplexHoldsNothing");

    [Test]
    public Task OtSes353_TheChargeOfAUnaryRequestEndsWhenItsHandlerHasIt() =>
        Run("RequestChargeEndsAtHandOff");

    [Test]
    public Task OtSes353_TheRequestOfACallThatNeverEndsIsChargedUntilTheCallEnds() =>
        Run("RequestsHeldUntilTheEnd");

    [Test]
    public Task OtSes341_AnEmptyMessageOfAClientStreamIsRefusedAtOnceBeforeTheEnd() =>
        Run("EmptyClientStreamMessage");

    [Test]
    public Task OtSes341_AMessageTheCodecRefusesEndsAClientStreamAtOnceWithTheReasonCode() =>
        Run("RefusedClientStreamMessages");

    [Test]
    public Task OtSes353_TheMessagesAClientStreamKeepsAreChargedToTheBudgetUntilTheCallEnds() =>
        Run("ClientStreamBudget");

    [Test]
    public Task AClientCallWhoseRequestCannotBeEncodedGivesTheCallUpWithCancel() =>
        Run("RefusedRequest");

    [Test]
    public Task ARecordWaitRaisesWhenTheTransportEndsOrFailsAndDisposeRaisesNothing() =>
        Run("RecordReaderEnds");

    [Test]
    public Task OtSes330_TheClientFinishesItsDirectionRightAfterEndOnEveryShape() =>
        Run("FinishAfterEnd");

    [Test]
    public async Task RunAsyncRecordsFailureWhenRunBoundIsAlreadyCanceled()
    {
        var (assembly, problems) = _loaded.Value;
        Expect.That(assembly is not null, string.Join("\n", problems.Take(20)));
        var run = assembly!
            .GetType(NAMESPACE + ".ClientProblemScenario")!
            .GetMethod("RunAsync", BindingFlags.NonPublic | BindingFlags.Static)!;

        var failures = await (
            (Task<IReadOnlyList<string>>)
                run.Invoke(
                    null,
                    ["RequestChargeEndsAtHandOff", new CancellationToken(canceled: true)]
                )!
        ).ConfigureAwait(false);
        Expect.That(
            failures.Count == 1
                && string.Equals(
                    failures[0],
                    "MessagePack did not run: the run bound was canceled",
                    StringComparison.Ordinal
                ),
            $"expected canceled-bound failure, got ({failures.Count}): {string.Join("; ", failures)}"
        );
    }

    private static async Task Run(string name)
    {
        var (assembly, problems) = _loaded.Value;
        Expect.That(assembly is not null, string.Join("\n", problems.Take(20)));
        var run = assembly!
            .GetType(NAMESPACE + ".ClientProblemScenario")!
            .GetMethod("RunAsync", BindingFlags.NonPublic | BindingFlags.Static)!;

        // The bound ends a call a regression would leave waiting for ever; a run that holds takes seconds.
        using var bound = new CancellationTokenSource(TimeSpan.FromSeconds(180));
        var failures = await (
            (Task<IReadOnlyList<string>>)run.Invoke(null, [name, bound.Token])!
        ).ConfigureAwait(false);
        Expect.That(failures.Count == 0, string.Join("\n", failures));
    }
}
