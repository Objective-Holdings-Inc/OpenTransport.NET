// Copyright (c) 2026 Objective Holdings Inc.
// SPDX-License-Identifier: LicenseRef-Objective-Holdings-SAL-1.0
// Source-available, not open source. Use is subject to LICENSE.md in the repository root.
using System;
using OpenTransport.Serialization.Tests;
using TUnit.Core;

namespace OpenTransport.Server.Generator.Tests;

internal sealed class HubGroupEmissionTests
{
    [Test]
    public void PushHubEmitsTypedGroupExtensionsDescriptorDiRegistrationsAndScopeBinding()
    {
        const string source = """
            namespace Demo;

            [DataContract]
            public sealed record AlertNotice
            {
                [DataMember]
                public required int Code { get; init; }
            }

            [OpenTransportService("alerts", "v1", "alerts/session", Roles = ["User"])]
            public sealed class AlertsService
            {
            }

            [OpenTransportHub(typeof(AlertsService), "desk", "desk")]
            public sealed partial class DeskHub
            {
                [OpenTransportPush("Alert", "alert")]
                public partial ValueTask<ClientPushResult> AlertAsync(AlertNotice payload, CancellationToken cancellationToken);
            }
            """;

        var run = ServerHarness.GenerateCatalog(source);
        Expect.That(
            run.GeneratorDiagnostics.Length == 0,
            string.Join("\n", run.GeneratorDiagnostics)
        );
        Expect.That(run.CompileProblems.Count == 0, string.Join("\n", run.CompileProblems));

        var bindings = run.Files["AlertsBindings.g.cs"];
        Expect.That(
            bindings.Contains(
                "public static global::System.Threading.Tasks.ValueTask AlertAsync(this global::OpenTransport.Session.IClientProxy<global::Demo.DeskHub> clients, global::Demo.AlertNotice value, global::System.Threading.CancellationToken cancellationToken = default)",
                StringComparison.Ordinal
            ),
            "typed group extension method emitted"
        );
        Expect.That(
            bindings.Contains(
                "IOpenTransportHubGroupDescriptor<global::Demo.DeskHub>",
                StringComparison.Ordinal
            ),
            "group descriptor emitted"
        );
        Expect.That(
            bindings.Contains(
                "delivery.Deliver<global::Demo.AlertNotice>(",
                StringComparison.Ordinal
            ),
            "descriptor calls generic Deliver"
        );
        Expect.That(
            bindings.Contains(
                "TryAddSingleton<global::OpenTransport.Session.IOpenTransportBackplane>",
                StringComparison.Ordinal
            )
                && bindings.Contains(
                    "TryAddSingleton<global::OpenTransport.Session.IHubContext<global::Demo.DeskHub>>",
                    StringComparison.Ordinal
                )
                && bindings.Contains(
                    "TryAddScoped<global::OpenTransport.Session.IGroupManager<global::Demo.DeskHub>>",
                    StringComparison.Ordinal
                ),
            "DI registrations emitted with TryAdd"
        );
        Expect.That(
            bindings.Contains("BindSession(otServer);", StringComparison.Ordinal),
            "DI scope binds GroupManager to SessionServer"
        );
    }

    [Test]
    public void MultiplePushHubsWithSamePushNameAndSharedPayloadTypeCompileCleanly()
    {
        const string source = """
            namespace Demo;

            [DataContract]
            public sealed record Notice
            {
                [DataMember]
                public required string Text { get; init; }
            }

            [OpenTransportService("comms", "v1", "comms/session", Roles = ["User"])]
            public sealed class CommsService
            {
            }

            [OpenTransportHub(typeof(CommsService), "chat", "chat")]
            public sealed partial class ChatHub
            {
                [OpenTransportPush("Alert", "alert")]
                public partial ValueTask<ClientPushResult> AlertAsync(Notice payload, CancellationToken cancellationToken);

                [OpenTransportPush("Remind", "remind")]
                public partial ValueTask<ClientPushResult> RemindAsync(Notice payload, CancellationToken cancellationToken);
            }

            [OpenTransportHub(typeof(CommsService), "news", "news")]
            public sealed partial class NewsHub
            {
                [OpenTransportPush("Alert", "alert")]
                public partial ValueTask<ClientPushResult> AlertAsync(Notice payload, CancellationToken cancellationToken);
            }
            """;

        var run = ServerHarness.GenerateCatalog(source);
        Expect.That(
            run.GeneratorDiagnostics.Length == 0,
            string.Join("\n", run.GeneratorDiagnostics)
        );
        Expect.That(run.CompileProblems.Count == 0, string.Join("\n", run.CompileProblems));

        var bindings = run.Files["CommsBindings.g.cs"];
        Expect.That(
            bindings.Contains("IClientProxy<global::Demo.ChatHub>", StringComparison.Ordinal)
                && bindings.Contains(
                    "IClientProxy<global::Demo.NewsHub>",
                    StringComparison.Ordinal
                ),
            "both hubs emit distinct typed group extensions"
        );
    }
}
