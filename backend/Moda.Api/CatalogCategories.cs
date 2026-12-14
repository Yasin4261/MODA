using Npgsql;

static class CatalogCategories
{
    public static async Task<Guid> GetOrCreateIdAsync(NpgsqlConnection connection,
        NpgsqlTransaction transaction, string label)
    {
        if (string.IsNullOrWhiteSpace(label) || label.Trim().Length > 80)
            throw new ArgumentException("Catalog category label must contain 1 to 80 characters.", nameof(label));
        await using var command = new NpgsqlCommand("""
            INSERT INTO catalog_categories(category_key)
            SELECT lower(regexp_replace(btrim($1), '\s+', ' ', 'g'))
            ON CONFLICT(category_key) DO UPDATE SET category_key=EXCLUDED.category_key
            RETURNING id
            """, connection, transaction);
        command.Parameters.AddWithValue(label);
        return (Guid)(await command.ExecuteScalarAsync())!;
    }
}
