// Copyright (c) 2026 Objective Holdings Inc.
// SPDX-License-Identifier: LicenseRef-Objective-Holdings-SAL-1.0
// Source-available, not open source. Use is subject to LICENSE.md in the repository root.
using System;
using System.Linq;
using System.Text;
using OpenTransport.Serialization.Tests;
using TUnit.Core;

namespace OpenTransport.ClientGenerator.Tests;

/// <summary>
/// Generated <c>file-upload</c> clients: first <c>FilePart</c> before <c>OPEN</c> (OT-SES-343) and a concurrent read
/// that surfaces an early <c>PROBLEM</c> while the file sequence is idle.
/// </summary>
internal sealed class FileUploadClientEmitTests
{
    private static readonly byte[] Catalog = Encoding.UTF8.GetBytes(
        """
        {
          "format": "1.1",
          "info": { "title": "File upload emit", "version": "1.0" },
          "types": [
            {
              "namespace": "Contracts.Files",
              "name": "AttachmentList",
              "entry": "object",
              "members": [{ "name": "ids", "type": "list<uuid>", "position": 0 }]
            },
            {
              "namespace": "Contracts.Files",
              "name": "AttachmentNote",
              "entry": "object",
              "members": [{ "name": "text", "type": "string", "position": 0 }]
            }
          ],
          "services": [
            {
              "id": "files",
              "pattern": "v1",
              "mount": "files/.well-known/files",
              "security": { "roles": ["User"] },
              "operations": [],
              "hubs": [
                {
                  "id": "attachments",
                  "pattern": "attachments",
                  "operations": [
                    {
                      "name": "Import",
                      "pattern": "import",
                      "shape": "file-upload",
                      "transports": ["websocket", "webtransport"],
                      "parameters": [],
                      "response": "Contracts.Files.AttachmentList",
                      "problems": [401, 403, 413],
                      "file": {
                        "mediaTypes": ["text/csv"],
                        "maxFileBytes": 1048576,
                        "maxTotalBytes": 1048576,
                        "minFiles": 1,
                        "maxFiles": 8
                      }
                    },
                    {
                      "name": "Upload",
                      "pattern": "{id}/upload",
                      "shape": "file-upload",
                      "method": "POST",
                      "transports": ["rest", "websocket", "webtransport"],
                      "parameters": [{ "name": "id", "type": "uuid" }],
                      "request": "Contracts.Files.AttachmentNote",
                      "response": "Contracts.Files.AttachmentList",
                      "problems": [401, 403, 413],
                      "file": {
                        "mediaTypes": ["application/pdf"],
                        "maxFileBytes": 1048576,
                        "maxTotalBytes": 1048576,
                        "minFiles": 1,
                        "maxFiles": 1
                      }
                    }
                  ]
                }
              ]
            }
          ]
        }
        """
    );

    [Test]
    public void UploadClientsTakeTransferFilesAndOpenThemAsFilePartSequences()
    {
        var client = AttachmentsClient();
        Expect.That(
            client.Contains(
                "IAsyncEnumerable<global::OpenTransport.Session.TransferFile> files",
                StringComparison.Ordinal
            ),
            "client collection parameter for maxFiles 8"
        );
        Expect.That(
            client.Contains(
                "global::OpenTransport.Session.TransferFile file",
                StringComparison.Ordinal
            ),
            "client single TransferFile parameter for maxFiles 1"
        );
        Expect.That(
            client.Contains(
                "SessionFileStream.OpenUpload(files, partsCancellation.Token)",
                StringComparison.Ordinal
            ),
            "client OpenUpload expansion of the collection"
        );
        Expect.That(
            client.Contains(
                "SessionFileStream.OpenUpload(SingleFile(), partsCancellation.Token)",
                StringComparison.Ordinal
            ),
            "client OpenUpload expansion of the single file"
        );
    }

