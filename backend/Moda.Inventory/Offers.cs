using Npgsql;

record StockTerms(int PriceMinor, int Stock);
record Offer(Guid Id, Guid VariantId, string SellerId, string Seller, int PriceMinor, int Stock, long Version)
{
    public string Currency => "TRY";
}
record CreateOffer(Guid VariantId, string SellerId, string Seller, StockTerms Terms);
record EditOffer(string SellerId, StockTerms Terms, long Version);
interface IOffers
{
    Task<List<Offer>> Read(Guid[] variants);
    Task<Guid> Create(CreateOffer offer);
    Task<bool> Update(Guid id, EditOffer offer);
}
sealed class PostgresOffers(NpgsqlDataSource db) : IOffers
{
    public async Task<List<Offer>> Read(Guid[] variants)
    {
        using var command = db.CreateCommand("SELECT id,variant_id,seller_id,seller,price_minor,stock,version FROM offers WHERE variant_id=ANY($1) ORDER BY price_minor,id");
        command.Parameters.AddWithValue(variants);
        await using var rows = await command.ExecuteReaderAsync();
        var offers = new List<Offer>();
        while (await rows.ReadAsync())
            offers.Add(new(rows.GetGuid(0), rows.GetGuid(1), rows.GetString(2), rows.GetString(3), rows.GetInt32(4), rows.GetInt32(5), rows.GetInt64(6)));
        return offers;
    }

    public async Task<Guid> Create(CreateOffer offer)
    {
        using var command = db.CreateCommand("""
            INSERT INTO offers(variant_id,seller_id,seller,price_minor,stock) VALUES($1,$2,$3,$4,$5) RETURNING id
            """);
        command.Parameters.AddWithValue(offer.VariantId);
        command.Parameters.AddWithValue(offer.SellerId);
        command.Parameters.AddWithValue(offer.Seller);
        command.Parameters.AddWithValue(offer.Terms.PriceMinor);
        command.Parameters.AddWithValue(offer.Terms.Stock);
        return (Guid)(await command.ExecuteScalarAsync())!;
    }

    public async Task<bool> Update(Guid id, EditOffer offer)
    {
        using var command = db.CreateCommand("""
            UPDATE offers SET price_minor=$1,stock=$2,version=version+1
            WHERE id=$3 AND seller_id=$4 AND version=$5
            """);
        command.Parameters.AddWithValue(offer.Terms.PriceMinor);
        command.Parameters.AddWithValue(offer.Terms.Stock);
        command.Parameters.AddWithValue(id);
        command.Parameters.AddWithValue(offer.SellerId);
        command.Parameters.AddWithValue(offer.Version);
        return await command.ExecuteNonQueryAsync() == 1;
    }
}
