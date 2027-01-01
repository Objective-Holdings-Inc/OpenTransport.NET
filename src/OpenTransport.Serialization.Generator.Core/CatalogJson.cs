// Copyright (c) 2026 Objective Holdings Inc.
// SPDX-License-Identifier: LicenseRef-Objective-Holdings-SAL-1.0
// Source-available, not open source. Use is subject to LICENSE.md in the repository root.
using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;

namespace OpenTransport.Serialization.Generator;

/// <summary>
/// Writes the catalog text. The text is a function of the document alone: types ascending by the UTF-8 bytes of the namespace and then
/// of the name,
/// members in position order, two-space indentation, one member, case or enum member per line, <c>\n</c> line ends and a
/// final line feed. No timestamp, no path, no version of a tool.
/// </summary>
internal static class CatalogJson
{
    /// <summary>The catalog format this writer implements.</summary>
    internal const string FORMAT = "1.1";

    internal static string Write(CatalogDocument document)
    {
        var json = new StringBuilder();
        json.Append("{\n  \"format\": ").Append(Quote(FORMAT)).Append(",\n");
        json.Append("  \"info\": { \"title\": ")
            .Append(Quote(document.Title))
            .Append(", \"version\": ")
            .Append(Quote(document.Version))
            .Append(" },\n");
        var utf8 = Comparer<string>.Create(MemberOrdering.CompareUtf8);
        var types = document
            .Types.OrderBy(t => t.Namespace, utf8)
            .ThenBy(t => t.SimpleName, utf8)
            .ToList();
        if (types.Count == 0)
        {
            json.Append("  \"types\": [],\n");
        }
        else
        {
            json.Append("  \"types\": [\n");
            for (var i = 0; i < types.Count; i++)
            {
                WriteType(json, types[i]);
                json.Append(i < types.Count - 1 ? ",\n" : "\n");
            }

            json.Append("  ],\n");
        }

        var services = document
            .Services.OrderBy(s => s.Id, Comparer<string>.Create(MemberOrdering.CompareUtf8))
            .ToList();
        if (services.Count == 0)
        {
            json.Append("  \"services\": []");
        }
        else
        {
            json.Append("  \"services\": [\n");
            for (var i = 0; i < services.Count; i++)
            {
                WriteService(json, services[i]);
                json.Append(i < services.Count - 1 ? ",\n" : "\n");
            }

            json.Append("  ]");
        }
        if (document.ClosedUses.Count > 0)
        {
            json.Append(",\n  \"closedUses\": [\n");
            for (var i = 0; i < document.ClosedUses.Count; i++)
            {
                json.Append("    ").Append(Quote(document.ClosedUses[i].Text));
                json.Append(i < document.ClosedUses.Count - 1 ? ",\n" : "\n");
            }

            json.Append("  ]");
        }

        json.Append("\n}\n");
        return json.ToString();
    }

