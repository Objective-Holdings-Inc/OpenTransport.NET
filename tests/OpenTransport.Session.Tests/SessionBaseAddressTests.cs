// Copyright (c) 2026 Objective Holdings Inc.
// SPDX-License-Identifier: LicenseRef-Objective-Holdings-SAL-1.0
// Source-available, not open source. Use is subject to LICENSE.md in the repository root.
using System;
using TUnit.Core;

namespace OpenTransport.Session.Tests;

/// <summary>
/// The injected base address (issue 74): an explicit Uri beats OT_BASE_ADDRESS, which beats
/// OpenTransport:BaseAddress; none fails and names all three; no host or port is ever defaulted.
/// </summary>
[NotInParallel("ot-base-address")]
internal sealed class SessionBaseAddressTests
{
    private const string FromEnvironment = "https://session-env.example:9443/notes";
    private const string FromConfiguration = "https://session-config.example:10443/notes";

    private static string? NoEnvironment(string name) => null;

    private static Func<string, string?> Environment(string? value) =>
        name => name == SessionBaseAddress.EnvironmentVariable ? value : null;

    [Test]
    public void TheEnvironmentVariableIsNamedAsTheContractStates()
    {
        string? asked = null;
        var error = Throws(() =>
            SessionBaseAddress.Resolve(
                null,
                null,
                name =>
                {
                    asked = name;
                    return null;
                }
            )
        );
        Expect.That(asked == "OT_BASE_ADDRESS", $"asked for {asked}: {error.Message}");
    }

    [Test]
    public void TheConfigurationKeyIsNamedAsTheContractStates()
    {
        var error = Throws(() =>
            SessionBaseAddress.Resolve(null, "http://session.example/", NoEnvironment)
        );
        Expect.That(
            error.Message.StartsWith("OpenTransport:BaseAddress ", StringComparison.Ordinal),
            error.Message
        );
    }

    [Test]
    public void MissingInjectionFailsAndNamesTheThreeSources()
    {
        var error = Throws(() => SessionBaseAddress.Resolve(null, null, NoEnvironment));
        Expect.That(
            error.Message.Contains("Uri", StringComparison.Ordinal)
                && error.Message.Contains("OT_BASE_ADDRESS", StringComparison.Ordinal)
                && error.Message.Contains("OpenTransport:BaseAddress", StringComparison.Ordinal),
            error.Message
        );
        Expect.That(
            !error.Message.Contains("localhost", StringComparison.OrdinalIgnoreCase)
                && !error.Message.Contains("127.0.0.1", StringComparison.Ordinal),
            error.Message
        );
    }

    [Test]
    public void BlankInjectionIsMissing()
    {
        Throws(() => SessionBaseAddress.Resolve(null, "  ", Environment("")));
    }

    [Test]
    public void EnvironmentOverridesConfiguration()
    {
        var uri = SessionBaseAddress.Resolve(null, FromConfiguration, Environment(FromEnvironment));
        Expect.That(uri.OriginalString == FromEnvironment, uri.OriginalString);
    }

    [Test]
    public void ConfigurationIsUsedWhenTheEnvironmentIsNotSet()
    {
        var uri = SessionBaseAddress.Resolve(null, FromConfiguration, NoEnvironment);
        Expect.That(uri.OriginalString == FromConfiguration, uri.OriginalString);
    }

    [Test]
    public void AnExplicitUriOverridesBoth()
    {
        var explicitUri = new Uri("https://session-connect.example:11443/notes");
        var uri = SessionBaseAddress.Resolve(
            explicitUri,
            FromConfiguration,
            Environment(FromEnvironment)
        );
        Expect.That(ReferenceEquals(uri, explicitUri), uri.OriginalString);
    }

    [Test]
    public void TheAddressIsReturnedVerbatim()
    {
        // No default port is added, no host or path is rewritten, and the case is kept.
        var uri = SessionBaseAddress.Resolve(
            null,
            "https://Session-A.example/Notes",
            NoEnvironment
        );
        Expect.That(uri.OriginalString == "https://Session-A.example/Notes", uri.OriginalString);
        Expect.That(uri.IsDefaultPort, "a port was invented");
    }

