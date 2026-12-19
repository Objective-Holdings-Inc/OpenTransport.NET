using System;
using System.Collections.Generic;
using System.IO;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.Primitives;
using OpenTransport.Serialization;
using OpenTransport.Session;

namespace OpenTransport.Session.Rest.Tests;

internal static class RestHttp
{
    internal static async Task<RestAnswer> SendAsync(
        HttpClient client,
        string method,
        string target,
        string? principal = null,
        IReadOnlyDictionary<string, string>? headers = null,
        byte[]? body = null,
        IReadOnlyList<string>? authorizationFields = null
    )
    {
        using var request = new HttpRequestMessage(new HttpMethod(method), target);
        if (authorizationFields is not null)
        {
            Expect.That(
                request.Headers.TryAddWithoutValidation("Authorization", authorizationFields),
                "two Authorization fields"
            );
        }
        else if (principal is not null)
        {
            request.Headers.TryAddWithoutValidation("Authorization", "Bearer " + Token(principal));
        }

        if (headers is not null)
        {
            foreach (var pair in headers)
            {
                if (string.Equals(pair.Key, "content-type", StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                request.Headers.TryAddWithoutValidation(pair.Key, pair.Value);
            }
        }

        if (body is not null)
        {
            var content = new ByteArrayContent(body);
            if (headers is not null && headers.TryGetValue("content-type", out var contentType))
            {
                content.Headers.ContentType = MediaTypeHeaderValue.Parse(contentType);
            }

            request.Content = content;
        }
        else if (headers is not null && headers.TryGetValue("content-type", out var typeOnly))
        {
            request.Content = new ByteArrayContent([]);
            request.Content.Headers.ContentType = MediaTypeHeaderValue.Parse(typeOnly);
        }

        using var response = await client.SendAsync(request).ConfigureAwait(false);
        var bytes = await response.Content.ReadAsByteArrayAsync().ConfigureAwait(false);
        var collected = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var header in response.Headers)
        {
            collected[header.Key] = string.Join(", ", header.Value);
        }

        foreach (var header in response.Content.Headers)
        {
            collected[header.Key] = string.Join(", ", header.Value);
        }

        return new RestAnswer((int)response.StatusCode, collected, bytes);
    }

    internal static string Token(string principal) =>
        principal switch
        {
            "member-8192-bytes" => new string('A', SessionLimits.TokenUtf8Bytes),
            "member-8193-bytes" => new string('A', SessionLimits.TokenUtf8Bytes + 1),
            _ => principal,
        };

    internal static async Task<RestAnswer> SendFeatureAsync(
        TestServer server,
        string method,
        string path,
        string? principal = null,
        string? authorization = null,
        string? rawTarget = null,
        string? accept = "application/json"
    )
    {
        var context = await server
            .SendAsync(ctx =>
            {
                ctx.Request.Method = method;
                ctx.Request.Path = path;
                if (rawTarget is not null)
                {
                    ctx.Features.Get<IHttpRequestFeature>()!.RawTarget = rawTarget;
                }

                if (accept is not null)
                {
                    ctx.Request.Headers.Accept = accept;
                }

                if (authorization is not null)
                {
                    ctx.Request.Headers.Authorization = new StringValues(authorization);
                }
                else if (principal is not null)
                {
                    ctx.Request.Headers.Authorization = "Bearer " + Token(principal);
                }
            })
            .ConfigureAwait(false);
        if (context.Response.Body.CanSeek)
        {
            context.Response.Body.Position = 0;
        }

        using var memory = new MemoryStream();
        await context.Response.Body.CopyToAsync(memory).ConfigureAwait(false);
        var collected = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var header in context.Response.Headers)
        {
            collected[header.Key] = string.Join(", ", header.Value.ToArray());
        }

        return new RestAnswer(context.Response.StatusCode, collected, memory.ToArray());
    }

    internal static Problem ReadProblem(byte[] body, SessionCodecKind codec = SessionCodecKind.Json)
    {
        var reason = ProtocolCodec.ReadProblem(codec, body, out var problem);
        Expect.That(reason == WireReason.None && problem is not null, "problem: " + reason);
        return problem!;
    }
}

internal readonly struct RestAnswer(
    int status,
    IReadOnlyDictionary<string, string> headers,
    byte[] body
)
{
    internal int Status { get; } = status;

    internal IReadOnlyDictionary<string, string> Headers { get; } = headers;

    internal byte[] Body { get; } = body;

    internal string? Header(string name) => Headers.TryGetValue(name, out var value) ? value : null;
}
