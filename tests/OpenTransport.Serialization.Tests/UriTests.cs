// Copyright (c) 2026 Objective Holdings Inc.
// SPDX-License-Identifier: LicenseRef-Objective-Holdings-SAL-1.0
// Source-available, not open source. Use is subject to LICENSE.md in the repository root.
using System;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using TUnit.Core;

namespace OpenTransport.Serialization.Tests;

/// <summary>
/// The <c>uri</c> kind beyond the vectors (OT-WIRE-420 to OT-WIRE-422): the hand-written grammar is the pattern of the slot
/// table, every text it accepts is held by <see cref="Uri"/> as written, and a text that <see cref="Uri"/> cannot hold is a
/// defect and not a refusal.
/// </summary>
internal sealed class UriTests
{
    private static readonly Lazy<Regex> _pattern = new(() =>
    {
        using var slots = JsonDocument.Parse(
            File.ReadAllBytes(Path.Combine(SpecLocator.Find(), "spec", "slots.json"))
        );
        var kind = slots
            .RootElement.GetProperty("kinds")
            .EnumerateArray()
            .Single(k => k.GetProperty("id").GetString() == "uri");
        var pattern = kind.GetProperty("openapi")
            .GetProperty("schema")
            .GetProperty("pattern")
            .GetString()!;
        return new Regex(pattern, RegexOptions.CultureInvariant, TimeSpan.FromSeconds(5));
    });

    private static readonly string[] TOKENS =
    [
        "http",
        "https",
        "a",
        "ab",
        "data",
        "FILE",
        "net.pipe",
        "://",
        ":",
        "/",
        "//",
        "?",
        "#",
        "[",
        "]",
        "::",
        "1",
        "0",
        "255",
        "256",
        "65535",
        "65536",
        "%",
        "%7e",
        "%zz",
        ".",
        "-",
        "_",
        "@",
        "~",
        "é",
        " ",
        "x.y",
        "[::1]",
        "[1:2:3:4:5:6:7:8]",
        "1.2.3.4",
        "999",
        "e",
        "f",
        "g",
        "\u0001",
        "\"",
        "\\",
    ];

    private const string MUTATIONS = "/:?#[]@%.-_~!$&'()*+,;=\"<>\\^`{|} é0aAfFgG9";

    /// <summary>The pattern of <c>slots.json</c> says exactly what the grammar says, on the vector texts and on 120,000 damaged and random texts.</summary>
    [Test]
    public void TheGrammarIsThePatternOfTheSlotTable()
    {
        var prng = new Prng(0x7552);
        var accepted = 0;
        var texts = new System.Collections.Generic.List<string>();
        using (var file = VectorFile.Load(SpecLocator.Find(), "wire.json"))
        {
            texts.AddRange(
                file.Cases.Where(c =>
                        c.Kind == "uri" && c.Value is { } v && v.TryGetProperty("text", out _)
                    )
                    .Select(c => c.Value!.Value.GetProperty("text").GetString()!)
            );
        }

        Expect.That(texts.Count > 70, $"{texts.Count} vector texts");
        for (var i = 0; i < 40_000; i++)
        {
            texts.Add(Damage(WireKindCodecs.RandomUri(prng).OriginalString, prng));
            texts.Add(
                string.Concat(
                    Enumerable
                        .Range(0, prng.Between(1, 12))
                        .Select(_ => TOKENS[prng.Next(TOKENS.Length)])
                )
            );
            texts.Add(WireKindCodecs.RandomUri(prng).OriginalString);
        }

        foreach (var text in texts)
        {
            var bytes = Encoding.UTF8.GetBytes(text);
            var byGrammar = WireUri.IsUri(bytes);
            Expect.That(
                _pattern.Value.IsMatch(text) == byGrammar,
                $"'{text}': the grammar says {byGrammar}, the pattern says {!byGrammar}"
            );
            accepted += byGrammar ? 1 : 0;
        }

        Expect.That(
            accepted > 30_000 && accepted < texts.Count - 20_000,
            $"{accepted} of {texts.Count} accepted: the property is not exercised on both sides"
        );
    }

