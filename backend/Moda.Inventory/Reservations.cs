using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using Npgsql;

record OfferLookupRequest(Guid[]? OfferIds);
record OfferLookup(Guid Id, Guid VariantId, string SellerId, string Seller, int PriceMinor,
    int OnHand, int Reserved, int Available, long Version, bool Active, string Currency);
record OfferLookupResponse(OfferLookup[] Offers, Guid[] NotFoundOfferIds);

record ReservationLineRequest(Guid OrderItemId, Guid OfferId, int Quantity,
    long ExpectedUnitPriceMinor, string Currency);
record ReservationCommand(Guid OrderId, ReservationLineRequest[]? Lines);
record ReservationLineResult(Guid OrderItemId, Guid OfferId, string SellerId, string Seller,
    int Quantity, long UnitPriceMinor, string Currency, string Status);
record ReservationResult(Guid ReservationId, Guid OrderId, string Status, string? Code,
    DateTimeOffset? ExpiresAt, ReservationLineResult[] Lines);
record ConsumeReservationCommand(string EventId);

interface IReservations
{
    Task<OfferLookupResponse> Lookup(Guid[] offerIds);
    Task<ReservationResult> Reserve(ReservationCommand input);
    Task<ReservationResult?> GetByOrder(Guid orderId);
    Task<ReservationResult> Consume(Guid orderId, ConsumeReservationCommand input);
    Task<int> ExpireDue();
}

static class ReservationDb
{
    public static async Task<Guid[]> LockOffers(NpgsqlConnection connection, NpgsqlTransaction transaction, Guid[] offerIds)
    {
        if (offerIds.Length == 0) return [];
        using var command = new NpgsqlCommand("SELECT id FROM offers WHERE id=ANY($1) ORDER BY id FOR UPDATE", connection, transaction);
        command.Parameters.AddWithValue(offerIds.Distinct().ToArray());
        await using var rows = await command.ExecuteReaderAsync();
        var locked = new List<Guid>();
        while (await rows.ReadAsync()) locked.Add(rows.GetGuid(0));
        return locked.ToArray();
    }

    // Call only after locking every offer in offerIds in database UUID order.
    public static async Task<int> ReclaimExpired(NpgsqlConnection connection, NpgsqlTransaction transaction, Guid[] offerIds)
    {
        if (offerIds.Length == 0) return 0;
        var quantities = new Dictionary<Guid, int>();
        var expiredLineCount = 0;
        using (var expire = new NpgsqlCommand("""
            UPDATE inventory_reservation_lines
            SET status='expired'
            WHERE offer_id=ANY($1) AND status='active' AND expires_at<=clock_timestamp()
            RETURNING offer_id,quantity
            """, connection, transaction))
        {
            expire.Parameters.AddWithValue(offerIds);
            await using var rows = await expire.ExecuteReaderAsync();
            while (await rows.ReadAsync())
            {
                var offerId = rows.GetGuid(0);
                var quantity = rows.GetInt32(1);
                expiredLineCount++;
                quantities[offerId] = quantities.GetValueOrDefault(offerId) + quantity;
            }
        }

        foreach (var (offerId, quantity) in quantities.OrderBy(entry => entry.Key))
        {
            using var decrement = new NpgsqlCommand("""
                UPDATE offers SET reserved=reserved-$1
                WHERE id=$2 AND reserved >= $1
                """, connection, transaction);
            decrement.Parameters.AddWithValue(quantity);
            decrement.Parameters.AddWithValue(offerId);
            if (await decrement.ExecuteNonQueryAsync() != 1)
                throw new InvalidOperationException("Reservation expiry would make the reserved stock counter negative.");
        }

        if (offerIds.Length > 0)
        {
            using var expireGroups = new NpgsqlCommand("""
                UPDATE inventory_reservations r
                SET status='expired'
                WHERE r.status='active' AND r.expires_at<=clock_timestamp()
                  AND EXISTS (
                      SELECT 1 FROM inventory_reservation_lines touched
                      WHERE touched.reservation_id=r.id AND touched.offer_id=ANY($1)
                  )
                  AND NOT EXISTS (
                      SELECT 1 FROM inventory_reservation_lines l
                      WHERE l.reservation_id=r.id AND l.status='active'
                  )
                """, connection, transaction);
            expireGroups.Parameters.AddWithValue(offerIds);
            await expireGroups.ExecuteNonQueryAsync();
        }
        return expiredLineCount;
    }

