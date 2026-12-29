// Copyright (c) 2026 Objective Holdings Inc.
// SPDX-License-Identifier: LicenseRef-Objective-Holdings-SAL-1.0
// Source-available, not open source. Use is subject to LICENSE.md in the repository root.
using System;
using System.Buffers;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using OpenTransport.Serialization;
using OpenTransport.Session;

namespace OpenTransport.Session.WebTransport.Tests;

/// <summary>A record hub for the loopback proofs. The session drives the wire.</summary>
internal sealed class BoardHub : IRecordHub
{
    internal const string Key = "v1/boards/open/{id}";

    internal static readonly Guid PlanId = Guid.Parse("5f0c8a1e-2b3d-4c5e-8f9a-0b1c2d3e4f50");

    private readonly object _gate = new();
    private readonly Dictionary<Guid, (string Title, int Votes)> _boards = [];
    private int _applied;

    internal byte[]? InBand { get; set; }

    internal int SignalAfter { get; set; }

    internal TaskCompletionSource? AppliedSignal { get; set; }

    /// <summary>Every later apply ends the stream with this problem (the scenario steps <c>fail</c>, <c>fail-validation</c>).</summary>
    internal Problem? Fault { get; set; }

    /// <summary>Tests observe that the held apply has its input. Production leaves it null.</summary>
    internal TaskCompletionSource ApplyEntered { get; } =
        new(TaskCreationOptions.RunContinuationsAsynchronously);

    /// <summary>The next apply, and only that one, waits for this gate or its call token.</summary>
    internal TaskCompletionSource? ApplyGate;

    /// <summary>Completes when the call token cancels the held apply (OT-SES-501).</summary>
    internal TaskCompletionSource ApplyCancelled { get; } =
        new(TaskCreationOptions.RunContinuationsAsynchronously);

    /// <summary>Tests observe that the held open has looked the record up and is about to answer.</summary>
    internal TaskCompletionSource OpenRead { get; } =
        new(TaskCreationOptions.RunContinuationsAsynchronously);

    /// <summary>The next open, and only that one, waits for this gate after its lookup.</summary>
    internal TaskCompletionSource? OpenReadGate;

    internal int Applied => Volatile.Read(ref _applied);

    internal SessionPrincipal? LastPrincipal { get; private set; }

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
        _ = principal;
        _ = codec;
        if (id is null)
        {
            return RecordOpenResult.NotFound();
        }

        bool found;
        (string Title, int Votes) board;
        lock (_gate)
        {
            found = _boards.TryGetValue(id.Value, out board);
        }

        if (Interlocked.Exchange(ref OpenReadGate, null) is { } readGate)
        {
            OpenRead.TrySetResult();
            await readGate.Task.WaitAsync(cancellationToken).ConfigureAwait(false);
        }

        return found
            ? RecordOpenResult.Opened(id.Value, Encode(id.Value, board.Title, board.Votes))
            : RecordOpenResult.NotFound();
    }

    /// <summary>Another writer deletes the record. Returns the deletion case the app publishes (OT-SES-704).</summary>
    internal byte[] Remove(Guid id)
    {
        lock (_gate)
        {
            _boards.Remove(id);
        }

        return Deleted(id);
    }

    public async ValueTask<RecordApplyResult> ApplyAsync(
        Guid id,
        ReadOnlyMemory<byte> message,
        SessionPrincipal principal,
        SessionCodecKind codec,
        CancellationToken cancellationToken
    )
    {
        _ = codec;
        if (Interlocked.Exchange(ref ApplyGate, null) is { } gate)
        {
            ApplyEntered.TrySetResult();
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

        return Apply(id, message.Span, principal);
    }

    private RecordApplyResult Apply(Guid id, ReadOnlySpan<byte> message, SessionPrincipal principal)
    {
        LastPrincipal = principal;
        var applied = Interlocked.Increment(ref _applied);
        if (applied == SignalAfter)
        {
            AppliedSignal?.TrySetResult();
        }

        if (Fault is { } fault)
        {
            return RecordApplyResult.Fault(fault);
        }

        if (InBand is { } inBand)
        {
            return RecordApplyResult.InBand(inBand);
        }

        if (!TryPatch(message, out var title, out var votes, out var delete))
        {
            return RecordApplyResult.Fault(ProblemCodes.InvalidData);
        }

        lock (_gate)
        {
            // A record that ceased to exist before this apply ends the stream (OT-SES-704).
            if (!_boards.TryGetValue(id, out var board) || delete)
            {
                _boards.Remove(id);
                return RecordApplyResult.Gone(Deleted(id));
            }

            var nextTitle = title ?? board.Title;
            var nextVotes = votes ?? board.Votes;
            _boards[id] = (nextTitle, nextVotes);
            return RecordApplyResult.Snapshot(Encode(id, nextTitle, nextVotes));
        }
    }

    public bool MayRead(Guid id, SessionPrincipal principal)
    {
        _ = principal;
        lock (_gate)
        {
            return _boards.ContainsKey(id);
        }
    }

    private static byte[] Encode(Guid id, string title, int votes)
    {
        var buffer = new ArrayBufferWriter<byte>();
        var reason = ProtocolCodec.WriteBoard(
            SessionCodecKind.MessagePack,
            buffer,
            id,
            title,
            votes
        );
        if (reason != WireReason.None)
        {
            throw new InvalidOperationException($"The board did not encode: {reason}.");
        }

        return buffer.WrittenSpan.ToArray();
    }

    /// <summary>The <c>boardDeleted</c> case of the response union.</summary>
    internal static byte[] Deleted(Guid id)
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
