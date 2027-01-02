// Copyright (c) 2026 Objective Holdings Inc.
// SPDX-License-Identifier: LicenseRef-Objective-Holdings-SAL-1.0
// Source-available, not open source. Use is subject to LICENSE.md in the repository root.
using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using OpenTransport.ClientGenerator.Catalog;
using OpenTransport.ClientGenerator.Config;

namespace OpenTransport.ClientGenerator.Emit;

/// <summary>
/// Writes the session catalog, typed hub stubs, dispatcher, record hubs and clients of a checked catalog.
/// Order of names is ordinal, so a second run is identical.
/// </summary>
internal static partial class ServiceEmitter
{
    private const string S = "global::OpenTransport.Session";
    private const string Ser = "global::OpenTransport.Serialization";
    private const string Gen = "global::OpenTransport.Serialization.Generated";
    private const string Sys = "global::System";
    private const string Tasks = "global::System.Threading.Tasks";
    private const string Threading = "global::System.Threading";
    private const string Coll = "global::System.Collections.Generic";
    private const string Buffers = "global::System.Buffers";
    private const string CancelAttr =
        "[global::System.Runtime.CompilerServices.EnumeratorCancellation]";
    private const string AsyncEnum = "global::System.Threading.Tasks.TaskAsyncEnumerableExtensions";

    /// <summary>The generated session types, named for file-per-type layout.</summary>
    public static IReadOnlyList<(string Name, string Text)> Entries(
        CatalogModel model,
        GeneratorConfig config
    )
    {
        if (model.Services.Count == 0 || config.Services == ServicesMode.Ignored)
        {
            return [];
        }

        var access = config.PublicTypes ? "public" : "internal";
        var entries = new List<(string Name, string Text)>();
        foreach (var service in model.Services.OrderBy(s => s.Id, StringComparer.Ordinal))
        {
            entries.AddRange(ServiceEntries(service, model, access));
        }

        entries.Sort((x, y) => string.CompareOrdinal(x.Name, y.Name));
        return entries;
    }

    private static IEnumerable<(string Name, string Text)> ServiceEntries(
        ServiceDecl service,
        CatalogModel model,
        string access
    )
    {
        var sessionOps = SessionOperations(service, model).ToList();
        if (sessionOps.Count == 0)
        {
            yield break;
        }

        var serviceName = ServiceModel.Pascal(service.Id);
        var catalogName = serviceName + "Catalog";
        var dispatcherName = serviceName + "Dispatcher";
        var bindingsName = serviceName + "Bindings";
        var dispatchable = sessionOps
            .Where(o => o.Operation.Shape != "push" && !o.IsRecordOpen)
            .ToList();
        var hubs = service.Hubs.OrderBy(h => h.Id, StringComparer.Ordinal).ToList();

        yield return (
            catalogName,
            CatalogText(service, catalogName, model.Version, access, sessionOps)
        );
        yield return (
            dispatcherName,
            DispatcherText(model, service, catalogName, dispatcherName, access, dispatchable)
        );
        yield return (
            bindingsName,
            BindingsText(model, service, catalogName, dispatcherName, bindingsName, access, hubs)
        );

        var serviceLevel = dispatchable.Where(o => o.Hub is null).ToList();
        if (serviceLevel.Count > 0)
        {
            yield return (
                serviceName + "Service",
                StubText(serviceName + "Service", access, serviceLevel, isHub: false)
            );
            yield return (
                serviceName + "Client",
                ClientText(
                    model,
                    serviceName + "Client",
                    catalogName,
                    access,
                    serviceLevel,
                    hub: null
                )
            );
        }

        foreach (var hub in hubs)
        {
            var hubName = ServiceModel.Pascal(hub.Id);
            var hubOps = dispatchable.Where(o => o.Hub == hub).ToList();
            if (hubOps.Count > 0)
            {
                yield return (
                    hubName + "Hub",
                    StubText(hubName + "Hub", access, hubOps, isHub: true)
                );
            }

            yield return (
                hubName + "HubClient",
                ClientText(model, hubName + "HubClient", catalogName, access, hubOps, hub)
            );
            if (hub.Record is not null)
            {
                yield return (
                    hubName + "RecordHub",
                    RecordHubText(model, hubName + "RecordHub", catalogName, access, hub)
                );
            }
        }
    }

    /// <summary>
    /// Full names of the service and hub classes emitted for <paramref name="model"/> under
    /// <paramref name="configNamespace"/>, using the same conditions as <see cref="Entries"/>.
    /// </summary>
    public static IEnumerable<string> GeneratedTypeNames(CatalogModel model, string configNamespace)
    {
        foreach (var service in model.Services.OrderBy(s => s.Id, StringComparer.Ordinal))
        {
            var sessionOps = SessionOperations(service, model).ToList();
            if (sessionOps.Count == 0)
            {
                continue;
            }

            var serviceName = ServiceModel.Pascal(service.Id);
            yield return configNamespace + "." + serviceName + "Catalog";
            yield return configNamespace + "." + serviceName + "Dispatcher";
            yield return configNamespace + "." + serviceName + "Bindings";

            var dispatchable = sessionOps
                .Where(o => o.Operation.Shape != "push" && !o.IsRecordOpen)
                .ToList();
            if (dispatchable.Any(o => o.Hub is null))
            {
                yield return configNamespace + "." + serviceName + "Service";
                yield return configNamespace + "." + serviceName + "Client";
            }

            foreach (var hub in service.Hubs.OrderBy(h => h.Id, StringComparer.Ordinal))
            {
                var hubName = ServiceModel.Pascal(hub.Id);
                if (dispatchable.Any(o => o.Hub == hub))
                {
                    yield return configNamespace + "." + hubName + "Hub";
                }

                yield return configNamespace + "." + hubName + "HubClient";
                if (hub.Record is not null)
                {
                    yield return configNamespace + "." + hubName + "RecordHub";
                    yield return configNamespace + "." + hubName + "RecordHandle";
                }
            }
        }
    }

    private sealed record SessionOp(
        OperationDecl Operation,
        HubDecl? Hub,
        bool IsRecordOpen,
        string Constant,
        CatalogModel Model
    );

    private static IEnumerable<SessionOp> SessionOperations(ServiceDecl service, CatalogModel model)
    {
        foreach (var op in service.Operations.Where(o => o.OnSession))
        {
            yield return new SessionOp(op, null, false, ConstName(null, op.Name), model);
        }

        foreach (var hub in service.Hubs)
        {
            foreach (var op in hub.Operations.Where(o => o.OnSession))
            {
                var recordOpen =
                    hub.Record is not null && op.Name == "Open" && op.Shape == "duplex";
                yield return new SessionOp(op, hub, recordOpen, ConstName(hub.Id, op.Name), model);
            }
        }
    }

    private static string CatalogText(
        ServiceDecl service,
        string catalogName,
        string version,
        string access,
        IReadOnlyList<SessionOp> sessionOps
    )
    {
        var code = new CodeBuilder();
        code.Line($"/// <summary>The session operations of service <c>{service.Id}</c>.</summary>");
        code.Open($"{access} sealed class {catalogName} : {S}.IOperationCatalog");
        code.Line("/// <summary>Catalog <c>info.version</c> written in <c>HELLO</c>.</summary>");
        code.Line($"public const string Version = {DtoEmitter.CSharpString(version)};");
        foreach (var op in sessionOps)
        {
            code.Line($"/// <summary>The composed path of <c>{op.Operation.Name}</c>.</summary>");
            code.Line(
                $"public const string {op.Constant} = {DtoEmitter.CSharpString(op.Operation.ComposedPath)};"
            );
        }

        foreach (var hub in service.Hubs.OrderBy(h => h.Id, StringComparer.Ordinal))
        {
            var hubConst = HubPathConst(hub.Id);
            code.Line($"/// <summary>The hub path of <c>{hub.Id}</c>.</summary>");
            code.Line(
                $"public const string {hubConst} = {DtoEmitter.CSharpString(hub.ComposedPath)};"
            );
            if (HubHasPush(hub))
            {
                code.Line(
                    $"/// <summary>The client channel of <c>{hub.Id}</c> (OT-SES-610).</summary>"
                );
                code.Line(
                    $"public const string {HubClientConst(hub.Id)} = {DtoEmitter.CSharpString(hub.ClientChannelPath)};"
                );
            }
        }

        code.Line($"string {S}.IOperationCatalog.Version => Version;");
        code.Line("/// <summary>Looks up one operation by its composed path.</summary>");
        code.Open($"public bool TryGet(string key, out {S}.OperationDescriptor? operation)");
        code.Line("return Operations.TryGetValue(key, out operation);");
        code.Close();
        code.Open(
            $"private static readonly {Coll}.Dictionary<string, {S}.OperationDescriptor> Operations = new({Sys}.StringComparer.Ordinal)"
        );
        var descriptors = new List<string>();
        foreach (var op in sessionOps)
        {
            descriptors.Add(Descriptor(op));
        }

        foreach (var hub in service.Hubs.OrderBy(h => h.Id, StringComparer.Ordinal))
        {
            if (!HubHasPush(hub))
            {
                continue;
            }

            var hubConst = HubPathConst(hub.Id);
            var clientConst = HubClientConst(hub.Id);
            var roles = RolesLiteral(hub.Roles);
            descriptors.Add(
                $"[{clientConst}] = new({clientConst}, {S}.CallShape.ClientChannel, [], {roles}, {hubConst})"
            );
        }

        for (var i = 0; i < descriptors.Count; i++)
        {
            code.Line(descriptors[i] + (i == descriptors.Count - 1 ? string.Empty : ","));
        }

        code.Close();
        code.Line(";");
        code.Close();
        return code.ToString();
    }

    private static string Descriptor(SessionOp op)
    {
        var shape = op.Operation.Shape switch
        {
            "unary" => "Unary",
            "server-stream" => "ServerStream",
            "client-stream" => "ClientStream",
            "duplex" => "Duplex",
            "push" => "Push",
            "file-download" => "FileDownload",
            "file-upload" => "FileUpload",
            _ => throw new ArgumentOutOfRangeException(nameof(op)),
        };
        var slots = string.Join(
            ", ",
            op.Operation.Parameters.Select(p =>
            {
                var info = SlotOf(p.Type, op.IsRecordOpen, op.Model)!.Value;
                return $"new {S}.ParameterSlot({DtoEmitter.CSharpString(p.Name)}, {S}.SlotKind.{info.Kind})";
            })
        );
        var roles = RolesLiteral(op.Operation.Roles);
        var hub = op.Hub is null ? string.Empty : ", " + HubPathConst(op.Hub.Id);
        var record = op.IsRecordOpen ? ", recordHub: true" : string.Empty;
        var problems =
            op.Operation.Problems.Count == 0
                ? "[]"
                : "["
                    + string.Join(
                        ", ",
                        op.Operation.Problems.Select(p => p.ToString(CultureInfo.InvariantCulture))
                    )
                    + "]";
        var file = string.Empty;
        if (op.Operation.File is { } f)
        {
            var media = string.Join(", ", f.MediaTypes.Select(DtoEmitter.CSharpString));
            if (op.Operation.Shape == "file-download")
            {
                var disp = f.Disposition == "inline" ? "Inline" : "Attachment";
                file =
                    $", file: {S}.FileContract.ForDownload([{media}], {f.MaxFileBytes.ToString(CultureInfo.InvariantCulture)}L, {S}.FileDisposition.{disp})";
            }
            else
            {
                file =
                    $", file: {S}.FileContract.ForUpload([{media}], {f.MaxFileBytes.ToString(CultureInfo.InvariantCulture)}L, {f.MaxTotalBytes.ToString(CultureInfo.InvariantCulture)}L, {f.MinFiles.ToString(CultureInfo.InvariantCulture)}, {f.MaxFiles.ToString(CultureInfo.InvariantCulture)})";
            }
        }

        return $"[{op.Constant}] = new({op.Constant}, {S}.CallShape.{shape}, [{slots}], {roles}{hub}{record}, problems: {problems}{file})";
    }

    private static string RolesLiteral(IReadOnlyList<string>? roles) =>
        roles is null ? "null"
        : roles.Count == 0 ? "[]"
        : "[" + string.Join(", ", roles.Select(DtoEmitter.CSharpString)) + "]";

    private static string StubText(
        string stubName,
        string access,
        IReadOnlyList<SessionOp> ops,
        bool isHub
    )
    {
        var code = new CodeBuilder();
        code.Line(
            isHub
                ? "/// <summary>The typed server stub of this hub. A host subclasses it and passes the instance to the generated dispatcher.</summary>"
                : "/// <summary>The typed server stub of this service's own operations.</summary>"
        );
        code.Open($"{access} abstract class {stubName}");
        foreach (var op in ops.OrderBy(o => o.Operation.Name, StringComparer.Ordinal))
        {
            MethodSignature(code, op);
        }

        code.Close();
        return code.ToString();
    }

    private static void MethodSignature(CodeBuilder code, SessionOp op)
    {
        var name = Ident(op.Operation.Name) + "Async";
        var parameters = PathParameters(op);
        var request = op.Operation.Request;
        var response =
            op.Operation.Shape == "file-download"
                ? $"{S}.TransferFile"
                : CSharpType(op.Model, op.Operation.Response);
        var call = $"{S}.OperationCall call";
        var cancel = $"{Threading}.CancellationToken cancellationToken";
        var problems =
            op.Operation.Problems.Count == 0
                ? "none listed"
                : string.Join(", ", op.Operation.Problems);
        switch (op.Operation.Shape)
        {
            case "unary":
                if (request is not null)
                {
                    parameters.Add($"{CSharpType(op.Model, request)} request");
                }

                parameters.Add(call);
                parameters.Add(cancel);
                code.Line(
                    $"/// <summary>Handles <c>{op.Operation.Name}</c>. Catalog problems: {problems}.</summary>"
                );
                code.Line(
                    $"public abstract {Tasks}.Task<{response}> {name}({string.Join(", ", parameters)});"
                );
                break;
            case "server-stream":
                parameters.Add($"{CSharpType(op.Model, request!)} request");
                parameters.Add(call);
                parameters.Add(cancel);
                code.Line(
                    $"/// <summary>Handles <c>{op.Operation.Name}</c>. Catalog problems: {problems}.</summary>"
                );
                code.Line(
                    $"public abstract {Coll}.IAsyncEnumerable<{response}> {name}({string.Join(", ", parameters)});"
                );
                break;
            case "client-stream":
                parameters.Add(
                    $"{Coll}.IAsyncEnumerable<{CSharpType(op.Model, request!)}> request"
                );
                parameters.Add(call);
                parameters.Add(cancel);
                code.Line(
                    $"/// <summary>Handles <c>{op.Operation.Name}</c>. Catalog problems: {problems}.</summary>"
                );
                code.Line(
                    $"public abstract {Tasks}.Task<{response}> {name}({string.Join(", ", parameters)});"
                );
                break;
            case "duplex":
                parameters.Add(
                    $"{Coll}.IAsyncEnumerable<{CSharpType(op.Model, request!)}> request"
                );
                parameters.Add(call);
                parameters.Add(cancel);
                code.Line(
                    $"/// <summary>Handles <c>{op.Operation.Name}</c>. Catalog problems: {problems}.</summary>"
                );
                code.Line(
                    $"public abstract {Coll}.IAsyncEnumerable<{response}> {name}({string.Join(", ", parameters)});"
                );
                break;
            case "file-download":
                if (request is not null)
                {
                    parameters.Add($"{CSharpType(op.Model, request)} request");
                }

                parameters.Add(call);
                parameters.Add(cancel);
                code.Line(
                    $"/// <summary>Handles <c>{op.Operation.Name}</c>. Catalog problems: {problems}.</summary>"
                );
                code.Line(
                    $"public abstract {Tasks}.Task<{S}.TransferFile> {name}({string.Join(", ", parameters)});"
                );
                break;
            case "file-upload":
                if (request is not null)
                {
                    parameters.Add($"{CSharpType(op.Model, request)} request");
                }

                parameters.Add(
                    TakesOneFile(op)
                        ? $"{S}.TransferFile file"
                        : $"{Coll}.IAsyncEnumerable<{S}.TransferFile> files"
                );
                parameters.Add(call);
                parameters.Add(cancel);
                code.Line(
                    $"/// <summary>Handles <c>{op.Operation.Name}</c>. Catalog problems: {problems}.</summary>"
                );
                code.Line(
                    $"public abstract {Tasks}.Task<{response}> {name}({string.Join(", ", parameters)});"
                );
                break;
            default:
                break;
        }
    }

    private static List<string> PathParameters(SessionOp op) =>
        [
            .. op.Operation.Parameters.Select(p =>
                $"{CSharpType(op.Model, op.IsRecordOpen && p.Name == "id" ? "nullable<uuid>" : p.Type)} {Ident(p.Name)}"
            ),
        ];

    /// <summary>
    /// A <c>file-upload</c> whose catalog file input has <c>MaxFiles</c> 1 takes one <c>TransferFile</c>; a larger
    /// <c>MaxFiles</c> takes an <c>IAsyncEnumerable</c> of them.
    /// </summary>
    private static bool TakesOneFile(SessionOp op) => op.Operation.File?.MaxFiles is not > 1;

    /// <summary>The argument names of the path parameters and the request, in the order of <see cref="PathParameters"/>.</summary>
    private static List<string> CallArguments(SessionOp op)
    {
        var arguments = op.Operation.Parameters.Select(p => Ident(p.Name)).ToList();
        if (op.Operation.Request is not null)
        {
            arguments.Add("request");
        }

        return arguments;
    }

