using System;
using System.Buffers;
using System.Collections.Generic;
using OpenTransport.Serialization;

namespace OpenTransport.Session;

public static partial class ProtocolCodec
{
    /// <summary>Writes an <see cref="Open"/>.</summary>
    public static WireReason WriteOpen(
        SessionCodecKind codec,
        IBufferWriter<byte> output,
        Open value
    )
    {
        ArgumentNullException.ThrowIfNull(output);
        ArgumentNullException.ThrowIfNull(value);
        var parameterShape = ParameterShape(value.Parameters);
        if (codec == SessionCodecKind.MessagePack)
        {
            var writer = new MessagePackWriter(output);
            var reason = writer.WriteObjectBegin(ProtocolShapes.Open);
            if (reason != WireReason.None)
            {
                return reason;
            }

            reason = writer.WriteString(value.Operation);
            if (reason != WireReason.None)
            {
                return reason;
            }

            reason = writer.WriteObjectBegin(parameterShape);
            if (reason != WireReason.None)
            {
                return reason;
            }

            foreach (var parameter in value.Parameters)
            {
                reason = WriteSlot(ref writer, parameter.Value);
                if (reason != WireReason.None)
                {
                    return reason;
                }
            }

            writer.EndContainer();
            writer.EndContainer();
            return WireReason.None;
        }

        var json = new JsonWriter(output);
        var start = json.WriteObjectStart();
        if (start != WireReason.None)
        {
            return start;
        }

        json.WriteMemberName(ProtocolShapes.Open, 0);
        start = json.WriteString(value.Operation);
        if (start != WireReason.None)
        {
            return start;
        }

        json.WriteMemberName(ProtocolShapes.Open, 1);
        start = json.WriteObjectStart();
        if (start != WireReason.None)
        {
            return start;
        }

        for (var i = 0; i < value.Parameters.Count; i++)
        {
            json.WriteMemberName(parameterShape, i);
            start = WriteSlot(ref json, value.Parameters[i].Value);
            if (start != WireReason.None)
            {
                return start;
            }
        }

        json.WriteObjectEnd();
        json.WriteObjectEnd();
        return WireReason.None;
    }

    /// <summary>Reads an <see cref="Open"/> using <paramref name="catalog"/> for the parameter types (OT-SES-110).</summary>
    public static WireReason ReadOpen(
        SessionCodecKind codec,
        ReadOnlySpan<byte> payload,
        IOperationCatalog catalog,
        out Open? value
    )
    {
        ArgumentNullException.ThrowIfNull(catalog);
        value = null;
        if (codec == SessionCodecKind.MessagePack)
        {
            var reader = new MessagePackReader(payload);
            var reason = reader.ReadObjectBegin(ProtocolShapes.Open);
            if (reason != WireReason.None)
            {
                return reason;
            }

            reason = ProtocolText.ReadString(ref reader, out var operation);
            if (reason != WireReason.None)
            {
                return reason;
            }

            if (!catalog.TryGet(operation!, out var descriptor) || descriptor is null)
            {
                return WireReason.UnknownMember;
            }

            var shape = ParameterShape(descriptor.Parameters);
            reason = reader.ReadObjectBegin(shape);
            if (reason != WireReason.None)
            {
                return reason;
            }

            var parameters = new OpenParameter[descriptor.Parameters.Count];
            for (var i = 0; i < descriptor.Parameters.Count; i++)
            {
                reason = ReadSlot(ref reader, descriptor.Parameters[i].Kind, out var slot);
                if (reason != WireReason.None)
                {
                    return reason;
                }

                parameters[i] = new OpenParameter(descriptor.Parameters[i].Name, slot!);
            }

            reader.EndContainer();
            reader.EndContainer();
            reason = reader.Finish();
            if (reason != WireReason.None)
            {
                return reason;
            }

            value = new Open(operation!, parameters);
            return WireReason.None;
        }

        var json = new JsonReader(payload);
        var begin = json.ReadObjectBegin();
        if (begin != WireReason.None)
        {
            return begin;
        }

        begin = json.ReadMemberName(ProtocolShapes.Open, 0);
        if (begin != WireReason.None)
        {
            return begin;
        }

        begin = ProtocolText.ReadString(ref json, out var jsonOperation);
        if (begin != WireReason.None)
        {
            return begin;
        }

        if (!catalog.TryGet(jsonOperation!, out var jsonDescriptor) || jsonDescriptor is null)
        {
            return WireReason.UnknownMember;
        }

        var jsonShape = ParameterShape(jsonDescriptor.Parameters);
        begin = json.ReadMemberName(ProtocolShapes.Open, 1);
        if (begin != WireReason.None)
        {
            return begin;
        }

        begin = json.ReadObjectBegin();
        if (begin != WireReason.None)
        {
            return begin;
        }

        var jsonParameters = new OpenParameter[jsonDescriptor.Parameters.Count];
        for (var i = 0; i < jsonDescriptor.Parameters.Count; i++)
        {
            if (jsonShape.Count > 0)
            {
                begin = json.ReadMemberName(jsonShape, i);
                if (begin != WireReason.None)
                {
                    return begin;
                }
            }

            begin = ReadSlot(ref json, jsonDescriptor.Parameters[i].Kind, out var slot);
            if (begin != WireReason.None)
            {
                return begin;
            }

            jsonParameters[i] = new OpenParameter(jsonDescriptor.Parameters[i].Name, slot!);
        }

        begin = json.ReadObjectEnd(jsonShape);
        if (begin != WireReason.None)
        {
            return begin;
        }

        begin = json.ReadObjectEnd(ProtocolShapes.Open);
        if (begin != WireReason.None)
        {
            return begin;
        }

        begin = json.Finish();
        if (begin != WireReason.None)
        {
            return begin;
        }

        value = new Open(jsonOperation!, jsonParameters);
        return WireReason.None;
    }

