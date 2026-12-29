// Copyright (c) 2026 Objective Holdings Inc.
// SPDX-License-Identifier: LicenseRef-Objective-Holdings-SAL-1.0
// Source-available, not open source. Use is subject to LICENSE.md in the repository root.
using System;
using System.Buffers;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using OpenTransport.Serialization;

namespace OpenTransport.Session.Tests;

/// <summary>A record hub for the board scenarios. The session drives the wire; this owns the record.</summary>
internal sealed class BoardHub : IRecordHub
{
    internal const string Key = "v1/boards/open/{id}";

    internal static readonly Guid PlanId = Guid.Parse("5f0c8a1e-2b3d-4c5e-8f9a-0b1c2d3e4f50");

    internal static readonly Guid CreatedId = Guid.Parse("7c3e2b1a-0d4f-4a5b-9c8d-e7f6a5b4c3d2");

    internal static readonly Guid UnknownId = Guid.Parse("c3d4e5f6-a7b8-4c9d-8e0f-112233445566");

    private readonly SessionCodecKind _codec;
    private readonly object _gate = new();
    private readonly Dictionary<Guid, (string Title, int Votes)> _boards = [];

    internal BoardHub(SessionCodecKind codec) => _codec = codec;

    internal bool AllowCreate { get; set; } = true;

    internal bool DenyRead { get; set; }

    /// <summary>The open of a new record answers with a first message above the message limit (a broken hub).</summary>
    internal bool OversizedCreate { get; set; }

    /// <summary>The open of a record answers with an empty first message (a broken hub).</summary>
    internal bool EmptyOpen { get; set; }

    /// <summary>The open of an existing record answers with this id instead of the one asked for (a broken hub).</summary>
    internal Guid? OpenAs { get; set; }

    internal byte[]? InBand { get; set; }

    /// <summary>Every later apply answers with a snapshot that has no bytes (a broken hub).</summary>
    internal bool EmptySnapshot { get; set; }

    internal int SignalAfter { get; set; }

    internal TaskCompletionSource? AppliedSignal { get; set; }

    /// <summary>Tests observe that <see cref="OpenAsync"/> is waiting. Production leaves it null.</summary>
    internal TaskCompletionSource? OpenEntered { get; set; }

    /// <summary>Tests hold <see cref="OpenAsync"/> until the call token cancels or the gate opens.</summary>
    internal TaskCompletionSource? OpenGate { get; set; }

    /// <summary>Tests observe that <see cref="OpenAsync"/> has read the record and is about to return it.</summary>
    internal TaskCompletionSource? OpenRead { get; set; }

    /// <summary>Tests observe that <see cref="OpenAsync"/> found no record and is about to refuse the open.</summary>
    internal TaskCompletionSource? OpenRefusing { get; set; }

    /// <summary>Tests hold the refusal of <see cref="OpenAsync"/>, so a writer can create the record meanwhile.</summary>
    internal TaskCompletionSource? OpenRefusalGate { get; set; }

    /// <summary>Tests hold <see cref="OpenAsync"/> after the read, so a writer can change the record meanwhile.</summary>
    internal TaskCompletionSource? OpenReadGate { get; set; }

    /// <summary>Tests observe that a refresh re-judge has entered <see cref="MayRead"/>.</summary>
    internal TaskCompletionSource? MayReadEntered { get; set; }

    /// <summary>Tests hold <see cref="MayRead"/> until this completes. The wait ignores cancellation.</summary>
    internal TaskCompletionSource? MayReadGate { get; set; }

    /// <summary>Every later apply ends the stream with this problem (the scenario step <c>fail</c>).</summary>
    internal Problem? Fault { get; set; }

    /// <summary>Tests observe that an apply has its input. Production leaves it null.</summary>
    internal TaskCompletionSource? ApplyEntered { get; set; }

    /// <summary>Tests hold an apply until the gate opens or the call token cancels.</summary>
    internal TaskCompletionSource? ApplyGate { get; set; }