    /// <summary>The frame type of one file part (OT-SES-113, OT-SES-114): a chunk is <c>DATA</c>, a head a <c>MESSAGE</c>.</summary>
    private static string FrameTypeOf(string part) =>
        $"{part} is {S}.FilePart.Chunk ? {S}.FrameType.Data : {S}.FrameType.Message";

    private static string DispatcherText(
        CatalogModel model,
        ServiceDecl service,
        string catalogName,
        string dispatcherName,
        string access,
        IReadOnlyList<SessionOp> dispatchable
    )
    {
        var code = new CodeBuilder();
        var fields = new List<(string Type, string Name, string Param)>();
        var serviceLevel = dispatchable.Where(o => o.Hub is null).ToList();
        if (serviceLevel.Count > 0)
        {
            var type = ServiceModel.Pascal(service.Id) + "Service";
            fields.Add((type, "_service", "service"));
        }

        foreach (var hub in service.Hubs.OrderBy(h => h.Id, StringComparer.Ordinal))
        {
            if (dispatchable.All(o => o.Hub != hub))
            {
                continue;
            }

            var type = ServiceModel.Pascal(hub.Id) + "Hub";
            var param = Ident(char.ToLowerInvariant(type[0]) + type[1..]);
            fields.Add((type, "_" + param.TrimStart('@'), param));
        }

        code.Line(
            "/// <summary>Dispatches accepted calls to the typed stubs. No reflection.</summary>"
        );
        code.Open($"{access} sealed class {dispatcherName} : {S}.IOperationHandler");
        foreach (var field in fields)
        {
            code.Line($"private readonly {field.Type} {field.Name};");
        }

        var ctorParams = string.Join(", ", fields.Select(f => $"{f.Type} {f.Param}"));
        code.Line("/// <summary>Binds the typed stubs this dispatcher calls.</summary>");
        code.Open($"public {dispatcherName}({ctorParams})");
        foreach (var field in fields)
        {
            code.Line($"{Sys}.ArgumentNullException.ThrowIfNull({field.Param});");
            code.Line($"{field.Name} = {field.Param};");
        }

        code.Close();
        code.Line(
            "/// <summary>Dispatches one accepted call to the matching stub method.</summary>"
        );
        code.Open(
            $"public async {Tasks}.ValueTask HandleAsync({S}.OperationCall operation, {Threading}.CancellationToken cancellationToken)"
        );
        code.Line($"{Sys}.ArgumentNullException.ThrowIfNull(operation);");
        foreach (var op in dispatchable.OrderBy(o => o.Constant, StringComparer.Ordinal))
        {
            code.Open($"if (operation.Operation.Key == {catalogName}.{op.Constant})");
            code.Line(
                $"await Handle{op.Constant}Async(operation, cancellationToken).ConfigureAwait(false);"
            );
            code.Line("return;");
            code.Close();
        }

        code.Line(
            $"await operation.WriteProblemAsync({S}.ProblemCodes.UnknownOperation, cancellationToken).ConfigureAwait(false);"
        );
        code.Close();
        foreach (var op in dispatchable.OrderBy(o => o.Constant, StringComparer.Ordinal))
        {
            HandleMethod(code, op, fields);
        }

        FrameHelpers(code, dispatchable.Any(o => o.Operation.Shape == "client-stream"));
        WireHelpers(model, code, TypesOf(dispatchable));
        code.Close();
        return code.ToString();
    }

    private static void HandleMethod(
        CodeBuilder code,
        SessionOp op,
        IReadOnlyList<(string Type, string Name, string Param)> fields
    )
    {
        var stub = op.Hub is null
            ? fields.Single(f => f.Type.EndsWith("Service", StringComparison.Ordinal)).Name
            : fields.Single(f => f.Type == ServiceModel.Pascal(op.Hub.Id) + "Hub").Name;
        var method = Ident(op.Operation.Name) + "Async";
        code.Open(
            $"private async {Tasks}.ValueTask Handle{op.Constant}Async({S}.OperationCall operation, {Threading}.CancellationToken cancellationToken)"
        );
        for (var i = 0; i < op.Operation.Parameters.Count; i++)
        {
            var p = op.Operation.Parameters[i];
            var info = SlotOf(p.Type, op.IsRecordOpen, op.Model)!.Value;
            code.Line(
                $"var {Ident(p.Name)}Slot = operation.Open.Parameters[{i.ToString(CultureInfo.InvariantCulture)}].Value;"
            );
            ReadSlot(code, Ident(p.Name), info);
        }

        switch (op.Operation.Shape)
        {
            case "unary":
                UnaryHandle(code, op, stub, method);
                break;
            case "server-stream":
                ServerStreamHandle(code, op, stub, method);
                break;
            case "client-stream":
                ClientStreamHandle(code, op, stub, method);
                break;
            case "duplex":
                DuplexHandle(code, op, stub, method);
                break;
            case "file-download":
                FileDownloadHandle(code, op, stub, method);
                break;
            case "file-upload":
                FileUploadHandle(code, op, stub, method);
                break;
            default:
                break;
        }

        code.Close();
    }

    private static void ReadSlot(CodeBuilder code, string name, SlotInfo info)
    {
        if (info.Kind == SlotKindName.NullableUuid)
        {
            code.Line($"{Sys}.Guid? {name};");
            code.Open($"if ({name}Slot is {S}.SlotValue.UuidValue {name}Uuid)");
            code.Line($"{name} = {name}Uuid.Value;");
            code.Close();
            code.Open($"else if ({name}Slot is {S}.SlotValue.NullValue)");
            code.Line($"{name} = null;");
            code.Close();
            code.Open("else");
            code.Line(
                $"await operation.WriteProblemAsync({S}.ProblemCodes.Create(400, \"invalid-data\", {Ser}.WireReasonExtensions.ToCode({Ser}.WireReason.WrongType)), cancellationToken).ConfigureAwait(false);"
            );
            code.Line("return;");
            code.Close();
            return;
        }

        var pattern = $"{S}.SlotValue.{SlotValueType(info.Kind)} {name}Value";
        code.Open($"if ({name}Slot is not {pattern})");
        code.Line(
            $"await operation.WriteProblemAsync({S}.ProblemCodes.Create(400, \"invalid-data\", {Ser}.WireReasonExtensions.ToCode({name}Slot is {S}.SlotValue.NullValue ? {Ser}.WireReason.NullNotAllowed : {Ser}.WireReason.WrongType)), cancellationToken).ConfigureAwait(false);"
        );
        code.Line("return;");
        code.Close();
        if (info.EnumName is { } enumName)
        {
            code.Line($"var {name} = ({enumName}){name}Value.Value;");
            return;
        }

        code.Line($"var {name} = {name}Value.Value;");
    }

    private static void FileDownloadHandle(
        CodeBuilder code,
        SessionOp op,
        string stub,
        string method
    )
    {
        var expect = op.Operation.Request is not null;
        code.Line(
            $"var requestBytes = await DrainUnaryAsync(operation, {(expect ? "true" : "false")}, cancellationToken).ConfigureAwait(false);"
        );
        code.Open("if (requestBytes is null)");
        code.Line("return;");
        code.Close();
        var args = PathArgs(op);
        if (expect)
        {
            code.Line($"{CSharpType(op.Model, op.Operation.Request!)} request;");
            code.Line("var requestReason = Read(operation.Codec, requestBytes, out request);");
            code.Line(
                "operation.ReleaseRetained((int)(requestBytes.Length + 64 * CountValues(operation.Codec, requestBytes)));"
            );
            code.Open($"if (requestReason != {Ser}.WireReason.None)");
            code.Line(
                $"await operation.WriteProblemAsync({S}.ProblemCodes.Create(400, \"invalid-data\", {Ser}.WireReasonExtensions.ToCode(requestReason)), cancellationToken).ConfigureAwait(false);"
            );
            code.Line("return;");
            code.Close();
            args.Add("request");
        }

        args.Add("operation");
        args.Add("cancellationToken");
        code.Open("try");
        ReturnIfInputWithheld(code);
        code.Line(
            $"var fileResult = await {stub}.{method}({string.Join(", ", args)}).ConfigureAwait(false);"
        );
        // WriteDownloadAsync releases the chunk source of a call that ended while the handler ran.
        code.Line(
            $"await {S}.SessionFileStream.WriteDownloadAsync(operation, fileResult, operation.FileMessageLimitBytes, cancellationToken).ConfigureAwait(false);"
        );
        code.Close();
        StubFaults(code);
    }

    private static void FileUploadHandle(CodeBuilder code, SessionOp op, string stub, string method)
    {
        var expect = op.Operation.Request is not null;
        var args = PathArgs(op);
        if (expect)
        {
            code.Line($"{CSharpType(op.Model, op.Operation.Request!)} request = default!;");
            code.Open("while (true)");
            code.Line(
                "var requestRaw = await operation.Stream.ReadAsync(cancellationToken).ConfigureAwait(false);"
            );
            code.Open("if (requestRaw.Length == 0)");
            code.Open("if (operation.Stream.PeerReset is not null)");
            code.Line("return;");
            code.Close();
            code.Line(
                $"await operation.Stream.ResetAsync({S}.StreamResetCode.FrameError, cancellationToken).ConfigureAwait(false);"
            );
            code.Line("return;");
            code.Close();
            code.Line(
                $"var requestFrameReason = {S}.FrameCodec.TryRead(requestRaw.Span, operation.Transport, operation.FileMessageLimitBytes, out var requestFrame, out var requestConsumed);"
            );
            code.Open($"if (requestFrameReason == {S}.FrameReason.FrameTooLarge)");
            code.Open(
                $"if (requestRaw.Span[0] is (byte){S}.FrameType.Message or (byte){S}.FrameType.Data)"
            );
            code.Line(
                $"await operation.WriteProblemAsync({S}.ProblemCodes.PayloadTooLarge, cancellationToken).ConfigureAwait(false);"
            );
            code.Close();
            code.Open("else");
            code.Line(
                $"await operation.Stream.ResetAsync({S}.StreamResetCode.TooLarge, cancellationToken).ConfigureAwait(false);"
            );
            code.Close();
            code.Line("return;");
            code.Close();
            code.Open("if (operation.Stream.PeerReset is not null && requestFrame is null)");
            code.Line("return;");
            code.Close();
            code.Open(
                $"if (requestFrameReason != {S}.FrameReason.None || requestFrame is null || requestConsumed != requestRaw.Length)"
            );
            code.Line(
                $"await operation.Stream.ResetAsync({S}.StreamResetCode.FrameError, cancellationToken).ConfigureAwait(false);"
            );
            code.Line("return;");
            code.Close();
            code.Open($"if (requestFrame.Type == {S}.FrameType.Data)");
            code.Line(
                $"await operation.WriteProblemAsync({S}.ProblemCodes.Create(400, \"invalid-data\", {S}.ProblemCodes.FileDetail.DataBeforeHead), cancellationToken).ConfigureAwait(false);"
            );
            code.Line("return;");
            code.Close();
            code.Open($"if (requestFrame.Type != {S}.FrameType.Message)");
            code.Line(
                $"await operation.Stream.ResetAsync({S}.StreamResetCode.FrameError, cancellationToken).ConfigureAwait(false);"
            );
            code.Line("return;");
            code.Close();
            code.Line(
                "var requestReason = Read(operation.Codec, requestFrame.Payload.Span, out request);"
            );
            code.Open($"if (requestReason != {Ser}.WireReason.None)");
            code.Line(
                $"await operation.WriteProblemAsync({S}.ProblemCodes.Create(400, \"invalid-data\", {Ser}.WireReasonExtensions.ToCode(requestReason)), cancellationToken).ConfigureAwait(false);"
            );
            code.Line("return;");
            code.Close();
            code.Line("break;");
            code.Close();
            args.Add("request");
        }

        code.Line(
            $"var judge = new {S}.FileTransferJudge(operation.Operation.File!, isDownload: false);"
        );
        code.Line("var incomingFault = false;");
        code.Line($"{Sys}.OperationCanceledException? incomingAbort = null;");
        code.Line("var sawEnd = false;");
        code.Line($"{Tasks}.Task<{Sys}.ReadOnlyMemory<byte>>? pendingRead = null;");
        code.Open(
            $"async {Coll}.IAsyncEnumerable<{S}.FilePart> Parts({CancelAttr} {Threading}.CancellationToken ct)"
        );
        code.Open("if (incomingFault)");
        code.Line($"incomingAbort ??= new {Sys}.OperationCanceledException();");
        code.Line("throw incomingAbort;");
        code.Close();
        code.Open("if (sawEnd)");
        code.Line("yield break;");
        code.Close();
        code.Open("while (true)");
        code.Open("if (ct != cancellationToken && !cancellationToken.IsCancellationRequested)");
        code.Line("ct.ThrowIfCancellationRequested();");
        code.Close();
        code.Line("pendingRead ??= operation.Stream.ReadAsync(cancellationToken).AsTask();");
        code.Line(
            "var incoming = await (ct.CanBeCanceled && ct != cancellationToken && !cancellationToken.IsCancellationRequested ? pendingRead.WaitAsync(ct) : pendingRead).ConfigureAwait(false);"
        );
        code.Line("pendingRead = null;");
        code.Open("if (incoming.Length == 0)");
        code.Line("incomingFault = true;");
        code.Open("if (operation.Stream.PeerReset is null)");
        code.Line(
            $"await operation.Stream.ResetAsync({S}.StreamResetCode.FrameError, cancellationToken).ConfigureAwait(false);"
        );
        code.Close();
        code.Line($"incomingAbort ??= new {Sys}.OperationCanceledException();");
        code.Line("throw incomingAbort;");
        code.Close();
        code.Line(
            $"var frameReason = {S}.FrameCodec.TryRead(incoming.Span, operation.Transport, operation.FileMessageLimitBytes, out var frame, out var consumed);"
        );
        code.Open($"if (frameReason == {S}.FrameReason.FrameTooLarge)");
        code.Line("incomingFault = true;");
        code.Open(
            $"if (incoming.Span[0] is (byte){S}.FrameType.Message or (byte){S}.FrameType.Data)"
        );
        code.Line(
            $"await operation.WriteProblemAsync({S}.ProblemCodes.PayloadTooLarge, cancellationToken).ConfigureAwait(false);"
        );
        code.Close();
        code.Open("else");
        code.Line(
            $"await operation.Stream.ResetAsync({S}.StreamResetCode.TooLarge, cancellationToken).ConfigureAwait(false);"
        );
        code.Close();
        code.Line($"incomingAbort ??= new {Sys}.OperationCanceledException();");
        code.Line("throw incomingAbort;");
        code.Close();
        code.Open("if (operation.Stream.PeerReset is not null && frame is null)");
        code.Line("incomingFault = true;");
        code.Line($"incomingAbort ??= new {Sys}.OperationCanceledException();");
        code.Line("throw incomingAbort;");
        code.Close();
        code.Open(
            $"if (frameReason != {S}.FrameReason.None || frame is null || consumed != incoming.Length)"
        );
        code.Line("incomingFault = true;");
        code.Line(
            $"await operation.Stream.ResetAsync({S}.StreamResetCode.FrameError, cancellationToken).ConfigureAwait(false);"
        );
        code.Line($"incomingAbort ??= new {Sys}.OperationCanceledException();");
        code.Line("throw incomingAbort;");
        code.Close();
        code.Open($"if (frame.Type == {S}.FrameType.End)");
        code.Open("if (judge.OnEnd() is { } endFault)");
        code.Line("incomingFault = true;");
        code.Line(
            "await operation.WriteProblemAsync(endFault, cancellationToken).ConfigureAwait(false);"
        );
        code.Line($"incomingAbort ??= new {Sys}.OperationCanceledException();");
        code.Line("throw incomingAbort;");
        code.Close();
        code.Line("sawEnd = true;");
        code.Line("yield break;");
        code.Close();
        code.Line($"{S}.FilePart part;");
        code.Open($"if (frame.Type == {S}.FrameType.Data)");
        code.Line($"part = new {S}.FilePart.Chunk(frame.Payload);");
        code.Close();
        code.Open($"else if (frame.Type == {S}.FrameType.Message)");
        code.Line(
            $"var partReason = {S}.ProtocolCodec.ReadFilePart(operation.Codec, frame.Payload.Span, out var head);"
        );
        code.Open($"if (partReason != {Ser}.WireReason.None || head is null)");
        code.Line("incomingFault = true;");
        code.Line(
            $"await operation.WriteProblemAsync({S}.ProblemCodes.Create(400, \"invalid-data\", {Ser}.WireReasonExtensions.ToCode(partReason == {Ser}.WireReason.None ? {Ser}.WireReason.WrongType : partReason)), cancellationToken).ConfigureAwait(false);"
        );
        code.Line($"incomingAbort ??= new {Sys}.OperationCanceledException();");
        code.Line("throw incomingAbort;");
        code.Close();
        code.Line("part = head;");
        code.Close();
        code.Open("else");
        code.Line("incomingFault = true;");
        code.Line(
            $"await operation.Stream.ResetAsync({S}.StreamResetCode.FrameError, cancellationToken).ConfigureAwait(false);"
        );
        code.Line($"incomingAbort ??= new {Sys}.OperationCanceledException();");
        code.Line("throw incomingAbort;");
        code.Close();
        code.Open("if (judge.OnPart(part) is { } partFault)");
        code.Line("incomingFault = true;");
        code.Line(
            "await operation.WriteProblemAsync(partFault, cancellationToken).ConfigureAwait(false);"
        );
        code.Line($"incomingAbort ??= new {Sys}.OperationCanceledException();");
        code.Line("throw incomingAbort;");
        code.Close();
        code.Line("yield return part;");
        code.Close();
        code.Close();
        if (TakesOneFile(op))
        {
            // One file: the first of the upload, read to the handler; the rest of the upload is judged by Parts (OT-SES-325).
            code.Line(
                $"await using var uploads = {S}.SessionFileStream.OpenUpload(Parts(cancellationToken), cancellationToken).GetAsyncEnumerator(cancellationToken);"
            );
            code.Open("if (!await uploads.MoveNextAsync().ConfigureAwait(false))");
            code.Line(
                $"throw new {Sys}.InvalidOperationException({S}.ProblemCodes.FileDetail.TooFewFiles);"
            );
            code.Close();
            code.Line("var file = uploads.Current;");
            args.Add("file");
        }
        else
        {
            code.Line(
                $"var files = {S}.SessionFileStream.OpenUpload(Parts(cancellationToken), cancellationToken);"
            );
            args.Add("files");
        }

        args.Add("operation");
        args.Add("cancellationToken");
        code.Open("try");
        ReturnIfInputWithheld(code);
        code.Line(
            $"var response = await {stub}.{method}({string.Join(", ", args)}).ConfigureAwait(false);"
        );
        code.Open("if (incomingFault || operation.ServerEnded)");
        code.Line("return;");
        code.Close();
        code.Open("if (!sawEnd)");
        code.Open(
            $"await foreach (var _ in {AsyncEnum}.ConfigureAwait(Parts(cancellationToken), false))"
        );
        code.Close();
        code.Open("if (incomingFault || !sawEnd || operation.ServerEnded)");
        code.Line("return;");
        code.Close();
        code.Close();
        WriteResponse(code, "response");
        code.Close();
        StubFaults(code, hasIncomingFault: true);
        code.Open("finally");
        code.Open("if (pendingRead is not null)");
        code.Line(
            $"_ = pendingRead.ContinueWith(static t => _ = t.Exception, {Threading}.CancellationToken.None, {Tasks}.TaskContinuationOptions.OnlyOnFaulted | {Tasks}.TaskContinuationOptions.ExecuteSynchronously, {Tasks}.TaskScheduler.Default);"
        );
        code.Close();
        code.Close();
    }

