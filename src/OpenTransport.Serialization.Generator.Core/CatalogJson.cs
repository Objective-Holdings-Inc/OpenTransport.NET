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
/// Writes the catalog text. The text is a function of the document alone: types ascending by the UTF-8 bytes of the name,
/// members in position order, two-space indentation, one member, case or enum member per line, <c>\n</c> line ends and a
/// final line feed. No timestamp, no path, no version of a tool.
/// </summary>
internal static class CatalogJson
{
    /// <summary>The catalog format this writer implements.</summary>
    internal const string FORMAT = "1.0";

    internal static string Write(CatalogDocument document)
    {
        var json = new StringBuilder();
        json.Append("{\n  \"format\": ").Append(Quote(FORMAT)).Append(",\n");
        json.Append("  \"info\": { \"title\": ")
            .Append(Quote(document.Title))
            .Append(", \"version\": ")
            .Append(Quote(document.Version))
            .Append(" },\n");
        var types = document
            .Types.OrderBy(t => t.Name, Comparer<string>.Create(MemberOrdering.CompareUtf8))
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

        json.Append("  \"services\": []");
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
        json.Append("    {\n      \"name\": ").Append(Quote(type.Name)).Append(",\n");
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
