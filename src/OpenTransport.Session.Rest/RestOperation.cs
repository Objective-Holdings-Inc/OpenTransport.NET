using System;
using System.Threading;
using System.Threading.Tasks;
using OpenTransport.Session;

namespace OpenTransport.Session.Rest;

/// <summary>The handler of one REST operation after OT-SES-803 steps 1–8 have accepted the request.</summary>
/// <param name="invocation">The accepted call: path parameters, principal, codec, and body.</param>
/// <param name="cancellationToken">Cancels when the request is aborted.</param>
public delegate ValueTask RestInvoke(
    RestInvocation invocation,
    CancellationToken cancellationToken
);

/// <summary>One REST-projected operation: method, composed-path template, descriptor, and invoker.</summary>
public sealed class RestOperation
{
    /// <summary>Builds a REST operation.</summary>
    /// <param name="method">The catalog HTTP method: <c>GET</c>, <c>POST</c>, <c>PATCH</c>, or <c>DELETE</c>.</param>
    /// <param name="template">The composed path, without a leading slash, with <c>{name}</c> placeholders.</param>
    /// <param name="descriptor">The session descriptor of the operation (roles, shape, parameters, problems).</param>
    /// <param name="invoke">The application handler. Omit for a 405 <c>not-allowed</c> route.</param>
    /// <param name="isRawFileUpload">
    /// <see langword="true"/> when this <c>file-upload</c> operation uses the raw-file REST form
    /// (OT-SES-814, OT-SES-815) so CORS preflight allows <c>Content-Disposition</c> (OT-SES-832).
    /// </param>
    public RestOperation(
        string method,
        string template,
        OperationDescriptor descriptor,
        RestInvoke? invoke = null,
        bool isRawFileUpload = false
    )
    {
        ArgumentException.ThrowIfNullOrEmpty(method);
        ArgumentException.ThrowIfNullOrEmpty(template);
        ArgumentNullException.ThrowIfNull(descriptor);
        if (method is not "GET" and not "POST" and not "PATCH" and not "DELETE")
        {
            throw new ArgumentOutOfRangeException(nameof(method), method, null);
        }

        Method = method;
        Template = template;
        Descriptor = descriptor;
        Invoke = invoke;
        IsRawFileUpload = isRawFileUpload && descriptor.Shape == CallShape.FileUpload;
        Segments = RestPath.ParseTemplate(template);
    }

    /// <summary>The catalog HTTP method.</summary>
    public string Method { get; }

    /// <summary>The composed path template without a leading slash.</summary>
    public string Template { get; }

    /// <summary>The session descriptor.</summary>
    public OperationDescriptor Descriptor { get; }

    /// <summary>The application handler, or <see langword="null"/> when the path is 405 <c>not-allowed</c>.</summary>
    public RestInvoke? Invoke { get; }

    /// <summary>Whether this operation is a raw-file REST upload (OT-SES-814, OT-SES-815, OT-SES-832).</summary>
    public bool IsRawFileUpload { get; }

    internal RestPath.Segment[] Segments { get; }
}
