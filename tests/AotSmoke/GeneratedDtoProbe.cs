// Copyright (c) 2026 Objective Holdings Inc.
// SPDX-License-Identifier: LicenseRef-Objective-Holdings-SAL-1.0
// Source-available, not open source. Use is subject to LICENSE.md in the repository root.
using System;
using System.Buffers;
using System.Collections.Generic;
using System.Globalization;
using System.Numerics;
using System.Text;
using OpenTransport.AotSmoke.Dtos;
using OpenTransport.AotSmoke.Dtos.Security;
using OpenTransport.Serialization;
using OpenTransport.Serialization.Generated;

namespace OpenTransport.AotSmoke;

/// <summary>
/// The contract types that opentransport-gen wrote from <c>dto.catalog.json</c>, with the codecs the S2 generator wrote for
/// them, run in the published binary: a round trip on both wires, the item-wise equality of the generated records, a union,
/// a generic and a 64-bit-safe enum. No reflection: the generated code is typed all the way.
/// </summary>
internal static class GeneratedDtoProbe
{
    private static readonly Guid _id = new("00000000-0000-4000-8000-00000000000a");
    private static readonly Guid _file = new("00000000-0000-4000-8000-00000000000f");

    internal static void Run(Action<string, bool> check)
    {
        var mail = NewMail();
        var json = new ArrayBufferWriter<byte>();
        var packed = new ArrayBufferWriter<byte>();
        check("generated dto write json", MailCodec.Json.Write(mail, json) == WireReason.None);
        check(
            "generated dto write messagepack",
            MailCodec.MessagePack.Write(mail, packed) == WireReason.None
        );
        check(
            "generated dto json text",
            Encoding.UTF8.GetString(json.WrittenSpan)
                == "{\"id\":\"00000000-0000-4000-8000-00000000000a\",\"attachments\":{\"00000000-0000-4000-8000-00000000000f\":\"AQID\"},\"body\":null,\"priority\":5,\"recipients\":[\"a\",\"b\"],\"sent\":\"2026-12-01T12:00:00.000000Z\",\"stats\":{\"items\":[1.50],\"total\":1}}"
        );
        check(
            "generated dto json read equals a separately built value",
            MailCodec.Json.Read(json.WrittenSpan, out var fromJson) == WireReason.None
                && mail.Equals(fromJson)
                && NewMail().Equals(fromJson)
                && fromJson!.GetHashCode() == NewMail().GetHashCode()
        );
        check(
            "generated dto messagepack read equals a separately built value",
            MailCodec.MessagePack.Read(packed.WrittenSpan, out var fromPacked) == WireReason.None
                && mail.Equals(fromPacked)
                && fromPacked!.GetHashCode() == mail.GetHashCode()
        );
        check(
            "generated dto differs when one list item differs",
            !mail.Equals(NewMail() with { Recipients = ["a", "c"] })
                && !mail.Equals(NewMail() with { Recipients = ["a"] })
        );
        check(
            "generated dto differs when one attachment byte differs",
            !mail.Equals(
                NewMail() with
                {
                    Attachments = new Dictionary<Guid, byte[]> { [_file] = [1, 2, 4] },
                }
            )
        );
        check(
            "generated dto read is read-only",
            fromJson!.Recipients is not List<string>
                && ((IList<string>)fromJson.Recipients).IsReadOnly
        );

        IList<string> recipients = (IList<string>)fromJson.Recipients;
        var refused = false;
        try
        {
            recipients.Add("x");
        }
        catch (NotSupportedException)
        {
            refused = true;
        }

        check("generated dto read refuses Add", refused);

        var reaction = new Comment { Author = _id, Text = "hi" };
        var reactionBytes = new ArrayBufferWriter<byte>();
        check(
            "generated union write",
            ReactionCodec.Json.Write(reaction, reactionBytes) == WireReason.None
                && Encoding.UTF8.GetString(reactionBytes.WrittenSpan)
                    == "{\"$type\":\"comment\",\"author\":\"00000000-0000-4000-8000-00000000000a\",\"text\":\"hi\"}"
        );
        check(
            "generated union read",
            ReactionCodec.Json.Read(reactionBytes.WrittenSpan, out var back) == WireReason.None
                && back is Comment comment
                && comment == reaction
        );

        var access = new ArrayBufferWriter<byte>();
        check(
            "generated flags write",
            AccessCodec.MessagePack.Write(Access.Read | Access.Write, access) == WireReason.None
                && Convert.ToHexStringLower(access.WrittenSpan) == "03"
        );
    }

    private static Mail NewMail() =>
        new()
        {
            Id = _id,
            Attachments = new Dictionary<Guid, byte[]> { [_file] = [1, 2, 3] },
            Body = null,
            Priority = Priority.Urgent,
            Recipients = ["a", "b"],
            Sent = new DateTimeOffset(2026, 12, 1, 12, 0, 0, TimeSpan.Zero),
            Stats = new Batch<Decimal128>
            {
                Items = [Decimal128.Parse("1.50", CultureInfo.InvariantCulture)],
                Total = 1,
            },
        };
}
