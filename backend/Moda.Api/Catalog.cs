using Npgsql;

record Variant(Guid Id, string Label);
record Product(Guid Id, string Slug, string Name, string Category, List<Variant> Variants);
record PublishProduct(string? Slug, string? Name, string? Category, string[]? Sizes);
interface ICatalog
{
    Task<List<Product>> Browse(string search);
    Task<bool> HasVariant(Guid id);
    Task<Guid> Publish(PublishProduct product);
}

sealed class PostgresCatalog(NpgsqlDataSource db) : ICatalog
{
    public async Task<List<Product>> Browse(string search)
    {
        using var command = db.CreateCommand("""
            SELECT p.id,p.slug,p.name,p.category,v.id,v.label FROM products p JOIN variants v ON v.product_id=p.id
            WHERE strpos(lower(p.name || ' ' || p.category), lower($1)) > 0
            ORDER BY p.name,p.id,v.label
            """);
        command.Parameters.AddWithValue(search);
        var products = new Dictionary<Guid, Product>();
        await using var rows = await command.ExecuteReaderAsync();
        while (await rows.ReadAsync())
        {
            var id = rows.GetGuid(0);
            if (!products.TryGetValue(id, out var product))
                products[id] = product = new(id, rows.GetString(1), rows.GetString(2), rows.GetString(3), []);
            product.Variants.Add(new(rows.GetGuid(4), rows.GetString(5)));
        }
        return products.Values.ToList();
    }

    public async Task<bool> HasVariant(Guid id)
    {
        using var command = db.CreateCommand("SELECT EXISTS(SELECT FROM variants WHERE id=$1)");
        command.Parameters.AddWithValue(id);
        return await command.ExecuteScalarAsync() is true;
    }

    public async Task<Guid> Publish(PublishProduct product)
    {
        await using var connection = await db.OpenConnectionAsync();
        await using var transaction = await connection.BeginTransactionAsync();
        using var command = new NpgsqlCommand("INSERT INTO products(slug,name,category) VALUES($1,$2,$3) RETURNING id", connection, transaction);
        command.Parameters.AddWithValue(product.Slug!);
        command.Parameters.AddWithValue(product.Name!.Trim());
        command.Parameters.AddWithValue(product.Category!.Trim());
        var id = (Guid)(await command.ExecuteScalarAsync())!;
        using var sizes = new NpgsqlCommand("INSERT INTO variants(product_id,label) SELECT $1,unnest($2::text[])", connection, transaction);
        sizes.Parameters.AddWithValue(id);
        sizes.Parameters.AddWithValue(product.Sizes!.Select(s => s.Trim()).ToArray());
        await sizes.ExecuteNonQueryAsync();
        await transaction.CommitAsync();
        return id;
    }
}
