// Copyright (c) 2026 Objective Holdings Inc.
// SPDX-License-Identifier: LicenseRef-Objective-Holdings-SAL-1.0
// Source-available, not open source. Use is subject to LICENSE.md in the repository root.
namespace OpenTransport.Session;

/// <summary>
/// The <c>Authenticate</c> protocol object. A null token is an anonymous session (OT-SES-226): a server that has
/// opted in with <c>SessionOptions.AllowAnonymous</c> makes the session ready with no principal, any other server
/// refuses it as a bad token (OT-SES-221).
/// </summary>
public sealed class Authenticate
{
    /// <summary>Builds an authenticate.</summary>
    /// <param name="token">The bearer token, or <see langword="null"/> for an anonymous session.</param>
    public Authenticate(string? token) => Token = token;

    /// <summary>The bearer token, or <see langword="null"/>.</summary>
    public string? Token { get; }
}