    private static void UnaryHandle(CodeBuilder code, SessionOp op, string stub, string method)
    {
        var expect = op.Operation.Request is not null;
        code.Line(
            $"var requestBytes = await DrainUnaryAsync(operation, {(expect ? "true" : "false")}, cancellationToken).ConfigureAwait(false);"
        );
        code.Open("if (requestBytes is null)");
        code.Line("return;");
        code.Close();
        var args = PathArgs(op);
        if (expect)
        {
            code.Line($"{CSharpType(op.Model, op.Operation.Request!)} request;");
            code.Line($"var requestReason = Read(operation.Codec, requestBytes, out request);");
            code.Line(
                "operation.ReleaseRetained((int)(requestBytes.Length + 64 * CountValues(operation.Codec, requestBytes)));"
            );
            code.Open($"if (requestReason != {Ser}.WireReason.None)");
            code.Line(
                $"await operation.WriteProblemAsync({S}.ProblemCodes.Create(400, \"invalid-data\", {Ser}.WireReasonExtensions.ToCode(requestReason)), cancellationToken).ConfigureAwait(false);"
            );
            code.Line("return;");
            code.Close();
            args.Add("request");
        }

        args.Add("operation");
        args.Add("cancellationToken");
        code.Open("try");
        ReturnIfInputWithheld(code);
        code.Line(
            $"var response = await {stub}.{method}({string.Join(", ", args)}).ConfigureAwait(false);"
        );
        code.Open("if (operation.ServerEnded)");
        code.Line("return;");
        code.Close();
        WriteResponse(code, "response");
        code.Close();
        StubFaults(code);
    }

    // OT-SES-266: looked at immediately before every handler call. What made the input go (a revocation, the end of
    // the hold) can come after it was read, while it was decoded or validated.
    private static void WithheldDrop(CodeBuilder code)
    {
        code.Open("if (!operation.TryRetain(0))");
        code.Line("items.Clear();");
        code.Line(
            $"throw new {Sys}.OperationCanceledException(\"The input of the ended session is dropped.\");"
        );
        code.Close();
    }

    private static void ReturnIfInputWithheld(CodeBuilder code)
    {
        code.Open("if (!operation.TryRetain(0))");
        code.Line("return;");
        code.Close();
    }

    private static void ServerStreamHandle(
        CodeBuilder code,
        SessionOp op,
        string stub,
        string method
    )
    {
        code.Line(
            "var requestBytes = await DrainUnaryAsync(operation, true, cancellationToken).ConfigureAwait(false);"
        );
        code.Open("if (requestBytes is null)");
        code.Line("return;");
        code.Close();
        code.Line($"{CSharpType(op.Model, op.Operation.Request!)} request;");
        code.Line($"var requestReason = Read(operation.Codec, requestBytes, out request);");
        code.Line(
            "operation.ReleaseRetained((int)(requestBytes.Length + 64 * CountValues(operation.Codec, requestBytes)));"
        );
        code.Open($"if (requestReason != {Ser}.WireReason.None)");
        code.Line(
            $"await operation.WriteProblemAsync({S}.ProblemCodes.Create(400, \"invalid-data\", {Ser}.WireReasonExtensions.ToCode(requestReason)), cancellationToken).ConfigureAwait(false);"
        );
        code.Line("return;");
        code.Close();
        var args = PathArgs(op);
        args.Add("request");
        args.Add("operation");
        args.Add("cancellationToken");
        code.Open("try");
        ReturnIfInputWithheld(code);
        code.Open(
            $"await foreach (var item in {AsyncEnum}.ConfigureAwait({stub}.{method}({string.Join(", ", args)}), false))"
        );
        WriteItem(code, "item");
        code.Close();
        code.Open("if (!operation.ServerEnded)");
        code.Line("await operation.WriteEndAsync(cancellationToken).ConfigureAwait(false);");
        code.Close();
        code.Close();
        StubFaults(code);
    }

    private static void ClientStreamHandle(
        CodeBuilder code,
        SessionOp op,
        string stub,
        string method
    )
    {
        code.Line(
            $"var messages = new {Coll}.List<{CSharpType(op.Model, op.Operation.Request!)}>();"
        );
        // OT-SES-266: a session that ended before the END leaves the handler the messages that arrived, then the failure.
        code.Line($"{Sys}.Exception? cut = null;");
        code.Open("try");
        code.Open(
            $"if (!await DrainMessagesAsync<{CSharpType(op.Model, op.Operation.Request!)}>(operation, messages, Read, cancellationToken).ConfigureAwait(false))"
        );
        code.Line("return;");
        code.Close();
        code.Close();
        code.Open(
            $"catch ({Sys}.OperationCanceledException ex) when (ex.InnerException is {S}.SessionClosedException)"
        );
        code.Line("cut = ex;");
        code.Close();
        var args = PathArgs(op);
        args.Add("Enumerate(operation, messages, cut)");
        args.Add("operation");
        args.Add("cancellationToken");
        code.Open("try");
        ReturnIfInputWithheld(code);
        code.Line(
            $"var response = await {stub}.{method}({string.Join(", ", args)}).ConfigureAwait(false);"
        );
        code.Open("if (operation.ServerEnded)");
        code.Line("return;");
        code.Close();
        WriteResponse(code, "response");
        code.Close();
        StubFaults(code);
    }

    private static void DuplexHandle(CodeBuilder code, SessionOp op, string stub, string method)
    {
        var requestType = CSharpType(op.Model, op.Operation.Request!);
        code.Line("var incomingFault = false;");
        code.Open(
            $"async {Coll}.IAsyncEnumerable<{requestType}> Incoming({CancelAttr} {Threading}.CancellationToken ct)"
        );
        code.Open("while (true)");
        code.Line("var incoming = await operation.Stream.ReadAsync(ct).ConfigureAwait(false);");
        code.Open("if (incoming.Length == 0)");
        code.Open($"if (operation.Stream.PeerReset is not null)");
        code.Line("yield break;");
        code.Close();
        code.Line("incomingFault = true;");
        code.Line(
            $"await operation.Stream.ResetAsync({S}.StreamResetCode.FrameError, ct).ConfigureAwait(false);"
        );
        code.Line("yield break;");
        code.Close();
        code.Line(
            $"var reason = {S}.FrameCodec.TryRead(incoming.Span, operation.Transport, {S}.SessionLimits.MessagePayload, out var frame, out var consumed);"
        );
        code.Open($"if (reason == {S}.FrameReason.FrameTooLarge)");
        code.Line("incomingFault = true;");
        code.Open($"if (incoming.Span[0] == (byte){S}.FrameType.Message)");
        code.Line(
            $"await operation.WriteProblemAsync({S}.ProblemCodes.PayloadTooLarge, ct).ConfigureAwait(false);"
        );
        code.Close();
        code.Open("else");
        code.Line(
            $"await operation.Stream.ResetAsync({S}.StreamResetCode.TooLarge, ct).ConfigureAwait(false);"
        );
        code.Close();
        code.Line("yield break;");
        code.Close();
        code.Open("if (operation.Stream.PeerReset is not null && frame is null)");
        code.Line("yield break;");
        code.Close();
        code.Open(
            $"if (reason != {S}.FrameReason.None || frame is null || consumed != incoming.Length)"
        );
        code.Line("incomingFault = true;");
        code.Line(
            $"await operation.Stream.ResetAsync({S}.StreamResetCode.FrameError, ct).ConfigureAwait(false);"
        );
        code.Line("yield break;");
        code.Close();
        code.Open($"if (frame.Type == {S}.FrameType.End)");
        code.Line("yield break;");
        code.Close();
        code.Open($"if (frame.Type != {S}.FrameType.Message)");
        code.Line("incomingFault = true;");
        code.Line(
            $"await operation.Stream.ResetAsync({S}.StreamResetCode.FrameError, ct).ConfigureAwait(false);"
        );
        code.Line("yield break;");
        code.Close();
        code.Line($"{requestType} item;");
        code.Line($"var itemReason = Read(operation.Codec, frame.Payload.Span, out item);");
        code.Line(
            "operation.ReleaseRetained((int)(frame.Payload.Length + 64 * CountValues(operation.Codec, frame.Payload.Span)));"
        );
        code.Open($"if (itemReason != {Ser}.WireReason.None)");
        code.Line("incomingFault = true;");
        code.Line(
            $"await operation.WriteProblemAsync({S}.ProblemCodes.Create(400, \"invalid-data\", {Ser}.WireReasonExtensions.ToCode(itemReason)), ct).ConfigureAwait(false);"
        );
        code.Line("yield break;");
        code.Close();
        code.Line("yield return item;");
        code.Close();
        code.Close();
        var args = PathArgs(op);
        args.Add("Incoming(cancellationToken)");
        args.Add("operation");
        args.Add("cancellationToken");
        code.Open("try");
        ReturnIfInputWithheld(code);
        code.Open(
            $"await foreach (var item in {AsyncEnum}.ConfigureAwait({stub}.{method}({string.Join(", ", args)}), false))"
        );
        WriteItem(code, "item");
        code.Close();
        code.Open("if (!incomingFault && !operation.ServerEnded)");
        code.Line("await operation.WriteEndAsync(cancellationToken).ConfigureAwait(false);");
        code.Close();
        code.Close();
        StubFaults(code);
    }

    private static void StubFaults(CodeBuilder code, bool hasIncomingFault = false)
    {
        code.Open($"catch ({S}.ProblemException ex)");
        code.Line(
            "await operation.WriteUnhandledExceptionAsync(ex, cancellationToken).ConfigureAwait(false);"
        );
        code.Close();
        if (hasIncomingFault)
        {
            code.Open(
                $"catch ({Sys}.OperationCanceledException ex) when (ReferenceEquals(ex, incomingAbort))"
            );
            code.Line("return;");
            code.Close();
        }

        code.Open(
            $"catch ({Sys}.OperationCanceledException) when (cancellationToken.IsCancellationRequested)"
        );
        code.Line("throw;");
        code.Close();
        code.Open($"catch ({Sys}.Exception ex)");
        code.Line(
            "await operation.WriteUnhandledExceptionAsync(ex, cancellationToken).ConfigureAwait(false);"
        );
        code.Close();
    }

    private static void WriteResponse(CodeBuilder code, string name)
    {
        code.Line($"var payload = new {Buffers}.ArrayBufferWriter<byte>();");
        code.Line($"var otWriteReason = Write(operation.Codec, payload, {name});");
        code.Open($"if (otWriteReason != {Ser}.WireReason.None)");
        code.Line(
            $"await operation.WriteUnhandledExceptionAsync(new {S}.WireEncodeException(otWriteReason), cancellationToken).ConfigureAwait(false);"
        );
        code.Line("return;");
        code.Close();
        code.Line(
            "await operation.WriteMessageAsync(payload.WrittenMemory, cancellationToken).ConfigureAwait(false);"
        );
        code.Line("await operation.WriteEndAsync(cancellationToken).ConfigureAwait(false);");
    }

    private static void WriteItem(CodeBuilder code, string name)
    {
        code.Line($"var payload = new {Buffers}.ArrayBufferWriter<byte>();");
        code.Line($"var otWriteReason = Write(operation.Codec, payload, {name});");
        code.Open($"if (otWriteReason != {Ser}.WireReason.None)");
        code.Line(
            $"await operation.WriteUnhandledExceptionAsync(new {S}.WireEncodeException(otWriteReason), cancellationToken).ConfigureAwait(false);"
        );
        code.Line("return;");
        code.Close();
        code.Line(
            "await operation.WriteMessageAsync(payload.WrittenMemory, cancellationToken).ConfigureAwait(false);"
        );
    }

    private static List<string> PathArgs(SessionOp op) =>
        [.. op.Operation.Parameters.Select(p => Ident(p.Name))];

