using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text.Json;
using OpenTransport.ClientGenerator.Catalog;
using OpenTransport.Serialization.Tests;
using TUnit.Core;

namespace OpenTransport.ClientGenerator.Tests;

/// <summary>
/// OT-CAT-011: the sets of the joiner contexts are the sets of <c>spec/free-text-joiners.json</c> of the pinned specification,
/// range for range, and the contexts give the answers of the specification's examples.
/// </summary>
internal sealed class JoinerContextsTests
{
    private static IReadOnlyList<(int First, int Last)> Spec(JsonElement root, string name) =>
        [
            .. root.GetProperty(name)
                .EnumerateArray()
                .Select(item =>
                {
                    var text = item.GetString()!;
                    var dots = text.IndexOf("..", StringComparison.Ordinal);
                    var first = int.Parse(
                        dots < 0 ? text : text[..dots],
                        NumberStyles.AllowHexSpecifier,
                        CultureInfo.InvariantCulture
                    );
                    var last =
                        dots < 0
                            ? first
                            : int.Parse(
                                text[(dots + 2)..],
                                NumberStyles.AllowHexSpecifier,
                                CultureInfo.InvariantCulture
                            );
                    return (first, last);
                }),
        ];

    [Test]
    public void TheSetsAreThoseOfTheSpecificationFile()
    {
        var path = Path.Combine(SpecLocator.Find(), "spec", "free-text-joiners.json");
        using var document = JsonDocument.Parse(File.ReadAllBytes(path));
        var root = document.RootElement;
        var failures = new List<string>();
        void Same(string name, (int First, int Last)[] ours)
        {
            if (!Spec(root, name).SequenceEqual(ours))
            {
                failures.Add(name);
            }
        }

        Same("virama", JoinerContexts.Virama);
        Same("joinsToNext", JoinerContexts.JoinsToNext);
        Same("joinsToPrevious", JoinerContexts.JoinsToPrevious);
        Same("pictographic", JoinerContexts.Pictographic);
        Same("emojiModifiers", JoinerContexts.EmojiModifiers);
        Expect.That(
            int.Parse(
                root.GetProperty("emojiPresentationSelector"u8).GetString()!,
                NumberStyles.AllowHexSpecifier,
                CultureInfo.InvariantCulture
            ) == JoinerContexts.PresentationSelector,
            "the emoji presentation selector"
        );
        Expect.That(
            failures.Count == 0,
            "differs from the specification: " + string.Join(", ", failures)
        );
    }

    [Test]
    [Arguments("क्‍ष", true)] // a half form after a virama
    [Arguments("क्‌ष", true)] // a conjunct stopped after a virama
    [Arguments("ب‌ب", true)] // a non-joiner between two Arabic letters that join
    [Arguments("\U0001F468‍\U0001F469", true)] // a joiner between two emoji
    [Arguments("\U0001F468\U0001F3FB‍\U0001F469", true)] // after an emoji modifier
    [Arguments("a‍b", false)] // between Latin letters
    [Arguments("‍a", false)] // at the start
    [Arguments("a‌", false)] // a non-joiner at the end that follows no virama
    [Arguments("\U0001F468‍a", false)] // between an emoji and a letter
    [Arguments("a‌‌b", false)] // twice in a row
    public void TheContextsAnswerLikeTheSpecification(string text, bool allowed)
    {
        var index = text.IndexOfAny(['‌', '‍']);
        Expect.That(
            JoinerContexts.IsAllowed(text, index) == allowed,
            $"{allowed} for U+{(int)text[index]:X4} in {text}"
        );
        Expect.That(
            (TextRules.Fault(text, 100, singleLine: false) is null)
                == (allowed && text.Count(c => c is '‌' or '‍') == 1),
            "the free text rule follows the contexts"
        );
    }
}
