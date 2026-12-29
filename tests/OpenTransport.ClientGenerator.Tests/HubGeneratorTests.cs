// Copyright (c) 2026 Objective Holdings Inc.
// SPDX-License-Identifier: LicenseRef-Objective-Holdings-SAL-1.0
// Source-available, not open source. Use is subject to LICENSE.md in the repository root.
using System;
using System.IO;
using System.Linq;
using System.Text;
using OpenTransport.ClientGenerator.Catalog;
using OpenTransport.ClientGenerator.Emit;
using OpenTransport.Serialization.Tests;
using TUnit.Core;

namespace OpenTransport.ClientGenerator.Tests;

/// <summary>
/// S7b: stubs and clients from catalog <c>services</c>. Goldens cover each call shape; the output compiles with the
/// serialization generator; a second run is identical.
/// </summary>
internal sealed class HubGeneratorTests
{
    private static byte[] Shapes() =>
        File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, "Golden", "shapes.catalog.json"));

    [Test]
    public void TheNotesSampleCatalogIsAcceptedByCatalogCheckAndTheReader()
    {
        var path = Path.Combine(Workspace.Root(), "samples", "Notes", "catalog.json");
        var text = File.ReadAllText(path);
        var (exit, output) = CatalogCheckTool.Check(text);
        Expect.That(exit == 0, output);
        var read = CatalogReader.Read(Encoding.UTF8.GetBytes(text));
        Expect.That(
            read.Model is not null && read.Findings.Count == 0,
            string.Join("; ", read.Findings.Select(f => f.Code + " " + f.Path))
        );
    }

    [Test]
    public void TheShapesCatalogIsAcceptedByCatalogCheckAndTheReader()
    {
        var text = Encoding.UTF8.GetString(Shapes());
        var (exit, output) = CatalogCheckTool.Check(text);
        Expect.That(exit == 0, output);
        var read = CatalogReader.Read(Shapes());
        Expect.That(
            read.Model is not null && read.Findings.Count == 0,
            string.Join("; ", read.Findings.Select(f => f.Code + " " + f.Path))
        );
    }

    [Test]
    public void TheShapesCatalogGeneratesAStubAndClientForEachCallShape()
    {
        var files = Workspace.GenerateServices(Shapes(), "Acme.Shapes");
        var names = files.Select(f => f.Name).ToHashSet(StringComparer.Ordinal);
        foreach (
            var name in new[]
            {
                "Note.g.cs",
                "NotePatch.g.cs",
                "Empty.g.cs",
                "DemoCatalog.g.cs",
                "DemoDispatcher.g.cs",
                "DemoBindings.g.cs",
                "CallsHub.g.cs",
                "CallsHubClient.g.cs",
                "NotesHubClient.g.cs",
                "NotesRecordHub.g.cs",
            }
        )
        {
            Expect.That(names.Contains(name), "missing " + name + ": " + string.Join(", ", names));
        }

        var hub = files.Single(f => f.Name == "CallsHub.g.cs").Text;
        Expect.That(hub.Contains("Task<Note> GetAsync", StringComparison.Ordinal), hub);
        Expect.That(hub.Contains("Task<Note> PutAsync", StringComparison.Ordinal), hub);
        Expect.That(
            hub.Contains("IAsyncEnumerable<Note> WatchAsync", StringComparison.Ordinal),
            hub
        );
        Expect.That(hub.Contains("Task<Empty> UploadAsync", StringComparison.Ordinal), hub);
        Expect.That(
            hub.Contains("IAsyncEnumerable<Note> ChatAsync", StringComparison.Ordinal),
            hub
        );
        Expect.That(hub.Contains("Task<Empty> AtAsync", StringComparison.Ordinal), hub);
        Expect.That(!hub.Contains("NotifyAsync", StringComparison.Ordinal), hub);

        var client = files.Single(f => f.Name == "CallsHubClient.g.cs").Text;
        Expect.That(client.Contains("Task<Note> GetAsync", StringComparison.Ordinal), client);
        Expect.That(
            client.Contains("IAsyncEnumerable<Note> WatchAsync", StringComparison.Ordinal),
            client
        );
        Expect.That(client.Contains("Task<Empty> UploadAsync", StringComparison.Ordinal), client);
        Expect.That(
            client.Contains("IAsyncEnumerable<Note> ChatAsync", StringComparison.Ordinal),
            client
        );
        Expect.That(client.Contains("ReadNotifyAsync", StringComparison.Ordinal), client);
        Expect.That(client.Contains("OpenClientChannelAsync", StringComparison.Ordinal), client);

        var record = files.Single(f => f.Name == "NotesRecordHub.g.cs").Text;
        Expect.That(record.Contains("ApplyAsync", StringComparison.Ordinal), record);
        Expect.That(record.Contains("NotePatch patch", StringComparison.Ordinal), record);

        var notesClient = files.Single(f => f.Name == "NotesHubClient.g.cs").Text;
        Expect.That(
            notesClient.Contains("NotesRecordHandle", StringComparison.Ordinal),
            notesClient
        );
        Expect.That(
            notesClient.Contains("ApplyAsync(NotePatch", StringComparison.Ordinal),
            notesClient
        );
        Expect.That(
            !notesClient.Contains("OpenClientChannelAsync", StringComparison.Ordinal),
            notesClient
        );
        var catalog = files.Single(f => f.Name == "DemoCatalog.g.cs").Text;
        Expect.That(catalog.Contains("HubClient_Calls", StringComparison.Ordinal), catalog);
        Expect.That(!catalog.Contains("HubClient_Notes", StringComparison.Ordinal), catalog);
    }

    [Test]
    public void TheGeneratedCodeEmbedsNoHostPortOrAddress()
    {
        // A generated client is handed a SessionClient that a connector opened on an injected Uri
        // (issue 74). Nothing it emits names a host, a port or a scheme.
        var forbidden = new[]
        {
            "localhost",
            "127.0.0.1",
            "[::1]",
            "://",
            "Uri",
            "BaseAddress",
            "OT_BASE",
        };
        foreach (var file in Workspace.GenerateServices(Shapes(), "Acme.Shapes"))
        {
            foreach (var word in forbidden)
            {
                Expect.That(
                    !file.Text.Contains(word, StringComparison.OrdinalIgnoreCase),
                    $"{file.Name} contains {word}"
                );
            }
        }
    }

    [Test]
    public void TheShapesOutputMatchesTheGoldenFiles()
    {
        var files = Workspace.GenerateServices(Shapes(), "Acme.Shapes");
        var folder = Path.Combine(AppContext.BaseDirectory, "Golden", "services");
        Expect.That(Directory.Exists(folder), "golden folder " + folder);
        var expected = Directory
            .GetFiles(folder, "*.txt")
            .ToDictionary(p => Path.GetFileName(p)[..^".txt".Length], File.ReadAllText);
        var session = files
            .Where(f =>
                f.Name
                    is "DemoCatalog.g.cs"
                        or "DemoDispatcher.g.cs"
                        or "DemoBindings.g.cs"
                        or "CallsHub.g.cs"
                        or "CallsHubClient.g.cs"
                        or "NotesHubClient.g.cs"
                        or "NotesRecordHub.g.cs"
            )
            .OrderBy(f => f.Name, StringComparer.Ordinal)
            .ToList();
        Expect.That(
            session
                .Select(f => f.Name)
                .SequenceEqual(expected.Keys.OrderBy(k => k, StringComparer.Ordinal)),
            "files: "
                + string.Join(", ", session.Select(f => f.Name))
                + " vs "
                + string.Join(", ", expected.Keys)
        );
        foreach (var file in session)
        {
            Expect.That(
                expected[file.Name] == file.Text,
                file.Name + " differs from its golden file"
            );
        }
    }

    /// <summary>
    /// OT-SES-343: the generated client of a unary call and of a server stream encodes its request before it opens a
    /// stream, so a value that cannot be encoded opens no stream and writes no <c>OPEN</c>.
    /// </summary>
    [Test]
    public void TheRequestOfAUnaryAndOfAServerStreamIsEncodedBeforeTheCallIsOpened()
    {
        var files = Workspace.GenerateServices(Shapes(), "Acme.Shapes");
        var client = files.Single(f => f.Name == "CallsHubClient.g.cs").Text;
        foreach (var method in new[] { "PutAsync(", "WatchAsync(" })
        {
            var start = client.IndexOf(" " + method, StringComparison.Ordinal);
            Expect.That(start >= 0, method + " is not generated");
            var body = client[start..client.IndexOf("\n    }\n", start, StringComparison.Ordinal)];
            var encode = body.IndexOf(
                "Write(_session.Codec, payload, request)",
                StringComparison.Ordinal
            );
            var open = body.IndexOf("_session.OpenCallAsync(", StringComparison.Ordinal);
            Expect.That(
                encode >= 0 && open > encode,
                method + " does not encode its request before it opens the call"
            );
            Expect.That(
                !body.Contains("giveUp", StringComparison.Ordinal),
                method + " gives the call up after the open for a request that did not encode"
            );
        }
    }

    [Test]
    public void TheShapesOutputCompilesWithTheSerializationGenerator()
    {
        var files = Workspace.GenerateServices(Shapes(), "Acme.Shapes");
        var extra = """
            namespace Acme.Shapes
            {
                internal sealed class CallsImpl : CallsHub
                {
                    public override global::System.Threading.Tasks.Task<Note> GetAsync(global::System.Guid id, global::OpenTransport.Session.OperationCall call, global::System.Threading.CancellationToken cancellationToken) => throw new global::System.NotImplementedException();
                    public override global::System.Threading.Tasks.Task<Note> PutAsync(Note request, global::OpenTransport.Session.OperationCall call, global::System.Threading.CancellationToken cancellationToken) => throw new global::System.NotImplementedException();
                    public override global::System.Collections.Generic.IAsyncEnumerable<Note> WatchAsync(global::System.Guid id, Empty request, global::OpenTransport.Session.OperationCall call, global::System.Threading.CancellationToken cancellationToken) => throw new global::System.NotImplementedException();
                    public override global::System.Threading.Tasks.Task<Empty> UploadAsync(global::System.Collections.Generic.IAsyncEnumerable<Note> request, global::OpenTransport.Session.OperationCall call, global::System.Threading.CancellationToken cancellationToken) => throw new global::System.NotImplementedException();
                    public override global::System.Collections.Generic.IAsyncEnumerable<Note> ChatAsync(global::System.Guid id, global::System.Collections.Generic.IAsyncEnumerable<Note> request, global::OpenTransport.Session.OperationCall call, global::System.Threading.CancellationToken cancellationToken) => throw new global::System.NotImplementedException();
                    public override global::System.Threading.Tasks.Task<Empty> AtAsync(int index, global::System.DateOnly day, global::OpenTransport.Session.OperationCall call, global::System.Threading.CancellationToken cancellationToken) => throw new global::System.NotImplementedException();
                }
            }
            """;
        var problems = S2Compiler.Problems(files, extra);
        Expect.That(problems.Count == 0, string.Join("\n", problems.Take(20)));
    }

    [Test]
    public void ASecondRunOfTheShapesCatalogIsIdentical()
    {
        var first = Workspace.GenerateServices(Shapes(), "Acme.Shapes");
        var second = Workspace.GenerateServices(Shapes(), "Acme.Shapes");
        Expect.That(first.Count == second.Count, "count");
        for (var i = 0; i < first.Count; i++)
        {
            Expect.That(first[i] == second[i], first[i].Name);
        }
    }

    [Test]
    public void IgnoringServicesOmitsTheStubs()
    {
        var ignored = Workspace.Generate(Shapes(), "Acme.Shapes");
        Expect.That(
            ignored.All(f =>
                f.Name is "Empty.g.cs" or "Note.g.cs" or "NotePatch.g.cs"
                && f.Text.Contains("// services: not validated", StringComparison.Ordinal)
            ),
            string.Join(", ", ignored.Select(f => f.Name))
        );
    }
}
