namespace Moda.Engagement;

sealed class FavoriteApplication(IFavoriteStore store)
{
    public static bool IsValidCustomer(string? id) => !string.IsNullOrWhiteSpace(id) && id.Length <= 450 && !id.Any(char.IsControl);

    public async Task<FavoritePage> List(string customerId, Guid? cursor, CancellationToken ct)
    {
        var ids = await store.List(customerId, cursor, ct);
        return new(ids.Take(100).ToArray(), ids.Length > 100 ? ids[99] : null);
    }

    public Task<bool> Contains(string customerId, Guid productId, CancellationToken ct) =>
        store.Contains(customerId, productId, ct);

    public Task Save(string customerId, Guid productId, CancellationToken ct) =>
        store.Save(customerId, productId, ct);

    public Task Remove(string customerId, Guid productId, CancellationToken ct) =>
        store.Remove(customerId, productId, ct);
}

record FavoritePage(Guid[] ProductIds, Guid? NextCursor);
