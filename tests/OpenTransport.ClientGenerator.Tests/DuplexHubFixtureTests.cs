// Copyright (c) 2026 Objective Holdings Inc.
// SPDX-License-Identifier: LicenseRef-Objective-Holdings-SAL-1.0
// Source-available, not open source. Use is subject to LICENSE.md in the repository root.
using System;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using OpenTransport.ClientGenerator.Catalog;
using OpenTransport.ClientGenerator.Emit;
using OpenTransport.Serialization.Tests;
using TUnit.Core;

namespace OpenTransport.ClientGenerator.Tests;

/// <summary>
/// The first hub of a real application: the spec fixture <c>conformance/catalog/duplex-hub.catalog.json</c> (one service, one
/// hub with the role <c>User</c>, one duplex operation of a six-case union, problems 401 and 403) runs through the hub
/// generators. The fixture is read from the spec checkout, so a change of the fixture fails these tests. The goldens of
/// <c>Golden/duplex-hub</c> are the files the tool writes: regenerate them with
/// <c>opentransport-gen generate --catalog &lt;spec&gt;/conformance/catalog/duplex-hub.catalog.json --output &lt;folder&gt; --namespace Acme.Accounts</c>
/// and copy each <c>*.g.cs</c> as <c>*.g.cs.txt</c>.
/// </summary>
internal sealed class DuplexHubFixtureTests
{
    private const string NAMESPACE = "Acme.Accounts";

    private static byte[] Fixture() => Workspace.SpecCatalog("duplex-hub");

    private static string Folder() =>
        Path.Combine(AppContext.BaseDirectory, "Golden", "duplex-hub");