    /// <summary>Writes a <c>PUSH</c> of a <c>Tick</c> value (the session catalog's notify payload).</summary>
    public static WireReason WritePushTick(
        SessionCodecKind codec,
        IBufferWriter<byte> output,
        string operation,
        long count
    )
    {
        ArgumentNullException.ThrowIfNull(output);
        ArgumentNullException.ThrowIfNull(operation);
        if (codec == SessionCodecKind.MessagePack)
        {
            var writer = new MessagePackWriter(output);
            var reason = writer.WriteObjectBegin(ProtocolShapes.Push);
            if (reason != WireReason.None)
            {
                return reason;
            }

            reason = writer.WriteString(operation);
            if (reason != WireReason.None)
            {
                return reason;
            }

            reason = writer.WriteObjectBegin(ProtocolShapes.Tick);
            if (reason != WireReason.None)
            {
                return reason;
            }

            writer.WriteInt64(count);
            writer.EndContainer();
            writer.EndContainer();
            return WireReason.None;
        }

        var json = new JsonWriter(output);
        var start = json.WriteObjectStart();
        if (start != WireReason.None)
        {
            return start;
        }

        json.WriteMemberName(ProtocolShapes.Push, 0);
        start = json.WriteString(operation);
        if (start != WireReason.None)
        {
            return start;
        }

        json.WriteMemberName(ProtocolShapes.Push, 1);
        start = json.WriteObjectStart();
        if (start != WireReason.None)
        {
            return start;
        }

        json.WriteMemberName(ProtocolShapes.Tick, 0);
        json.WriteInt64(count);
        json.WriteObjectEnd();
        json.WriteObjectEnd();
        return WireReason.None;
    }

    /// <summary>Writes an Item MESSAGE payload (id, text).</summary>
    public static WireReason WriteItem(
        SessionCodecKind codec,
        IBufferWriter<byte> output,
        Guid id,
        string text
    )
    {
        ArgumentNullException.ThrowIfNull(output);
        ArgumentNullException.ThrowIfNull(text);
        if (codec == SessionCodecKind.MessagePack)
        {
            var writer = new MessagePackWriter(output);
            var reason = writer.WriteObjectBegin(ProtocolShapes.Item);
            if (reason != WireReason.None)
            {
                return reason;
            }

            writer.WriteUuid(id);
            reason = writer.WriteString(text);
            writer.EndContainer();
            return reason;
        }

        var json = new JsonWriter(output);
        var start = json.WriteObjectStart();
        if (start != WireReason.None)
        {
            return start;
        }

        json.WriteMemberName(ProtocolShapes.Item, 0);
        json.WriteUuid(id);
        json.WriteMemberName(ProtocolShapes.Item, 1);
        start = json.WriteString(text);
        json.WriteObjectEnd();
        return start;
    }

    /// <summary>Writes a BoardOutput <c>board</c> case (record MESSAGE golden).</summary>
    public static WireReason WriteBoard(
        SessionCodecKind codec,
        IBufferWriter<byte> output,
        Guid id,
        string title,
        int votes
    )
    {
        ArgumentNullException.ThrowIfNull(output);
        ArgumentNullException.ThrowIfNull(title);
        if (codec == SessionCodecKind.MessagePack)
        {
            var writer = new MessagePackWriter(output);
            var reason = writer.WriteUnionBegin(
                ProtocolShapes.BoardOutput,
                0,
                ProtocolShapes.Board
            );
            if (reason != WireReason.None)
            {
                return reason;
            }

            writer.WriteUuid(id);
            reason = writer.WriteString(title);
            if (reason != WireReason.None)
            {
                return reason;
            }

            writer.WriteInt32(votes);
            writer.EndContainer();
            return WireReason.None;
        }

        var json = new JsonWriter(output);
        var start = json.WriteUnionBegin(ProtocolShapes.BoardOutput, 0);
        if (start != WireReason.None)
        {
            return start;
        }

        json.WriteMemberName(ProtocolShapes.Board, 0);
        json.WriteUuid(id);
        json.WriteMemberName(ProtocolShapes.Board, 1);
        start = json.WriteString(title);
        if (start != WireReason.None)
        {
            return start;
        }

        json.WriteMemberName(ProtocolShapes.Board, 2);
        json.WriteInt32(votes);
        json.WriteObjectEnd();
        return WireReason.None;
    }