    /// <summary>
    /// The pass test of the spec (<c>vectors/README.md</c>) in small: every text of the grammar builds an absolute
    /// <see cref="Uri"/> that is no file path and has the scheme, a host and the port the text names.
    /// </summary>
    [Test]
    public void EveryTextTheGrammarAcceptsIsHeldByUriAsWritten()
    {
        var prng = new Prng(0x7553);
        var held = 0;
        for (var i = 0; i < 60_000; i++)
        {
            var text = Damage(WireKindCodecs.RandomUri(prng).OriginalString, prng);
            var bytes = Encoding.UTF8.GetBytes(text);
            if (!WireUri.IsUri(bytes))
            {
                continue;
            }

            held++;
            Expect.That(
                WireUri.Parse(bytes, out var value) == WireReason.None,
                $"'{text}' is refused"
            );
            var colon = text.IndexOf(':', StringComparison.Ordinal);
            Expect.That(
                value is { IsAbsoluteUri: true, IsFile: false, IsUnc: false }
                    && string.Equals(value.OriginalString, text, StringComparison.Ordinal)
                    && string.Equals(
                        value.Scheme,
                        text[..colon],
                        StringComparison.OrdinalIgnoreCase
                    )
                    && value.Host.Length > 0,
                $"'{text}' is not held as written: scheme '{value?.Scheme}', host '{value?.Host}'"
            );
            if (NamedPort(text) is { } port)
            {
                Expect.That(
                    value!.Port == port,
                    $"'{text}' reads the port {value.Port}, not {port}"
                );
            }
        }

        Expect.That(held > 10_000, $"{held} texts were accepted");
    }

    /// <summary>The port a text of the grammar names after its host, or <see langword="null"/>.</summary>
    private static int? NamedPort(string text)
    {
        var authority = text[(text.IndexOf("://", StringComparison.Ordinal) + 3)..];
        var cut = authority.AsSpan().IndexOfAny('/', '?', '#');
        if (cut >= 0)
        {
            authority = authority[..cut];
        }

        var colon = authority.AsSpan().LastIndexOf(':');
        if (colon < 0 || authority[^1] == ']')
        {
            return null;
        }

        var digits = authority[(colon + 1)..].TrimStart('0');
        return digits.Length == 0
            ? 0
            : int.Parse(digits, System.Globalization.CultureInfo.InvariantCulture);
    }

    /// <summary>The bound, the scheme bounds and the seven excluded names of the reader are the ones of the slot table.</summary>
    [Test]
    public void TheBoundsAndTheExcludedNamesAreTheOnesOfTheSlotTable()
    {
        using var slots = JsonDocument.Parse(
            File.ReadAllBytes(Path.Combine(SpecLocator.Find(), "spec", "slots.json"))
        );
        var kind = slots
            .RootElement.GetProperty("kinds"u8)
            .EnumerateArray()
            .Single(k => k.GetProperty("id"u8).GetString() == "uri");
        Expect.That(
            kind.GetProperty("json"u8).GetProperty("maxLength"u8).GetInt32() == WireUri.MAX_BYTES
                && kind.GetProperty("valueSet"u8).GetProperty("maxBytes"u8).GetInt32()
                    == WireUri.MAX_BYTES,
            "the bound of 8,192 bytes"
        );
        var lengths = kind.GetProperty("valueSet"u8)
            .GetProperty("schemeLength"u8)
            .EnumerateArray()
            .Select(e => e.GetInt32())
            .ToArray();
        string Url(string scheme) => scheme + "://example.com/";
        Expect.That(
            !WireUri.IsUri(Encoding.ASCII.GetBytes(Url(new string('a', lengths[0] - 1)))),
            "a scheme below the minimum"
        );
        Expect.That(
            WireUri.IsUri(Encoding.ASCII.GetBytes(Url(new string('a', lengths[0])))),
            "a scheme of the minimum"
        );
        Expect.That(
            WireUri.IsUri(Encoding.ASCII.GetBytes(Url(new string('a', lengths[1])))),
            "a scheme of the maximum"
        );
        Expect.That(
            !WireUri.IsUri(Encoding.ASCII.GetBytes(Url(new string('a', lengths[1] + 1)))),
            "a scheme above the maximum"
        );
        var excluded = kind.GetProperty("valueSet"u8)
            .GetProperty("excludedSchemes"u8)
            .EnumerateArray()
            .Select(e => e.GetString()!)
            .ToArray();
        Expect.That(excluded.Length == 7, $"{excluded.Length} excluded names");
        foreach (var name in excluded)
        {
            foreach (
                var spelled in new[]
                {
                    name,
                    name.ToUpperInvariant(),
                    name[..1].ToUpperInvariant() + name[1..],
                }
            )
            {
                Expect.That(
                    !WireUri.IsUri(Encoding.ASCII.GetBytes(Url(spelled))),
                    $"{spelled} is excluded"
                );
            }

            Expect.That(
                WireUri.IsUri(Encoding.ASCII.GetBytes(Url(name + "x"))),
                $"{name}x is not excluded"
            );
        }
    }

