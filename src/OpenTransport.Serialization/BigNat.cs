// Copyright (c) 2026 Objective Holdings Inc.
// SPDX-License-Identifier: LicenseRef-Objective-Holdings-SAL-1.0
// Source-available, not open source. Use is subject to LICENSE.md in the repository root.
using System;
using System.Numerics;

namespace OpenTransport.Serialization;

/// <summary>
/// A natural number of up to <c>MAX_WORDS</c> 32-bit words over caller-provided (stack) storage:
/// exactly the operations the binary128 text algorithms need. Every operation is exact.
/// </summary>
internal ref struct BigNat
{
    /// <summary>The words one number needs at most: 19200 bits, above the 17000 bits binary128 asks for.</summary>
    internal const int MAX_WORDS = 600;

    private readonly Span<uint> _words;
    private int _length;

    internal BigNat(Span<uint> storage)
    {
        _words = storage;
        _length = 0;
    }

    internal readonly bool IsZero => _length == 0;

    internal readonly int BitLength =>
        _length == 0 ? 0 : (_length * 32) - BitOperations.LeadingZeroCount(_words[_length - 1]);

    internal void SetZero() => _length = 0;

    internal void Set(UInt128 value)
    {
        _words[0] = (uint)value;
        _words[1] = (uint)(value >> 32);
        _words[2] = (uint)(value >> 64);
        _words[3] = (uint)(value >> 96);
        _length = 4;
        Trim();
    }

    internal void CopyFrom(in BigNat other)
    {
        other._words[..other._length].CopyTo(_words);
        _length = other._length;
    }

    internal void MulSmall(uint factor)
    {
        ulong carry = 0;
        for (var i = 0; i < _length; i++)
        {
            var product = ((ulong)_words[i] * factor) + carry;
            _words[i] = (uint)product;
            carry = product >> 32;
        }

        if (carry != 0)
        {
            _words[_length++] = (uint)carry;
        }
    }

    internal void AddSmall(uint addend)
    {
        ulong carry = addend;
        for (var i = 0; i < _length && carry != 0; i++)
        {
            var sum = _words[i] + carry;
            _words[i] = (uint)sum;
            carry = sum >> 32;
        }

        if (carry != 0)
        {
            _words[_length++] = (uint)carry;
        }
    }

    /// <summary>Multiplies by 10 to the <paramref name="power"/>.</summary>
    internal void MulPow10(int power)
    {
        while (power >= 9)
        {
            MulSmall(1_000_000_000);
            power -= 9;
        }

        if (power > 0)
        {
            MulSmall(Pow10Small(power));
        }
    }

    internal void ShiftLeft(int bits)
    {
        if (_length == 0 || bits == 0)
        {
            return;
        }

        var wordShift = bits / 32;
        var bitShift = bits % 32;
        var newLength = _length + wordShift + 1;
        for (var i = newLength - 1; i >= 0; i--)
        {
            var source = i - wordShift;
            var high = source >= 0 && source < _length ? _words[source] : 0u;
            var low = source - 1 >= 0 && source - 1 < _length ? _words[source - 1] : 0u;
            _words[i] = bitShift == 0 ? high : (high << bitShift) | (low >> (32 - bitShift));
        }

        _length = newLength;
        Trim();
    }

    internal void ShiftRightOne()
    {
        uint carry = 0;
        for (var i = _length - 1; i >= 0; i--)
        {
            var word = _words[i];
            _words[i] = (word >> 1) | (carry << 31);
            carry = word & 1;
        }

        Trim();
    }

    internal void Add(in BigNat other)
    {
        var length = Math.Max(_length, other._length);
        ulong carry = 0;
        for (var i = 0; i < length; i++)
        {
            var a = i < _length ? _words[i] : 0u;
            var b = i < other._length ? other._words[i] : 0u;
            var sum = a + (ulong)b + carry;
            _words[i] = (uint)sum;
            carry = sum >> 32;
        }

        _length = length;
        if (carry != 0)
        {
            _words[_length++] = (uint)carry;
        }
    }

    /// <summary>Subtracts <paramref name="other"/>, which must not be greater than this number.</summary>
    internal void Subtract(in BigNat other)
    {
        long borrow = 0;
        for (var i = 0; i < _length; i++)
        {
            var b = i < other._length ? other._words[i] : 0u;
            var difference = _words[i] - (long)b - borrow;
            if (difference < 0)
            {
                difference += 1L << 32;
                borrow = 1;
            }
            else
            {
                borrow = 0;
            }

            _words[i] = (uint)difference;
        }

        Trim();
    }

    internal readonly int CompareTo(in BigNat other)
    {
        if (_length != other._length)
        {
            return _length < other._length ? -1 : 1;
        }

        for (var i = _length - 1; i >= 0; i--)
        {
            if (_words[i] != other._words[i])
            {
                return _words[i] < other._words[i] ? -1 : 1;
            }
        }

        return 0;
    }

    /// <summary>Compares this + <paramref name="addend"/> with <paramref name="limit"/> without changing any of them; <paramref name="scratch"/> holds the sum.</summary>
    internal readonly int CompareSum(in BigNat addend, in BigNat limit, ref BigNat scratch)
    {
        scratch.CopyFrom(this);
        scratch.Add(addend);
        return scratch.CompareTo(limit);
    }

    internal readonly UInt128 ToUInt128()
    {
        UInt128 value = 0;
        for (var i = Math.Min(_length, 4) - 1; i >= 0; i--)
        {
            value = (value << 32) | _words[i];
        }

        return value;
    }

    private void Trim()
    {
        while (_length > 0 && _words[_length - 1] == 0)
        {
            _length--;
        }
    }

    private static uint Pow10Small(int power)
    {
        uint result = 1;
        for (var i = 0; i < power; i++)
        {
            result *= 10;
        }

        return result;
    }
}
