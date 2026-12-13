// Copyright (c) 2026 Objective Holdings Inc.
// SPDX-License-Identifier: LicenseRef-Objective-Holdings-SAL-1.0
// Source-available, not open source. Use is subject to LICENSE.md in the repository root.
using System.Text;

namespace OpenTransport.ClientGenerator.Emit;

/// <summary>Writes lines with a four-space indentation and <c>\n</c> line ends, so the text never depends on the host.</summary>
internal sealed class CodeBuilder
{
    private readonly StringBuilder _text = new();
    private int _indent;

    /// <summary>The number of characters written so far.</summary>
    public int Length => _text.Length;

    /// <summary>Appends one line at the current indentation; an empty line carries no spaces.</summary>
    public CodeBuilder Line(string text = "")
    {
        if (text.Length > 0)
        {
            _ = _text.Append(' ', _indent * 4).Append(text);
        }

        _ = _text.Append('\n');
        return this;
    }

    /// <summary>Opens a block: the line, then <c>{</c>, then one level deeper.</summary>
    public CodeBuilder Open(string header)
    {
        Line(header);
        Line("{");
        _indent++;
        return this;
    }

    /// <summary>Closes the block opened last.</summary>
    public CodeBuilder Close()
    {
        _indent--;
        return Line("}");
    }

    /// <inheritdoc/>
    public override string ToString() => _text.ToString();
}
