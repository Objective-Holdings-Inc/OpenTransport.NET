// Copyright (c) 2026 Objective Holdings Inc.
// SPDX-License-Identifier: LicenseRef-Objective-Holdings-SAL-1.0
// Source-available, not open source. Use is subject to LICENSE.md in the repository root.
using System;
using System.Globalization;
using System.Linq;
using OpenTransport.Serialization.Tests;
using TUnit.Core;

namespace OpenTransport.Server.Generator.Tests;

/// <summary>
/// The handler's files of a <c>file-upload</c> follow the catalog's <c>maxFiles</c> (OT-CAT-066): 1 takes one
/// <c>TransferFile</c>, read through <c>SessionFileStream.OpenUpload</c> and an enumerator the dispatch scope owns; more
/// takes an <c>IAsyncEnumerable&lt;TransferFile&gt;</c>. A parameter that disagrees with <c>maxFiles</c> is an
/// <c>InvalidSignature</c> (<c>OTSV0003</c>).
/// </summary>
internal sealed class FileUploadSingleFileEmissionTests
{
    private const string Types = """
        namespace Demo;

        [DataContract]
        public sealed record Note
        {
            [DataMember]
            public required string Text { get; init; }
        }

        [DataContract]
        public sealed record Receipt
        {
            [DataMember]
            public required bool Ok { get; init; }
        }

        [OpenTransportService("files", "v1", "files/.well-known/files", Roles = ["User"])]
        public sealed class FilesService { }

        """;

    [Test]
    public void MaxFilesOneEmitsOneOwnedFileAndPassesIt()
    {
        var run = ServerHarness.GenerateCatalog(
            Types
                + """
                [OpenTransportEndpoint(typeof(FilesService), "Upload", "upload", Method = OpenTransportMethod.Post, Transports = OpenTransportTransports.All, Problems = [413])]
                [OpenTransportFile("application/pdf", MaxFileBytes = 1024, MaxTotalBytes = 1024, MinFiles = 1, MaxFiles = 1)]
                public sealed class UploadEndpoint
                {
                    public ValueTask<Receipt> HandleAsync(
                        Note request,
                        TransferFile file,
                        CallContext callContext,
                        CancellationToken cancellationToken
                    ) => ValueTask.FromResult(new Receipt { Ok = true });
                }
                """
        );
        Expect.That(
            run.GeneratorDiagnostics.Length == 0,
            string.Join("\n", run.GeneratorDiagnostics)
        );
        Expect.That(run.CompileProblems.Count == 0, string.Join("\n", run.CompileProblems));

        var dispatcher = run.Files["FilesDispatcher.g.cs"];
        Expect.That(
            dispatcher.Contains(
                "await using var uploads = global::OpenTransport.Session.SessionFileStream.OpenUpload(Parts(cancellationToken), cancellationToken).GetAsyncEnumerator(cancellationToken);",
                StringComparison.Ordinal
            ),
            "maxFiles 1 opens the upload with OpenUpload and owns its enumerator until the dispatch scope ends"
        );
        Expect.That(
            dispatcher.Contains("var file = uploads.Current;", StringComparison.Ordinal),
            "maxFiles 1 takes the first file as var file"
        );
        Expect.That(
            dispatcher.Contains(
                "HandleAsync(request, file, callContext, cancellationToken)",
                StringComparison.Ordinal
            ),
            "maxFiles 1 passes file to the handler"
        );
        Expect.That(
            !dispatcher.Contains(
                "var files = global::OpenTransport.Session.SessionFileStream.OpenUpload(",
                StringComparison.Ordinal
            ),
            "maxFiles 1 emits no collection"
        );
    }

