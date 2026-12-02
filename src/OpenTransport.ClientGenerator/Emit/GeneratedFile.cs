namespace OpenTransport.ClientGenerator.Emit;

/// <summary>One file of the output: its name relative to the output folder and its text (UTF-8, <c>\n</c> line ends).</summary>
internal sealed record GeneratedFile(string Name, string Text);
