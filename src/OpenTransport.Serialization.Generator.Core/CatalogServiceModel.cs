using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using Microsoft.CodeAnalysis;

namespace OpenTransport.Serialization.Generator;

/// <summary>
/// The unified three-state <c>security.roles</c> specification on a service, hub or operation (OT-CAT-120 to 122).
/// <see cref="Roles"/> is <see langword="null"/> for anonymous (allowed on operations, and in format 1.1 on hubs and services),
/// empty for deny-all, or a non-empty list of role names.
/// </summary>
public sealed class CatalogSecurityInput
{
    /// <summary>Initializes a new instance of <see cref="CatalogSecurityInput"/>.</summary>
    /// <param name="roles"><see langword="null"/> for anonymous, empty for deny-all, or the allowed roles.</param>
    public CatalogSecurityInput(IReadOnlyList<string>? roles)
    {
        Roles = roles;
    }

    /// <summary>The allowed roles, or <see langword="null"/> for anonymous.</summary>
    public IReadOnlyList<string>? Roles { get; }
}

/// <summary>One path parameter of an operation (OT-CAT-062).</summary>
public sealed class CatalogPathParameterInput
{
    /// <summary>Initializes a new instance of <see cref="CatalogPathParameterInput"/>.</summary>
    public CatalogPathParameterInput(
        string name,
        ITypeSymbol type,
        string? description = null,
        ISymbol? symbol = null
    )
    {
        Name = name ?? throw new ArgumentNullException(nameof(name));
        Type = type ?? throw new ArgumentNullException(nameof(type));
        Description = description;
        Symbol = symbol;
    }

    /// <summary>The wire parameter name matching <c>{name}</c> in the composed path.</summary>
    public string Name { get; }

    /// <summary>The parameter's C# type symbol.</summary>
    public ITypeSymbol Type { get; }

    /// <summary>Optional human-readable description.</summary>
    public string? Description { get; }

    /// <summary>Optional symbol for diagnostic locations.</summary>
    public ISymbol? Symbol { get; }
}

/// <summary>The record-hub declaration on a hub (OT-CAT-080).</summary>
public sealed class CatalogRecordHubInput
{
    /// <summary>Initializes a new instance of <see cref="CatalogRecordHubInput"/>.</summary>
    public CatalogRecordHubInput(
        ITypeSymbol recordType,
        ITypeSymbol patchType,
        ISymbol? symbol = null
    )
    {
        RecordType = recordType ?? throw new ArgumentNullException(nameof(recordType));
        PatchType = patchType ?? throw new ArgumentNullException(nameof(patchType));
        Symbol = symbol;
    }

    /// <summary>The concrete record contract type.</summary>
    public ITypeSymbol RecordType { get; }

    /// <summary>The distinct concrete patch contract type.</summary>
    public ITypeSymbol PatchType { get; }

    /// <summary>Optional symbol for diagnostic locations.</summary>
    public ISymbol? Symbol { get; }
}

/// <summary>The file transfer contract input on an operation (OT-CAT-065 to 069).</summary>
public sealed class CatalogFileInput
{
    /// <summary>Initializes a new instance of <see cref="CatalogFileInput"/>.</summary>
    public CatalogFileInput(
        IReadOnlyList<string> mediaTypes,
        long maxFileBytes,
        long maxTotalBytes,
        int minFiles = 1,
        int maxFiles = 1,
        string? disposition = null
    )
    {
        MediaTypes = mediaTypes ?? throw new ArgumentNullException(nameof(mediaTypes));
        MaxFileBytes = maxFileBytes;
        MaxTotalBytes = maxTotalBytes;
        MinFiles = minFiles;
        MaxFiles = maxFiles;
        Disposition = disposition;
    }

    /// <summary>Allowed media types (OT-CAT-067).</summary>
    public IReadOnlyList<string> MediaTypes { get; }

    /// <summary>Maximum bytes per file (equals <c>maxBytes</c> for <c>file-download</c>).</summary>
    public long MaxFileBytes { get; }