    public static async Task MarkEmptyExpiredGroups(NpgsqlConnection connection, NpgsqlTransaction transaction)
    {
        using var command = new NpgsqlCommand("""
            UPDATE inventory_reservations r
            SET status='expired'
            WHERE r.status='active' AND r.expires_at<=clock_timestamp()
              AND NOT EXISTS (
                  SELECT 1 FROM inventory_reservation_lines l
                  WHERE l.reservation_id=r.id AND l.status='active'
              )
            """, connection, transaction);
        await command.ExecuteNonQueryAsync();
    }
}

sealed class PostgresReservations(NpgsqlDataSource db, ReservationOptions options) : IReservations
{
    public async Task<OfferLookupResponse> Lookup(Guid[] offerIds)
    {
        var requested = offerIds.Distinct().ToArray();
        if (requested.Length == 0) return new([], []);
        using var command = db.CreateCommand("""
            SELECT o.id,o.variant_id,o.seller_id,o.seller,o.price_minor,o.stock,
                   GREATEST(o.reserved-COALESCE((
                       SELECT SUM(l.quantity) FROM inventory_reservation_lines l
                       WHERE l.offer_id=o.id AND l.status='active' AND l.expires_at<=statement_timestamp()
                   ),0),0)::integer AS reserved_now,
                   GREATEST(o.stock-o.reserved+COALESCE((
                       SELECT SUM(l.quantity) FROM inventory_reservation_lines l
                       WHERE l.offer_id=o.id AND l.status='active' AND l.expires_at<=statement_timestamp()
                   ),0),0)::integer AS available,
                   o.version,o.is_active
            FROM offers o
            WHERE o.id=ANY($1)
            ORDER BY o.id
            """);
        command.Parameters.AddWithValue(requested);
        await using var rows = await command.ExecuteReaderAsync();
        var offers = new List<OfferLookup>();
        while (await rows.ReadAsync())
            offers.Add(new(rows.GetGuid(0), rows.GetGuid(1), rows.GetString(2), rows.GetString(3),
                rows.GetInt32(4), rows.GetInt32(5), rows.GetInt32(6), rows.GetInt32(7),
                rows.GetInt64(8), rows.GetBoolean(9), "TRY"));
        var found = offers.Select(offer => offer.Id).ToHashSet();
        return new(offers.ToArray(), requested.Where(id => !found.Contains(id)).Order().ToArray());
    }

