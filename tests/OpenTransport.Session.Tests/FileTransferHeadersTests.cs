// Copyright (c) 2026 Objective Holdings Inc.
// SPDX-License-Identifier: LicenseRef-Objective-Holdings-SAL-1.0
// Source-available, not open source. Use is subject to LICENSE.md in the repository root.
using System;
using OpenTransport.Serialization.Tests;
using TUnit.Core;

namespace OpenTransport.Session.Tests;

internal sealed class FileTransferHeadersTests
{
    [Test]
    public void ContentDispositionFormatsAsciiUtf8AndRejectsUnsafeNames()
    {
        Expect.That(
            string.Equals(
                FileTransferHeaders.ContentTypeOptions,
                "nosniff",
                StringComparison.Ordinal
            ),
            "nosniff"
        );
        Expect.That(
            string.Equals(
                FileTransferHeaders.ReferrerPolicy,
                "no-referrer",
                StringComparison.Ordinal
            ),
            "no-referrer"
        );
        Expect.That(
            string.Equals(FileTransferHeaders.CacheControl, "no-store", StringComparison.Ordinal),
            "no-store"
        );
        Expect.That(
            FileTransferHeaders.FormatContentDisposition(FileDisposition.Attachment, null)
                == "attachment",
            "unnamed attachment"
        );
        Expect.That(
            FileTransferHeaders.FormatContentDisposition(FileDisposition.Attachment, "a.pdf")
                == "attachment; filename*=UTF-8''a.pdf",
            "ascii attachment"
        );
        Expect.That(
            FileTransferHeaders.FormatContentDisposition(FileDisposition.Inline, "photo.png")
                == "inline; filename*=UTF-8''photo.png",
            "ascii inline"
        );
        Expect.That(
            FileTransferHeaders.FormatContentDisposition(
                FileDisposition.Attachment,
                "caf\u00e9.pdf"
            ) == "attachment; filename*=UTF-8''caf%C3%A9.pdf",
            "utf8 rfc8187"
        );
        Expect.That(
            FileTransferHeaders.FormatContentDisposition(
                FileDisposition.Attachment,
                "n\u00e9 w.csv"
            ) == "attachment; filename*=UTF-8''n%C3%A9%20w.csv",
            "utf8 and space"
        );
        Expect.That(
            FileTransferHeaders.FormatContentDisposition(
                FileDisposition.Attachment,
                "a-b.c_d~e!#$&+^|`f"
            ) == "attachment; filename*=UTF-8''a-b.c_d~e%21%23%24%26%2B%5E%7C%60f",
            "only rfc3986 unreserved left unescaped"
        );
        var threw = false;
        try
        {
            _ = FileTransferHeaders.FormatContentDisposition(
                FileDisposition.Attachment,
                "../a.pdf"
            );
        }
        catch (ArgumentException)
        {
            threw = true;
        }

        Expect.That(threw, "unsafe file name refused");
    }
}
