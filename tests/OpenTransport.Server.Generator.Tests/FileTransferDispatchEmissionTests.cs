// Copyright (c) 2026 Objective Holdings Inc.
// SPDX-License-Identifier: LicenseRef-Objective-Holdings-SAL-1.0
// Source-available, not open source. Use is subject to LICENSE.md in the repository root.
using System;
using System.Linq;
using OpenTransport.Serialization.Tests;
using TUnit.Core;

namespace OpenTransport.Server.Generator.Tests;

/// <summary>
/// Generated dispatcher and REST invoke paths for <c>file-download</c> / <c>file-upload</c>:
/// <see cref="OpenTransport.Session.TransferFile"/> files read through <c>SessionFileStream.OpenUpload</c> (a collection
/// when <c>maxFiles</c> is above 1), and REST <c>CompleteFileDownload</c>.
/// </summary>
internal sealed class FileTransferDispatchEmissionTests
{
    private const string Source = """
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

        [OpenTransportEndpoint(typeof(FilesService), "Get", "get/{id}", Method = OpenTransportMethod.Get, Transports = OpenTransportTransports.All, Problems = [404])]
        [OpenTransportFile("application/pdf", MaxBytes = 1024)]
        public sealed class GetEndpoint
        {
            public ValueTask<TransferFile> HandleAsync(Guid id, CallContext callContext, CancellationToken cancellationToken) =>
                ValueTask.FromResult(new TransferFile(new System.IO.MemoryStream(), "application/pdf"));
        }

        [OpenTransportEndpoint(typeof(FilesService), "Upload", "upload", Method = OpenTransportMethod.Post, Transports = OpenTransportTransports.All, Problems = [413])]
        [OpenTransportFile("application/pdf", MaxFileBytes = 1024, MaxTotalBytes = 1024, MinFiles = 1, MaxFiles = 2)]
        public sealed class UploadEndpoint
        {
            public ValueTask<Receipt> HandleAsync(
                Note request,
                IAsyncEnumerable<TransferFile> files,
                CallContext callContext,
                CancellationToken cancellationToken
            ) => ValueTask.FromResult(new Receipt { Ok = true });
        }
        """;

    [Test]
    public void DispatcherOpensUploadFilesThroughOpenUpload()
    {
        var run = ServerHarness.GenerateCatalog(Source);
        Expect.That(
            run.GeneratorDiagnostics.Length == 0,
            string.Join("\n", run.GeneratorDiagnostics)
        );
        Expect.That(run.CompileProblems.Count == 0, string.Join("\n", run.CompileProblems));

        Expect.That(run.Files.ContainsKey("FilesDispatcher.g.cs"), "dispatcher file");
        var dispatcher = run.Files["FilesDispatcher.g.cs"];
        Expect.That(
            dispatcher.Contains("SessionFileStream.WriteDownloadAsync", StringComparison.Ordinal),
            "file-download WriteDownloadAsync"
        );
        Expect.That(
            dispatcher.Contains(
                "var files = global::OpenTransport.Session.SessionFileStream.OpenUpload(Parts(cancellationToken), cancellationToken);",
                StringComparison.Ordinal
            ),
            "file-upload with maxFiles 2 opens its files with OpenUpload"
        );
        Expect.That(
            !dispatcher.Contains("SessionFileStream.GroupUploadItems", StringComparison.Ordinal),
            "GroupUploadItems is gone"
        );
        Expect.That(
            dispatcher.Contains(
                "global::System.Collections.Generic.IAsyncEnumerable<global::OpenTransport.Session.FilePart>",
                StringComparison.Ordinal
            ),
            "file-upload streams FilePart before opening the files"
        );
        Expect.That(
            run.Files["FilesCatalog.g.cs"]
                .Contains("CallShape.FileUpload", StringComparison.Ordinal),
            "catalog file-upload shape"
        );
        Expect.That(
            run.Files["FilesCatalog.g.cs"]
                .Contains("CallShape.FileDownload", StringComparison.Ordinal),
            "catalog file-download shape"
        );
    }

