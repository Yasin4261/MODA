using Npgsql;
using NpgsqlTypes;

namespace Moda.Payments;

public sealed class SettlementSimulationStore(NpgsqlDataSource database)
{
    internal async Task<IReadOnlyList<CapturedSellerSplit>> ReadCapturedSplitsAsync(SettlementWindow window,
        CancellationToken cancellationToken)
    {
        await using var connection = await database.OpenConnectionAsync(cancellationToken);
        await using var command = new NpgsqlCommand("""
            SELECT a.id,a.order_id,a.amount_minor,a.non_seller_amount_minor,a.currency,a.captured_at,
                   s.seller_order_id,s.seller_id,s.gross_amount_minor,s.commission_amount_minor,s.seller_amount_minor
            FROM payment_attempts a
            JOIN payment_seller_splits s ON s.attempt_id=a.id
            WHERE a.status='captured'
              AND a.captured_at >= $1 AND a.captured_at < $2
            ORDER BY a.order_id,s.seller_id,s.seller_order_id
            """, connection);
        command.Parameters.AddWithValue(window.StartsAtInclusive);
        command.Parameters.AddWithValue(window.EndsAtExclusive);
        var splits = new List<CapturedSellerSplit>();
        await using var rows = await command.ExecuteReaderAsync(cancellationToken);
        while (await rows.ReadAsync(cancellationToken))
        {
            splits.Add(new(rows.GetGuid(0), rows.GetGuid(1), rows.GetInt64(2), rows.GetInt64(3),
                rows.GetString(4), rows.GetFieldValue<DateTimeOffset>(5), rows.GetGuid(6), rows.GetString(7),
                rows.GetInt64(8), rows.GetInt64(9), rows.GetInt64(10)));
        }
        return splits;
    }

    public async Task<SettlementSimulationView?> GetByWindowAsync(DateOnly startDate, DateOnly endDate,
        CancellationToken cancellationToken)
    {
        await using var connection = await database.OpenConnectionAsync(cancellationToken);
        var runId = await ReadRunIdAsync(connection, null, startDate, endDate, cancellationToken);
        return runId is null ? null : await ReadRunAsync(connection, null, runId.Value, cancellationToken);
    }

    public async Task RecordReplayAsync(Guid runId, string actorId, string? correlationId,
        CancellationToken cancellationToken)
    {
        await using var connection = await database.OpenConnectionAsync(cancellationToken);
        await InsertAuditAsync(connection, null, runId, actorId, "run-replayed", correlationId, cancellationToken);
    }