    [Test]
    public void TwoEnvironmentsInOneProcessDoNotInterfere()
    {
        var first = Environment("https://one.example:1111/notes");
        var second = Environment("https://two.example:2222/notes");
        var a1 = SessionBaseAddress.Resolve(null, null, first);
        var b1 = SessionBaseAddress.Resolve(null, null, second);
        var a2 = SessionBaseAddress.Resolve(null, null, first);
        Expect.That(a1.OriginalString == "https://one.example:1111/notes", a1.OriginalString);
        Expect.That(b1.OriginalString == "https://two.example:2222/notes", b1.OriginalString);
        Expect.That(a2.OriginalString == a1.OriginalString, a2.OriginalString);
    }

    [Test]
    public void TheProcessEnvironmentIsReadOnEveryCall()
    {
        var previous = System.Environment.GetEnvironmentVariable(
            SessionBaseAddress.EnvironmentVariable
        );
        try
        {
            System.Environment.SetEnvironmentVariable(
                SessionBaseAddress.EnvironmentVariable,
                "https://first.example:3333/notes"
            );
            var first = SessionBaseAddress.Resolve(null);
            System.Environment.SetEnvironmentVariable(
                SessionBaseAddress.EnvironmentVariable,
                "https://second.example:4444/notes"
            );
            var second = SessionBaseAddress.Resolve(null);
            System.Environment.SetEnvironmentVariable(SessionBaseAddress.EnvironmentVariable, null);
            var missing = Throws(() => SessionBaseAddress.Resolve(null));
            Expect.That(first.Port == 3333 && second.Port == 4444, $"{first} {second}");
            Expect.That(
                missing.Message.Contains("OT_BASE_ADDRESS", StringComparison.Ordinal),
                missing.Message
            );
        }
        finally
        {
            System.Environment.SetEnvironmentVariable(
                SessionBaseAddress.EnvironmentVariable,
                previous
            );
        }
    }

    [Test]
    public void ARelativeUriIsRefused()
    {
        Throws(() => SessionBaseAddress.Resolve(new Uri("/notes", UriKind.Relative)));
        Throws(() => SessionBaseAddress.Resolve(null, "/notes", NoEnvironment));
        Throws(() => SessionBaseAddress.Resolve(null, "not a uri", NoEnvironment));
    }

    // OT-SES-031: a zone identifier makes an IPv6 literal remote, a backslash ends the authority as a slash does (the client
    // connects to the host before it, so that host is the one judged), and a dotted tail of a mapped address is an RFC 3986
    // IPv4address or none. Whether the Uri reader refuses the text or reads it, the address is refused.
    [Test]
    [Arguments("ws://[::1%25lo]/m")]
    [Arguments("ws://evil.example\\@localhost/m")]
    [Arguments("ws://203.0.113.5\\@127.0.0.1/m")]
    [Arguments("ws://[::ffff:127.1]/m")]
    public void AnAddressWhoseHostIsNotTheOneJudgedLoopbackIsRefused(string text) =>
        Throws(() => SessionBaseAddress.Resolve(null, text, NoEnvironment));

