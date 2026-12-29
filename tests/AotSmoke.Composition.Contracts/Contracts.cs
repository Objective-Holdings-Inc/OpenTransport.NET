using System.Runtime.Serialization;
using OpenTransport.Session;

namespace Acme.Composition;

[DataContract]
public sealed record Ack
{
    [DataMember]
    public required string Message { get; init; }
}

[OpenTransportService("demo", "api", "demo/session", Roles = ["User"])]
public sealed class DemoService { }
