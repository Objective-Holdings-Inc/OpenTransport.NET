using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Runtime.Serialization;
using OpenTransport.Serialization;

namespace OpenTransport.AgUi;

/// <summary>Base discriminated union for RFC 6902 JSON Patch operations.</summary>
[DataContract]
[KnownType(typeof(AddOperation))]
[KnownType(typeof(RemoveOperation))]
[KnownType(typeof(ReplaceOperation))]
[KnownType(typeof(MoveOperation))]
[KnownType(typeof(CopyOperation))]
[KnownType(typeof(TestOperation))]
public abstract record JsonPatchOperation
{
    /// <summary>Wire operation discriminator (<c>add</c>, <c>remove</c>, <c>replace</c>, <c>move</c>, <c>copy</c>, <c>test</c>).</summary>
    [IgnoreDataMember]
    public abstract string Op { get; }

    /// <summary>RFC 6901 JSON Pointer targeting the destination location.</summary>
    [DataMember]
    public required string Path { get; init; }
}

/// <summary>RFC 6902 <c>add</c> operation.</summary>
[DataContract]
public sealed record AddOperation : JsonPatchOperation
{
    /// <inheritdoc />
    [IgnoreDataMember]
    public override string Op => "add";

    /// <summary>Value to add at <see cref="JsonPatchOperation.Path"/>.</summary>
    [DataMember]
    public required JsonNode? Value { get; init; }
}

/// <summary>RFC 6902 <c>remove</c> operation.</summary>
[DataContract]
public sealed record RemoveOperation : JsonPatchOperation
{
    /// <inheritdoc />
    [IgnoreDataMember]
    public override string Op => "remove";
}

/// <summary>RFC 6902 <c>replace</c> operation.</summary>
[DataContract]
public sealed record ReplaceOperation : JsonPatchOperation
{
    /// <inheritdoc />
    [IgnoreDataMember]
    public override string Op => "replace";

    /// <summary>Replacement value at <see cref="JsonPatchOperation.Path"/>.</summary>
    [DataMember]
    public required JsonNode? Value { get; init; }
}

/// <summary>RFC 6902 <c>move</c> operation.</summary>
[DataContract]
public sealed record MoveOperation : JsonPatchOperation
{
    /// <inheritdoc />
    [IgnoreDataMember]
    public override string Op => "move";

    /// <summary>RFC 6901 JSON Pointer targeting the source location to move from.</summary>
    [DataMember]
    public required string From { get; init; }
}

/// <summary>RFC 6902 <c>copy</c> operation.</summary>
[DataContract]
public sealed record CopyOperation : JsonPatchOperation
{
    /// <inheritdoc />
    [IgnoreDataMember]
    public override string Op => "copy";

    /// <summary>RFC 6901 JSON Pointer targeting the source location to copy from.</summary>
    [DataMember]
    public required string From { get; init; }
}

/// <summary>RFC 6902 <c>test</c> operation.</summary>
[DataContract]
public sealed record TestOperation : JsonPatchOperation
{
    /// <inheritdoc />
    [IgnoreDataMember]
    public override string Op => "test";

    /// <summary>Expected value at <see cref="JsonPatchOperation.Path"/>.</summary>
    [DataMember]
    public required JsonNode? Value { get; init; }
}

/// <summary>
/// Applies RFC 6902 JSON Patch operations purely over immutable <see cref="JsonNode"/> trees,
/// enforcing RFC 6901 pointer rules, maximum operation count, and maximum nesting depth.
/// </summary>
public static class AguiJsonPatch
{
    /// <summary>Maximum number of patch operations accepted in a single <see cref="Apply"/> call.</summary>
    public const int MaxOperations = 1024;

    /// <summary>Applies an ordered sequence of RFC 6902 operations to <paramref name="target"/> and returns the updated tree.</summary>
    /// <param name="target">The initial immutable JSON document, or <see langword="null"/>.</param>
    /// <param name="operations">The patch operations to apply in order.</param>
    /// <returns>The resulting immutable <see cref="JsonNode"/>, or <see langword="null"/> when the root was removed.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="operations"/> is <see langword="null"/>.</exception>
    /// <exception cref="InvalidDataException">An operation is invalid, targets a missing path, fails a <c>test</c>, or exceeds depth or operation limits.</exception>
    public static JsonNode? Apply(JsonNode? target, IReadOnlyList<JsonPatchOperation> operations)
    {
        ArgumentNullException.ThrowIfNull(operations);
        if (operations.Count > MaxOperations)
        {
            throw new InvalidDataException(
                $"JSON Patch exceeds maximum operation count of {MaxOperations}."
            );
        }

        EnsureDepth(target, 0);
        var document = target;
        foreach (var operation in operations)
        {
            if (operation is null)
            {
                throw new InvalidDataException("JSON Patch operation cannot be null.");
            }

            document = ApplyOne(document, operation);
        }

        return document;
    }

