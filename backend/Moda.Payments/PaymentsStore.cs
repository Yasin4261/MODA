using System.Data;
using Npgsql;

namespace Moda.Payments;

public sealed class PaymentsStore(NpgsqlDataSource database)
{
    public async Task<PaymentAttemptCreated> CreateAttemptAsync(CreatePaymentAttemptRequest input, string fingerprint,
        CancellationToken cancellationToken)
    {
        await using var connection = await database.OpenConnectionAsync(cancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken);
        await using (var keyLock = new NpgsqlCommand(
            "SELECT pg_advisory_xact_lock(hashtextextended($1, 0))", connection, transaction))
        {
            keyLock.Parameters.AddWithValue($"{input.CustomerId}\n{input.IdempotencyKey}");
            await keyLock.ExecuteNonQueryAsync(cancellationToken);
        }
        await using (var expire = new NpgsqlCommand("""
            UPDATE payment_attempts SET status='failed',updated_at=clock_timestamp()
            WHERE order_id=$1 AND status='pending' AND expires_at<=clock_timestamp()
            """, connection, transaction))
        {
            expire.Parameters.AddWithValue(input.OrderId);
            await expire.ExecuteNonQueryAsync(cancellationToken);
        }

        var sameKeyAttempt = await ReadAttemptByCustomerAndKeyAsync(connection, transaction,
            input.CustomerId, input.IdempotencyKey, cancellationToken);
        if (sameKeyAttempt is not null)
        {
            if (sameKeyAttempt.OrderId != input.OrderId || sameKeyAttempt.Fingerprint != fingerprint)
                throw new PaymentsFailure(409, "idempotency_key_reused", "This payment idempotency key was used with different order data.");
            var replayView = await ReadViewAsync(connection, transaction, sameKeyAttempt, cancellationToken);
            await transaction.CommitAsync(cancellationToken);
            return new(replayView, true);
        }

        await using (var active = new NpgsqlCommand("""
            SELECT EXISTS(
                SELECT 1 FROM payment_attempts
                WHERE order_id=$1 AND status IN ('pending','captured','reconciliation_required')
            )
            """, connection, transaction))
        {
            active.Parameters.AddWithValue(input.OrderId);
            if (await active.ExecuteScalarAsync(cancellationToken) is true)
                throw new PaymentsFailure(409, "payment_attempt_in_progress", "The order already has an active or captured payment attempt.");
        }

        Guid? insertedId;
        await using (var insert = new NpgsqlCommand("""
            INSERT INTO payment_attempts
                (id,order_id,customer_id,idempotency_key,request_fingerprint,provider,status,amount_minor,
                 non_seller_amount_minor,currency,expires_at)
            VALUES($1,$2,$3,$4,$5,'local_simulator','pending',$6,$7,$8,$9)
            ON CONFLICT(customer_id,idempotency_key) DO NOTHING
            RETURNING id
            """, connection, transaction))
        {
            insert.Parameters.AddWithValue(Guid.NewGuid());
            insert.Parameters.AddWithValue(input.OrderId);
            insert.Parameters.AddWithValue(input.CustomerId);
            insert.Parameters.AddWithValue(input.IdempotencyKey);
            insert.Parameters.AddWithValue(fingerprint);
            insert.Parameters.AddWithValue(input.AmountMinor);
            insert.Parameters.AddWithValue(input.NonSellerAmountMinor);
            insert.Parameters.AddWithValue(input.Currency);
            insert.Parameters.AddWithValue(input.ExpiresAt);
            insertedId = await insert.ExecuteScalarAsync(cancellationToken) as Guid?;
        }

        if (insertedId is null)
        {
            var existing = await ReadAttemptByCustomerAndKeyAsync(connection, transaction,
                input.CustomerId, input.IdempotencyKey, cancellationToken);
            if (existing is null)
                throw new PaymentsFailure(409, "payment_attempt_in_progress", "The order already has an active or captured payment attempt.");
            if (existing.OrderId != input.OrderId || existing.Fingerprint != fingerprint)
                throw new PaymentsFailure(409, "idempotency_key_reused", "The order already has a different payment attempt.");
            var replayView = await ReadViewAsync(connection, transaction, existing, cancellationToken);
            await transaction.CommitAsync(cancellationToken);
            return new(replayView, true);
        }

        foreach (var split in input.SellerSplits)
        {
            await using var addSplit = new NpgsqlCommand("""
                INSERT INTO payment_seller_splits
                    (attempt_id,seller_order_id,seller_id,gross_amount_minor,commission_amount_minor,seller_amount_minor)
                VALUES($1,$2,$3,$4,0,$4)
                """, connection, transaction);
            addSplit.Parameters.AddWithValue(insertedId.Value);
            addSplit.Parameters.AddWithValue(split.SellerOrderId);
            addSplit.Parameters.AddWithValue(split.SellerId);
            addSplit.Parameters.AddWithValue(split.AmountMinor);
            await addSplit.ExecuteNonQueryAsync(cancellationToken);
        }

        var created = new PaymentAttemptData(insertedId.Value, input.OrderId, input.CustomerId,
            input.IdempotencyKey, fingerprint, input.AmountMinor, input.NonSellerAmountMinor,
            input.Currency, "pending", input.ExpiresAt);
        var view = await ReadViewAsync(connection, transaction, created, cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        return new(view, false);
    }

    public async Task<PaymentAttemptView?> GetAttemptAsync(Guid attemptId, CancellationToken cancellationToken)
    {
        await using var connection = await database.OpenConnectionAsync(cancellationToken);
        var attempt = await ReadAttemptByIdAsync(connection, null, attemptId, cancellationToken);
        return attempt is null ? null : await ReadViewAsync(connection, null, attempt, cancellationToken);
    }

    public async Task<PaymentOrderTimeline> ReadAdminOrderTimelineAsync(Guid orderId,
        AdminOrderTimelineAuditContext audit, CancellationToken cancellationToken)
    {
        await using var connection = await database.OpenConnectionAsync(cancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(IsolationLevel.RepeatableRead, cancellationToken);
        var attempts = new List<PaymentOrderTimelineAttempt>();
        await using (var command = new NpgsqlCommand("""
            SELECT id,status,amount_minor,currency,created_at,updated_at,captured_at
            FROM payment_attempts
            WHERE order_id=$1 AND provider='local_simulator'
            ORDER BY created_at,id
            """, connection, transaction))
        {
            command.Parameters.AddWithValue(orderId);
            await using var rows = await command.ExecuteReaderAsync(cancellationToken);
            while (await rows.ReadAsync(cancellationToken))
                attempts.Add(new PaymentOrderTimelineAttempt(rows.GetGuid(0), rows.GetString(1), rows.GetInt64(2),
                    rows.GetString(3), rows.GetFieldValue<DateTimeOffset>(4), rows.GetFieldValue<DateTimeOffset>(5),
                    rows.IsDBNull(6) ? null : rows.GetFieldValue<DateTimeOffset>(6)));
        }

        var events = new List<PaymentOrderTimelineEvent>();
        await using (var command = new NpgsqlCommand("""
            SELECT e.attempt_id,e.outcome,e.status,e.received_at,e.processed_at
            FROM payment_events e
            JOIN payment_attempts a ON a.id=e.attempt_id
            WHERE a.order_id=$1 AND a.provider='local_simulator'
            ORDER BY e.received_at,e.attempt_id
            """, connection, transaction))
        {
            command.Parameters.AddWithValue(orderId);
            await using var rows = await command.ExecuteReaderAsync(cancellationToken);
            while (await rows.ReadAsync(cancellationToken))
                events.Add(new PaymentOrderTimelineEvent(rows.GetGuid(0), rows.GetString(1), rows.GetString(2),
                    rows.GetFieldValue<DateTimeOffset>(3),
                    rows.IsDBNull(4) ? null : rows.GetFieldValue<DateTimeOffset>(4)));
        }

        var result = new PaymentOrderTimeline(attempts, events);
        await InsertAdminOrderTimelineAuditAsync(connection, transaction, audit, "succeeded",
            AdminPaymentOrderTimelineApplication.SyntheticReview, attempts.Count + events.Count, cancellationToken);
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
            INSERT INTO payments_admin_order_timeline_audit_events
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

    public async Task<PreparedPaymentEvent> PrepareEventAsync(PaymentEventInput input, string payloadHash,
        CancellationToken cancellationToken)
    {
        await using var connection = await database.OpenConnectionAsync(cancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken);
        var attempt = await ReadAttemptByIdAsync(connection, transaction, input.AttemptId, cancellationToken, forUpdate: true);
        if (attempt is null)
        {
            await transaction.CommitAsync(cancellationToken);
            return new("not_found", null, null, "payment_attempt_not_found", false);
        }

        string? existingHash = null;
        Guid existingAttemptId = Guid.Empty;
        string? existingStatus = null;
        string? existingCode = null;
        await using (var existing = new NpgsqlCommand("""
            SELECT payload_hash,attempt_id,status,rejection_code
            FROM payment_events WHERE event_id=$1 FOR UPDATE
            """, connection, transaction))
        {
            existing.Parameters.AddWithValue(input.EventId);
            await using var row = await existing.ExecuteReaderAsync(cancellationToken);
            if (await row.ReadAsync(cancellationToken))
            {
                existingHash = row.GetString(0);
                existingAttemptId = row.GetGuid(1);
                existingStatus = row.GetString(2);
                existingCode = row.IsDBNull(3) ? null : row.GetString(3);
            }
        }
        if (existingHash is not null)
        {
            if (!string.Equals(existingHash, payloadHash, StringComparison.Ordinal) || existingAttemptId != input.AttemptId)
            {
                await transaction.CommitAsync(cancellationToken);
                return new("rejected", attempt.AttemptId, attempt.OrderId, "event_id_reused", false);
            }
            await transaction.CommitAsync(cancellationToken);
            return new(existingStatus!, attempt.AttemptId, attempt.OrderId, existingCode,
                existingStatus == "processing");
        }

        if (input.AmountMinor != attempt.AmountMinor || !string.Equals(input.Currency, attempt.Currency, StringComparison.Ordinal))
        {
            await InsertEventAsync(connection, transaction, input, payloadHash, "rejected", "amount_or_currency_mismatch", cancellationToken);
            await transaction.CommitAsync(cancellationToken);
            return new("rejected", attempt.AttemptId, attempt.OrderId, "amount_or_currency_mismatch", false);
        }

        if (input.Outcome == "failed")
        {
            var failedStatus = attempt.Status == "pending" ? "processed" : "duplicate";
            if (attempt.Status == "pending")
            {
                await using var failAttempt = new NpgsqlCommand("""
                    UPDATE payment_attempts SET status='failed',updated_at=clock_timestamp()
                    WHERE id=$1 AND status='pending'
                    """, connection, transaction);
                failAttempt.Parameters.AddWithValue(attempt.AttemptId);
                await failAttempt.ExecuteNonQueryAsync(cancellationToken);
            }
            await InsertEventAsync(connection, transaction, input, payloadHash, failedStatus, null, cancellationToken);
            await transaction.CommitAsync(cancellationToken);
            return new(failedStatus, attempt.AttemptId, attempt.OrderId, null, false);
        }

        if (attempt.Status == "failed")
        {
            await using var lateFailedCapture = new NpgsqlCommand("""
                UPDATE payment_attempts
                SET status='reconciliation_required',captured_at=clock_timestamp(),updated_at=clock_timestamp()
                WHERE id=$1 AND status='failed'
                """, connection, transaction);
            lateFailedCapture.Parameters.AddWithValue(attempt.AttemptId);
            await lateFailedCapture.ExecuteNonQueryAsync(cancellationToken);
            await InsertEventAsync(connection, transaction, input, payloadHash, "rejected",
                "late_capture_after_failure", cancellationToken);
            await transaction.CommitAsync(cancellationToken);
            return new("rejected", attempt.AttemptId, attempt.OrderId, "late_capture_after_failure", false);
        }

        if (attempt.Status == "captured")
        {
            await InsertEventAsync(connection, transaction, input, payloadHash, "duplicate", null, cancellationToken);
            await transaction.CommitAsync(cancellationToken);
            return new("duplicate", attempt.AttemptId, attempt.OrderId, null, false);
        }

        await using (var unresolvedOrder = new NpgsqlCommand("""
            SELECT EXISTS(
                SELECT 1 FROM payment_attempts
                WHERE order_id=$1 AND id<>$2 AND status='reconciliation_required'
            )
            """, connection, transaction))
        {
            unresolvedOrder.Parameters.AddWithValue(attempt.OrderId);
            unresolvedOrder.Parameters.AddWithValue(attempt.AttemptId);
            if (await unresolvedOrder.ExecuteScalarAsync(cancellationToken) is true)
            {
                await InsertEventAsync(connection, transaction, input, payloadHash, "rejected",
                    "order_reconciliation_required", cancellationToken);
                await transaction.CommitAsync(cancellationToken);
                return new("rejected", attempt.AttemptId, attempt.OrderId,
                    "order_reconciliation_required", false);
            }
        }

        if ((attempt.Status is "pending" or "failed") && attempt.ExpiresAt <= DateTimeOffset.UtcNow)
        {
            await using var lateSuccess = new NpgsqlCommand("""
                UPDATE payment_attempts
                SET status='reconciliation_required',captured_at=COALESCE(captured_at,clock_timestamp()),updated_at=clock_timestamp()
                WHERE id=$1 AND status IN ('pending','failed')
                """, connection, transaction);
            lateSuccess.Parameters.AddWithValue(attempt.AttemptId);
            await lateSuccess.ExecuteNonQueryAsync(cancellationToken);
            await InsertEventAsync(connection, transaction, input, payloadHash, "rejected", "payment_attempt_expired", cancellationToken);
            await transaction.CommitAsync(cancellationToken);
            return new("rejected", attempt.AttemptId, attempt.OrderId, "payment_attempt_expired", false);
        }

        if (attempt.Status != "pending")
        {
            var code = "payment_attempt_not_pending";
            await InsertEventAsync(connection, transaction, input, payloadHash, "rejected", code, cancellationToken);
            await transaction.CommitAsync(cancellationToken);
            return new("rejected", attempt.AttemptId, attempt.OrderId, code, false);
        }

        await InsertEventAsync(connection, transaction, input, payloadHash, "processing", null, cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        return new("processing", attempt.AttemptId, attempt.OrderId, null, true);
    }

    public async Task<PaymentEventResult> CompleteEventAsync(PaymentEventInput input, bool checkoutConfirmed,
        string? rejectionCode, CancellationToken cancellationToken)
    {
        await using var connection = await database.OpenConnectionAsync(cancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken);
        var status = checkoutConfirmed ? "processed" : "rejected";
        if (checkoutConfirmed)
        {
            await using var capture = new NpgsqlCommand("""
                UPDATE payment_attempts SET status='captured',captured_at=COALESCE(captured_at,clock_timestamp()),updated_at=clock_timestamp()
                WHERE id=$1 AND status IN ('pending','reconciliation_required')
                """, connection, transaction);
            capture.Parameters.AddWithValue(input.AttemptId);
            var updated = await capture.ExecuteNonQueryAsync(cancellationToken);
            if (updated == 0)
            {
                await using var current = new NpgsqlCommand("SELECT status FROM payment_attempts WHERE id=$1", connection, transaction);
                current.Parameters.AddWithValue(input.AttemptId);
                var currentStatus = await current.ExecuteScalarAsync(cancellationToken) as string;
                if (currentStatus == "captured")
                    status = "processed";
                else
                {
                    status = "rejected";
                    rejectionCode ??= "payment_attempt_not_pending";
                }
            }
        }
        else
        {
            await using var reconcile = new NpgsqlCommand("""
                UPDATE payment_attempts SET status='reconciliation_required',captured_at=COALESCE(captured_at,clock_timestamp()),updated_at=clock_timestamp()
                WHERE id=$1 AND status='pending'
                """, connection, transaction);
            reconcile.Parameters.AddWithValue(input.AttemptId);
            await reconcile.ExecuteNonQueryAsync(cancellationToken);
            rejectionCode ??= "order_not_payable";
        }

        await using (var finish = new NpgsqlCommand("""
            UPDATE payment_events
            SET status=$1,rejection_code=$2,processed_at=clock_timestamp()
            WHERE event_id=$3 AND attempt_id=$4 AND status='processing'
            """, connection, transaction))
        {
            finish.Parameters.AddWithValue(status);
            finish.Parameters.AddWithValue((object?)rejectionCode ?? DBNull.Value);
            finish.Parameters.AddWithValue(input.EventId);
            finish.Parameters.AddWithValue(input.AttemptId);
            await finish.ExecuteNonQueryAsync(cancellationToken);
        }
        var orderId = await ReadOrderIdAsync(connection, transaction, input.AttemptId, cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        return new(status, input.AttemptId, orderId, rejectionCode);
    }

    private static async Task InsertEventAsync(NpgsqlConnection connection, NpgsqlTransaction transaction,
        PaymentEventInput input, string payloadHash, string status, string? rejectionCode, CancellationToken cancellationToken)
    {
        await using var insert = new NpgsqlCommand("""
            INSERT INTO payment_events(event_id,attempt_id,payload_hash,amount_minor,currency,outcome,status,rejection_code)
            VALUES($1,$2,$3,$4,$5,$6,$7,$8)
            """, connection, transaction);
        insert.Parameters.AddWithValue(input.EventId);
        insert.Parameters.AddWithValue(input.AttemptId);
        insert.Parameters.AddWithValue(payloadHash);
        insert.Parameters.AddWithValue(input.AmountMinor);
        insert.Parameters.AddWithValue(input.Currency);
        insert.Parameters.AddWithValue(input.Outcome);
        insert.Parameters.AddWithValue(status);
        insert.Parameters.AddWithValue((object?)rejectionCode ?? DBNull.Value);
        await insert.ExecuteNonQueryAsync(cancellationToken);
    }

    private static async Task<Guid?> ReadOrderIdAsync(NpgsqlConnection connection, NpgsqlTransaction? transaction,
        Guid attemptId, CancellationToken cancellationToken)
    {
        await using var command = new NpgsqlCommand("SELECT order_id FROM payment_attempts WHERE id=$1", connection, transaction);
        command.Parameters.AddWithValue(attemptId);
        var value = await command.ExecuteScalarAsync(cancellationToken);
        return value is Guid orderId ? orderId : null;
    }

    private static async Task<PaymentAttemptData?> ReadAttemptByCustomerAndKeyAsync(NpgsqlConnection connection,
        NpgsqlTransaction transaction, string customerId, string idempotencyKey, CancellationToken cancellationToken)
    {
        await using var command = new NpgsqlCommand("""
            SELECT id,order_id,customer_id,idempotency_key,request_fingerprint,amount_minor,non_seller_amount_minor,
                   currency,status,expires_at
            FROM payment_attempts WHERE customer_id=$1 AND idempotency_key=$2 FOR UPDATE
            """, connection, transaction);
        command.Parameters.AddWithValue(customerId);
        command.Parameters.AddWithValue(idempotencyKey);
        await using var row = await command.ExecuteReaderAsync(cancellationToken);
        if (!await row.ReadAsync(cancellationToken)) return null;
        return new PaymentAttemptData(row.GetGuid(0), row.GetGuid(1), row.GetString(2), row.GetString(3),
            row.GetString(4), row.GetInt64(5), row.GetInt64(6), row.GetString(7), row.GetString(8),
            new DateTimeOffset(row.GetDateTime(9)));
    }

    private static async Task<PaymentAttemptData?> ReadAttemptByIdAsync(NpgsqlConnection connection,
        NpgsqlTransaction? transaction, Guid attemptId, CancellationToken cancellationToken, bool forUpdate = false) =>
        await ReadAttemptAsync(connection, transaction, $"WHERE id=$1{(forUpdate ? " FOR UPDATE" : string.Empty)}", attemptId, cancellationToken);

    private static async Task<PaymentAttemptData?> ReadAttemptAsync(NpgsqlConnection connection, NpgsqlTransaction? transaction,
        string predicate, Guid key, CancellationToken cancellationToken)
    {
        await using var command = new NpgsqlCommand($"""
            SELECT id,order_id,customer_id,idempotency_key,request_fingerprint,amount_minor,non_seller_amount_minor,
                   currency,status,expires_at
            FROM payment_attempts {predicate}
            """, connection, transaction);
        command.Parameters.AddWithValue(key);
        await using var row = await command.ExecuteReaderAsync(cancellationToken);
        if (!await row.ReadAsync(cancellationToken)) return null;
        return new PaymentAttemptData(row.GetGuid(0), row.GetGuid(1), row.GetString(2), row.GetString(3),
            row.GetString(4), row.GetInt64(5), row.GetInt64(6), row.GetString(7), row.GetString(8),
            new DateTimeOffset(row.GetDateTime(9)));
    }

    private static async Task<PaymentAttemptView> ReadViewAsync(NpgsqlConnection connection, NpgsqlTransaction? transaction,
        PaymentAttemptData attempt, CancellationToken cancellationToken)
    {
        var splits = new List<PaymentSellerSplitView>();
        await using var command = new NpgsqlCommand("""
            SELECT seller_order_id,seller_id,gross_amount_minor,commission_amount_minor,seller_amount_minor
            FROM payment_seller_splits WHERE attempt_id=$1 ORDER BY seller_id,seller_order_id
            """, connection, transaction);
        command.Parameters.AddWithValue(attempt.AttemptId);
        await using var rows = await command.ExecuteReaderAsync(cancellationToken);
        while (await rows.ReadAsync(cancellationToken))
            splits.Add(new(rows.GetGuid(0), rows.GetString(1), rows.GetInt64(2), rows.GetInt64(3), rows.GetInt64(4)));
        return new(attempt.AttemptId, attempt.OrderId, attempt.Status, attempt.AmountMinor,
            attempt.NonSellerAmountMinor, attempt.Currency, "local_simulator", attempt.ExpiresAt, splits.ToArray());
    }
}