    /// <summary>Maximum total bytes across all files (equals <c>maxBytes</c> for <c>file-download</c>).</summary>
    public long MaxTotalBytes { get; }

    /// <summary>Minimum file count for <c>file-upload</c>.</summary>
    public int MinFiles { get; }

    /// <summary>Maximum file count for <c>file-upload</c>.</summary>
    public int MaxFiles { get; }

    /// <summary>Download disposition (<c>attachment</c> or <c>inline</c>), or <see langword="null"/>.</summary>
    public string? Disposition { get; }
}

/// <summary>One operation of a service or hub (OT-CAT-060 to 069).</summary>
public sealed class CatalogOperationInput
{
    /// <summary>Initializes a new instance of <see cref="CatalogOperationInput"/>.</summary>
    public CatalogOperationInput(
        string name,
        string pattern,
        string shape,
        string? method,
        IReadOnlyList<string> transports,
        IReadOnlyList<CatalogPathParameterInput> parameters,
        ITypeSymbol? request,
        ITypeSymbol? response,
        IReadOnlyList<int> problems,
        CatalogSecurityInput? security = null,
        string? summary = null,
        string? description = null,
        string? obsolete = null,
        ISymbol? symbol = null,
        CatalogFileInput? file = null
    )
    {
        Name = name ?? throw new ArgumentNullException(nameof(name));
        Pattern = pattern ?? throw new ArgumentNullException(nameof(pattern));
        Shape = shape ?? throw new ArgumentNullException(nameof(shape));
        Method = method;
        Transports = transports ?? throw new ArgumentNullException(nameof(transports));
        Parameters = parameters ?? throw new ArgumentNullException(nameof(parameters));
        Request = request;
        Response =
            shape == "file-download"
                ? response
                : response ?? throw new ArgumentNullException(nameof(response));
        Problems = problems ?? throw new ArgumentNullException(nameof(problems));
        Security = security;
        Summary = summary;
        Description = description;
        Obsolete = obsolete;
        Symbol = symbol;
        File = file;
    }

    /// <summary>The PascalCase operation name.</summary>
    public string Name { get; }

    /// <summary>The operation path pattern segment.</summary>
    public string Pattern { get; }

    /// <summary>The call shape: <c>unary</c>, <c>server-stream</c>, <c>client-stream</c>, <c>duplex</c> or <c>push</c>.</summary>
    public string Shape { get; }

    /// <summary>The HTTP method for REST projection, or <see langword="null"/>.</summary>
    public string? Method { get; }

    /// <summary>The transports serving this operation.</summary>
    public IReadOnlyList<string> Transports { get; }

    /// <summary>The path parameters in composed-path order.</summary>
    public IReadOnlyList<CatalogPathParameterInput> Parameters { get; }

    /// <summary>The optional request body or client-stream frame type.</summary>
    public ITypeSymbol? Request { get; }

    /// <summary>The response body or server-stream/push frame type, or <see langword="null"/> on <c>file-download</c>.</summary>
    public ITypeSymbol? Response { get; }

    /// <summary>The file transfer contract for <c>file-download</c> or <c>file-upload</c>.</summary>
    public CatalogFileInput? File { get; }

    /// <summary>The declared HTTP problem status codes.</summary>
    public IReadOnlyList<int> Problems { get; }

    /// <summary>Optional security override; <see langword="null"/> inherits from parent.</summary>
    public CatalogSecurityInput? Security { get; }

    /// <summary>Optional single-line summary.</summary>
    public string? Summary { get; }

    /// <summary>Optional human-readable description.</summary>
    public string? Description { get; }

    /// <summary>Optional obsolescence message.</summary>
    public string? Obsolete { get; }

    /// <summary>Optional symbol for diagnostic locations.</summary>
    public ISymbol? Symbol { get; }
}

