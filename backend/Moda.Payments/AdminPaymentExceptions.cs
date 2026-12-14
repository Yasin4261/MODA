using System.Text.Json;
using Npgsql;
using NpgsqlTypes;

namespace Moda.Payments;

public sealed record PaymentExceptionItem(Guid AttemptId, Guid OrderId, string Provider,
    string Status, long AmountMinor, string Currency, DateTimeOffset CapturedAt,
    DateTimeOffset UpdatedAt, string? EventId, string? RejectionCode);

public sealed record PaymentExceptionPage(PaymentExceptionItem[] Items, string? NextCursor, int Limit);

public sealed record PaymentExceptionCursor(DateTimeOffset UpdatedAt, Guid AttemptId);

public sealed record PaymentExceptionAuditContext(string ActorId, string ActorType,
    string CaseReference, string ReasonCode, string CorrelationId, string Outcome, int ResultCount);

public sealed class AdminPaymentExceptionsApplication(PaymentExceptionStore store)
{
    public const string Capability = "payments.reconciliation.read";
    public const string LateCaptureReview = "late_capture_review";
    public const string InvalidCaseContext = "invalid_case_context";
    public const string InvalidReasonCode = "invalid_reason_code";
    public const string InvalidPagination = "invalid_pagination";
    public const string MissingRequestMarker = "missing_request_marker";
    public const string DeniedRoleOrGrant = "denied_role_or_grant";
    public const int DefaultLimit = 25;
    public const int MaximumLimit = 50;

    public async Task<PaymentExceptionPage> ReadAsync(int? requestedLimit, string? cursorText,
        PaymentExceptionAuditContext audit, CancellationToken cancellationToken)
    {
        ValidateAuditContext(audit, "succeeded");
        var limit = requestedLimit ?? DefaultLimit;
        if (limit is < 1 or > MaximumLimit)
        {
            await RecordDeniedReadAsync(audit with
            {
                ReasonCode = InvalidPagination,
                Outcome = "denied",
                ResultCount = 0,
            }, cancellationToken);
            throw new PaymentsFailure(400, "invalid_payment_exception_limit",
                $"The result limit must be between 1 and {MaximumLimit}.");
        }
        if (!TryDecodeCursor(cursorText, out var cursor))
        {
            await RecordDeniedReadAsync(audit with
            {
                ReasonCode = InvalidPagination,
                Outcome = "denied",
                ResultCount = 0,
            }, cancellationToken);
            throw new PaymentsFailure(400, "invalid_payment_exception_cursor", "The payment exception cursor is invalid.");
        }
        return await store.ReadAsync(limit, cursor, audit, cancellationToken);
    }

    public Task RecordDeniedReadAsync(PaymentExceptionAuditContext audit, CancellationToken cancellationToken)
    {
        ValidateAuditContext(audit, "denied");
        return store.RecordDeniedReadAsync(audit, cancellationToken);
    }

    private static bool TryDecodeCursor(string? value, out PaymentExceptionCursor? cursor)
    {
        cursor = null;
        if (string.IsNullOrEmpty(value)) return true;
        if (value.Length > 256) return false;
        try
        {
            var base64 = value.Replace('-', '+').Replace('_', '/');
            base64 += new string('=', (4 - base64.Length % 4) % 4);
            cursor = JsonSerializer.Deserialize<PaymentExceptionCursor>(Convert.FromBase64String(base64));
            if (cursor is null || cursor.UpdatedAt == default || cursor.AttemptId == Guid.Empty)
            {
                cursor = null;
                return false;
            }
            return true;
        }
        catch (Exception exception) when (exception is FormatException or JsonException)
        {
            cursor = null;
            return false;
        }
    }

    private static void ValidateAuditContext(PaymentExceptionAuditContext audit, string outcome)
    {
        if (string.IsNullOrWhiteSpace(audit.ActorId) || audit.ActorId.Length > 450 || audit.ActorId.Any(char.IsControl) ||
            audit.ActorType is not ("admin" or "seller" or "customer" or "anonymous" or "other") ||
            !ValidCaseReference(audit.CaseReference) || !ValidReasonCode(audit.ReasonCode, outcome) ||
            string.IsNullOrWhiteSpace(audit.CorrelationId) || audit.CorrelationId.Length > 128 ||
            audit.CorrelationId.Any(char.IsControl) || audit.Outcome != outcome || audit.ResultCount is < 0 or > MaximumLimit)
            throw new PaymentsFailure(400, "invalid_payment_exception_audit", "The payment exception access audit context is invalid.");
    }

    public static bool ValidCaseReference(string? value) =>
        value is { Length: >= 3 and <= 64 } && IsAsciiAlphaNumeric(value[0]) && IsAsciiAlphaNumeric(value[^1]) &&
        value.All(character => IsAsciiAlphaNumeric(character) || character is '-' or '_' or '.') &&
        !ContainsPaymentNumberLikeSequence(value);

    public static bool ValidReasonCode(string? value, string outcome) => outcome == "succeeded"
        ? value == LateCaptureReview
        : ValidDeniedReasonCode(value);

    public static bool ValidDeniedReasonCode(string? value) => value is
        InvalidCaseContext or InvalidReasonCode or InvalidPagination or MissingRequestMarker or DeniedRoleOrGrant;

