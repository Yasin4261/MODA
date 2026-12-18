using System.Data;
using System.Diagnostics;
using System.Security.Cryptography;
using System.Text.Json;
using Npgsql;
using NpgsqlTypes;

namespace Moda.Checkout;

public sealed class PostgresCheckoutStore(NpgsqlDataSource database)
{
    private const int MaximumPurchasedBoutiquesPerCampaign = 100;
    private const int MaximumCartLines = 100;

    public async Task<CartSnapshot> GetCartAsync(string customerId, CancellationToken cancellationToken)
    {
        await using var connection = await database.OpenConnectionAsync(cancellationToken);
        await EnsureCartAsync(connection, null, customerId, cancellationToken);
        using var command = new NpgsqlCommand("""
            SELECT c.id,c.version,c.locked_order_id,c.campaign_id,c.campaign_capture_closed,i.id,i.offer_id,i.quantity,i.version
            FROM carts c
            LEFT JOIN cart_items i ON i.cart_id=c.id
            WHERE c.customer_id=$1 AND c.is_active
            ORDER BY i.id
            """, connection);
        command.Parameters.AddWithValue(customerId);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        if (!await reader.ReadAsync(cancellationToken))
            throw new InvalidOperationException("The active cart could not be created.");

        var cartId = reader.GetGuid(0);
        var version = reader.GetInt64(1);
        Guid? lockedOrderId = reader.IsDBNull(2) ? null : reader.GetGuid(2);
        Guid? campaignId = reader.IsDBNull(3) ? null : reader.GetGuid(3);
        var campaignCaptureClosed = reader.GetBoolean(4);
        var lines = new List<CartLineRow>();
        do
        {
            if (reader.IsDBNull(5)) continue;
            lines.Add(new CartLineRow(reader.GetGuid(5), reader.GetGuid(6), reader.GetInt32(7), reader.GetInt64(8)));
        } while (await reader.ReadAsync(cancellationToken));
        return new CartSnapshot(cartId, version, lockedOrderId, campaignId, campaignCaptureClosed, lines);
    }

    public async Task SetCartItemAsync(string customerId, Guid offerId, int quantity, Guid? campaignId,
        CancellationToken cancellationToken)
    {
        if (offerId == Guid.Empty) throw new CheckoutFailure(400, "invalid_offer_id", "An offer ID is required.");
        if (quantity < 1) throw new CheckoutFailure(400, "invalid_quantity", "Quantity must be a positive integer.");

        await using var connection = await database.OpenConnectionAsync(cancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken);
        await EnsureCartAsync(connection, transaction, customerId, cancellationToken);
        var cart = await LockActiveCartAsync(connection, transaction, customerId, cancellationToken);
        if (cart.LockedOrderId is not null)
            throw new CheckoutFailure(409, "cart_locked", "The cart is being reserved for an order.");

        var exists = await ItemExistsAsync(connection, transaction, cart.Id, offerId, cancellationToken);
        if (!exists && await CountCartItemsAsync(connection, transaction, cart.Id, cancellationToken) >= MaximumCartLines)
            throw new CheckoutFailure(409, "cart_item_limit", $"A cart can contain at most {MaximumCartLines} offers.");

        await using (var upsert = new NpgsqlCommand("""
            INSERT INTO cart_items(id,cart_id,offer_id,quantity)
            VALUES($1,$2,$3,$4)
            ON CONFLICT (cart_id,offer_id) DO UPDATE
              SET quantity=EXCLUDED.quantity,version=cart_items.version+1,updated_at=clock_timestamp()
            """, connection, transaction))
        {
            upsert.Parameters.AddWithValue(Guid.NewGuid());
            upsert.Parameters.AddWithValue(cart.Id);
            upsert.Parameters.AddWithValue(offerId);
            upsert.Parameters.AddWithValue(quantity);
            await upsert.ExecuteNonQueryAsync(cancellationToken);
        }
        await using (var bump = new NpgsqlCommand("""
            UPDATE carts SET
                campaign_id=CASE WHEN campaign_capture_closed THEN campaign_id ELSE COALESCE(campaign_id,$2) END,
                campaign_capture_closed=true,version=version+1,updated_at=clock_timestamp()
            WHERE id=$1
            """, connection, transaction))
        {
            bump.Parameters.AddWithValue(cart.Id);
            bump.Parameters.AddWithValue(campaignId is Guid capturedCampaign ? capturedCampaign : DBNull.Value);
            await bump.ExecuteNonQueryAsync(cancellationToken);
        }
        if (!cart.CampaignCaptureClosed && cart.CampaignId is null && campaignId is Guid newlyCapturedCampaign)
            await IncrementCampaignMetricAsync(connection, transaction, newlyCapturedCampaign, "successful_cart_adds", cancellationToken);
        await transaction.CommitAsync(cancellationToken);
    }

    public async Task RemoveCartItemAsync(string customerId, Guid offerId, CancellationToken cancellationToken)
    {
        if (offerId == Guid.Empty) throw new CheckoutFailure(400, "invalid_offer_id", "An offer ID is required.");
        await using var connection = await database.OpenConnectionAsync(cancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken);
        await EnsureCartAsync(connection, transaction, customerId, cancellationToken);
        var cart = await LockActiveCartAsync(connection, transaction, customerId, cancellationToken);
        if (cart.LockedOrderId is not null)
            throw new CheckoutFailure(409, "cart_locked", "The cart is being reserved for an order.");

        await using var delete = new NpgsqlCommand("DELETE FROM cart_items WHERE cart_id=$1 AND offer_id=$2", connection, transaction);
        delete.Parameters.AddWithValue(cart.Id);
        delete.Parameters.AddWithValue(offerId);
        if (await delete.ExecuteNonQueryAsync(cancellationToken) > 0)
        {
            var empty = await CountCartItemsAsync(connection, transaction, cart.Id, cancellationToken) == 0;
            await using var bump = new NpgsqlCommand(empty
                ? "UPDATE carts SET campaign_id=NULL,campaign_capture_closed=false,version=version+1,updated_at=clock_timestamp() WHERE id=$1"
                : "UPDATE carts SET version=version+1,updated_at=clock_timestamp() WHERE id=$1", connection, transaction);
            bump.Parameters.AddWithValue(cart.Id);
            await bump.ExecuteNonQueryAsync(cancellationToken);
        }
        await transaction.CommitAsync(cancellationToken);
    }