    internal async Task<SettlementSimulationResult> CreateOrReplayAsync(SettlementSimulationMaterial material,
        CancellationToken cancellationToken)
    {
        await using var connection = await database.OpenConnectionAsync(cancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken);
        var lockKey = $"{material.Window.StartDate:yyyy-MM-dd}/{material.Window.EndDate:yyyy-MM-dd}";
        await using (var takeLock = new NpgsqlCommand("SELECT pg_advisory_xact_lock(hashtextextended($1,0))", connection, transaction))
        {
            takeLock.Parameters.AddWithValue(lockKey);
            await takeLock.ExecuteNonQueryAsync(cancellationToken);
        }

        var existingId = await ReadRunIdAsync(connection, transaction, material.Window.StartDate,
            material.Window.EndDate, cancellationToken);
        if (existingId is not null)
        {
            await InsertAuditAsync(connection, transaction, existingId.Value, material.GeneratedBy,
                "run-replayed", null, cancellationToken);
            var existing = await ReadRunAsync(connection, transaction, existingId.Value, cancellationToken)
                ?? throw new InvalidOperationException("The idempotent settlement simulation is missing.");
            await transaction.CommitAsync(cancellationToken);
            return new(existing, true);
        }

        var runId = Guid.NewGuid();
        await using (var insert = new NpgsqlCommand("""
            INSERT INTO settlement_simulation_runs
                (id,window_start_date,window_end_date,time_zone,starts_at_inclusive,ends_at_exclusive,currency,
                 commission_rate_basis_points,commission_total_minor,commission_policy,post_first_year_policy,
                 provider_fees_calculated,provider_fees_deducted,money_transfer_executed,gross_captured_minor,
                 unallocated_delivery_minor,
                 generated_by,generated_at)
            VALUES ($1,$2,$3,$4,$5,$6,'TRY',0,0,$7,$8,false,false,false,$9,$10,$11,$12)
            """, connection, transaction))
        {
            insert.Parameters.AddWithValue(runId);
            insert.Parameters.AddWithValue(material.Window.StartDate);
            insert.Parameters.AddWithValue(material.Window.EndDate);
            insert.Parameters.AddWithValue(material.Window.TimeZone.Id);
            insert.Parameters.AddWithValue(material.Window.StartsAtInclusive);
            insert.Parameters.AddWithValue(material.Window.EndsAtExclusive);
            insert.Parameters.AddWithValue(SettlementSimulationApplication.CommissionPolicy);
            insert.Parameters.AddWithValue(SettlementSimulationApplication.PostFirstYearPolicy);
            insert.Parameters.AddWithValue(material.GrossCapturedMinor);
            insert.Parameters.AddWithValue(material.UnallocatedDeliveryMinor);
            insert.Parameters.AddWithValue(material.GeneratedBy);
            insert.Parameters.AddWithValue(material.GeneratedAt);
            await insert.ExecuteNonQueryAsync(cancellationToken);
        }

        foreach (var seller in material.Sellers)
        {
            await using var insert = new NpgsqlCommand("""
                INSERT INTO settlement_simulation_sellers
                    (run_id,seller_id,gross_captured_minor,commission_minor,gross_before_unknown_provider_fees_minor,seller_order_count)
                VALUES ($1,$2,$3,0,$3,$4)
                """, connection, transaction);
            insert.Parameters.AddWithValue(runId);
            insert.Parameters.AddWithValue(seller.SellerId);
            insert.Parameters.AddWithValue(seller.GrossCapturedMinor);
            insert.Parameters.AddWithValue(seller.SellerOrderCount);
            await insert.ExecuteNonQueryAsync(cancellationToken);
        }
        foreach (var order in material.Orders)
        {
            await using var insert = new NpgsqlCommand("""
                INSERT INTO settlement_simulation_orders
                    (run_id,order_id,captured_at,gross_captured_minor,unallocated_delivery_minor,currency,return_review_required)
                VALUES ($1,$2,$3,$4,$5,'TRY',$6)
                """, connection, transaction);
            insert.Parameters.AddWithValue(runId);
            insert.Parameters.AddWithValue(order.OrderId);
            insert.Parameters.AddWithValue(order.CapturedAt);
            insert.Parameters.AddWithValue(order.GrossCapturedMinor);
            insert.Parameters.AddWithValue(order.UnallocatedDeliveryMinor);
            insert.Parameters.AddWithValue(order.ReturnReviewRequired);
            await insert.ExecuteNonQueryAsync(cancellationToken);
        }
        foreach (var split in material.Splits)
        {
            await using var insert = new NpgsqlCommand("""
                INSERT INTO settlement_simulation_seller_orders
                    (run_id,seller_order_id,order_id,seller_id,attempt_id,gross_captured_minor,commission_minor)
                VALUES ($1,$2,$3,$4,$5,$6,0)
                """, connection, transaction);
            insert.Parameters.AddWithValue(runId);
            insert.Parameters.AddWithValue(split.SellerOrderId);
            insert.Parameters.AddWithValue(split.OrderId);
            insert.Parameters.AddWithValue(split.SellerId);
            insert.Parameters.AddWithValue(split.AttemptId);
            insert.Parameters.AddWithValue(split.GrossAmountMinor);
            await insert.ExecuteNonQueryAsync(cancellationToken);
        }

        await InsertAuditAsync(connection, transaction, runId, material.GeneratedBy,
            "run-created", null, cancellationToken);
        var created = await ReadRunAsync(connection, transaction, runId, cancellationToken)
            ?? throw new InvalidOperationException("The created settlement simulation could not be read.");
        await transaction.CommitAsync(cancellationToken);
        return new(created, false);
    }

    private static async Task<Guid?> ReadRunIdAsync(NpgsqlConnection connection, NpgsqlTransaction? transaction,
        DateOnly startDate, DateOnly endDate, CancellationToken cancellationToken)
    {
        await using var command = new NpgsqlCommand("""
            SELECT id FROM settlement_simulation_runs WHERE window_start_date=$1 AND window_end_date=$2
            """, connection, transaction);
        command.Parameters.Add(new NpgsqlParameter { NpgsqlDbType = NpgsqlDbType.Date, Value = startDate });
        command.Parameters.Add(new NpgsqlParameter { NpgsqlDbType = NpgsqlDbType.Date, Value = endDate });
        var result = await command.ExecuteScalarAsync(cancellationToken);
        return result is Guid id ? id : null;
    }

