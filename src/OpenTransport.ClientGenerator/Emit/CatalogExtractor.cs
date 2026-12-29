// Copyright (c) 2026 Objective Holdings Inc.
// SPDX-License-Identifier: LicenseRef-Objective-Holdings-SAL-1.0
// Source-available, not open source. Use is subject to LICENSE.md in the repository root.
using System;
using System.IO;
using System.Reflection;
using System.Reflection.Metadata;
using System.Reflection.PortableExecutable;
using System.Text;

namespace OpenTransport.ClientGenerator.Emit;

/// <summary>
/// Reads the catalog out of a built assembly: the constant <c>OpenTransport.Serialization.Generated.OpenTransportCatalog.Json</c>
/// that the serialization generator wrote. The constant is a field default in the metadata tables, so nothing is loaded or
/// run and no reflection is used; the file is written only when its bytes change.
/// </summary>
internal static class CatalogExtractor
{
    /// <summary>The id of the finding when the assembly holds no catalog.</summary>
    public const string CODE = "OTG0010";

    /// <summary>The id of the finding when the file is not an assembly that can be read.</summary>
    public const string NOT_AN_ASSEMBLY_CODE = "OTG0011";

    private const string NAMESPACE = "OpenTransport.Serialization.Generated";
    private const string TYPE = "OpenTransportCatalog";
    private const string FIELD = "Json";

    /// <summary>The catalog text of the assembly, or <see langword="null"/> when it has none.</summary>
    public static string? Read(string assemblyPath)
    {
        using var stream = File.OpenRead(assemblyPath);
        try
        {
            using var reader = new PEReader(stream);
            return reader.HasMetadata ? Find(reader.GetMetadataReader()) : null;
        }
        catch (Exception e)
            when (e is OverflowException or InvalidOperationException or ArgumentOutOfRangeException
            )
        {
            // hostile headers (a stream that claims more bytes than an int holds) come out of the metadata reader as these; the
            // file is the person's input, so they are one finding with the one for a file that is cut short, and only here
            throw new BadImageFormatException("the metadata is damaged: " + e.Message, e);
        }
    }

    private static string? Find(MetadataReader metadata)
    {
        foreach (var handle in metadata.TypeDefinitions)
        {
            var type = metadata.GetTypeDefinition(handle);
            if (
                metadata.GetString(type.Name) != TYPE
                || metadata.GetString(type.Namespace) != NAMESPACE
            )
            {
                continue;
            }

            foreach (var fieldHandle in type.GetFields())
            {
                var field = metadata.GetFieldDefinition(fieldHandle);
                if (
                    metadata.GetString(field.Name) == FIELD
                    && field.Attributes.HasFlag(FieldAttributes.Literal)
                    && field.GetDefaultValue() is { IsNil: false } value
                    && metadata.GetConstant(value) is { TypeCode: ConstantTypeCode.String } constant
                )
                {
                    var blob = metadata.GetBlobReader(constant.Value);
                    return blob.Length % 2 == 0
                        ? blob.ReadUTF16(blob.Length)
                        : throw new BadImageFormatException(
                            "the catalog constant is not a UTF-16 string"
                        );
                }
            }
        }

        return null;
    }

    /// <summary>
    /// Why <paramref name="path"/> cannot be written safely, or <see langword="null"/> when it can: a link (the file or its folder),
    /// or a folder where the file should be. A link is refused because the write replaces the name, not the target it points to,
    /// which would not be what the person who made the link meant.
    /// </summary>
    public static string? Refusal(string path)
    {
        var full = Path.GetFullPath(path);
        if (Directory.Exists(full))
        {
            return "is a folder";
        }

        if (new FileInfo(full).LinkTarget is not null)
        {
            return "is a symbolic link";
        }

        var folder = new DirectoryInfo(Path.GetDirectoryName(full)!);
        while (true)
        {
            if (folder.Exists && folder.LinkTarget is not null)
            {
                return "is in a folder that is a symbolic link";
            }

            var parent = folder.Parent;
            if (parent is null)
            {
                break;
            }

            folder = parent;
        }

        return null;
    }

    /// <summary>
    /// Writes <paramref name="catalog"/> as UTF-8 without a byte-order mark, through a temporary file of the same folder that
    /// replaces the target in one step, so a reader never sees half a file; <see langword="false"/> when the file already held
    /// exactly these bytes and was left alone.
    /// </summary>
    public static bool Write(string path, string catalog)
    {
        var bytes = new UTF8Encoding(false).GetBytes(catalog);
        if (File.Exists(path) && File.ReadAllBytes(path).AsSpan().SequenceEqual(bytes))
        {
            return false;
        }

        var folder = Path.GetDirectoryName(Path.GetFullPath(path))!;
        _ = Directory.CreateDirectory(folder);
        var temporary = Path.Combine(
            folder,
            Path.GetFileName(path) + "." + Guid.NewGuid().ToString("N") + ".tmp"
        );
        try
        {
            File.WriteAllBytes(temporary, bytes);
            File.Move(temporary, path, overwrite: true);
        }
        finally
        {
            File.Delete(temporary);
        }

        return true;
    }
}
