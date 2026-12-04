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

    internal SessionPrincipal? LastPrincipal { get; private set; }

    public string OperationKey => Key;

    internal void Seed(Guid id, string title, int votes)
    {
        lock (_gate)
        {
            _boards[id] = (title, votes);
        }
    }

    public ValueTask<RecordOpenResult> OpenAsync(
        Guid? id,
        SessionPrincipal principal,
        SessionCodecKind codec,
        CancellationToken cancellationToken
    )
    {
        _ = principal;
        _ = codec;
        _ = cancellationToken;
        if (id is null)
        {
            return new ValueTask<RecordOpenResult>(RecordOpenResult.NotFound());
        }

        string title;
        int votes;
        lock (_gate)
        {
            if (!_boards.TryGetValue(id.Value, out var board))
            {
                return new ValueTask<RecordOpenResult>(RecordOpenResult.NotFound());
            }

            title = board.Title;
            votes = board.Votes;
        }

        return new ValueTask<RecordOpenResult>(
            RecordOpenResult.Opened(id.Value, Encode(id.Value, title, votes))
        );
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
        var applied = Interlocked.Increment(ref _applied);
        if (applied == SignalAfter)
        {
            AppliedSignal?.TrySetResult();
        }

        if (InBand is not null)
        {
            return new ValueTask<RecordApplyResult>(RecordApplyResult.InBand(InBand));
        }

        if (!TryPatch(message.Span, out var title, out var votes))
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

            var nextTitle = title ?? board.Title;
            var nextVotes = votes ?? board.Votes;
            _boards[id] = (nextTitle, nextVotes);
            return new ValueTask<RecordApplyResult>(
                RecordApplyResult.Snapshot(Encode(id, nextTitle, nextVotes))
            );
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

    private static bool TryPatch(ReadOnlySpan<byte> message, out string? title, out int? votes)
    {
        title = null;
        votes = null;
        var reader = new MessagePackReader(message);
        var reason = reader.ReadUnionBegin(
            ProtocolShapes.BoardInput,
            [ProtocolShapes.Empty, ProtocolShapes.BoardPatch],
            out var index
        );
        if (reason != WireReason.None || index != 1)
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