    /// <summary>Writes a BoardInput <c>boardPatch</c> case.</summary>
    public static WireReason WriteBoardPatch(
        SessionCodecKind codec,
        IBufferWriter<byte> output,
        string? title,
        int? votes
    )
    {
        ArgumentNullException.ThrowIfNull(output);
        if (codec == SessionCodecKind.MessagePack)
        {
            var writer = new MessagePackWriter(output);
            var reason = writer.WriteUnionBegin(
                ProtocolShapes.BoardInput,
                1,
                ProtocolShapes.BoardPatch
            );
            if (reason != WireReason.None)
            {
                return reason;
            }

            if (title is null)
            {
                writer.WriteNull();
            }
            else
            {
                reason = writer.WriteString(title);
                if (reason != WireReason.None)
                {
                    return reason;
                }
            }

            if (votes is null)
            {
                writer.WriteNull();
            }
            else
            {
                writer.WriteInt32(votes.Value);
            }

            writer.EndContainer();
            return WireReason.None;
        }

        var json = new JsonWriter(output);
        var start = json.WriteUnionBegin(ProtocolShapes.BoardInput, 1);
        if (start != WireReason.None)
        {
            return start;
        }

        json.WriteMemberName(ProtocolShapes.BoardPatch, 0);
        if (title is null)
        {
            json.WriteNull();
        }
        else
        {
            start = json.WriteString(title);
            if (start != WireReason.None)
            {
                return start;
            }
        }

        json.WriteMemberName(ProtocolShapes.BoardPatch, 1);
        if (votes is null)
        {
            json.WriteNull();
        }
        else
        {
            json.WriteInt32(votes.Value);
        }

        json.WriteObjectEnd();
        return WireReason.None;
    }

    /// <summary>Writes a <c>Tick</c> MESSAGE payload.</summary>
    public static WireReason WriteTick(
        SessionCodecKind codec,
        IBufferWriter<byte> output,
        long count
    )
    {
        ArgumentNullException.ThrowIfNull(output);
        if (codec == SessionCodecKind.MessagePack)
        {
            var writer = new MessagePackWriter(output);
            var reason = writer.WriteObjectBegin(ProtocolShapes.Tick);
            if (reason != WireReason.None)
            {
                return reason;
            }

            writer.WriteInt64(count);
            writer.EndContainer();
            return WireReason.None;
        }

        var json = new JsonWriter(output);
        var start = json.WriteObjectStart();
        if (start != WireReason.None)
        {
            return start;
        }

        json.WriteMemberName(ProtocolShapes.Tick, 0);
        json.WriteInt64(count);
        json.WriteObjectEnd();
        return WireReason.None;
    }

    /// <summary>Writes an empty object MESSAGE payload.</summary>
    public static WireReason WriteEmpty(SessionCodecKind codec, IBufferWriter<byte> output)
    {
        ArgumentNullException.ThrowIfNull(output);
        if (codec == SessionCodecKind.MessagePack)
        {
            var writer = new MessagePackWriter(output);
            var reason = writer.WriteObjectBegin(ProtocolShapes.Empty);
            writer.EndContainer();
            return reason;
        }

        var json = new JsonWriter(output);
        var start = json.WriteObjectStart();
        json.WriteObjectEnd();
        return start;
    }

    private static ObjectShape ParameterShape(IReadOnlyList<OpenParameter> parameters)
    {
        if (parameters.Count == 0)
        {
            return ProtocolShapes.Empty;
        }

        var names = new string[parameters.Count];
        for (var i = 0; i < parameters.Count; i++)
        {
            names[i] = parameters[i].Name;
        }

        return new ObjectShape(names);
    }

    private static ObjectShape ParameterShape(IReadOnlyList<ParameterSlot> slots)
    {
        if (slots.Count == 0)
        {
            return ProtocolShapes.Empty;
        }

        var names = new string[slots.Count];
        for (var i = 0; i < slots.Count; i++)
        {
            names[i] = slots[i].Name;
        }

        return new ObjectShape(names);
    }

