// Copyright (c) 2026 Objective Holdings Inc.
// SPDX-License-Identifier: LicenseRef-Objective-Holdings-SAL-1.0
// Source-available, not open source. Use is subject to LICENSE.md in the repository root.
using System.Globalization;
using System.Text;

namespace OpenTransport.Serialization.Generator;

/// <summary>An indenting line writer for the emitted C#.</summary>
internal sealed class CodeWriter
{
    private readonly StringBuilder _text = new();
    private int _indent;

    internal CodeWriter(int indent = 0) => _indent = indent;

    internal int Indent => _indent;

    /// <summary>Runs <paramref name="write"/> one level deeper without a brace, for the lines of a <c>case</c>.</summary>
    internal void Indented(System.Action write)
    {
        _indent++;
        write();
        _indent--;
    }

    internal void Line(string text = "")
    {
        if (text.Length > 0)
        {
            _text.Append(' ', _indent * 4);
            _text.Append(text);
        }

        _text.Append('\n');
    }

    /// <summary>Writes <paramref name="header"/>, then <c>{</c>, and indents.</summary>
    internal void Open(string header)
    {
        Line(header);
        Line("{");
        _indent++;
    }

    /// <summary>Unindents and writes <c>}</c>.</summary>
    internal void Close()
    {
        _indent--;
        Line("}");
    }

    internal void Append(CodeWriter other) => _text.Append(other._text);

    internal static string N(int number) => number.ToString(CultureInfo.InvariantCulture);

    public override string ToString() => _text.ToString();
}