    // OT-SES-032: an IPv6 literal carrying a zone identifier (percent-encoded, raw or empty) is refused for every
    // scheme before OT-SES-031, naming the zone-identifier fault class and never as a remote host (RFC 3986 section
    // 3.2.2, RFC 9844).
    [Test]
    [Arguments("wss://[::1%25lo]/")]
    [Arguments("wss://[fe80::1%25eth0]/")]
    [Arguments("wss://[fe80::1%25eth0]/m")]
    [Arguments("wss://[fe80::1%eth0]/")]
    [Arguments("wss://[fe80::1%25]/")]
    [Arguments("wss://[fe80::1%]/")]
    [Arguments("https://[::1%25lo]/")]
    [Arguments("https://[fe80::1%25eth0]/")]
    [Arguments("https://[::1%lo]/")]
    [Arguments("https://[fe80::1%eth0]/m")]
    [Arguments("https://[fe80::1%3]/m")]
    [Arguments("https://[fe80::1%25]/")]
    [Arguments("https://[fe80::1%]/")]
    [Arguments("ws://[::1%25lo]/")]
    [Arguments("ws://[::1%lo]/")]
    [Arguments("ws://[::1%25]/")]
    [Arguments("ws://[::1%]/")]
    [Arguments("ws:\\\\[::1%25lo]/")]
    [Arguments("http://[::1%25lo]/")]
    [Arguments("http://[::1%lo]/")]
    [Arguments("http://[::1%25]/")]
    [Arguments("http://[::1%]/")]
    [Arguments("http:\\\\[::1%25lo]/")]
    public void AnIPv6ZoneIdentifierIsRefused(string text)
    {
        var error = Throws(() => SessionBaseAddress.Resolve(null, text, NoEnvironment));
        Expect.That(
            error.Message.Contains("zone identifier", StringComparison.Ordinal)
                && !error.Message.Contains("remote host", StringComparison.Ordinal),
            error.Message
        );

        if (Uri.TryCreate(text, UriKind.Absolute, out var explicitUri))
        {
            var explicitError = Throws(() => SessionBaseAddress.Resolve(explicitUri));
            Expect.That(
                explicitError.Message.Contains("zone identifier", StringComparison.Ordinal)
                    && !explicitError.Message.Contains("remote host", StringComparison.Ordinal),
                explicitError.Message
            );
        }
    }

    // OT-SES-032: refusing an address with user info and an IPv6 zone identifier leaks neither the secret nor the host
    // in the failure message or any inner exception.
    [Test]
    [Arguments("wss://user:secret@[fe80::1%25eth0]/")]
    [Arguments("wss://user:secret@[fe80::1%eth0]/")]
    public void AnIPv6ZoneIdentifierRefusalDoesNotLeakHostOrUserInfo(string text)
    {
        var error = Throws(() => SessionBaseAddress.Resolve(null, text, NoEnvironment));
        AssertNoZoneLeak(error);

        if (Uri.TryCreate(text, UriKind.Absolute, out var explicitUri))
        {
            var explicitError = Throws(() => SessionBaseAddress.Resolve(explicitUri));
            AssertNoZoneLeak(explicitError);
        }
    }

    private static void AssertNoZoneLeak(Exception error)
    {
        for (Exception? current = error; current is not null; current = current.InnerException)
        {
            var combined = current.Message + "\n" + current;
            Expect.That(
                !combined.Contains("secret", StringComparison.OrdinalIgnoreCase)
                    && !combined.Contains("fe80", StringComparison.OrdinalIgnoreCase),
                combined
            );
        }
    }

    // U+FF10 is a full-width zero: the IDN form of the host, which a connector connects to, is 0.0.0.0.
    [Test]
    public void AWildcardAddressInAnotherSpellingIsRefused()
    {
        var error = Throws(() =>
            SessionBaseAddress.Resolve(null, "https://\uff10.0.0.0/m", NoEnvironment)
        );
        Expect.That(
            error.Message.Contains("wildcard address", StringComparison.Ordinal),
            error.Message
        );
    }

    // RFC 4291 section 2.5.5.2: the IPv4-mapped form of 0.0.0.0 is that address.
    [Test]
    [Arguments("https://[::ffff:0.0.0.0]/m")]
    [Arguments("wss://[::ffff:0:0]/m")]
    public void AnIPv4MappedWildcardAddressIsRefused(string text)
    {
        var error = Throws(() => SessionBaseAddress.Resolve(null, text, NoEnvironment));
        Expect.That(
            error.Message.Contains("wildcard address", StringComparison.Ordinal),
            error.Message
        );
    }

    // U+2100 maps to "a/c" under IDNA, which no host holds, so Uri.IdnHost throws for it.
    // Uri.IdnHost keeps a host whose label starts with "-" as it is written, so its é is not in an IDN form.
    [Test]
    [Arguments("https://a\u2100b.example/m")]
    [Arguments("https://-\u00e9.example/m")]
    public void AHostWithNoIdnFormIsRefused(string text)
    {
        var error = Throws(() => SessionBaseAddress.Resolve(null, text, NoEnvironment));
        Expect.That(error.Message.Contains("no IDN form", StringComparison.Ordinal), error.Message);
    }

