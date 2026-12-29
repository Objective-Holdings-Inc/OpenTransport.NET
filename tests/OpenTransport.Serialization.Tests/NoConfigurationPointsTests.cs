// Copyright (c) 2026 Objective Holdings Inc.
// SPDX-License-Identifier: LicenseRef-Objective-Holdings-SAL-1.0
// Source-available, not open source. Use is subject to LICENSE.md in the repository root.
using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using TUnit.Core;

namespace OpenTransport.Serialization.Tests;

/// <summary>
/// Guard of design lock D1: the serialization surface has no option, resolver, converter, naming policy, context,
/// switch or attribute that could change a wire form. The test reads the public surface of the assembly.
/// </summary>
internal sealed class NoConfigurationPointsTests
{
    private static readonly string[] FORBIDDEN_WORDS =
    [
        "Option",
        "Resolver",
        "Converter",
        "Policy",
        "Context",
        "Setting",
        "Configur",
        "Profile",
        "Switch",
        "Naming",
        "Flexible",
        "Lenient",
        "Culture",
    ];

    [Test]
    public void SerializationSurfaceHasNoOptions()
    {
        var assembly = typeof(WireReason).Assembly;
        var types = assembly.GetExportedTypes();
        Expect.That(types.Length > 0, "no exported types");
        var findings = new List<string>();
        foreach (var type in types)
        {
            CheckName(type.Name, type.FullName!, findings);
            // [ClientDefault] is a catalog marker for a constructor constant (OT-CAT-110). Codecs ignore it;
            // ClientDefaultWireTests pins the bytes identical with and without the marker.
            if (type.IsSubclassOf(typeof(Attribute)) && type != typeof(ClientDefaultAttribute))
            {
                findings.Add($"{type.FullName} is an attribute");
            }

            foreach (
                var member in type.GetMembers(
                    BindingFlags.Public
                        | BindingFlags.Instance
                        | BindingFlags.Static
                        | BindingFlags.DeclaredOnly
                )
            )
            {
                CheckName(member.Name, $"{type.FullName}.{member.Name}", findings);
                foreach (var used in TypesUsedBy(member))
                {
                    var name = used.FullName ?? used.Name;
                    if (
                        name.StartsWith("System.Text.Json", StringComparison.Ordinal)
                        || name.Contains("Options", StringComparison.Ordinal)
                        || name.Contains("Converter", StringComparison.Ordinal)
                        || name.Contains("IFormatProvider", StringComparison.Ordinal)
                        || name.Contains("CultureInfo", StringComparison.Ordinal)
                    )
                    {
                        findings.Add($"{type.FullName}.{member.Name} uses {name}");
                    }
                }
            }
        }

        Expect.That(
            findings.Count == 0,
            $"configuration points on the public surface:\n{string.Join("\n", findings)}"
        );
    }

    [Test]
    public void TheAssemblyReferencesNoSerializerLibrary()
    {
        var references = typeof(WireReason)
            .Assembly.GetReferencedAssemblies()
            .Select(a => a.Name!)
            .ToList();
        Expect.That(
            !references.Any(r =>
                r.Contains("Json", StringComparison.OrdinalIgnoreCase)
                || r.Contains("MessagePack", StringComparison.OrdinalIgnoreCase)
                || r.Contains("Serialization", StringComparison.OrdinalIgnoreCase)
            ),
            $"references: {string.Join(", ", references)}"
        );
    }

    private static void CheckName(string name, string where, List<string> findings)
    {
        foreach (var word in FORBIDDEN_WORDS)
        {
            if (name.Contains(word, StringComparison.OrdinalIgnoreCase))
            {
                findings.Add($"{where} contains '{word}'");
            }
        }
    }

    private static IEnumerable<Type> TypesUsedBy(MemberInfo member)
    {
        switch (member)
        {
            case MethodBase method:
                foreach (var parameter in method.GetParameters())
                {
                    yield return parameter.ParameterType;
                }

                if (method is MethodInfo info)
                {
                    yield return info.ReturnType;
                }

                break;
            case PropertyInfo property:
                yield return property.PropertyType;
                break;
            case FieldInfo field:
                yield return field.FieldType;
                break;
        }
    }
}
