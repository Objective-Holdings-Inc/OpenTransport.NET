// Copyright (c) 2026 Objective Holdings Inc.
// SPDX-License-Identifier: LicenseRef-Objective-Holdings-SAL-1.0
// Source-available, not open source. Use is subject to LICENSE.md in the repository root.
using System;
using System.Linq;
using OpenTransport.Serialization.Tests;
using TUnit.Core;

namespace OpenTransport.Serialization.Generator.Tests;

/// <summary>
/// <c>[ClientDefault]</c> changes no wire form (OT-CAT-110, OT-WIRE-551, 552): the generated codecs write the same bytes
/// with and without the marker, and a reader still requires the member.
/// </summary>
internal sealed class ClientDefaultWireTests
{
    private const string CONTRACTS = """
        [DataContract]
        public sealed record Marked
        {
            [DataMember, ClientDefault]
            public required int Level { get; init; } = 7;

            [DataMember, ClientDefault]
            public required string Literal { get; init; } = "say \"hi\" \\ $ {x} café";
        }

        [DataContract]
        public sealed record Plain
        {
            [DataMember]
            public required int Level { get; init; } = 7;

            [DataMember]
            public required string Literal { get; init; } = "say \"hi\" \\ $ {x} café";
        }
        """;

    [Test]
    public void TheSerializedBytesAreTheSameWithAndWithoutTheMarker()
    {
        var run = Harness.Generate(CONTRACTS);
        Expect.That(run.GeneratorDiagnostics.Length == 0, string.Join("\n", run.OtsIds));
        var assembly = run.Load();
        var json = Codecs.Utf8("{\"level\":7,\"literal\":\"say \\\"hi\\\" \\\\ $ {x} café\"}");
        var markedValue = Codecs.Read(assembly, "MarkedCodec", "Json", json);
        var plainValue = Codecs.Read(assembly, "PlainCodec", "Json", json);
        Expect.That(
            markedValue.Reason == WireReason.None && plainValue.Reason == WireReason.None,
            "read: marked " + markedValue.Reason.ToCode() + " plain " + plainValue.Reason.ToCode()
        );
        foreach (var wire in new[] { "Json", "MessagePack" })
        {
            var writtenMarked = Codecs.Write(assembly, "MarkedCodec", wire, markedValue.Value);
            var writtenPlain = Codecs.Write(assembly, "PlainCodec", wire, plainValue.Value);
            Expect.That(
                writtenMarked.Reason == WireReason.None && writtenPlain.Reason == WireReason.None,
                wire
                    + " write: marked "
                    + writtenMarked.Reason.ToCode()
                    + " plain "
                    + writtenPlain.Reason.ToCode()
            );
            Expect.That(
                writtenMarked.Bytes.SequenceEqual(writtenPlain.Bytes),
                wire
                    + " bytes differ: marked "
                    + Convert.ToHexString(writtenMarked.Bytes)
                    + " plain "
                    + Convert.ToHexString(writtenPlain.Bytes)
            );
        }
    }

    [Test]
    public void AReaderStillRequiresAMarkedMember()
    {
        var run = Harness.Generate(CONTRACTS);
        var assembly = run.Load();
        var (reason, value) = Codecs.Read(
            assembly,
            "MarkedCodec",
            "Json",
            Codecs.Utf8("{\"level\":7}")
        );
        Expect.That(reason == WireReason.MissingMember && value is null, reason.ToCode());
    }
}