    [Test]
    public void AnAddressTheConnectorsWouldRefuseIsRefusedAtResolution()
    {
        Throws(() => SessionBaseAddress.Resolve(new Uri("http://session.example/notes")));
        Throws(() => SessionBaseAddress.Resolve(new Uri("https://session.example/notes?x=1")));
        Throws(() => SessionBaseAddress.Resolve(new Uri("https://session.example/notes#top")));
        Throws(() => SessionBaseAddress.Resolve(new Uri("https://user:secret@session.example/")));
        Throws(() =>
            SessionBaseAddress.Resolve(null, "https://session.example/notes?x=1", NoEnvironment)
        );
        Throws(() =>
            SessionBaseAddress.Resolve(null, null, Environment("https://u@session.example/n"))
        );
    }

    [Test]
    public void ARefusalNamesTheSourceThatWasWrong()
    {
        var fromEnvironment = Throws(() =>
            SessionBaseAddress.Resolve(
                null,
                FromConfiguration,
                Environment("http://session.example/")
            )
        );
        Expect.That(
            fromEnvironment.Message.Contains("OT_BASE_ADDRESS", StringComparison.Ordinal),
            fromEnvironment.Message
        );
        var fromConfiguration = Throws(() =>
            SessionBaseAddress.Resolve(null, "http://session.example/", NoEnvironment)
        );
        Expect.That(
            fromConfiguration.Message.Contains(
                "OpenTransport:BaseAddress",
                StringComparison.Ordinal
            ),
            fromConfiguration.Message
        );
    }

    [Test]
    public void PlainWsIsRefusedForARemoteHostAndNamesItsSource()
    {
        // A token must not be sent in clear to a host that came from the environment or a file.
        var explicitUri = Throws(() =>
            SessionBaseAddress.Resolve(new Uri("ws://session.example/"))
        );
        Expect.That(
            explicitUri.Message.Contains("connect Uri", StringComparison.Ordinal),
            explicitUri.Message
        );
        var fromEnvironment = Throws(() =>
            SessionBaseAddress.Resolve(null, null, Environment("ws://session.example:80/m"))
        );
        Expect.That(
            fromEnvironment.Message.Contains("OT_BASE_ADDRESS", StringComparison.Ordinal),
            fromEnvironment.Message
        );
        var fromConfiguration = Throws(() =>
            SessionBaseAddress.Resolve(null, "ws://192.0.2.1/m", NoEnvironment)
        );
        Expect.That(
            fromConfiguration.Message.Contains(
                "OpenTransport:BaseAddress",
                StringComparison.Ordinal
            ),
            fromConfiguration.Message
        );
    }

    [Test]
    [Arguments("ws://127.0.0.1:1/m")]
    [Arguments("ws://[::1]:1/m")]
    [Arguments("ws://localhost:1/m")]
    [Arguments("ws://LOCALHOST:1/m")]
    [Arguments("ws://LocalHost:1/m")]
    [Arguments("ws://127.255.255.254:1/m")]
    [Arguments("ws://[::ffff:127.0.0.1]:1/m")]
    [Arguments("ws://[::ffff:7f00:1]:1/m")]
    [Arguments("ws://[0:0:0:0:0:0:0:1]:1/m")]
    public void PlainWsIsAcceptedOnlyForALoopbackHost(string text)
    {
        var uri = SessionBaseAddress.Resolve(null, text, NoEnvironment);
        Expect.That(uri.OriginalString == text, uri.OriginalString);
    }

