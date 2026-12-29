// Copyright (c) 2026 Objective Holdings Inc.
// SPDX-License-Identifier: LicenseRef-Objective-Holdings-SAL-1.0
// Source-available, not open source. Use is subject to LICENSE.md in the repository root.
namespace OpenTransport.ClientGenerator.Emit;

/// <summary>One file of the output: its name relative to the output folder and its text (UTF-8, <c>\n</c> line ends).</summary>
internal sealed record GeneratedFile(string Name, string Text);
