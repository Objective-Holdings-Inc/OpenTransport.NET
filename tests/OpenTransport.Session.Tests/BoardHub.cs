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

    internal byte[]? InBand { get; set; }

    internal int SignalAfter { get; set; }

    internal TaskCompletionSource? AppliedSignal { get; set; }

    /// <summary>Tests observe that <see cref="OpenAsync"/> is waiting. Production leaves it null.</summary>
    internal TaskCompletionSource? OpenEntered { get; set; }

    /// <summary>Tests hold <see cref="OpenAsync"/> until the call token cancels or the gate opens.</summary>
    internal TaskCompletionSource? OpenGate { get; set; }

    /// <summary>Tests observe that a refresh re-judge has entered <see cref="MayRead"/>.</summary>
    internal TaskCompletionSource? MayReadEntered { get; set; }

    /// <summary>Tests hold <see cref="MayRead"/> until this completes. The wait ignores cancellation.</summary>
    internal TaskCompletionSource? MayReadGate { get; set; }

    internal SessionPrincipal? LastPrincipal { get; private set; }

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
        _ = principal;
        _ = codec;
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

            return RecordOpenResult.Opened(CreatedId, EncodeBoard(CreatedId, "", 0));
        }

        string title;
        int votes;
        lock (_gate)
        {
            if (!_boards.TryGetValue(id.Value, out var board))
            {
                return RecordOpenResult.NotFound();
            }

            title = board.Title;
            votes = board.Votes;
        }

        return RecordOpenResult.Opened(id.Value, EncodeBoard(id.Value, title, votes));
    }

    public ValueTask<RecordApplyResult> ApplyAsync(
        Guid id,
        ReadOnlyMemory<byte> message,
        SessionPrincipal principal,
        SessionCodecKind codec,
        CancellationToken cancellationToken
    )
    {
        _ = cancellationToken;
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

        if (inBand is not null)
        {
            return new ValueTask<RecordApplyResult>(RecordApplyResult.InBand(inBand));
        }

        if (_codec != SessionCodecKind.MessagePack)
        {
            return new ValueTask<RecordApplyResult>(
                RecordApplyResult.Fault(ProblemCodes.InvalidData)
            );
        }

        if (!TryPatch(message.Span, out var title, out var votes, out var delete))
        {
            return new ValueTask<RecordApplyResult>(
                RecordApplyResult.Fault(ProblemCodes.InvalidData)
            );
        }

        lock (_gate)
        {
            if (!_boards.TryGetValue(id, out var board))
            {
                return new ValueTask<RecordApplyResult>(
                    RecordApplyResult.Fault(ProblemCodes.RecordNotFound)
                );
            }

            if (delete)
            {
                _boards.Remove(id);
                return new ValueTask<RecordApplyResult>(RecordApplyResult.Gone(EncodeDeleted(id)));
            }

            var nextTitle = title ?? board.Title;
            var nextVotes = votes ?? board.Votes;
            _boards[id] = (nextTitle, nextVotes);
            return new ValueTask<RecordApplyResult>(
                RecordApplyResult.Snapshot(EncodeBoard(id, nextTitle, nextVotes))
            );
        }
    }

    public bool MayRead(Guid id, SessionPrincipal principal)
    {
        _ = principal;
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