    private static async Task<SettlementSimulationView?> ReadRunAsync(NpgsqlConnection connection,
        NpgsqlTransaction? transaction, Guid runId, CancellationToken cancellationToken)
    {
        SettlementWindowView window;
        DateTimeOffset generatedAt;
        string generatedBy;
        string currency;
        long gross;
        long unallocatedDelivery;
        int commissionBps;
        long commissionTotal;
        string commissionPolicy;
        string postFirstYearPolicy;
        bool providerFeesCalculated;
        bool providerFeesDeducted;
        bool transferExecuted;
        await using (var command = new NpgsqlCommand("""
            SELECT window_start_date,window_end_date,time_zone,starts_at_inclusive,ends_at_exclusive,
                   generated_at,generated_by,currency,gross_captured_minor,commission_rate_basis_points,
                   unallocated_delivery_minor,
                   commission_total_minor,commission_policy,post_first_year_policy,provider_fees_calculated,
                   provider_fees_deducted,money_transfer_executed
            FROM settlement_simulation_runs WHERE id=$1
            """, connection, transaction))
        {
            command.Parameters.AddWithValue(runId);
            await using var row = await command.ExecuteReaderAsync(cancellationToken);
            if (!await row.ReadAsync(cancellationToken)) return null;
            window = new(row.GetFieldValue<DateOnly>(0), row.GetFieldValue<DateOnly>(1), row.GetString(2),
                row.GetFieldValue<DateTimeOffset>(3), row.GetFieldValue<DateTimeOffset>(4));
            generatedAt = row.GetFieldValue<DateTimeOffset>(5);
            generatedBy = row.GetString(6);
            currency = row.GetString(7);
            gross = row.GetInt64(8);
            commissionBps = row.GetInt32(9);
            unallocatedDelivery = row.GetInt64(10);
            commissionTotal = row.GetInt64(11);
            commissionPolicy = row.GetString(12);
            postFirstYearPolicy = row.GetString(13);
            providerFeesCalculated = row.GetBoolean(14);
            providerFeesDeducted = row.GetBoolean(15);
            transferExecuted = row.GetBoolean(16);
        }

        var sellers = new List<SettlementSellerView>();
        await using (var command = new NpgsqlCommand("""
            SELECT seller_id,gross_captured_minor,commission_minor,gross_before_unknown_provider_fees_minor,seller_order_count
            FROM settlement_simulation_sellers WHERE run_id=$1 ORDER BY seller_id
            """, connection, transaction))
        {
            command.Parameters.AddWithValue(runId);
            await using var rows = await command.ExecuteReaderAsync(cancellationToken);
            while (await rows.ReadAsync(cancellationToken))
                sellers.Add(new(rows.GetString(0), rows.GetInt64(1), rows.GetInt64(2), rows.GetInt64(3), rows.GetInt32(4)));
        }

        var orders = new List<SettlementOrderView>();
        await using (var command = new NpgsqlCommand("""
            SELECT order_id,captured_at,gross_captured_minor,unallocated_delivery_minor,currency,return_review_required
            FROM settlement_simulation_orders WHERE run_id=$1 ORDER BY order_id
            """, connection, transaction))
        {
            command.Parameters.AddWithValue(runId);
            await using var rows = await command.ExecuteReaderAsync(cancellationToken);
            while (await rows.ReadAsync(cancellationToken))
                orders.Add(new(rows.GetGuid(0), rows.GetFieldValue<DateTimeOffset>(1), rows.GetInt64(2),
                    rows.GetInt64(3), rows.GetString(4), rows.GetBoolean(5)));
        }

        var commission = new SettlementCommissionView(commissionBps, commissionBps / 100m,
            commissionTotal, commissionPolicy, postFirstYearPolicy);
        var fees = new SettlementProviderFeeView(providerFeesCalculated, providerFeesDeducted,
            "provider_fee_allocation_unresolved");
        return new(runId, "simulated_snapshot", window, generatedAt, generatedBy, currency, gross,
            unallocatedDelivery,
            commission, fees, transferExecuted, orders.Count, sellers.Count, sellers, orders);
    }

    private static async Task InsertAuditAsync(NpgsqlConnection connection, NpgsqlTransaction? transaction,
        Guid runId, string actorId, string action, string? correlationId, CancellationToken cancellationToken)
    {
        await using var command = new NpgsqlCommand("""
            INSERT INTO settlement_simulation_audit_events(id,run_id,actor_id,action,correlation_id)
            VALUES ($1,$2,$3,$4,$5)
            """, connection, transaction);
        command.Parameters.AddWithValue(Guid.NewGuid());
        command.Parameters.AddWithValue(runId);
        command.Parameters.AddWithValue(actorId);
        command.Parameters.AddWithValue(action);
        command.Parameters.AddWithValue((object?)correlationId ?? DBNull.Value);
        await command.ExecuteNonQueryAsync(cancellationToken);
    }
}
