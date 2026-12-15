namespace OpenTransport.ClientGenerator.Emit;

internal static partial class ServiceEmitter
{
    /// <summary>
    /// Writes the private scanner the dispatcher charges a kept message with (OT-SES-353): the number of values in a
    /// payload, the value itself and each member, item and entry inside it. The dispatcher calls it before the codec reads
    /// the payload, so it is total: it reads bytes only, never throws, ends at the end of the payload and returns at most
    /// the length of the payload. For a payload that is well formed it is exact; for one that is not it counts every
    /// token it read, a map's keys included, which is never less than a well-formed reading would.
    /// </summary>
    private static void ValueCounter(CodeBuilder code)
    {
        code.Line(
            $"private static int CountValues({S}.SessionCodecKind codec, {Sys}.ReadOnlySpan<byte> payload) => codec == {S}.SessionCodecKind.MessagePack ? CountMessagePackValues(payload) : CountJsonValues(payload);"
        );

        code.Open($"private static int CountMessagePackValues({Sys}.ReadOnlySpan<byte> payload)");
        code.Line("long pending = 1;");
        code.Line("long count = 0;");
        code.Line("long entries = 0;");
        code.Line("long i = 0;");
        code.Open("while (pending > 0 && i < payload.Length)");
        code.Line("var b = payload[(int)i++];");
        code.Line("pending--;");
        code.Line("count++;");
        code.Open("if (b <= 0x7f || b >= 0xe0 || b == 0xc0 || b == 0xc2 || b == 0xc3)");
        code.Line("continue;");
        code.Close();
        code.Open("if (b <= 0x8f)");
        code.Line("pending += 2L * (b & 0x0f);");
        code.Line("entries += b & 0x0f;");
        code.Line("continue;");
        code.Close();
        code.Open("if (b <= 0x9f)");
        code.Line("pending += b & 0x0f;");
        code.Line("continue;");
        code.Close();
        code.Open("if (b <= 0xbf)");
        code.Line("i += b & 0x1f;");
        code.Line("continue;");
        code.Close();
        code.Open("switch (b)");
        MessagePackCase(code, ["0xc4", "0xd9"], "i += 1 + ReadBigEndian(payload, i, 1);");
        MessagePackCase(code, ["0xc5", "0xda"], "i += 2 + ReadBigEndian(payload, i, 2);");
        MessagePackCase(code, ["0xc6", "0xdb"], "i += 4 + ReadBigEndian(payload, i, 4);");
        MessagePackCase(code, ["0xc7"], "i += 2 + ReadBigEndian(payload, i, 1);");
        MessagePackCase(code, ["0xc8"], "i += 3 + ReadBigEndian(payload, i, 2);");
        MessagePackCase(code, ["0xc9"], "i += 5 + ReadBigEndian(payload, i, 4);");
        MessagePackCase(code, ["0xcc", "0xd0"], "i += 1;");
        MessagePackCase(code, ["0xcd", "0xd1", "0xd4"], "i += 2;");
        MessagePackCase(code, ["0xd5"], "i += 3;");
        MessagePackCase(code, ["0xca", "0xce", "0xd2"], "i += 4;");
        MessagePackCase(code, ["0xd6"], "i += 5;");
        MessagePackCase(code, ["0xcb", "0xcf", "0xd3"], "i += 8;");
        MessagePackCase(code, ["0xd7"], "i += 9;");
        MessagePackCase(code, ["0xd8"], "i += 17;");
        MessagePackCase(code, ["0xdc"], "pending += ReadBigEndian(payload, i, 2);", "i += 2;");
        MessagePackCase(code, ["0xdd"], "pending += ReadBigEndian(payload, i, 4);", "i += 4;");
        MessagePackCase(
            code,
            ["0xde"],
            "var n16 = ReadBigEndian(payload, i, 2);",
            "pending += 2 * n16;",
            "entries += n16;",
            "i += 2;"
        );
        MessagePackCase(
            code,
            ["0xdf"],
            "var n32 = ReadBigEndian(payload, i, 4);",
            "pending += 2 * n32;",
            "entries += n32;",
            "i += 4;"
        );
        code.Open("default:");
        code.Line("i = payload.Length;");
        code.Line("break;");
        code.Close();
        code.Close();
        code.Close();
        // A payload that does not end on a token boundary is malformed: it is charged for every token it holds, a map's keys
        // included, and the entries a header only declares never lower the count below what was read.
        code.Line("return (int)(pending == 0 && i == payload.Length ? count - entries : count);");
        code.Close();

        code.Open(
            $"private static long ReadBigEndian({Sys}.ReadOnlySpan<byte> payload, long start, int width)"
        );
        code.Open("if (start + width > payload.Length)");
        code.Line("return payload.Length;");
        code.Close();
        code.Line("long value = 0;");
        code.Open("for (var k = 0; k < width; k++)");
        code.Line("value = (value << 8) | payload[(int)start + k];");
        code.Close();
        code.Line("return value;");
        code.Close();

        code.Open($"private static int CountJsonValues({Sys}.ReadOnlySpan<byte> payload)");
        code.Line("var count = 0;");
        code.Line("var i = 0;");
        code.Open("while (i < payload.Length)");
        code.Line("var b = payload[i];");
        code.Open(
            "if (b == ' ' || b == '\\t' || b == '\\r' || b == '\\n' || b == ',' || b == ':' || b == '}' || b == ']')"
        );
        code.Line("i++;");
        code.Line("continue;");
        code.Close();
        code.Open("if (b == '{' || b == '[')");
        code.Line("count++;");
        code.Line("i++;");
        code.Line("continue;");
        code.Close();
        code.Open("if (b == '\"')");
        code.Line("i++;");
        code.Open("while (i < payload.Length && payload[i] != '\"')");
        code.Line("i += payload[i] == '\\\\' ? 2 : 1;");
        code.Close();
        code.Line("i++;");
        code.Line("var after = i;");
        code.Open(
            "while (after < payload.Length && (payload[after] == ' ' || payload[after] == '\\t' || payload[after] == '\\r' || payload[after] == '\\n'))"
        );
        code.Line("after++;");
        code.Close();
        code.Open("if (after >= payload.Length || payload[after] != ':')");
        code.Line("count++;");
        code.Close();
        code.Line("continue;");
        code.Close();
        code.Line("count++;");
        code.Open(
            "while (i < payload.Length && payload[i] != ' ' && payload[i] != '\\t' && payload[i] != '\\r' && payload[i] != '\\n' && payload[i] != ',' && payload[i] != ':' && payload[i] != '}' && payload[i] != ']' && payload[i] != '\"')"
        );
        code.Line("i++;");
        code.Close();
        code.Close();
        code.Line("return count;");
        code.Close();
    }

    private static void MessagePackCase(
        CodeBuilder code,
        string[] bytes,
        params string[] statements
    )
    {
        for (var k = 0; k < bytes.Length - 1; k++)
        {
            code.Line($"case {bytes[k]}:");
        }

        code.Open($"case {bytes[^1]}:");
        foreach (var statement in statements)
        {
            code.Line(statement);
        }

        code.Line("break;");
        code.Close();
    }
}
