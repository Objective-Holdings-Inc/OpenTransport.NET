using System;
using System.Net;
using System.Threading;
using OpenTransport.Samples.Notes;
using TUnit.Core;

namespace OpenTransport.Session.WebTransport.Tests;

/// <summary>
/// Notes and the isolation test take a Uri. Missing injection fails closed. OT_BASE_ADDRESS
/// overrides OpenTransport:BaseAddress.
/// </summary>
[NotInParallel("ot-base-address")]
internal sealed class NotesAddressTests
{
    private static readonly Lock EnvironmentGate = new();

    [Test]
    public void Require_MissingAddressFailsClosed()
    {
        lock (EnvironmentGate)
        {
            var previous = Environment.GetEnvironmentVariable(NotesAddress.EnvironmentVariable);
            try
            {
                Environment.SetEnvironmentVariable(NotesAddress.EnvironmentVariable, null);
                InvalidOperationException? error = null;
                try
                {
                    _ = NotesAddress.Require(null);
                }
                catch (InvalidOperationException ex)
                {
                    error = ex;
                }

                Expect.That(error is not null, "missing injection connected with a default host");
                Expect.That(
                    error!.Message.Contains("OT_BASE_ADDRESS", StringComparison.Ordinal)
                        && error.Message.Contains(NotesAddress.ConfigKey, StringComparison.Ordinal),
                    error.Message
                );
            }
            finally
            {
                Environment.SetEnvironmentVariable(NotesAddress.EnvironmentVariable, previous);
            }
        }
    }

    [Test]
    public void Require_EnvironmentOverridesConfiguration()
    {
        lock (EnvironmentGate)
        {
            var previous = Environment.GetEnvironmentVariable(NotesAddress.EnvironmentVariable);
            try
            {
                Environment.SetEnvironmentVariable(
                    NotesAddress.EnvironmentVariable,
                    "https://session-env.example:9443/notes"
                );
                var fromEnvironment = NotesAddress.Require(
                    null,
                    configurationBaseAddress: "https://session-config.example:10443/notes"
                );
                Expect.That(
                    fromEnvironment == new Uri("https://session-env.example:9443/notes"),
                    fromEnvironment.ToString()
                );

                var explicitUri = new Uri("https://session-connect.example:11443/notes");
                var fromUri = NotesAddress.Require(
                    explicitUri,
                    configurationBaseAddress: "https://session-config.example:10443/notes"
                );
                Expect.That(fromUri == explicitUri, fromUri.ToString());
            }
            finally
            {
                Environment.SetEnvironmentVariable(NotesAddress.EnvironmentVariable, previous);
            }
        }
    }

    [Test]
    public void Require_ConfigurationIsUsedWhenEnvironmentIsMissing()
    {
        lock (EnvironmentGate)
        {
            var previous = Environment.GetEnvironmentVariable(NotesAddress.EnvironmentVariable);
            try
            {
                Environment.SetEnvironmentVariable(NotesAddress.EnvironmentVariable, null);
                var uri = NotesAddress.Require(
                    null,
                    configurationBaseAddress: "https://session-config.example:10443/notes"
                );
                Expect.That(
                    uri == new Uri("https://session-config.example:10443/notes"),
                    uri.ToString()
                );
            }
            finally
            {
                Environment.SetEnvironmentVariable(NotesAddress.EnvironmentVariable, previous);
            }
        }
    }

    [Test]
    public void FromListener_UsesBoundEndpoint()
    {
        var bound = new IPEndPoint(IPAddress.Loopback, 41234);
        var uri = NotesAddress.FromListener(bound, NotesHost.Mount);
        Expect.That(
            uri == new Uri($"https://{IPAddress.Loopback}:41234/{NotesHost.Mount}"),
            uri.ToString()
        );
        InvalidOperationException? error = null;
        try
        {
            _ = NotesAddress.FromListener(new IPEndPoint(IPAddress.Loopback, 0), NotesHost.Mount);
        }
        catch (InvalidOperationException ex)
        {
            error = ex;
        }

        Expect.That(error is not null, "port 0 was accepted as a reported address");
    }
}
