// Copyright (c) 2026 Objective Holdings Inc.
// SPDX-License-Identifier: LicenseRef-Objective-Holdings-SAL-1.0
// Source-available, not open source. Use is subject to LICENSE.md in the repository root.
using System;
using System.Buffers;
using OpenTransport.Serialization;

namespace OpenTransport.Session;

/// <summary>Encodes and decodes server-to-server hub group backplane envelopes in MessagePack.</summary>
internal static class BackplaneCodec
{
    internal const string HUB_CHANNEL_PREFIX = "hub:";

    /// <summary>
    /// Builds an unambiguous backplane channel name scoped to both <paramref name="hubType"/> and
    /// <paramref name="hubKey"/> so two catalogs sharing a backplane and route key never collide.
    /// </summary>
    internal static string HubChannel(Type hubType, string hubKey)
    {
        var typeName = hubType.FullName ?? hubType.Name;
        return $"{HUB_CHANNEL_PREFIX}{typeName.Length}:{typeName}:{hubKey}";
    }

    internal static WireReason WritePushEnvelope(
        IBufferWriter<byte> output,
        string groupName,
        string operationKey,
        ReadOnlySpan<byte> messagePackValue
    )
    {
        var writer = new MessagePackWriter(output);
        var reason = writer.WriteObjectBegin(ProtocolShapes.BackplanePush);
        if (reason != WireReason.None)
        {
            return reason;
        }

        reason = writer.WriteString(groupName);
        if (reason != WireReason.None)
        {
            return reason;
        }

        reason = writer.WriteString(operationKey);
        if (reason != WireReason.None)
        {
            return reason;
        }

        writer.WriteBytes(messagePackValue);
        writer.EndContainer();
        return WireReason.None;
    }

    internal static bool TryReadPushEnvelope(
        ReadOnlySpan<byte> input,
        out string groupName,
        out string operationKey,
        out ReadOnlySpan<byte> messagePackValue
    )
    {
        groupName = string.Empty;
        operationKey = string.Empty;
        messagePackValue = default;

        var reader = new MessagePackReader(input);
        if (reader.ReadObjectBegin(ProtocolShapes.BackplanePush) != WireReason.None)
        {
            return false;
        }

        if (
            ProtocolText.ReadString(ref reader, out var parsedGroup) != WireReason.None
            || string.IsNullOrEmpty(parsedGroup)
        )
        {
            return false;
        }

        if (
            ProtocolText.ReadString(ref reader, out var parsedOperation) != WireReason.None
            || string.IsNullOrEmpty(parsedOperation)
        )
        {
            return false;
        }

        if (reader.ReadBytes(out var value) != WireReason.None)
        {
            return false;
        }

        reader.EndContainer();
        if (reader.Finish() != WireReason.None)
        {
            return false;
        }

        groupName = parsedGroup;
        operationKey = parsedOperation;
        messagePackValue = value;
        return true;
    }
}