    public async Task<QuoteCreated> CreateQuoteAsync(QuoteToCreate input, CancellationToken cancellationToken)
    {
        if (input.Lines.Count == 0) throw new CheckoutFailure(409, "cart_empty", "Add an offer before requesting a quote.");
        await using var connection = await database.OpenConnectionAsync(cancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken);
        await using (var keyLock = new NpgsqlCommand("SELECT pg_advisory_xact_lock(hashtextextended($1, 0))", connection, transaction))
        {
            keyLock.Parameters.AddWithValue($"quote\n{input.CustomerId}\n{input.IdempotencyKey}");
            await keyLock.ExecuteNonQueryAsync(cancellationToken);
        }
        var replay = await ReadQuoteByIdempotencyKeyAsync(connection, transaction, input.CustomerId,
            input.IdempotencyKey, input.RequestFingerprint, cancellationToken);
        if (replay is not null)
        {
            await transaction.CommitAsync(cancellationToken);
            return replay;
        }
        var cart = await LockActiveCartAsync(connection, transaction, input.CustomerId, cancellationToken);
        if (cart.Id != input.CartId || cart.LockedOrderId is not null)
            throw new CheckoutFailure(409, cart.LockedOrderId is null ? "cart_changed" : "cart_locked", "The cart changed while the quote was prepared.");
        if (cart.Version != input.CartVersion)
            throw new CheckoutFailure(409, "cart_changed", "The cart changed while the quote was prepared.");

        DateTimeOffset issuedAt;
        DateTimeOffset expiresAt;
        await using (var insert = new NpgsqlCommand("""
            INSERT INTO checkout_quotes
                (id,customer_id,cart_id,cart_version,currency,merchandise_subtotal_minor,delivery_subtotal_minor,
                 payable_total_minor,test_delivery_fee_minor,synthetic_pricing,delivery_address_id,delivery_address_version,delivery_recipient,
                 delivery_phone,delivery_country_code,delivery_city,delivery_district,delivery_neighborhood,
                 delivery_postal_code,delivery_address_line1,delivery_address_line2,delivery_instructions,issued_at,expires_at,campaign_id,
                 idempotency_key,request_fingerprint)
            VALUES($1,$2,$3,$4,'TRY',$5,$6,$7,$8,$9,$10,$11,$12,$13,$14,$15,$16,$17,$18,$19,$20,$21,
                clock_timestamp(),clock_timestamp()+make_interval(secs=>$22),$23,$24,$25)
            RETURNING issued_at,expires_at
            """, connection, transaction))
        {
            insert.Parameters.AddWithValue(input.Id);
            insert.Parameters.AddWithValue(input.CustomerId);
            insert.Parameters.AddWithValue(input.CartId);
            insert.Parameters.AddWithValue(input.CartVersion);
            insert.Parameters.AddWithValue(input.MerchandiseSubtotalMinor);
            insert.Parameters.AddWithValue(input.DeliverySubtotalMinor);
            insert.Parameters.AddWithValue(input.PayableTotalMinor);
            insert.Parameters.AddWithValue(input.TestDeliveryFeeMinor);
            insert.Parameters.AddWithValue(input.SyntheticPricing);
            insert.Parameters.AddWithValue(input.DeliveryAddress.AddressId);
            insert.Parameters.AddWithValue(input.DeliveryAddress.AddressVersion);
            insert.Parameters.AddWithValue(input.DeliveryAddress.Recipient);
            insert.Parameters.AddWithValue(input.DeliveryAddress.Phone);
            insert.Parameters.AddWithValue(input.DeliveryAddress.CountryCode);
            insert.Parameters.AddWithValue(input.DeliveryAddress.City);
            insert.Parameters.AddWithValue(input.DeliveryAddress.District);
            insert.Parameters.AddWithValue(input.DeliveryAddress.Neighborhood);
            insert.Parameters.AddWithValue(input.DeliveryAddress.PostalCode is { Length: > 0 }
                ? input.DeliveryAddress.PostalCode : DBNull.Value);
            insert.Parameters.AddWithValue(input.DeliveryAddress.AddressLine1);
            insert.Parameters.AddWithValue(input.DeliveryAddress.AddressLine2 is { Length: > 0 }
                ? input.DeliveryAddress.AddressLine2 : DBNull.Value);
            insert.Parameters.AddWithValue(input.DeliveryAddress.DeliveryInstructions is { Length: > 0 }
                ? input.DeliveryAddress.DeliveryInstructions : DBNull.Value);
            insert.Parameters.AddWithValue(input.TtlSeconds);
            insert.Parameters.AddWithValue(cart.CampaignId is Guid capturedCampaign ? capturedCampaign : DBNull.Value);
            insert.Parameters.AddWithValue(input.IdempotencyKey);
            insert.Parameters.AddWithValue(input.RequestFingerprint);
            await using var reader = await insert.ExecuteReaderAsync(cancellationToken);
            if (!await reader.ReadAsync(cancellationToken)) throw new InvalidOperationException("Quote insert returned no timestamp.");
            issuedAt = ReadInstant(reader, 0);
            expiresAt = ReadInstant(reader, 1);
        }

        foreach (var line in input.Lines)
        {
            await using var insertLine = new NpgsqlCommand("""
                INSERT INTO checkout_quote_lines
                    (id,quote_id,offer_id,variant_id,seller_id,seller_name,product_name,variant_label,quantity,unit_price_minor,currency,line_subtotal_minor)
                VALUES($1,$2,$3,$4,$5,$6,$7,$8,$9,$10,$11,$12)
                """, connection, transaction);
            insertLine.Parameters.AddWithValue(Guid.NewGuid());
            insertLine.Parameters.AddWithValue(input.Id);
            insertLine.Parameters.AddWithValue(line.OfferId);
            insertLine.Parameters.AddWithValue(line.VariantId);
            insertLine.Parameters.AddWithValue(line.SellerId);
            insertLine.Parameters.AddWithValue(line.SellerName);
            insertLine.Parameters.AddWithValue(line.ProductName);
            insertLine.Parameters.AddWithValue(line.VariantLabel);
            insertLine.Parameters.AddWithValue(line.Quantity);
            insertLine.Parameters.AddWithValue(line.UnitPriceMinor);
            insertLine.Parameters.AddWithValue(line.Currency);
            insertLine.Parameters.AddWithValue(line.LineSubtotalMinor);
            await insertLine.ExecuteNonQueryAsync(cancellationToken);
        }
        if (cart.CampaignId is Guid attributedCampaign)
            await IncrementCampaignMetricAsync(connection, transaction, attributedCampaign, "quotes_created", cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        return new QuoteCreated(input.Id, input.CartVersion, issuedAt, expiresAt, input.MerchandiseSubtotalMinor,
            input.DeliverySubtotalMinor, input.PayableTotalMinor, input.DeliveryAddress,
            input.TestDeliveryFeeMinor, input.SyntheticPricing, input.Lines);
    }

    public async Task<QuoteCreated?> ReadQuoteByIdempotencyKeyAsync(string customerId, string idempotencyKey,
        string requestFingerprint, CancellationToken cancellationToken)
    {
        await using var connection = await database.OpenConnectionAsync(cancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(IsolationLevel.RepeatableRead, cancellationToken);
        var quote = await ReadQuoteByIdempotencyKeyAsync(connection, transaction, customerId, idempotencyKey,
            requestFingerprint, cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        return quote;
    }

    private static async Task<QuoteCreated?> ReadQuoteByIdempotencyKeyAsync(NpgsqlConnection connection,
        NpgsqlTransaction transaction, string customerId, string idempotencyKey, string requestFingerprint,
        CancellationToken cancellationToken)
    {
        Guid quoteId;
        string storedFingerprint;
        await using (var readKey = new NpgsqlCommand("""
            SELECT id,request_fingerprint FROM checkout_quotes WHERE customer_id=$1 AND idempotency_key=$2
            """, connection, transaction))
        {
            readKey.Parameters.AddWithValue(customerId);
            readKey.Parameters.AddWithValue(idempotencyKey);
            await using var reader = await readKey.ExecuteReaderAsync(cancellationToken);
            if (!await reader.ReadAsync(cancellationToken)) return null;
            quoteId = reader.GetGuid(0);
            storedFingerprint = reader.GetString(1);
        }
        if (!string.Equals(storedFingerprint, requestFingerprint, StringComparison.Ordinal))
            throw new CheckoutFailure(409, "idempotency_key_reused", "This idempotency key was already used for a different quote request.");
        var header = await ReadQuoteForOrderAsync(connection, transaction, customerId, quoteId, cancellationToken);
        if (header is null || header.Value.DeliveryAddress is null)
            throw new InvalidOperationException("A quote idempotency record references an incomplete quote.");
        var lines = await ReadQuoteLinesAsync(connection, transaction, quoteId, cancellationToken);
        return new QuoteCreated(header.Value.Id, header.Value.CartVersion, header.Value.IssuedAt,
            header.Value.ExpiresAt, header.Value.SubtotalMinor, header.Value.DeliverySubtotalMinor,
            header.Value.PayableTotalMinor, header.Value.DeliveryAddress, header.Value.TestDeliveryFeeMinor,
            header.Value.SyntheticPricing, lines);
    }

    public async Task RecordCampaignPaymentAttemptStartedAsync(Guid orderId, Guid attemptId,
        CancellationToken cancellationToken)
    {
        if (orderId == Guid.Empty || attemptId == Guid.Empty) return;
        await using var connection = await database.OpenConnectionAsync(cancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken);
        Guid? campaignId;
        await using (var read = new NpgsqlCommand("SELECT campaign_id FROM checkout_orders WHERE id=$1", connection, transaction))
        {
            read.Parameters.AddWithValue(orderId);
            var value = await read.ExecuteScalarAsync(cancellationToken);
            campaignId = value is Guid id ? id : null;
        }
        if (campaignId is not Guid attributedCampaign)
        {
            await transaction.CommitAsync(cancellationToken);
            return;
        }
        var hash = SHA256.HashData(attemptId.ToByteArray());
        await using var insert = new NpgsqlCommand("""
            INSERT INTO checkout_campaign_payment_receipts(attempt_hash,campaign_id,outcome)
            VALUES($1,$2,'started') ON CONFLICT(attempt_hash) DO NOTHING RETURNING attempt_hash
            """, connection, transaction);
        insert.Parameters.AddWithValue(hash);
        insert.Parameters.AddWithValue(attributedCampaign);
        if (await insert.ExecuteScalarAsync(cancellationToken) is not null)
            await IncrementCampaignMetricAsync(connection, transaction, attributedCampaign,
                "payment_attempts_started", cancellationToken);
        await transaction.CommitAsync(cancellationToken);
    }

    public async Task RecordCampaignPaymentOutcomeAsync(Guid orderId, Guid attemptId, string outcome,
        CancellationToken cancellationToken)
    {
        if (orderId == Guid.Empty || attemptId == Guid.Empty || outcome is not ("failed" or "captured")) return;
        await using var connection = await database.OpenConnectionAsync(cancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken);
        Guid? campaignId;
        await using (var read = new NpgsqlCommand("SELECT campaign_id FROM checkout_orders WHERE id=$1", connection, transaction))
        {
            read.Parameters.AddWithValue(orderId);
            var value = await read.ExecuteScalarAsync(cancellationToken);
            campaignId = value is Guid id ? id : null;
        }
        if (campaignId is Guid attributedCampaign)
            await RecordPaymentOutcomeInTransactionAsync(connection, transaction, attributedCampaign,
                attemptId, outcome, cancellationToken);
        await transaction.CommitAsync(cancellationToken);
    }

    private static async Task RecordPaymentOutcomeInTransactionAsync(NpgsqlConnection connection,
        NpgsqlTransaction transaction, Guid campaignId, Guid attemptId, string outcome,
        CancellationToken cancellationToken)
    {
        var hash = SHA256.HashData(attemptId.ToByteArray());
        await using (var insertReceipt = new NpgsqlCommand("""
            INSERT INTO checkout_campaign_payment_receipts(attempt_hash,campaign_id,outcome)
            VALUES($1,$2,$3) ON CONFLICT(attempt_hash) DO NOTHING RETURNING attempt_hash
            """, connection, transaction))
        {
            insertReceipt.Parameters.AddWithValue(hash);
            insertReceipt.Parameters.AddWithValue(campaignId);
            insertReceipt.Parameters.AddWithValue(outcome);
            if (await insertReceipt.ExecuteScalarAsync(cancellationToken) is not null)
            {
                // A terminal payment callback can race the post-create receipt write.
                // Its first arrival proves that one attempt started, so persist both
                // aggregate facts in the same transaction. A later start/replay sees
                // the terminal receipt and cannot count this attempt again.
                await IncrementCampaignMetricAsync(connection, transaction, campaignId,
                    "payment_attempts_started", cancellationToken);
                await IncrementCampaignMetricAsync(connection, transaction, campaignId,
                    outcome == "failed" ? "payment_attempts_failed" : "payment_attempts_captured", cancellationToken);
                return;
            }
        }

        await using var updateReceipt = new NpgsqlCommand("""
            UPDATE checkout_campaign_payment_receipts SET outcome=$1,updated_at=clock_timestamp()
            WHERE attempt_hash=$2 AND campaign_id=$3 AND outcome='started'
            RETURNING attempt_hash
            """, connection, transaction);
        updateReceipt.Parameters.AddWithValue(outcome);
        updateReceipt.Parameters.AddWithValue(hash);
        updateReceipt.Parameters.AddWithValue(campaignId);
        if (await updateReceipt.ExecuteScalarAsync(cancellationToken) is not null)
            await IncrementCampaignMetricAsync(connection, transaction, campaignId,
                outcome == "failed" ? "payment_attempts_failed" : "payment_attempts_captured", cancellationToken);
    }

    private static async Task IncrementCampaignMetricAsync(NpgsqlConnection connection, NpgsqlTransaction transaction,
        Guid campaignId, string column, CancellationToken cancellationToken)
    {
        if (column is not ("successful_cart_adds" or "quotes_created" or "payment_attempts_started" or
            "payment_attempts_failed" or "payment_attempts_captured"))
            throw new ArgumentOutOfRangeException(nameof(column));
        await using var command = new NpgsqlCommand($"""
            INSERT INTO checkout_campaign_aggregates(campaign_id,{column}) VALUES($1,1)
            ON CONFLICT(campaign_id) DO UPDATE SET {column}=checkout_campaign_aggregates.{column}+1,
                updated_at=clock_timestamp()
            """, connection, transaction);
        command.Parameters.AddWithValue(campaignId);
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    public async Task<OrderIdempotencyResult?> GetOrderForIdempotencyKeyAsync(string customerId,
        string idempotencyKey, CancellationToken cancellationToken)
    {
        await using var connection = await database.OpenConnectionAsync(cancellationToken);
        await using var command = new NpgsqlCommand(
            "SELECT id,request_fingerprint FROM checkout_orders WHERE customer_id=$1 AND idempotency_key=$2", connection);
        command.Parameters.AddWithValue(customerId);
        command.Parameters.AddWithValue(idempotencyKey);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        return await reader.ReadAsync(cancellationToken)
            ? new OrderIdempotencyResult(reader.GetGuid(0), reader.GetString(1)) : null;
    }

    public async Task<QuoteShippingSnapshot?> GetQuoteShippingSnapshotAsync(string customerId,
        Guid quoteId, CancellationToken cancellationToken)
    {
        await using var connection = await database.OpenConnectionAsync(cancellationToken);
        await using var command = new NpgsqlCommand("""
            SELECT delivery_address_id,delivery_address_version,test_delivery_fee_minor
            FROM checkout_quotes WHERE id=$1 AND customer_id=$2
            """, connection);
        command.Parameters.AddWithValue(quoteId);
        command.Parameters.AddWithValue(customerId);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        return await reader.ReadAsync(cancellationToken) && !reader.IsDBNull(0) && !reader.IsDBNull(1)
            ? new QuoteShippingSnapshot(reader.GetGuid(0), reader.GetInt64(1), reader.GetInt64(2))
            : null;
    }

    public async Task<IReadOnlyList<CampaignConversionCount>> ReadConfirmedCampaignConversionsAsync(
        Guid[] campaignIds, CancellationToken cancellationToken)
    {
        if (campaignIds.Length == 0) return [];
        await using var connection = await database.OpenConnectionAsync(cancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(IsolationLevel.RepeatableRead, cancellationToken);
        var totals = new Dictionary<Guid, long>();
        var metrics = new Dictionary<Guid, CampaignInteractionMetrics>();
        await using (var command = new NpgsqlCommand("""
            SELECT campaign_id,count(*)::bigint
            FROM checkout_orders
            WHERE campaign_id=ANY($1) AND status='confirmed' AND paid_at IS NOT NULL
            GROUP BY campaign_id
            ORDER BY campaign_id
            """, connection, transaction))
        {
            command.Parameters.AddWithValue(campaignIds);
            await using var reader = await command.ExecuteReaderAsync(cancellationToken);
            while (await reader.ReadAsync(cancellationToken)) totals.Add(reader.GetGuid(0), reader.GetInt64(1));
        }

        await using (var command = new NpgsqlCommand("""
            SELECT campaign_id,successful_cart_adds,quotes_created,payment_attempts_started,
                payment_attempts_failed,payment_attempts_captured
            FROM checkout_campaign_aggregates WHERE campaign_id=ANY($1)
            """, connection, transaction))
        {
            command.Parameters.AddWithValue(campaignIds);
            await using var reader = await command.ExecuteReaderAsync(cancellationToken);
            while (await reader.ReadAsync(cancellationToken))
                metrics[reader.GetGuid(0)] = new CampaignInteractionMetrics(reader.GetInt64(1), reader.GetInt64(2),
                    reader.GetInt64(3), reader.GetInt64(4), reader.GetInt64(5));
        }

        var purchasedBoutiques = new Dictionary<Guid, List<CampaignPurchasedBoutiqueCount>>();
        var purchasedBoutiquesOmitted = new Dictionary<Guid, int>();
        await using (var command = new NpgsqlCommand("""
            WITH boutique_totals AS (
                SELECT co.campaign_id,so.seller_id,min(so.seller_name) AS seller_name,
                    count(DISTINCT co.id)::bigint AS confirmed_orders
                FROM checkout_orders co
                JOIN seller_orders so ON so.order_id=co.id
                WHERE co.campaign_id=ANY($1) AND co.status='confirmed' AND co.paid_at IS NOT NULL
                  AND so.status='confirmed'
                GROUP BY co.campaign_id,so.seller_id
            ), ranked AS (
                SELECT campaign_id,seller_id,seller_name,confirmed_orders,
                    row_number() OVER (PARTITION BY campaign_id ORDER BY confirmed_orders DESC,seller_id) AS position,
                    count(*) OVER (PARTITION BY campaign_id)::integer AS boutique_count
                FROM boutique_totals
            )
            SELECT campaign_id,seller_id,seller_name,confirmed_orders,boutique_count
            FROM ranked WHERE position<=$2
            ORDER BY campaign_id,position
            """, connection, transaction))
        {
            command.Parameters.AddWithValue(campaignIds);
            command.Parameters.AddWithValue(MaximumPurchasedBoutiquesPerCampaign);
            await using var reader = await command.ExecuteReaderAsync(cancellationToken);
            while (await reader.ReadAsync(cancellationToken))
            {
                var campaignId = reader.GetGuid(0);
                if (!purchasedBoutiques.TryGetValue(campaignId, out var boutiques))
                    purchasedBoutiques[campaignId] = boutiques = [];
                purchasedBoutiquesOmitted[campaignId] = Math.Max(0, reader.GetInt32(4) - MaximumPurchasedBoutiquesPerCampaign);
                boutiques.Add(new CampaignPurchasedBoutiqueCount(reader.GetString(1), reader.GetString(2), reader.GetInt64(3)));
            }
        }
        var result = campaignIds.Select(campaignId =>
        {
            var value = metrics.GetValueOrDefault(campaignId) ?? new CampaignInteractionMetrics(0, 0, 0, 0, 0);
            return new CampaignConversionCount(campaignId, totals.GetValueOrDefault(campaignId),
                value.SuccessfulCartAdds, value.QuotesCreated, value.PaymentAttemptsStarted,
                value.PaymentAttemptsFailed, value.PaymentAttemptsCaptured,
                purchasedBoutiques.GetValueOrDefault(campaignId, []),
                purchasedBoutiquesOmitted.GetValueOrDefault(campaignId),
                purchasedBoutiquesOmitted.GetValueOrDefault(campaignId) > 0);
        }).ToArray();
        await transaction.CommitAsync(cancellationToken);
        return result;
    }

    public async Task<OrderAccepted> CreateOrderAsync(
        string customerId, string idempotencyKey, string fingerprint, Guid quoteId, bool isSynthetic,
        CancellationToken cancellationToken)
    {
        await using var connection = await database.OpenConnectionAsync(cancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken);

        var existing = await FindOrderByKeyAsync(connection, transaction, customerId, idempotencyKey, cancellationToken);
        if (existing is not null)
        {
            if (!string.Equals(existing.Value.Fingerprint, fingerprint, StringComparison.Ordinal))
                throw new CheckoutFailure(409, "idempotency_key_reused", "This idempotency key was already used for a different request.");
            await transaction.CommitAsync(cancellationToken);
            var replay = await GetOrderAsync(customerId, existing.Value.OrderId, cancellationToken)
                ?? throw new InvalidOperationException("The order for a valid idempotency key is missing.");
            return new OrderAccepted(replay, true);
        }

        var quote = await ReadQuoteForOrderAsync(connection, transaction, customerId, quoteId, cancellationToken);
        if (quote is null) throw new CheckoutFailure(404, "quote_not_found", "The quote does not exist.");

        var cart = await LockCartByIdAsync(connection, transaction, quote.Value.CartId, cancellationToken);
        // A concurrent request using the same key may have committed while this request
        // waited on the cart row. Check again before treating the cart as locked.
        existing = await FindOrderByKeyAsync(connection, transaction, customerId, idempotencyKey, cancellationToken);
        if (existing is not null)
        {
            if (!string.Equals(existing.Value.Fingerprint, fingerprint, StringComparison.Ordinal))
                throw new CheckoutFailure(409, "idempotency_key_reused", "This idempotency key was already used for a different request.");
            await transaction.CommitAsync(cancellationToken);
            var replay = await GetOrderAsync(customerId, existing.Value.OrderId, cancellationToken)
                ?? throw new InvalidOperationException("The order for a valid idempotency key is missing.");
            return new OrderAccepted(replay, true);
        }

        if (quote.Value.Expired)
            throw new CheckoutFailure(409, "quote_expired", "The quote has expired. Request a new quote.");
        if (cart.CustomerId != customerId || !cart.IsActive)
            throw new CheckoutFailure(409, "cart_changed", "The cart is no longer active.");
        if (cart.LockedOrderId is not null)
            throw new CheckoutFailure(409, "cart_locked", "The cart is being reserved for another order.");
        if (cart.Version != quote.Value.CartVersion)
            throw new CheckoutFailure(409, "cart_changed", "The cart changed after this quote was issued.");

        var priorOrder = await FindOrderByQuoteAsync(connection, transaction, quoteId, cancellationToken);
        if (priorOrder is not null)
            throw new CheckoutFailure(409, "quote_already_used", "This quote has already been used for an order.");

        var lines = await ReadQuoteLinesAsync(connection, transaction, quoteId, cancellationToken);
        if (lines.Count == 0) throw new CheckoutFailure(409, "quote_empty", "The quote contains no order lines.");
        var expectedDeliverySubtotal = checked(quote.Value.TestDeliveryFeeMinor * lines.Select(line => line.SellerId)
            .Distinct(StringComparer.Ordinal).Count());
        if (expectedDeliverySubtotal != quote.Value.DeliverySubtotalMinor ||
            checked(quote.Value.SubtotalMinor + expectedDeliverySubtotal) != quote.Value.PayableTotalMinor ||
            quote.Value.AddressId == Guid.Empty || quote.Value.AddressVersion <= 0)
            throw new CheckoutFailure(409, "quote_changed", "The quote contains an incomplete delivery snapshot.");
        var orderId = Guid.NewGuid();
        await using (var insert = new NpgsqlCommand("""
            INSERT INTO checkout_orders
                (id,customer_id,idempotency_key,request_fingerprint,quote_id,cart_id,cart_version,status,currency,
                 merchandise_subtotal_minor,delivery_subtotal_minor,payable_total_minor,synthetic_pricing,is_synthetic,delivery_address_id,
                 delivery_address_version,delivery_recipient,delivery_phone,delivery_country_code,delivery_city,
                 delivery_district,delivery_neighborhood,delivery_postal_code,delivery_address_line1,delivery_address_line2,
                 delivery_instructions,campaign_id)
            VALUES($1,$2,$3,$4,$5,$6,$7,'reservation_pending','TRY',$8,$9,$10,$11,$12,$13,$14,$15,$16,$17,$18,$19,$20,$21,$22,$23,$24,$25)
            """, connection, transaction))
        {
            insert.Parameters.AddWithValue(orderId);
            insert.Parameters.AddWithValue(customerId);
            insert.Parameters.AddWithValue(idempotencyKey);
            insert.Parameters.AddWithValue(fingerprint);
            insert.Parameters.AddWithValue(quoteId);
            insert.Parameters.AddWithValue(cart.Id);
            insert.Parameters.AddWithValue(quote.Value.CartVersion);
            insert.Parameters.AddWithValue(quote.Value.SubtotalMinor);
            insert.Parameters.AddWithValue(quote.Value.DeliverySubtotalMinor);
            insert.Parameters.AddWithValue(quote.Value.PayableTotalMinor);
            insert.Parameters.AddWithValue(quote.Value.SyntheticPricing);
            insert.Parameters.AddWithValue(isSynthetic);
            insert.Parameters.AddWithValue(quote.Value.AddressId);
            insert.Parameters.AddWithValue(quote.Value.AddressVersion);
            insert.Parameters.AddWithValue(quote.Value.Recipient!);
            insert.Parameters.AddWithValue(quote.Value.Phone!);
            insert.Parameters.AddWithValue(quote.Value.CountryCode!);
            insert.Parameters.AddWithValue(quote.Value.City!);
            insert.Parameters.AddWithValue(quote.Value.District!);
            insert.Parameters.AddWithValue(quote.Value.Neighborhood!);
            insert.Parameters.AddWithValue(quote.Value.PostalCode is { Length: > 0 } ? quote.Value.PostalCode : DBNull.Value);
            insert.Parameters.AddWithValue(quote.Value.AddressLine1!);
            insert.Parameters.AddWithValue(quote.Value.AddressLine2 is { Length: > 0 } ? quote.Value.AddressLine2 : DBNull.Value);
            insert.Parameters.AddWithValue(quote.Value.DeliveryInstructions is { Length: > 0 } ? quote.Value.DeliveryInstructions : DBNull.Value);
            insert.Parameters.AddWithValue(quote.Value.CampaignId is Guid attributedCampaign ? attributedCampaign : DBNull.Value);
            await insert.ExecuteNonQueryAsync(cancellationToken);
        }

        var reservationLines = new List<ReservationLineRequest>(lines.Count);
        foreach (var sellerGroup in lines.GroupBy(x => x.SellerId, StringComparer.Ordinal).OrderBy(group => group.Key, StringComparer.Ordinal))
        {
            var sellerName = sellerGroup.First().SellerName;
            if (sellerGroup.Any(line => !string.Equals(line.SellerName, sellerName, StringComparison.Ordinal)))
                throw new InvalidOperationException("A seller snapshot changed between quote lines.");
            var sellerSubtotal = sellerGroup.Aggregate(0L, (total, line) => checked(total + line.LineSubtotalMinor));
            var sellerDeliveryFee = quote.Value.TestDeliveryFeeMinor;
            var sellerOrderId = Guid.NewGuid();
            await using (var insertSellerOrder = new NpgsqlCommand("""
                INSERT INTO seller_orders(id,order_id,seller_id,seller_name,status,merchandise_subtotal_minor,delivery_fee_minor)
                VALUES($1,$2,$3,$4,'reservation_pending',$5,$6)
                """, connection, transaction))
            {
                insertSellerOrder.Parameters.AddWithValue(sellerOrderId);
                insertSellerOrder.Parameters.AddWithValue(orderId);
                insertSellerOrder.Parameters.AddWithValue(sellerGroup.Key);
                insertSellerOrder.Parameters.AddWithValue(sellerName);
                insertSellerOrder.Parameters.AddWithValue(sellerSubtotal);
                insertSellerOrder.Parameters.AddWithValue(sellerDeliveryFee);
                await insertSellerOrder.ExecuteNonQueryAsync(cancellationToken);
            }

            foreach (var line in sellerGroup.OrderBy(line => line.OfferId))
            {
                var orderItemId = Guid.NewGuid();
                await using var insertItem = new NpgsqlCommand("""
                    INSERT INTO checkout_order_items
                        (id,seller_order_id,offer_id,variant_id,product_name,variant_label,quantity,unit_price_minor,currency,line_subtotal_minor)
                    VALUES($1,$2,$3,$4,$5,$6,$7,$8,$9,$10)
                    """, connection, transaction);
                insertItem.Parameters.AddWithValue(orderItemId);
                insertItem.Parameters.AddWithValue(sellerOrderId);
                insertItem.Parameters.AddWithValue(line.OfferId);
                insertItem.Parameters.AddWithValue(line.VariantId);
                insertItem.Parameters.AddWithValue(line.ProductName);
                insertItem.Parameters.AddWithValue(line.VariantLabel);
                insertItem.Parameters.AddWithValue(line.Quantity);
                insertItem.Parameters.AddWithValue(line.UnitPriceMinor);
                insertItem.Parameters.AddWithValue(line.Currency);
                insertItem.Parameters.AddWithValue(line.LineSubtotalMinor);
                await insertItem.ExecuteNonQueryAsync(cancellationToken);
                reservationLines.Add(new ReservationLineRequest(orderItemId, line.OfferId, line.Quantity, line.UnitPriceMinor, line.Currency));
            }
        }

        var command = new ReservationCommand(orderId, reservationLines.OrderBy(line => line.OfferId).ToArray());
        var traceParent = Activity.Current is { IdFormat: ActivityIdFormat.W3C } currentActivity
            ? currentActivity.Id
            : null;
        if (traceParent is not null && !ActivityContext.TryParse(traceParent, null, out _))
            traceParent = null;

        await using (var insertCommand = new NpgsqlCommand(
            "INSERT INTO reservation_commands(order_id,command,traceparent) VALUES($1,$2::jsonb,$3)",
            connection, transaction))
        {
            insertCommand.Parameters.AddWithValue(orderId);
            insertCommand.Parameters.AddWithValue(JsonSerializer.Serialize(command, CheckoutSerialization.Web));
            insertCommand.Parameters.AddWithValue((object?)traceParent ?? DBNull.Value);
            await insertCommand.ExecuteNonQueryAsync(cancellationToken);
        }

        await using (var lockCart = new NpgsqlCommand("""
            UPDATE carts SET locked_order_id=$1,updated_at=clock_timestamp()
            WHERE id=$2 AND locked_order_id IS NULL AND version=$3
            """, connection, transaction))
        {
            lockCart.Parameters.AddWithValue(orderId);
            lockCart.Parameters.AddWithValue(cart.Id);
            lockCart.Parameters.AddWithValue(quote.Value.CartVersion);
            if (await lockCart.ExecuteNonQueryAsync(cancellationToken) != 1)
                throw new CheckoutFailure(409, "cart_changed", "The cart changed while the order was created.");
        }
        await using (var expiryCheck = new NpgsqlCommand(
            "SELECT expires_at>clock_timestamp() FROM checkout_quotes WHERE id=$1", connection, transaction))
        {
            expiryCheck.Parameters.AddWithValue(quoteId);
            if (await expiryCheck.ExecuteScalarAsync(cancellationToken) is not true)
                throw new CheckoutFailure(409, "quote_expired", "The quote expired while the order was being created.");
        }
        await transaction.CommitAsync(cancellationToken);

        var created = await GetOrderAsync(customerId, orderId, cancellationToken)
            ?? throw new InvalidOperationException("The newly created order could not be read.");
        return new OrderAccepted(created, false);
    }

    public async Task<Guid?> ReviewVariantAsync(string customerId, Guid orderItemId, CancellationToken ct)
    {
        await using var command = database.CreateCommand("""
            SELECT i.variant_id FROM checkout_order_items i
            JOIN seller_orders so ON so.id=i.seller_order_id
            JOIN checkout_orders o ON o.id=so.order_id
            WHERE i.id=$1 AND o.customer_id=$2 AND o.status='confirmed' AND o.paid_at IS NOT NULL
                AND so.status='confirmed'
            """);
        command.Parameters.AddWithValue(orderItemId);
        command.Parameters.AddWithValue(customerId);
        return await command.ExecuteScalarAsync(ct) is Guid variantId ? variantId : null;
    }

    public async Task<OrderView?> GetOrderAsync(string customerId, Guid orderId, CancellationToken cancellationToken)
    {
        await using var connection = await database.OpenConnectionAsync(cancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(IsolationLevel.RepeatableRead, cancellationToken);
        Guid id;
        string status;
        string currency;
        long subtotal;
        long deliverySubtotal;
        long payableTotal;
        bool syntheticPricing;
        DeliveryAddressSnapshot? deliveryAddress;
        DateTimeOffset? reservationExpiresAt;
        string? failureCode;
        await using (var command = new NpgsqlCommand("""
            SELECT id,status,currency,merchandise_subtotal_minor,delivery_subtotal_minor,payable_total_minor,synthetic_pricing,
                   delivery_address_id,delivery_address_version,delivery_recipient,delivery_phone,delivery_country_code,
                   delivery_city,delivery_district,delivery_neighborhood,delivery_postal_code,delivery_address_line1,
                   delivery_address_line2,delivery_instructions,reservation_expires_at,failure_code
            FROM checkout_orders WHERE id=$1 AND customer_id=$2
            """, connection, transaction))
        {
            command.Parameters.AddWithValue(orderId);
            command.Parameters.AddWithValue(customerId);
            await using var reader = await command.ExecuteReaderAsync(cancellationToken);
            if (!await reader.ReadAsync(cancellationToken))
            {
                await reader.CloseAsync();
                await transaction.CommitAsync(cancellationToken);
                return null;
            }
            id = reader.GetGuid(0);
            status = reader.GetString(1);
            currency = reader.GetString(2);
            subtotal = reader.GetInt64(3);
            deliverySubtotal = reader.GetInt64(4);
            payableTotal = reader.GetInt64(5);
            syntheticPricing = reader.GetBoolean(6);
            deliveryAddress = reader.IsDBNull(7) || reader.IsDBNull(8) ? null : new DeliveryAddressSnapshot(
                reader.GetGuid(7), reader.GetInt64(8), reader.GetString(9), reader.GetString(10), reader.GetString(11),
                reader.GetString(12), reader.GetString(13), reader.GetString(14),
                reader.IsDBNull(15) ? null : reader.GetString(15), reader.GetString(16),
                reader.IsDBNull(17) ? null : reader.GetString(17),
                reader.IsDBNull(18) ? null : reader.GetString(18));
            reservationExpiresAt = reader.IsDBNull(19) ? null : ReadInstant(reader, 19);
            failureCode = reader.IsDBNull(20) ? null : reader.GetString(20);
        }

        var sellerOrders = new List<SellerOrderBuilder>();
        await using (var command = new NpgsqlCommand("""
            SELECT so.id,so.seller_id,so.seller_name,so.status,so.merchandise_subtotal_minor,so.delivery_fee_minor,
                   i.id,i.offer_id,i.variant_id,i.product_name,i.variant_label,i.quantity,i.unit_price_minor,i.currency,i.line_subtotal_minor
            FROM seller_orders so
            LEFT JOIN checkout_order_items i ON i.seller_order_id=so.id
            WHERE so.order_id=$1
            ORDER BY so.seller_id,i.id
            """, connection, transaction))
        {
            command.Parameters.AddWithValue(orderId);
            await using var reader = await command.ExecuteReaderAsync(cancellationToken);
            var byId = new Dictionary<Guid, SellerOrderBuilder>();
            while (await reader.ReadAsync(cancellationToken))
            {
                var sellerOrderId = reader.GetGuid(0);
                if (!byId.TryGetValue(sellerOrderId, out var sellerOrder))
                {
                    sellerOrder = new SellerOrderBuilder(sellerOrderId, reader.GetString(1), reader.GetString(2),
                        reader.GetString(3), reader.GetInt64(4), reader.GetInt64(5));
                    byId.Add(sellerOrderId, sellerOrder);
                    sellerOrders.Add(sellerOrder);
                }
                if (!reader.IsDBNull(6))
                    sellerOrder.Lines.Add(new OrderLineView(reader.GetGuid(6), reader.GetGuid(7), reader.GetGuid(8),
                        reader.GetString(9), reader.GetString(10), reader.GetInt32(11), reader.GetInt64(12),
                        reader.GetString(13), reader.GetInt64(14)));
            }
        }

        await transaction.CommitAsync(cancellationToken);
        return new OrderView(id, status, currency, subtotal, deliverySubtotal, payableTotal, syntheticPricing, deliveryAddress,
            reservationExpiresAt, failureCode, sellerOrders.Select(x => new SellerOrderView(x.Id, x.SellerId,
                x.SellerName, x.Status, x.Subtotal, x.DeliveryFee, checked(x.Subtotal + x.DeliveryFee), x.Lines)).ToArray());
    }

    public async Task<CheckoutSyntheticOrderTimeline?> ReadAdminOrderTimelineAsync(Guid orderId,
        AdminOrderTimelineAuditContext audit, CancellationToken cancellationToken)
    {
        await using var connection = await database.OpenConnectionAsync(cancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(IsolationLevel.RepeatableRead, cancellationToken);
        CheckoutSyntheticOrderTimeline? timeline = null;
        await using (var order = new NpgsqlCommand("""
            SELECT id,status,currency,payable_total_minor,created_at,is_synthetic
            FROM checkout_orders
            WHERE id=$1 AND is_synthetic=true
            """, connection, transaction))
        {
            order.Parameters.AddWithValue(orderId);
            await using var reader = await order.ExecuteReaderAsync(cancellationToken);
            if (await reader.ReadAsync(cancellationToken))
                timeline = new CheckoutSyntheticOrderTimeline(reader.GetGuid(0), reader.GetString(1),
                    reader.GetString(2), reader.GetInt64(3), reader.GetFieldValue<DateTimeOffset>(4),
                    reader.GetBoolean(5), []);
        }

        if (timeline is null)
        {
            await InsertAdminOrderTimelineAuditAsync(connection, transaction, audit, "not-found", "not_found", 0,
                cancellationToken);
            await transaction.CommitAsync(cancellationToken);
            return null;
        }

        var statusEvents = new List<CheckoutOrderStatusEvent>();
        await using (var events = new NpgsqlCommand("""
            SELECT id,previous_status,status,occurred_at,is_baseline
            FROM checkout_order_status_events
            WHERE order_id=$1
            ORDER BY occurred_at,id
            """, connection, transaction))
        {
            events.Parameters.AddWithValue(orderId);
            await using var reader = await events.ExecuteReaderAsync(cancellationToken);
            while (await reader.ReadAsync(cancellationToken))
                statusEvents.Add(new CheckoutOrderStatusEvent(reader.GetInt64(0),
                    reader.IsDBNull(1) ? null : reader.GetString(1), reader.GetString(2),
                    reader.GetFieldValue<DateTimeOffset>(3), reader.GetBoolean(4)));
        }

        var result = timeline with { StatusEvents = statusEvents };
        await InsertAdminOrderTimelineAuditAsync(connection, transaction, audit, "succeeded",
            CheckoutAdminOrderTimelineApplication.SyntheticReview, statusEvents.Count, cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        return result;
    }

    public async Task RecordAdminOrderTimelineAuditAsync(AdminOrderTimelineAuditContext audit, string outcome,
        int resultCount, CancellationToken cancellationToken)
    {
        await using var connection = await database.OpenConnectionAsync(cancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken);
        await InsertAdminOrderTimelineAuditAsync(connection, transaction, audit, outcome, audit.ReasonCode,
            resultCount, cancellationToken);
        await transaction.CommitAsync(cancellationToken);
    }

    private static async Task InsertAdminOrderTimelineAuditAsync(NpgsqlConnection connection,
        NpgsqlTransaction transaction, AdminOrderTimelineAuditContext audit, string outcome, string reasonCode,
        int resultCount, CancellationToken cancellationToken)
    {
        await using var command = new NpgsqlCommand("""
            INSERT INTO checkout_admin_order_timeline_audit_events
                (id,actor_id,actor_type,permission,action,target_type,target_order_id,scope_type,scope_id,
                 case_reference,reason_code,outcome,correlation_id,result_count)
            VALUES($1,$2,$3,'orders.timeline.read','order-timeline-read','order',$4,'global','*',$5,$6,$7,$8,$9)
            """, connection, transaction);
        command.Parameters.AddWithValue(Guid.NewGuid());
        command.Parameters.AddWithValue(audit.ActorId);
        command.Parameters.AddWithValue(audit.ActorType);
        command.Parameters.AddWithValue(audit.OrderId);
        command.Parameters.AddWithValue(audit.CaseReference);
        command.Parameters.AddWithValue(reasonCode);
        command.Parameters.AddWithValue(outcome);
        command.Parameters.AddWithValue(audit.CorrelationId);
        command.Parameters.AddWithValue(resultCount);
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    public async Task<CheckoutFulfillmentOrder?> GetFulfillmentOrderAsync(Guid orderId, string? sellerId,
        CancellationToken cancellationToken)
    {
        await using var connection = await database.OpenConnectionAsync(cancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(IsolationLevel.RepeatableRead, cancellationToken);
        string customerId;
        string status;
        bool isSynthetic;
        DeliveryDestinationSnapshot? orderAddress;
        await using (var command = new NpgsqlCommand(
            """
            SELECT customer_id,status,is_synthetic,delivery_recipient,delivery_phone,delivery_country_code,delivery_city,
                   delivery_district,delivery_neighborhood,delivery_postal_code,delivery_address_line1,
                   delivery_address_line2,delivery_instructions
            FROM checkout_orders WHERE id=$1
            """, connection, transaction))
        {
            command.Parameters.AddWithValue(orderId);
            await using var reader = await command.ExecuteReaderAsync(cancellationToken);
            if (!await reader.ReadAsync(cancellationToken))
            {
                await transaction.CommitAsync(cancellationToken);
                return null;
            }
            customerId = reader.GetString(0);
            status = reader.GetString(1);
            isSynthetic = reader.GetBoolean(2);
            orderAddress = ReadDestination(reader, 3);
        }

        var sellerOrders = new List<CheckoutFulfillmentSellerOrderBuilder>();
        await using (var command = new NpgsqlCommand("""
            SELECT so.id,so.seller_id,so.seller_name,so.status,i.id,i.quantity
            FROM seller_orders so
            LEFT JOIN checkout_order_items i ON i.seller_order_id=so.id
            WHERE so.order_id=$1 AND ($2::varchar IS NULL OR so.seller_id=$2)
            ORDER BY so.seller_id,i.id
            """, connection, transaction))
        {
            command.Parameters.AddWithValue(orderId);
            command.Parameters.Add(new NpgsqlParameter
            {
                NpgsqlDbType = NpgsqlDbType.Varchar,
                Value = sellerId is null ? DBNull.Value : sellerId
            });
            await using var reader = await command.ExecuteReaderAsync(cancellationToken);
            var byId = new Dictionary<Guid, CheckoutFulfillmentSellerOrderBuilder>();
            while (await reader.ReadAsync(cancellationToken))
            {
                var sellerOrderId = reader.GetGuid(0);
                if (!byId.TryGetValue(sellerOrderId, out var sellerOrder))
                {
                    sellerOrder = new CheckoutFulfillmentSellerOrderBuilder(sellerOrderId,
                        reader.GetString(1), reader.GetString(2), reader.GetString(3), orderAddress);
                    byId.Add(sellerOrderId, sellerOrder);
                    sellerOrders.Add(sellerOrder);
                }
                if (!reader.IsDBNull(4))
                    sellerOrder.Items.Add(new CheckoutFulfillmentOrderItem(reader.GetGuid(4), reader.GetInt32(5)));
            }
        }

        await transaction.CommitAsync(cancellationToken);
        return new CheckoutFulfillmentOrder(orderId, customerId, status, isSynthetic,
            sellerOrders.Select(order => new CheckoutFulfillmentSellerOrder(order.Id, order.SellerId,
                order.SellerName, order.Status, order.DeliveryAddress, order.Items)).ToArray());
    }

    public async Task<IReadOnlyList<SellerOrderHistoryView>> GetSellerOrdersAsync(string sellerId,
        CancellationToken cancellationToken)
    {
        await using var connection = await database.OpenConnectionAsync(cancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(IsolationLevel.RepeatableRead, cancellationToken);
        await using var command = new NpgsqlCommand("""
            SELECT co.id,so.id,so.seller_id,so.seller_name,so.status,so.merchandise_subtotal_minor,
                   i.id,i.offer_id,i.variant_id,i.product_name,i.variant_label,i.quantity,i.unit_price_minor,i.currency,i.line_subtotal_minor,
                   co.delivery_recipient,co.delivery_phone,co.delivery_country_code,co.delivery_city,co.delivery_district,
                   co.delivery_neighborhood,co.delivery_postal_code,co.delivery_address_line1,co.delivery_address_line2,
                   co.delivery_instructions
            FROM seller_orders so
            JOIN checkout_orders co ON co.id=so.order_id
            LEFT JOIN checkout_order_items i ON i.seller_order_id=so.id
            WHERE so.seller_id=$1 AND co.status='confirmed' AND so.status='confirmed'
            ORDER BY co.created_at DESC,co.id,i.id
            """, connection, transaction);
        command.Parameters.AddWithValue(sellerId);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        var orders = new List<SellerOrderHistoryBuilder>();
        var bySellerOrderId = new Dictionary<Guid, SellerOrderHistoryBuilder>();
        while (await reader.ReadAsync(cancellationToken))
        {
            var sellerOrderId = reader.GetGuid(1);
            if (!bySellerOrderId.TryGetValue(sellerOrderId, out var sellerOrder))
            {
                sellerOrder = new SellerOrderHistoryBuilder(reader.GetGuid(0), sellerOrderId,
                    reader.GetString(2), reader.GetString(3), reader.GetString(4), reader.GetInt64(5),
                    ReadDestination(reader, 15));
                bySellerOrderId.Add(sellerOrderId, sellerOrder);
                orders.Add(sellerOrder);
            }
            if (!reader.IsDBNull(6))
                sellerOrder.Lines.Add(new OrderLineView(reader.GetGuid(6), reader.GetGuid(7), reader.GetGuid(8),
                    reader.GetString(9), reader.GetString(10), reader.GetInt32(11), reader.GetInt64(12),
                    reader.GetString(13), reader.GetInt64(14)));
        }
        await reader.CloseAsync();
        await transaction.CommitAsync(cancellationToken);
        return orders.Select(order => new SellerOrderHistoryView(order.OrderId, order.SellerOrderId,
            order.SellerId, order.SellerName, order.Status, order.Subtotal, order.DeliveryAddress, order.Lines)).ToArray();
    }

    public async Task<OrderView?> GetOrderByIdForPaymentAsync(Guid orderId, CancellationToken cancellationToken)
    {
        string? customerId;
        await using (var connection = await database.OpenConnectionAsync(cancellationToken))
        await using (var command = new NpgsqlCommand("SELECT customer_id FROM checkout_orders WHERE id=$1", connection))
        {
            command.Parameters.AddWithValue(orderId);
            customerId = await command.ExecuteScalarAsync(cancellationToken) as string;
        }
        return customerId is null ? null : await GetOrderAsync(customerId, orderId, cancellationToken);
    }

    public async Task ConfirmPaymentAsync(Guid orderId, Guid attemptId, string eventId, long amountMinor, string currency,
        CancellationToken cancellationToken)
    {
        if (attemptId == Guid.Empty || string.IsNullOrWhiteSpace(eventId) || eventId.Length > 160 || eventId.Any(char.IsControl))
            throw new CheckoutFailure(400, "invalid_payment_event", "A valid payment event ID is required.");

        await using var connection = await database.OpenConnectionAsync(cancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken);
        string status;
        string orderCurrency;
        long orderAmount;
        Guid? reservationId;
        Guid? campaignId;
        string? existingEvent;
        await using (var read = new NpgsqlCommand("""
            SELECT status,currency,payable_total_minor,reservation_id,payment_event_id,campaign_id
            FROM checkout_orders WHERE id=$1 FOR UPDATE
            """, connection, transaction))
        {
            read.Parameters.AddWithValue(orderId);
            await using var row = await read.ExecuteReaderAsync(cancellationToken);
            if (!await row.ReadAsync(cancellationToken))
                throw new CheckoutFailure(404, "order_not_found", "The order was not found.");
            status = row.GetString(0);
            orderCurrency = row.GetString(1);
            orderAmount = row.GetInt64(2);
            reservationId = row.IsDBNull(3) ? null : row.GetGuid(3);
            existingEvent = row.IsDBNull(4) ? null : row.GetString(4);
            campaignId = row.IsDBNull(5) ? null : row.GetGuid(5);
        }

        if (orderAmount != amountMinor || !string.Equals(orderCurrency, currency, StringComparison.Ordinal))
            throw new CheckoutFailure(409, "payment_amount_mismatch", "The captured amount does not match the stored order total.");
        if (status == "confirmed" && string.Equals(existingEvent, eventId, StringComparison.Ordinal))
        {
            await transaction.CommitAsync(cancellationToken);
            return;
        }
        if (status != "awaiting_payment" || reservationId is null)
            throw new CheckoutFailure(409, "order_not_payable", "The order is no longer awaiting payment.");

        await using (var update = new NpgsqlCommand("""
            UPDATE checkout_orders
            SET status='confirmed',payment_event_id=$1,paid_at=clock_timestamp(),updated_at=clock_timestamp()
            WHERE id=$2 AND status='awaiting_payment' AND reservation_id=$3
            """, connection, transaction))
        {
            update.Parameters.AddWithValue(eventId);
            update.Parameters.AddWithValue(orderId);
            update.Parameters.AddWithValue(reservationId.Value);
            if (await update.ExecuteNonQueryAsync(cancellationToken) != 1)
                throw new CheckoutFailure(409, "order_not_payable", "The order reservation has expired or changed.");
        }
        await using (var updateSellers = new NpgsqlCommand("UPDATE seller_orders SET status='confirmed' WHERE order_id=$1", connection, transaction))
        {
            updateSellers.Parameters.AddWithValue(orderId);
            await updateSellers.ExecuteNonQueryAsync(cancellationToken);
        }
        if (campaignId is Guid attributedCampaign)
            await RecordPaymentOutcomeInTransactionAsync(connection, transaction, attributedCampaign,
                attemptId, "captured", cancellationToken);
        await transaction.CommitAsync(cancellationToken);
    }

    public async Task<PendingReservationWork?> ClaimReservationAsync(int leaseSeconds, CancellationToken cancellationToken)
    {
        await using var connection = await database.OpenConnectionAsync(cancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken);
        Guid orderId;
        int attempts;
        ReservationCommand command;
        string? traceParent;
        await using (var claim = new NpgsqlCommand("""
            WITH candidate AS (
                SELECT order_id FROM reservation_commands
                WHERE completed_at IS NULL
                  AND next_attempt_at<=clock_timestamp()
                  AND (lease_until IS NULL OR lease_until<=clock_timestamp())
                ORDER BY next_attempt_at,created_at
                LIMIT 1 FOR UPDATE SKIP LOCKED
            )
            UPDATE reservation_commands AS queued
            SET lease_until=clock_timestamp()+make_interval(secs=>$1),attempt_count=attempt_count+1
            FROM candidate
            WHERE queued.order_id=candidate.order_id
            RETURNING queued.order_id,queued.attempt_count,queued.command::text,queued.traceparent
            """, connection, transaction))
        {
            claim.Parameters.AddWithValue(leaseSeconds);
            await using var reader = await claim.ExecuteReaderAsync(cancellationToken);
            if (!await reader.ReadAsync(cancellationToken))
            {
                await reader.CloseAsync();
                await transaction.CommitAsync(cancellationToken);
                return null;
            }
            orderId = reader.GetGuid(0);
            attempts = reader.GetInt32(1);
            command = JsonSerializer.Deserialize<ReservationCommand>(reader.GetString(2), CheckoutSerialization.Web)
                ?? throw new InvalidOperationException("Reservation outbox command is empty.");
            traceParent = reader.IsDBNull(3) ? null : reader.GetString(3);
        }

        string customerId;
        Guid cartId;
        await using (var order = new NpgsqlCommand("SELECT customer_id,cart_id FROM checkout_orders WHERE id=$1 AND status='reservation_pending'", connection, transaction))
        {
            order.Parameters.AddWithValue(orderId);
            await using var reader = await order.ExecuteReaderAsync(cancellationToken);
            if (!await reader.ReadAsync(cancellationToken))
            {
                await reader.CloseAsync();
                await MarkCommandCompleteAsync(connection, transaction, orderId, cancellationToken);
                await transaction.CommitAsync(cancellationToken);
                return null;
            }
            customerId = reader.GetString(0);
            cartId = reader.GetGuid(1);
        }
        await transaction.CommitAsync(cancellationToken);
        return new PendingReservationWork(orderId, customerId, cartId, command, attempts, traceParent);
    }

    public async Task RetryReservationAsync(Guid orderId, string errorCode, CancellationToken cancellationToken)
    {
        await using var connection = await database.OpenConnectionAsync(cancellationToken);
        await using var command = new NpgsqlCommand("""
            UPDATE reservation_commands
            SET lease_until=NULL,
                next_attempt_at=clock_timestamp()+make_interval(secs=>LEAST(120,power(2,LEAST(attempt_count,7))::integer)),
                last_error_code=$2
            WHERE order_id=$1 AND completed_at IS NULL
            """, connection);
        command.Parameters.AddWithValue(orderId);
        command.Parameters.AddWithValue(errorCode.Length > 80 ? errorCode[..80] : errorCode);
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    public async Task FailReservationAsync(Guid orderId, string failureCode, CancellationToken cancellationToken)
    {
        var stableCode = failureCode is "quote_changed" or "offer_inactive" or "insufficient_stock" or
            "invalid_reservation" or "reservation_conflict"
            ? failureCode
            : "reservation_unavailable";
        await using var connection = await database.OpenConnectionAsync(cancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken);
        var order = await LockOrderAsync(connection, transaction, orderId, cancellationToken);
        if (order is null || order.Value.Status != "reservation_pending")
        {
            await MarkCommandCompleteAsync(connection, transaction, orderId, cancellationToken);
            await transaction.CommitAsync(cancellationToken);
            return;
        }
        await using (var update = new NpgsqlCommand("""
            UPDATE checkout_orders
            SET status='reservation_failed',failure_code=$2,updated_at=clock_timestamp()
            WHERE id=$1 AND status='reservation_pending'
            """, connection, transaction))
        {
            update.Parameters.AddWithValue(orderId);
            update.Parameters.AddWithValue(stableCode);
            await update.ExecuteNonQueryAsync(cancellationToken);
        }
        await using (var sellers = new NpgsqlCommand("UPDATE seller_orders SET status='reservation_failed' WHERE order_id=$1", connection, transaction))
        {
            sellers.Parameters.AddWithValue(orderId);
            await sellers.ExecuteNonQueryAsync(cancellationToken);
        }
        await using (var unlock = new NpgsqlCommand("""
            UPDATE carts SET locked_order_id=NULL,updated_at=clock_timestamp()
            WHERE id=$1 AND locked_order_id=$2
            """, connection, transaction))
        {
            unlock.Parameters.AddWithValue(order.Value.CartId);
            unlock.Parameters.AddWithValue(orderId);
            await unlock.ExecuteNonQueryAsync(cancellationToken);
        }
        await MarkCommandCompleteAsync(connection, transaction, orderId, cancellationToken);
        await transaction.CommitAsync(cancellationToken);
    }

    public async Task CompleteReservationAsync(Guid orderId, ReservationResult result, CancellationToken cancellationToken)
    {
        var status = result.Status.ToLowerInvariant();
        if (status is not ("active" or "rejected" or "expired"))
            throw new InvalidOperationException("Inventory returned an unsupported reservation status.");
        if (result.ReservationId == Guid.Empty)
            throw new InvalidOperationException("Inventory returned an invalid reservation ID.");
        if (status == "active" && result.ExpiresAt is null)
            throw new InvalidOperationException("Inventory returned an active reservation without expiry.");

        await using var connection = await database.OpenConnectionAsync(cancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken);
        var order = await LockOrderAsync(connection, transaction, orderId, cancellationToken);
        if (order is null)
        {
            await MarkCommandCompleteAsync(connection, transaction, orderId, cancellationToken);
            await transaction.CommitAsync(cancellationToken);
            return;
        }
        if (order.Value.Status != "reservation_pending")
        {
            await MarkCommandCompleteAsync(connection, transaction, orderId, cancellationToken);
            await transaction.CommitAsync(cancellationToken);
            return;
        }

        string orderStatus;
        string? failureCode = null;
        if (status == "active") orderStatus = "awaiting_payment";
        else if (status == "expired") orderStatus = "expired";
        else
        {
            orderStatus = "reservation_failed";
            failureCode = StableFailureCode(result.Code);
        }
        await using (var update = new NpgsqlCommand("""
            UPDATE checkout_orders
            SET status=@status,reservation_id=@reservation_id,reservation_expires_at=@reservation_expires_at,
                failure_code=@failure_code,updated_at=clock_timestamp()
            WHERE id=@order_id AND status='reservation_pending'
            """, connection, transaction))
        {
            update.Parameters.AddWithValue("order_id", orderId);
            update.Parameters.AddWithValue("status", orderStatus);
            update.Parameters.AddWithValue("reservation_id", result.ReservationId);
            var expiresAt = update.Parameters.Add("reservation_expires_at", NpgsqlDbType.TimestampTz);
            expiresAt.Value = result.ExpiresAt is null ? DBNull.Value : result.ExpiresAt.Value.UtcDateTime;
            var failure = update.Parameters.Add("failure_code", NpgsqlDbType.Varchar);
            failure.Value = failureCode is null ? DBNull.Value : failureCode;
            await update.ExecuteNonQueryAsync(cancellationToken);
        }
        await using (var updateSellers = new NpgsqlCommand("UPDATE seller_orders SET status=$2 WHERE order_id=$1", connection, transaction))
        {
            updateSellers.Parameters.AddWithValue(orderId);
            updateSellers.Parameters.AddWithValue(orderStatus);
            await updateSellers.ExecuteNonQueryAsync(cancellationToken);
        }

        if (status is "active" or "expired")
        {
            await using var removeReservedLines = new NpgsqlCommand("""
                DELETE FROM cart_items item
                USING checkout_order_items order_item,seller_orders seller_order
                WHERE item.cart_id=$1 AND seller_order.order_id=$2
                  AND order_item.seller_order_id=seller_order.id AND item.offer_id=order_item.offer_id
                """, connection, transaction);
            removeReservedLines.Parameters.AddWithValue(order.Value.CartId);
            removeReservedLines.Parameters.AddWithValue(orderId);
            await removeReservedLines.ExecuteNonQueryAsync(cancellationToken);
            await using var unlock = new NpgsqlCommand("""
                UPDATE carts SET locked_order_id=NULL,campaign_id=NULL,campaign_capture_closed=false,
                    version=version+1,updated_at=clock_timestamp()
                WHERE id=$1 AND locked_order_id=$2
                """, connection, transaction);
            unlock.Parameters.AddWithValue(order.Value.CartId);
            unlock.Parameters.AddWithValue(orderId);
            await unlock.ExecuteNonQueryAsync(cancellationToken);
        }
        else
        {
            await using var unlock = new NpgsqlCommand("""
                UPDATE carts SET locked_order_id=NULL,updated_at=clock_timestamp()
                WHERE id=$1 AND locked_order_id=$2
                """, connection, transaction);
            unlock.Parameters.AddWithValue(order.Value.CartId);
            unlock.Parameters.AddWithValue(orderId);
            await unlock.ExecuteNonQueryAsync(cancellationToken);
        }
        await MarkCommandCompleteAsync(connection, transaction, orderId, cancellationToken);
        await transaction.CommitAsync(cancellationToken);
    }

    public async Task<Guid[]> FindExpiredOrderCandidatesAsync(int limit, CancellationToken cancellationToken)
    {
        await using var connection = await database.OpenConnectionAsync(cancellationToken);
        await using var command = new NpgsqlCommand("""
            SELECT id FROM checkout_orders
            WHERE status='awaiting_payment' AND reservation_expires_at<=clock_timestamp()
            ORDER BY reservation_expires_at,id LIMIT $1
            """, connection);
        command.Parameters.AddWithValue(limit);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        var ids = new List<Guid>();
        while (await reader.ReadAsync(cancellationToken)) ids.Add(reader.GetGuid(0));
        return ids.ToArray();
    }

    public async Task MarkOrderExpiredAsync(Guid orderId, Guid reservationId, CancellationToken cancellationToken)
    {
        await using var connection = await database.OpenConnectionAsync(cancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken);
        await using (var update = new NpgsqlCommand("""
            UPDATE checkout_orders
            SET status='expired',updated_at=clock_timestamp()
            WHERE id=$1 AND reservation_id=$2 AND status='awaiting_payment'
            """, connection, transaction))
        {
            update.Parameters.AddWithValue(orderId);
            update.Parameters.AddWithValue(reservationId);
            if (await update.ExecuteNonQueryAsync(cancellationToken) == 1)
            {
                await using var updateSellers = new NpgsqlCommand("UPDATE seller_orders SET status='expired' WHERE order_id=$1", connection, transaction);
                updateSellers.Parameters.AddWithValue(orderId);
                await updateSellers.ExecuteNonQueryAsync(cancellationToken);
            }
        }
        await transaction.CommitAsync(cancellationToken);
    }

    private static async Task EnsureCartAsync(NpgsqlConnection connection, NpgsqlTransaction? transaction,
        string customerId, CancellationToken cancellationToken)
    {
        await using var command = new NpgsqlCommand("""
            INSERT INTO carts(id,customer_id) VALUES($1,$2)
            ON CONFLICT (customer_id) WHERE is_active DO NOTHING
            """, connection, transaction);
        command.Parameters.AddWithValue(Guid.NewGuid());
        command.Parameters.AddWithValue(customerId);
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    private static async Task<LockedCart> LockActiveCartAsync(NpgsqlConnection connection, NpgsqlTransaction transaction,
        string customerId, CancellationToken cancellationToken)
    {
        await using var command = new NpgsqlCommand("""
            SELECT id,customer_id,version,locked_order_id,is_active,campaign_id,campaign_capture_closed
            FROM carts WHERE customer_id=$1 AND is_active FOR UPDATE
            """, connection, transaction);
        command.Parameters.AddWithValue(customerId);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        if (!await reader.ReadAsync(cancellationToken)) throw new InvalidOperationException("Active cart disappeared.");
        return new LockedCart(reader.GetGuid(0), reader.GetString(1), reader.GetInt64(2),
            reader.IsDBNull(3) ? null : reader.GetGuid(3), reader.GetBoolean(4),
            reader.IsDBNull(5) ? null : reader.GetGuid(5), reader.GetBoolean(6));
    }

    private static async Task<LockedCart> LockCartByIdAsync(NpgsqlConnection connection, NpgsqlTransaction transaction,
        Guid cartId, CancellationToken cancellationToken)
    {
        await using var command = new NpgsqlCommand("""
            SELECT id,customer_id,version,locked_order_id,is_active,campaign_id,campaign_capture_closed
            FROM carts WHERE id=$1 FOR UPDATE
            """, connection, transaction);
        command.Parameters.AddWithValue(cartId);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        if (!await reader.ReadAsync(cancellationToken)) throw new CheckoutFailure(409, "cart_changed", "The cart is no longer available.");
        return new LockedCart(reader.GetGuid(0), reader.GetString(1), reader.GetInt64(2),
            reader.IsDBNull(3) ? null : reader.GetGuid(3), reader.GetBoolean(4),
            reader.IsDBNull(5) ? null : reader.GetGuid(5), reader.GetBoolean(6));
    }

    private static async Task<bool> ItemExistsAsync(NpgsqlConnection connection, NpgsqlTransaction transaction,
        Guid cartId, Guid offerId, CancellationToken cancellationToken)
    {
        await using var command = new NpgsqlCommand("SELECT EXISTS(SELECT 1 FROM cart_items WHERE cart_id=$1 AND offer_id=$2)", connection, transaction);
        command.Parameters.AddWithValue(cartId);
        command.Parameters.AddWithValue(offerId);
        return await command.ExecuteScalarAsync(cancellationToken) is true;
    }

    private static async Task<long> CountCartItemsAsync(NpgsqlConnection connection, NpgsqlTransaction transaction,
        Guid cartId, CancellationToken cancellationToken)
    {
        await using var command = new NpgsqlCommand("SELECT count(*) FROM cart_items WHERE cart_id=$1", connection, transaction);
        command.Parameters.AddWithValue(cartId);
        return (long)(await command.ExecuteScalarAsync(cancellationToken))!;
    }

    private static async Task<OrderIdempotencyResult?> FindOrderByKeyAsync(NpgsqlConnection connection, NpgsqlTransaction transaction,
        string customerId, string idempotencyKey, CancellationToken cancellationToken)
    {
        await using var command = new NpgsqlCommand("SELECT id,request_fingerprint FROM checkout_orders WHERE customer_id=$1 AND idempotency_key=$2", connection, transaction);
        command.Parameters.AddWithValue(customerId);
        command.Parameters.AddWithValue(idempotencyKey);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        return await reader.ReadAsync(cancellationToken) ? new OrderIdempotencyResult(reader.GetGuid(0), reader.GetString(1)) : null;
    }

    private static async Task<QuoteHeader?> ReadQuoteForOrderAsync(NpgsqlConnection connection, NpgsqlTransaction transaction,
        string customerId, Guid quoteId, CancellationToken cancellationToken)
    {
        await using var command = new NpgsqlCommand("""
            SELECT id,cart_id,cart_version,merchandise_subtotal_minor,delivery_subtotal_minor,payable_total_minor,
                   test_delivery_fee_minor,synthetic_pricing,delivery_address_id,delivery_address_version,delivery_recipient,delivery_phone,
                   delivery_country_code,delivery_city,delivery_district,delivery_neighborhood,delivery_postal_code,
                   delivery_address_line1,delivery_address_line2,delivery_instructions,expires_at<=clock_timestamp(),campaign_id,
                   issued_at,expires_at
            FROM checkout_quotes WHERE id=$1 AND customer_id=$2 FOR UPDATE
            """, connection, transaction);
        command.Parameters.AddWithValue(quoteId);
        command.Parameters.AddWithValue(customerId);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        if (!await reader.ReadAsync(cancellationToken)) return null;
        var deliveryAddress = reader.IsDBNull(8) || reader.IsDBNull(9) ? null : new DeliveryAddressSnapshot(
            reader.GetGuid(8), reader.GetInt64(9), reader.GetString(10), reader.GetString(11), reader.GetString(12),
            reader.GetString(13), reader.GetString(14), reader.GetString(15),
            reader.IsDBNull(16) ? null : reader.GetString(16), reader.GetString(17),
            reader.IsDBNull(18) ? null : reader.GetString(18),
            reader.IsDBNull(19) ? null : reader.GetString(19));
        return new QuoteHeader(reader.GetGuid(0), reader.GetGuid(1), reader.GetInt64(2), reader.GetInt64(3),
            reader.GetInt64(4), reader.GetInt64(5), reader.GetInt64(6), reader.GetBoolean(7), deliveryAddress,
            reader.GetBoolean(20), reader.IsDBNull(21) ? null : reader.GetGuid(21),
            ReadInstant(reader, 22), ReadInstant(reader, 23));
    }

    private static async Task<Guid?> FindOrderByQuoteAsync(NpgsqlConnection connection, NpgsqlTransaction transaction,
        Guid quoteId, CancellationToken cancellationToken)
    {
        await using var command = new NpgsqlCommand("SELECT id FROM checkout_orders WHERE quote_id=$1", connection, transaction);
        command.Parameters.AddWithValue(quoteId);
        var value = await command.ExecuteScalarAsync(cancellationToken);
        return value is Guid orderId ? orderId : null;
    }

    private static async Task<List<QuoteLine>> ReadQuoteLinesAsync(NpgsqlConnection connection, NpgsqlTransaction transaction,
        Guid quoteId, CancellationToken cancellationToken)
    {
        await using var command = new NpgsqlCommand("""
            SELECT offer_id,variant_id,seller_id,seller_name,product_name,variant_label,quantity,unit_price_minor,currency,line_subtotal_minor
            FROM checkout_quote_lines WHERE quote_id=$1 ORDER BY seller_id,offer_id
            """, connection, transaction);
        command.Parameters.AddWithValue(quoteId);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        var lines = new List<QuoteLine>();
        while (await reader.ReadAsync(cancellationToken))
            lines.Add(new QuoteLine(reader.GetGuid(0), reader.GetGuid(1), reader.GetString(2), reader.GetString(3),
                reader.GetString(4), reader.GetString(5), reader.GetInt32(6), reader.GetInt64(7), reader.GetString(8), reader.GetInt64(9)));
        return lines;
    }

    private static async Task<LockedOrder?> LockOrderAsync(NpgsqlConnection connection, NpgsqlTransaction transaction,
        Guid orderId, CancellationToken cancellationToken)
    {
        await using var command = new NpgsqlCommand("SELECT id,status,cart_id FROM checkout_orders WHERE id=$1 FOR UPDATE", connection, transaction);
        command.Parameters.AddWithValue(orderId);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        return await reader.ReadAsync(cancellationToken)
            ? new LockedOrder(reader.GetGuid(0), reader.GetString(1), reader.GetGuid(2))
            : null;
    }

    private static async Task MarkCommandCompleteAsync(NpgsqlConnection connection, NpgsqlTransaction transaction,
        Guid orderId, CancellationToken cancellationToken)
    {
        await using var command = new NpgsqlCommand("UPDATE reservation_commands SET completed_at=clock_timestamp(),lease_until=NULL WHERE order_id=$1", connection, transaction);
        command.Parameters.AddWithValue(orderId);
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    private static DateTimeOffset ReadInstant(NpgsqlDataReader reader, int ordinal)
    {
        var value = reader.GetDateTime(ordinal);
        return new DateTimeOffset(DateTime.SpecifyKind(value, DateTimeKind.Utc));
    }

    private static DeliveryDestinationSnapshot? ReadDestination(NpgsqlDataReader reader, int ordinal)
    {
        if (reader.IsDBNull(ordinal)) return null;
        return new DeliveryDestinationSnapshot(reader.GetString(ordinal), reader.GetString(ordinal + 1),
            reader.GetString(ordinal + 2), reader.GetString(ordinal + 3), reader.GetString(ordinal + 4),
            reader.GetString(ordinal + 5), reader.IsDBNull(ordinal + 6) ? null : reader.GetString(ordinal + 6),
            reader.GetString(ordinal + 7), reader.IsDBNull(ordinal + 8) ? null : reader.GetString(ordinal + 8),
            reader.IsDBNull(ordinal + 9) ? null : reader.GetString(ordinal + 9));
    }

    private static string StableFailureCode(string? value) => value is "quote_changed" or "offer_inactive" or "insufficient_stock"
        ? value
        : "reservation_rejected";

    private sealed record LockedCart(Guid Id, string CustomerId, long Version, Guid? LockedOrderId, bool IsActive,
        Guid? CampaignId, bool CampaignCaptureClosed);
    private readonly record struct QuoteHeader(Guid Id, Guid CartId, long CartVersion, long SubtotalMinor,
        long DeliverySubtotalMinor, long PayableTotalMinor, long TestDeliveryFeeMinor, bool SyntheticPricing,
        DeliveryAddressSnapshot? DeliveryAddress, bool Expired, Guid? CampaignId,
        DateTimeOffset IssuedAt, DateTimeOffset ExpiresAt)
    {
        public Guid AddressId => DeliveryAddress?.AddressId ?? Guid.Empty;
        public long AddressVersion => DeliveryAddress?.AddressVersion ?? 0;
        public string? Recipient => DeliveryAddress?.Recipient;
        public string? Phone => DeliveryAddress?.Phone;
        public string? CountryCode => DeliveryAddress?.CountryCode;
        public string? City => DeliveryAddress?.City;
        public string? District => DeliveryAddress?.District;
        public string? Neighborhood => DeliveryAddress?.Neighborhood;
        public string? PostalCode => DeliveryAddress?.PostalCode;
        public string? AddressLine1 => DeliveryAddress?.AddressLine1;
        public string? AddressLine2 => DeliveryAddress?.AddressLine2;
        public string? DeliveryInstructions => DeliveryAddress?.DeliveryInstructions;
    }
    private readonly record struct LockedOrder(Guid Id, string Status, Guid CartId);

    private sealed class SellerOrderBuilder(Guid id, string sellerId, string sellerName, string status, long subtotal, long deliveryFee)
    {
        public Guid Id { get; } = id;
        public string SellerId { get; } = sellerId;
        public string SellerName { get; } = sellerName;
        public string Status { get; } = status;
        public long Subtotal { get; } = subtotal;
        public long DeliveryFee { get; } = deliveryFee;
        public List<OrderLineView> Lines { get; } = [];
    }

    private sealed class CheckoutFulfillmentSellerOrderBuilder(Guid id, string sellerId, string sellerName,
        string status, DeliveryDestinationSnapshot? deliveryAddress)
    {
        public Guid Id { get; } = id;
        public string SellerId { get; } = sellerId;
        public string SellerName { get; } = sellerName;
        public string Status { get; } = status;
        public DeliveryDestinationSnapshot? DeliveryAddress { get; } = deliveryAddress;
        public List<CheckoutFulfillmentOrderItem> Items { get; } = [];
    }

    private sealed class SellerOrderHistoryBuilder(Guid orderId, Guid sellerOrderId, string sellerId,
        string sellerName, string status, long subtotal, DeliveryDestinationSnapshot? deliveryAddress)
    {
        public Guid OrderId { get; } = orderId;
        public Guid SellerOrderId { get; } = sellerOrderId;
        public string SellerId { get; } = sellerId;
        public string SellerName { get; } = sellerName;
        public string Status { get; } = status;
        public long Subtotal { get; } = subtotal;
        public DeliveryDestinationSnapshot? DeliveryAddress { get; } = deliveryAddress;
        public List<OrderLineView> Lines { get; } = [];
    }
}