    [Test]
    public void RestEmitsCompleteFileDownloadAndOpenUpload()
    {
        var run = ServerHarness.GenerateCatalog(Source);
        Expect.That(
            run.GeneratorDiagnostics.Length == 0,
            string.Join("\n", run.GeneratorDiagnostics)
        );
        Expect.That(run.CompileProblems.Count == 0, string.Join("\n", run.CompileProblems));
        Expect.That(run.Files.ContainsKey("FilesRest.g.cs"), "rest file");

        var rest = run.Files["FilesRest.g.cs"];
        Expect.That(
            rest.Contains("CompleteFileDownload", StringComparison.Ordinal),
            "REST file-download CompleteFileDownload"
        );
        Expect.That(
            rest.Contains(
                "var files = global::OpenTransport.Session.SessionFileStream.OpenUpload(Parts(cancellationToken), cancellationToken);",
                StringComparison.Ordinal
            ),
            "REST file-upload with maxFiles 2 opens its files with OpenUpload"
        );
        Expect.That(
            rest.Contains(
                "global::System.Collections.Generic.IAsyncEnumerable<global::OpenTransport.Session.FilePart>",
                StringComparison.Ordinal
            ),
            "REST streams FilePart before opening the files"
        );
        Expect.That(
            rest.Contains(
                "invocation.RequestFrames.GetAsyncEnumerator(cancellationToken)",
                StringComparison.Ordinal
            ),
            "REST file-upload uses unconfigured enumerator so ConfigureAwait compiles"
        );
        Expect.That(
            rest.Contains("FileDetail.MissingRequest", StringComparison.Ordinal),
            "REST file-upload reports file-order (invalid-data, spec rest-file-upload-refusals) when a required request is missing"
        );
    }

    [Test]
    public void UploadPathsValidateRequestAndDrainRemainingPartsAfterEarlyReturn()
    {
        var run = ServerHarness.GenerateCatalog(Source);
        Expect.That(
            run.GeneratorDiagnostics.Length == 0,
            string.Join("\n", run.GeneratorDiagnostics)
        );
        Expect.That(run.CompileProblems.Count == 0, string.Join("\n", run.CompileProblems));

        var dispatcher = run.Files["FilesDispatcher.g.cs"];
        Expect.That(
            dispatcher.Contains("IRequestValidator<", StringComparison.Ordinal)
                && dispatcher.Contains("otValidationErrors", StringComparison.Ordinal),
            "endpoint-style file-upload validates request before invoking handler (OT-SES-315)"
        );
        Expect.That(
            dispatcher.Contains("if (!sawEnd)", StringComparison.Ordinal)
                && dispatcher.Contains("Parts(cancellationToken)", StringComparison.Ordinal),
            "session file-upload drains and judges remaining parts after early return (OT-SES-326)"
        );
        Expect.That(
            dispatcher.Contains("requestFrame.Payload.Span", StringComparison.Ordinal),
            "session file-upload decodes requestFrame.Payload.Span"
        );

        var rest = run.Files["FilesRest.g.cs"];
        Expect.That(
            rest.Contains("if (!sawEnd)", StringComparison.Ordinal)
                && rest.Contains("Parts(cancellationToken)", StringComparison.Ordinal),
            "REST file-upload drains and judges remaining parts after early return (OT-SES-326)"
        );
    }

    [Test]
    public void GeneratorRefusesActiveDownloadMediaTypesAndInvalidFileLimits()
    {
        const string badDownloadMedia = """
            namespace Demo;

            [OpenTransportService("files", "v1", "files/.well-known/files", Roles = ["User"])]
            public sealed class FilesService { }

            [OpenTransportEndpoint(typeof(FilesService), "BadHtml", "bad-html", Method = OpenTransportMethod.Get, Transports = OpenTransportTransports.All)]
            [OpenTransportFile("text/html", MaxBytes = 1024)]
            public sealed class BadHtmlEndpoint
            {
                public ValueTask<TransferFile> HandleAsync(CancellationToken cancellationToken) =>
                    ValueTask.FromResult(new TransferFile(new System.IO.MemoryStream(), "text/html"));
            }
            """;
        var htmlRun = ServerHarness.GenerateCatalog(badDownloadMedia);
        Expect.That(
            htmlRun.GeneratorDiagnostics.Length > 0,
            "file-download with text/html must fail OT-CAT-067"
        );

        const string missingMaxBytes = """
            namespace Demo;

            [OpenTransportService("files", "v1", "files/.well-known/files", Roles = ["User"])]
            public sealed class FilesService { }

            [OpenTransportEndpoint(typeof(FilesService), "NoMax", "no-max", Method = OpenTransportMethod.Get, Transports = OpenTransportTransports.All)]
            [OpenTransportFile("application/pdf")]
            public sealed class NoMaxEndpoint
            {
                public ValueTask<TransferFile> HandleAsync(CancellationToken cancellationToken) =>
                    ValueTask.FromResult(new TransferFile(new System.IO.MemoryStream(), "application/pdf"));
            }
            """;
        var noMaxRun = ServerHarness.GenerateCatalog(missingMaxBytes);
        Expect.That(
            noMaxRun.GeneratorDiagnostics.Length > 0,
            "file-download without MaxBytes must fail OT-CAT-068"
        );

        // OT-CAT-068: maxFiles MUST NOT be below minFiles (absent maxFiles is 1). One TransferFile is the handler's single file.
        const string badUploadLimits = """
            namespace Demo;

            [DataContract]
            public sealed record Receipt
            {
                [DataMember]
                public required bool Ok { get; init; }
            }

            [OpenTransportService("files", "v1", "files/.well-known/files", Roles = ["User"])]
            public sealed class FilesService { }

            [OpenTransportEndpoint(typeof(FilesService), "BadUpload", "bad-upload", Method = OpenTransportMethod.Post, Transports = OpenTransportTransports.All)]
            [OpenTransportFile("application/pdf", MaxFileBytes = 2048, MaxTotalBytes = 1024, MinFiles = 2, MaxFiles = 1)]
            public sealed class BadUploadEndpoint
            {
                public ValueTask<Receipt> HandleAsync(TransferFile file, CancellationToken cancellationToken) =>
                    ValueTask.FromResult(new Receipt { Ok = true });
            }
            """;
        var badUploadRun = ServerHarness.GenerateCatalog(badUploadLimits);
        Expect.That(
            badUploadRun.GeneratorDiagnostics.Length > 0,
            "file-upload with minFiles above maxFiles must fail OT-CAT-068"
        );
    }

