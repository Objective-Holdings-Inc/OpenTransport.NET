// Copyright (c) 2026 Objective Holdings Inc.
// SPDX-License-Identifier: LicenseRef-Objective-Holdings-SAL-1.0
// Source-available, not open source. Use is subject to LICENSE.md in the repository root.
using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using OpenTransport.Session;
using OpenTransport.Session.AspNetCore;
using OpenTransport.Session.Rest.Tests;
using TUnit.Core;

namespace OpenTransport.Session.AspNetCore.Tests;

internal sealed class SubjectRevokerRegistrationTests
{
    [Test]
    public async Task AddOpenTransportSubjectRevocationRegistersAndStarts()
    {
        var services = new ServiceCollection();
        services.AddSingleton<IOpenTransportBackplane, InMemoryBackplane>();
        services.AddOpenTransportSubjectRevocation(static (_, _, _) => ValueTask.FromResult(false));
        await using var provider = services.BuildServiceProvider();
        var revoker = provider.GetRequiredService<SubjectRevoker>();
        Expect.That(
            ReferenceEquals(revoker, provider.GetRequiredService<ISubjectRevoker>()),
            "ISubjectRevoker resolves the same SubjectRevoker"
        );
        var hosted = provider
            .GetServices<IHostedService>()
            .OfType<SubjectRevokerHostedService>()
            .Single();
        await hosted.StartAsync(CancellationToken.None);
        await hosted.StopAsync(CancellationToken.None);
        // StopAsync is a no-op: the singleton remains usable until ServiceProvider disposal.
        await revoker.RevokeBySubjectAsync("after-stop", "iss");
    }

    [Test]
    public void NullCallbackRefusedInRegistration()
    {
        var services = new ServiceCollection();
        try
        {
            services.AddOpenTransportSubjectRevocation((SubjectRevocationCheck)null!);
            Expect.That(false, "null callback must throw");
        }
        catch (ArgumentNullException)
        {
            // expected
        }

        try
        {
            services.AddOpenTransportSubjectRevocation(_ => null!);
            var provider = services.BuildServiceProvider();
            _ = provider.GetRequiredService<SubjectRevoker>();
            Expect.That(false, "null factory result must throw");
        }
        catch (ArgumentNullException)
        {
            // expected
        }
    }
}