    private static JsonNode? ApplyOne(JsonNode? document, JsonPatchOperation operation) =>
        operation switch
        {
            AddOperation add => Set(document, add.Path, add.Value, add: true),
            ReplaceOperation replace => Set(document, replace.Path, replace.Value, add: false),
            RemoveOperation remove => Remove(document, remove.Path),
            MoveOperation move => Move(document, move.From, move.Path, copy: false),
            CopyOperation copy => Move(document, copy.From, copy.Path, copy: true),
            TestOperation test => Test(document, test.Path, test.Value),
            _ => throw new InvalidDataException($"Unknown JSON Patch op '{operation.Op}'."),
        };

    private static JsonNode? Move(JsonNode? document, string from, string path, bool copy)
    {
        if (from is null || path is null)
        {
            throw new InvalidDataException("JSON Patch 'from' and 'path' are required.");
        }

        if (!copy)
        {
            RejectMoveIntoSelf(from, path);
        }

        var value = Get(document, from);
        if (!copy && string.Equals(from, path, StringComparison.Ordinal))
        {
            return document;
        }

        if (!copy)
        {
            document = Remove(document, from);
        }

        return Set(document, path, value, add: true);
    }

    private static JsonNode? Test(JsonNode? document, string path, JsonNode? expected)
    {
        if (path is null)
        {
            throw new InvalidDataException("JSON Patch 'path' is required.");
        }

        var actual = Get(document, path);
        if (!Equals(actual ?? JsonNode.Null, expected ?? JsonNode.Null))
        {
            throw new InvalidDataException($"JSON Patch test failed at '{path}'.");
        }

        return document;
    }

    private static JsonNode? Set(JsonNode? document, string path, JsonNode? value, bool add)
    {
        if (path is null)
        {
            throw new InvalidDataException("JSON Patch 'path' is required.");
        }

        var tokens = PointerTokens(path);
        if (tokens.Count > AguiProtocol.MAX_DEPTH)
        {
            throw new InvalidDataException(
                $"JSON Patch path '{path}' exceeds maximum depth of {AguiProtocol.MAX_DEPTH}."
            );
        }

        EnsureDepth(value, tokens.Count);
        if (tokens.Count == 0)
        {
            return value;
        }

        if (document is null)
        {
            throw new InvalidDataException($"JSON Patch path '{path}' does not exist.");
        }

        return SetAt(document, tokens, 0, value ?? JsonNode.Null, add, path);
    }

    private static JsonNode SetAt(
        JsonNode current,
        List<string> tokens,
        int index,
        JsonNode value,
        bool add,
        string fullPath
    )
    {
        var token = tokens[index];
        var isLast = index == tokens.Count - 1;

        if (current.Kind == JsonKind.Record)
        {
            var members = current.Members;
            var found = FindMember(members, token);
            if (isLast)
            {
                if (!add && found < 0)
                {
                    throw new InvalidDataException(
                        $"JSON Patch path token '{token}' does not exist."
                    );
                }

                return WithMember(members, found, token, value);
            }

            if (found < 0)
            {
                throw new InvalidDataException($"JSON Patch path token '{token}' does not exist.");
            }

            var updatedChild = SetAt(
                members[found].Value,
                tokens,
                index + 1,
                value,
                add,
                fullPath
            );
            return WithMember(members, found, token, updatedChild);
        }

        if (current.Kind == JsonKind.Array)
        {
            var items = current.Items;
            if (isLast)
            {
                if (string.Equals(token, "-", StringComparison.Ordinal))
                {
                    if (!add)
                    {
                        throw new InvalidDataException("JSON Patch replace cannot target '-'.");
                    }

                    return InsertItem(items, items.Length, value);
                }

                var arrayIndex = ParseArrayIndex(items.Length, token, allowAppend: add);
                return add
                    ? InsertItem(items, arrayIndex, value)
                    : ReplaceItem(items, arrayIndex, value);
            }

            var childIndex = ParseArrayIndex(items.Length, token, allowAppend: false);
            var updatedItem = SetAt(items[childIndex], tokens, index + 1, value, add, fullPath);
            return ReplaceItem(items, childIndex, updatedItem);
        }

        throw new InvalidDataException(
            $"JSON Patch target at '{fullPath}' is not an object or array."
        );
    }