    private static void WriteType(StringBuilder json, CatalogType type)
    {
        json.Append("    {\n      \"namespace\": ").Append(Quote(type.Namespace)).Append(",\n");
        json.Append("      \"name\": ").Append(Quote(type.SimpleName)).Append(",\n");
        switch (type)
        {
            case CatalogObject o:
                json.Append("      \"entry\": \"object\"");
                Description(json, o.Description);
                if (o.IsAbstract)
                {
                    json.Append(",\n      \"abstract\": true");
                }

                if (o.Parent is not null)
                {
                    json.Append(",\n      \"parent\": ").Append(Quote(o.Parent.Text));
                }

                if (o.Parameters.Count > 0)
                {
                    json.Append(",\n      \"parameters\": [")
                        .Append(string.Join(", ", o.Parameters.Select(Quote)))
                        .Append(']');
                }

                json.Append(",\n      \"members\": ");
                Members(json, o.Members);
                break;
            case CatalogUnion u:
                json.Append("      \"entry\": \"union\"");
                Description(json, u.Description);
                if (u.Members.Count > 0)
                {
                    json.Append(",\n      \"members\": ");
                    Members(json, u.Members);
                }

                json.Append(",\n      \"cases\": [\n");
                for (var i = 0; i < u.Cases.Count; i++)
                {
                    json.Append("        { \"id\": ")
                        .Append(Quote(u.Cases[i].Id))
                        .Append(", \"type\": ")
                        .Append(Quote(u.Cases[i].Type))
                        .Append(", \"tag\": ")
                        .Append(u.Cases[i].Tag.ToString(CultureInfo.InvariantCulture))
                        .Append(" }")
                        .Append(i < u.Cases.Count - 1 ? ",\n" : "\n");
                }

                json.Append("      ]");
                break;
            case CatalogEnum e:
                json.Append("      \"entry\": \"enum\"");
                Description(json, e.Description);
                json.Append(",\n      \"underlying\": ").Append(Quote(e.Underlying));
                if (e.IsFlags)
                {
                    json.Append(",\n      \"flags\": true");
                }

                json.Append(",\n      \"members\": [\n");
                for (var i = 0; i < e.Members.Count; i++)
                {
                    var member = e.Members[i];
                    json.Append("        { \"name\": ")
                        .Append(Quote(member.Name))
                        .Append(", \"value\": ")
                        .Append(member.Value);
                    if (member.Description is not null)
                    {
                        json.Append(", \"description\": ").Append(Quote(member.Description));
                    }

                    json.Append(" }").Append(i < e.Members.Count - 1 ? ",\n" : "\n");
                }

                json.Append("      ]");
                break;
            default:
                throw new InvalidOperationException("unknown catalog entry " + type.GetType().Name);
        }

        json.Append("\n    }");
    }

    private static void Description(StringBuilder json, string? description)
    {
        if (description is not null)
        {
            json.Append(",\n      \"description\": ").Append(Quote(description));
        }
    }

    private static void Members(StringBuilder json, IReadOnlyList<CatalogMember> members)
    {
        if (members.Count == 0)
        {
            json.Append("[]");
            return;
        }

        json.Append("[\n");
        for (var i = 0; i < members.Count; i++)
        {
            var member = members[i];
            json.Append("        { \"name\": ")
                .Append(Quote(member.Name))
                .Append(", \"type\": ")
                .Append(Quote(member.Type.Text));
            if (member.Order is { } order)
            {
                json.Append(", \"order\": ").Append(order.ToString(CultureInfo.InvariantCulture));
            }

            json.Append(", \"position\": ")
                .Append(member.Position.ToString(CultureInfo.InvariantCulture));
            if (member.Description is not null)
            {
                json.Append(", \"description\": ").Append(Quote(member.Description));
            }

            if (member.ClientDefaultJson is not null)
            {
                json.Append(", \"clientDefault\": ").Append(member.ClientDefaultJson);
            }

            json.Append(" }").Append(i < members.Count - 1 ? ",\n" : "\n");
        }

        json.Append("      ]");
    }

    private static void WriteService(StringBuilder json, CatalogService service)
    {
        json.Append("    {\n      \"id\": ").Append(Quote(service.Id));
        if (service.Pattern is not null)
        {
            json.Append(",\n      \"pattern\": ").Append(Quote(service.Pattern));
        }

        if (service.Mount is not null)
        {
            json.Append(",\n      \"mount\": ").Append(Quote(service.Mount));
        }

        if (service.Security is not null)
        {
            json.Append(",\n      \"security\": ");
            WriteSecurity(json, service.Security);
        }

        var hubs = service
            .Hubs.OrderBy(h => h.Id, Comparer<string>.Create(MemberOrdering.CompareUtf8))
            .ToList();
        if (hubs.Count == 0)
        {
            json.Append(",\n      \"hubs\": []");
        }
        else
        {
            json.Append(",\n      \"hubs\": [\n");
            for (var i = 0; i < hubs.Count; i++)
            {
                WriteHub(json, hubs[i]);
                json.Append(i < hubs.Count - 1 ? ",\n" : "\n");
            }

            json.Append("      ]");
        }

        var operations = OrderOperations(service.Operations);
        if (operations.Count == 0)
        {
            json.Append(",\n      \"operations\": []");
        }
        else
        {
            json.Append(",\n      \"operations\": [\n");
            for (var i = 0; i < operations.Count; i++)
            {
                WriteOperation(json, operations[i], "        ");
                json.Append(i < operations.Count - 1 ? ",\n" : "\n");
            }

            json.Append("      ]");
        }

        if (service.Description is not null)
        {
            json.Append(",\n      \"description\": ").Append(Quote(service.Description));
        }

        if (service.Obsolete is not null)
        {
            json.Append(",\n      \"obsolete\": ").Append(Quote(service.Obsolete));
        }

        json.Append("\n    }");
    }

