// Copyright (c) 2026 Objective Holdings Inc.
// SPDX-License-Identifier: LicenseRef-Objective-Holdings-SAL-1.0
// Source-available, not open source. Use is subject to LICENSE.md in the repository root.
using System;
using System.Text;

namespace OpenTransport.Serialization;

/// <summary>
/// The case ids of one union type (OT-WIRE-530): the constant that the generated code of a union holds in a
/// <c>static readonly</c> field. On JSON a union value is an object whose first key is <c>$type</c> and holds the case
/// id; on MessagePack it is an array whose first item is the tag, the rank of the case id among the ids by their
/// UTF-8 bytes. The members of the case follow like the members of any object, so a case is read and written with
/// its own <see cref="ObjectShape"/>. A case is named by its index in the order the ids were given; the tag is the
/// shape's business, so the ids may be given in any order.
/// </summary>
public sealed class UnionShape
{
    private readonly string[] _ids;
    private readonly byte[][] _utf8;
    private readonly int[] _tags;
    private readonly int[] _casesByTag;

    /// <summary>Builds the shape of a union from its case ids.</summary>
    /// <param name="caseIds">The ids of the cases, each a wire name matching <c>^[a-z][A-Za-z0-9]*$</c> (OT-WIRE-527), none twice.</param>
    /// <exception cref="ArgumentException">There is no case, an id is not a wire name, or an id occurs twice: a defect of the generator, never of an input.</exception>
    public UnionShape(params ReadOnlySpan<string> caseIds)
    {
        if (caseIds.IsEmpty)
        {
            throw new ArgumentException("A union has at least one case.", nameof(caseIds));
        }

        _ids = new string[caseIds.Length];
        _utf8 = new byte[caseIds.Length][];
        for (var i = 0; i < caseIds.Length; i++)
        {
            var id = caseIds[i];
            if (!ObjectShape.IsWireName(id))
            {
                throw new ArgumentException(
                    $"'{id}' is not a wire name (OT-WIRE-527).",
                    nameof(caseIds)
                );
            }

            for (var j = 0; j < i; j++)
            {
                if (string.Equals(_ids[j], id, StringComparison.Ordinal))
                {
                    throw new ArgumentException($"'{id}' occurs twice.", nameof(caseIds));
                }
            }

            _ids[i] = id;
            _utf8[i] = Encoding.ASCII.GetBytes(id);
        }

        // A wire name is ASCII, so the ordinal order of the strings is the order of their UTF-8 bytes (OT-WIRE-527).
        _casesByTag = new int[caseIds.Length];
        for (var i = 0; i < _casesByTag.Length; i++)
        {
            _casesByTag[i] = i;
        }

        Array.Sort(_casesByTag, (a, b) => string.CompareOrdinal(_ids[a], _ids[b]));
        _tags = new int[caseIds.Length];
        for (var tag = 0; tag < _casesByTag.Length; tag++)
        {
            _tags[_casesByTag[tag]] = tag;
        }
    }

    /// <summary>The number of cases.</summary>
    public int Count => _ids.Length;

    /// <summary>The id of the case at <paramref name="index"/>, as it was given to the constructor.</summary>
    internal string Id(int index) => _ids[index];

    /// <summary>The tag of the case at <paramref name="index"/> on MessagePack: the rank of its id among the ids by UTF-8 bytes (OT-WIRE-530).</summary>
    internal int Tag(int index) => _tags[index];

    /// <summary>The index of the case with this tag, or -1 when the tag names no case.</summary>
    internal int IndexOfTag(ulong tag) => tag < (ulong)_casesByTag.Length ? _casesByTag[tag] : -1;

    /// <summary>The index of the case whose id is <paramref name="id"/>, or -1.</summary>
    internal int IndexOf(WireString id)
    {
        for (var i = 0; i < _utf8.Length; i++)
        {
            if (id.Equals(_utf8[i]))
            {
                return i;
            }
        }

        return -1;
    }
}