    [Test]
    public void SessionUploadEmitsDataBeforeRequestAndRestUploadGuardsIncomingFault()
    {
        const string source = """
            namespace Demo;

            [DataContract]
            public sealed record Note
            {
                [DataMember]
                public required string Title { get; init; }
            }

            [DataContract]
            public sealed record Receipt
            {
                [DataMember]
                public required bool Ok { get; init; }
            }

            [OpenTransportService("files", "v1", "files/.well-known/files", Roles = ["User"])]
            public sealed class FilesService { }

            [OpenTransportEndpoint(typeof(FilesService), "Stamp", "stamp", Method = OpenTransportMethod.Post, Transports = OpenTransportTransports.All)]
            [OpenTransportFile("text/plain", MaxFileBytes = 1024, MaxTotalBytes = 1024)]
            public sealed class StampEndpoint
            {
                public ValueTask<Receipt> HandleAsync(Note request, TransferFile file, CancellationToken cancellationToken) =>
                    ValueTask.FromResult(new Receipt { Ok = true });
            }
            """;
        var run = ServerHarness.GenerateCatalog(source);
        Expect.That(
            run.GeneratorDiagnostics.Length == 0,
            string.Join("; ", run.GeneratorDiagnostics)
        );
        var generated = string.Join("\n", run.Files.Values);
        Expect.That(
            generated.Contains(
                "FrameType.Message or (byte)global::OpenTransport.Session.FrameType.Data",
                StringComparison.Ordinal
            ),
            "oversized DATA before request must return 413 payload-too-large"
        );
        Expect.That(
            generated.Contains(
                "if (requestFrame.Type == global::OpenTransport.Session.FrameType.Data)",
                StringComparison.Ordinal
            )
                && generated.Contains(
                    "ProblemCodes.FileDetail.DataBeforeHead",
                    StringComparison.Ordinal
                ),
            "DATA before request must return 400 data-before-head"
        );
        Expect.That(
            generated.Contains("if (incomingFault)", StringComparison.Ordinal),
            "REST upload Parts() must guard incomingFault"
        );
    }

    [Test]
    public void UserDefinedTransferFileIsNotMisclassifiedAsSessionTransferFile()
    {
        const string source = """
            namespace Demo;

            [DataContract]
            public sealed record TransferFile
            {
                [DataMember]
                public required string Label { get; init; }
            }

            [OpenTransportService("files", "v1", "files/.well-known/files", Roles = ["User"])]
            public sealed class FilesService { }

            [OpenTransportEndpoint(typeof(FilesService), "BadDownload", "bad", Method = OpenTransportMethod.Get, Transports = OpenTransportTransports.All)]
            [OpenTransportFile("application/pdf", MaxBytes = 1024)]
            public sealed class BadDownloadEndpoint
            {
                public ValueTask<Demo.TransferFile> HandleAsync(CancellationToken cancellationToken) =>
                    ValueTask.FromResult(new Demo.TransferFile { Label = "x" });
            }
            """;
        var run = ServerHarness.GenerateCatalog(source);
        Expect.That(
            run.GeneratorDiagnostics.Any(d => d.Id == "OTSV0003"),
            "user-defined Demo.TransferFile must not be accepted as OpenTransport.Session.TransferFile"
        );
    }
}