    private static void FrameHelpers(CodeBuilder code, bool clientStreams)
    {
        ValueCounter(code);
        code.Open(
            $"private static async {Tasks}.ValueTask<byte[]?> DrainUnaryAsync({S}.OperationCall operation, bool expectMessage, {Threading}.CancellationToken cancellationToken)"
        );
        code.Line("byte[]? payload = null;");
        code.Open("while (true)");
        code.Line(
            "var raw = await operation.Stream.ReadAsync(cancellationToken).ConfigureAwait(false);"
        );
        code.Open("if (raw.Length == 0)");
        code.Open("if (operation.Stream.PeerReset is not null)");
        code.Line("return null;");
        code.Close();
        code.Line(
            $"await operation.Stream.ResetAsync({S}.StreamResetCode.FrameError, cancellationToken).ConfigureAwait(false);"
        );
        code.Line("return null;");
        code.Close();
        code.Line(
            $"var reason = {S}.FrameCodec.TryRead(raw.Span, operation.Transport, {S}.SessionLimits.MessagePayload, out var frame, out var consumed);"
        );
        code.Open($"if (reason == {S}.FrameReason.FrameTooLarge)");
        code.Open($"if (raw.Span[0] == (byte){S}.FrameType.Message)");
        code.Line(
            $"await operation.WriteProblemAsync({S}.ProblemCodes.PayloadTooLarge, cancellationToken).ConfigureAwait(false);"
        );
        code.Close();
        code.Open("else");
        code.Line(
            $"await operation.Stream.ResetAsync({S}.StreamResetCode.TooLarge, cancellationToken).ConfigureAwait(false);"
        );
        code.Close();
        code.Line("return null;");
        code.Close();
        code.Open("if (operation.Stream.PeerReset is not null && frame is null)");
        code.Line("return null;");
        code.Close();
        code.Open(
            $"if (reason != {S}.FrameReason.None || frame is null || consumed != raw.Length)"
        );
        code.Line(
            $"await operation.Stream.ResetAsync({S}.StreamResetCode.FrameError, cancellationToken).ConfigureAwait(false);"
        );
        code.Line("return null;");
        code.Close();
        code.Open($"if (frame.Type == {S}.FrameType.End)");
        code.Open("if (expectMessage && payload is null)");
        code.Line(
            $"await operation.Stream.ResetAsync({S}.StreamResetCode.FrameError, cancellationToken).ConfigureAwait(false);"
        );
        code.Line("return null;");
        code.Close();
        code.Line("return payload ?? [];");
        code.Close();
        code.Open(
            $"if (frame.Type != {S}.FrameType.Message || !expectMessage || payload is not null)"
        );
        code.Line(
            $"await operation.Stream.ResetAsync({S}.StreamResetCode.FrameError, cancellationToken).ConfigureAwait(false);"
        );
        code.Line("return null;");
        code.Close();
        // The request is held until the handler has it: its payload plus 64 bytes for each value in it stay charged from the
        // bytes (OT-SES-353, OT-SES-354) through the read of the END, which releases the charge of the read itself, and
        // through the decode, whether or not the client ever sends its END.
        code.Open(
            "if (!operation.TryRetain((int)(frame.Payload.Length + 64 * CountValues(operation.Codec, frame.Payload.Span))))"
        );
        code.Line("return null;");
        code.Close();
        code.Line("payload = frame.Payload.ToArray();");
        code.Close();
        code.Close();

        if (clientStreams)
        {
            code.Line(
                $"private delegate {Ser}.WireReason ReadMessage<T>({S}.SessionCodecKind codec, {Sys}.ReadOnlySpan<byte> input, out T value);"
            );
            code.Open(
                $"private static async {Tasks}.ValueTask<bool> DrainMessagesAsync<T>({S}.OperationCall operation, {Coll}.List<T> messages, ReadMessage<T> read, {Threading}.CancellationToken cancellationToken)"
            );
            code.Open("while (true)");
            code.Line(
                "var raw = await operation.Stream.ReadAsync(cancellationToken).ConfigureAwait(false);"
            );
            code.Open("if (raw.Length == 0)");
            code.Open("if (operation.Stream.PeerReset is not null)");
            code.Line("return false;");
            code.Close();
            code.Line(
                $"await operation.Stream.ResetAsync({S}.StreamResetCode.FrameError, cancellationToken).ConfigureAwait(false);"
            );
            code.Line("return false;");
            code.Close();
            code.Line(
                $"var reason = {S}.FrameCodec.TryRead(raw.Span, operation.Transport, {S}.SessionLimits.MessagePayload, out var frame, out var consumed);"
            );
            code.Open($"if (reason == {S}.FrameReason.FrameTooLarge)");
            code.Open($"if (raw.Span[0] == (byte){S}.FrameType.Message)");
            code.Line(
                $"await operation.WriteProblemAsync({S}.ProblemCodes.PayloadTooLarge, cancellationToken).ConfigureAwait(false);"
            );
            code.Close();
            code.Open("else");
            code.Line(
                $"await operation.Stream.ResetAsync({S}.StreamResetCode.TooLarge, cancellationToken).ConfigureAwait(false);"
            );
            code.Close();
            code.Line("return false;");
            code.Close();
            code.Open("if (operation.Stream.PeerReset is not null && frame is null)");
            code.Line("return false;");
            code.Close();
            code.Open(
                $"if (reason != {S}.FrameReason.None || frame is null || consumed != raw.Length)"
            );
            code.Line(
                $"await operation.Stream.ResetAsync({S}.StreamResetCode.FrameError, cancellationToken).ConfigureAwait(false);"
            );
            code.Line("return false;");
            code.Close();
            code.Open($"if (frame.Type == {S}.FrameType.End)");
            code.Line("return true;");
            code.Close();
            code.Open($"if (frame.Type != {S}.FrameType.Message)");
            code.Line(
                $"await operation.Stream.ResetAsync({S}.StreamResetCode.FrameError, cancellationToken).ConfigureAwait(false);"
            );
            code.Line("return false;");
            code.Close();
            // The server keeps the message until the call ends: its payload plus 64 bytes for each value in it (OT-SES-353).
            // The walk reads bytes only and the charge is taken before anything is decoded, so what the codec builds from a
            // message is already paid for; a message the codec then refuses is released before its PROBLEM is queued.
            code.Open(
                "if (!operation.TryRetain((int)(frame.Payload.Length + 64 * CountValues(operation.Codec, frame.Payload.Span))))"
            );
            code.Line("return false;");
            code.Close();
            // OT-SES-341: the value of a MESSAGE is judged when its frame is read, not when the call ends; an empty payload is
            // refused as under-read (OT-WIRE-003).
            code.Line("var judged = read(operation.Codec, frame.Payload.Span, out var item);");
            code.Open($"if (judged != {Ser}.WireReason.None)");
            code.Line(
                $"await operation.WriteProblemAsync({S}.ProblemCodes.Create(400, \"invalid-data\", {Ser}.WireReasonExtensions.ToCode(judged)), cancellationToken).ConfigureAwait(false);"
            );
            code.Line("return false;");
            code.Close();
            code.Line("messages.Add(item);");
            code.Close();
            code.Close();
            code.Open(
                $"private static async {Coll}.IAsyncEnumerable<T> Enumerate<T>({S}.OperationCall operation, {Coll}.List<T> items, {Sys}.Exception? cut)"
            );
            code.Line($"await {Tasks}.Task.CompletedTask.ConfigureAwait(false);");
            code.Open("foreach (var item in items)");
            // OT-SES-266: the whole request was read before the call; each item, and the end, is given only while the
            // session still gives input.
            WithheldDrop(code);
            code.Line("yield return item;");
            code.Close();
            WithheldDrop(code);
            code.Open("if (cut is not null)");
            code.Line("throw cut;");
            code.Close();
            code.Close();
        }
    }

    private static IReadOnlyList<string> TypesOf(IEnumerable<SessionOp> ops)
    {
        var types = new HashSet<string>(StringComparer.Ordinal);
        foreach (var op in ops)
        {
            if (op.Operation.Request is { } request)
            {
                types.Add(request);
            }

            if (!string.IsNullOrEmpty(op.Operation.Response))
            {
                types.Add(op.Operation.Response);
            }
        }

        return [.. types.OrderBy(t => t, StringComparer.Ordinal)];
    }

