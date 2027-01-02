// Copyright (c) 2026 Objective Holdings Inc.
// SPDX-License-Identifier: LicenseRef-Objective-Holdings-SAL-1.0
// Source-available, not open source. Use is subject to LICENSE.md in the repository root.
using OpenTransport.Serialization;

namespace OpenTransport.Session;

internal static class ProtocolShapes
{
    internal static readonly ObjectShape Hello = new("version");
    internal static readonly ObjectShape Authenticate = new("token");
    internal static readonly ObjectShape Authenticated = new("expiresIn");
    internal static readonly ObjectShape Refresh = new("token");
    internal static readonly ObjectShape Refreshed = new("expiresIn");
    internal static readonly ObjectShape Open = new("operation", "parameters");
    internal static readonly ObjectShape Push = new("operation", "value");
    internal static readonly ObjectShape BackplanePush = new("group", "operation", "value");
    internal static readonly ObjectShape BackplaneRevocation = new("subject", "issuer");
    internal static readonly ObjectShape Problem = new(
        "detail",
        "errors",
        "status",
        "title",
        "type"
    );
    internal static readonly ObjectShape ProblemError = new("message", "path");
    internal static readonly ObjectShape Tick = new("count");
    internal static readonly ObjectShape Item = new("id", "text");
    internal static readonly ObjectShape Empty = new();
    internal static readonly UnionShape BoardOutput = new("board", "boardDeleted", "boardRejected");
    internal static readonly ObjectShape Board = new("id", "title", "votes");
    internal static readonly UnionShape BoardInput = new("boardDelete", "boardPatch");
    internal static readonly ObjectShape BoardPatch = new("title", "votes");
    internal static readonly ObjectShape FileHead = new("contentLength", "contentType", "fileName");
}
