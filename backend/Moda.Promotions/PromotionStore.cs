using System.Security.Cryptography;
using Npgsql;

namespace Moda.Promotions;

public sealed class PromotionStore(NpgsqlDataSource database)
{
    private const string LinkColumns = "id,offer_id,variant_id,product_slug,channel,product_page_loads,created_at,revoked_at";

    public async Task<ShareLinkView> CreateAsync(string sellerId, InventoryOffer offer, string slug, string channel,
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
                    INSERT INTO share_links(id,seller_id,offer_id,variant_id,product_slug,channel,campaign_code_hash)
                    VALUES($1,$2,$3,$4,$5,$6,$7)
                    RETURNING {LinkColumns}
                    """, connection);
                command.Parameters.AddWithValue(id);
                command.Parameters.AddWithValue(sellerId);
                command.Parameters.AddWithValue(offer.Id);
                command.Parameters.AddWithValue(offer.VariantId);
                command.Parameters.AddWithValue(slug);
                command.Parameters.AddWithValue(channel);
                command.Parameters.AddWithValue(SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(code)));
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

    public async Task<IReadOnlyList<ShareLinkView>> ReadSellerAsync(string sellerId, CancellationToken cancellationToken)
    {
        await using var connection = await database.OpenConnectionAsync(cancellationToken);
        await using var command = new NpgsqlCommand($"SELECT {LinkColumns} FROM share_links WHERE seller_id=$1 ORDER BY created_at DESC,id", connection);
        command.Parameters.AddWithValue(sellerId);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        var items = new List<ShareLinkView>();
        while (await reader.ReadAsync(cancellationToken)) items.Add(ReadLink(reader));
        return items;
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

    public async Task<Guid?> ResolveCampaignAsync(string code, Guid variantId, CancellationToken cancellationToken)
    {
        if (!IsCampaignCode(code) || variantId == Guid.Empty) return null;
        await using var connection = await database.OpenConnectionAsync(cancellationToken);
        await using var command = new NpgsqlCommand("""
            SELECT id FROM share_links
            WHERE campaign_code_hash=$1 AND variant_id=$2 AND revoked_at IS NULL
            """, connection);
        command.Parameters.AddWithValue(SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(code)));
        command.Parameters.AddWithValue(variantId);
        var value = await command.ExecuteScalarAsync(cancellationToken);
        return value is Guid campaignId ? campaignId : null;
    }

    public static bool IsCampaignCode(string? code) => code is { Length: 43 } &&
        code.All(character => char.IsAsciiLetterOrDigit(character) || character is '-' or '_');

    private static ShareLinkView ReadLink(NpgsqlDataReader reader) => new(
        reader.GetGuid(0), reader.GetGuid(1), reader.GetGuid(2), reader.GetString(3), reader.GetString(4),
        null, reader.GetInt64(5), new DateTimeOffset(DateTime.SpecifyKind(reader.GetDateTime(6), DateTimeKind.Utc)),
        reader.IsDBNull(7) ? null : new DateTimeOffset(DateTime.SpecifyKind(reader.GetDateTime(7), DateTimeKind.Utc)));
}