    // The rule is one exact name, localhost, and an IP literal that IPAddress.IsLoopback accepts. Uri.IsLoopback
    // is wider: it also accepts the deprecated IPv4-compatible IPv6 forms, which a router could in principle
    // route, and a trailing dot or a longer name is another name that a resolver can point anywhere.
    [Test]
    [Arguments("ws://session.example/m")]
    [Arguments("ws://203.0.113.5/m")]
    [Arguments("ws://[2001:db8::1]/m")]
    [Arguments("ws://localhost.example/m")]
    [Arguments("ws://LOCALHOST.example/m")]
    [Arguments("ws://localhost./m")]
    [Arguments("ws://127.0.0.1.evil.example/m")]
    [Arguments("ws://[::ffff:203.0.113.5]/m")]
    [Arguments("ws://[::127.0.0.1]/m")]
    [Arguments("ws://[::7f00:1]/m")]
    [Arguments("ws://foo.localhost/m")]
    [Arguments("ws://128.0.0.1/m")]
    [Arguments("ws://127.1:1/m")]
    [Arguments("ws://0x7f.0.0.1/m")]
    [Arguments("ws://0127.0.0.1/m")]
    [Arguments("ws://2130706433:1/m")]
    [Arguments("ws://localhost@session.example/m")]
    public void PlainWsIsRefusedForEveryHostThatIsNotLoopback(string text)
    {
        var error = Throws(() => SessionBaseAddress.Resolve(null, text, NoEnvironment));
        Expect.That(error.Message.Contains("remote host", StringComparison.Ordinal), error.Message);
    }

    [Test]
    public void WssAndHttpsAreAcceptedForARemoteHost()
    {
        foreach (var text in new[] { "wss://session.example/m", "https://session.example:8443/m" })
        {
            var uri = SessionBaseAddress.Resolve(null, text, NoEnvironment);
            Expect.That(uri.OriginalString == text, uri.OriginalString);
        }
    }

    [Test]
    public void ABlankEnvironmentValueFallsThroughToConfiguration()
    {
        foreach (var blank in new[] { "", "   ", "\n" })
        {
            var uri = SessionBaseAddress.Resolve(null, FromConfiguration, Environment(blank));
            Expect.That(uri.OriginalString == FromConfiguration, uri.OriginalString);
        }
    }

    [Test]
    public void AnInvalidEnvironmentValueFailsAndDoesNotFallThroughToConfiguration()
    {
        var error = Throws(() =>
            SessionBaseAddress.Resolve(null, FromConfiguration, Environment("session.example:9443"))
        );
        Expect.That(
            error.Message.StartsWith("OT_BASE_ADDRESS ", StringComparison.Ordinal),
            error.Message
        );
    }

    [Test]
    public void SurroundingWhitespaceFromAnEnvironmentFileIsTrimmed()
    {
        var fromEnvironment = SessionBaseAddress.Resolve(
            null,
            null,
            Environment(" " + FromEnvironment + "\r\n")
        );
        Expect.That(
            fromEnvironment.OriginalString == FromEnvironment,
            fromEnvironment.OriginalString
        );
        var fromConfiguration = SessionBaseAddress.Resolve(
            null,
            "\t" + FromConfiguration + "\n",
            NoEnvironment
        );
        Expect.That(
            fromConfiguration.OriginalString == FromConfiguration,
            fromConfiguration.OriginalString
        );
    }

    [Test]
    public void PortZeroIsRefused()
    {
        Throws(() => SessionBaseAddress.Resolve(new Uri("https://session.example:0/m")));
        Throws(() => SessionBaseAddress.Resolve(null, "wss://session.example:0/m", NoEnvironment));
        Throws(() => SessionBaseAddress.Resolve(null, null, Environment("ws://127.0.0.1:0/m")));
    }

    [Test]
    public void AWildcardHostIsRefused()
    {
        Throws(() => SessionBaseAddress.Resolve(new Uri("https://0.0.0.0:9443/m")));
        Throws(() => SessionBaseAddress.Resolve(new Uri("https://[::]:9443/m")));
        Throws(() => SessionBaseAddress.Resolve(null, "wss://0.0.0.0/m", NoEnvironment));
    }

    private static InvalidOperationException Throws(Func<Uri> resolve)
    {
        Uri accepted;
        try
        {
            accepted = resolve();
        }
        catch (InvalidOperationException error)
        {
            return error;
        }

        throw new InvalidOperationException($"the address was accepted: {accepted}");
    }
}