    private static WireReason WriteSlot(ref MessagePackWriter writer, SlotValue value)
    {
        switch (value)
        {
            case SlotValue.NullValue:
                writer.WriteNull();
                return WireReason.None;
            case SlotValue.UuidValue uuid:
                writer.WriteUuid(uuid.Value);
                return WireReason.None;
            case SlotValue.Int32Value number:
                writer.WriteInt32(number.Value);
                return WireReason.None;
            case SlotValue.DateValue date:
                writer.WriteDate(date.Value);
                return WireReason.None;
            case SlotValue.StringValue text:
                return writer.WriteString(text.Value);
            default:
                return WireReason.WrongType;
        }
    }

    private static WireReason WriteSlot(ref JsonWriter writer, SlotValue value)
    {
        switch (value)
        {
            case SlotValue.NullValue:
                writer.WriteNull();
                return WireReason.None;
            case SlotValue.UuidValue uuid:
                writer.WriteUuid(uuid.Value);
                return WireReason.None;
            case SlotValue.Int32Value number:
                writer.WriteInt32(number.Value);
                return WireReason.None;
            case SlotValue.DateValue date:
                writer.WriteDate(date.Value);
                return WireReason.None;
            case SlotValue.StringValue text:
                return writer.WriteString(text.Value);
            default:
                return WireReason.WrongType;
        }
    }

    private static WireReason ReadSlot(
        ref MessagePackReader reader,
        SlotKind kind,
        out SlotValue? value
    )
    {
        value = null;
        switch (kind)
        {
            case SlotKind.NullableUuid:
            {
                var reason = reader.ReadNullable(out var isNull);
                if (reason != WireReason.None)
                {
                    return reason;
                }

                if (isNull)
                {
                    value = SlotValue.NullValue.Instance;
                    return WireReason.None;
                }

                reason = reader.ReadUuid(out var uuid);
                if (reason != WireReason.None)
                {
                    return reason;
                }

                value = new SlotValue.UuidValue(uuid);
                return WireReason.None;
            }
            case SlotKind.Uuid:
            {
                var reason = reader.ReadUuid(out var uuid);
                if (reason != WireReason.None)
                {
                    return reason;
                }

                value = new SlotValue.UuidValue(uuid);
                return WireReason.None;
            }
            case SlotKind.Int32:
            {
                var reason = reader.ReadInt32(out var number);
                if (reason != WireReason.None)
                {
                    return reason;
                }

                value = new SlotValue.Int32Value(number);
                return WireReason.None;
            }
            case SlotKind.Date:
            {
                var reason = reader.ReadDate(out var date);
                if (reason != WireReason.None)
                {
                    return reason;
                }

                value = new SlotValue.DateValue(date);
                return WireReason.None;
            }
            case SlotKind.String:
            {
                var reason = ProtocolText.ReadString(ref reader, out var text);
                if (reason != WireReason.None)
                {
                    return reason;
                }

                value = new SlotValue.StringValue(text!);
                return WireReason.None;
            }
            default:
                return WireReason.WrongType;
        }
    }

    private static WireReason ReadSlot(ref JsonReader reader, SlotKind kind, out SlotValue? value)
    {
        value = null;
        switch (kind)
        {
            case SlotKind.NullableUuid:
            {
                var reason = reader.ReadNullable(out var isNull);
                if (reason != WireReason.None)
                {
                    return reason;
                }

                if (isNull)
                {
                    value = SlotValue.NullValue.Instance;
                    return WireReason.None;
                }

                reason = reader.ReadUuid(out var uuid);
                if (reason != WireReason.None)
                {
                    return reason;
                }

                value = new SlotValue.UuidValue(uuid);
                return WireReason.None;
            }
            case SlotKind.Uuid:
            {
                var reason = reader.ReadUuid(out var uuid);
                if (reason != WireReason.None)
                {
                    return reason;
                }

                value = new SlotValue.UuidValue(uuid);
                return WireReason.None;
            }
            case SlotKind.Int32:
            {
                var reason = reader.ReadInt32(out var number);
                if (reason != WireReason.None)
                {
                    return reason;
                }

                value = new SlotValue.Int32Value(number);
                return WireReason.None;
            }
            case SlotKind.Date:
            {
                var reason = reader.ReadDate(out var date);
                if (reason != WireReason.None)
                {
                    return reason;
                }

                value = new SlotValue.DateValue(date);
                return WireReason.None;
            }
            case SlotKind.String:
            {
                var reason = ProtocolText.ReadString(ref reader, out var text);
                if (reason != WireReason.None)
                {
                    return reason;
                }

                value = new SlotValue.StringValue(text!);
                return WireReason.None;
            }
            default:
                return WireReason.WrongType;
        }
    }
}