    /// <summary>Completes when the call token cancels a held apply (OT-SES-501).</summary>
    internal TaskCompletionSource ApplyCancelled { get; } =
        new(TaskCreationOptions.RunContinuationsAsynchronously);

    internal SessionPrincipal? LastPrincipal { get; private set; }

    /// <summary>The principal the last <see cref="OpenAsync"/> received.</summary>
    internal SessionPrincipal? OpenPrincipal { get; private set; }

    private int _applied;

    internal int Applied => _applied;

    public string OperationKey => Key;

    internal void Seed(Guid id, string title, int votes)
    {
        lock (_gate)
        {
            _boards[id] = (title, votes);
        }
    }

    public async ValueTask<RecordOpenResult> OpenAsync(
        Guid? id,
        SessionPrincipal principal,
        SessionCodecKind codec,
        CancellationToken cancellationToken
    )
    {
        _ = codec;
        OpenPrincipal = principal;
        OpenEntered?.TrySetResult();
        if (OpenGate is { } gate)
        {
            await gate.Task.WaitAsync(cancellationToken).ConfigureAwait(false);
        }

        if (id is null)
        {
            if (!AllowCreate)
            {
                return RecordOpenResult.Forbidden();
            }

            lock (_gate)
            {
                _boards[CreatedId] = ("", 0);
            }

            return RecordOpenResult.Opened(
                CreatedId,
                OversizedCreate ? new byte[SessionLimits.MessagePayload + 1]
                    : EmptyOpen ? []
                    : EncodeBoard(CreatedId, "", 0)
            );
        }

        string title;
        int votes;
        bool missing;
        lock (_gate)
        {
            missing = !_boards.TryGetValue(id.Value, out var board);
            (title, votes) = missing ? ("", 0) : board;
        }

        if (missing)
        {
            // The hub has decided the record does not exist; a test may create it before the refusal is answered.
            OpenRefusing?.TrySetResult();
            if (OpenRefusalGate is { } refusalGate)
            {
                await refusalGate.Task.WaitAsync(cancellationToken).ConfigureAwait(false);
            }

            return RecordOpenResult.NotFound();
        }

        OpenRead?.TrySetResult();
        if (OpenReadGate is { } readGate)
        {
            await readGate.Task.WaitAsync(cancellationToken).ConfigureAwait(false);
        }

        var answered = OpenAs ?? id.Value;
        return RecordOpenResult.Opened(
            answered,
            EmptyOpen ? [] : EncodeBoard(answered, title, votes)
        );
    }

    /// <summary>Another writer deletes the record. Returns the deletion case the app publishes (OT-SES-704).</summary>
    internal byte[] Remove(Guid id)
    {
        lock (_gate)
        {
            _boards.Remove(id);
        }

        return EncodeDeleted(id);
    }

