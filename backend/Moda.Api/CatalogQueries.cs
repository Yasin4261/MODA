static class CatalogQueries
{
    public static async Task<List<CatalogView>> Browse(ICatalog catalog, IInventory inventory, string search)
    {
        var products = await catalog.Browse(search);
        var offers = (await inventory.Read(products.SelectMany(p => p.Variants).Select(v => v.Id).ToArray())).ToLookup(o => o.VariantId);
        return products.Select(p => new CatalogView(p.Id, p.Slug, p.Name, p.Category,
            p.Variants.Select(v => new VariantView(v.Id, v.Label, offers[v.Id].ToArray())).ToArray())).ToList();
    }
}

record VariantView(Guid Id, string Label, Offer[] Offers);
record CatalogView(Guid Id, string Slug, string Name, string Category, VariantView[] Variants)
{
    // Keep the starter single-variant view available to existing clients.
    public string Variant => Variants[0].Label;
    public Offer[] Offers => Variants[0].Offers;
}