    /// <summary>OT-WIRE-420: <c>https://example.com</c> is read and written as that text, where <see cref="Uri.ToString"/> adds a slash and <see cref="Uri.Equals(Uri?)"/> ignores the case of the host.</summary>
    [Test]
    public void TheTextIsTheValueAndTheEqualityOfUriIsNot()
    {
        var json = new JsonReader("\"https://example.com\""u8);
        Expect.That(json.ReadUri(out var bare) == WireReason.None, "read");
        Expect.That(bare!.OriginalString == "https://example.com", "the text is kept");
        Expect.That(
            bare.ToString() == "https://example.com/",
            "ToString is a normalized form, which is never written"
        );
        var upper = new JsonReader("\"HTTPS://EXAMPLE.com/\""u8);
        _ = upper.ReadUri(out var shouted);
        var lower = new JsonReader("\"https://example.com/\""u8);
        _ = lower.ReadUri(out var plain);
        Expect.That(shouted!.Equals(plain), "System.Uri says the two are equal");
        Expect.That(shouted.OriginalString != plain!.OriginalString, "the two are two values");

        var output = new System.Buffers.ArrayBufferWriter<byte>();
        var writer = new JsonWriter(output);
        Expect.That(writer.WriteUri(bare) == WireReason.None, "write");
        Expect.That(
            Encoding.UTF8.GetString(output.WrittenSpan) == "\"https://example.com\"",
            "the text is written"
        );
    }

    [Test]
    public void AWriterRefusesNullAndAnUnpairedSurrogateInTheWayOfAString()
    {
        var output = new System.Buffers.ArrayBufferWriter<byte>();
        var failed = false;
        try
        {
            _ = new MessagePackWriter(output).WriteUri(null!);
        }
        catch (ArgumentNullException)
        {
            failed = true;
        }

        Expect.That(failed, "a null Uri is a programming error, not a wire reason");
        Expect.That(output.WrittenCount == 0, "nothing written");
        var buffer = new byte[WireUri.MAX_BYTES];
        Expect.That(
            WireUri.Encode("ab://b\ud800", buffer, out _) == WireReason.UnpairedSurrogate,
            "surrogate"
        );
        Expect.That(
            WireUri.Encode("ab://b/é" + new string('a', WireUri.MAX_BYTES), buffer, out _)
                == WireReason.TooLong,
            "the bound is judged before the grammar"
        );
    }

    /// <summary>OT-WIRE-422: a text the grammar accepts and <see cref="Uri"/> cannot hold is a defect to report, never a refusal with another reason and never a platform exception.</summary>
    [Test]
    public void ATextThatUriCannotHoldIsADefectAndNotARefusal()
    {
        DefectParser.Register();
        var text = "ot-held-defect://example.com/"u8.ToArray();
        Expect.That(WireUri.IsUri(text), "the grammar accepts the text");
        Expect.That(
            !Uri.TryCreate(Encoding.ASCII.GetString(text), UriKind.Absolute, out _),
            "Uri does not hold it"
        );
        Expect.That(Throws(() => WireUri.Parse(text, out _)), "Parse");
        Expect.That(
            Throws(() =>
            {
                var reader = new JsonReader("\"ot-held-defect://example.com/\""u8);
                return reader.ReadUri(out _);
            }),
            "json"
        );
        Expect.That(
            Throws(() =>
            {
                var reader = new MessagePackReader([(byte)(0xa0 + text.Length), .. text]);
                return reader.ReadUri(out _);
            }),
            "messagepack"
        );
    }

    private static bool Throws(Func<object> read)
    {
        try
        {
            _ = read();
            return false;
        }
        catch (InvalidOperationException)
        {
            return true;
        }
    }

    private static string Damage(string text, Prng prng)
    {
        if (prng.Next(4) == 0)
        {
            return text;
        }

        var at = prng.Next(text.Length + 1);
        return prng.Next(3) switch
        {
            0 when at < text.Length => text.Remove(at, 1),
            1 when at < text.Length => text.Remove(at, 1)
                .Insert(at, MUTATIONS[prng.Next(MUTATIONS.Length)].ToString()),
            _ => text.Insert(at, MUTATIONS[prng.Next(MUTATIONS.Length)].ToString()),
        };
    }

    /// <summary>A parser that refuses every text of its scheme, the way an application that registers a parser of its own can make <see cref="Uri"/> fail on a text of the grammar.</summary>
    private sealed class DefectParser : UriParser
    {
        private static readonly object _gate = new();
        private static bool _registered;

        internal static void Register()
        {
            lock (_gate)
            {
                if (!_registered)
                {
                    Register(new DefectParser(), "ot-held-defect", -1);
                    _registered = true;
                }
            }
        }

        protected override void InitializeAndValidate(
            Uri uri,
            out UriFormatException? parsingError
        ) => parsingError = new UriFormatException("the parser of this test refuses every text");
    }
}
