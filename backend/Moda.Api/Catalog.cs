using Npgsql;

record Variant(Guid Id, string Label);
record ProductImage(Guid Id, string Url, string AltText, int SortOrder);
record ProductImageInput(Guid? Id, string? Url, string? AltText, int SortOrder);
record Product(Guid Id, string Slug, string Name, string Category, List<Variant> Variants, List<ProductImage> Images);
record ProductTextInput(string? Name, string? Category);
record ProductText(string Name, string Category);
record PublishProduct(string? Slug, string? Name, string? Category, string[]? Sizes,
    Dictionary<string, ProductTextInput?>? Translations, ProductImageInput[]? Images, string? Reason);
record UpdateProductTranslations(Dictionary<string, ProductTextInput?>? Translations, string? Reason);
record AdminActionReason(string? Reason);
record DraftVariantInput(Guid? Id, string? Label, bool Active);
record DraftVariant(Guid Id, string Label, bool Active);
record ProductDraftInput(string? Slug, Dictionary<string, ProductTextInput?>? Translations,
    DraftVariantInput[]? Variants, ProductImageInput[]? Images, string? Reason);
record ProductDraftContent(string Slug, Dictionary<string, ProductText> Translations,
    DraftVariant[] Variants, ProductImage[] Images);
record AdminProduct(Guid Id, string Status, ProductDraftContent? Published, ProductDraftContent? Draft);
record DraftPreview(bool Exists, Product? Product);
enum ProductDraftSaveResult { ProductMissing, InvalidReference, Saved }
enum ProductDraftPublishResult { ProductMissing, DraftMissing, Published }
record AdminAuditContext(string ActorUserId, string Permission, string Action, string TargetType,
    string? TargetId, string ScopeType, string? ScopeId, string? Reason, string Outcome, string CorrelationId);
record AdminAuditCursor(DateTimeOffset OccurredAt, Guid EventId, string? FilterHash = null);
record AdminAuditQuery(string? ActorUserId = null, string? Action = null, string? TargetType = null,
    string? TargetId = null, string? Outcome = null, string? CorrelationId = null,
    DateTimeOffset? From = null, DateTimeOffset? Until = null, int Limit = 50,
    AdminAuditCursor? Before = null, Guid[]? AllowedProductIds = null);
record AdminAuditEvent(Guid EventId, DateTimeOffset OccurredAt, string ActorUserId, string Permission,
    string Action, string TargetType, string? TargetId, string ScopeType, string? ScopeId,
    string? Reason, string Outcome, string CorrelationId);
record AdminAuditPage(List<AdminAuditEvent> Items, AdminAuditCursor? NextCursor);
interface ICatalog
{
    Task<List<Product>> Browse(string search, string language);
    Task<Product?> BySlug(string slug, string language);
    Task<bool> HasVariant(Guid id);
    Task<Guid> Publish(PublishProduct product, AdminAuditContext audit);
    Task<List<AdminProduct>> AdminProducts(AdminAuditContext audit, Guid[]? allowedProductIds = null);
    Task<bool> UpdateTranslations(Guid id, Dictionary<string, ProductTextInput?> translations, AdminAuditContext audit);
    Task<Guid> CreateDraft(ProductDraftInput draft, AdminAuditContext audit);
    Task<ProductDraftSaveResult> SaveDraft(Guid id, ProductDraftInput draft, AdminAuditContext audit);
    Task<DraftPreview> PreviewDraft(Guid id, string language, AdminAuditContext audit);
    Task<ProductDraftPublishResult> PublishDraft(Guid id, AdminAuditContext audit);
    Task<bool> Archive(Guid id, AdminAuditContext audit);
    Task<AdminAuditPage> QueryAdminAudit(AdminAuditQuery query, AdminAuditContext audit);
    Task RecordAdminAudit(AdminAuditContext audit);
}

sealed partial class PostgresCatalog(NpgsqlDataSource db) : ICatalog
{
    public Task<List<Product>> Browse(string search, string language) => QueryProducts(search, language, "");

    public async Task<Product?> BySlug(string slug, string language) =>
        (await QueryProducts("", language, slug)).SingleOrDefault();

