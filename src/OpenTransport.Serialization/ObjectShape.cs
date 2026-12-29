// Copyright (c) 2026 Objective Holdings Inc.
// SPDX-License-Identifier: LicenseRef-Objective-Holdings-SAL-1.0
// Source-available, not open source. Use is subject to LICENSE.md in the repository root.
using System;
using System.Text;

namespace OpenTransport.Serialization;

/// <summary>
/// The member names of one object type in position order (OT-WIRE-523, OT-WIRE-524): the constant that the generated
/// code of a type holds in a <c>static readonly</c> field and hands to every read and write of its members. On
/// MessagePack nothing names a member and only <see cref="Count"/> is used, as the length of the array (OT-WIRE-520).
/// On JSON a reader compares the next name of the text with the name expected at the current position and, only
/// when they differ, looks the name up here to say which rule it breaks (OT-WIRE-526); a writer copies the prepared
/// <c>"name":</c> bytes. The shape is built once, so a read or write of an object allocates nothing for it.
/// </summary>
public sealed class ObjectShape
{
    private readonly byte[][] _names;
    private readonly byte[][] _prefixes;

    /// <summary>Builds the shape of a type from its member names in position order.</summary>
    /// <param name="names">The wire names, each matching <c>^[a-z][A-Za-z0-9]*$</c> (OT-WIRE-527), none twice.</param>
    /// <exception cref="ArgumentException">A name does not match the pattern or occurs twice: a defect of the generator, never of an input.</exception>
    public ObjectShape(params ReadOnlySpan<string> names)
    {
        _names = new byte[names.Length][];
        _prefixes = new byte[names.Length][];
        for (var i = 0; i < names.Length; i++)
        {
            var name = names[i];
            if (!IsWireName(name))
            {
                throw new ArgumentException(
                    $"'{name}' is not a wire name (OT-WIRE-527).",
                    nameof(names)
                );
            }

            for (var j = 0; j < i; j++)
            {
                if (string.Equals(names[j], name, StringComparison.Ordinal))
                {
                    throw new ArgumentException($"'{name}' occurs twice.", nameof(names));
                }
            }

            _names[i] = Encoding.ASCII.GetBytes(name);
            _prefixes[i] = Encoding.ASCII.GetBytes($"\"{name}\":");
        }
    }

    /// <summary>The number of members of the type, every level of its inheritance included.</summary>
    public int Count => _names.Length;

    /// <summary>Whether <paramref name="name"/> matches <c>^[a-z][A-Za-z0-9]*$</c> (OT-WIRE-527).</summary>
    /// <param name="name">The candidate wire name.</param>
    /// <returns><see langword="true"/> for a valid wire name.</returns>
    internal static bool IsWireName(ReadOnlySpan<char> name)
    {
        if (name.IsEmpty || name[0] is not (>= 'a' and <= 'z'))
        {
            return false;
        }

        foreach (var c in name[1..])
        {
            if (c is not ((>= 'a' and <= 'z') or (>= 'A' and <= 'Z') or (>= '0' and <= '9')))
            {
                return false;
            }
        }

        return true;
    }

    /// <summary>The bytes <c>"name":</c> of the member at <paramref name="position"/>.</summary>
    internal ReadOnlySpan<byte> Prefix(int position) => _prefixes[position];

    /// <summary>The position of the member with this name, or -1 when the type declares none; the comparison is exact and case-sensitive (OT-WIRE-525).</summary>
    internal int IndexOf(ReadOnlySpan<byte> name)
    {
        for (var i = 0; i < _names.Length; i++)
        {
            if (name.SequenceEqual(_names[i]))
            {
                return i;
            }
        }

        return -1;
    }
}