/// <summary>One hub owned by a service (OT-CAT-070).</summary>
public sealed class CatalogHubInput
{
    /// <summary>Initializes a new instance of <see cref="CatalogHubInput"/>.</summary>
    public CatalogHubInput(
        string id,
        string pattern,
        IReadOnlyList<CatalogOperationInput> operations,
        CatalogSecurityInput? security = null,
        CatalogRecordHubInput? record = null,
        string? description = null,
        string? obsolete = null,
        ISymbol? symbol = null
    )
    {
        Id = id ?? throw new ArgumentNullException(nameof(id));
        Pattern = pattern ?? throw new ArgumentNullException(nameof(pattern));
        Operations = operations ?? throw new ArgumentNullException(nameof(operations));
        Security = security;
        Record = record;
        Description = description;
        Obsolete = obsolete;
        Symbol = symbol;
    }

    /// <summary>The hub identifier.</summary>
    public string Id { get; }

    /// <summary>The hub path pattern segment.</summary>
    public string Pattern { get; }

    /// <summary>Optional security override; <see langword="null"/> inherits from the service.</summary>
    public CatalogSecurityInput? Security { get; }

    /// <summary>Optional record-hub declaration.</summary>
    public CatalogRecordHubInput? Record { get; }

    /// <summary>The hub's operations.</summary>
    public IReadOnlyList<CatalogOperationInput> Operations { get; }

    /// <summary>Optional human-readable description.</summary>
    public string? Description { get; }

    /// <summary>Optional obsolescence message.</summary>
    public string? Obsolete { get; }

    /// <summary>Optional symbol for diagnostic locations.</summary>
    public ISymbol? Symbol { get; }
}

/// <summary>One service declaring hubs and literal operations (OT-CAT-070).</summary>
public sealed class CatalogServiceInput
{
    /// <summary>Initializes a new instance of <see cref="CatalogServiceInput"/>.</summary>
    public CatalogServiceInput(
        string id,
        string? pattern,
        string? mount,
        IReadOnlyList<CatalogHubInput> hubs,
        IReadOnlyList<CatalogOperationInput> operations,
        CatalogSecurityInput? security = null,
        string? description = null,
        string? obsolete = null,
        ISymbol? symbol = null
    )
    {
        Id = id ?? throw new ArgumentNullException(nameof(id));
        Pattern = pattern;
        Mount = mount;
        Hubs = hubs ?? throw new ArgumentNullException(nameof(hubs));
        Operations = operations ?? throw new ArgumentNullException(nameof(operations));
        Security = security;
        Description = description;
        Obsolete = obsolete;
        Symbol = symbol;
    }

    /// <summary>The service identifier.</summary>
    public string Id { get; }

    /// <summary>The types whose codec class names carry their namespace, known once the types are walked.</summary>
    internal ICollection<string> SharedNames { get; set; } = [];

    /// <summary>Optional path prefix for every operation of the service.</summary>
    public string? Pattern { get; }

    /// <summary>Optional relative session mount path.</summary>
    public string? Mount { get; }

    /// <summary>Optional service-level security; <see langword="null"/> omits the key (defaults to deny-all).</summary>
    public CatalogSecurityInput? Security { get; }

    /// <summary>The service's hubs.</summary>
    public IReadOnlyList<CatalogHubInput> Hubs { get; }

    /// <summary>The service's own literal operations.</summary>
    public IReadOnlyList<CatalogOperationInput> Operations { get; }

    /// <summary>Optional human-readable description.</summary>
    public string? Description { get; }

    /// <summary>Optional obsolescence message.</summary>
    public string? Obsolete { get; }

    /// <summary>Optional symbol for diagnostic locations.</summary>
    public ISymbol? Symbol { get; }
}

internal sealed class CatalogSecurity(IReadOnlyList<string>? roles)
{
    internal IReadOnlyList<string>? Roles { get; } = roles;
}