    private static JsonNode? Remove(JsonNode? document, string path)
    {
        if (path is null)
        {
            throw new InvalidDataException("JSON Patch 'path' is required.");
        }

        if (path.Length == 0)
        {
            return null;
        }

        var tokens = PointerTokens(path);
        if (tokens.Count > AguiProtocol.MAX_DEPTH)
        {
            throw new InvalidDataException(
                $"JSON Patch path '{path}' exceeds maximum depth of {AguiProtocol.MAX_DEPTH}."
            );
        }

        if (document is null)
        {
            throw new InvalidDataException($"JSON Patch path '{path}' does not exist.");
        }

        return RemoveAt(document, tokens, 0, path);
    }

    private static JsonNode RemoveAt(
        JsonNode current,
        List<string> tokens,
        int index,
        string fullPath
    )
    {
        var token = tokens[index];
        var isLast = index == tokens.Count - 1;

        if (current.Kind == JsonKind.Record)
        {
            var members = current.Members;
            var found = FindMember(members, token);
            if (found < 0)
            {
                throw new InvalidDataException($"JSON Patch path '{fullPath}' does not exist.");
            }

            if (isLast)
            {
                return RemoveMember(members, found);
            }

            var updatedChild = RemoveAt(members[found].Value, tokens, index + 1, fullPath);
            return WithMember(members, found, token, updatedChild);
        }

        if (current.Kind == JsonKind.Array)
        {
            var items = current.Items;
            var arrayIndex = ParseArrayIndex(items.Length, token, allowAppend: false);
            if (isLast)
            {
                return RemoveItem(items, arrayIndex);
            }

            var updatedItem = RemoveAt(items[arrayIndex], tokens, index + 1, fullPath);
            return ReplaceItem(items, arrayIndex, updatedItem);
        }

        throw new InvalidDataException($"JSON Patch path '{fullPath}' does not exist.");
    }

    private static JsonNode? Get(JsonNode? document, string path)
    {
        if (path.Length == 0)
        {
            return document;
        }

        var tokens = PointerTokens(path);
        if (tokens.Count > AguiProtocol.MAX_DEPTH)
        {
            throw new InvalidDataException(
                $"JSON Patch path '{path}' exceeds maximum depth of {AguiProtocol.MAX_DEPTH}."
            );
        }

        var current = document;
        foreach (var token in tokens)
        {
            if (current is null)
            {
                throw new InvalidDataException($"JSON Patch path '{path}' does not exist.");
            }

            if (current.Kind == JsonKind.Record)
            {
                var members = current.Members;
                var found = FindMember(members, token);
                if (found < 0)
                {
                    throw new InvalidDataException(
                        $"JSON Patch path token '{token}' does not exist."
                    );
                }

                current = members[found].Value;
            }
            else if (current.Kind == JsonKind.Array)
            {
                var items = current.Items;
                var arrayIndex = ParseArrayIndex(items.Length, token, allowAppend: false);
                current = items[arrayIndex];
            }
            else
            {
                throw new InvalidDataException($"JSON Patch cannot walk into '{token}'.");
            }
        }

        return current;
    }

    private static int FindMember(ReadOnlySpan<KeyValuePair<string, JsonNode>> members, string key)
    {
        for (var i = 0; i < members.Length; i++)
        {
            if (string.Equals(members[i].Key, key, StringComparison.Ordinal))
            {
                return i;
            }
        }

        return -1;
    }

    private static JsonNode WithMember(
        ReadOnlySpan<KeyValuePair<string, JsonNode>> members,
        int existingIndex,
        string key,
        JsonNode value
    )
    {
        KeyValuePair<string, JsonNode>[] updated;
        if (existingIndex >= 0)
        {
            updated = members.ToArray();
            updated[existingIndex] = new KeyValuePair<string, JsonNode>(key, value);
        }
        else
        {
            updated = new KeyValuePair<string, JsonNode>[members.Length + 1];
            members.CopyTo(updated);
            updated[members.Length] = new KeyValuePair<string, JsonNode>(key, value);
        }

        var reason = JsonNode.TryFromObject(updated, out var node);
        if (reason != WireReason.None || node is null)
        {
            throw new InvalidDataException($"JSON Patch object key '{key}' is invalid ({reason}).");
        }

        return node;
    }

    private static JsonNode RemoveMember(
        ReadOnlySpan<KeyValuePair<string, JsonNode>> members,
        int indexToRemove
    )
    {
        var updated = new KeyValuePair<string, JsonNode>[members.Length - 1];
        if (indexToRemove > 0)
        {
            members[..indexToRemove].CopyTo(updated);
        }

        if (indexToRemove + 1 < members.Length)
        {
            members[(indexToRemove + 1)..].CopyTo(updated.AsSpan(indexToRemove));
        }

        var reason = JsonNode.TryFromObject(updated, out var node);
        if (reason != WireReason.None || node is null)
        {
            throw new InvalidDataException($"JSON Patch object update failed ({reason}).");
        }

        return node;
    }