    private static void WriteHub(StringBuilder json, CatalogHub hub)
    {
        json.Append("        {\n          \"id\": ").Append(Quote(hub.Id));
        json.Append(",\n          \"pattern\": ").Append(Quote(hub.Pattern));
        if (hub.Security is not null)
        {
            json.Append(",\n          \"security\": ");
            WriteSecurity(json, hub.Security);
        }

        if (hub.Record is not null)
        {
            json.Append(",\n          \"record\": { \"type\": ")
                .Append(Quote(hub.Record.RecordType.Text))
                .Append(", \"patch\": ")
                .Append(Quote(hub.Record.PatchType.Text))
                .Append(" }");
        }

        var operations = OrderOperations(hub.Operations);
        json.Append(",\n          \"operations\": [\n");
        for (var i = 0; i < operations.Count; i++)
        {
            WriteOperation(json, operations[i], "            ");
            json.Append(i < operations.Count - 1 ? ",\n" : "\n");
        }

        json.Append("          ]");
        if (hub.Description is not null)
        {
            json.Append(",\n          \"description\": ").Append(Quote(hub.Description));
        }

        if (hub.Obsolete is not null)
        {
            json.Append(",\n          \"obsolete\": ").Append(Quote(hub.Obsolete));
        }

        json.Append("\n        }");
    }

    private static void WriteFile(StringBuilder json, CatalogFileSpec file, bool isDownload)
    {
        var mediaTypes = file
            .MediaTypes.OrderBy(m => m, Comparer<string>.Create(MemberOrdering.CompareUtf8))
            .Select(Quote);
        json.Append("{ \"mediaTypes\": [").Append(string.Join(", ", mediaTypes)).Append(']');
        if (isDownload)
        {
            json.Append(", \"maxBytes\": ")
                .Append(file.MaxFileBytes.ToString(CultureInfo.InvariantCulture));
            if (file.Disposition is not null)
            {
                json.Append(", \"disposition\": ").Append(Quote(file.Disposition));
            }
        }
        else
        {
            json.Append(", \"maxFileBytes\": ")
                .Append(file.MaxFileBytes.ToString(CultureInfo.InvariantCulture));
            json.Append(", \"maxTotalBytes\": ")
                .Append(file.MaxTotalBytes.ToString(CultureInfo.InvariantCulture));
            if (file.MinFiles != 1)
            {
                json.Append(", \"minFiles\": ")
                    .Append(file.MinFiles.ToString(CultureInfo.InvariantCulture));
            }

            if (file.MaxFiles != 1)
            {
                json.Append(", \"maxFiles\": ")
                    .Append(file.MaxFiles.ToString(CultureInfo.InvariantCulture));
            }
        }

        json.Append(" }");
    }

