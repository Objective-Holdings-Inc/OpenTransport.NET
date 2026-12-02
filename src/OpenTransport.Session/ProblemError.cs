using System;

namespace OpenTransport.Session;

/// <summary>One <c>ProblemError</c>: a JSON Pointer into the request and a message for the user (OT-SES-400).</summary>
public sealed class ProblemError
{
    /// <summary>Builds an error.</summary>
    /// <param name="message">The text for the user.</param>
    /// <param name="path">The JSON Pointer; the empty string is the whole value.</param>
    public ProblemError(string message, string path)
    {
        ArgumentNullException.ThrowIfNull(message);
        ArgumentNullException.ThrowIfNull(path);
        Message = message;
        Path = path;
    }

    /// <summary>The text for the user.</summary>
    public string Message { get; }

    /// <summary>The JSON Pointer (RFC 6901).</summary>
    public string Path { get; }
}
