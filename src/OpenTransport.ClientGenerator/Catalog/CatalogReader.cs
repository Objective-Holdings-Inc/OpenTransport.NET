// Copyright (c) 2026 Objective Holdings Inc.
// SPDX-License-Identifier: LicenseRef-Objective-Holdings-SAL-1.0
// Source-available, not open source. Use is subject to LICENSE.md in the repository root.
using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using OpenTransport.ClientGenerator.Json;

namespace OpenTransport.ClientGenerator.Catalog;

/// <summary>What reading a catalog gave: the model when the catalog is accepted, else the findings.</summary>
internal sealed record CatalogResult(CatalogModel? Model, IReadOnlyList<Finding> Findings);

/// <summary>
/// Reads and checks one catalog: strict JSON, the shape of the schema, the format version, the type rules, then the
/// semantic rules of services, hubs and operations. With <see cref="ServicesMode.Ignored"/> the service rules still run,
/// as the closed uses the services write count toward the limits of OT-CAT-022, and every finding of them but that limit
/// is dropped.
/// </summary>
internal static class CatalogReader
{
    private const string SUPPORTED_MAJOR = "1";
    private const int SUPPORTED_MINOR = 1;

    /// <summary>Reads <paramref name="utf8"/>; the model is null exactly when there is a finding.</summary>
    public static CatalogResult Read(
        ReadOnlySpan<byte> utf8,
        ServicesMode services = ServicesMode.Generate
    )
    {
        if (!StrictJson.TryParse(utf8, out var document, out var fault))
        {
            return new CatalogResult(
                null,
                [new Finding("schema", string.Empty, "not JSON: " + fault)]
            );
        }

        var findings = new List<Finding>();
        CheckNumbers(document!, findings);
        // The text rules come first: a string with no text cannot be read by any other rule.
        if (TextRules.Check(document!, findings))
        {
            findings.AddRange(CatalogShape.Validate(document!, IsNamespaced(document!)));
        }

        if (findings.Count > 0)
        {
            return new CatalogResult(null, CatalogShape.Sort(findings));
        }

        var format = document!.Get("format")!;
        if (!IsSupported(format.Text))
        {
            return new CatalogResult(
                null,
                [
                    new Finding(
                        "unsupported-format",
                        format.Path,
                        $"'{format.Text}' is not a catalog format this reader reads: the major is {SUPPORTED_MAJOR} and the highest minor is {SUPPORTED_MINOR.ToString(CultureInfo.InvariantCulture)} (OT-CAT-002)"
                    ),
                ]
            );
        }

        var model = CatalogModel.Read(document);
        var rules = new TypeRules(model, findings);
        rules.Run();
        var before = findings.Count;
        new ServiceRules(document, rules, findings).Run();
        if (services == ServicesMode.Ignored)
        {
            // Services are ignored: what they say is not judged. The closed uses they write still count toward the limits of
            // OT-CAT-022, which bound the work of every later rule in every mode, so the only finding kept is that limit.
            var limits = findings
                .Skip(before)
                .Where(f => f.Code == "generic-instantiation-limit")
                .ToList();
            findings.RemoveRange(before, findings.Count - before);
            findings.AddRange(limits);
        }

        rules.CheckClosedUses(model.ClosedUses, model.ServiceExpressions);
        ClientDefaultRules.Check(model, document, findings, rules);
        if (findings.Count > 0)
        {
            return new CatalogResult(null, CatalogShape.Sort(findings));
        }

        return new CatalogResult(
            services == ServicesMode.Ignored ? model.ForIgnoredServices() : model,
            []
        );
    }

    /// <summary>
    /// Whether the types have a namespace: false for format 1.0, true for 1.1. Null for any other text, which is refused
    /// at <c>/format</c> alone, so nothing that differs between the two formats is judged.
    /// </summary>
    private static bool? IsNamespaced(JsonValue document) =>
        document.Kind == JsonValueKind.Object
        && document.Get("format") is { Kind: JsonValueKind.String } format
            ? format.Text switch
            {
                "1.0" => false,
                "1.1" => true,
                _ => null,
            }
            : null;

    private static bool IsSupported(string version)
    {
        var parts = version.Split('.');
        return parts[0] == SUPPORTED_MAJOR
            && int.TryParse(parts[1], CultureInfo.InvariantCulture, out var minor)
            && minor <= SUPPORTED_MINOR;
    }

    /// <summary>A catalog holds integers only, written without a fraction, an exponent or a leading zero (OT-CAT-001).</summary>
    private static void CheckNumbers(JsonValue value, List<Finding> findings)
    {
        switch (value.Kind)
        {
            case JsonValueKind.Number:
                findings.Add(
                    new Finding(
                        "schema",
                        value.Path,
                        "a number of a catalog is an integer in canonical text of at most 40 characters: no fraction, exponent or leading zero (OT-CAT-001)"
                    )
                );
                break;
            case JsonValueKind.Object:
                foreach (var property in value.Properties)
                {
                    CheckNumbers(property.Value, findings);
                }

                break;
            case JsonValueKind.Array:
                foreach (var item in value.Items)
                {
                    CheckNumbers(item, findings);
                }

                break;
            default:
                break;
        }
    }
}
