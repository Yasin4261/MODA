using Npgsql;

record Variant(Guid Id, string Label, ProductMeasurement[]? Measurements = null);
record ProductImage(Guid Id, string Url, string AltText, int SortOrder);
record ProductImageInput(Guid? Id, string? Url, string? AltText, int SortOrder);
record Product(Guid Id, string Slug, string Name, string Category, List<Variant> Variants, List<ProductImage> Images,
    string? Color = null, string? Material = null, string? Description = null, string? MeasurementMethod = null);
record ProductTextInput(string? Name, string? Category, string? Color = null, string? Material = null,
    string? Description = null, string? MeasurementMethod = null);
record ProductText(string Name, string Category, string? Color = null, string? Material = null,
    string? Description = null, string? MeasurementMethod = null);
record PublishProduct(string? Slug, string? Name, string? Category, string[]? Sizes,
    Dictionary<string, ProductTextInput?>? Translations, ProductImageInput[]? Images, string? Reason);
record UpdateProductTranslations(Dictionary<string, ProductTextInput?>? Translations, string? Reason);
record AdminActionReason(string? Reason);
record ProductMeasurementInput(string? Key, string? LabelTr, string? LabelEn, decimal Value, string? Unit);
record ProductMeasurement(string Key, string LabelTr, string LabelEn, decimal Value, string Unit);
record DraftVariantInput(Guid? Id, string? Label, bool Active, ProductMeasurementInput[]? Measurements = null);
record DraftVariant(Guid Id, string Label, bool Active, ProductMeasurement[]? Measurements = null);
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
    Task<Guid?> PublishedProductForVariant(Guid variant, CancellationToken ct);
    Task<Dictionary<Guid, string>> PublishedSlugs(Guid[] ids);
    Task<Dictionary<Guid, FavoriteItem>> PublishedFavorites(Guid[] ids, string language);
    Task<RelatedProduct[]?> Related(Guid id, string language, CancellationToken ct);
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
            SELECT p.id,p.slug,COALESCE(t.name,fallback.name,p.name),COALESCE(t.category,fallback.category,p.category),
                COALESCE(NULLIF(t.color,''),fallback.color),COALESCE(NULLIF(t.material,''),fallback.material),
                COALESCE(NULLIF(t.description,''),fallback.description),COALESCE(NULLIF(t.measurement_method,''),fallback.measurement_method),
                v.id,v.label
            FROM products p
            LEFT JOIN product_translations t ON t.product_id=p.id AND t.language=$2
            LEFT JOIN product_translations fallback ON fallback.product_id=p.id AND fallback.language='tr'
            JOIN variants v ON v.product_id=p.id AND v.active
            WHERE p.status='published' AND ($3='' OR p.slug=$3) AND ($1='' OR EXISTS (
                SELECT FROM product_translations searchable
                WHERE searchable.product_id=p.id
                    AND strpos(lower(searchable.name || ' ' || searchable.category || ' ' || COALESCE(searchable.color,'')),lower($1))>0
            ) OR (NOT EXISTS (SELECT FROM product_translations turkish WHERE turkish.product_id=p.id AND turkish.language='tr')
                AND strpos(lower(p.name || ' ' || p.category),lower($1))>0))
            ORDER BY lower(COALESCE(t.name,fallback.name,p.name)),p.id,v.label
            """);
        command.Parameters.AddWithValue(search);
        command.Parameters.AddWithValue(language);
        command.Parameters.AddWithValue(slug);
        var products = new Dictionary<Guid, Product>();
        await using (var rows = await command.ExecuteReaderAsync())
        {
            while (await rows.ReadAsync())
            {
                var id = rows.GetGuid(0);
                if (!products.TryGetValue(id, out var product))
                    products[id] = product = new(id, rows.GetString(1), rows.GetString(2), rows.GetString(3), [], [],
                        rows.IsDBNull(4) ? null : rows.GetString(4),
                        rows.IsDBNull(5) ? null : rows.GetString(5),
                        rows.IsDBNull(6) ? null : rows.GetString(6),
                        rows.IsDBNull(7) ? null : rows.GetString(7));
                product.Variants.Add(new(rows.GetGuid(8), rows.GetString(9), []));
            }
        }
        await ReadImagesFor(products);
        await ReadMeasurementsFor(products);
        return products.Values.ToList();
    }

    private async Task ReadMeasurementsFor(Dictionary<Guid, Product> products)
    {
        if (products.Count == 0) return;
        var byVariant = new Dictionary<Guid, List<ProductMeasurement>>();
        using var command = db.CreateCommand("""
            SELECT v.product_id,m.variant_id,m.measurement_key,m.label_tr,m.label_en,m.value_cm
            FROM variant_measurements m JOIN variants v ON v.id=m.variant_id
            WHERE v.product_id=ANY($1) ORDER BY v.product_id,v.label,m.sort_order
            """);
        command.Parameters.AddWithValue(products.Keys.ToArray());
        await using (var reader = await command.ExecuteReaderAsync())
        {
            while (await reader.ReadAsync())
            {
                var variantId = reader.GetGuid(1);
                if (!byVariant.TryGetValue(variantId, out var measurements))
                    byVariant[variantId] = measurements = [];
                measurements.Add(new(reader.GetString(2), reader.GetString(3), reader.GetString(4), reader.GetDecimal(5), "cm"));
            }
        }
        foreach (var product in products.Values)
        for (var index = 0; index < product.Variants.Count; index++)
        {
            var variant = product.Variants[index];
            product.Variants[index] = variant with { Measurements = byVariant.GetValueOrDefault(variant.Id, []).ToArray() };
        }
    }

    public async Task<Dictionary<Guid, FavoriteItem>> PublishedFavorites(Guid[] ids, string language)
    {
        if (ids.Length == 0) return [];
        await using var command = db.CreateCommand("""
            SELECT p.id,p.slug,COALESCE(t.name,fallback.name,p.name)
            FROM products p
            LEFT JOIN product_translations t ON t.product_id=p.id AND t.language=$2
            LEFT JOIN product_translations fallback ON fallback.product_id=p.id AND fallback.language='tr'
            WHERE p.id=ANY($1) AND p.status='published'
            """);
        command.Parameters.AddWithValue(ids);
        command.Parameters.AddWithValue(language);
        var result = new Dictionary<Guid, FavoriteItem>();
        await using var reader = await command.ExecuteReaderAsync();
        while (await reader.ReadAsync())
        {
            var id = reader.GetGuid(0);
            result.Add(id, new FavoriteItem(id, reader.GetString(1), reader.GetString(2)));
        }
        return result;
    }

    public async Task<Dictionary<Guid, string>> PublishedSlugs(Guid[] ids)
    {
        if (ids.Length == 0) return [];
        await using var command = db.CreateCommand("SELECT id,slug FROM products WHERE id=ANY($1) AND status='published'");
        command.Parameters.AddWithValue(ids);
        var result = new Dictionary<Guid, string>();
        await using var reader = await command.ExecuteReaderAsync();
        while (await reader.ReadAsync()) result.Add(reader.GetGuid(0), reader.GetString(1));
        return result;
    }

    public async Task<Guid?> PublishedProductForVariant(Guid variant, CancellationToken ct)
    {
        await using var command = db.CreateCommand("""
            SELECT p.id FROM variants v JOIN products p ON p.id=v.product_id
            WHERE v.id=$1 AND p.status='published'
            """);
        command.Parameters.AddWithValue(variant);
        return await command.ExecuteScalarAsync(ct) is Guid id ? id : null;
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
        var fallback = CatalogRules.FallbackText(product);
        var categoryId = await CatalogCategories.GetOrCreateIdAsync(connection, transaction, fallback.Category);
        using var command = new NpgsqlCommand("INSERT INTO products(slug,name,category,status,category_id) VALUES($1,$2,$3,'published',$4) RETURNING id", connection, transaction);
        command.Parameters.AddWithValue(product.Slug!);
        command.Parameters.AddWithValue(fallback.Name);
        command.Parameters.AddWithValue(fallback.Category);
        command.Parameters.AddWithValue(categoryId);
        var id = (Guid)(await command.ExecuteScalarAsync())!;
        if (product.Translations is not null)
        {
            foreach (var (language, text) in product.Translations)
            {
                using var translation = new NpgsqlCommand("""
                    INSERT INTO product_translations(product_id,language,name,category,color,material,description,measurement_method)
                    VALUES($1,$2,$3,$4,$5,$6,$7,$8)
                    """, connection, transaction);
                translation.Parameters.AddWithValue(id);
                translation.Parameters.AddWithValue(language);
                translation.Parameters.AddWithValue(text!.Name!.Trim());
                translation.Parameters.AddWithValue(text.Category!.Trim());
                translation.Parameters.AddWithValue(OptionalTextParameter(text.Color));
                translation.Parameters.AddWithValue(OptionalTextParameter(text.Material));
                translation.Parameters.AddWithValue(OptionalTextParameter(text.Description));
                translation.Parameters.AddWithValue(OptionalTextParameter(text.MeasurementMethod));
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

        if (translations.TryGetValue("tr", out var turkish) && turkish is not null)
        {
            var categoryId = await CatalogCategories.GetOrCreateIdAsync(connection, transaction, turkish.Category!);
            using var updateCategory = new NpgsqlCommand("UPDATE products SET category_id=$1 WHERE id=$2", connection, transaction);
            updateCategory.Parameters.AddWithValue(categoryId);
            updateCategory.Parameters.AddWithValue(id);
            await updateCategory.ExecuteNonQueryAsync();
        }

        foreach (var (language, text) in translations)
        {
            using var command = new NpgsqlCommand("""
                INSERT INTO product_translations(product_id,language,name,category,color,material,description,measurement_method)
                VALUES($1,$2,$3,$4,$5,$6,$7,$8)
                ON CONFLICT(product_id,language) DO UPDATE SET name=EXCLUDED.name,category=EXCLUDED.category,
                    color=COALESCE(EXCLUDED.color,product_translations.color),
                    material=COALESCE(EXCLUDED.material,product_translations.material),
                    description=COALESCE(EXCLUDED.description,product_translations.description),
                    measurement_method=COALESCE(EXCLUDED.measurement_method,product_translations.measurement_method)
                """, connection, transaction);
            command.Parameters.AddWithValue(id);
            command.Parameters.AddWithValue(language);
            command.Parameters.AddWithValue(text!.Name!.Trim());
            command.Parameters.AddWithValue(text.Category!.Trim());
            command.Parameters.AddWithValue(OptionalTextParameter(text.Color));
            command.Parameters.AddWithValue(OptionalTextParameter(text.Material));
            command.Parameters.AddWithValue(OptionalTextParameter(text.Description));
            command.Parameters.AddWithValue(OptionalTextParameter(text.MeasurementMethod));
            await command.ExecuteNonQueryAsync();
        }
        await AppendAdminAudit(connection, transaction, audit with { TargetType = "product", TargetId = id.ToString("D") });
        await transaction.CommitAsync();
        return true;
    }

    private static object OptionalTextParameter(string? value) =>
        string.IsNullOrWhiteSpace(value) ? DBNull.Value : value.Trim();
}

record CatalogTargetRequest(Guid[]? VariantIds);
record CatalogShareTarget(Guid VariantId, Guid ProductId, string ProductSlug, Guid CategoryId, string CategoryName, string VariantLabel);
record CatalogTargetResponse(CatalogShareTarget[] Items);

static class CatalogShareTargets
{
    public static async Task<IResult> Read(CatalogTargetRequest input, NpgsqlDataSource database,
        CancellationToken cancellationToken)
    {
        if (input.VariantIds is not { Length: > 0 and <= 100 } || input.VariantIds.Any(id => id == Guid.Empty))
            return Results.BadRequest(new { code = "invalid_variant_ids" });
        await using var command = database.CreateCommand("""
            SELECT v.id,p.id,p.slug,p.category_id,COALESCE(t.category,p.category),v.label
            FROM variants v JOIN products p ON p.id=v.product_id
            LEFT JOIN product_translations t ON t.product_id=p.id AND t.language='tr'
            WHERE v.id=ANY($1) AND v.active AND p.status='published'
            ORDER BY v.id
            """);
        command.Parameters.AddWithValue(input.VariantIds);
        var items = new List<CatalogShareTarget>();
        await using var rows = await command.ExecuteReaderAsync(cancellationToken);
        while (await rows.ReadAsync(cancellationToken))
            items.Add(new(rows.GetGuid(0), rows.GetGuid(1), rows.GetString(2), rows.GetGuid(3), rows.GetString(4), rows.GetString(5)));
        return Results.Ok(new CatalogTargetResponse(items.ToArray()));
    }
}
