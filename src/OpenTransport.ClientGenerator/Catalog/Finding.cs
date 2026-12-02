namespace OpenTransport.ClientGenerator.Catalog;

/// <summary>
/// One fault of a catalog: a code of <c>catalog.md</c> section 12 and the JSON pointer of the faulty element (the empty
/// string is the document). The message is for people; two readers agree on the code and the pointer.
/// </summary>
internal sealed record Finding(string Code, string Path, string Message);