    private async Task<List<Product>> QueryProducts(string search, string language, string slug)
    {
        using var command = db.CreateCommand("""
            SELECT p.id,p.slug,COALESCE(t.name,fallback.name,p.name),COALESCE(t.category,fallback.category,p.category),v.id,v.label
            FROM products p
            LEFT JOIN product_translations t ON t.product_id=p.id AND t.language=$2
            LEFT JOIN product_translations fallback ON fallback.product_id=p.id AND fallback.language='tr'
            JOIN variants v ON v.product_id=p.id AND v.active
            WHERE p.status='published' AND ($3='' OR p.slug=$3) AND ($1='' OR EXISTS (
                SELECT FROM product_translations searchable
                WHERE searchable.product_id=p.id
                    AND strpos(lower(searchable.name || ' ' || searchable.category),lower($1))>0
            ) OR (NOT EXISTS (SELECT FROM product_translations turkish WHERE turkish.product_id=p.id AND turkish.language='tr')
                AND strpos(lower(p.name || ' ' || p.category),lower($1))>0))
            ORDER BY lower(COALESCE(t.name,fallback.name,p.name)),p.id,v.label
            """);
        command.Parameters.AddWithValue(search);
        command.Parameters.AddWithValue(language);
        command.Parameters.AddWithValue(slug);
        var products = new Dictionary<Guid, Product>();
        await using var rows = await command.ExecuteReaderAsync();
        while (await rows.ReadAsync())
        {
            var id = rows.GetGuid(0);
            if (!products.TryGetValue(id, out var product))
                products[id] = product = new(id, rows.GetString(1), rows.GetString(2), rows.GetString(3), [], []);
            product.Variants.Add(new(rows.GetGuid(4), rows.GetString(5)));
        }
        await ReadImagesFor(products);
        return products.Values.ToList();
    }

    public async Task<bool> HasVariant(Guid id)
    {
        using var command = db.CreateCommand("SELECT EXISTS(SELECT FROM variants v JOIN products p ON p.id=v.product_id WHERE v.id=$1 AND v.active AND p.status='published')");
        command.Parameters.AddWithValue(id);
        return await command.ExecuteScalarAsync() is true;
    }

    public async Task<Guid> Publish(PublishProduct product, AdminAuditContext audit)
    {
        await using var connection = await db.OpenConnectionAsync();
        await using var transaction = await connection.BeginTransactionAsync();
        using var command = new NpgsqlCommand("INSERT INTO products(slug,name,category,status) VALUES($1,$2,$3,'published') RETURNING id", connection, transaction);
        command.Parameters.AddWithValue(product.Slug!);
        var fallback = CatalogRules.FallbackText(product);
        command.Parameters.AddWithValue(fallback.Name);
        command.Parameters.AddWithValue(fallback.Category);
        var id = (Guid)(await command.ExecuteScalarAsync())!;
        if (product.Translations is not null)
        {
            foreach (var (language, text) in product.Translations)
            {
                using var translation = new NpgsqlCommand("""
                    INSERT INTO product_translations(product_id,language,name,category) VALUES($1,$2,$3,$4)
                    """, connection, transaction);
                translation.Parameters.AddWithValue(id);
                translation.Parameters.AddWithValue(language);
                translation.Parameters.AddWithValue(text!.Name!.Trim());
                translation.Parameters.AddWithValue(text.Category!.Trim());
                await translation.ExecuteNonQueryAsync();
            }
        }
        using var sizes = new NpgsqlCommand("INSERT INTO variants(product_id,label) SELECT $1,unnest($2::text[])", connection, transaction);
        sizes.Parameters.AddWithValue(id);
        sizes.Parameters.AddWithValue(product.Sizes!.Select(s => s.Trim()).ToArray());
        await sizes.ExecuteNonQueryAsync();
        await InsertImages(connection, transaction, id, (product.Images ?? []).Select(NormalizeImage).ToArray());
        await AppendAdminAudit(connection, transaction, audit with { TargetType = "product", TargetId = id.ToString("D") });
        await transaction.CommitAsync();
        return id;
    }

    public async Task<bool> UpdateTranslations(Guid id, Dictionary<string, ProductTextInput?> translations, AdminAuditContext audit)
    {
        await using var connection = await db.OpenConnectionAsync();
        await using var transaction = await connection.BeginTransactionAsync();
        using var exists = new NpgsqlCommand("SELECT EXISTS(SELECT FROM products WHERE id=$1)", connection, transaction);
        exists.Parameters.AddWithValue(id);
        if (await exists.ExecuteScalarAsync() is not true) return false;

        foreach (var (language, text) in translations)
        {
            using var command = new NpgsqlCommand("""
                INSERT INTO product_translations(product_id,language,name,category) VALUES($1,$2,$3,$4)
                ON CONFLICT(product_id,language) DO UPDATE SET name=EXCLUDED.name,category=EXCLUDED.category
                """, connection, transaction);
            command.Parameters.AddWithValue(id);
            command.Parameters.AddWithValue(language);
            command.Parameters.AddWithValue(text!.Name!.Trim());
            command.Parameters.AddWithValue(text.Category!.Trim());
            await command.ExecuteNonQueryAsync();
        }
        await AppendAdminAudit(connection, transaction, audit with { TargetType = "product", TargetId = id.ToString("D") });
        await transaction.CommitAsync();
        return true;
    }
}
