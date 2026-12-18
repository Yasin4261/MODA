using Npgsql;

record RelatedProduct(Guid Id, string Slug, string Name, string Category, ProductImage? Image);

sealed partial class PostgresCatalog
{
    public async Task<RelatedProduct[]?> Related(Guid id, string language, CancellationToken ct)
    {
        await using var source = db.CreateCommand("""
            SELECT category_id FROM products p
            WHERE id=$1 AND status='published' AND EXISTS(SELECT FROM variants v WHERE v.product_id=p.id AND v.active)
            """);
        source.Parameters.AddWithValue(id);
        if (await source.ExecuteScalarAsync(ct) is not Guid categoryId) return null;

        await using var command = db.CreateCommand("""
            SELECT p.id,p.slug,COALESCE(t.name,fallback.name,p.name),COALESCE(t.category,fallback.category,p.category),
                image.id,image.url,image.alt_text,image.sort_order
            FROM products p
            LEFT JOIN product_translations t ON t.product_id=p.id AND t.language=$3
            LEFT JOIN product_translations fallback ON fallback.product_id=p.id AND fallback.language='tr'
            LEFT JOIN LATERAL (
                SELECT id,url,alt_text,sort_order FROM product_images
                WHERE product_id=p.id ORDER BY sort_order,id LIMIT 1
            ) image ON true
            WHERE p.category_id=$1 AND p.id<>$2 AND p.status='published'
                AND EXISTS(SELECT FROM variants v WHERE v.product_id=p.id AND v.active)
            ORDER BY p.slug COLLATE "C",p.id LIMIT 8
            """);
        command.Parameters.AddWithValue(categoryId);
        command.Parameters.AddWithValue(id);
        command.Parameters.AddWithValue(language);
        var items = new List<RelatedProduct>();
        await using var reader = await command.ExecuteReaderAsync(ct);
        while (await reader.ReadAsync(ct))
            items.Add(new(reader.GetGuid(0), reader.GetString(1), reader.GetString(2), reader.GetString(3),
                reader.IsDBNull(4) ? null : new ProductImage(reader.GetGuid(4), reader.GetString(5), reader.GetString(6), reader.GetInt32(7))));
        return items.ToArray();
    }
}
