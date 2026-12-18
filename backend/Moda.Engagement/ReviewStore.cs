using Npgsql;
using NpgsqlTypes;

namespace Moda.Engagement;

sealed class PostgresReviewStore(NpgsqlDataSource db) : IReviewStore
{
    private const string Columns = "id,product_id,rating,comment,status,version,created_at";
    private static ReviewView Read(NpgsqlDataReader r) =>
        new(r.GetGuid(0), r.GetGuid(1), r.GetInt32(2), r.GetString(3), r.GetString(4), r.GetInt64(5), r.GetFieldValue<DateTimeOffset>(6));
    private static void Cursor(NpgsqlCommand cmd, Guid? cursor) =>
        cmd.Parameters.Add(new NpgsqlParameter { NpgsqlDbType = NpgsqlDbType.Uuid, Value = (object?)cursor ?? DBNull.Value });

    public async Task<ReviewView?> ByOrderItem(string customer, Guid item, CancellationToken ct)
    {
        await using var cmd = db.CreateCommand($"SELECT {Columns} FROM product_reviews WHERE customer_id=$1 AND order_item_id=$2");
        cmd.Parameters.AddWithValue(customer);
        cmd.Parameters.AddWithValue(item);
        await using var r = await cmd.ExecuteReaderAsync(ct);
        return await r.ReadAsync(ct) ? Read(r) : null;
    }

    public async Task<ReviewWrite> Create(string customer, Guid item, Guid product, ReviewInput input, CancellationToken ct)
    {
        await using var cmd = db.CreateCommand($"""
            INSERT INTO product_reviews(id,customer_id,order_item_id,product_id,rating,comment,status)
            VALUES($1,$2,$3,$4,$5,$6,'pending') ON CONFLICT(order_item_id) DO NOTHING RETURNING {Columns}
            """);
        cmd.Parameters.AddWithValue(Guid.NewGuid());
        cmd.Parameters.AddWithValue(customer);
        cmd.Parameters.AddWithValue(item);
        cmd.Parameters.AddWithValue(product);
        cmd.Parameters.AddWithValue(input.Rating);
        cmd.Parameters.AddWithValue(input.Comment!);
        await using (var r = await cmd.ExecuteReaderAsync(ct))
            if (await r.ReadAsync(ct)) return new(ReviewWriteResult.Saved, Read(r));
        var existing = await ByOrderItem(customer, item, ct);
        return existing is not null && existing.ProductId == product && existing.Rating == input.Rating && existing.Comment == input.Comment
            ? new(ReviewWriteResult.Saved, existing) : new(ReviewWriteResult.Conflict);
    }

    public async Task<ReviewWrite> Edit(string customer, Guid id, ReviewInput input, CancellationToken ct)
    {
        await using var cmd = db.CreateCommand($"""
            UPDATE product_reviews SET rating=$3,comment=$4,status='pending',version=version+1,updated_at=now()
            WHERE id=$1 AND customer_id=$2 AND version=$5 RETURNING {Columns}
            """);
        cmd.Parameters.AddWithValue(id);
        cmd.Parameters.AddWithValue(customer);
        cmd.Parameters.AddWithValue(input.Rating);
        cmd.Parameters.AddWithValue(input.Comment!);
        cmd.Parameters.AddWithValue(input.Version!.Value);
        await using (var r = await cmd.ExecuteReaderAsync(ct))
            if (await r.ReadAsync(ct)) return new(ReviewWriteResult.Saved, Read(r));
        await using var exists = db.CreateCommand("SELECT EXISTS(SELECT FROM product_reviews WHERE id=$1 AND customer_id=$2)");
        exists.Parameters.AddWithValue(id);
        exists.Parameters.AddWithValue(customer);
        return new(await exists.ExecuteScalarAsync(ct) is true ? ReviewWriteResult.Conflict : ReviewWriteResult.Missing);
    }

