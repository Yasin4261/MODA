using Npgsql;

record StockTerms(int PriceMinor, int Stock);
record Offer(Guid Id, Guid VariantId, string SellerId, string Seller, int PriceMinor, int Stock, long Version)
{
    public string Currency => "TRY";
    public int OnHand { get; init; }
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
        using var command = db.CreateCommand("""
            SELECT o.id,o.variant_id,o.seller_id,o.seller,o.price_minor,
                   GREATEST(o.stock - o.reserved + COALESCE((
                       SELECT SUM(l.quantity)
                       FROM inventory_reservation_lines l
                       WHERE l.offer_id=o.id AND l.status='active' AND l.expires_at<=statement_timestamp()
                   ),0),0)::integer AS available,
                   o.version,o.stock
            FROM offers o
            WHERE o.variant_id=ANY($1) AND o.is_active
            ORDER BY o.price_minor,o.id
            """);
        command.Parameters.AddWithValue(variants);
        await using var rows = await command.ExecuteReaderAsync();
        var offers = new List<Offer>();
        while (await rows.ReadAsync())
            offers.Add(new Offer(rows.GetGuid(0), rows.GetGuid(1), rows.GetString(2), rows.GetString(3),
                rows.GetInt32(4), rows.GetInt32(5), rows.GetInt64(6)) { OnHand = rows.GetInt32(7) });
        return offers;
    }

    public async Task<Guid> Create(CreateOffer offer)
    {
        using var command = db.CreateCommand("""
            INSERT INTO offers(variant_id,seller_id,seller,price_minor,stock)
            VALUES($1,$2,$3,$4,$5) RETURNING id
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
        await using var connection = await db.OpenConnectionAsync();
        await using var transaction = await connection.BeginTransactionAsync();
        var locked = await ReservationDb.LockOffers(connection, transaction, [id]);
        if (locked.Length == 0)
        {
            await transaction.CommitAsync();
            return false;
        }

        await using (var check = new NpgsqlCommand("SELECT seller_id,version FROM offers WHERE id=$1", connection, transaction))
        {
            check.Parameters.AddWithValue(id);
            await using var row = await check.ExecuteReaderAsync();
            if (!await row.ReadAsync() || row.GetString(0) != offer.SellerId || row.GetInt64(1) != offer.Version)
            {
                await row.CloseAsync();
                await transaction.CommitAsync();
                return false;
            }
        }

        await ReservationDb.ReclaimExpired(connection, transaction, locked);
        using var update = new NpgsqlCommand("""
            UPDATE offers SET price_minor=$1,stock=$2,version=version+1
            WHERE id=$3 AND seller_id=$4 AND version=$5 AND $2>=reserved
            """, connection, transaction);
        update.Parameters.AddWithValue(offer.Terms.PriceMinor);
        update.Parameters.AddWithValue(offer.Terms.Stock);
        update.Parameters.AddWithValue(id);
        update.Parameters.AddWithValue(offer.SellerId);
        update.Parameters.AddWithValue(offer.Version);
        var changed = await update.ExecuteNonQueryAsync() == 1;
        await transaction.CommitAsync();
        return changed;
    }
}
