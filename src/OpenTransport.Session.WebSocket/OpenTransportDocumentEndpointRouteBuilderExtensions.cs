using System;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;

namespace OpenTransport.Session.WebSocket;

/// <summary>
/// Serves a build-time catalog or OpenAPI document: the bytes are loaded once, hashed with SHA-256,
/// and sent with a strong ETag. A matching <c>If-None-Match</c> is 304.
/// </summary>
public static class OpenTransportDocumentEndpointRouteBuilderExtensions
{
    /// <summary>
    /// Serves <paramref name="json"/> at <paramref name="pattern"/>. The UTF-8 bytes and ETag are
    /// computed once; nothing is generated at run time.
    /// </summary>
    public static IEndpointRouteBuilder MapOpenTransportDocument(
        this IEndpointRouteBuilder endpoints,
        string pattern,
        string json
    )
    {
        ArgumentNullException.ThrowIfNull(endpoints);
        ArgumentException.ThrowIfNullOrWhiteSpace(pattern);
        ArgumentNullException.ThrowIfNull(json);
        var document = StaticDocument.FromUtf8(Encoding.UTF8.GetBytes(json));
        endpoints.MapGet(pattern, context => ServeAsync(context, document));
        return endpoints;
    }

    /// <summary>
    /// Serves the file at <paramref name="filePath"/> at <paramref name="pattern"/>. The file is
    /// read once when the route is mapped; later changes on disk are not served.
    /// </summary>
    public static IEndpointRouteBuilder MapOpenTransportDocumentFile(
        this IEndpointRouteBuilder endpoints,
        string pattern,
        string filePath
    )
    {
        ArgumentNullException.ThrowIfNull(endpoints);
        ArgumentException.ThrowIfNullOrWhiteSpace(pattern);
        ArgumentException.ThrowIfNullOrWhiteSpace(filePath);
        var document = StaticDocument.FromUtf8(ReadDocumentFile(filePath));
        endpoints.MapGet(pattern, context => ServeAsync(context, document));
        return endpoints;
    }

    /// <summary>
    /// Reads a catalog or OpenAPI file once at map time. A symbolic link (the file or any ancestor
    /// directory), a folder, an empty non-file (pipe, socket, device), or a body over 32 MiB is refused.
    /// </summary>
    private static byte[] ReadDocumentFile(string filePath)
    {
        var full = Path.GetFullPath(filePath);
        if (Directory.Exists(full))
        {
            throw new ArgumentException(
                "unsafe-output: " + filePath + " is a folder",
                nameof(filePath)
            );
        }

        var info = new FileInfo(full);
        if (info.LinkTarget is not null)
        {
            throw new ArgumentException(
                "unsafe-output: " + filePath + " is a symbolic link",
                nameof(filePath)
            );
        }

        if (!info.Exists)
        {
            throw new FileNotFoundException("unsafe-output: " + filePath + " was not found", full);
        }

        if ((info.Attributes & FileAttributes.Directory) != 0)
        {
            throw new ArgumentException(
                "unsafe-output: " + filePath + " is a folder",
                nameof(filePath)
            );
        }

        if (info.Length == 0)
        {
            throw new ArgumentException(
                "unsafe-output: "
                    + filePath
                    + " is empty or not a regular file (a pipe, a socket or a device)",
                nameof(filePath)
            );
        }

        const long maxBytes = 32L * 1024 * 1024;
        if (info.Length > maxBytes)
        {
            throw new ArgumentException(
                "unsafe-output: " + filePath + " exceeds 32 MiB",
                nameof(filePath)
            );
        }

        var folder = info.Directory;
        while (folder is not null)
        {
            if (folder.Exists && folder.LinkTarget is not null)
            {
                throw new ArgumentException(
                    "unsafe-output: " + filePath + " is in a folder that is a symbolic link",
                    nameof(filePath)
                );
            }

            folder = folder.Parent;
        }

        return File.ReadAllBytes(full);
    }

    private static async Task ServeAsync(HttpContext context, StaticDocument document)
    {
        if (NoneMatch(context.Request.Headers.IfNoneMatch, document.ETag))
        {
            context.Response.StatusCode = StatusCodes.Status304NotModified;
            context.Response.Headers.ETag = document.ETag;
            context.Response.Headers.CacheControl = "no-cache";
            return;
        }

        context.Response.StatusCode = StatusCodes.Status200OK;
        context.Response.ContentType = "application/json; charset=utf-8";
        context.Response.ContentLength = document.Body.Length;
        context.Response.Headers.ETag = document.ETag;
        context.Response.Headers.CacheControl = "no-cache";
        await context
            .Response.Body.WriteAsync(document.Body, context.RequestAborted)
            .ConfigureAwait(false);
    }

    private static bool NoneMatch(string? ifNoneMatch, string etag)
    {
        if (string.IsNullOrWhiteSpace(ifNoneMatch))
        {
            return false;
        }

        foreach (var token in ifNoneMatch.Split(',', StringSplitOptions.TrimEntries))
        {
            if (token == "*" || string.Equals(token, etag, StringComparison.Ordinal))
            {
                return true;
            }
        }

        return false;
    }

    private readonly struct StaticDocument
    {
        private StaticDocument(byte[] body, string etag)
        {
            Body = body;
            ETag = etag;
        }

        internal byte[] Body { get; }

        internal string ETag { get; }

        internal static StaticDocument FromUtf8(byte[] body)
        {
            var hash = Convert.ToHexStringLower(SHA256.HashData(body));
            return new StaticDocument(body, "\"" + hash + "\"");
        }
    }
}