    public async Task<bool> Delete(string customer, Guid id, CancellationToken ct)
    {
        await using var cmd = db.CreateCommand("DELETE FROM product_reviews WHERE id=$1 AND customer_id=$2");
        cmd.Parameters.AddWithValue(id);
        cmd.Parameters.AddWithValue(customer);
        return await cmd.ExecuteNonQueryAsync(ct) == 1;
    }

    public async Task<ReviewSummary> Public(Guid product, Guid? cursor, CancellationToken ct)
    {
        await using var connection = await db.OpenConnectionAsync(ct);
        await using var tx = await connection.BeginTransactionAsync(System.Data.IsolationLevel.RepeatableRead, ct);
        long count;
        decimal average;
        await using (var cmd = new NpgsqlCommand("SELECT count(*),coalesce(avg(rating),0) FROM product_reviews WHERE product_id=$1 AND status='approved'", connection, tx))
        {
            cmd.Parameters.AddWithValue(product);
            await using var r = await cmd.ExecuteReaderAsync(ct);
            await r.ReadAsync(ct);
            count = r.GetInt64(0);
            average = r.GetDecimal(1);
        }
        var items = new List<PublicReview>();
        await using (var cmd = new NpgsqlCommand("""
            SELECT id,rating,comment,created_at FROM product_reviews
            WHERE product_id=$1 AND status='approved' AND ($2::uuid IS NULL OR id>$2) ORDER BY id LIMIT 21
            """, connection, tx))
        {
            cmd.Parameters.AddWithValue(product);
            Cursor(cmd, cursor);
            await using var r = await cmd.ExecuteReaderAsync(ct);
            while (await r.ReadAsync(ct))
                items.Add(new(r.GetGuid(0), r.GetInt32(1), r.GetString(2), r.GetFieldValue<DateTimeOffset>(3)));
        }
        await tx.CommitAsync(ct);
        return new(count, average, items.Take(20).ToArray(), items.Count > 20 ? items[19].Id : null);
    }

    public async Task<ReviewPage<ReviewView>> Pending(Guid? cursor, CancellationToken ct)
    {
        await using var cmd = db.CreateCommand($"SELECT {Columns} FROM product_reviews WHERE status='pending' AND ($1::uuid IS NULL OR id>$1) ORDER BY id LIMIT 21");
        Cursor(cmd, cursor);
        var items = new List<ReviewView>();
        await using var r = await cmd.ExecuteReaderAsync(ct);
        while (await r.ReadAsync(ct)) items.Add(Read(r));
        return new(items.Take(20).ToArray(), items.Count > 20 ? items[19].Id : null);
    }

    public async Task<ReviewWrite> Decide(Guid id, ReviewDecision decision, CancellationToken ct)
    {
        await using var connection = await db.OpenConnectionAsync(ct);
        await using var tx = await connection.BeginTransactionAsync(ct);
        ReviewView? review = null;
        await using (var cmd = new NpgsqlCommand($"""
            UPDATE product_reviews SET status=$2,version=version+1,updated_at=now()
            WHERE id=$1 AND status='pending' AND version=$3 RETURNING {Columns}
            """, connection, tx))
        {
            cmd.Parameters.AddWithValue(id);
            cmd.Parameters.AddWithValue(decision.Decision);
            cmd.Parameters.AddWithValue(decision.Version);
            await using var r = await cmd.ExecuteReaderAsync(ct);
            if (await r.ReadAsync(ct)) review = Read(r);
        }
        if (review is null) return new(ReviewWriteResult.Conflict);
        await using (var audit = new NpgsqlCommand("""
            INSERT INTO review_moderation_events(id,review_id,actor_id,decision,review_version) VALUES($1,$2,$3,$4,$5)
            """, connection, tx))
        {
            audit.Parameters.AddWithValue(Guid.NewGuid());
            audit.Parameters.AddWithValue(id);
            audit.Parameters.AddWithValue(decision.ActorId);
            audit.Parameters.AddWithValue(decision.Decision);
            audit.Parameters.AddWithValue(review.Version);
            await audit.ExecuteNonQueryAsync(ct);
        }
        await tx.CommitAsync(ct);
        return new(ReviewWriteResult.Saved, review);
    }
}
