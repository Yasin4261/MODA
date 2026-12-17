using Npgsql;
using NpgsqlTypes;

namespace Moda.Engagement;

interface IFavoriteStore
{
    Task<Guid[]> List(string customerId, Guid? cursor, CancellationToken ct);
    Task<bool> Contains(string customerId, Guid productId, CancellationToken ct);
    Task Save(string customerId, Guid productId, CancellationToken ct);
    Task Remove(string customerId, Guid productId, CancellationToken ct);
}

sealed class PostgresFavoriteStore(NpgsqlDataSource db) : IFavoriteStore
{
    public async Task<Guid[]> List(string customerId, Guid? cursor, CancellationToken ct)
    {
        await using var command = db.CreateCommand("""
            SELECT product_id FROM customer_favorites
            WHERE customer_id=$1 AND ($2::uuid IS NULL OR product_id>$2)
            ORDER BY product_id LIMIT 101
            """);
        command.Parameters.AddWithValue(customerId);
        command.Parameters.Add(new NpgsqlParameter { NpgsqlDbType = NpgsqlDbType.Uuid, Value = (object?)cursor ?? DBNull.Value });
        var ids = new List<Guid>();
        await using var reader = await command.ExecuteReaderAsync(ct);
        while (await reader.ReadAsync(ct)) ids.Add(reader.GetGuid(0));
        return ids.ToArray();
    }

    public async Task<bool> Contains(string customerId, Guid productId, CancellationToken ct)
    {
        await using var command = db.CreateCommand("SELECT EXISTS(SELECT FROM customer_favorites WHERE customer_id=$1 AND product_id=$2)");
        command.Parameters.AddWithValue(customerId);
        command.Parameters.AddWithValue(productId);
        return await command.ExecuteScalarAsync(ct) is true;
    }

    public Task Save(string customerId, Guid productId, CancellationToken ct) => Change(customerId, productId, true, ct);
    public Task Remove(string customerId, Guid productId, CancellationToken ct) => Change(customerId, productId, false, ct);

    private async Task Change(string customerId, Guid productId, bool save, CancellationToken ct)
    {
        await using var command = db.CreateCommand(save
            ? "INSERT INTO customer_favorites(customer_id,product_id) VALUES($1,$2) ON CONFLICT DO NOTHING"
            : "DELETE FROM customer_favorites WHERE customer_id=$1 AND product_id=$2");
        command.Parameters.AddWithValue(customerId);
        command.Parameters.AddWithValue(productId);
        await command.ExecuteNonQueryAsync(ct);
    }
}
