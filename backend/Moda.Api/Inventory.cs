using System.Net.Http.Json;
using System.Text.Json.Serialization;

record Offer(Guid Id, Guid VariantId, string SellerId, string Seller, int PriceMinor, int Stock, long Version, string Currency,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] int? OnHand = null);
record StockTerms(int PriceMinor, int Stock);
record NewOffer(Guid VariantId, StockTerms Terms);
record OfferChange(StockTerms Terms, long Version);
interface IInventory
{
    Task<List<Offer>> Read(Guid[] variants);
    Task<IResult> Create(NewOffer offer, string sellerId, string seller);
    Task<IResult> Edit(Guid id, OfferChange offer, string sellerId);
}
sealed class InventoryClient(HttpClient client) : IInventory
{
    public async Task<List<Offer>> Read(Guid[] variants)
    {
        using var response = await client.PostAsJsonAsync("offers/query", variants);
        response.EnsureSuccessStatusCode();
        return await response.Content.ReadFromJsonAsync<List<Offer>>() ?? [];
    }
    public async Task<IResult> Create(NewOffer offer, string sellerId, string seller)
    {
        using var response = await client.PostAsJsonAsync("offers", new { offer.VariantId, sellerId, seller, offer.Terms });
        if (!response.IsSuccessStatusCode) return Results.StatusCode((int)response.StatusCode);
        return Results.Ok(await response.Content.ReadFromJsonAsync<Guid>());
    }
    public async Task<IResult> Edit(Guid id, OfferChange offer, string sellerId)
    {
        using var response = await client.PutAsJsonAsync($"offers/{id}", new { sellerId, offer.Terms, offer.Version });
        return Results.StatusCode((int)response.StatusCode);
    }
}