internal sealed class CatalogPathParameter(
    string name,
    TypeExpr type,
    string? description,
    ISymbol? symbol
)
{
    internal string Name { get; } = name;

    internal TypeExpr Type { get; } = type;

    internal string? Description { get; } = description;

    internal ISymbol? Symbol { get; } = symbol;
}

internal sealed class CatalogRecordHub(TypeExpr recordType, TypeExpr patchType, ISymbol? symbol)
{
    internal TypeExpr RecordType { get; } = recordType;

    internal TypeExpr PatchType { get; } = patchType;

    internal ISymbol? Symbol { get; } = symbol;
}

internal sealed class CatalogFileSpec(
    IReadOnlyList<string> mediaTypes,
    long maxFileBytes,
    long maxTotalBytes,
    int minFiles,
    int maxFiles,
    string? disposition
)
{
    internal IReadOnlyList<string> MediaTypes { get; } = mediaTypes;

    internal long MaxFileBytes { get; } = maxFileBytes;

    internal long MaxTotalBytes { get; } = maxTotalBytes;

    internal int MinFiles { get; } = minFiles;

    internal int MaxFiles { get; } = maxFiles;

    internal string? Disposition { get; } = disposition;
}

internal sealed class CatalogOperation(
    string name,
    string pattern,
    string composedPath,
    string shape,
    string? method,
    IReadOnlyList<string> transports,
    IReadOnlyList<CatalogPathParameter> parameters,
    TypeExpr? request,
    TypeExpr? response,
    IReadOnlyList<int> problems,
    CatalogSecurity? security,
    string? summary,
    string? description,
    string? obsolete,
    ISymbol? symbol,
    CatalogFileSpec? file = null
)
{
    internal string Name { get; } = name;

    internal string Pattern { get; } = pattern;

    internal string ComposedPath { get; } = composedPath;

    internal string Shape { get; } = shape;

    internal string? Method { get; } = method;

    internal IReadOnlyList<string> Transports { get; } = transports;

    internal IReadOnlyList<CatalogPathParameter> Parameters { get; } = parameters;

    internal TypeExpr? Request { get; } = request;

    internal TypeExpr? Response { get; } = response;

    internal CatalogFileSpec? File { get; } = file;

    internal IReadOnlyList<int> Problems { get; } = problems;

    internal CatalogSecurity? Security { get; } = security;

    internal string? Summary { get; } = summary;

    internal string? Description { get; } = description;

    internal string? Obsolete { get; } = obsolete;

    internal ISymbol? Symbol { get; } = symbol;
}

internal sealed class CatalogHub(
    string id,
    string pattern,
    CatalogSecurity? security,
    CatalogRecordHub? record,
    IReadOnlyList<CatalogOperation> operations,
    string? description,
    string? obsolete,
    ISymbol? symbol
)
{
    internal string Id { get; } = id;

    internal string Pattern { get; } = pattern;

    internal CatalogSecurity? Security { get; } = security;

    internal CatalogRecordHub? Record { get; } = record;

    internal IReadOnlyList<CatalogOperation> Operations { get; } = operations;

    internal string? Description { get; } = description;

    internal string? Obsolete { get; } = obsolete;

    internal ISymbol? Symbol { get; } = symbol;
}

internal sealed class CatalogService(
    string id,
    string? pattern,
    string? mount,
    CatalogSecurity? security,
    IReadOnlyList<CatalogHub> hubs,
    IReadOnlyList<CatalogOperation> operations,
    string? description,
    string? obsolete,
    ISymbol? symbol
)
{
    internal string Id { get; } = id;

    internal string? Pattern { get; } = pattern;

    internal string? Mount { get; } = mount;

    internal CatalogSecurity? Security { get; } = security;

    internal IReadOnlyList<CatalogHub> Hubs { get; } = hubs;

    internal IReadOnlyList<CatalogOperation> Operations { get; } = operations;

    internal string? Description { get; } = description;

    internal string? Obsolete { get; } = obsolete;

    internal ISymbol? Symbol { get; } = symbol;
}

