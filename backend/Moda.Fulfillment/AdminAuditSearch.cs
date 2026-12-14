using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Npgsql;
using NpgsqlTypes;

namespace Moda.Fulfillment;

public sealed record AdminAuditFilters(string? ActorId, string? Action, string? TargetType,
    string? TargetId, string? Outcome, string? CorrelationId, DateTimeOffset From,
    DateTimeOffset Until, int Limit);
public sealed record AdminAuditSearchContext(bool RequestMarkerPresent, string? ActorId,
    string? ActorType, string? Capability, string? CaseReference, string? ReasonCode,
    string? CorrelationId);
public sealed record AdminAuditSearchItem(Guid Id, DateTimeOffset CreatedAt, string? ActorId,
    string ActorType, string? Permission, string Action, string TargetType, string? TargetId,
    string? ScopeType, string? ScopeId, string? Reason, string Outcome, string? CorrelationId);
public sealed record AdminAuditSearchPage(IReadOnlyList<AdminAuditSearchItem> Items, string? NextCursor);

public interface IAdminAuditSearchPort
{
    Task<AdminAuditSearchPage?> SearchAsync(AdminAuditFilters filters, string? cursor,
        AdminAuditSearchContext context, CancellationToken cancellationToken);
    Task RecordDeniedAsync(AdminAuditSearchContext context, string reasonCode,
        CancellationToken cancellationToken);
}

public sealed class AdminAuditSearchApplication(NpgsqlDataSource database, string adminKey) : IAdminAuditSearchPort
{
    public const string Capability = "fulfillment.audit.read";
    public const string ReasonCode = "admin_audit_search_review";
    public const int DefaultLimit = 25;
    public const int MaximumLimit = 100;
    private const string Service = "fulfillment";
    private readonly byte[] cursorEncryptionKey = HMACSHA256.HashData(Encoding.UTF8.GetBytes(adminKey),
        Encoding.UTF8.GetBytes("moda-admin-audit-cursor-encryption-v1:fulfillment"));
    private readonly byte[] filterFingerprintKey = HMACSHA256.HashData(Encoding.UTF8.GetBytes(adminKey),
        Encoding.UTF8.GetBytes("moda-admin-audit-filter-fingerprint-v1:fulfillment"));

    public static bool TryParse(HttpRequest request, out AdminAuditFilters? filters, out string? cursor,
        out string error)
    {
        filters = null;
        cursor = null;
        error = "invalid_query";
        var query = request.Query;
        var allowed = new HashSet<string>(StringComparer.Ordinal)
        { "actorUserId", "action", "targetType", "targetId", "outcome", "correlationId", "from", "until", "limit", "cursor" };
        if (query.Keys.Any(key => !allowed.Contains(key)) || query.Any(item => item.Value.Count != 1)) return false;
        string? Get(string key) => query.TryGetValue(key, out var value) ? value[0] : null;
        var actor = Get("actorUserId");
        if (actor is not null)
        {
            if (!Guid.TryParseExact(actor, "D", out var actorGuid) && !Guid.TryParseExact(actor, "N", out actorGuid))
                return false;
            actor = actorGuid.ToString("D");
        }
        var action = Get("action");
        var targetType = Get("targetType");
        var targetId = Get("targetId");
        var outcome = Get("outcome");
        var correlation = Get("correlationId");
        var fromText = Get("from");
        var untilText = Get("until");
        var limitText = Get("limit");
        cursor = Get("cursor");
        if (!ValidFilter(action, 100) || !ValidFilter(targetType, 64) ||
            !ValidFilter(targetId, 128) || !ValidFilter(correlation, 128) ||
            outcome is not (null or "succeeded" or "denied" or "conflict" or "not-found") ||
            cursor is { Length: > 2048 }) return false;
        if (!TryUtc(fromText, out var from) || !TryUtc(untilText, out var until))
        {
            error = "invalid_date_range";
            return false;
        }
        if (from >= until || until - from > TimeSpan.FromDays(90))
        {
            error = "invalid_date_range";
            return false;
        }
        var limit = DefaultLimit;
        if (limitText is not null && (!int.TryParse(limitText, NumberStyles.None, CultureInfo.InvariantCulture,
                out limit) || limit is < 1 or > MaximumLimit)) return false;
        filters = new(actor, action, targetType, targetId, outcome, correlation,
            from.ToUniversalTime(), until.ToUniversalTime(), limit);
        error = "";
        return true;
    }

