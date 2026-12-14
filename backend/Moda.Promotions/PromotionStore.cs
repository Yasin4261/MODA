using System.Security.Cryptography;
using Npgsql;

namespace Moda.Promotions;

public sealed class PromotionStore(NpgsqlDataSource database)
{
    private const int SellerShareLinkPageSize = 100;
    private const int MaximumFitVariantsPerCampaign = 50;
    private const string LinkColumns = "id,offer_id,variant_id,product_slug,channel,product_page_loads,created_at,revoked_at,category_id,category_name";

    public async Task<ShareLinkView> CreateAsync(string sellerId, InventoryOffer offer, Guid productId, string slug, Guid categoryId,
        string categoryName, string channel,
        CancellationToken cancellationToken)
    {
        for (var attempt = 0; attempt < 3; attempt++)
        {
            var id = Guid.NewGuid();
            var code = Convert.ToBase64String(RandomNumberGenerator.GetBytes(32))
                .TrimEnd('=').Replace('+', '-').Replace('/', '_');
            try
            {
                await using var connection = await database.OpenConnectionAsync(cancellationToken);
                await using var command = new NpgsqlCommand($"""
                    INSERT INTO share_links(id,seller_id,offer_id,variant_id,product_id,product_slug,channel,campaign_code_hash,category_id,category_name)
                    VALUES($1,$2,$3,$4,$5,$6,$7,$8,$9,$10)
                    RETURNING {LinkColumns}
                    """, connection);
                command.Parameters.AddWithValue(id);
                command.Parameters.AddWithValue(sellerId);
                command.Parameters.AddWithValue(offer.Id);
                command.Parameters.AddWithValue(offer.VariantId);
                command.Parameters.AddWithValue(productId);
                command.Parameters.AddWithValue(slug);
                command.Parameters.AddWithValue(channel);
                command.Parameters.AddWithValue(SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(code)));
                command.Parameters.AddWithValue(categoryId);
                command.Parameters.AddWithValue(categoryName);
                await using var reader = await command.ExecuteReaderAsync(cancellationToken);
                if (!await reader.ReadAsync(cancellationToken)) throw new InvalidOperationException("Share link insert returned no row.");
                return ReadLink(reader) with { Code = code };
            }
            catch (PostgresException exception) when (exception.SqlState == "23505" && attempt < 2)
            {
                // The 256-bit random code is regenerated if the unique index ever reports a collision.
            }
        }
        throw new InvalidOperationException("A unique share code could not be allocated.");
    }

    public async Task<(IReadOnlyList<ShareLinkView> Items, bool HasMore, string? NextCursor)> ReadSellerAsync(
        string sellerId, string? cursorToken, CancellationToken cancellationToken)
    {
        if (!TryDecodeCursor(cursorToken, out var cursorCreatedAt, out var cursorId))
            throw new InvalidOperationException("The seller share-link cursor is invalid.");
        await using var connection = await database.OpenConnectionAsync(cancellationToken);
        var query = cursorToken is null
            ? $"SELECT {LinkColumns} FROM share_links WHERE seller_id=$1 ORDER BY created_at DESC,id DESC LIMIT $2"
            : $"SELECT {LinkColumns} FROM share_links WHERE seller_id=$1 AND (created_at,id)<($2,$3) ORDER BY created_at DESC,id DESC LIMIT $4";
        await using var command = new NpgsqlCommand(query, connection);
        command.Parameters.AddWithValue(sellerId);
        if (cursorToken is null) command.Parameters.AddWithValue(SellerShareLinkPageSize + 1);
        else
        {
            command.Parameters.AddWithValue(cursorCreatedAt);
            command.Parameters.AddWithValue(cursorId);
            command.Parameters.AddWithValue(SellerShareLinkPageSize + 1);
        }
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        var items = new List<ShareLinkView>();
        while (await reader.ReadAsync(cancellationToken)) items.Add(ReadLink(reader));
        var hasMore = items.Count > SellerShareLinkPageSize;
        if (hasMore) items.RemoveAt(items.Count - 1);
        var nextCursor = hasMore && items.Count > 0 ? EncodeCursor(items[^1]) : null;
        return (items, hasMore, nextCursor);
    }

    public async Task<bool> RevokeAsync(string sellerId, Guid id, CancellationToken cancellationToken)
    {
        await using var connection = await database.OpenConnectionAsync(cancellationToken);
        await using var command = new NpgsqlCommand("""
            UPDATE share_links SET revoked_at=COALESCE(revoked_at,clock_timestamp())
            WHERE id=$1 AND seller_id=$2
            """, connection);
        command.Parameters.AddWithValue(id);
        command.Parameters.AddWithValue(sellerId);
        return await command.ExecuteNonQueryAsync(cancellationToken) == 1;
    }

    public async Task<bool> RecordPageLoadAsync(string code, string slug, Guid variantId, CancellationToken cancellationToken)
    {
        if (!IsCampaignCode(code) || string.IsNullOrWhiteSpace(slug) || slug.Length > 120 || variantId == Guid.Empty) return false;
        await using var connection = await database.OpenConnectionAsync(cancellationToken);
        await using var command = new NpgsqlCommand("""
            UPDATE share_links SET product_page_loads=product_page_loads+1
            WHERE campaign_code_hash=$1 AND product_slug=$2 AND variant_id=$3 AND revoked_at IS NULL
            """, connection);
        command.Parameters.AddWithValue(SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(code)));
        command.Parameters.AddWithValue(slug);
        command.Parameters.AddWithValue(variantId);
        return await command.ExecuteNonQueryAsync(cancellationToken) == 1;
    }

    public async Task<CampaignInteractionTarget?> ReadInteractionTargetAsync(string code, string slug,
        Guid linkVariantId, CancellationToken cancellationToken)
    {
        if (!IsCampaignCode(code) || string.IsNullOrWhiteSpace(slug) || slug.Length > 120 || linkVariantId == Guid.Empty)
            return null;
        await using var connection = await database.OpenConnectionAsync(cancellationToken);
        await using var command = new NpgsqlCommand("""
            SELECT id,seller_id,offer_id,product_slug FROM share_links
            WHERE campaign_code_hash=$1 AND product_slug=$2 AND variant_id=$3 AND revoked_at IS NULL
            """, connection);
        command.Parameters.AddWithValue(SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(code)));
        command.Parameters.AddWithValue(slug);
        command.Parameters.AddWithValue(linkVariantId);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        return await reader.ReadAsync(cancellationToken)
            ? new CampaignInteractionTarget(reader.GetGuid(0), reader.GetString(1), reader.GetGuid(2),
                reader.GetString(3))
            : null;
    }

    public async Task<bool> RecordInteractionAsync(Guid campaignId, string kind,
        Guid selectedVariantId, string selectedVariantLabel,
        CancellationToken cancellationToken)
    {
        if (campaignId == Guid.Empty || selectedVariantId == Guid.Empty ||
            string.IsNullOrWhiteSpace(selectedVariantLabel) || selectedVariantLabel.Length > 240 ||
            kind is not ("size-selection" or "measurement-guide-open")) return false;
        await using var connection = await database.OpenConnectionAsync(cancellationToken);
        var column = kind == "size-selection" ? "size_selection_count" : "measurement_guide_open_count";
        await using var update = new NpgsqlCommand($"""
            INSERT INTO campaign_fit_aggregates(campaign_id,selected_variant_id,selected_variant_label,{column})
            SELECT id,$2,$3,1 FROM share_links WHERE id=$1 AND revoked_at IS NULL
            ON CONFLICT(campaign_id,selected_variant_id) DO UPDATE SET
                {column}=campaign_fit_aggregates.{column}+1
            RETURNING campaign_id
            """, connection);
        update.Parameters.AddWithValue(campaignId);
        update.Parameters.AddWithValue(selectedVariantId);
        update.Parameters.AddWithValue(selectedVariantLabel);
        return await update.ExecuteScalarAsync(cancellationToken) is Guid;
    }

    public async Task<IReadOnlyDictionary<Guid, CampaignFitVariantReport>> ReadFitCountsAsync(
        Guid[] campaignIds, CancellationToken cancellationToken)
    {
        var result = new Dictionary<Guid, List<CampaignFitVariantCount>>();
        var omitted = new Dictionary<Guid, int>();
        if (campaignIds.Length == 0) return new Dictionary<Guid, CampaignFitVariantReport>();
        await using var connection = await database.OpenConnectionAsync(cancellationToken);
        await using var command = new NpgsqlCommand("""
            WITH ranked AS (
                SELECT campaign_id,selected_variant_id,selected_variant_label,size_selection_count,measurement_guide_open_count,
                    row_number() OVER (PARTITION BY campaign_id ORDER BY selected_variant_label,selected_variant_id) AS position,
                    count(*) OVER (PARTITION BY campaign_id)::integer AS total
                FROM campaign_fit_aggregates WHERE campaign_id=ANY($1)
            )
            SELECT campaign_id,selected_variant_id,selected_variant_label,size_selection_count,measurement_guide_open_count,total
            FROM ranked WHERE position<=$2 ORDER BY campaign_id,selected_variant_label,selected_variant_id
            """, connection);
        command.Parameters.AddWithValue(campaignIds);
        command.Parameters.AddWithValue(MaximumFitVariantsPerCampaign);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            var campaignId = reader.GetGuid(0);
            if (!result.TryGetValue(campaignId, out var counts)) result[campaignId] = counts = [];
            omitted[campaignId] = Math.Max(0, reader.GetInt32(5) - MaximumFitVariantsPerCampaign);
            counts.Add(new CampaignFitVariantCount(reader.GetGuid(1), reader.GetString(2),
                reader.GetInt64(3), reader.GetInt64(4)));
        }
        return result.ToDictionary(pair => pair.Key, pair => new CampaignFitVariantReport(pair.Value, omitted.GetValueOrDefault(pair.Key)));
    }

    public async Task<CampaignAttributionTarget?> ResolveCampaignAsync(string code, Guid variantId, Guid productId, string productSlug,
        CancellationToken cancellationToken)
    {
        if (!IsCampaignCode(code) || variantId == Guid.Empty || productId == Guid.Empty || string.IsNullOrWhiteSpace(productSlug)) return null;
        await using var connection = await database.OpenConnectionAsync(cancellationToken);
        await using var command = new NpgsqlCommand("""
            SELECT id,seller_id,offer_id FROM share_links
            WHERE campaign_code_hash=$1 AND revoked_at IS NULL
              AND (variant_id=$2 OR product_id=$3 OR (product_id IS NULL AND product_slug=$4))
            """, connection);
        command.Parameters.AddWithValue(SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(code)));
        command.Parameters.AddWithValue(variantId);
        command.Parameters.AddWithValue(productId);
        command.Parameters.AddWithValue(productSlug);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        return await reader.ReadAsync(cancellationToken)
            ? new CampaignAttributionTarget(reader.GetGuid(0), reader.GetString(1), reader.GetGuid(2))
            : null;
    }

    public static bool IsValidCursor(string? cursor) => TryDecodeCursor(cursor, out _, out _);

    private static string EncodeCursor(ShareLinkView item)
    {
        var payload = item.CreatedAt.UtcDateTime.Ticks.ToString(System.Globalization.CultureInfo.InvariantCulture) + ":" +
            item.Id.ToString("N");
        return Convert.ToBase64String(System.Text.Encoding.UTF8.GetBytes(payload)).TrimEnd('=').Replace('+', '-').Replace('/', '_');
    }

    private static bool TryDecodeCursor(string? value, out DateTimeOffset createdAt, out Guid id)
    {
        createdAt = default;
        id = Guid.Empty;
        if (value is null) return true;
        if (value.Length is 0 or > 128 || value.Any(character => !(char.IsAsciiLetterOrDigit(character) || character is '-' or '_')))
            return false;
        try
        {
            var encoded = value.Replace('-', '+').Replace('_', '/');
            encoded += (encoded.Length % 4) switch { 2 => "==", 3 => "=", 0 => "", _ => "!" };
            var parts = System.Text.Encoding.UTF8.GetString(Convert.FromBase64String(encoded)).Split(':');
            if (parts.Length != 2 || !long.TryParse(parts[0], System.Globalization.NumberStyles.None,
                    System.Globalization.CultureInfo.InvariantCulture, out var ticks) ||
                !Guid.TryParseExact(parts[1], "N", out id)) return false;
            createdAt = new DateTimeOffset(ticks, TimeSpan.Zero);
            return true;
        }
        catch (Exception exception) when (exception is FormatException or ArgumentOutOfRangeException)
        {
            return false;
        }
    }

    public static bool IsCampaignCode(string? code) => code is { Length: 43 } &&
        code.All(character => char.IsAsciiLetterOrDigit(character) || character is '-' or '_');

    private static ShareLinkView ReadLink(NpgsqlDataReader reader) => new(
        reader.GetGuid(0), reader.GetGuid(1), reader.GetGuid(2), reader.GetString(3), reader.GetString(4),
        null, reader.GetInt64(5), new DateTimeOffset(DateTime.SpecifyKind(reader.GetDateTime(6), DateTimeKind.Utc)),
        reader.IsDBNull(7) ? null : new DateTimeOffset(DateTime.SpecifyKind(reader.GetDateTime(7), DateTimeKind.Utc)),
        CategoryId: reader.IsDBNull(8) ? null : reader.GetGuid(8), CategoryName: reader.IsDBNull(9) ? null : reader.GetString(9));
}

public sealed record CampaignInteractionTarget(Guid Id, string SellerId, Guid OfferId, string ProductSlug);
public sealed record CampaignAttributionTarget(Guid Id, string SellerId, Guid OfferId);
