interface IActiveSellerDirectory
{
    Task<HashSet<string>> ActiveSellers(string[] ids, CancellationToken cancellationToken);
}

static class CatalogQueries
{
    public static async Task<List<CatalogView>> Browse(ICatalog catalog, IInventory inventory, IActiveSellerDirectory sellers,
        string search, string language, CancellationToken cancellationToken, string? sellerId = null)
        => await Present(await catalog.Browse(search, language), inventory, sellers, cancellationToken, sellerId);

    public static async Task<CatalogView?> BySlug(ICatalog catalog, IInventory inventory, IActiveSellerDirectory sellers,
        string slug, string language, CancellationToken cancellationToken)
    {
        var product = await catalog.BySlug(slug, language);
        if (product is null) return null;
        return (await Present([product], inventory, sellers, cancellationToken, null)).Single();
    }

    private static async Task<List<CatalogView>> Present(List<Product> products, IInventory inventory,
        IActiveSellerDirectory sellers, CancellationToken cancellationToken, string? sellerId)
    {
        if (products.Count == 0) return [];
        var current = await inventory.Read(products.SelectMany(p => p.Variants).Select(v => v.Id).ToArray());
        var active = await sellers.ActiveSellers(current.Select(offer => offer.SellerId).Distinct().ToArray(), cancellationToken);
        var offers = current.Where(offer => active.Contains(offer.SellerId))
            .Select(offer => offer.SellerId == sellerId ? offer : offer with { OnHand = null })
            .ToLookup(offer => offer.VariantId);
        return products.Select(p => new CatalogView(p.Id, p.Slug, p.Name, p.Category,
            p.Variants.Select(v => new VariantView(v.Id, v.Label, offers[v.Id].ToArray(), v.Measurements ?? [])).ToArray(),
            p.Images.OrderBy(image => image.SortOrder).ToArray(), p.Color, p.Material, p.Description, p.MeasurementMethod)).ToList();
    }

    public static CatalogPreviewView Preview(Product product) => new(product.Id, product.Slug, product.Name, product.Category,
        product.Variants.Select(variant => new VariantView(variant.Id, variant.Label, [], variant.Measurements ?? [])).ToArray(),
        product.Images.OrderBy(image => image.SortOrder).ToArray(), product.Color, product.Material, product.Description, product.MeasurementMethod);
}

record VariantView(Guid Id, string Label, Offer[] Offers, ProductMeasurement[]? Measurements = null);
record CatalogView(Guid Id, string Slug, string Name, string Category, VariantView[] Variants, ProductImage[] Images,
    string? Color = null, string? Material = null, string? Description = null, string? MeasurementMethod = null)
{
    // Keep the starter single-variant view available to existing clients.
    public string Variant => Variants[0].Label;
    public Offer[] Offers => Variants[0].Offers;
}
record CatalogPreviewView(Guid Id, string Slug, string Name, string Category, VariantView[] Variants, ProductImage[] Images,
    string? Color = null, string? Material = null, string? Description = null, string? MeasurementMethod = null)
{
    public string Variant => Variants[0].Label;
    public Offer[] Offers => Variants[0].Offers;
    public bool IsPreview => true;
    public string Status => "Draft";
}