    public async Task<ReservationResult> Reserve(ReservationCommand input)
    {
        var lines = ValidateAndNormalize(input);
        var fingerprint = Fingerprint(input.OrderId, lines);
        var offerIds = lines.Select(line => line.OfferId).Distinct().ToArray();
        await using var connection = await db.OpenConnectionAsync();
        await using var transaction = await connection.BeginTransactionAsync();

        Guid reservationId;
        using (var insert = new NpgsqlCommand("""
            INSERT INTO inventory_reservations(order_id,request_fingerprint,status)
            VALUES($1,$2,'pending')
            ON CONFLICT(order_id) DO NOTHING
            RETURNING id
            """, connection, transaction))
        {
            insert.Parameters.AddWithValue(input.OrderId);
            insert.Parameters.AddWithValue(fingerprint);
            var insertedId = await insert.ExecuteScalarAsync();
            if (insertedId is null)
            {
                var existing = await ReadByOrder(connection, transaction, input.OrderId);
                if (existing is null)
                    throw new InvalidOperationException("A conflicting reservation row was not visible after the unique-key wait.");
                if (existing.Value.Fingerprint != fingerprint)
                {
                    await transaction.CommitAsync();
                    return existing.Value.Result with { Code = "idempotency_key_reused" };
                }
                var replayLocks = await ReservationDb.LockOffers(connection, transaction, existing.Value.OfferIds);
                await ReservationDb.ReclaimExpired(connection, transaction, replayLocks);
                var replay = await ReadByOrder(connection, transaction, input.OrderId);
                await transaction.CommitAsync();
                return replay?.Result ?? existing.Value.Result;
            }
            reservationId = (Guid)insertedId;
        }

        var lockedOfferIds = await ReservationDb.LockOffers(connection, transaction, offerIds);
        await ReservationDb.ReclaimExpired(connection, transaction, lockedOfferIds);
        var current = await ReadLockedOffers(connection, transaction, offerIds);
        var rejection = DetermineRejection(lines, current);
        if (rejection is not null)
        {
            using var reject = new NpgsqlCommand("""
                UPDATE inventory_reservations SET status='rejected',rejection_code=$1 WHERE id=$2
                """, connection, transaction);
            reject.Parameters.AddWithValue(rejection);
            reject.Parameters.AddWithValue(reservationId);
            await reject.ExecuteNonQueryAsync();
            await transaction.CommitAsync();
            return new(reservationId, input.OrderId, "rejected", rejection, null, []);
        }

        var expiresAt = await NewExpiry(connection, transaction, options.TtlSeconds);
        var resultLines = new List<ReservationLineResult>(lines.Length);
        foreach (var line in lines)
        {
            var offer = current[line.OfferId];
            using var reserve = new NpgsqlCommand("""
                UPDATE offers SET reserved=reserved+$1
                WHERE id=$2 AND is_active AND price_minor=$3 AND stock-reserved >= $1
                """, connection, transaction);
            reserve.Parameters.AddWithValue(line.Quantity);
            reserve.Parameters.AddWithValue(line.OfferId);
            reserve.Parameters.AddWithValue(offer.PriceMinor);
            if (await reserve.ExecuteNonQueryAsync() != 1)
                throw new InvalidOperationException("A locked offer changed during stock reservation.");

            using var addLine = new NpgsqlCommand("""
                INSERT INTO inventory_reservation_lines
                    (reservation_id,order_item_id,offer_id,quantity,unit_price_minor,currency,expires_at,status)
                VALUES($1,$2,$3,$4,$5,'TRY',$6,'active')
                """, connection, transaction);
            addLine.Parameters.AddWithValue(reservationId);
            addLine.Parameters.AddWithValue(line.OrderItemId);
            addLine.Parameters.AddWithValue(line.OfferId);
            addLine.Parameters.AddWithValue(line.Quantity);
            addLine.Parameters.AddWithValue((long)offer.PriceMinor);
            addLine.Parameters.AddWithValue(expiresAt.UtcDateTime);
            await addLine.ExecuteNonQueryAsync();
            resultLines.Add(new(line.OrderItemId, offer.Id, offer.SellerId, offer.Seller,
                line.Quantity, offer.PriceMinor, "TRY", "active"));
        }

        using (var activate = new NpgsqlCommand("""
            UPDATE inventory_reservations SET status='active',expires_at=$1 WHERE id=$2
            """, connection, transaction))
        {
            activate.Parameters.AddWithValue(expiresAt.UtcDateTime);
            activate.Parameters.AddWithValue(reservationId);
            await activate.ExecuteNonQueryAsync();
        }
        await transaction.CommitAsync();
        return new(reservationId, input.OrderId, "active", null, expiresAt, resultLines.ToArray());
    }

    public async Task<ReservationResult?> GetByOrder(Guid orderId)
    {
        await using var connection = await db.OpenConnectionAsync();
        await using var transaction = await connection.BeginTransactionAsync();
        var before = await ReadByOrder(connection, transaction, orderId);
        if (before is null)
        {
            await transaction.CommitAsync();
            return null;
        }
        var offerIds = before.Value.OfferIds;
        var locked = await ReservationDb.LockOffers(connection, transaction, offerIds);
        await ReservationDb.ReclaimExpired(connection, transaction, locked);
        var after = await ReadByOrder(connection, transaction, orderId);
        await transaction.CommitAsync();
        return after?.Result;
    }