    private static void WriteOperation(StringBuilder json, CatalogOperation op, string indent)
    {
        var inner = indent + "  ";
        json.Append(indent).Append("{\n");
        json.Append(inner).Append("\"name\": ").Append(Quote(op.Name)).Append(",\n");
        json.Append(inner).Append("\"pattern\": ").Append(Quote(op.Pattern)).Append(",\n");
        json.Append(inner).Append("\"shape\": ").Append(Quote(op.Shape));
        if (op.Method is not null)
        {
            json.Append(",\n").Append(inner).Append("\"method\": ").Append(Quote(op.Method));
        }

        var transports = op
            .Transports.OrderBy(t => t, Comparer<string>.Create(MemberOrdering.CompareUtf8))
            .ToList();
        json.Append(",\n")
            .Append(inner)
            .Append("\"transports\": [")
            .Append(string.Join(", ", transports.Select(Quote)))
            .Append(']');

        if (op.Parameters.Count == 0)
        {
            json.Append(",\n").Append(inner).Append("\"parameters\": []");
        }
        else
        {
            json.Append(",\n").Append(inner).Append("\"parameters\": [\n");
            for (var i = 0; i < op.Parameters.Count; i++)
            {
                var p = op.Parameters[i];
                json.Append(inner)
                    .Append("  { \"name\": ")
                    .Append(Quote(p.Name))
                    .Append(", \"type\": ")
                    .Append(Quote(p.Type.Text));
                if (p.Description is not null)
                {
                    json.Append(", \"description\": ").Append(Quote(p.Description));
                }

                json.Append(" }").Append(i < op.Parameters.Count - 1 ? ",\n" : "\n");
            }

            json.Append(inner).Append(']');
        }

        if (op.Request is not null)
        {
            json.Append(",\n").Append(inner).Append("\"request\": ").Append(Quote(op.Request.Text));
        }

        if (op.Response is not null)
        {
            json.Append(",\n")
                .Append(inner)
                .Append("\"response\": ")
                .Append(Quote(op.Response.Text));
        }

        if (op.File is not null)
        {
            json.Append(",\n").Append(inner).Append("\"file\": ");
            WriteFile(json, op.File, op.Shape == "file-download");
        }

        var problems = op.Problems.OrderBy(p => p).ToList();
        json.Append(",\n")
            .Append(inner)
            .Append("\"problems\": [")
            .Append(
                string.Join(", ", problems.Select(p => p.ToString(CultureInfo.InvariantCulture)))
            )
            .Append(']');

        if (op.Security is not null)
        {
            json.Append(",\n").Append(inner).Append("\"security\": ");
            WriteSecurity(json, op.Security);
        }

        if (op.Summary is not null)
        {
            json.Append(",\n").Append(inner).Append("\"summary\": ").Append(Quote(op.Summary));
        }

        if (op.Description is not null)
        {
            json.Append(",\n")
                .Append(inner)
                .Append("\"description\": ")
                .Append(Quote(op.Description));
        }

        if (op.Obsolete is not null)
        {
            json.Append(",\n").Append(inner).Append("\"obsolete\": ").Append(Quote(op.Obsolete));
        }

        json.Append('\n').Append(indent).Append('}');
    }

    private static void WriteSecurity(StringBuilder json, CatalogSecurity security)
    {
        if (security.Roles is null)
        {
            json.Append("{ \"roles\": null }");
            return;
        }

        var roles = security
            .Roles.OrderBy(r => r, Comparer<string>.Create(MemberOrdering.CompareUtf8))
            .ToList();
        json.Append("{ \"roles\": [").Append(string.Join(", ", roles.Select(Quote))).Append("] }");
    }

    private static List<CatalogOperation> OrderOperations(
        IReadOnlyList<CatalogOperation> operations
    )
    {
        var utf8 = Comparer<string>.Create(MemberOrdering.CompareUtf8);
        return [.. operations.OrderBy(o => o.ComposedPath, utf8).ThenBy(o => o.Name, utf8)];
    }

    /// <summary>A JSON string: <c>"</c>, <c>\</c> and the control characters escaped, every other character as it is.</summary>
    internal static string Quote(string text)
    {
        var quoted = new StringBuilder(text.Length + 2).Append('"');
        foreach (var c in text)
        {
            switch (c)
            {
                case '"':
                    quoted.Append("\\\"");
                    break;
                case '\\':
                    quoted.Append("\\\\");
                    break;
                case '\n':
                    quoted.Append("\\n");
                    break;
                case '\t':
                    quoted.Append("\\t");
                    break;
                default:
                    if (c < 0x20)
                    {
                        quoted
                            .Append("\\u")
                            .Append(((int)c).ToString("x4", CultureInfo.InvariantCulture));
                    }
                    else
                    {
                        quoted.Append(c);
                    }

                    break;
            }
        }

        return quoted.Append('"').ToString();
    }
}
