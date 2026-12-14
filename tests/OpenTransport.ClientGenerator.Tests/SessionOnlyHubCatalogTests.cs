// Copyright (c) 2026 Objective Holdings Inc.
// SPDX-License-Identifier: LicenseRef-Objective-Holdings-SAL-1.0
// Source-available, not open source. Use is subject to LICENSE.md in the repository root.
using System;
using System.Linq;
using System.Text;
using OpenTransport.ClientGenerator.Catalog;
using OpenTransport.ClientGenerator.Emit;
using OpenTransport.Serialization.Tests;
using TUnit.Core;

namespace OpenTransport.ClientGenerator.Tests;

/// <summary>
/// A <c>unary</c>, <c>server-stream</c> or <c>client-stream</c> operation of a hub that lists the session pair only
/// (OT-CAT-061): the spec fixture <c>conformance/catalog/session-only-hub.catalog.json</c> is accepted by the reference
/// check and by this reader, the generator writes the descriptor, the hub stub method, the dispatcher branch and the
/// client call of each such operation like those of an operation that also lists <c>rest</c>, and the output compiles.
/// The refusals of the rule (the same shapes outside a hub) are cases of <c>refusals.json</c>, run by <c>RefusalTests</c>.
/// </summary>
internal sealed class SessionOnlyHubCatalogTests
{
    private const string NAMESPACE = "Acme.Meters";

    private static readonly string[] SessionOnly = ["Follow", "Latest", "Submit"];

    private static byte[] Fixture() => Workspace.SpecCatalog("session-only-hub");

    [Test]
    public void TheFixtureIsAcceptedByCatalogCheckAndTheReaderAndTheGenerator()
    {
        var (exit, output) = CatalogCheckTool.Check(Encoding.UTF8.GetString(Fixture()));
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
    public void EverySessionOnlyOperationHasADescriptorAStubMethodADispatcherBranchAndAClientCall()
    {
        var files = Workspace.GenerateServices(Fixture(), NAMESPACE);
        var catalog = files.Single(f => f.Name == "MetersCatalog.g.cs").Text;
        var dispatcher = files.Single(f => f.Name == "MetersDispatcher.g.cs").Text;
        var stub = files.Single(f => f.Name == "ReadingsHub.g.cs").Text;
        var client = files.Single(f => f.Name == "ReadingsHubClient.g.cs").Text;
        foreach (var name in SessionOnly)
        {
            var constant = "Op_Readings_" + name;
            Expect.That(
                catalog.Contains($"[{constant}] = new({constant}", StringComparison.Ordinal),
                "descriptor of " + name
            );
            Expect.That(
                dispatcher.Contains(
                    $"if (operation.Operation.Key == MetersCatalog.{constant})",
                    StringComparison.Ordinal
                ),
                "dispatcher branch of " + name
            );
            Expect.That(
                HasLine(stub, "public abstract ", $" {name}Async("),
                "stub method of " + name
            );
            Expect.That(
                HasLine(client, "public async ", $" {name}Async(")
                    && client.Contains($"MetersCatalog.{constant}, []", StringComparison.Ordinal),
                "client call of " + name
            );
        }
    }

    private static bool HasLine(string text, string start, string contains) =>
        text.Split('\n')
            .Any(line =>
                line.TrimStart().StartsWith(start, StringComparison.Ordinal)
                && line.Contains(contains, StringComparison.Ordinal)
            );

    [Test]
    public void TheOutputCompiles()
    {
        var problems = S2Compiler.Problems(Workspace.GenerateServices(Fixture(), NAMESPACE));
        Expect.That(problems.Count == 0, string.Join("\n", problems.Take(20)));
    }

    [Test]
    public void ASessionOnlyOperationOutsideAHubIsStillRefusedWithTheSharedMessage()
    {
        const string catalog = """
            {
              "format": "1.0",
              "info": { "title": "t", "version": "1.0" },
              "types": [{ "name": "Reading", "entry": "object", "members": [] }],
              "services": [
                {
                  "id": "meters",
                  "pattern": "v1",
                  "mount": "meters/session",
                  "hubs": [],
                  "operations": [
                    {
                      "name": "Latest",
                      "pattern": "latest",
                      "shape": "unary",
                      "method": "GET",
                      "transports": ["websocket", "webtransport"],
                      "parameters": [],
                      "response": "Reading",
                      "problems": []
                    }
                  ]
                }
              ]
            }
            """;
        var read = CatalogReader.Read(Encoding.UTF8.GetBytes(catalog));
        var finding = read.Findings.Single();
        Expect.That(
            finding.Code == "invalid-transports"
                && finding.Path == "/services/0/operations/0/transports"
                && finding.Message
                    == "'Latest' is a unary operation outside a hub: every client-initiated non-duplex operation outside a hub is also exposed as REST (design lock D1), it lists [websocket, webtransport] (OT-CAT-061)",
            finding.Code + " " + finding.Path + " " + finding.Message
        );
    }
}
