// Copyright (c) 2026 Objective Holdings Inc.
// SPDX-License-Identifier: LicenseRef-Objective-Holdings-SAL-1.0
// Source-available, not open source. Use is subject to LICENSE.md in the repository root.
using System;
using System.Text.Encodings.Web;
using OpenTransport.Serialization;

namespace OpenTransport.AGUI;

/// <summary>
/// Delegates to <see cref="JavaScriptEncoder.Default"/> except that an unpaired UTF-16 surrogate is refused
/// instead of being replaced with U+FFFD.
/// </summary>
internal sealed class RefuseUnpairedSurrogateJavaScriptEncoder : JavaScriptEncoder
{
    internal static RefuseUnpairedSurrogateJavaScriptEncoder Instance { get; } = new();

    private RefuseUnpairedSurrogateJavaScriptEncoder() { }

    public override int MaxOutputCharactersPerInputCharacter =>
        Default.MaxOutputCharactersPerInputCharacter;

    public override bool WillEncode(int unicodeScalar) => Default.WillEncode(unicodeScalar);

    public override unsafe bool TryEncodeUnicodeScalar(
        int unicodeScalar,
        char* buffer,
        int bufferLength,
        out int numberOfCharactersWritten
    ) =>
        Default.TryEncodeUnicodeScalar(
            unicodeScalar,
            buffer,
            bufferLength,
            out numberOfCharactersWritten
        );

    public override unsafe int FindFirstCharacterToEncode(char* text, int textLength)
    {
        for (var i = 0; i < textLength; i++)
        {
            var c = text[i];
            if (char.IsHighSurrogate(c))
            {
                if (i + 1 >= textLength || !char.IsLowSurrogate(text[i + 1]))
                {
                    throw new AguiJsonEncodeException(WireReason.UnpairedSurrogate);
                }

                i++;
                continue;
            }

            if (char.IsLowSurrogate(c))
            {
                throw new AguiJsonEncodeException(WireReason.UnpairedSurrogate);
            }
        }

        return Default.FindFirstCharacterToEncode(text, textLength);
    }
}
