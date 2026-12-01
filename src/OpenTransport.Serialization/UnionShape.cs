using System;
using System.Text;

namespace OpenTransport.Serialization;

/// <summary>
/// The case ids of one union type on the JSON wire (OT-WIRE-530): the constant that the generated code of a union
/// holds in a <c>static readonly</c> field. A union value is a JSON object whose first key is <c>$type</c> and holds
/// the case id; the members of the case follow like the members of any object, so a case is read and written with
/// its own <see cref="ObjectShape"/>.
/// </summary>
public sealed class UnionShape
{
    private readonly string[] _ids;
    private readonly byte[][] _utf8;

    /// <summary>Builds the shape of a union from its case ids.</summary>
    /// <param name="caseIds">The ids of the cases, each non-empty and a well-formed string, none twice.</param>
    /// <exception cref="ArgumentException">There is no case, an id is empty or holds an unpaired surrogate, or an id occurs twice: a defect of the generator, never of an input.</exception>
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
            if (string.IsNullOrEmpty(id) || !WireLimits.TryMeasureUtf8(id, out _))
            {
                throw new ArgumentException(
                    "A case id is empty or not well-formed.",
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
            _utf8[i] = Encoding.UTF8.GetBytes(id);
        }
    }

    /// <summary>The number of cases.</summary>
    public int Count => _ids.Length;

    /// <summary>The id of the case at <paramref name="index"/>, as it was given to the constructor.</summary>
    internal string Id(int index) => _ids[index];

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