    public async Task<ReservationResult> Consume(Guid orderId, ConsumeReservationCommand input)
    {
        if (orderId == Guid.Empty || string.IsNullOrWhiteSpace(input.EventId) || input.EventId.Length > 160 || input.EventId.Any(char.IsControl))
            throw new ArgumentException("A valid order ID and payment event ID are required.");

        await using var connection = await db.OpenConnectionAsync();
        await using var transaction = await connection.BeginTransactionAsync();
        Guid reservationId;
        string reservationStatus;
        Guid[] offerIds;
        using (var find = new NpgsqlCommand("""
            SELECT r.id,r.status,COALESCE(array_agg(l.offer_id ORDER BY l.offer_id) FILTER (WHERE l.offer_id IS NOT NULL),ARRAY[]::uuid[])
            FROM inventory_reservations r
            LEFT JOIN inventory_reservation_lines l ON l.reservation_id=r.id
            WHERE r.order_id=$1
            GROUP BY r.id,r.status
            """, connection, transaction))
        {
            find.Parameters.AddWithValue(orderId);
            await using var rows = await find.ExecuteReaderAsync();
            if (!await rows.ReadAsync())
            {
                await rows.CloseAsync();
                await transaction.CommitAsync();
                return new(Guid.Empty, orderId, "rejected", "reservation_not_found", null, []);
            }
            reservationId = rows.GetGuid(0);
            reservationStatus = rows.GetString(1);
            offerIds = (Guid[])rows.GetValue(2);
        }

        // Expiry and consumption serialize through offer locks in the same UUID order.
        var locked = await ReservationDb.LockOffers(connection, transaction, offerIds);
        await ReservationDb.ReclaimExpired(connection, transaction, locked);
        await using var reservation = new NpgsqlCommand("""
            SELECT status,expires_at,consumed_event_id
            FROM inventory_reservations WHERE id=$1 FOR UPDATE
            """, connection, transaction);
        reservation.Parameters.AddWithValue(reservationId);
        await using var reservationRow = await reservation.ExecuteReaderAsync();
        if (!await reservationRow.ReadAsync()) throw new InvalidOperationException("Locked inventory reservation disappeared.");
        reservationStatus = reservationRow.GetString(0);
        var expiresAt = reservationRow.IsDBNull(1) ? (DateTime?)null : reservationRow.GetDateTime(1);
        var consumedEventId = reservationRow.IsDBNull(2) ? null : reservationRow.GetString(2);
        await reservationRow.CloseAsync();

        if (reservationStatus == "consumed")
        {
            if (!string.Equals(consumedEventId, input.EventId, StringComparison.Ordinal))
            {
                var consumed = await ReadByOrder(connection, transaction, orderId);
                await transaction.CommitAsync();
                return consumed is null
                    ? new(reservationId, orderId, "consumed", "reservation_already_consumed", expiresAt, [])
                    : consumed.Value.Result with { Code = "reservation_already_consumed" };
            }
            var replay = await ReadByOrder(connection, transaction, orderId);
            await transaction.CommitAsync();
            return replay?.Result ?? new(reservationId, orderId, "consumed", null, expiresAt, []);
        }

        if (reservationStatus != "active" || expiresAt is null || expiresAt <= DateTime.UtcNow)
        {
            var result = await ReadByOrder(connection, transaction, orderId);
            await transaction.CommitAsync();
            var code = reservationStatus == "expired" ? "reservation_expired" : "reservation_not_active";
            return result is null
                ? new(reservationId, orderId, reservationStatus, code, expiresAt, [])
                : result.Value.Result with { Code = code };
        }

        var quantities = new Dictionary<Guid, int>();
        using (var readLines = new NpgsqlCommand("""
            SELECT offer_id,quantity
            FROM inventory_reservation_lines
            WHERE reservation_id=$1 AND status='active'
            ORDER BY offer_id FOR UPDATE
            """, connection, transaction))
        {
            readLines.Parameters.AddWithValue(reservationId);
            await using var rows = await readLines.ExecuteReaderAsync();
            while (await rows.ReadAsync()) quantities.Add(rows.GetGuid(0), rows.GetInt32(1));
        }
        if (quantities.Count == 0 || quantities.Keys.Any(id => !locked.Contains(id)))
            throw new InvalidOperationException("An active reservation must have locked stock lines.");

        foreach (var (offerId, quantity) in quantities.OrderBy(entry => entry.Key))
        {
            await using var updateOffer = new NpgsqlCommand("""
                UPDATE offers SET stock=stock-$1,reserved=reserved-$1,version=version+1
                WHERE id=$2 AND stock >= $1 AND reserved >= $1
                """, connection, transaction);
            updateOffer.Parameters.AddWithValue(quantity);
            updateOffer.Parameters.AddWithValue(offerId);
            if (await updateOffer.ExecuteNonQueryAsync() != 1)
                throw new InvalidOperationException("Captured payment could not consume its reserved stock safely.");
        }

        await using (var consumeLines = new NpgsqlCommand("""
            UPDATE inventory_reservation_lines SET status='consumed'
            WHERE reservation_id=$1 AND status='active'
            """, connection, transaction))
        {
            consumeLines.Parameters.AddWithValue(reservationId);
            await consumeLines.ExecuteNonQueryAsync();
        }
        await using (var consumeReservation = new NpgsqlCommand("""
            UPDATE inventory_reservations
            SET status='consumed',consumed_event_id=$1
            WHERE id=$2 AND status='active'
            """, connection, transaction))
        {
            consumeReservation.Parameters.AddWithValue(input.EventId);
            consumeReservation.Parameters.AddWithValue(reservationId);
            if (await consumeReservation.ExecuteNonQueryAsync() != 1)
                throw new InvalidOperationException("Inventory reservation changed during consumption.");
        }

        var consumedResult = await ReadByOrder(connection, transaction, orderId);
        await transaction.CommitAsync();
        return consumedResult?.Result ?? new(reservationId, orderId, "consumed", null, expiresAt, []);
    }