    private static bool IsAsciiAlphaNumeric(char value) =>
        value is >= 'a' and <= 'z' or >= 'A' and <= 'Z' or >= '0' and <= '9';

    private static bool ContainsPaymentNumberLikeSequence(string value)
    {
        var sequenceDigits = 0;
        for (var index = 0; index < value.Length; index++)
        {
            var character = value[index];
            if (character is >= '0' and <= '9')
            {
                if (++sequenceDigits >= 12) return true;
                continue;
            }
            if ((character is '-' or '_' or '.') && index > 0 && index + 1 < value.Length &&
                IsAsciiDigit(value[index - 1]) && IsAsciiDigit(value[index + 1])) continue;
            sequenceDigits = 0;
        }
        return false;
    }

    private static bool IsAsciiDigit(char value) => value is >= '0' and <= '9';
}

public sealed class PaymentExceptionStore(NpgsqlDataSource database)
{
    public async Task<PaymentExceptionPage> ReadAsync(int limit, PaymentExceptionCursor? cursor,
        PaymentExceptionAuditContext audit, CancellationToken cancellationToken)
    {
        await using var connection = await database.OpenConnectionAsync(cancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken);
        var rows = new List<PaymentExceptionItem>(limit + 1);
        await using (var command = new NpgsqlCommand("""
            SELECT a.id,a.order_id,a.provider,a.status,a.amount_minor,a.currency,a.captured_at,a.updated_at,
                   e.event_id,e.rejection_code
            FROM payment_attempts a
            LEFT JOIN LATERAL (
                SELECT event_id,rejection_code
                FROM payment_events
                WHERE attempt_id=a.id AND outcome='captured'
                ORDER BY received_at DESC,event_id DESC
                LIMIT 1
            ) e ON true
            WHERE a.provider='local_simulator' AND a.status='reconciliation_required'
              AND ($1::timestamptz IS NULL OR (a.updated_at,a.id)<($1,$2))
            ORDER BY a.updated_at DESC,a.id DESC
            LIMIT $3
            """, connection, transaction))
        {
            command.Parameters.Add(new NpgsqlParameter
            {
                NpgsqlDbType = NpgsqlDbType.TimestampTz,
                Value = (object?)cursor?.UpdatedAt ?? DBNull.Value,
            });
            command.Parameters.Add(new NpgsqlParameter
            {
                NpgsqlDbType = NpgsqlDbType.Uuid,
                Value = (object?)cursor?.AttemptId ?? DBNull.Value,
            });
            command.Parameters.AddWithValue(limit + 1);
            await using var result = await command.ExecuteReaderAsync(cancellationToken);
            while (await result.ReadAsync(cancellationToken))
            {
                rows.Add(new(result.GetGuid(0), result.GetGuid(1), result.GetString(2), result.GetString(3),
                    result.GetInt64(4), result.GetString(5), result.GetFieldValue<DateTimeOffset>(6),
                    result.GetFieldValue<DateTimeOffset>(7), result.IsDBNull(8) ? null : result.GetString(8),
                    result.IsDBNull(9) ? null : result.GetString(9)));
            }
        }

        var hasMore = rows.Count > limit;
        if (hasMore) rows.RemoveAt(rows.Count - 1);
        var nextCursor = hasMore && rows.Count > 0 ? EncodeCursor(rows[^1]) : null;
        await InsertAuditAsync(connection, transaction, audit with { ResultCount = rows.Count }, cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        return new(rows.ToArray(), nextCursor, limit);
    }

    public async Task RecordDeniedReadAsync(PaymentExceptionAuditContext audit, CancellationToken cancellationToken)
    {
        await using var connection = await database.OpenConnectionAsync(cancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken);
        await InsertAuditAsync(connection, transaction, audit with { ResultCount = 0 }, cancellationToken);
        await transaction.CommitAsync(cancellationToken);
    }

    private static string EncodeCursor(PaymentExceptionItem item)
    {
        var bytes = JsonSerializer.SerializeToUtf8Bytes(new PaymentExceptionCursor(item.UpdatedAt, item.AttemptId));
        return Convert.ToBase64String(bytes).TrimEnd('=').Replace('+', '-').Replace('/', '_');
    }

    private static async Task InsertAuditAsync(NpgsqlConnection connection, NpgsqlTransaction transaction,
        PaymentExceptionAuditContext audit, CancellationToken cancellationToken)
    {
        await using var command = new NpgsqlCommand("""
            INSERT INTO payment_admin_audit_events
                (id,actor_id,actor_type,permission,action,target_type,scope_type,scope_id,
                 case_reference,reason_code,outcome,correlation_id,result_count)
            VALUES($1,$2,$3,'payments.reconciliation.read','payment-exception-list-read',
                   'payment-exception-list','global','*',$4,$5,$6,$7,$8)
            """, connection, transaction);
        command.Parameters.AddWithValue(Guid.NewGuid());
        command.Parameters.AddWithValue(audit.ActorId);
        command.Parameters.AddWithValue(audit.ActorType);
        command.Parameters.AddWithValue(audit.CaseReference);
        command.Parameters.AddWithValue(audit.ReasonCode);
        command.Parameters.AddWithValue(audit.Outcome);
        command.Parameters.AddWithValue(audit.CorrelationId);
        command.Parameters.AddWithValue(audit.ResultCount);
        await command.ExecuteNonQueryAsync(cancellationToken);
    }
}
