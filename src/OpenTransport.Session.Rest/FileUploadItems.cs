// Copyright (c) 2026 Objective Holdings Inc.
// SPDX-License-Identifier: LicenseRef-Objective-Holdings-SAL-1.0
// Source-available, not open source. Use is subject to LICENSE.md in the repository root.
namespace OpenTransport.Session.Rest;

// The one definition of the items that FileUploadBody yields to the generated REST upload loop. This file is
// also compiled into OpenTransport.Server.Generator (a link, not a copy), which writes these values into the
// generated code, so the two sides cannot disagree.
//
// An item is [tag][part][codec][payload...]. The tag is a FrameType (Open for the form, Message for a part,
// Data for a chunk of a file), named by its enum in both places. Only the part and form bytes are defined here.
internal static class FileUploadItems
{
    internal const int TagOffset = 0;
    internal const int PartOffset = 1;
    internal const int CodecOffset = 2;
    internal const int HeaderLength = 3;

    // The first item: the form, as carried in PartOffset.
    internal const byte FormRaw = 0;
    internal const byte FormMultipart = 1;

    // A Message item's part: none for a raw file's head and for every Data item; request for the request; file or
    // files for the head of a file in the one form a catalog gives it.
    internal const byte PartNone = 0;
    internal const byte PartRequest = 1;
    internal const byte PartFile = 2;
    internal const byte PartFiles = 3;
}