    public async ValueTask<RecordApplyResult> ApplyAsync(
        Guid id,
        ReadOnlyMemory<byte> message,
        SessionPrincipal principal,
        SessionCodecKind codec,
        CancellationToken cancellationToken
    )
    {
        ApplyEntered?.TrySetResult();
        if (ApplyGate is { } gate)
        {
            try
            {
                await gate.Task.WaitAsync(cancellationToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                ApplyCancelled.TrySetResult();
                throw;
            }
        }

        return Apply(id, message.Span, principal, codec);
    }

    private RecordApplyResult Apply(
        Guid id,
        ReadOnlySpan<byte> message,
        SessionPrincipal principal,
        SessionCodecKind codec
    )
    {
        _ = codec;
        LastPrincipal = principal;
        // The signal tells a test that this apply has its input. A test sets InBand for the next apply
        // as soon as the signal fires, so the decision is read before the signal, not after it.
        var inBand = InBand;
        var applied = Interlocked.Increment(ref _applied);
        if (applied == SignalAfter)
        {
            AppliedSignal?.TrySetResult();
        }

        if (Fault is { } fault)
        {
            return RecordApplyResult.Fault(fault);
        }

        if (inBand is not null)
        {
            return RecordApplyResult.InBand(inBand);
        }

        if (EmptySnapshot)
        {
            return RecordApplyResult.Snapshot(ReadOnlyMemory<byte>.Empty);
        }

        if (_codec != SessionCodecKind.MessagePack)
        {
            return RecordApplyResult.Fault(ProblemCodes.InvalidData);
        }

        if (!TryPatch(message, out var title, out var votes, out var delete))
        {
            return RecordApplyResult.Fault(ProblemCodes.InvalidData);
        }

        lock (_gate)
        {
            if (!_boards.TryGetValue(id, out var board))
            {
                // The record ceased to exist before this apply (OT-SES-704).
                return RecordApplyResult.Gone(EncodeDeleted(id));
            }

            if (delete)
            {
                _boards.Remove(id);
                return RecordApplyResult.Gone(EncodeDeleted(id));
            }

            var nextTitle = title ?? board.Title;
            var nextVotes = votes ?? board.Votes;
            _boards[id] = (nextTitle, nextVotes);
            return RecordApplyResult.Snapshot(EncodeBoard(id, nextTitle, nextVotes));
        }
    }

    /// <summary>How many times the server asked <see cref="MayRead"/>.</summary>
    internal int MayReadCalls => Volatile.Read(ref _mayReadCalls);

    private int _mayReadCalls;

    public bool MayRead(Guid id, SessionPrincipal principal)
    {
        _ = principal;
        Interlocked.Increment(ref _mayReadCalls);
        MayReadEntered?.TrySetResult();
        if (MayReadGate is { } gate)
        {
            gate.Task.GetAwaiter().GetResult();
        }
        if (DenyRead)
        {
            return false;
        }

        lock (_gate)
        {
            return _boards.ContainsKey(id);
        }
    }

    private byte[] EncodeBoard(Guid id, string title, int votes)
    {
        var buffer = new ArrayBufferWriter<byte>();
        var reason = ProtocolCodec.WriteBoard(_codec, buffer, id, title, votes);
        if (reason != WireReason.None)
        {
            throw new InvalidOperationException($"The board did not encode: {reason}.");
        }

        return buffer.WrittenSpan.ToArray();
    }

    private static byte[] EncodeDeleted(Guid id)
    {
        var buffer = new ArrayBufferWriter<byte>();
        var writer = new MessagePackWriter(buffer);
        var reason = writer.WriteUnionBegin(ProtocolShapes.BoardOutput, 1, new ObjectShape("id"));
        if (reason != WireReason.None)
        {
            throw new InvalidOperationException($"The deletion did not encode: {reason}.");
        }

        writer.WriteUuid(id);
        writer.EndContainer();
        return buffer.WrittenSpan.ToArray();
    }

    private static bool TryPatch(
        ReadOnlySpan<byte> message,
        out string? title,
        out int? votes,
        out bool delete
    )
    {
        title = null;
        votes = null;
        delete = false;
        var reader = new MessagePackReader(message);
        var reason = reader.ReadUnionBegin(
            ProtocolShapes.BoardInput,
            [ProtocolShapes.Empty, ProtocolShapes.BoardPatch],
            out var index
        );
        if (reason != WireReason.None)
        {
            return false;
        }

        if (index == 0)
        {
            delete = true;
            reader.EndContainer();
            return reader.Finish() == WireReason.None;
        }

        if (index != 1)
        {
            return false;
        }

        reason = reader.ReadNullable(out var titleNull);
        if (reason != WireReason.None)
        {
            return false;
        }

        if (!titleNull)
        {
            reason = reader.ReadString(out var text);
            if (reason != WireReason.None)
            {
                return false;
            }

            title = text.ToString();
        }

        reason = reader.ReadNullable(out var votesNull);
        if (reason != WireReason.None)
        {
            return false;
        }

        if (!votesNull)
        {
            reason = reader.ReadInt32(out var value);
            if (reason != WireReason.None)
            {
                return false;
            }

            votes = value;
        }

        reader.EndContainer();
        return reader.Finish() == WireReason.None;
    }
}
