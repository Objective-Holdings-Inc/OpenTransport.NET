// Copyright (c) 2026 Objective Holdings Inc.
// SPDX-License-Identifier: LicenseRef-Objective-Holdings-SAL-1.0
// Source-available, not open source. Use is subject to LICENSE.md in the repository root.
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using OpenTransport.ClientGenerator.Catalog;
using OpenTransport.ClientGenerator.Json;

namespace OpenTransport.ClientGenerator.Config;

/// <summary>How the generated files are laid out.</summary>
internal enum Layout
{
    /// <summary>One file <c>&lt;Type&gt;.g.cs</c> per catalog entry.</summary>
    FilePerType,

    /// <summary>One file <c>&lt;namespace&gt;.g.cs</c> with every entry.</summary>
    PerNamespace,
}

/// <summary>
/// The settings of one run, complete. Nothing in them reaches a wire form (design lock D1): they name the catalog, where to
/// write, the namespace, the file layout, the visibility of the types, and whether a catalog with services is generated or
/// processed on its types alone. <c>TypesNamespace</c> is set when the contract types already exist in that C# namespace: the
/// generator then writes no type and the generated code refers to them.
/// </summary>
internal sealed record GeneratorConfig(
    string CatalogPath,
    string OutputPath,
    string Namespace,
    Layout Layout,
    bool PublicTypes,
    ServicesMode Services,
    string? TypesNamespace = null
);

/// <summary>
/// The settings one source gave (the config file or the command line): every one may be absent, and a later source
/// overrides an earlier one. Paths are already absolute.
/// </summary>
internal sealed record ConfigValues(
    string? CatalogPath = null,
    string? OutputPath = null,
    string? Namespace = null,
    Layout? Layout = null,
    bool? PublicTypes = null,
    ServicesMode? Services = null,
    string? TypesNamespace = null
)
{
    /// <summary>These values, with every value <paramref name="other"/> gives replacing the one here.</summary>
    public ConfigValues Override(ConfigValues other) =>
        new(
            other.CatalogPath ?? CatalogPath,
            other.OutputPath ?? OutputPath,
            other.Namespace ?? Namespace,
            other.Layout ?? Layout,
            other.PublicTypes ?? PublicTypes,
            other.Services ?? Services,
            other.TypesNamespace ?? TypesNamespace
        );

    /// <summary>The complete settings; a required value that is missing is a finding.</summary>
    public GeneratorConfig? Complete(List<Finding> findings, string source)
    {
        var before = findings.Count;
        foreach (
            var (name, present) in new[]
            {
                ("catalog", CatalogPath),
                ("output", OutputPath),
                ("namespace", Namespace),
            }
        )
        {
            if (present is null)
            {
                findings.Add(
                    new Finding(
                        ConfigReader.CODE,
                        string.Empty,
                        $"the required value '{name}' is missing ({source})"
                    )
                );
            }
        }

        if (TypesNamespace is not null && Services == ServicesMode.Ignored)
        {
            findings.Add(
                new Finding(
                    ConfigReader.CODE,
                    string.Empty,
                    $"'typesNamespace' writes the stubs for types that exist, and 'services': 'ignored' writes only types: there is nothing left to write ({source})"
                )
            );
        }

        if (TypesNamespace is not null && TypesNamespace == Namespace)
        {
            findings.Add(
                new Finding(
                    ConfigReader.CODE,
                    string.Empty,
                    $"'typesNamespace' and 'namespace' are both '{TypesNamespace}': a type of that namespace could be taken for a generated class of the same name, so the stubs go to a namespace of their own ({source})"
                )
            );
        }

        return findings.Count > before
            ? null
            : new GeneratorConfig(
                CatalogPath!,
                OutputPath!,
                Namespace!,
                Layout ?? Config.Layout.FilePerType,
                PublicTypes ?? true,
                Services ?? ServicesMode.Generate,
                TypesNamespace
            );
    }
}

/// <summary>Reads the config file with the strict JSON reader, and the values of the command line with the same checks.</summary>
internal static partial class ConfigReader
{
    /// <summary>The code of a config fault; the pointer is into the config file.</summary>
    public const string CODE = "OTG0002";

    /// <summary>The default config file name.</summary>
    public const string DEFAULT_FILE_NAME = "opentransport.generator.json";

    [GeneratedRegex(@"^[A-Za-z_][A-Za-z0-9_]*\z", RegexOptions.CultureInvariant)]
    private static partial Regex Identifier();