    private static JsonNode InsertItem(ReadOnlySpan<JsonNode> items, int index, JsonNode value)
    {
        var updated = new JsonNode[items.Length + 1];
        if (index > 0)
        {
            items[..index].CopyTo(updated);
        }

        updated[index] = value;
        if (index < items.Length)
        {
            items[index..].CopyTo(updated.AsSpan(index + 1));
        }

        return JsonNode.FromArray(updated);
    }

    private static JsonNode ReplaceItem(ReadOnlySpan<JsonNode> items, int index, JsonNode value)
    {
        var updated = items.ToArray();
        updated[index] = value;
        return JsonNode.FromArray(updated);
    }

    private static JsonNode RemoveItem(ReadOnlySpan<JsonNode> items, int index)
    {
        var updated = new JsonNode[items.Length - 1];
        if (index > 0)
        {
            items[..index].CopyTo(updated);
        }

        if (index + 1 < items.Length)
        {
            items[(index + 1)..].CopyTo(updated.AsSpan(index));
        }

        return JsonNode.FromArray(updated);
    }

    private static int ParseArrayIndex(int length, string token, bool allowAppend)
    {
        if (
            token.Length == 0
            || (token[0] == '0' && token.Length != 1)
            || !int.TryParse(
                token,
                NumberStyles.None,
                CultureInfo.InvariantCulture,
                out var index
            )
            || index < 0
        )
        {
            throw new InvalidDataException($"JSON Patch array index '{token}' is invalid.");
        }

        if (index < length)
        {
            return index;
        }

        if (allowAppend && index == length)
        {
            return index;
        }

        throw new InvalidDataException($"JSON Patch array index '{token}' is out of range.");
    }

    private static void RejectMoveIntoSelf(string from, string path)
    {
        var fromTokens = PointerTokens(from);
        var pathTokens = PointerTokens(path);
        if (fromTokens.Count >= pathTokens.Count)
        {
            return;
        }

        for (var i = 0; i < fromTokens.Count; i++)
        {
            if (!string.Equals(fromTokens[i], pathTokens[i], StringComparison.Ordinal))
            {
                return;
            }
        }

        throw new InvalidDataException(
            $"JSON Patch cannot move '{from}' into descendant '{path}'."
        );
    }

    private static void EnsureDepth(JsonNode? root, int baseDepth)
    {
        if (root is null)
        {
            return;
        }

        var pending = new Stack<(JsonNode Node, int Depth)>();
        pending.Push((root, baseDepth));
        while (pending.Count > 0)
        {
            var (node, depth) = pending.Pop();
            if (node.Kind == JsonKind.Array)
            {
                var nextDepth = depth + 1;
                if (nextDepth > AguiProtocol.MAX_DEPTH)
                {
                    throw new InvalidDataException(
                        $"JSON value exceeds maximum depth of {AguiProtocol.MAX_DEPTH}."
                    );
                }

                var items = node.Items;
                for (var i = 0; i < items.Length; i++)
                {
                    pending.Push((items[i], nextDepth));
                }
            }
            else if (node.Kind == JsonKind.Record)
            {
                var nextDepth = depth + 1;
                if (nextDepth > AguiProtocol.MAX_DEPTH)
                {
                    throw new InvalidDataException(
                        $"JSON value exceeds maximum depth of {AguiProtocol.MAX_DEPTH}."
                    );
                }

                var members = node.Members;
                for (var i = 0; i < members.Length; i++)
                {
                    pending.Push((members[i].Value, nextDepth));
                }
            }
        }
    }

    internal static List<string> PointerTokens(string pointer)
    {
        if (pointer.Length == 0)
        {
            return [];
        }

        if (pointer[0] != '/')
        {
            throw new InvalidDataException("JSON Pointer must be empty or start with '/'.");
        }

        var parts = pointer.Split('/');
        var tokens = new List<string>(parts.Length - 1);
        for (var i = 1; i < parts.Length; i++)
        {
            tokens.Add(UnescapePointerToken(parts[i]));
        }

        return tokens;
    }

    private static string UnescapePointerToken(string escaped)
    {
        for (var i = 0; i < escaped.Length; i++)
        {
            if (escaped[i] != '~')
            {
                continue;
            }

            if (i + 1 >= escaped.Length || escaped[i + 1] is not '0' and not '1')
            {
                throw new InvalidDataException(
                    $"JSON Pointer token '{escaped}' has an invalid '~' escape."
                );
            }

            i++;
        }

        return escaped
            .Replace("~1", "/", StringComparison.Ordinal)
            .Replace("~0", "~", StringComparison.Ordinal);
    }
}
