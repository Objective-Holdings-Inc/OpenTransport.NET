using System;
using System.Collections.Generic;
using System.Diagnostics.CodeAnalysis;
using System.Globalization;

namespace OpenTransport.Samples.Notes;

/// <summary>
/// The command line of the sample: <c>--serve</c>, and with it any number of <c>--allow-origin &lt;origin&gt;</c>. The
/// library compares an <c>Origin</c> with its allow list exactly (OT-SES-012), so an origin given here is the one string a
/// browser sends, and nothing else matches it: there is no pattern.
/// </summary>
internal static class NotesArguments
{
    /// <summary>The flag that adds one exact origin to the allow list of <c>--serve</c>.</summary>
    public const string AllowOrigin = "--allow-origin";

    private const string Usage = "usage: notes [--serve [--allow-origin <origin>]...]";

    /// <summary>
    /// Reads the arguments of <c>--serve</c>: the flag <c>--serve</c> alone, or followed by pairs of
    /// <c>--allow-origin</c> and an origin. A repeated value is listed once, and the sample's own origin is not listed
    /// again.
    /// </summary>
    /// <param name="args">The arguments after the program name.</param>
    /// <param name="origins">The extra origins, in the order given. Empty when there is none.</param>
    /// <param name="error">What is wrong, without the value; <see langword="null"/> when the arguments are read.</param>
    /// <returns><see langword="true"/> for <c>--serve</c> with arguments this sample understands.</returns>
    public static bool TryReadServe(
        string[] args,
        out IReadOnlyList<string> origins,
        [NotNullWhen(false)] out string? error
    )
    {
        ArgumentNullException.ThrowIfNull(args);
        var list = new List<string>();
        origins = list;
        error = null;
        if (args.Length == 0 || args[0] != "--serve")
        {
            error = Usage;
            return false;
        }

        var index = 1;
        while (index < args.Length)
        {
            if (args[index] != AllowOrigin)
            {
                error = string.Create(
                    CultureInfo.InvariantCulture,
                    $"argument {index + 1} is not understood; {Usage}"
                );
                return false;
            }

            if (index + 1 >= args.Length)
            {
                error = AllowOrigin + " needs an origin";
                return false;
            }

            var value = args[index + 1];
            if (!TryReadOrigin(value, out var problem))
            {
                error = string.Create(
                    CultureInfo.InvariantCulture,
                    $"{AllowOrigin} (argument {index + 2}): {problem}"
                );
                return false;
            }

            if (value != NotesHost.Origin && !list.Contains(value))
            {
                list.Add(value);
            }

            index += 2;
        }

        return true;
    }

    /// <summary>
    /// Judges one origin as the allow list needs it: exactly the text a browser sends in <c>Origin</c>. An origin is
    /// taken only when the canonical form of its authority, which lowercases the scheme and the host, leaves out the
    /// default port, and writes an IP address the way a browser does, is the text itself, so a value a browser would
    /// write differently (and that would never match) is refused with it, and so is anything after the authority.
    /// </summary>
    /// <param name="origin">The text.</param>
    /// <param name="problem">What is wrong, without the text; <see langword="null"/> when it is an origin.</param>
    /// <returns><see langword="true"/> for an origin.</returns>
    public static bool TryReadOrigin(string? origin, [NotNullWhen(false)] out string? problem)
    {
        problem = null;
        if (string.IsNullOrEmpty(origin))
        {
            problem = "the origin must not be empty";
            return false;
        }

        // A browser sends an origin in ASCII: a host that is not is written in punycode.
        foreach (var c in origin)
        {
            if (c is <= ' ' or >= (char)0x7f)
            {
                problem = "the origin must be printable ASCII without a space";
                return false;
            }
        }

        if (
            !Uri.TryCreate(origin, UriKind.Absolute, out var uri)
            || uri.Scheme is not ("http" or "https")
            || uri.Host.Length == 0
        )
        {
            problem = "the origin must be http:// or https:// followed by a host";
            return false;
        }

        if (
            uri.UserInfo.Length != 0
            || origin.Contains('@', StringComparison.Ordinal)
            || uri.Port == 0
            || !string.Equals(
                uri.GetLeftPart(UriPartial.Authority),
                origin,
                StringComparison.Ordinal
            )
        )
        {
            problem =
                "the origin must be written as a browser sends it: a lowercase scheme and host, an IP address in its short form, the port only when it is not the default of the scheme, and no userinfo, path, query, fragment or trailing slash";
            return false;
        }

        return true;
    }
}