    [Test]
    public void MaxFilesAboveOneEmitsACollectionAndPassesIt()
    {
        var run = ServerHarness.GenerateCatalog(
            Types
                + """
                [OpenTransportEndpoint(typeof(FilesService), "Upload", "upload", Method = OpenTransportMethod.Post, Transports = OpenTransportTransports.All, Problems = [413])]
                [OpenTransportFile("application/pdf", MaxFileBytes = 1024, MaxTotalBytes = 1024, MinFiles = 1, MaxFiles = 3)]
                public sealed class UploadEndpoint
                {
                    public ValueTask<Receipt> HandleAsync(
                        Note request,
                        IAsyncEnumerable<TransferFile> files,
                        CallContext callContext,
                        CancellationToken cancellationToken
                    ) => ValueTask.FromResult(new Receipt { Ok = true });
                }
                """
        );
        Expect.That(
            run.GeneratorDiagnostics.Length == 0,
            string.Join("\n", run.GeneratorDiagnostics)
        );
        Expect.That(run.CompileProblems.Count == 0, string.Join("\n", run.CompileProblems));

        var dispatcher = run.Files["FilesDispatcher.g.cs"];
        Expect.That(
            dispatcher.Contains(
                "var files = global::OpenTransport.Session.SessionFileStream.OpenUpload(Parts(cancellationToken), cancellationToken);",
                StringComparison.Ordinal
            ),
            "maxFiles 3 opens its files with OpenUpload"
        );
        Expect.That(
            dispatcher.Contains(
                "HandleAsync(request, files, callContext, cancellationToken)",
                StringComparison.Ordinal
            ),
            "maxFiles 3 passes files to the handler"
        );
        Expect.That(
            !dispatcher.Contains("await using var uploads", StringComparison.Ordinal),
            "maxFiles 3 emits no single-file enumerator"
        );
    }

    [Test]
    public void MaxFilesOneWithACollectionParameterIsAnInvalidSignature()
    {
        var run = ServerHarness.GenerateCatalog(
            Types
                + """
                [OpenTransportEndpoint(typeof(FilesService), "Upload", "upload", Method = OpenTransportMethod.Post, Transports = OpenTransportTransports.All, Problems = [413])]
                [OpenTransportFile("application/pdf", MaxFileBytes = 1024, MaxTotalBytes = 1024, MinFiles = 1, MaxFiles = 1)]
                public sealed class UploadEndpoint
                {
                    public ValueTask<Receipt> HandleAsync(
                        Note request,
                        IAsyncEnumerable<TransferFile> files,
                        CallContext callContext,
                        CancellationToken cancellationToken
                    ) => ValueTask.FromResult(new Receipt { Ok = true });
                }
                """
        );
        AssertHasDiagnostic(
            run,
            "OTSV0003",
            "file-upload with maxFiles 1 must take one TransferFile"
        );
    }

    [Test]
    public void MaxFilesAboveOneWithOneTransferFileParameterIsAnInvalidSignature()
    {
        var run = ServerHarness.GenerateCatalog(
            Types
                + """
                [OpenTransportEndpoint(typeof(FilesService), "Upload", "upload", Method = OpenTransportMethod.Post, Transports = OpenTransportTransports.All, Problems = [413])]
                [OpenTransportFile("application/pdf", MaxFileBytes = 1024, MaxTotalBytes = 1024, MinFiles = 1, MaxFiles = 2)]
                public sealed class UploadEndpoint
                {
                    public ValueTask<Receipt> HandleAsync(
                        Note request,
                        TransferFile file,
                        CallContext callContext,
                        CancellationToken cancellationToken
                    ) => ValueTask.FromResult(new Receipt { Ok = true });
                }
                """
        );
        AssertHasDiagnostic(
            run,
            "OTSV0003",
            "file-upload with maxFiles 2 must take IAsyncEnumerable<TransferFile>"
        );
    }

    private static void AssertHasDiagnostic(ServerRun run, string id, string codePrefix)
    {
        var match = run.GeneratorDiagnostics.FirstOrDefault(d =>
            d.Id == id
            && d.GetMessage(CultureInfo.InvariantCulture)
                .Contains(codePrefix, StringComparison.Ordinal)
        );
        Expect.That(
            match is not null,
            $"Expected diagnostic {id} containing '{codePrefix}', got: "
                + string.Join(
                    " | ",
                    run.GeneratorDiagnostics.Select(d =>
                        $"{d.Id}: {d.GetMessage(CultureInfo.InvariantCulture)}"
                    )
                )
        );
    }
}
