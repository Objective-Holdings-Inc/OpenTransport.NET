// Copyright (c) 2026 Objective Holdings Inc.
// SPDX-License-Identifier: LicenseRef-Objective-Holdings-SAL-1.0
// Source-available, not open source. Use is subject to LICENSE.md in the repository root.
using System;
using System.Buffers;
using System.Linq;
using System.Reflection;
using System.Text;

namespace OpenTransport.Serialization.Generator.Tests;

/// <summary>Runs the generated codecs of a loaded assembly by name: the tests have no compile-time reference to them.</summary>
internal static class Codecs
{
    internal static Type Codec(Assembly assembly, string name) =>
        assembly.GetType("OpenTransport.Serialization.Generated." + name)
        ?? throw new InvalidOperationException(
            "no codec "
                + name
                + "; there are: "
                + string.Join(", ", assembly.GetTypes().Select(t => t.FullName))
        );

    /// <summary>Reads <paramref name="body"/> with <c>Codec.wire.Read(ReadOnlySequence, out T)</c>.</summary>
    internal static (WireReason Reason, object? Value) Read(
        Assembly assembly,
        string name,
        string wire,
        byte[] body
    )
    {
        var type = Codec(assembly, name)
            .GetNestedType(wire, BindingFlags.NonPublic | BindingFlags.Public)!;
        var method = type.GetMethods(
                BindingFlags.NonPublic | BindingFlags.Public | BindingFlags.Static
            )
            .Single(m =>
                m.Name == "Read"
                && m.GetParameters()[0].ParameterType == typeof(ReadOnlySequence<byte>)
            );
        var args = new object?[] { new ReadOnlySequence<byte>(body), null };
        var reason = (WireReason)method.Invoke(null, args)!;
        return (reason, args[1]);
    }

    internal static (WireReason Reason, byte[] Bytes) Write(
        Assembly assembly,
        string name,
        string wire,
        object? value
    )
    {
        var type = Codec(assembly, name)
            .GetNestedType(wire, BindingFlags.NonPublic | BindingFlags.Public)!;
        var method = type.GetMethods(
                BindingFlags.NonPublic | BindingFlags.Public | BindingFlags.Static
            )
            .Single(m =>
                m.Name == "Write"
                && m.GetParameters().Length == 2
                && m.GetParameters()[1].ParameterType == typeof(IBufferWriter<byte>)
            );
        var buffer = new ArrayBufferWriter<byte>();
        var reason = (WireReason)method.Invoke(null, [value, buffer])!;
        return (reason, buffer.WrittenSpan.ToArray());
    }

    internal static byte[] Utf8(string text) => Encoding.UTF8.GetBytes(text);
}