    private static string Scenario() =>
        File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "DuplexHubScenario.cs.txt"));

    [Test]
    public void TheFixtureIsAcceptedByCatalogCheckAndTheReaderAndTheGenerator()
    {
        var text = Encoding.UTF8.GetString(Fixture());
        var (exit, output) = CatalogCheckTool.Check(text);
        Expect.That(exit == 0, output);
        var read = CatalogReader.Read(Fixture());
        Expect.That(
            read.Model is not null && read.Findings.Count == 0,
            string.Join("; ", read.Findings.Select(f => f.Code + " " + f.Path))
        );
        var findings = ServiceEmitter.Findings(read.Model!);
        Expect.That(
            findings.Count == 0,
            string.Join("; ", findings.Select(f => f.Code + " " + f.Path + " " + f.Message))
        );
    }

    [Test]
    public void TheFixtureGeneratesTheContractTypesAndTheHubStubClientBindingAndCatalog()
    {
        var names = Workspace.GenerateServices(Fixture(), NAMESPACE).Select(f => f.Name).ToList();
        Expect.That(
            names.SequenceEqual(
                Directory
                    .GetFiles(Folder(), "*.txt")
                    .Select(p => Path.GetFileName(p)[..^".txt".Length])
                    .OrderBy(n => n, StringComparer.Ordinal)
            ),
            string.Join(", ", names)
        );
        foreach (
            var name in new[]
            {
                "AccountStreamMessage.g.cs",
                "AccountsBindings.g.cs",
                "AccountsCatalog.g.cs",
                "AccountsDispatcher.g.cs",
                "ConnectorsHub.g.cs",
                "ConnectorsHubClient.g.cs",
            }
        )
        {
            Expect.That(names.Contains(name), "missing " + name + ": " + string.Join(", ", names));
        }
    }

    [Test]
    public void TheDuplexOperationIsATypedStreamOfTheUnionOnTheStubAndTheClient()
    {
        var files = Workspace.GenerateServices(Fixture(), NAMESPACE);
        const string SIGNATURE =
            "global::System.Collections.Generic.IAsyncEnumerable<AccountStreamMessage> StreamAsync(global::System.Collections.Generic.IAsyncEnumerable<AccountStreamMessage> request,";
        var hub = files.Single(f => f.Name == "ConnectorsHub.g.cs").Text;
        Expect.That(hub.Contains("public abstract " + SIGNATURE, StringComparison.Ordinal), hub);
        var client = files.Single(f => f.Name == "ConnectorsHubClient.g.cs").Text;
        Expect.That(client.Contains("public async " + SIGNATURE, StringComparison.Ordinal), client);
        var bindings = files.Single(f => f.Name == "AccountsBindings.g.cs").Text;
        Expect.That(
            bindings.Contains("Bind(ConnectorsHub connectorsHub)", StringComparison.Ordinal),
            bindings
        );
    }

    [Test]
    public void TheHubWithoutPushHasNoClientChannelAndTheCatalogCarriesTheRoleAndTheProblems()
    {
        var files = Workspace.GenerateServices(Fixture(), NAMESPACE);
        var client = files.Single(f => f.Name == "ConnectorsHubClient.g.cs").Text;
        Expect.That(
            !client.Contains("OpenClientChannelAsync", StringComparison.Ordinal)
                && !client.Contains("ReadNotifyAsync", StringComparison.Ordinal),
            client
        );
        var catalog = files.Single(f => f.Name == "AccountsCatalog.g.cs").Text;
        Expect.That(
            catalog.Contains(
                "[Op_Connectors_Stream] = new(Op_Connectors_Stream, global::OpenTransport.Session.CallShape.Duplex, [], [\"User\"], HubPath_Connectors, problems: [401, 403])",
                StringComparison.Ordinal
            ),
            catalog
        );
        Expect.That(
            catalog.Contains(
                "Op_Connectors_Stream = \"v1/connectors/stream\"",
                StringComparison.Ordinal
            )
                && catalog.Contains(
                    "HubPath_Connectors = \"v1/connectors\"",
                    StringComparison.Ordinal
                ),
            catalog
        );
        Expect.That(
            !catalog.Contains("CallShape.ClientChannel", StringComparison.Ordinal)
                && !catalog.Contains("v1/connectors/client", StringComparison.Ordinal)
                && !catalog.Contains("HubClient_Connectors", StringComparison.Ordinal),
            catalog
        );
    }

    [Test]
    public void TheToolWritesExactlyTheGoldenFiles()
    {
        var folder = Workspace.TempFolder("duplex-hub-golden");
        try
        {
            using var output = new StringWriter();
            using var error = new StringWriter();
            var exit = GeneratorCli.Run(
                [
                    "generate",
                    "--catalog",
                    Path.Combine(
                        SpecLocator.Find(),
                        "conformance",
                        "catalog",
                        "duplex-hub.catalog.json"
                    ),
                    "--output",
                    "out",
                    "--namespace",
                    NAMESPACE,
                ],
                output,
                error,
                folder
            );
            Expect.That(exit == GeneratorCli.OK, error.ToString());
            var written = Directory
                .GetFiles(Path.Combine(folder, "out"), "*.g.cs")
                .ToDictionary(p => Path.GetFileName(p), File.ReadAllText);
            var expected = Directory
                .GetFiles(Folder(), "*.txt")
                .ToDictionary(p => Path.GetFileName(p)[..^".txt".Length], File.ReadAllText);
            Expect.That(
                written
                    .Keys.Order(StringComparer.Ordinal)
                    .SequenceEqual(expected.Keys.Order(StringComparer.Ordinal)),
                string.Join(", ", written.Keys)
            );
            foreach (var (name, text) in written)
            {
                Expect.That(expected[name] == text, name + " differs from its golden file");
            }
        }
        finally
        {
            Directory.Delete(folder, recursive: true);
        }
    }

    [Test]
    public void ASecondRunOfTheFixtureIsIdentical()
    {
        var first = Workspace.GenerateServices(Fixture(), NAMESPACE);
        var second = Workspace.GenerateServices(Fixture(), NAMESPACE);
        Expect.That(first.Count == second.Count, "count");
        for (var i = 0; i < first.Count; i++)
        {
            Expect.That(first[i] == second[i], first[i].Name);
        }
    }

    [Test]
    public void TheOutputCompilesNextToTheSerializationGeneratorWithAHostThatSubclassesTheHub()
    {
        var problems = S2Compiler.Problems(
            Workspace.GenerateServices(Fixture(), NAMESPACE),
            Scenario()
        );
        Expect.That(problems.Count == 0, string.Join("\n", problems.Take(20)));
    }

    [Test]
    public Task AUserCallsTheDuplexOperationAndACallerWithoutTheRoleGetsTheForbiddenProblem() =>
        RunScenario("RunAsync");

    [Test]
    public Task ADuplexCallWhoseReadThrowsCancelsAndAwaitsItsSendAndKeepsTheReadException() =>
        RunScenario("RunReadFaultAsync");

    private static async Task RunScenario(string method)
    {
        var (assembly, problems) = S2Compiler.Load(
            Workspace.GenerateServices(Fixture(), NAMESPACE),
            Scenario()
        );
        Expect.That(assembly is not null, string.Join("\n", problems.Take(20)));
        var run = assembly!
            .GetType(NAMESPACE + ".DuplexHubScenario")!
            .GetMethod(method, BindingFlags.NonPublic | BindingFlags.Static)!;
        var failures = await (
            (Task<System.Collections.Generic.IReadOnlyList<string>>)
                run.Invoke(null, [CancellationToken.None])!
        ).ConfigureAwait(false);
        Expect.That(failures.Count == 0, string.Join("\n", failures));
    }
}