    private static void WireHelpers(
        CatalogModel model,
        CodeBuilder code,
        IReadOnlyList<string> types
    )
    {
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var type in types)
        {
            var csharp = CSharpType(model, type);
            if (!seen.Add(csharp))
            {
                continue;
            }

            WriteReadPair(model, code, type, csharp);
        }
    }

    private static void WriteReadPair(
        CatalogModel model,
        CodeBuilder code,
        string expression,
        string csharp
    )
    {
        var parsed = TypeExpressions.TryParse(expression, out _)!;
        code.Open(
            $"private static {Ser}.WireReason Write({S}.SessionCodecKind codec, {Buffers}.IBufferWriter<byte> output, {csharp} value)"
        );
        WriteBody(model, code, parsed);
        code.Close();
        code.Open(
            $"private static {Ser}.WireReason Read({S}.SessionCodecKind codec, {Sys}.ReadOnlySpan<byte> input, out {csharp} value)"
        );
        ReadBody(model, code, parsed, csharp);
        code.Close();
    }

    private static void WriteBody(CatalogModel model, CodeBuilder code, TypeExpr parsed)
    {
        switch (parsed)
        {
            case NamedExpr named:
                code.Open($"if (codec == {S}.SessionCodecKind.MessagePack)");
                code.Line(
                    $"return {Gen}.{model.CodecStem(named.Name)}Codec.MessagePack.Write(value, output);"
                );
                code.Close();
                code.Open($"if (codec == {S}.SessionCodecKind.Json)");
                code.Line(
                    $"return {Gen}.{model.CodecStem(named.Name)}Codec.Json.Write(value, output);"
                );
                code.Close();
                code.Line($"return {Ser}.WireReason.WrongType;");
                break;
            case KindExpr { Kind: "json" }:
                PrimitiveJsonWrite(code);
                break;
            case KindExpr kind when PrimitiveWire(kind.Kind) is { } wire:
                PrimitiveWrite(code, wire.Method, wire.ReturnsReason);
                break;
            default:
                code.Line($"return {Ser}.WireReason.WrongType;");
                break;
        }
    }

    private static void PrimitiveJsonWrite(CodeBuilder code)
    {
        code.Line($"var node = value ?? {Ser}.JsonNode.Null;");
        code.Open($"if (codec == {S}.SessionCodecKind.MessagePack)");
        code.Line($"return new {Ser}.MessagePackWriter(output).WriteJsonValue(node);");
        code.Close();
        code.Open($"if (codec == {S}.SessionCodecKind.Json)");
        code.Line($"return new {Ser}.JsonWriter(output).WriteJsonValue(node);");
        code.Close();
        code.Line($"return {Ser}.WireReason.WrongType;");
    }

    private static void PrimitiveWrite(CodeBuilder code, string method, bool returnsReason)
    {
        code.Open($"if (codec == {S}.SessionCodecKind.MessagePack)");
        if (returnsReason)
        {
            code.Line($"return new {Ser}.MessagePackWriter(output).{method}(value);");
        }
        else
        {
            code.Line($"new {Ser}.MessagePackWriter(output).{method}(value);");
            code.Line($"return {Ser}.WireReason.None;");
        }

        code.Close();
        code.Open($"if (codec == {S}.SessionCodecKind.Json)");
        if (returnsReason)
        {
            code.Line($"return new {Ser}.JsonWriter(output).{method}(value);");
        }
        else
        {
            code.Line($"new {Ser}.JsonWriter(output).{method}(value);");
            code.Line($"return {Ser}.WireReason.None;");
        }

        code.Close();
        code.Line($"return {Ser}.WireReason.WrongType;");
    }

    private static void ReadBody(
        CatalogModel model,
        CodeBuilder code,
        TypeExpr parsed,
        string csharp
    )
    {
        switch (parsed)
        {
            case NamedExpr named:
                code.Line("value = default!;");
                code.Open($"if (codec == {S}.SessionCodecKind.MessagePack)");
                NamedRead(code, csharp, model.CodecStem(named.Name));
                code.Close();
                code.Open($"if (codec == {S}.SessionCodecKind.Json)");
                NamedRead(code, csharp, model.CodecStem(named.Name), json: true);
                code.Close();
                code.Line($"return {Ser}.WireReason.WrongType;");
                break;
            case KindExpr { Kind: "string" }:
                code.Line("value = string.Empty;");
                PrimitiveStringRead(code);
                break;
            case KindExpr { Kind: "json" }:
                code.Line($"value = {Ser}.JsonNode.Null;");
                PrimitiveJsonRead(code);
                break;
            case KindExpr kind when PrimitiveReadMethod(kind.Kind) is { } method:
                code.Line("value = default!;");
                PrimitiveRead(code, method);
                break;
            default:
                code.Line("value = default!;");
                code.Line($"return {Ser}.WireReason.WrongType;");
                break;
        }
    }

    private static void PrimitiveJsonRead(CodeBuilder code)
    {
        code.Open($"if (codec == {S}.SessionCodecKind.MessagePack)");
        code.Line($"var reader = new {Ser}.MessagePackReader(input);");
        code.Line("var reason = reader.ReadJsonValue(out var decoded);");
        code.Open($"if (reason != {Ser}.WireReason.None)");
        code.Line("return reason;");
        code.Close();
        code.Line("reason = reader.Finish();");
        code.Open($"if (reason != {Ser}.WireReason.None)");
        code.Line("return reason;");
        code.Close();
        code.Open("if (decoded is null)");
        code.Line($"return {Ser}.WireReason.NullNotAllowed;");
        code.Close();
        code.Line("value = decoded;");
        code.Line($"return {Ser}.WireReason.None;");
        code.Close();
        code.Open($"if (codec == {S}.SessionCodecKind.Json)");
        code.Line($"var reader = new {Ser}.JsonReader(input);");
        code.Line("var reason = reader.ReadJsonValue(out var decoded);");
        code.Open($"if (reason != {Ser}.WireReason.None)");
        code.Line("return reason;");
        code.Close();
        code.Line("reason = reader.Finish();");
        code.Open($"if (reason != {Ser}.WireReason.None)");
        code.Line("return reason;");
        code.Close();
        code.Open("if (decoded is null)");
        code.Line($"return {Ser}.WireReason.NullNotAllowed;");
        code.Close();
        code.Line("value = decoded;");
        code.Line($"return {Ser}.WireReason.None;");
        code.Close();
        code.Line($"return {Ser}.WireReason.WrongType;");
    }

    private static void NamedRead(
        CodeBuilder code,
        string csharp,
        string typeName,
        bool json = false
    )
    {
        var codec = json ? "Json" : "MessagePack";
        code.Line($"{csharp}? decoded;");
        code.Line($"var reason = {Gen}.{typeName}Codec.{codec}.Read(input, out decoded);");
        code.Open($"if (reason != {Ser}.WireReason.None)");
        code.Line("return reason;");
        code.Close();
        code.Open("if (decoded is null)");
        code.Line($"return {Ser}.WireReason.NullNotAllowed;");
        code.Close();
        code.Line("value = decoded;");
        code.Line($"return {Ser}.WireReason.None;");
    }

    private static void PrimitiveRead(CodeBuilder code, string method)
    {
        code.Open($"if (codec == {S}.SessionCodecKind.MessagePack)");
        code.Line($"var reader = new {Ser}.MessagePackReader(input);");
        code.Line($"var reason = reader.{method}(out value);");
        code.Open($"if (reason != {Ser}.WireReason.None)");
        code.Line("return reason;");
        code.Close();
        code.Line("return reader.Finish();");
        code.Close();
        code.Open($"if (codec == {S}.SessionCodecKind.Json)");
        code.Line($"var reader = new {Ser}.JsonReader(input);");
        code.Line($"var reason = reader.{method}(out value);");
        code.Open($"if (reason != {Ser}.WireReason.None)");
        code.Line("return reason;");
        code.Close();
        code.Line("return reader.Finish();");
        code.Close();
        code.Line($"return {Ser}.WireReason.WrongType;");
    }

    private static void PrimitiveStringRead(CodeBuilder code)
    {
        code.Open($"if (codec == {S}.SessionCodecKind.MessagePack)");
        code.Line($"var reader = new {Ser}.MessagePackReader(input);");
        code.Line("var reason = reader.ReadString(out var wire);");
        code.Open($"if (reason != {Ser}.WireReason.None)");
        code.Line("return reason;");
        code.Close();
        code.Open("if (!wire.TryGetUtf8(out var utf8))");
        code.Line($"return {Ser}.WireReason.WrongType;");
        code.Close();
        code.Line($"value = {Sys}.Text.Encoding.UTF8.GetString(utf8);");
        code.Line("return reader.Finish();");
        code.Close();
        code.Open($"if (codec == {S}.SessionCodecKind.Json)");
        code.Line($"var reader = new {Ser}.JsonReader(input);");
        code.Line("var reason = reader.ReadString(out var wire);");
        code.Open($"if (reason != {Ser}.WireReason.None)");
        code.Line("return reason;");
        code.Close();
        code.Open("if (!wire.TryGetUtf8(out var utf8))");
        code.Line($"return {Ser}.WireReason.WrongType;");
        code.Close();
        code.Line($"value = {Sys}.Text.Encoding.UTF8.GetString(utf8);");
        code.Line("return reader.Finish();");
        code.Close();
        code.Line($"return {Ser}.WireReason.WrongType;");
    }

    private static string BindingsText(
        CatalogModel model,
        ServiceDecl service,
        string catalogName,
        string dispatcherName,
        string bindingsName,
        string access,
        IReadOnlyList<HubDecl> hubs
    )
    {
        var code = new CodeBuilder();
        var serviceName = ServiceModel.Pascal(service.Id);
        var parameters = new List<string>();
        var args = new List<string>();
        var records = new List<string>();
        if (service.Operations.Any(o => o.OnSession))
        {
            parameters.Add($"{serviceName}Service service");
            args.Add("service");
        }

        foreach (var hub in hubs)
        {
            var hubName = ServiceModel.Pascal(hub.Id);
            if (
                hub.Operations.Any(o =>
                    o.OnSession
                    && o.Shape != "push"
                    && !(hub.Record is not null && o.Name == "Open" && o.Shape == "duplex")
                )
            )
            {
                var param = Ident(char.ToLowerInvariant(hubName[0]) + hubName[1..] + "Hub");
                parameters.Add($"{hubName}Hub {param}");
                args.Add(param);
            }

            if (hub.Record is not null)
            {
                var param = Ident(char.ToLowerInvariant(hubName[0]) + hubName[1..] + "Record");
                parameters.Add($"{hubName}RecordHub {param}");
                records.Add(param);
            }
        }

        code.Line(
            "/// <summary>Typed registration of this service: catalog, dispatcher and record hubs, no reflection.</summary>"
        );
        code.Open($"{access} static class {bindingsName}");
        code.Line(
            "/// <summary>Builds the catalog, the dispatcher and the record hubs a <c>SessionServer</c> takes.</summary>"
        );
        code.Open(
            $"{access} static ({S}.IOperationCatalog Catalog, {S}.IOperationHandler Handler, {Coll}.IReadOnlyList<{S}.IRecordHub> Records) Bind({string.Join(", ", parameters)})"
        );
        foreach (var p in parameters)
        {
            var name = p[(p.LastIndexOf(' ') + 1)..];
            code.Line($"{Sys}.ArgumentNullException.ThrowIfNull({name});");
        }

        var handler =
            args.Count == 0
                ? $"new {dispatcherName}()"
                : $"new {dispatcherName}({string.Join(", ", args)})";
        var recordList = records.Count == 0 ? "[]" : "[" + string.Join(", ", records) + "]";
        code.Line($"return (new {catalogName}(), {handler}, {recordList});");
        code.Close();
        var pushTypes = new HashSet<string>(StringComparer.Ordinal);
        foreach (var hub in hubs)
        {
            if (HubHasPush(hub))
            {
                code.Line(
                    $"/// <summary>Waits until the client channel of <c>{hub.Id}</c> takes calls (OT-SES-610); false when the session or the hub ends first.</summary>"
                );
                code.Open(
                    $"{access} static {Tasks}.ValueTask<bool> {ClientReadyMethodName(hub.Id)}({S}.SessionServer server, {Threading}.CancellationToken cancellationToken)"
                );
                code.Line($"{Sys}.ArgumentNullException.ThrowIfNull(server);");
                code.Line(
                    $"return server.WhenClientChannelReadyAsync({catalogName}.{HubPathConst(hub.Id)}, cancellationToken);"
                );
                code.Close();
            }

            foreach (var op in hub.Operations.Where(o => o.Shape == "push" && o.OnSession))
            {
                var constant = ConstName(hub.Id, op.Name);
                code.Line($"/// <summary>Queues the <c>{op.Name}</c> push (OT-SES-611).</summary>");
                code.Open(
                    $"{access} static {Tasks}.ValueTask<{S}.ClientPushResult> {PushMethodName(hub.Id, op.Name)}({S}.SessionServer server, {CSharpType(model, op.Response)} value, {Threading}.CancellationToken cancellationToken)"
                );
                code.Line($"{Sys}.ArgumentNullException.ThrowIfNull(server);");
                code.Line($"{CSharpType(model, op.Response)} captured = value;");
                code.Line(
                    $"return server.PushAsync({catalogName}.{constant}, (codec, output) => Write(codec, output, captured), cancellationToken);"
                );
                code.Close();
                pushTypes.Add(op.Response);
            }
        }

        WireHelpers(model, code, [.. pushTypes.OrderBy(t => t, StringComparer.Ordinal)]);
        code.Close();
        return code.ToString();
    }

    private static string RecordHubText(
        CatalogModel model,
        string typeName,
        string catalogName,
        string access,
        HubDecl hub
    )
    {
        var record = hub.Record!;
        var recordType = CSharpType(model, record.Type);
        var patchType = CSharpType(model, record.Patch);
        var openConst = ConstName(hub.Id, "Open");
        var code = new CodeBuilder();
        code.Line(
            "/// <summary>The typed record hub. The session still owns framing; this type encodes and decodes the catalog types.</summary>"
        );
        code.Open($"{access} abstract class {typeName} : {S}.IRecordHub");
        code.Line("/// <summary>The composed path of the record Open operation.</summary>");
        code.Line($"public string OperationKey => {catalogName}.{openConst};");
        code.Line("/// <summary>Creates or opens the record (OT-SES-700).</summary>");
        code.Line(
            $"public abstract {Tasks}.ValueTask<{S}.RecordOpenResult> OpenAsync({Sys}.Guid? id, {S}.SessionPrincipal principal, {S}.SessionCodecKind codec, {Threading}.CancellationToken cancellationToken);"
        );
        code.Line(
            "/// <summary>Applies one typed patch and returns the session apply result.</summary>"
        );
        code.Line(
            $"public abstract {Tasks}.ValueTask<{S}.RecordApplyResult> ApplyAsync({Sys}.Guid id, {patchType} patch, {S}.SessionPrincipal principal, {S}.SessionCodecKind codec, {Threading}.CancellationToken cancellationToken);"
        );
        code.Line("/// <summary>Whether this principal may subscribe to the record.</summary>");
        code.Line($"public abstract bool MayRead({Sys}.Guid id, {S}.SessionPrincipal principal);");
        code.Open(
            $"async {Tasks}.ValueTask<{S}.RecordApplyResult> {S}.IRecordHub.ApplyAsync({Sys}.Guid id, {Sys}.ReadOnlyMemory<byte> message, {S}.SessionPrincipal principal, {S}.SessionCodecKind codec, {Threading}.CancellationToken cancellationToken)"
        );
        code.Line($"{patchType}? patch;");
        code.Line("var patchReason = ReadPatch(codec, message.Span, out patch);");
        code.Open($"if (patchReason != {Ser}.WireReason.None)");
        code.Line($"return {S}.RecordApplyResult.InvalidPatch(patchReason);");
        code.Close();
        // The codec read the patch and gave none: its contract is broken, which is the server's fault (OT-SES-410).
        code.Open("if (patch is null)");
        code.Line($"return {S}.RecordApplyResult.Fault({S}.ProblemCodes.InternalError);");
        code.Close();
        code.Line(
            "return await ApplyAsync(id, patch, principal, codec, cancellationToken).ConfigureAwait(false);"
        );
        code.Close();
        code.Line(
            $"/// <summary>Encodes a <c>{record.Type}</c> snapshot with the session codec.</summary>"
        );
        code.Open(
            $"protected static {Sys}.ReadOnlyMemory<byte> Encode({recordType} record, {S}.SessionCodecKind codec)"
        );
        code.Line($"var buffer = new {Buffers}.ArrayBufferWriter<byte>();");
        code.Line($"{Ser}.WireReason otWriteReason;");
        code.Open($"if (codec == {S}.SessionCodecKind.MessagePack)");
        code.Line(
            $"otWriteReason = {Gen}.{model.CodecStem(record.Type)}Codec.MessagePack.Write(record, buffer);"
        );
        code.Close();
        code.Open($"else if (codec == {S}.SessionCodecKind.Json)");
        code.Line(
            $"otWriteReason = {Gen}.{model.CodecStem(record.Type)}Codec.Json.Write(record, buffer);"
        );
        code.Close();
        code.Open("else");
        code.Line($"throw new {Sys}.InvalidOperationException(\"unknown-codec\");");
        code.Close();
        code.Open($"if (otWriteReason != {Ser}.WireReason.None)");
        code.Line($"throw new {S}.WireEncodeException(otWriteReason);");
        code.Close();
        code.Line("return buffer.WrittenMemory.ToArray();");
        code.Close();
        code.Open(
            $"private static {Ser}.WireReason ReadPatch({S}.SessionCodecKind codec, {Sys}.ReadOnlySpan<byte> input, out {patchType}? value)"
        );
        code.Open($"if (codec == {S}.SessionCodecKind.MessagePack)");
        code.Line(
            $"return {Gen}.{model.CodecStem(record.Patch)}Codec.MessagePack.Read(input, out value);"
        );
        code.Close();
        code.Open($"if (codec == {S}.SessionCodecKind.Json)");
        code.Line(
            $"return {Gen}.{model.CodecStem(record.Patch)}Codec.Json.Read(input, out value);"
        );
        code.Close();
        code.Line("value = default;");
        code.Line($"return {Ser}.WireReason.WrongType;");
        code.Close();
        code.Close();
        return code.ToString();
    }

    private static string ClientText(
        CatalogModel model,
        string clientName,
        string catalogName,
        string access,
        IReadOnlyList<SessionOp> ops,
        HubDecl? hub
    )
    {
        var code = new CodeBuilder();
        code.Line("/// <summary>The typed session client of this hub or service.</summary>");
        code.Open($"{access} sealed class {clientName}");
        code.Line($"private readonly {S}.SessionClient _session;");
        code.Line("/// <summary>Binds this client to an authenticated session.</summary>");
        code.Open($"public {clientName}({S}.SessionClient session)");
        code.Line($"{Sys}.ArgumentNullException.ThrowIfNull(session);");
        code.Line("_session = session;");
        code.Close();
        foreach (var op in ops.OrderBy(o => o.Operation.Name, StringComparer.Ordinal))
        {
            if (op.Operation.Shape == "push" || op.IsRecordOpen)
            {
                continue;
            }

            ClientMethod(code, catalogName, op);
        }

        var types = new HashSet<string>(StringComparer.Ordinal);
        if (hub is not null)
        {
            if (HubHasPush(hub))
            {
                ClientChannel(model, code, catalogName, hub);
            }

            if (hub.Record is not null)
            {
                RecordClient(model, code, catalogName, access, hub);
            }

            foreach (var push in hub.Operations.Where(o => o.Shape == "push" && o.OnSession))
            {
                types.Add(push.Response);
            }
        }

        foreach (var op in ops)
        {
            if (op.Operation.Request is { } request)
            {
                types.Add(request);
            }

            if (!string.IsNullOrEmpty(op.Operation.Response))
            {
                types.Add(op.Operation.Response);
            }
        }

        WireHelpers(model, code, [.. types.OrderBy(t => t, StringComparer.Ordinal)]);
        ClientFrameHelpers(
            code,
            ops.Any(o =>
                o.Operation.Shape
                    is "unary"
                        or "server-stream"
                        or "client-stream"
                        or "file-download"
                        or "file-upload"
            ),
            hasFileUpload: ops.Any(o => o.Operation.Shape == "file-upload")
        );
        code.Close();
        return code.ToString();
    }

    private static void ClientMethod(CodeBuilder code, string catalogName, SessionOp op)
    {
        var name = Ident(op.Operation.Name) + "Async";
        var parameters = PathParameters(op);
        switch (op.Operation.Shape)
        {
            case "unary":
                if (op.Operation.Request is not null)
                {
                    parameters.Add($"{CSharpType(op.Model, op.Operation.Request)} request");
                }

                parameters.Add($"{Threading}.CancellationToken cancellationToken");
                code.Line($"/// <summary>Calls <c>{op.Operation.Name}</c>.</summary>");
                code.Open(
                    $"public async {Tasks}.Task<{CSharpType(op.Model, op.Operation.Response)}> {name}({string.Join(", ", parameters)})"
                );
                if (op.Operation.Request is not null)
                {
                    EncodeBeforeOpen(code, "request");
                }

                OpenCall(code, catalogName, op);
                if (op.Operation.Request is not null)
                {
                    WriteEncoded(code, guarded: true);
                }

                GuardedEnd(code);
                ReadOne(code, CSharpType(op.Model, op.Operation.Response), "response");
                code.Line(
                    "var end = await ReadFrameAsync(stream, cancellationToken, sendEnded: true).ConfigureAwait(false);"
                );
                code.Open($"if (end.Type != {S}.FrameType.End)");
                code.Line(
                    "throw await RefusedAsync(stream, end.Type.ToString(), sendEnded: true).ConfigureAwait(false);"
                );
                code.Close();
                code.Line("return response;");
                code.Close();
                break;
            case "server-stream":
                parameters.Add($"{CSharpType(op.Model, op.Operation.Request!)} request");
                parameters.Add($"{CancelAttr} {Threading}.CancellationToken cancellationToken");
                code.Line($"/// <summary>Calls <c>{op.Operation.Name}</c>.</summary>");
                code.Open(
                    $"public async {Coll}.IAsyncEnumerable<{CSharpType(op.Model, op.Operation.Response)}> {name}({string.Join(", ", parameters)})"
                );
                EncodeBeforeOpen(code, "request");
                OpenCall(code, catalogName, op);
                code.Line(
                    "// The call is open until the server's END or a failure that already ended it: a caller that cancels or stops enumerating gives it up with a reset (OT-SES-351)."
                );
                code.Line("var open = true;");
                code.Open("try");
                code.Open("try");
                WriteEncoded(code, guarded: true);
                GuardedEnd(code);
                code.Close();
                code.Open(
                    $"catch ({Sys}.Exception ex) when (ex is not {Sys}.OperationCanceledException || !cancellationToken.IsCancellationRequested)"
                );
                code.Line(
                    "// The server answered with its PROBLEM, a refusal reset the stream, or the transport failed: the call has ended."
                );
                code.Line("open = false;");
                code.Line("throw;");
                code.Close();
                code.Open("while (true)");
                code.Line($"{S}.SessionFrame frame;");
                code.Open("try");
                code.Line(
                    "frame = await ReadFrameAsync(stream, cancellationToken, sendEnded: true).ConfigureAwait(false);"
                );
                code.Close();
                code.Open(
                    $"catch ({Sys}.Exception ex) when (ex is not {Sys}.OperationCanceledException || !cancellationToken.IsCancellationRequested)"
                );
                code.Line("open = false;");
                code.Line("throw;");
                code.Close();
                code.Open($"if (frame.Type == {S}.FrameType.End)");
                code.Line("open = false;");
                code.Line("yield break;");
                code.Close();
                code.Open($"if (frame.Type != {S}.FrameType.Message)");
                code.Line("open = false;");
                code.Line(
                    "throw await RefusedAsync(stream, frame.Type.ToString(), sendEnded: true).ConfigureAwait(false);"
                );
                code.Close();
                code.Line($"{CSharpType(op.Model, op.Operation.Response)} item;");
                code.Open(
                    $"if (Read(_session.Codec, frame.Payload.Span, out item) != {Ser}.WireReason.None)"
                );
                code.Line("open = false;");
                code.Line(
                    "throw await RefusedAsync(stream, \"invalid-data\", sendEnded: true).ConfigureAwait(false);"
                );
                code.Close();
                code.Line("yield return item;");
                code.Close();
                code.Close();
                code.Open("finally");
                code.Open("if (open)");
                code.Line(
                    $"await ResetOnTheWireAsync(stream, {S}.StreamResetCode.Cancel).ConfigureAwait(false);"
                );
                code.Close();
                code.Close();
                code.Close();
                break;
            case "file-download":
                if (op.Operation.Request is not null)
                {
                    parameters.Add($"{CSharpType(op.Model, op.Operation.Request)} request");
                }

                var downloadParameters = new List<string>(parameters)
                {
                    $"{Threading}.CancellationToken cancellationToken",
                };
                parameters.Add($"{CancelAttr} {Threading}.CancellationToken cancellationToken");
                var partsArguments = CallArguments(op);
                partsArguments.Add("cancellationToken");
                code.Line($"/// <summary>Calls <c>{op.Operation.Name}</c>.</summary>");
                code.Open(
                    $"public async {Tasks}.Task<{S}.TransferFile> {name}({string.Join(", ", downloadParameters)})"
                );
                code.Line(
                    $"return await {S}.SessionFileStream.OpenDownload({Ident(op.Operation.Name)}Parts({string.Join(", ", partsArguments)}), cancellationToken).ConfigureAwait(false);"
                );
                code.Close();
                code.Line(
                    "/// <summary>The <c>FilePart</c> sequence of the call: its head, then its chunks, as the call reads them.</summary>"
                );
                code.Open(
                    $"private async {Coll}.IAsyncEnumerable<{S}.FilePart> {Ident(op.Operation.Name)}Parts({string.Join(", ", parameters)})"
                );
                if (op.Operation.Request is not null)
                {
                    EncodeBeforeOpen(code, "request");
                }

                OpenCall(code, catalogName, op);
                code.Line("var open = true;");
                code.Open("try");
                code.Open("try");
                if (op.Operation.Request is not null)
                {
                    WriteEncoded(code, guarded: true);
                }

                GuardedEnd(code);
                code.Close();
                code.Open(
                    $"catch ({Sys}.Exception ex) when (ex is not {Sys}.OperationCanceledException || !cancellationToken.IsCancellationRequested)"
                );
                code.Line("open = false;");
                code.Line("throw;");
                code.Close();
                code.Line(
                    $"var judge = new {S}.FileTransferJudge((new {catalogName}().TryGet({catalogName}.{op.Constant}, out var opDesc) ? opDesc!.File! : throw new {Sys}.InvalidOperationException()), isDownload: true);"
                );
                code.Open("while (true)");
                code.Line($"{S}.SessionFrame frame;");
                code.Open("try");
                code.Line(
                    "frame = await ReadFrameAsync(stream, cancellationToken, sendEnded: true).ConfigureAwait(false);"
                );
                code.Close();
                code.Open(
                    $"catch ({Sys}.Exception ex) when (ex is not {Sys}.OperationCanceledException || !cancellationToken.IsCancellationRequested)"
                );
                code.Line("open = false;");
                code.Line("throw;");
                code.Close();
                code.Open($"if (frame.Type == {S}.FrameType.End)");
                code.Line("open = false;");
                code.Open("if (judge.OnEnd() is { } endFault)");
                code.Line(
                    $"throw await RefusedAsync(stream, endFault.Detail ?? endFault.Title, sendEnded: true, suppressReset: _session.Transport == {S}.SessionTransportKind.WebSocket).ConfigureAwait(false);"
                );
                code.Close();
                code.Line("yield break;");
                code.Close();
                code.Line($"{S}.FilePart part;");
                code.Open($"if (frame.Type == {S}.FrameType.Data)");
                code.Line($"part = new {S}.FilePart.Chunk(frame.Payload);");
                code.Close();
                code.Open("else");
                code.Open($"if (frame.Type != {S}.FrameType.Message)");
                code.Line("open = false;");
                code.Line(
                    "throw await RefusedAsync(stream, frame.Type.ToString(), sendEnded: true).ConfigureAwait(false);"
                );
                code.Close();
                // OT-SES-113: a MESSAGE of a download holds the head only; the bytes come in DATA.
                code.Open(
                    $"if ({S}.ProtocolCodec.ReadFilePart(_session.Codec, frame.Payload.Span, out var head) != {Ser}.WireReason.None || head is not {S}.FilePart.Head)"
                );
                code.Line("open = false;");
                code.Line(
                    "throw await RefusedAsync(stream, \"invalid-data\", sendEnded: true).ConfigureAwait(false);"
                );
                code.Close();
                code.Line("part = head;");
                code.Close();
                code.Open("if (judge.OnPart(part) is { } partFault)");
                code.Line("open = false;");
                code.Line(
                    "throw await RefusedAsync(stream, partFault.Detail ?? partFault.Title, sendEnded: true).ConfigureAwait(false);"
                );
                code.Close();
                code.Line("yield return part;");
                code.Close();
                code.Close();
                code.Open("finally");
                code.Open("if (open)");
                code.Line(
                    $"await ResetOnTheWireAsync(stream, {S}.StreamResetCode.Cancel).ConfigureAwait(false);"
                );
                code.Close();
                code.Close();
                code.Close();
                break;
            case "file-upload":
                if (op.Operation.Request is not null)
                {
                    parameters.Add($"{CSharpType(op.Model, op.Operation.Request)} request");
                }

                parameters.Add(
                    TakesOneFile(op)
                        ? $"{S}.TransferFile file"
                        : $"{Coll}.IAsyncEnumerable<{S}.TransferFile> files"
                );
                parameters.Add($"{Threading}.CancellationToken cancellationToken");
                code.Line($"/// <summary>Calls <c>{op.Operation.Name}</c>.</summary>");
                code.Open(
                    $"public async {Tasks}.Task<{CSharpType(op.Model, op.Operation.Response)}> {name}({string.Join(", ", parameters)})"
                );
                // OT-SES-343: encode path parameters before request and first head so an unencodable parameter is reported first.
                BuildOpen(code, catalogName, op);
                if (op.Operation.Parameters.Count > 0)
                {
                    code.Line($"var openProbe = new {Buffers}.ArrayBufferWriter<byte>();");
                    code.Line(
                        $"var openReason = {S}.ProtocolCodec.WriteOpen(_session.Codec, openProbe, openFrame);"
                    );
                    code.Open($"if (openReason != {Ser}.WireReason.None)");
                    code.Line($"throw new {S}.WireEncodeException(openReason);");
                    code.Close();
                }

                if (op.Operation.Request is not null)
                {
                    EncodeBeforeOpen(code, "request");
                }

                // OT-SES-343: judge and encode the first FilePart before OPEN so a refused head opens no stream.
                code.Line(
                    $"var judge = new {S}.FileTransferJudge((new {catalogName}().TryGet({catalogName}.{op.Constant}, out var opDesc) ? opDesc!.File! : throw new {Sys}.InvalidOperationException()), isDownload: false);"
                );
                if (TakesOneFile(op))
                {
                    // The one file as the sequence OpenUpload takes. The caller keeps its stream: it is read, never disposed.
                    code.Open($"async {Coll}.IAsyncEnumerable<{S}.TransferFile> SingleFile()");
                    code.Line("yield return file;");
                    code.Close();
                }

                // The parts are cancelled on their own when the send is abandoned (see RaiseEarlyUploadAnswer).
                code.Line(
                    $"using var partsCancellation = {Threading}.CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);"
                );
                code.Line(
                    $"var parts = {S}.SessionFileStream.OpenUpload({(TakesOneFile(op) ? "SingleFile()" : "files")}, partsCancellation.Token).GetAsyncEnumerator({Threading}.CancellationToken.None);"
                );
                code.Line("var partsOwned = true;");
                code.Line($"{Tasks}.Task? abandonedParts = null;");
                code.Line("var open = 0;");
                code.Open("try");
                code.Open("if (!await parts.MoveNextAsync().ConfigureAwait(false))");
                code.Line(
                    $"throw new {Sys}.InvalidOperationException({S}.ProblemCodes.FileDetail.TooFewFiles);"
                );
                code.Close();
                code.Line("var firstPart = parts.Current;");
                code.Open("if (judge.OnPart(firstPart) is { } firstFault)");
                code.Line(
                    $"throw new {Sys}.InvalidOperationException(firstFault.Detail ?? firstFault.Title);"
                );
                code.Close();
                code.Line($"var firstBuf = new {Buffers}.ArrayBufferWriter<byte>();");
                code.Line(
                    $"var firstWrite = {S}.ProtocolCodec.WriteFilePart(_session.Codec, firstBuf, firstPart);"
                );
                code.Open($"if (firstWrite != {Ser}.WireReason.None)");
                code.Line(
                    $"throw new {Sys}.InvalidOperationException({Ser}.WireReasonExtensions.ToCode(firstWrite));"
                );
                code.Close();
                code.Line(
                    "var stream = await _session.OpenCallAsync(openFrame, cancellationToken).ConfigureAwait(false);"
                );
                code.Line($"{Threading}.Volatile.Write(ref open, 1);");
                code.Line(
                    $"using var sendCancellation = {Threading}.CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);"
                );
                code.Line("var sendEnded = 0;");
                // One reader watches for an early PROBLEM while the file sequence may be idle (OT-SES-332).
                code.Line(
                    $"var earlyAnswer = new {Tasks}.TaskCompletionSource<{S}.SessionFrame>({Tasks}.TaskCreationOptions.RunContinuationsAsynchronously);"
                );
                code.Line($"{Sys}.Exception? watchRefused = null;");
                code.Open($"async {Tasks}.Task WatchAsync()");
                code.Open("try");
                code.Open("while (true)");
                code.Line($"{S}.SessionFrame watched;");
                code.Open("try");
                code.Line(
                    $"watched = await ReadFrameAsync(stream, sendCancellation.Token, sendEnded: {Threading}.Volatile.Read(ref sendEnded) != 0).ConfigureAwait(false);"
                );
                code.Close();
                code.Open(
                    $"catch ({Sys}.Exception ex) when (ex is not {Sys}.OperationCanceledException || !sendCancellation.IsCancellationRequested)"
                );
                code.Line("_ = earlyAnswer.TrySetException(ex);");
                code.Line("return;");
                code.Close();
                code.Open(
                    $"if (watched.Type is {S}.FrameType.Problem or {S}.FrameType.Message or {S}.FrameType.End)"
                );
                code.Line("_ = earlyAnswer.TrySetResult(watched);");
                code.Line("return;");
                code.Close();
                code.Line($"{Threading}.Volatile.Write(ref open, 0);");
                code.Line(
                    $"var refused = await RefusedAsync(stream, watched.Type.ToString(), sendEnded: {Threading}.Volatile.Read(ref sendEnded) != 0).ConfigureAwait(false);"
                );
                code.Line("watchRefused = refused;");
                code.Line("_ = earlyAnswer.TrySetException(refused);");
                code.Line("throw refused;");
                code.Close();
                code.Close();
                code.Open(
                    $"catch ({Sys}.OperationCanceledException) when (sendCancellation.IsCancellationRequested)"
                );
                code.Open("if (cancellationToken.IsCancellationRequested)");
                code.Line("_ = earlyAnswer.TrySetCanceled(cancellationToken);");
                code.Close();
                code.Close();
                code.Close();
                code.Line($"{Tasks}.Task watch = WatchAsync();");
                code.Open("try");
                code.Line(
                    $"using var callerCancelReg = cancellationToken.Register(static (state, ct) => (({Tasks}.TaskCompletionSource<{S}.SessionFrame>)state!).TrySetCanceled(ct), earlyAnswer);"
                );
                if (op.Operation.Request is not null)
                {
                    // Concurrent WatchAsync owns the read side; do not RaiseServerAnswer from a guarded write.
                    code.Open("try");
                    code.Line(
                        "await WriteEncodedAsync(stream, payload.WrittenMemory, cancellationToken).ConfigureAwait(false);"
                    );
                    code.Close();
                    code.Open(
                        $"catch ({Sys}.OperationCanceledException) when (!cancellationToken.IsCancellationRequested)"
                    );
                    RaiseEarlyUploadAnswer(code, abandonParts: false);
                    code.Close();
                }

                code.Open("try");
                code.Line(
                    $"await WriteFrameAsync(stream, {FrameTypeOf("firstPart")}, firstBuf.WrittenMemory, cancellationToken).ConfigureAwait(false);"
                );
                code.Close();
                code.Open(
                    $"catch ({Sys}.OperationCanceledException) when (!cancellationToken.IsCancellationRequested)"
                );
                RaiseEarlyUploadAnswer(code, abandonParts: false);
                code.Close();
                code.Open("while (true)");
                code.Line("var moveNext = parts.MoveNextAsync().AsTask();");
                code.Line(
                    $"var finished = await {Tasks}.Task.WhenAny(moveNext, earlyAnswer.Task).ConfigureAwait(false);"
                );
                code.Open("if (finished == earlyAnswer.Task)");
                RaiseEarlyUploadAnswer(code, abandonParts: true);
                code.Close();
                code.Open("if (!await moveNext.ConfigureAwait(false))");
                code.Line("break;");
                code.Close();
                code.Line("var part = parts.Current;");
                code.Open("if (judge.OnPart(part) is { } partFault)");
                code.Line(
                    $"throw new {Sys}.InvalidOperationException(partFault.Detail ?? partFault.Title);"
                );
                code.Close();
                code.Line($"var partBuf = new {Buffers}.ArrayBufferWriter<byte>();");
                code.Line(
                    $"var writeReason = {S}.ProtocolCodec.WriteFilePart(_session.Codec, partBuf, part);"
                );
                code.Open($"if (writeReason != {Ser}.WireReason.None)");
                code.Line($"throw new {S}.WireEncodeException(writeReason);");
                code.Close();
                code.Open("try");
                code.Line(
                    $"await WriteFrameAsync(stream, {FrameTypeOf("part")}, partBuf.WrittenMemory, cancellationToken).ConfigureAwait(false);"
                );
                code.Close();
                code.Open(
                    $"catch ({Sys}.OperationCanceledException) when (!cancellationToken.IsCancellationRequested)"
                );
                RaiseEarlyUploadAnswer(code, abandonParts: false);
                code.Close();
                code.Close();
                code.Open("if (judge.OnEnd() is { } endFault)");
                code.Line(
                    $"throw new {Sys}.InvalidOperationException(endFault.Detail ?? endFault.Title);"
                );
                code.Close();
                code.Open("try");
                code.Line("await WriteEndAsync(stream, cancellationToken).ConfigureAwait(false);");
                code.Close();
                code.Open(
                    $"catch ({Sys}.OperationCanceledException) when (!cancellationToken.IsCancellationRequested)"
                );
                RaiseEarlyUploadAnswer(code, abandonParts: false);
                code.Close();
                code.Line($"{Threading}.Volatile.Write(ref sendEnded, 1);");
                code.Line($"var answer = await earlyAnswer.Task.ConfigureAwait(false);");
                code.Open($"if (answer.Type == {S}.FrameType.Problem)");
                code.Line($"{Threading}.Volatile.Write(ref open, 0);");
                code.Line("var fault = ProblemFault(_session.Codec, answer);");
                code.Open($"if (fault is not {S}.RemoteProblemException)");
                code.Line(
                    "throw await RefusedAsync(stream, fault.Message, sendEnded: true).ConfigureAwait(false);"
                );
                code.Close();
                code.Line("throw fault;");
                code.Close();
                code.Open($"if (answer.Type != {S}.FrameType.Message)");
                code.Line($"{Threading}.Volatile.Write(ref open, 0);");
                code.Line(
                    "throw await RefusedAsync(stream, answer.Type.ToString(), sendEnded: true).ConfigureAwait(false);"
                );
                code.Close();
                code.Line($"{CSharpType(op.Model, op.Operation.Response)} response;");
                code.Open(
                    $"if (Read(_session.Codec, answer.Payload.Span, out response) != {Ser}.WireReason.None)"
                );
                code.Line($"{Threading}.Volatile.Write(ref open, 0);");
                code.Line(
                    "throw await RefusedAsync(stream, \"invalid-data\", sendEnded: true).ConfigureAwait(false);"
                );
                code.Close();
                code.Line(
                    "var end = await ReadFrameAsync(stream, cancellationToken, sendEnded: true).ConfigureAwait(false);"
                );
                code.Open($"if (end.Type != {S}.FrameType.End)");
                code.Line($"{Threading}.Volatile.Write(ref open, 0);");
                code.Line(
                    "throw await RefusedAsync(stream, end.Type.ToString(), sendEnded: true).ConfigureAwait(false);"
                );
                code.Close();
                code.Line($"{Threading}.Volatile.Write(ref open, 0);");
                code.Line("return response;");
                code.Close();
                code.Open("finally");
                code.Line("sendCancellation.Cancel();");
                code.Open("try");
                code.Line("await watch.ConfigureAwait(false);");
                code.Close();
                code.Line(
                    $"catch ({Sys}.OperationCanceledException) when (sendCancellation.IsCancellationRequested) {{ }}"
                );
                code.Line(
                    $"catch ({Sys}.Exception ex) when (ReferenceEquals(ex, watchRefused)) {{ }}"
                );
                code.Open($"if ({Threading}.Interlocked.Exchange(ref open, 0) != 0)");
                code.Line(
                    $"await ResetOnTheWireAsync(stream, {S}.StreamResetCode.Cancel).ConfigureAwait(false);"
                );
                code.Close();
                code.Close();
                code.Close();
                code.Open("finally");
                code.Open("if (partsOwned)");
                code.Line("await parts.DisposeAsync().ConfigureAwait(false);");
                code.Close();
                // The abandoned parts are disposed by their task, which the call awaits: a fault of it is the call's failure.
                code.Open("if (abandonedParts is not null)");
                code.Line("await abandonedParts.ConfigureAwait(false);");
                code.Close();
                code.Close();
                code.Open(
                    $"async {Tasks}.Task DisposeAbandonedPartsAsync({Coll}.IAsyncEnumerator<{S}.FilePart> abandoned, {Tasks}.Task<bool> pendingMove, {Threading}.CancellationToken abandonment)"
                );
                // A fault of the pending move or of the dispose faults this task; the call awaits it in its finally.
                code.Open("try");
                code.Line("_ = await pendingMove.ConfigureAwait(false);");
                code.Close();
                code.Open(
                    $"catch ({Sys}.OperationCanceledException) when (abandonment.IsCancellationRequested)"
                );
                code.Line("// The abandonment cancelled the pending move: expected.");
                code.Close();
                code.Open("finally");
                code.Line("await abandoned.DisposeAsync().ConfigureAwait(false);");
                code.Close();
                code.Close();
                code.Close();
                break;
            case "client-stream":
                parameters.Add(
                    $"{Coll}.IAsyncEnumerable<{CSharpType(op.Model, op.Operation.Request!)}> request"
                );
                parameters.Add($"{Threading}.CancellationToken cancellationToken");
                code.Line($"/// <summary>Calls <c>{op.Operation.Name}</c>.</summary>");
                code.Open(
                    $"public async {Tasks}.Task<{CSharpType(op.Model, op.Operation.Response)}> {name}({string.Join(", ", parameters)})"
                );
                OpenCall(code, catalogName, op);
                code.Open(
                    $"await foreach (var item in {AsyncEnum}.WithCancellation(request, cancellationToken))"
                );
                EncodeWrite(code, "item", guarded: true);
                code.Close();
                GuardedEnd(code);
                ReadOne(code, CSharpType(op.Model, op.Operation.Response), "response");
                code.Line(
                    "var end = await ReadFrameAsync(stream, cancellationToken, sendEnded: true).ConfigureAwait(false);"
                );
                code.Open($"if (end.Type != {S}.FrameType.End)");
                code.Line(
                    "throw await RefusedAsync(stream, end.Type.ToString(), sendEnded: true).ConfigureAwait(false);"
                );
                code.Close();
                code.Line("return response;");
                code.Close();
                break;
            case "duplex":
                parameters.Add(
                    $"{Coll}.IAsyncEnumerable<{CSharpType(op.Model, op.Operation.Request!)}> request"
                );
                parameters.Add($"{CancelAttr} {Threading}.CancellationToken cancellationToken");
                code.Line($"/// <summary>Calls <c>{op.Operation.Name}</c>.</summary>");
                code.Open(
                    $"public async {Coll}.IAsyncEnumerable<{CSharpType(op.Model, op.Operation.Response)}> {name}({string.Join(", ", parameters)})"
                );
                OpenCall(code, catalogName, op);
                code.Line(
                    $"using var sendCancellation = {Threading}.CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);"
                );
                code.Line("var sendEnded = 0;");
                code.Open(
                    $"async {Tasks}.Task SendAsync({Coll}.IAsyncEnumerable<{CSharpType(op.Model, op.Operation.Request!)}> outgoing)"
                );
                code.Open(
                    $"await foreach (var outgoingItem in {AsyncEnum}.WithCancellation(outgoing, sendCancellation.Token))"
                );
                EncodeWrite(code, "outgoingItem", sendToken: "sendCancellation.Token");
                code.Close();
                code.Line(
                    "await WriteEndAsync(stream, sendCancellation.Token).ConfigureAwait(false);"
                );
                code.Line($"{Threading}.Volatile.Write(ref sendEnded, 1);");
                code.Close();
                code.Line($"{Tasks}.Task send = SendAsync(request);");
                code.Line("var sendAwaited = false;");
                code.Line(
                    "// The call is open until the server's END or a failure that already ended it: a caller that cancels or stops enumerating gives it up with a reset (OT-SES-351)."
                );
                code.Line("var open = true;");
                code.Open("try");
                code.Open("while (true)");
                code.Line($"{S}.SessionFrame frame;");
                code.Open("try");
                code.Line(
                    $"frame = await ReadFrameAsync(stream, cancellationToken, sendEnded: {Threading}.Volatile.Read(ref sendEnded) != 0).ConfigureAwait(false);"
                );
                code.Close();
                code.Open(
                    $"catch ({Sys}.Exception ex) when (ex is not {Sys}.OperationCanceledException || !cancellationToken.IsCancellationRequested)"
                );
                code.Line(
                    "// The server's PROBLEM, a refusal that reset the stream, a transport that failed: the call has ended."
                );
                code.Line("open = false;");
                code.Line("throw;");
                code.Close();
                code.Open($"if (frame.Type == {S}.FrameType.End)");
                code.Line("open = false;");
                code.Line("break;");
                code.Close();
                code.Open($"if (frame.Type != {S}.FrameType.Message)");
                code.Line("open = false;");
                code.Line(
                    $"throw await RefusedAsync(stream, frame.Type.ToString(), sendEnded: {Threading}.Volatile.Read(ref sendEnded) != 0).ConfigureAwait(false);"
                );
                code.Close();
                code.Line($"{CSharpType(op.Model, op.Operation.Response)} item;");
                code.Open(
                    $"if (Read(_session.Codec, frame.Payload.Span, out item) != {Ser}.WireReason.None)"
                );
                code.Line("open = false;");
                code.Line(
                    $"throw await RefusedAsync(stream, \"invalid-data\", sendEnded: {Threading}.Volatile.Read(ref sendEnded) != 0).ConfigureAwait(false);"
                );
                code.Close();
                code.Line("yield return item;");
                code.Close();
                code.Line("sendAwaited = true;");
                code.Line("await send.ConfigureAwait(false);");
                code.Close();
                code.Open("finally");
                code.Open("try");
                code.Open("if (!sendAwaited)");
                code.Line("sendCancellation.Cancel();");
                code.Open("try");
                code.Line("await send.ConfigureAwait(false);");
                code.Close();
                code.Line(
                    $"catch ({Sys}.OperationCanceledException) when (sendCancellation.IsCancellationRequested) {{ }}"
                );
                code.Close();
                code.Close();
                code.Open("finally");
                code.Open("if (open)");
                code.Line(
                    $"await ResetOnTheWireAsync(stream, {S}.StreamResetCode.Cancel).ConfigureAwait(false);"
                );
                code.Close();
                code.Close();
                code.Close();
                code.Close();
                break;
            default:
                break;
        }
    }

    /// <summary>
    /// A write of the request that fails with a cancellation the caller did not ask for means the server ended the
    /// call and stopped reading (OT-SES-321, OT-SES-332), so its answer is read and raised. Only the transport write
    /// is guarded: the caller's own request sequence is enumerated outside, so what it throws surfaces unchanged.
    /// </summary>
    private static void GuardedWrite(CodeBuilder code, string write)
    {
        code.Open("try");
        code.Line(write);
        code.Close();
        code.Open(
            $"catch ({Sys}.OperationCanceledException ex) when (!cancellationToken.IsCancellationRequested)"
        );
        code.Line(
            "await RaiseServerAnswerAsync(stream, ex, cancellationToken).ConfigureAwait(false);"
        );
        code.Close();
    }

    private static void GuardedEnd(CodeBuilder code) =>
        GuardedWrite(code, "await WriteEndAsync(stream, cancellationToken).ConfigureAwait(false);");

    /// <summary>
    /// Raises the frame <c>WatchAsync</c> already read (an early <c>PROBLEM</c>, or a frame that is not one) while a
    /// <c>file-upload</c> send was blocked on an idle file sequence or a write the server stopped reading.
    /// </summary>
    private static void RaiseEarlyUploadAnswer(CodeBuilder code, bool abandonParts)
    {
        if (abandonParts)
        {
            code.Line("partsOwned = false;");
            // Cancelling the parts' token ends the pending move, so the wait for it in the call's finally is bounded.
            code.Line("partsCancellation.Cancel();");
            code.Line(
                "abandonedParts = DisposeAbandonedPartsAsync(parts, moveNext, partsCancellation.Token);"
            );
        }

        code.Open("if (earlyAnswer.Task.IsCanceled)");
        code.Line("_ = await earlyAnswer.Task.ConfigureAwait(false);");
        code.Close();
        code.Line($"{Threading}.Volatile.Write(ref open, 0);");
        code.Line("var early = await earlyAnswer.Task.ConfigureAwait(false);");
        code.Open($"if (early.Type == {S}.FrameType.Problem)");
        code.Line("var earlyFault = ProblemFault(_session.Codec, early);");
        code.Open($"if (earlyFault is not {S}.RemoteProblemException)");
        code.Line(
            "throw await RefusedAsync(stream, earlyFault.Message, sendEnded: false).ConfigureAwait(false);"
        );
        code.Close();
        code.Line("throw earlyFault;");
        code.Close();
        code.Line(
            "throw await RefusedAsync(stream, early.Type.ToString(), sendEnded: false).ConfigureAwait(false);"
        );
    }

    /// <summary>
    /// OT-SES-343: the request of a unary or a server-stream call is encoded before any stream is opened, so a value that
    /// cannot be encoded opens no stream, writes no <c>OPEN</c> and fails the call with the refusal.
    /// </summary>
    private static void EncodeBeforeOpen(CodeBuilder code, string value)
    {
        code.Line($"var payload = new {Buffers}.ArrayBufferWriter<byte>();");
        code.Line($"var encoding = Write(_session.Codec, payload, {value});");
        code.Open($"if (encoding != {Ser}.WireReason.None)");
        code.Line(
            $"throw new {Sys}.InvalidOperationException({Ser}.WireReasonExtensions.ToCode(encoding));"
        );
        code.Close();
    }

    /// <summary>
    /// OT-SES-343: a later message of a client stream or a duplex that cannot be encoded writes nothing of it, resets the
    /// stream with <c>cancel</c> and fails the call with the reason code of the write refusal; then the encoded message is written.
    /// </summary>
    private static void EncodeWrite(
        CodeBuilder code,
        string value,
        bool guarded = false,
        string sendToken = "cancellationToken"
    )
    {
        code.Line($"var payload = new {Buffers}.ArrayBufferWriter<byte>();");
        code.Line($"var encoding = Write(_session.Codec, payload, {value});");
        code.Open($"if (encoding != {Ser}.WireReason.None)");
        code.Line(
            $"throw await RefusedAsync(stream, {Ser}.WireReasonExtensions.ToCode(encoding), giveUp: {S}.StreamResetCode.Cancel).ConfigureAwait(false);"
        );
        code.Close();
        WriteEncoded(code, guarded, sendToken);
    }

    /// <summary>Writes the request that <see cref="EncodeBeforeOpen"/> encoded.</summary>
    private static void WriteEncoded(
        CodeBuilder code,
        bool guarded,
        string sendToken = "cancellationToken"
    )
    {
        var write =
            $"await WriteEncodedAsync(stream, payload.WrittenMemory, {sendToken}).ConfigureAwait(false);";
        if (guarded)
        {
            GuardedWrite(code, write);
        }
        else
        {
            code.Line(write);
        }
    }

    private static void ReadOne(CodeBuilder code, string type, string name)
    {
        code.Line(
            "var message = await ReadFrameAsync(stream, cancellationToken, sendEnded: true).ConfigureAwait(false);"
        );
        code.Open($"if (message.Type != {S}.FrameType.Message)");
        code.Line(
            $"throw await RefusedAsync(stream, message.Type.ToString(), sendEnded: true, suppressReset: message.Type == {S}.FrameType.End && _session.Transport == {S}.SessionTransportKind.WebSocket).ConfigureAwait(false);"
        );
        code.Close();
        code.Line($"{type} {name};");
        code.Open(
            $"if (Read(_session.Codec, message.Payload.Span, out {name}) != {Ser}.WireReason.None)"
        );
        code.Line(
            "throw await RefusedAsync(stream, \"invalid-data\", sendEnded: true).ConfigureAwait(false);"
        );
        code.Close();
    }

    private static void BuildOpen(CodeBuilder code, string catalogName, SessionOp op)
    {
        var slots = new List<string>();
        foreach (var p in op.Operation.Parameters)
        {
            var info = SlotOf(p.Type, op.IsRecordOpen, op.Model)!.Value;
            var ident = Ident(p.Name);
            var value = info.Kind switch
            {
                SlotKindName.NullableUuid =>
                    $"{ident} is {{ }} {ident}Opened ? ({S}.SlotValue)new {S}.SlotValue.UuidValue({ident}Opened) : {S}.SlotValue.NullValue.Instance",
                _ when info.EnumName is not null =>
                    $"new {S}.SlotValue.{SlotValueType(info.Kind)}(({CSharpType(op.Model, EnumUnderlying(info))}){ident})",
                _ => $"new {S}.SlotValue.{SlotValueType(info.Kind)}({ident})",
            };
            slots.Add($"new {S}.OpenParameter({DtoEmitter.CSharpString(p.Name)}, {value})");
        }

        code.Line(
            $"var openFrame = new {S}.Open({catalogName}.{op.Constant}, [{string.Join(", ", slots)}]);"
        );
    }

    private static void OpenCall(CodeBuilder code, string catalogName, SessionOp op)
    {
        var slots = new List<string>();
        foreach (var p in op.Operation.Parameters)
        {
            var info = SlotOf(p.Type, op.IsRecordOpen, op.Model)!.Value;
            var ident = Ident(p.Name);
            var value = info.Kind switch
            {
                SlotKindName.NullableUuid =>
                    $"{ident} is {{ }} {ident}Opened ? ({S}.SlotValue)new {S}.SlotValue.UuidValue({ident}Opened) : {S}.SlotValue.NullValue.Instance",
                _ when info.EnumName is not null =>
                    $"new {S}.SlotValue.{SlotValueType(info.Kind)}(({CSharpType(op.Model, EnumUnderlying(info))}){ident})",
                _ => $"new {S}.SlotValue.{SlotValueType(info.Kind)}({ident})",
            };
            slots.Add($"new {S}.OpenParameter({DtoEmitter.CSharpString(p.Name)}, {value})");
        }

        code.Line(
            $"var stream = await _session.OpenCallAsync(new {S}.Open({catalogName}.{op.Constant}, [{string.Join(", ", slots)}]), cancellationToken).ConfigureAwait(false);"
        );
    }

    private static void ClientChannel(
        CatalogModel model,
        CodeBuilder code,
        string catalogName,
        HubDecl hub
    )
    {
        var hubConst = HubClientConst(hub.Id);
        var pushes = hub.Operations.Where(o => o.Shape == "push" && o.OnSession).ToList();
        var setItems = string.Join(
            ", ",
            pushes.Select(p => catalogName + "." + ConstName(hub.Id, p.Name))
        );
        code.Line("/// <summary>Opens the hub client channel (OT-SES-610).</summary>");
        code.Open(
            $"public {Tasks}.ValueTask<{S}.SessionClientChannel> OpenClientChannelAsync({Threading}.CancellationToken cancellationToken)"
        );
        code.Line(
            $"return _session.OpenClientChannelAsync({catalogName}.{hubConst}, new {Coll}.HashSet<string>({Sys}.StringComparer.Ordinal) {{ {setItems} }}, cancellationToken);"
        );
        code.Close();
        foreach (var push in pushes)
        {
            code.Line($"/// <summary>Reads one <c>{push.Name}</c> push.</summary>");
            code.Open(
                $"public async {Tasks}.Task<{CSharpType(model, push.Response)}> Read{push.Name}Async({S}.SessionClientChannel channel, {Threading}.CancellationToken cancellationToken)"
            );
            code.Line($"{Sys}.ArgumentNullException.ThrowIfNull(channel);");
            code.Line(
                "var frame = await channel.ReadAsync(cancellationToken).ConfigureAwait(false);"
            );
            code.Open($"if (frame is {{ Type: {S}.FrameType.Problem }})");
            code.Line("var fault = ProblemFault(_session.Codec, frame);");
            code.Open($"if (fault is not {S}.RemoteProblemException)");
            code.Line(
                $"throw await RefusedAsync(channel.Stream, fault.Message, sendEnded: true, suppressReset: _session.Transport == {S}.SessionTransportKind.WebSocket).ConfigureAwait(false);"
            );
            code.Close();
            code.Line("throw fault;");
            code.Close();
            code.Open("if (frame is null && _session.CloseCode is { } closed)");
            code.Line($"throw new {S}.SessionClosedException(closed);");
            code.Close();
            code.Open("if (frame is null && channel.Stream.PeerReset is { } peerReset)");
            code.Line(
                $"throw new {Sys}.InvalidOperationException({S}.StreamResetCodeExtensions.ToReason(peerReset));"
            );
            code.Close();
            code.Open($"if (frame is not {{ Type: {S}.FrameType.Push }})");
            code.Line(
                $"throw new {Sys}.InvalidOperationException(frame?.Type.ToString() ?? \"closed\");"
            );
            code.Close();
            code.Line(
                $"var reason = {S}.ProtocolCodec.ReadPush(_session.Codec, frame.Payload.Span, out var push);"
            );
            code.Open(
                $"if (reason != {Ser}.WireReason.None || push is null || push.Operation != {catalogName}.{ConstName(hub.Id, push.Name)})"
            );
            code.Line(
                "throw await RefusedAsync(channel.Stream, reason.ToString(), sendEnded: true).ConfigureAwait(false);"
            );
            code.Close();
            code.Line($"{CSharpType(model, push.Response)} value;");
            code.Open(
                $"if (Read(_session.Codec, push.ValuePayload.Span, out value) != {Ser}.WireReason.None)"
            );
            code.Line(
                "throw await RefusedAsync(channel.Stream, \"invalid-data\", sendEnded: true).ConfigureAwait(false);"
            );
            code.Close();
            code.Line("return value;");
            code.Close();
        }
    }

    private static void RecordClient(
        CatalogModel model,
        CodeBuilder code,
        string catalogName,
        string access,
        HubDecl hub
    )
    {
        var record = hub.Record!;
        var recordType = CSharpType(model, record.Type);
        var patchType = CSharpType(model, record.Patch);
        var handleName = ServiceModel.Pascal(hub.Id) + "RecordHandle";
        var openConst = ConstName(hub.Id, "Open");
        code.Line(
            "/// <summary>Opens the record stream and reads the snapshot (OT-SES-700).</summary>"
        );
        code.Open(
            $"public async {Tasks}.Task<{handleName}> OpenAsync({Sys}.Guid? id, {Threading}.CancellationToken cancellationToken)"
        );
        code.Line(
            $"var idValue = id is {{ }} opened ? ({S}.SlotValue)new {S}.SlotValue.UuidValue(opened) : {S}.SlotValue.NullValue.Instance;"
        );
        code.Line(
            $"var stream = await _session.OpenCallAsync(new {S}.Open({catalogName}.{openConst}, [new {S}.OpenParameter(\"id\", idValue)]), cancellationToken).ConfigureAwait(false);"
        );
        code.Line(
            "var snapshot = await ReadFrameAsync(stream, cancellationToken).ConfigureAwait(false);"
        );
        code.Open($"if (snapshot.Type != {S}.FrameType.Message)");
        code.Line(
            "throw await RefusedAsync(stream, snapshot.Type.ToString()).ConfigureAwait(false);"
        );
        code.Close();
        code.Line($"{recordType}? record;");
        code.Open(
            $"if (ReadRecord(_session.Codec, snapshot.Payload.Span, out record) != {Ser}.WireReason.None || record is null)"
        );
        code.Line("throw await RefusedAsync(stream, \"invalid-data\").ConfigureAwait(false);");
        code.Close();
        code.Line($"return new {handleName}(stream, _session, record);");
        code.Close();
        code.Open(
            $"private static {Ser}.WireReason ReadRecord({S}.SessionCodecKind codec, {Sys}.ReadOnlySpan<byte> input, out {recordType}? value)"
        );
        code.Open($"if (codec == {S}.SessionCodecKind.MessagePack)");
        code.Line(
            $"return {Gen}.{model.CodecStem(record.Type)}Codec.MessagePack.Read(input, out value);"
        );
        code.Close();
        code.Open($"if (codec == {S}.SessionCodecKind.Json)");
        code.Line($"return {Gen}.{model.CodecStem(record.Type)}Codec.Json.Read(input, out value);");
        code.Close();
        code.Line("value = default;");
        code.Line($"return {Ser}.WireReason.WrongType;");
        code.Close();
        code.Open(
            $"private static {Ser}.WireReason WritePatch({S}.SessionCodecKind codec, {Buffers}.IBufferWriter<byte> output, {patchType} value)"
        );
        code.Open($"if (codec == {S}.SessionCodecKind.MessagePack)");
        code.Line(
            $"return {Gen}.{model.CodecStem(record.Patch)}Codec.MessagePack.Write(value, output);"
        );
        code.Close();
        code.Open($"if (codec == {S}.SessionCodecKind.Json)");
        code.Line($"return {Gen}.{model.CodecStem(record.Patch)}Codec.Json.Write(value, output);");
        code.Close();
        code.Line($"return {Ser}.WireReason.WrongType;");
        code.Close();
        code.Line(
            "/// <summary>The open record: snapshot and typed edits. One reader owns the stream (OT-SES-701, OT-SES-705).</summary>"
        );
        code.Open($"{access} sealed class {handleName} : {Sys}.IAsyncDisposable");
        code.Line($"private readonly {S}.IDuplexStream _stream;");
        code.Line($"private readonly {S}.SessionClient _session;");
        code.Line($"private readonly {S}.SessionCodecKind _codec;");
        code.Line($"private readonly {S}.SessionTransportKind _transport;");
        code.Line($"private readonly {Sys}.Threading.SemaphoreSlim _write = new(1, 1);");
        code.Line($"private readonly object _gate = new();");
        code.Line($"private {Sys}.Exception? _fault;");
        code.Line($"private readonly {Threading}.CancellationTokenSource _readStop = new();");
        code.Line($"private readonly {Tasks}.Task _reading;");
        code.Line(
            $"private {Tasks}.TaskCompletionSource _changed = new({Tasks}.TaskCreationOptions.RunContinuationsAsynchronously);"
        );
        code.Open(
            $"internal {handleName}({S}.IDuplexStream stream, {S}.SessionClient session, {recordType} snapshot)"
        );
        code.Line("_stream = stream;");
        code.Line("_session = session;");
        code.Line("_codec = session.Codec;");
        code.Line("_transport = session.Transport;");
        code.Line("Snapshot = snapshot;");
        code.Line("_reading = ReadLoopAsync();");
        code.Close();
        code.Line(
            "/// <summary>The latest snapshot of the open record. Any writer may replace it.</summary>"
        );
        code.Line($"public {recordType} Snapshot {{ get; private set; }}");
        code.Line(
            "/// <summary>Writes one typed patch. The next snapshot arrives on the reader (OT-SES-701).</summary>"
        );
        code.Open(
            $"public async {Tasks}.Task ApplyAsync({patchType} patch, {Threading}.CancellationToken cancellationToken)"
        );
        code.Line($"{Sys}.ArgumentNullException.ThrowIfNull(patch);");
        code.Line("await _write.WaitAsync(cancellationToken).ConfigureAwait(false);");
        code.Open("try");
        code.Line($"var payload = new {Buffers}.ArrayBufferWriter<byte>();");
        code.Line($"var encoding = WritePatch(_codec, payload, patch);");
        code.Open($"if (encoding != {Ser}.WireReason.None)");
        code.Line(
            $"throw new {Sys}.InvalidOperationException({Ser}.WireReasonExtensions.ToCode(encoding));"
        );
        code.Close();
        code.Line($"var frame = new {Buffers}.ArrayBufferWriter<byte>();");
        code.Line(
            $"{S}.FrameCodec.Write(frame, new {S}.SessionFrame({S}.FrameType.Message, payload.WrittenMemory));"
        );
        code.Line(
            "await _stream.WriteAsync(frame.WrittenMemory, cancellationToken).ConfigureAwait(false);"
        );
        code.Close();
        code.Open("finally");
        code.Line("_write.Release();");
        code.Close();
        code.Close();
        code.Line(
            "/// <summary>Completes when <see cref=\"Snapshot\"/> is a newer object than <paramref name=\"previous\"/> (OT-SES-701). Once the record stream ended, raises why: the server's problem, a reset with its reason, the refusal of a frame (OT-SES-342), or <c>End</c> when the record ceased to exist (OT-SES-704).</summary>"
        );
        code.Open(
            $"public async {Tasks}.Task<{recordType}> WaitSnapshotAsync({recordType} previous, {Threading}.CancellationToken cancellationToken)"
        );
        code.Line($"{Sys}.ArgumentNullException.ThrowIfNull(previous);");
        code.Open("while (true)");
        code.Line($"{Tasks}.Task seen;");
        code.Open("lock (_gate)");
        code.Open($"if (!{Sys}.Object.ReferenceEquals(Snapshot, previous))");
        code.Line("return Snapshot;");
        code.Close();
        code.Open("if (_fault is not null)");
        code.Line("throw _fault;");
        code.Close();
        code.Line("seen = _changed.Task;");
        code.Close();
        code.Line("await seen.WaitAsync(cancellationToken).ConfigureAwait(false);");
        code.Close();
        code.Close();
        code.Line(
            "/// <summary>Ends the reader: a later or a pending <see cref=\"WaitSnapshotAsync\"/> raises the failure.</summary>"
        );
        code.Open($"private void Fail({Sys}.Exception fault)");
        code.Open("lock (_gate)");
        code.Line("_fault ??= fault;");
        code.Line("_changed.TrySetResult();");
        code.Close();
        code.Close();
        code.Open($"private async {Tasks}.Task ReadLoopAsync()");
        code.Open("try");
        code.Open("while (!_readStop.IsCancellationRequested)");
        code.Line("var raw = await _stream.ReadAsync(_readStop.Token).ConfigureAwait(false);");
        code.Open("if (raw.Length == 0)");
        code.Open("if (_stream.PeerReset is { } peerReset)");
        code.Line(
            $"Fail(new {Sys}.InvalidOperationException({S}.StreamResetCodeExtensions.ToReason(peerReset)));"
        );
        code.Line("return;");
        code.Close();
        code.Open("if (_session.CloseCode is { } closed)");
        code.Line($"Fail(new {S}.SessionClosedException(closed));");
        code.Line("return;");
        code.Close();
        code.Line(
            "// OT-SES-331: a direction that finishes with no terminal frame is a truncated stream."
        );
        code.Line("Fail(await RefusedAsync(_stream, \"missing-end\").ConfigureAwait(false));");
        code.Line("return;");
        code.Close();
        code.Line(
            $"var reason = {S}.FrameCodec.TryRead(raw.Span, _transport, {S}.SessionLimits.MessagePayload, out var next, out var consumed);"
        );
        code.Open($"if (reason == {S}.FrameReason.UnderRead && _session.CloseCode is {{ }} cutBy)");
        code.Line($"Fail(new {S}.SessionClosedException(cutBy));");
        code.Line("return;");
        code.Close();
        code.Open($"if (reason != {S}.FrameReason.None || next is null || consumed != raw.Length)");
        code.Line(
            "Fail(await RefusedAsync(_stream, reason.ToString(), reason).ConfigureAwait(false));"
        );
        code.Line("return;");
        code.Close();
        code.Open($"if (next.Type == {S}.FrameType.Problem)");
        code.Line("var fault = ProblemFault(_codec, next);");
        code.Line(
            $"Fail(fault is {S}.RemoteProblemException ? fault : await RefusedAsync(_stream, fault.Message).ConfigureAwait(false));"
        );
        code.Line("return;");
        code.Close();
        code.Open($"if (next.Type == {S}.FrameType.End)");
        code.Line("// OT-SES-704: the record ceased to exist; no snapshot follows.");
        code.Line($"Fail(new {Sys}.InvalidOperationException(next.Type.ToString()));");
        code.Line("return;");
        code.Close();
        code.Open($"if (next.Type != {S}.FrameType.Message)");
        code.Line(
            $"Fail(await RefusedAsync(_stream, next.Type.ToString()).ConfigureAwait(false));"
        );
        code.Line("return;");
        code.Close();
        code.Line($"{recordType}? record;");
        code.Open(
            $"if (ReadRecord(_codec, next.Payload.Span, out record) != {Ser}.WireReason.None || record is null)"
        );
        code.Line("Fail(await RefusedAsync(_stream, \"invalid-data\").ConfigureAwait(false));");
        code.Line("return;");
        code.Close();
        code.Open("lock (_gate)");
        code.Line("Snapshot = record;");
        code.Line(
            $"var pulse = new {Tasks}.TaskCompletionSource({Tasks}.TaskCreationOptions.RunContinuationsAsynchronously);"
        );
        code.Line("var prev = _changed;");
        code.Line("_changed = pulse;");
        code.Line("prev.TrySetResult();");
        code.Close();
        code.Close();
        code.Close();
        code.Open(
            $"catch ({Sys}.OperationCanceledException) when (_readStop.IsCancellationRequested)"
        );
        code.Line("// DisposeAsync stopped the reader; nobody waits for a snapshot any more.");
        code.Close();
        code.Open($"catch ({Sys}.Exception ex)");
        code.Line(
            "// The transport ended or the read failed: a wait for a snapshot raises it, it never waits for ever."
        );
        code.Line("Fail(ex);");
        code.Close();
        code.Close();
        code.Line(
            "/// <summary>Resets the stream with <c>cancel</c> and stops the reader (OT-SES-705).</summary>"
        );
        code.Open($"public async {Tasks}.ValueTask DisposeAsync()");
        code.Line("_readStop.Cancel();");
        code.Line(
            $"await ResetOnTheWireAsync(_stream, {S}.StreamResetCode.Cancel).ConfigureAwait(false);"
        );
        code.Open("lock (_gate)");
        code.Line("_changed.TrySetCanceled();");
        code.Close();
        code.Line("await _reading.ConfigureAwait(false);");
        code.Line("_write.Dispose();");
        code.Line("_readStop.Dispose();");
        code.Close();
        code.Close();
    }

    private static void ClientFrameHelpers(
        CodeBuilder code,
        bool guardsSends,
        bool hasFileUpload = false
    )
    {
        code.Open(
            $"private static async {Tasks}.ValueTask WriteEncodedAsync({S}.IDuplexStream stream, {Sys}.ReadOnlyMemory<byte> payload, {Threading}.CancellationToken cancellationToken)"
        );
        code.Line($"var frame = new {Buffers}.ArrayBufferWriter<byte>();");
        code.Line(
            $"{S}.FrameCodec.Write(frame, new {S}.SessionFrame({S}.FrameType.Message, payload));"
        );
        code.Line(
            "await stream.WriteAsync(frame.WrittenMemory, cancellationToken).ConfigureAwait(false);"
        );
        code.Close();
        if (hasFileUpload)
        {
            code.Line(
                "/// <summary>Writes one frame of the given type on the stream, in order (OT-SES-113, OT-SES-114).</summary>"
            );
            code.Open(
                $"private static async {Tasks}.ValueTask WriteFrameAsync({S}.IDuplexStream stream, {S}.FrameType frameType, {Sys}.ReadOnlyMemory<byte> payload, {Threading}.CancellationToken cancellationToken)"
            );
            code.Line($"var frame = new {Buffers}.ArrayBufferWriter<byte>();");
            code.Line($"{S}.FrameCodec.Write(frame, new {S}.SessionFrame(frameType, payload));");
            code.Line(
                "await stream.WriteAsync(frame.WrittenMemory, cancellationToken).ConfigureAwait(false);"
            );
            code.Close();
        }
        code.Line(
            "/// <summary>Writes <c>END</c> and finishes the request direction right after it (OT-SES-330).</summary>"
        );
        code.Open(
            $"private static async {Tasks}.ValueTask WriteEndAsync({S}.IDuplexStream stream, {Threading}.CancellationToken cancellationToken)"
        );
        code.Line($"var frame = new {Buffers}.ArrayBufferWriter<byte>();");
        code.Line($"{S}.FrameCodec.Write(frame, {S}.SessionFrame.End);");
        code.Line(
            "await stream.WriteAsync(frame.WrittenMemory, cancellationToken).ConfigureAwait(false);"
        );
        code.Line("await stream.FinishAsync(cancellationToken).ConfigureAwait(false);");
        code.Close();
        code.Open(
            $"private async {Tasks}.Task<{S}.SessionFrame> ReadFrameAsync({S}.IDuplexStream stream, {Threading}.CancellationToken cancellationToken, bool sendEnded = false)"
        );
        code.Line("var raw = await stream.ReadAsync(cancellationToken).ConfigureAwait(false);");
        code.Line(
            $"var reason = {S}.FrameCodec.TryRead(raw.Span, _session.Transport, {S}.SessionLimits.MessagePayload, out var frame, out var consumed);"
        );
        // OT-SES-266: what had arrived is read; a call with no terminal frame after it fails with the session's close name,
        // and a part of a frame is no fault.
        code.Open(
            $"if ((raw.Length == 0 || reason == {S}.FrameReason.UnderRead) && _session.CloseCode is {{ }} closed)"
        );
        code.Line($"throw new {S}.SessionClosedException(closed);");
        code.Close();
        // OT-SES-266: a stream the server reset has no frame to judge: the call fails with the reset, and answers none.
        code.Open("if (raw.Length == 0 && stream.PeerReset is { } peerReset)");
        code.Line(
            $"throw new {Sys}.InvalidOperationException({S}.StreamResetCodeExtensions.ToReason(peerReset));"
        );
        code.Close();
        code.Open(
            $"if (reason != {S}.FrameReason.None || frame is null || consumed != raw.Length)"
        );
        code.Line(
            "throw await RefusedAsync(stream, reason.ToString(), reason, sendEnded: sendEnded).ConfigureAwait(false);"
        );
        code.Close();
        code.Open($"if (frame.Type == {S}.FrameType.Problem)");
        code.Line("var fault = ProblemFault(_session.Codec, frame);");
        code.Open($"if (fault is not {S}.RemoteProblemException)");
        code.Line(
            $"throw await RefusedAsync(stream, fault.Message, sendEnded: sendEnded, suppressReset: sendEnded && _session.Transport == {S}.SessionTransportKind.WebSocket).ConfigureAwait(false);"
        );
        code.Close();
        code.Line("throw fault;");
        code.Close();
        code.Line("return frame;");
        code.Close();
        code.Line(
            "/// <summary>Resets only still-open direction(s) and returns the failure to raise: a frame or a value the server sent is refused with <c>frame-error</c> (<c>too-large</c> for a frame over its limit, OT-SES-342, OT-SES-500); the client's own request that cannot be encoded gives the call up with <c>cancel</c>. No reset is written when both directions have ended.</summary>"
        );
        code.Open(
            $"private static async {Tasks}.Task<{Sys}.InvalidOperationException> RefusedAsync({S}.IDuplexStream stream, string reason, {S}.FrameReason frameReason = {S}.FrameReason.None, {S}.StreamResetCode? giveUp = null, bool sendEnded = false, bool suppressReset = false)"
        );
        code.Open("if (!suppressReset)");
        code.Line(
            $"var code = giveUp ?? (frameReason == {S}.FrameReason.FrameTooLarge ? {S}.StreamResetCode.TooLarge : {S}.StreamResetCode.FrameError);"
        );
        code.Open("if (sendEnded)");
        code.Line("await StopSendingOnTheWireAsync(stream, code).ConfigureAwait(false);");
        code.Close();
        code.Open("else");
        code.Line("await ResetOnTheWireAsync(stream, code).ConfigureAwait(false);");
        code.Close();
        code.Close();
        code.Line($"return new {Sys}.InvalidOperationException(reason);");
        code.Close();
        code.Line(
            "/// <summary>Sends a reset. Once the wire is closed the transport cancels a reset it can no longer send; there is nothing left to reset then, and the caller still reports why the call failed.</summary>"
        );
        code.Open(
            $"private static async {Tasks}.Task ResetOnTheWireAsync({S}.IDuplexStream stream, {S}.StreamResetCode code)"
        );
        code.Open("try");
        code.Line(
            $"await stream.ResetAsync(code, {Threading}.CancellationToken.None).ConfigureAwait(false);"
        );
        code.Close();
        code.Open($"catch ({Sys}.OperationCanceledException)");
        code.Line("// The wire is closed.");
        code.Close();
        code.Close();
        code.Line(
            "/// <summary>Stops reading a stream whose send direction already ended (OT-SES-500), without sending <c>RESET_STREAM</c>. The transport suppresses <c>STOP_SENDING</c> when the peer's <c>FIN</c> was already observed.</summary>"
        );
        code.Open(
            $"private static async {Tasks}.Task StopSendingOnTheWireAsync({S}.IDuplexStream stream, {S}.StreamResetCode code)"
        );
        code.Open("try");
        code.Line(
            $"await stream.StopSendingAsync(code, {Threading}.CancellationToken.None).ConfigureAwait(false);"
        );
        code.Close();
        code.Open($"catch ({Sys}.OperationCanceledException)");
        code.Line("// The wire is closed.");
        code.Close();
        code.Close();
        if (guardsSends)
        {
            code.Line(
                "/// <summary>A write of the request failed and the caller did not cancel: the server ended the call. Its PROBLEM is raised. A frame that is not a PROBLEM leaves the failed write as the failure; a stream the server ended with no frame raises what ReadFrameAsync reports for it, not the write's cancellation: a reset raises the reset code's name, a FIN raises the frame reason (OT-SES-321, OT-SES-332).</summary>"
            );
            code.Open(
                $"private async {Tasks}.Task RaiseServerAnswerAsync({S}.IDuplexStream stream, {Sys}.OperationCanceledException sendFault, {Threading}.CancellationToken cancellationToken)"
            );
            code.Line("await ReadFrameAsync(stream, cancellationToken).ConfigureAwait(false);");
            code.Line(
                "// The frame was no PROBLEM: the call is given up, and what the server sent after it is not read."
            );
            code.Line(
                $"await ResetOnTheWireAsync(stream, {S}.StreamResetCode.Cancel).ConfigureAwait(false);"
            );
            code.Line(
                $"{Sys}.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(sendFault).Throw();"
            );
            code.Close();
        }
        code.Line(
            "/// <summary>The exception of a <c>PROBLEM</c> frame: the problem the server sent, or the refusal of a problem that is not one (OT-SES-401).</summary>"
        );
        code.Open(
            $"private static {Sys}.Exception ProblemFault({S}.SessionCodecKind codec, {S}.SessionFrame frame)"
        );
        code.Line(
            $"var reason = {S}.ProtocolCodec.ReadProblem(codec, frame.Payload.Span, out var problem);"
        );
        code.Open(
            $"if (reason == {Ser}.WireReason.None && problem is {{ HasAllowedStatus: false }})"
        );
        code.Line($"reason = {Ser}.WireReason.Range;");
        code.Close();
        code.Open($"if (reason != {Ser}.WireReason.None || problem is null)");
        code.Line($"return new {Sys}.InvalidOperationException(reason.ToString());");
        code.Close();
        code.Line($"return new {S}.RemoteProblemException(problem);");
        code.Close();
    }

    private static string CSharpType(CatalogModel model, string expression)
    {
        var parsed = TypeExpressions.TryParse(expression, out _)!;
        return CSharpTypes.Map(parsed, model.TypesNamespace);
    }

    /// <summary>A keyword, and <c>await</c>, which an async method does not read as a name, are written with <c>@</c>.</summary>
    private static string Ident(string name) =>
        ReservedNames.CSharpKeywords.Contains(name)
        || ReservedNames.CSharpInternalKeywords.Contains(name)
        || name == "await"
            ? "@" + name
            : name;

    private enum SlotKindName
    {
        Uuid,
        NullableUuid,
        Boolean,
        Int8,
        Int16,
        Int32,
        Int64,
        Int128,
        UInt8,
        UInt16,
        UInt32,
        UInt64,
        UInt128,
        Date,
        Time,
        DateTime,
        String,
    }
}
