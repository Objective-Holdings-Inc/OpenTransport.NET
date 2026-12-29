// Copyright (c) 2026 Objective Holdings Inc.
// SPDX-License-Identifier: LicenseRef-Objective-Holdings-SAL-1.0
// Source-available, not open source. Use is subject to LICENSE.md in the repository root.
using System;

namespace OpenTransport.Serialization;

/// <summary>
/// The outcome of a strict read or write: <see cref="None"/> for success, otherwise exactly one reason
/// code of the closed list <c>reasons</c> in <c>spec/slots.json</c>. The members after <see cref="None"/>
/// follow the order of that list; a test compares them with the table.
/// </summary>
public enum WireReason
{
    /// <summary>The read or write succeeded.</summary>
    None = 0,

    /// <summary><c>syntax</c>: the bytes are not a well-formed MessagePack value or JSON text.</summary>
    Syntax,

    /// <summary><c>wrong-type</c>: a token of another kind or format than the slot expects.</summary>
    WrongType,

    /// <summary><c>under-read</c>: the input ends before the value is complete.</summary>
    UnderRead,

    /// <summary><c>trailing-bytes</c>: bytes follow the top-level value.</summary>
    TrailingBytes,

    /// <summary><c>non-shortest</c>: an int, str, bin, array or map header longer than the shortest one.</summary>
    NonShortest,

    /// <summary><c>ext-mismatch</c>: an ext code other than the slot's, an unassigned code, or a non-fixext ext format.</summary>
    ExtMismatch,

    /// <summary><c>length</c>: the slot's ext code in another fixext width.</summary>
    Length,

    /// <summary><c>range</c>: a value outside the kind's range, precision or exponent range.</summary>
    Range,

    /// <summary><c>non-finite</c>: NaN or an infinity in a float or decimal slot.</summary>
    NonFinite,

    /// <summary><c>non-canonical</c>: bits that are not the canonical encoding of any datum.</summary>
    NonCanonical,

    /// <summary><c>negative-zero</c>: a decimal negative zero.</summary>
    NegativeZero,

    /// <summary><c>non-canonical-text</c>: a text that is not the canonical text of the value it denotes.</summary>
    NonCanonicalText,

    /// <summary><c>too-long</c>: a number token longer than the kind's bound.</summary>
    TooLong,

    /// <summary><c>invalid-utf8</c>: string bytes that are not well-formed UTF-8.</summary>
    InvalidUtf8,

    /// <summary><c>unpaired-surrogate</c>: a writer-side UTF-16 string with an unpaired surrogate.</summary>
    UnpairedSurrogate,

    /// <summary><c>duplicate-key</c>: a key repeated in a map or object.</summary>
    DuplicateKey,

    /// <summary><c>unsorted-key</c>: map keys not in ascending UTF-8 byte order.</summary>
    UnsortedKey,

    /// <summary><c>unknown-member</c>: an object member the type does not declare.</summary>
    UnknownMember,

    /// <summary><c>missing-member</c>: a declared object member that is absent.</summary>
    MissingMember,

    /// <summary><c>member-order</c>: an object member out of the member order.</summary>
    MemberOrder,

    /// <summary><c>escaped-name</c>: a JSON member name that contains an escape.</summary>
    EscapedName,

    /// <summary><c>undeclared-enum</c>: an enum value the type does not declare.</summary>
    UndeclaredEnum,

    /// <summary><c>flags-mask</c>: a flags bit outside the declared members.</summary>
    FlagsMask,

    /// <summary><c>null-not-allowed</c>: null in a slot that is not nullable.</summary>
    NullNotAllowed,

    /// <summary><c>depth</c>: nesting deeper than 64.</summary>
    Depth,

    /// <summary><c>sub-microsecond</c>: a writer-side time or duration value finer than one microsecond.</summary>
    SubMicrosecond,

    /// <summary><c>union-tag</c>: a union value whose first key is not <c>$type</c>, or whose case id is absent or undeclared.</summary>
    UnionTag,

    /// <summary><c>integral-double</c>: a json-kind float whose value is an integer within int64.</summary>
    IntegralDouble,
}

/// <summary>The reason codes of <see cref="WireReason"/> as the vector files and the slot table spell them.</summary>
public static class WireReasonExtensions
{
    /// <summary>The code of the reason, such as <c>non-canonical-text</c>; <c>none</c> for <see cref="WireReason.None"/>.</summary>
    /// <param name="reason">The reason.</param>
    /// <returns>The code, a constant string.</returns>
    public static string ToCode(this WireReason reason) =>
        reason switch
        {
            WireReason.None => "none",
            WireReason.Syntax => "syntax",
            WireReason.WrongType => "wrong-type",
            WireReason.UnderRead => "under-read",
            WireReason.TrailingBytes => "trailing-bytes",
            WireReason.NonShortest => "non-shortest",
            WireReason.ExtMismatch => "ext-mismatch",
            WireReason.Length => "length",
            WireReason.Range => "range",
            WireReason.NonFinite => "non-finite",
            WireReason.NonCanonical => "non-canonical",
            WireReason.NegativeZero => "negative-zero",
            WireReason.NonCanonicalText => "non-canonical-text",
            WireReason.TooLong => "too-long",
            WireReason.InvalidUtf8 => "invalid-utf8",
            WireReason.UnpairedSurrogate => "unpaired-surrogate",
            WireReason.DuplicateKey => "duplicate-key",
            WireReason.UnsortedKey => "unsorted-key",
            WireReason.UnknownMember => "unknown-member",
            WireReason.MissingMember => "missing-member",
            WireReason.MemberOrder => "member-order",
            WireReason.EscapedName => "escaped-name",
            WireReason.UndeclaredEnum => "undeclared-enum",
            WireReason.FlagsMask => "flags-mask",
            WireReason.NullNotAllowed => "null-not-allowed",
            WireReason.Depth => "depth",
            WireReason.SubMicrosecond => "sub-microsecond",
            WireReason.UnionTag => "union-tag",
            WireReason.IntegralDouble => "integral-double",
            _ => throw new ArgumentOutOfRangeException(nameof(reason)),
        };
}
