namespace OpenTransport.ClientGenerator.Catalog;

/// <summary>
/// What to do with the <c>services</c> section of a catalog. This phase checks its shape and nothing else (the semantic
/// rules of services, hubs and operations come with the client generator, S7b), so a catalog that has services is refused
/// unless the caller says to ignore them.
/// </summary>
internal enum ServicesMode
{
    /// <summary>A catalog with services is refused (<c>services-not-validated</c>).</summary>
    Refuse,

    /// <summary>The services are neither validated nor generated; the types are.</summary>
    Ignored,
}