    public async Task<int> ExpireDue()
    {
        Guid[] offerIds;
        using (var find = db.CreateCommand("""
            SELECT DISTINCT l.offer_id
            FROM inventory_reservation_lines l
            JOIN inventory_reservations r ON r.id=l.reservation_id
            WHERE l.status='active' AND r.status='active' AND r.expires_at<=clock_timestamp()
            ORDER BY l.offer_id
            LIMIT 128
            """))
        {
            await using var rows = await find.ExecuteReaderAsync();
            var found = new List<Guid>();
            while (await rows.ReadAsync()) found.Add(rows.GetGuid(0));
            offerIds = found.ToArray();
        }
        await using var connection = await db.OpenConnectionAsync();
        await using var transaction = await connection.BeginTransactionAsync();
        var locked = await ReservationDb.LockOffers(connection, transaction, offerIds);
        var expired = await ReservationDb.ReclaimExpired(connection, transaction, locked);
        await ReservationDb.MarkEmptyExpiredGroups(connection, transaction);
        await transaction.CommitAsync();
        return expired;
    }

    private static ReservationLineRequest[] ValidateAndNormalize(ReservationCommand input)
    {
        if (input.OrderId == Guid.Empty) throw new ArgumentException("orderId must be a non-empty UUID.");
        if (input.Lines is null || input.Lines.Length is < 1 or > 100)
            throw new ArgumentException("A reservation must contain between 1 and 100 lines.");
        if (input.Lines.Any(line => line is null || line.OrderItemId == Guid.Empty || line.OfferId == Guid.Empty ||
                                    line.Quantity < 1 || line.ExpectedUnitPriceMinor < 1 ||
                                    !string.Equals(line.Currency, "TRY", StringComparison.Ordinal)))
            throw new ArgumentException("Reservation lines require positive quantities and TRY prices.");
        if (input.Lines.Select(line => line.OrderItemId).Distinct().Count() != input.Lines.Length ||
            input.Lines.Select(line => line.OfferId).Distinct().Count() != input.Lines.Length)
            throw new ArgumentException("A reservation may contain each offer and order item only once.");
        return input.Lines.OrderBy(line => line.OfferId).ThenBy(line => line.OrderItemId).ToArray();
    }