    [Test]
    public void TheFirstFilePartOfAnUploadIsJudgedAndEncodedBeforeTheCallIsOpened()
    {
        var client = AttachmentsClient();
        foreach (var method in new[] { "UploadAsync(", "ImportAsync(" })
        {
            var body = MethodBody(client, method);
            var onPart = body.IndexOf("judge.OnPart(firstPart)", StringComparison.Ordinal);
            var writePart = body.IndexOf(
                "ProtocolCodec.WriteFilePart(_session.Codec, firstBuf, firstPart)",
                StringComparison.Ordinal
            );
            var open = body.IndexOf("_session.OpenCallAsync(", StringComparison.Ordinal);
            Expect.That(
                onPart >= 0 && writePart > onPart && open > writePart,
                method + " does not judge and encode its first FilePart before it opens the call"
            );
            Expect.That(
                open
                    < body.IndexOf(
                        "WriteFrameAsync(stream, firstPart is global::OpenTransport.Session.FilePart.Chunk ? global::OpenTransport.Session.FrameType.Data : global::OpenTransport.Session.FrameType.Message, firstBuf.WrittenMemory",
                        StringComparison.Ordinal
                    ),
                method + " writes the first FilePart frame only after OPEN"
            );
        }
    }

    [Test]
    public void AnUploadClientWatchesForAnEarlyProblemWhileWaitingOnTheNextFilePart()
    {
        var client = AttachmentsClient();
        foreach (var method in new[] { "UploadAsync(", "ImportAsync(" })
        {
            var body = MethodBody(client, method);
            Expect.That(
                body.Contains("WhenAny(moveNext, earlyAnswer.Task)", StringComparison.Ordinal),
                method + " does not race MoveNextAsync against an early server answer"
            );
            Expect.That(
                body.Contains("WatchAsync()", StringComparison.Ordinal),
                method + " has no concurrent WatchAsync reader"
            );
            Expect.That(
                body.Contains(
                    "DisposeAbandonedPartsAsync(parts, moveNext, partsCancellation.Token)",
                    StringComparison.Ordinal
                )
                    && body.Contains(
                        "_ = await pendingMove.ConfigureAwait(false);",
                        StringComparison.Ordinal
                    ),
                method
                    + " does not await pendingMove before disposing the abandoned file enumerator"
            );
            var watch = body.IndexOf("watch = WatchAsync();", StringComparison.Ordinal);
            var writeEnd = body.IndexOf("WriteEndAsync(stream", StringComparison.Ordinal);
            Expect.That(
                watch >= 0 && writeEnd > watch,
                method + " must start WatchAsync before it writes END"
            );
            Expect.That(
                body.Contains(
                    "catch (global::System.OperationCanceledException) when (sendCancellation.IsCancellationRequested) { }\n",
                    StringComparison.Ordinal
                ),
                method + " must emit single-line catch block with balanced braces"
            );
            Expect.That(
                body.Contains("TrySetCanceled(cancellationToken)", StringComparison.Ordinal)
                    && body.Contains("callerCancelReg", StringComparison.Ordinal)
                    && body.Contains("earlyAnswer.Task.IsCanceled", StringComparison.Ordinal),
                method + " must cancel earlyAnswer and keep open=true when caller cancels"
            );
        }
    }

    [Test]
    public void CatalogServerUploadAbortsTruncatedInputDrainsAndReadsPayloadSpan()
    {
        var files = Workspace.GenerateServices(Catalog, "Acme.Files");
        var dispatcher = files.Single(f => f.Name == "FilesDispatcher.g.cs").Text;
        Expect.That(
            dispatcher.Contains("requestFrame.Payload.Span", StringComparison.Ordinal),
            "catalog server upload must decode requestFrame.Payload.Span"
        );
        Expect.That(
            dispatcher.Contains("incomingAbort ??=", StringComparison.Ordinal)
                && dispatcher.Contains("throw incomingAbort;", StringComparison.Ordinal),
            "catalog server upload must throw incomingAbort on incoming faults and peer reset"
        );
        Expect.That(
            dispatcher.Contains("if (!sawEnd)", StringComparison.Ordinal)
                && dispatcher.Contains("Parts(cancellationToken)", StringComparison.Ordinal),
            "catalog server upload must drain and judge remaining parts after early return"
        );
    }

    private static string AttachmentsClient()
    {
        var files = Workspace.GenerateServices(Catalog, "Acme.Files");
        return files.Single(f => f.Name == "AttachmentsHubClient.g.cs").Text;
    }

    private static string MethodBody(string client, string method)
    {
        var start = client.IndexOf(" " + method, StringComparison.Ordinal);
        Expect.That(start >= 0, method + " is not generated");
        var end = client.IndexOf("\n    }\n", start, StringComparison.Ordinal);
        Expect.That(end > start, method + " body end not found");
        return client[start..end];
    }
}
