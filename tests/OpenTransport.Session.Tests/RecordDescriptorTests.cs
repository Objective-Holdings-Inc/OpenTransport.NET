using System;
using TUnit.Core;

namespace OpenTransport.Session.Tests;

/// <summary>
/// spec/session.md section 9: the <c>Open</c> of a record hub takes the id of the record, a nullable uuid, and nothing else,
/// so the descriptor refuses any other parameters and the server never has to judge the kind of that parameter (OT-SES-341).
/// </summary>
internal sealed class RecordDescriptorTests
{
    [Test]
    public void ARecordOpenWithTheIdOfTheRecordIsAccepted()
    {
        var descriptor = new OperationDescriptor(
            "v1/boards/open/{id}",
            CallShape.Duplex,
            [new ParameterSlot("id", SlotKind.NullableUuid)],
            ["member"],
            "v1/boards",
            recordHub: true
        );
        Expect.That(descriptor.IsRecordHub, "not a record hub");
    }

    [Test]
    public void ARecordOpenWithAnotherKindOfSlotOrAnotherNumberOfSlotsIsRefused()
    {
        Expect.Throws<ArgumentException>(() =>
            _ = new OperationDescriptor(
                "v1/boards/open/{id}",
                CallShape.Duplex,
                [new ParameterSlot("id", SlotKind.Int32)],
                ["member"],
                "v1/boards",
                recordHub: true
            )
        );
        Expect.Throws<ArgumentException>(() =>
            _ = new OperationDescriptor(
                "v1/boards/open/{id}",
                CallShape.Duplex,
                [new ParameterSlot("id", SlotKind.Uuid)],
                ["member"],
                "v1/boards",
                recordHub: true
            )
        );
        Expect.Throws<ArgumentException>(() =>
            _ = new OperationDescriptor(
                "v1/boards/open",
                CallShape.Duplex,
                [],
                ["member"],
                "v1/boards",
                recordHub: true
            )
        );
        Expect.Throws<ArgumentException>(() =>
            _ = new OperationDescriptor(
                "v1/boards/open/{id}/{other}",
                CallShape.Duplex,
                [
                    new ParameterSlot("id", SlotKind.NullableUuid),
                    new ParameterSlot("other", SlotKind.NullableUuid),
                ],
                ["member"],
                "v1/boards",
                recordHub: true
            )
        );
    }
}