/// <summary>Path joining, template normalization and identifier helpers shared by service catalog rules and generators.</summary>
internal static class CatalogPath
{
    internal static string Join(params string?[] segments)
    {
        var nonEmpty = segments.Where(s => !string.IsNullOrEmpty(s)).ToList();
        return string.Join("/", nonEmpty);
    }

    internal static string Normalize(string route)
    {
        if (string.IsNullOrEmpty(route))
        {
            return string.Empty;
        }

        var parts = route.Split('/');
        for (var i = 0; i < parts.Length; i++)
        {
            if (IsParameterSegment(parts[i]))
            {
                parts[i] = "{}";
            }
        }

        return string.Join("/", parts);
    }

    internal static string Fold(string route) => Normalize(route).ToUpperInvariant();

    internal static IReadOnlyList<string> ParameterNames(string route)
    {
        if (string.IsNullOrEmpty(route))
        {
            return [];
        }

        var names = new List<string>();
        foreach (var segment in route.Split('/'))
        {
            if (IsParameterSegment(segment))
            {
                names.Add(segment.Substring(1, segment.Length - 2));
            }
        }

        return names;
    }

    internal static bool IsParameterSegment(string segment)
    {
        if (segment.Length < 3 || segment[0] != '{' || segment[segment.Length - 1] != '}')
        {
            return false;
        }

        var first = segment[1];
        if (first < 'a' || first > 'z')
        {
            return false;
        }

        for (var i = 2; i < segment.Length - 1; i++)
        {
            var c = segment[i];
            if (!((c >= 'A' && c <= 'Z') || (c >= 'a' && c <= 'z') || (c >= '0' && c <= '9')))
            {
                return false;
            }
        }

        return true;
    }

    internal static bool IsPathPattern(string text, bool allowEmpty)
    {
        if (text.Length == 0)
        {
            return allowEmpty;
        }

        foreach (var segment in text.Split('/'))
        {
            if (segment.Length == 0)
            {
                return false;
            }

            if (IsParameterSegment(segment))
            {
                continue;
            }

            if (!IsLiteralSegment(segment, allowLeadingDot: false))
            {
                return false;
            }
        }

        return true;
    }

    internal static bool IsMountPattern(string text)
    {
        if (text.Length == 0)
        {
            return false;
        }

        foreach (var segment in text.Split('/'))
        {
            if (segment.Length == 0 || !IsLiteralSegment(segment, allowLeadingDot: true))
            {
                return false;
            }
        }

        return true;
    }

    internal static string Pascal(string id)
    {
        var result = new StringBuilder(id.Length);
        var upper = true;
        foreach (var c in id)
        {
            if (c == '-')
            {
                upper = true;
            }
            else if (upper)
            {
                result.Append(char.ToUpperInvariant(c));
                upper = false;
            }
            else
            {
                result.Append(c);
            }
        }

        return result.ToString();
    }

    internal static int CodePointCount(string text)
    {
        var count = 0;
        for (var i = 0; i < text.Length; i++)
        {
            count++;
            if (
                char.IsHighSurrogate(text[i])
                && i + 1 < text.Length
                && char.IsLowSurrogate(text[i + 1])
            )
            {
                i++;
            }
        }

        return count;
    }

    private static bool IsLiteralSegment(string segment, bool allowLeadingDot)
    {
        var index = 0;
        if (allowLeadingDot && segment[0] == '.')
        {
            index = 1;
            if (segment.Length < 2)
            {
                return false;
            }
        }

        if (!IsAsciiAlphaNum(segment[index]))
        {
            return false;
        }

        for (var i = index + 1; i < segment.Length; i++)
        {
            var c = segment[i];
            if (!(IsAsciiAlphaNum(c) || c == '.' || c == '_' || c == '-'))
            {
                return false;
            }
        }

        return true;
    }

    private static bool IsAsciiAlphaNum(char c) =>
        (c >= 'A' && c <= 'Z') || (c >= 'a' && c <= 'z') || (c >= '0' && c <= '9');
}