    public async Task<AdminAuditSearchPage?> SearchAsync(AdminAuditFilters filters, string? cursor,
        AdminAuditSearchContext context, CancellationToken cancellationToken)
    {
        if (!TryReadContext(context, out var actorId, out var caseReference, out var correlationId))
        {
            await RecordDeniedAsync(context, "invalid_case_context", cancellationToken);
            return null;
        }
        var filterHash = FilterHash(filters);
        var before = DecodeCursor(cursor, actorId, caseReference, filters, filterHash);
        if (cursor is not null && before is null)
        {
            await RecordDeniedAsync(context, "invalid_cursor", filterHash, cancellationToken);
            return null;
        }

        await using var connection = await database.OpenConnectionAsync(cancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken);
        var rows = new List<(AdminAuditSearchItem Item, string SourceKey)>(filters.Limit + 1);
        await using (var command = new NpgsqlCommand("""
            WITH events AS (
                SELECT id,created_at,actor_id,actor_type,permission,action,target_type,target_id,
                       scope_type,scope_id,reason,outcome,correlation_id,source_key
                FROM (
                    SELECT id,created_at,actor_id,
                           CASE WHEN actor_type='system' THEN 'other' ELSE actor_type END AS actor_type,
                           NULL::text AS permission,action,
                           CASE WHEN resource_id IS NOT NULL THEN 'fulfillment-resource'
                                WHEN seller_order_id IS NOT NULL THEN 'seller-order'
                                ELSE 'order' END AS target_type,
                           COALESCE(resource_id,seller_order_id,order_id)::text AS target_id,
                           NULL::text AS scope_type,NULL::text AS scope_id,
                           reason_code AS reason,outcome,correlation_id,
                           'fulfillment-operation'::text AS source_key
                    FROM fulfillment_audit_events
                    UNION ALL
                    SELECT id,created_at,actor_id,actor_type,permission,action,target_type,
                           NULL::text AS target_id,scope_type,scope_id,reason_code AS reason,
                           outcome,correlation_id,'return-queue-review'::text AS source_key
                    FROM fulfillment_admin_audit_events
                    UNION ALL
                    SELECT id,created_at,actor_id,actor_type,permission,action,target_type,
                           target_order_id::text AS target_id,scope_type,scope_id,reason_code AS reason,
                           outcome,correlation_id,'order-timeline'::text AS source_key
                    FROM fulfillment_admin_order_timeline_audit_events
                    UNION ALL
                    SELECT id,created_at,actor_id,actor_type,permission,action,target_type,NULL::text AS target_id,
                           scope_type,scope_id,reason_code AS reason,outcome,correlation_id,
                           'fulfillment-audit-search'::text AS source_key
                    FROM fulfillment_admin_audit_search_events
                ) owned
            )
            SELECT id,created_at,actor_id,actor_type,permission,action,target_type,target_id,
                   scope_type,scope_id,reason,outcome,correlation_id,source_key
            FROM events
            WHERE created_at >= $1 AND created_at < $2
              AND ($3::text IS NULL OR actor_id=$3)
              AND ($4::text IS NULL OR action=$4)
              AND ($5::text IS NULL OR target_type=$5)
              AND ($6::text IS NULL OR target_id=$6)
              AND ($7::text IS NULL OR outcome=$7)
              AND ($8::text IS NULL OR correlation_id=$8)
              AND ($9::timestamptz IS NULL OR (created_at,source_key,id)<($9,$10,$11))
            ORDER BY created_at DESC,source_key DESC,id DESC
            LIMIT $12
            """, connection, transaction))
        {
            AddNullable(command, NpgsqlDbType.TimestampTz, filters.From);
            AddNullable(command, NpgsqlDbType.TimestampTz, filters.Until);
            AddNullable(command, NpgsqlDbType.Text, filters.ActorId);
            AddNullable(command, NpgsqlDbType.Text, filters.Action);
            AddNullable(command, NpgsqlDbType.Text, filters.TargetType);
            AddNullable(command, NpgsqlDbType.Text, filters.TargetId);
            AddNullable(command, NpgsqlDbType.Text, filters.Outcome);
            AddNullable(command, NpgsqlDbType.Text, filters.CorrelationId);
            AddNullable(command, NpgsqlDbType.TimestampTz, before?.CreatedAt);
            AddNullable(command, NpgsqlDbType.Text, before?.SourceKey);
            AddNullable(command, NpgsqlDbType.Uuid, before?.EventId);
            command.Parameters.AddWithValue(filters.Limit + 1);
            await using var result = await command.ExecuteReaderAsync(cancellationToken);
            while (await result.ReadAsync(cancellationToken))
            {
                var actorType = result.GetString(3);
                var item = new AdminAuditSearchItem(result.GetGuid(0), result.GetFieldValue<DateTimeOffset>(1),
                    actorType == "customer" ? null : result.GetString(2), actorType,
                    NullableString(result, 4), result.GetString(5), result.GetString(6), NullableString(result, 7),
                    NullableString(result, 8), NullableString(result, 9), SafeReason(NullableString(result, 10)),
                    result.GetString(11), NullableString(result, 12));
                rows.Add((item, result.GetString(13)));
            }
        }

        var hasMore = rows.Count > filters.Limit;
        if (hasMore) rows.RemoveAt(rows.Count - 1);
        var last = hasMore ? rows[^1] : ((AdminAuditSearchItem Item, string SourceKey)?)null;
        await InsertSearchAuditAsync(connection, transaction, actorId, "admin", caseReference, correlationId,
            filterHash, "succeeded", "admin_audit_search_review", rows.Count, filters.Limit, cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        return new(rows.Select(row => row.Item).ToArray(), last is null ? null : EncodeCursor(
            actorId, caseReference, filters, filterHash, last.Value.Item.CreatedAt, last.Value.SourceKey,
            last.Value.Item.Id));
    }

    public Task RecordDeniedAsync(AdminAuditSearchContext context, string reasonCode,
        CancellationToken cancellationToken)
    {
        var actorId = ValidActor(context.ActorId) ? context.ActorId! : "unknown";
        var actorType = context.ActorType is "admin" or "seller" or "customer" or "other" ? context.ActorType : "other";
        var caseReference = ValidCase(context.CaseReference) ? context.CaseReference! : "missing-case";
        var correlation = ValidCorrelation(context.CorrelationId) ? context.CorrelationId! : Guid.NewGuid().ToString("N");
        var safeReason = reasonCode is "invalid_case_context" or "invalid_reason_code" or
            "missing_request_marker" or "denied_role_or_grant" or "invalid_cursor" or
            "invalid_date_range" or "invalid_pagination" ? reasonCode : "invalid_query";
        return InsertSearchAuditAsync(actorId, actorType!, caseReference, correlation, "", "denied", safeReason,
            0, 0, cancellationToken);
    }

    private async Task InsertSearchAuditAsync(string actorId, string actorType, string caseReference,
        string correlationId, string filterHash, string outcome, string reason, int resultCount, int limit,
        CancellationToken cancellationToken)
    {
        await using var connection = await database.OpenConnectionAsync(cancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken);
        await InsertSearchAuditAsync(connection, transaction, actorId, actorType, caseReference, correlationId,
            filterHash, outcome, reason, resultCount, limit, cancellationToken);
        await transaction.CommitAsync(cancellationToken);
    }

    private static async Task InsertSearchAuditAsync(NpgsqlConnection connection, NpgsqlTransaction transaction,
        string actorId, string actorType, string caseReference, string correlationId, string filterHash,
        string outcome, string reason, int resultCount, int limit, CancellationToken cancellationToken)
    {
        await using var insert = new NpgsqlCommand("""
            INSERT INTO fulfillment_admin_audit_search_events
                (id,actor_id,actor_type,permission,action,target_type,scope_type,scope_id,case_reference,
                 reason_code,outcome,correlation_id,filter_hash,result_count,page_size)
            VALUES ($1,$2,$3,'fulfillment.audit.read','audit-search','audit-search','global','*',
                    $4,$5,$6,$7,$8,$9,$10)
            """, connection, transaction);
        insert.Parameters.AddWithValue(Guid.NewGuid());
        insert.Parameters.AddWithValue(actorId);
        insert.Parameters.AddWithValue(actorType);
        insert.Parameters.AddWithValue(caseReference);
        insert.Parameters.AddWithValue(reason);
        insert.Parameters.AddWithValue(outcome);
        insert.Parameters.AddWithValue(correlationId);
        insert.Parameters.AddWithValue(filterHash);
        insert.Parameters.AddWithValue(resultCount);
        insert.Parameters.AddWithValue(limit);
        await insert.ExecuteNonQueryAsync(cancellationToken);
    }

    private async Task RecordDeniedAsync(AdminAuditSearchContext context, string reason, string filterHash,
        CancellationToken cancellationToken)
    {
        var actor = ValidActor(context.ActorId) ? context.ActorId! : "unknown";
        var actorType = context.ActorType is "admin" or "seller" or "customer" or "other" ? context.ActorType : "other";
        var caseReference = ValidCase(context.CaseReference) ? context.CaseReference! : "missing-case";
        var correlation = ValidCorrelation(context.CorrelationId) ? context.CorrelationId! : Guid.NewGuid().ToString("N");
        await InsertSearchAuditAsync(actor, actorType!, caseReference, correlation, filterHash, "denied", reason, 0, 0,
            cancellationToken);
    }

    private string? EncodeCursor(string actorId, string caseReference, AdminAuditFilters filters,
        string filterHash, DateTimeOffset createdAt, string sourceKey, Guid eventId)
    {
        var payload = new CursorPayload(Service, actorId, Capability, "global", "*", caseReference,
            filterHash, filters.Limit, createdAt, sourceKey, eventId);
        var plainText = JsonSerializer.SerializeToUtf8Bytes(payload);
        var nonce = RandomNumberGenerator.GetBytes(12);
        var cipherText = new byte[plainText.Length];
        var tag = new byte[16];
        using (var cipher = new AesGcm(cursorEncryptionKey, tag.Length))
            cipher.Encrypt(nonce, plainText, cipherText, tag, CursorAssociatedData());
        var token = new byte[nonce.Length + cipherText.Length + tag.Length];
        Buffer.BlockCopy(nonce, 0, token, 0, nonce.Length);
        Buffer.BlockCopy(cipherText, 0, token, nonce.Length, cipherText.Length);
        Buffer.BlockCopy(tag, 0, token, nonce.Length + cipherText.Length, tag.Length);
        return Base64Url(token);
    }

    private CursorPayload? DecodeCursor(string? value, string actorId, string caseReference,
        AdminAuditFilters filters, string filterHash)
    {
        if (value is null || value.Length > 2048) return null;
        try
        {
            var token = FromBase64Url(value);
            if (token.Length < 28) return null;
            var nonce = token.AsSpan(0, 12);
            var cipherText = token.AsSpan(12, token.Length - 28);
            var tag = token.AsSpan(token.Length - 16, 16);
            var plainText = new byte[cipherText.Length];
            using (var cipher = new AesGcm(cursorEncryptionKey, tag.Length))
                cipher.Decrypt(nonce, cipherText, tag, plainText, CursorAssociatedData());
            var payload = JsonSerializer.Deserialize<CursorPayload>(plainText);
            return payload is { } cursor && cursor.Service == Service && cursor.ActorId == actorId &&
                cursor.Capability == Capability && cursor.ScopeType == "global" && cursor.ScopeId == "*" &&
                cursor.CaseReference == caseReference && cursor.FilterHash == filterHash &&
                cursor.Limit == filters.Limit && cursor.CreatedAt != default && cursor.EventId != Guid.Empty &&
                cursor.SourceKey is "fulfillment-operation" or "return-queue-review" or
                    "order-timeline" or "fulfillment-audit-search" ? cursor : null;
        }
        catch (Exception exception) when (exception is FormatException or JsonException or CryptographicException) { return null; }
    }

    private string FilterHash(AdminAuditFilters filters)
    {
        var canonical = string.Join("\n", filters.ActorId, filters.Action, filters.TargetType,
            filters.TargetId, filters.Outcome, filters.CorrelationId,
            filters.From.UtcDateTime.Ticks.ToString(CultureInfo.InvariantCulture),
            filters.Until.UtcDateTime.Ticks.ToString(CultureInfo.InvariantCulture),
            filters.Limit.ToString(CultureInfo.InvariantCulture));
        return Convert.ToHexString(HMACSHA256.HashData(filterFingerprintKey, Encoding.UTF8.GetBytes(canonical))).ToLowerInvariant();
    }

    private static bool TryReadContext(AdminAuditSearchContext context, out string actorId,
        out string caseReference, out string correlationId)
    {
        actorId = context.ActorId ?? "";
        caseReference = context.CaseReference ?? "";
        correlationId = context.CorrelationId ?? "";
        return context.RequestMarkerPresent && ValidActor(actorId) && context.ActorType == "admin" &&
            context.Capability == Capability && ValidCase(caseReference) && context.ReasonCode == ReasonCode &&
            ValidCorrelation(correlationId);
    }
    private static bool ValidFilter(string? value, int max) => value is null ||
        value.Length <= max && !string.IsNullOrWhiteSpace(value) && !value.Any(char.IsControl);
    private static bool ValidActor(string? value) => value is { Length: > 0 and <= 450 } && !value.Any(char.IsControl);
    private static bool ValidCorrelation(string? value) => value is { Length: > 0 and <= 128 } && !value.Any(char.IsControl);
    private static bool ValidCase(string? value) => value is { Length: >= 3 and <= 64 } &&
        IsAsciiAlphaNumeric(value[0]) && IsAsciiAlphaNumeric(value[^1]) && value.All(ch => IsAsciiAlphaNumeric(ch) || ch is '-' or '_' or '.');
    private static bool IsAsciiAlphaNumeric(char value) => value is >= 'a' and <= 'z' or >= 'A' and <= 'Z' or >= '0' and <= '9';
    private static bool TryUtc(string? value, out DateTimeOffset parsed) => DateTimeOffset.TryParse(value,
        CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out parsed);
    private static string? NullableString(NpgsqlDataReader reader, int index) => reader.IsDBNull(index) ? null : reader.GetString(index);
    private static string? SafeReason(string? value) => value is
        "synthetic_return_review" or "synthetic_order_timeline_review" or "invalid_case_context" or
        "invalid_reason_code" or "missing_request_marker" or "denied_role_or_grant" or
        "missing_verified_order_provenance" or "not_found" or "invalid_pagination" or
        "admin_audit_search_review" or "invalid_cursor" or "invalid_date_range" or "invalid_query"
        ? value : null;
    private static void AddNullable(NpgsqlCommand command, NpgsqlDbType type, object? value) => command.Parameters.Add(
        new NpgsqlParameter { NpgsqlDbType = type, Value = value ?? DBNull.Value });
    private static string Base64Url(byte[] value) => Convert.ToBase64String(value).TrimEnd('=').Replace('+', '-').Replace('/', '_');
    private static byte[] CursorAssociatedData() => Encoding.UTF8.GetBytes("MODA.AdminAuditCursor.v1:" + Service);
    private static byte[] FromBase64Url(string value)
    {
        var base64 = value.Replace('-', '+').Replace('_', '/');
        base64 += new string('=', (4 - base64.Length % 4) % 4);
        return Convert.FromBase64String(base64);
    }
    private sealed record CursorPayload(string Service, string ActorId, string Capability, string ScopeType,
        string ScopeId, string CaseReference, string FilterHash, int Limit, DateTimeOffset CreatedAt,
        string SourceKey, Guid EventId);
}

public static class AdminAuditSearchServiceExtensions
{
    public static IEndpointRouteBuilder MapAdminAuditSearchEndpoints(this IEndpointRouteBuilder endpoints)
    {
        endpoints.MapGet("/internal/v1/admin/audit-events", async (HttpContext context,
            IAdminAuditSearchPort search, CancellationToken cancellationToken) =>
        {
            var audit = ReadContext(context);
            if (!AdminAuditSearchApplication.TryParse(context.Request, out var filters, out var cursor, out var error))
            {
                await search.RecordDeniedAsync(audit, error, cancellationToken);
                return Results.BadRequest(new { code = error });
            }
            if (filters is null)
            {
                await search.RecordDeniedAsync(audit, "invalid_query", cancellationToken);
                return Results.BadRequest(new { code = "invalid_query" });
            }
            var page = await search.SearchAsync(filters, cursor, audit, cancellationToken);
            return page is null ? Results.BadRequest(new { code = "invalid_audit_search_context_or_cursor" }) : Results.Ok(page);
        });
        endpoints.MapPost("/internal/v1/admin/audit-events/denied-read", async (HttpContext context,
            IAdminAuditSearchPort search, CancellationToken cancellationToken) =>
        {
            var audit = ReadContext(context);
            if (string.IsNullOrWhiteSpace(audit.ActorId))
                throw new FulfillmentFailure(StatusCodes.Status401Unauthorized, "admin_session_required",
                    "A verified actor is required to record an audit-search denial.");
            if (audit.Capability != AdminAuditSearchApplication.Capability)
                throw new FulfillmentFailure(StatusCodes.Status403Forbidden, "audit_search_forbidden",
                    "The Fulfillment audit-search capability is required to record a denial.");
            var reason = context.Request.Headers["X-Moda-Audit-Denial"].ToString();
            await search.RecordDeniedAsync(audit, reason, cancellationToken);
            return Results.NoContent();
        });
        return endpoints;
    }
    private static AdminAuditSearchContext ReadContext(HttpContext context) => new(
        context.Request.Headers["X-Moda-Request"] == "1",
        context.Request.Headers["X-Moda-Admin-Id"].ToString(),
        context.Request.Headers["X-Moda-Admin-Actor-Type"].ToString(),
        context.Request.Headers["X-Moda-Admin-Capability"].ToString(),
        context.Request.Headers["X-Moda-Case-Reference"].ToString(),
        context.Request.Headers["X-Moda-Reason-Code"].ToString(),
        context.Request.Headers["X-Correlation-ID"].ToString());
}