    /// <summary>Reads <paramref name="utf8"/>; relative paths are taken from <paramref name="directory"/>.</summary>
    public static (ConfigValues? Values, IReadOnlyList<Finding> Findings) Read(
        ReadOnlySpan<byte> utf8,
        string directory
    )
    {
        if (!StrictJson.TryParse(utf8, out var root, out var fault))
        {
            return (null, [Fault(string.Empty, "the config is not JSON: " + fault)]);
        }

        var findings = new List<Finding>();
        if (root!.Kind != JsonValueKind.Object)
        {
            return (null, [Fault(string.Empty, "the config is a JSON object")]);
        }

        var values = new ConfigValues();
        foreach (var (name, value) in root.Properties)
        {
            switch (name)
            {
                case "catalog":
                    values = values with { CatalogPath = Path(value, directory, findings) };
                    break;
                case "output":
                    values = values with { OutputPath = Path(value, directory, findings) };
                    break;
                case "namespace":
                    values = values with { Namespace = Namespace(value, findings) };
                    break;
                case "typesNamespace":
                    values = values with
                    {
                        TypesNamespace = Namespace(value, findings, namesFile: false),
                    };
                    break;
                case "layout":
                    values = values with { Layout = Layout(value, findings) };
                    break;
                case "visibility":
                    values = values with { PublicTypes = Visibility(value, findings) };
                    break;
                case "services":
                    values = values with { Services = Services(value, findings) };
                    break;
                case "client":
                    findings.Add(
                        Fault(
                            value.Path,
                            "the key 'client' is reserved for the client generator (slice S7b) and is not read yet"
                        )
                    );
                    break;
                default:
                    findings.Add(
                        Fault(
                            value.Path,
                            $"the key '{name}' is not a config key; the config has no option that could change a wire form (a prefix would change the id of a union case)"
                        )
                    );
                    break;
            }
        }

        return findings.Count > 0 ? (null, CatalogShape.Sort(findings)) : (values, []);
    }

    /// <summary>The value of a command-line option, checked like its config key. The pointer names the option.</summary>
    public static ConfigValues FromOption(
        string option,
        string text,
        string directory,
        List<Finding> findings
    )
    {
        var value = JsonValue.StringOf(option, text);
        return option switch
        {
            "--catalog" => new ConfigValues(CatalogPath: Path(value, directory, findings)),
            "--output" => new ConfigValues(OutputPath: Path(value, directory, findings)),
            "--namespace" => new ConfigValues(Namespace: Namespace(value, findings)),
            "--types-namespace" => new ConfigValues(
                TypesNamespace: Namespace(value, findings, namesFile: false)
            ),
            "--layout" => new ConfigValues(Layout: Layout(value, findings)),
            "--visibility" => new ConfigValues(PublicTypes: Visibility(value, findings)),
            "--services" => new ConfigValues(Services: Services(value, findings)),
            _ => throw new ArgumentOutOfRangeException(
                nameof(option),
                option,
                "not a value option"
            ),
        };
    }

    private static Finding Fault(string path, string message) => new(CODE, path, message);

    private static string? Text(JsonValue value, List<Finding> findings)
    {
        if (value.Kind != JsonValueKind.String || value.Text.Length == 0)
        {
            findings.Add(Fault(value.Path, "must be a non-empty string"));
            return null;
        }

        return value.Text;
    }

    /// <summary>A path: non-empty text without a character the file system cannot hold (a NUL, and on Windows the others).</summary>
    private static string? Path(JsonValue value, string directory, List<Finding> findings)
    {
        var text = Text(value, findings);
        if (text is null)
        {
            return null;
        }

        if (text.IndexOfAny(System.IO.Path.GetInvalidPathChars()) >= 0)
        {
            findings.Add(
                Fault(
                    value.Path,
                    "the path holds a character that a file name cannot hold (a NUL or a control character)"
                )
            );
            return null;
        }

        return System.IO.Path.GetFullPath(System.IO.Path.Combine(directory, text));
    }

    /// <summary>
    /// A C# namespace. The namespace of the generated files names a file (<c>&lt;namespace&gt;.g.cs</c>), so a Windows device name is
    /// refused there; the namespace of existing types names no file, so only the C# rules apply.
    /// </summary>
    private static string? Namespace(JsonValue value, List<Finding> findings, bool namesFile = true)
    {
        var text = Text(value, findings);
        if (text is null)
        {
            return null;
        }

        var bad = text.Split('.')
            .FirstOrDefault(s =>
                !Identifier().IsMatch(s)
                || ReservedNames.CSharpKeywords.Contains(s)
                || ReservedNames.CSharpInternalKeywords.Contains(s)
                || (namesFile && ReservedNames.DeviceNames.Contains(s.ToUpperInvariant()))
                || s == "global"
            );
        if (bad is not null)
        {
            findings.Add(
                Fault(
                    value.Path,
                    namesFile
                        ? $"'{text}' is not a C# namespace that makes a file name: '{bad}' is not an identifier that is no keyword, no Roslyn internal keyword (__arglist) and no Windows device name (Con, Aux, Nul, Com1)"
                        : $"'{text}' is not a C# namespace: '{bad}' is not an identifier that is no keyword and no Roslyn internal keyword (__arglist)"
                )
            );
            return null;
        }

        return text;
    }

    private static Layout? Layout(JsonValue value, List<Finding> findings) =>
        Choice<Layout?>(
            value,
            findings,
            ("file-per-type", Config.Layout.FilePerType),
            ("per-namespace", Config.Layout.PerNamespace)
        );

    private static bool? Visibility(JsonValue value, List<Finding> findings) =>
        Choice<bool?>(value, findings, ("public", true), ("internal", false));

    private static ServicesMode? Services(JsonValue value, List<Finding> findings) =>
        Choice<ServicesMode?>(value, findings, ("ignored", ServicesMode.Ignored));

    private static T? Choice<T>(
        JsonValue value,
        List<Finding> findings,
        params (string Name, T Value)[] choices
    )
    {
        if (value.Kind == JsonValueKind.String)
        {
            foreach (var (name, chosen) in choices)
            {
                if (name == value.Text)
                {
                    return chosen;
                }
            }
        }

        findings.Add(
            Fault(value.Path, "must be one of " + string.Join(", ", choices.Select(c => c.Name)))
        );
        return default;
    }
}