    private static string Fingerprint(Guid orderId, ReservationLineRequest[] lines)
    {
        var canonical = new StringBuilder(orderId.ToString("N"));
        foreach (var line in lines)
        {
            canonical.Append('\n').Append(line.OrderItemId.ToString("N"))
                .Append('|').Append(line.OfferId.ToString("N"))
                .Append('|').Append(line.Quantity.ToString(CultureInfo.InvariantCulture))
                .Append('|').Append(line.ExpectedUnitPriceMinor.ToString(CultureInfo.InvariantCulture))
                .Append('|').Append(line.Currency);
        }
        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(canonical.ToString())));
    }

    private static string? DetermineRejection(ReservationLineRequest[] lines,
        Dictionary<Guid, LockedOffer> offers)
    {
        foreach (var line in lines)
        {
            if (!offers.TryGetValue(line.OfferId, out var offer) || !offer.Active)
                return "offer_inactive";
            if (line.ExpectedUnitPriceMinor != offer.PriceMinor)
                return "quote_changed";
            if (offer.Stock - offer.Reserved < line.Quantity)
                return "insufficient_stock";
        }
        return null;
    }

    private sealed record LockedOffer(Guid Id, string SellerId, string Seller, int PriceMinor,
        int Stock, int Reserved, bool Active);

    private static async Task<Dictionary<Guid, LockedOffer>> ReadLockedOffers(NpgsqlConnection connection,
        NpgsqlTransaction transaction, Guid[] offerIds)
    {
        using var command = new NpgsqlCommand("""
            SELECT id,seller_id,seller,price_minor,stock,reserved,is_active
            FROM offers WHERE id=ANY($1) ORDER BY id
            """, connection, transaction);
        command.Parameters.AddWithValue(offerIds);
        await using var rows = await command.ExecuteReaderAsync();
        var offers = new Dictionary<Guid, LockedOffer>();
        while (await rows.ReadAsync())
        {
            var offer = new LockedOffer(rows.GetGuid(0), rows.GetString(1), rows.GetString(2),
                rows.GetInt32(3), rows.GetInt32(4), rows.GetInt32(5), rows.GetBoolean(6));
            offers[offer.Id] = offer;
        }
        return offers;
    }

    private async Task<DateTimeOffset> NewExpiry(NpgsqlConnection connection, NpgsqlTransaction transaction, int ttlSeconds)
    {
        using var command = new NpgsqlCommand("SELECT clock_timestamp() + make_interval(secs => $1)", connection, transaction);
        command.Parameters.AddWithValue(ttlSeconds);
        var expiry = (DateTime)(await command.ExecuteScalarAsync())!;
        return new DateTimeOffset(expiry);
    }

    private static async Task<(string Fingerprint, ReservationResult Result, Guid[] OfferIds)?> ReadByOrder(
        NpgsqlConnection connection, NpgsqlTransaction transaction, Guid orderId)
    {
        using var command = new NpgsqlCommand("""
            SELECT r.id,r.order_id,r.request_fingerprint,r.status,r.rejection_code,r.expires_at,
                   l.order_item_id,l.offer_id,o.seller_id,o.seller,l.quantity,l.unit_price_minor,l.currency,l.status
            FROM inventory_reservations r
            LEFT JOIN inventory_reservation_lines l ON l.reservation_id=r.id
            LEFT JOIN offers o ON o.id=l.offer_id
            WHERE r.order_id=$1
            ORDER BY l.offer_id,l.order_item_id
            """, connection, transaction);
        command.Parameters.AddWithValue(orderId);
        await using var rows = await command.ExecuteReaderAsync();
        if (!await rows.ReadAsync()) return null;

        var reservationId = rows.GetGuid(0);
        var fingerprint = rows.GetString(2);
        var status = rows.GetString(3);
        var code = rows.IsDBNull(4) ? null : rows.GetString(4);
        DateTimeOffset? expiresAt = rows.IsDBNull(5) ? null : new DateTimeOffset(rows.GetDateTime(5));
        var resultLines = new List<ReservationLineResult>();
        var offerIds = new HashSet<Guid>();
        do
        {
            if (rows.IsDBNull(6)) continue;
            var offerId = rows.GetGuid(7);
            offerIds.Add(offerId);
            resultLines.Add(new(rows.GetGuid(6), offerId, rows.GetString(8), rows.GetString(9),
                rows.GetInt32(10), rows.GetInt64(11), rows.GetString(12), rows.GetString(13)));
        } while (await rows.ReadAsync());
        return (fingerprint, new(reservationId, orderId, status, code, expiresAt, resultLines.ToArray()),
            offerIds.Order().ToArray());
    }
}

sealed record ReservationOptions(int TtlSeconds)
{
    public static ReservationOptions From(IConfiguration configuration)
    {
        const int DefaultSeconds = 15 * 60;
        const int MinimumSeconds = 1;
        const int MaximumSeconds = 30 * 60;
        var raw = configuration["ReservationTtlSeconds"];
        var ttlSeconds = raw is null ? DefaultSeconds :
            int.TryParse(raw, NumberStyles.None, CultureInfo.InvariantCulture, out var parsed) ? parsed : -1;
        if (ttlSeconds is < MinimumSeconds or > MaximumSeconds)
            throw new InvalidOperationException($"ReservationTtlSeconds must be between {MinimumSeconds} and {MaximumSeconds}.");
        return new(ttlSeconds);
    }
}

sealed class ReservationExpiryWorker(IReservations reservations, ILogger<ReservationExpiryWorker> logger) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                var expired = await reservations.ExpireDue();
                if (expired > 0)
                    logger.LogInformation(
                        "Inventory reservation lines expired (EventCode={EventCode}, Count={Count}).",
                        "inventory_reservation_lines_expired", expired);
            }
            catch (Exception exception) when (!stoppingToken.IsCancellationRequested)
            {
                logger.LogError(
                    "Inventory reservation expiry pass failed (EventCode={EventCode}, ExceptionType={ExceptionType}).",
                    "inventory_reservation_expiry_pass_failed", exception.GetType().Name);
            }

            try { await Task.Delay(TimeSpan.FromSeconds(1), stoppingToken); }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { break; }
        }
    }
}
