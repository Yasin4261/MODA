using System.Security.Claims;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.AspNetCore.Authorization;
using Npgsql;

record SellerCatalogRequestVariantInput(string? Label, ProductMeasurementInput[]? Measurements);
record SellerCatalogRequestImageInput(string? Url, string? AltText, string? RightsBasis, bool RightsConfirmed);
record SellerCatalogRequestInput(string? Brand, string? Model, string? Color, string? Category,
    string? SuggestedName, string? SuggestedDescription, string? MeasurementMethod,
    SellerCatalogRequestVariantInput[]? Variants, SellerCatalogRequestImageInput[]? Images);
record SellerCatalogRequestImage(string Url, string AltText, string RightsBasis, bool RightsConfirmed);
record SellerCatalogRequestVariant(string Label, ProductMeasurement[] Measurements);
record SellerCatalogRequest(Guid Id, string SellerId, string Status, string Brand, string Model, string Color,
    string Category, string SuggestedName, string SuggestedDescription, string MeasurementMethod,
    SellerCatalogRequestVariant[] Variants, SellerCatalogRequestImage[] Images, int Revision,
    string? DecisionReason, Guid? ProductId, DateTimeOffset CreatedAt, DateTimeOffset UpdatedAt,
    string RightsAttestedBy, DateTimeOffset RightsAttestedAt);
record SellerCatalogRequestSubmission(SellerCatalogRequest Request, bool Created);
record AdminCatalogRequestDecision(string? Action, int? ExpectedRevision, Guid? ProductId,
    string? Reason, ProductDraftInput? Draft, bool ImageRightsReviewed = false);
enum SellerCatalogRequestSubmitResult { Created, Existing, Conflict }
enum SellerCatalogRequestRevisionResult { Revised, Existing, Missing, Conflict }
enum SellerCatalogRequestDecisionResult { Decided, Missing, Conflict, ProductMissing, ProductNotPublished }

interface ISellerCatalogRequests
{
    Task<List<SellerCatalogRequest>> Mine(string sellerId, CancellationToken cancellationToken);
    Task<List<SellerCatalogRequest>> Queue(string? status, int limit, int offset, CancellationToken cancellationToken);
    Task<(SellerCatalogRequestSubmitResult Result, SellerCatalogRequest? Request)> Submit(
        string sellerId, string actorId, Guid submissionKey, SellerCatalogRequestInput input, CancellationToken cancellationToken);
    Task<(SellerCatalogRequestRevisionResult Result, SellerCatalogRequest? Request)> Revise(
        Guid id, string sellerId, string actorId, Guid revisionKey, SellerCatalogRequestInput input, CancellationToken cancellationToken);
    Task<SellerCatalogRequestDecisionResult> Decide(
        Guid id, string actorId, int expectedRevision, string action, Guid? productId, string reason,
        ProductDraftInput? draft, bool imageRightsReviewed, AdminAuditContext audit, CancellationToken cancellationToken);
}

static class SellerCatalogRequestRules
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    public static bool TryNormalize(SellerCatalogRequestInput? input, out SellerCatalogRequestInput normalized)
    {
        normalized = input ?? new(null, null, null, null, null, null, null, null, null);
        if (input is null || !Text(input.Brand, 200) || !Text(input.Model, 240) || !Text(input.Color, 120) ||
            !Text(input.Category, 120) || !Text(input.SuggestedName, 240) ||
            !Text(input.SuggestedDescription, 5000) || !Text(input.MeasurementMethod, 1500) ||
            input.Variants is not { Length: > 0 and <= 50 } || input.Images is not { Length: > 0 and <= 12 })
            return false;

        var variants = new List<SellerCatalogRequestVariantInput>(input.Variants.Length);
        foreach (var variant in input.Variants)
        {
            if (variant is null || !Text(variant.Label, 80) || variant.Measurements is not { Length: <= 20 }) return false;
            var measurements = new List<ProductMeasurementInput>(variant.Measurements.Length);
            foreach (var measurement in variant.Measurements)
            {
                if (measurement is null || measurement.Key is not { Length: > 0 and <= 40 } ||
                    !Regex.IsMatch(measurement.Key, @"\A[a-z][a-z0-9_-]*\z") ||
                    !Text(measurement.LabelTr, 80) || !Text(measurement.LabelEn, 80) ||
                    measurement.Value <= 0 || measurement.Value > 1000 ||
                    decimal.Round(measurement.Value, 2) != measurement.Value || measurement.Unit != "cm") return false;
                measurements.Add(measurement with
                {
                    Key = measurement.Key.Trim(), LabelTr = measurement.LabelTr!.Trim(), LabelEn = measurement.LabelEn!.Trim()
                });
            }
            if (measurements.Select(item => item.Key).Distinct(StringComparer.Ordinal).Count() != measurements.Count) return false;
            variants.Add(new(variant.Label!.Trim(), measurements.ToArray()));
        }
        if (variants.Select(variant => variant.Label).Distinct(StringComparer.OrdinalIgnoreCase).Count() != variants.Count) return false;

        var images = new List<SellerCatalogRequestImageInput>(input.Images.Length);
        foreach (var image in input.Images)
        {
            if (image is null || !SafeHttpsImage(image.Url) || !Text(image.AltText, 300) ||
                image.RightsBasis is not ("seller-owned" or "licensed" or "brand-provided") || !image.RightsConfirmed)
                return false;
            images.Add(image with { Url = image.Url!.Trim(), AltText = image.AltText!.Trim() });
        }
        if (images.Select(image => image.Url).Distinct(StringComparer.OrdinalIgnoreCase).Count() != images.Count) return false;

        normalized = input with
        {
            Brand = input.Brand!.Trim().Normalize(NormalizationForm.FormKC),
            Model = input.Model!.Trim().Normalize(NormalizationForm.FormKC),
            Color = input.Color!.Trim().Normalize(NormalizationForm.FormKC),
            Category = input.Category!.Trim(),
            SuggestedName = input.SuggestedName!.Trim(),
            SuggestedDescription = input.SuggestedDescription!.Trim(),
            MeasurementMethod = input.MeasurementMethod!.Trim(),
            Variants = variants.ToArray(), Images = images.ToArray()
        };
        return true;
    }

    public static string Fingerprint(SellerCatalogRequestInput input) => Hash(string.Join("\n",
        Key(input.Brand), Key(input.Model), Key(input.Color)));

    public static string PayloadHash(SellerCatalogRequestInput input) => Hash(JsonSerializer.Serialize(input, Json));
    public static string Payload(SellerCatalogRequestInput input) => JsonSerializer.Serialize(input, Json);

    private static string Key(string? value) => string.Join(' ', (value ?? "").Normalize(NormalizationForm.FormKC)
        .ToLowerInvariant().Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));
    private static string Hash(string value) => Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(value)));
    private static bool Text(string? value, int max) => value is { Length: > 0 } && !string.IsNullOrWhiteSpace(value) && value.Trim().Length <= max;

    private static bool SafeHttpsImage(string? value)
    {
        if (value is not { Length: > 0 and <= 2048 } || value.Contains('\\')) return false;
        return Uri.TryCreate(value.Trim(), UriKind.Absolute, out var uri) && uri.Scheme == Uri.UriSchemeHttps &&
            !string.IsNullOrWhiteSpace(uri.Host) && string.IsNullOrEmpty(uri.UserInfo) &&
            !uri.IsLoopback && !uri.Host.Equals("localhost", StringComparison.OrdinalIgnoreCase);
    }
}

sealed partial class PostgresCatalog : ISellerCatalogRequests
{
    private static readonly JsonSerializerOptions RequestJson = new(JsonSerializerDefaults.Web);

    public async Task<List<SellerCatalogRequest>> Mine(string sellerId, CancellationToken cancellationToken)
    {
        await using var connection = await db.OpenConnectionAsync(cancellationToken);
        return await ReadRequests(connection, null,
            "WHERE seller_id=$1 ORDER BY created_at DESC,id DESC LIMIT 100", [sellerId], cancellationToken);
    }

    public async Task<List<SellerCatalogRequest>> Queue(string? status, int limit, int offset, CancellationToken cancellationToken)
    {
        if (limit is < 1 or > 101 || offset < 0) throw new ArgumentOutOfRangeException(nameof(limit));
        await using var connection = await db.OpenConnectionAsync(cancellationToken);
        var filter = status is null ? "" : "WHERE status=$1";
        using var command = new NpgsqlCommand($"""
            SELECT id,seller_id,status,brand,model,color,category,suggested_name,suggested_description,
                measurement_method,variants::text,images::text,revision,decision_reason,matched_product_id,
                created_at,updated_at,rights_attested_by,rights_attested_at
            FROM seller_catalog_requests {filter}
            ORDER BY CASE status WHEN 'pending' THEN 0 WHEN 'changes_required' THEN 1 ELSE 2 END,created_at,id
            LIMIT {(status is null ? "$1 OFFSET $2" : "$2 OFFSET $3")}
            """, connection);
        if (status is null) { command.Parameters.AddWithValue(limit); command.Parameters.AddWithValue(offset); }
        else { command.Parameters.AddWithValue(status); command.Parameters.AddWithValue(limit); command.Parameters.AddWithValue(offset); }
        return await ReadRequestRows(command, cancellationToken);
    }

    public async Task<(SellerCatalogRequestSubmitResult Result, SellerCatalogRequest? Request)> Submit(
        string sellerId, string actorId, Guid submissionKey, SellerCatalogRequestInput input, CancellationToken cancellationToken)
    {
        if (submissionKey == Guid.Empty || !SellerCatalogRequestRules.TryNormalize(input, out var normalized))
            return (SellerCatalogRequestSubmitResult.Conflict, null);
        var fingerprint = SellerCatalogRequestRules.Fingerprint(normalized);
        var payloadHash = SellerCatalogRequestRules.PayloadHash(normalized);
        var json = SellerCatalogRequestRules.Payload(normalized);
        await using var connection = await db.OpenConnectionAsync(cancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken);
        Guid? id;
        using (var insert = new NpgsqlCommand("""
            INSERT INTO seller_catalog_requests(seller_id,submitted_by,submission_key,brand,model,color,category,
                suggested_name,suggested_description,measurement_method,variants,images,dedupe_fingerprint,payload_hash,
                rights_attested_by,rights_attested_at)
            VALUES($1,$2,$3,$4,$5,$6,$7,$8,$9,$10,$11::jsonb,$12::jsonb,$13,$14,$2,now())
            ON CONFLICT DO NOTHING RETURNING id
            """, connection, transaction))
        {
            AddSubmissionParameters(insert, sellerId, actorId, submissionKey, normalized, fingerprint, payloadHash, json);
            id = await insert.ExecuteScalarAsync(cancellationToken) as Guid?;
        }
        if (id is null)
        {
            using var existing = new NpgsqlCommand("""
                SELECT id,payload_hash FROM seller_catalog_requests
                WHERE seller_id=$1 AND (submission_key=$2 OR dedupe_fingerprint=$3)
                ORDER BY (submission_key=$2) DESC LIMIT 1 FOR UPDATE
                """, connection, transaction);
            existing.Parameters.AddWithValue(sellerId);
            existing.Parameters.AddWithValue(submissionKey);
            existing.Parameters.AddWithValue(fingerprint);
            Guid? existingId = null;
            string? existingHash = null;
            await using (var row = await existing.ExecuteReaderAsync(cancellationToken))
            {
                if (await row.ReadAsync(cancellationToken))
                {
                    existingId = row.GetGuid(0);
                    existingHash = row.GetString(1).Trim();
                }
            }
            if (existingId is null)
            {
                await transaction.RollbackAsync(cancellationToken);
                return (SellerCatalogRequestSubmitResult.Conflict, null);
            }
            await transaction.RollbackAsync(cancellationToken);
            if (!string.Equals(existingHash, payloadHash, StringComparison.Ordinal))
                return (SellerCatalogRequestSubmitResult.Conflict, null);
            return (SellerCatalogRequestSubmitResult.Existing,
                await MineById(sellerId, existingId.Value, cancellationToken));
        }

        await InsertEvent(connection, transaction, id.Value, sellerId, 0, "seller", actorId, "submitted", null, json,
            "submit", submissionKey, payloadHash, cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        return (SellerCatalogRequestSubmitResult.Created, await MineById(sellerId, id.Value, cancellationToken));
    }

    public async Task<(SellerCatalogRequestRevisionResult Result, SellerCatalogRequest? Request)> Revise(
        Guid id, string sellerId, string actorId, Guid revisionKey, SellerCatalogRequestInput input, CancellationToken cancellationToken)
    {
        if (revisionKey == Guid.Empty || !SellerCatalogRequestRules.TryNormalize(input, out var normalized))
            return (SellerCatalogRequestRevisionResult.Conflict, null);
        var fingerprint = SellerCatalogRequestRules.Fingerprint(normalized);
        var payloadHash = SellerCatalogRequestRules.PayloadHash(normalized);
        var json = SellerCatalogRequestRules.Payload(normalized);
        await using var connection = await db.OpenConnectionAsync(cancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken);
        var found = false;
        var revision = 0;
        var status = string.Empty;
        using (var select = new NpgsqlCommand("""
            SELECT revision,status FROM seller_catalog_requests
            WHERE id=$1 AND seller_id=$2 FOR UPDATE
            """, connection, transaction))
        {
            select.Parameters.AddWithValue(id);
            select.Parameters.AddWithValue(sellerId);
            await using var row = await select.ExecuteReaderAsync(cancellationToken);
            if (await row.ReadAsync(cancellationToken))
            {
                revision = row.GetInt32(0);
                status = row.GetString(1);
                found = true;
            }
        }
        if (!found)
        {
            await transaction.RollbackAsync(cancellationToken);
            return (SellerCatalogRequestRevisionResult.Missing, null);
        }
        using (var replay = new NpgsqlCommand("""
            SELECT e.payload_hash FROM seller_catalog_request_events e
            WHERE e.request_id=$1 AND e.seller_id=$2 AND e.idempotency_operation='revise' AND e.idempotency_key=$3
            """, connection, transaction))
        {
            replay.Parameters.AddWithValue(id);
            replay.Parameters.AddWithValue(sellerId);
            replay.Parameters.AddWithValue(revisionKey);
            var priorHash = await replay.ExecuteScalarAsync(cancellationToken) as string;
            if (priorHash is not null)
            {
                await transaction.RollbackAsync(cancellationToken);
                return priorHash.Trim() == payloadHash
                    ? (SellerCatalogRequestRevisionResult.Existing, await MineById(sellerId, id, cancellationToken))
                    : (SellerCatalogRequestRevisionResult.Conflict, null);
            }
        }
        if (status != "changes_required")
        {
            await transaction.RollbackAsync(cancellationToken);
            return (SellerCatalogRequestRevisionResult.Conflict, null);
        }
        using (var update = new NpgsqlCommand("""
            UPDATE seller_catalog_requests SET submitted_by=$1,revision_key=$2,revision=revision+1,status='pending',
                brand=$3,model=$4,color=$5,category=$6,suggested_name=$7,suggested_description=$8,
                measurement_method=$9,variants=$10::jsonb,images=$11::jsonb,dedupe_fingerprint=$12,payload_hash=$13,
                rights_attested_by=$1,rights_attested_at=now(),updated_at=now()
            WHERE id=$14 AND seller_id=$15
            """, connection, transaction))
        {
            update.Parameters.AddWithValue(actorId);
            update.Parameters.AddWithValue(revisionKey);
            AddInputParameters(update, normalized, json);
            update.Parameters.AddWithValue(fingerprint);
            update.Parameters.AddWithValue(payloadHash);
            update.Parameters.AddWithValue(id);
            update.Parameters.AddWithValue(sellerId);
            await update.ExecuteNonQueryAsync(cancellationToken);
        }
        await InsertEvent(connection, transaction, id, sellerId, revision + 1, "seller", actorId, "revised", null, json,
            "revise", revisionKey, payloadHash, cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        return (SellerCatalogRequestRevisionResult.Revised, await MineById(sellerId, id, cancellationToken));
    }

    public async Task<SellerCatalogRequestDecisionResult> Decide(
        Guid id, string actorId, int expectedRevision, string action, Guid? productId, string reason,
        ProductDraftInput? draft, bool imageRightsReviewed, AdminAuditContext audit, CancellationToken cancellationToken)
    {
        await using var connection = await db.OpenConnectionAsync(cancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken);
        var found = false;
        var revision = 0;
        var status = string.Empty;
        var sellerId = string.Empty;
        var payload = string.Empty;
        using (var select = new NpgsqlCommand("""
            SELECT revision,status,seller_id,brand,model,color,category,suggested_name,suggested_description,
                measurement_method,variants::text,images::text
            FROM seller_catalog_requests WHERE id=$1 FOR UPDATE
            """, connection, transaction))
        {
            select.Parameters.AddWithValue(id);
            await using var row = await select.ExecuteReaderAsync(cancellationToken);
            if (await row.ReadAsync(cancellationToken))
            {
                revision = row.GetInt32(0);
                status = row.GetString(1);
                sellerId = row.GetString(2);
                var requestInput = new SellerCatalogRequestInput(row.GetString(3), row.GetString(4), row.GetString(5), row.GetString(6),
                    row.GetString(7), row.GetString(8), row.GetString(9),
                    JsonSerializer.Deserialize<SellerCatalogRequestVariantInput[]>(row.GetString(10), RequestJson),
                    JsonSerializer.Deserialize<SellerCatalogRequestImageInput[]>(row.GetString(11), RequestJson));
                payload = SellerCatalogRequestRules.Payload(requestInput);
                found = true;
            }
        }
        if (!found)
        {
            await transaction.RollbackAsync(cancellationToken);
            return SellerCatalogRequestDecisionResult.Missing;
        }
        if (status is not ("pending" or "changes_required") || revision != expectedRevision)
        {
            await transaction.RollbackAsync(cancellationToken);
            return SellerCatalogRequestDecisionResult.Conflict;
        }

        Guid? targetProductId = null;
        string eventAction;
        switch (action)
        {
            case "match":
                if (productId is null) return SellerCatalogRequestDecisionResult.ProductMissing;
                using (var product = new NpgsqlCommand("SELECT status FROM products WHERE id=$1 FOR SHARE", connection, transaction))
                {
                    product.Parameters.AddWithValue(productId.Value);
                    var productStatus = await product.ExecuteScalarAsync(cancellationToken) as string;
                    if (productStatus is null) return SellerCatalogRequestDecisionResult.ProductMissing;
                    if (productStatus != "published") return SellerCatalogRequestDecisionResult.ProductNotPublished;
                }
                targetProductId = productId;
                eventAction = "matched";
                break;
            case "create-draft":
                if (draft is null) return SellerCatalogRequestDecisionResult.Conflict;
                if (draft.Images is { Length: > 0 } && !imageRightsReviewed) return SellerCatalogRequestDecisionResult.Conflict;
                var content = NormalizeDraft(draft with { Reason = reason }, [], []);
                if (content is null) return SellerCatalogRequestDecisionResult.Conflict;
                var turkish = content.Translations["tr"];
                var categoryId = await CatalogCategories.GetOrCreateIdAsync(connection, transaction, turkish.Category);
                using (var product = new NpgsqlCommand("""
                    INSERT INTO products(slug,name,category,status,category_id) VALUES($1,$2,$3,'draft',$4) RETURNING id
                    """, connection, transaction))
                {
                    product.Parameters.AddWithValue(content.Slug);
                    product.Parameters.AddWithValue(turkish.Name);
                    product.Parameters.AddWithValue(turkish.Category);
                    product.Parameters.AddWithValue(categoryId);
                    targetProductId = (Guid)(await product.ExecuteScalarAsync(cancellationToken))!;
                }
                await StoreDraft(connection, transaction, targetProductId.Value, content);
                eventAction = "draft-created";
                break;
            case "request-changes":
                eventAction = "changes-requested";
                break;
            default:
                return SellerCatalogRequestDecisionResult.Conflict;
        }

        var newStatus = action switch
        {
            "match" => "matched",
            "create-draft" => "draft_created",
            _ => "changes_required"
        };
        using (var update = new NpgsqlCommand("""
            UPDATE seller_catalog_requests SET status=$1,matched_product_id=$2,decision_by=$3,decision_at=now(),
                decision_reason=$4,image_rights_reviewed_by=$5,image_rights_reviewed_at=CASE WHEN $6 THEN now() ELSE NULL END,
                updated_at=now() WHERE id=$7
            """, connection, transaction))
        {
            update.Parameters.AddWithValue(newStatus);
            update.Parameters.AddWithValue(NpgsqlTypes.NpgsqlDbType.Uuid, (object?)targetProductId ?? DBNull.Value);
            update.Parameters.AddWithValue(actorId);
            update.Parameters.AddWithValue(reason);
            update.Parameters.AddWithValue(NpgsqlTypes.NpgsqlDbType.Text,
                action == "create-draft" && draft?.Images is { Length: > 0 } && imageRightsReviewed ? actorId : DBNull.Value);
            update.Parameters.AddWithValue(action == "create-draft" && draft?.Images is { Length: > 0 } && imageRightsReviewed);
            update.Parameters.AddWithValue(id);
            await update.ExecuteNonQueryAsync(cancellationToken);
        }
        var eventPayload = payload;
        if (action == "create-draft")
        {
            using var requestDocument = JsonDocument.Parse(payload);
            eventPayload = JsonSerializer.Serialize(new
            {
                request = requestDocument.RootElement,
                adminDraft = draft,
                imageRightsReviewed = draft?.Images is { Length: > 0 } && imageRightsReviewed
            }, RequestJson);
        }
        await InsertEvent(connection, transaction, id, sellerId, revision, "admin", actorId, eventAction, reason,
            eventPayload, null, null, null, cancellationToken);
        var auditTarget = action is "match" or "create-draft" ? targetProductId?.ToString("D") : id.ToString("D");
        await AppendAdminAudit(connection, transaction, audit with
        {
            TargetType = action is "match" or "create-draft" ? "product" : "seller-catalog-request",
            TargetId = auditTarget,
            Reason = reason
        });
        await transaction.CommitAsync(cancellationToken);
        return SellerCatalogRequestDecisionResult.Decided;
    }

    private async Task<SellerCatalogRequest?> MineById(string sellerId, Guid id, CancellationToken cancellationToken)
    {
        await using var connection = await db.OpenConnectionAsync(cancellationToken);
        var items = await ReadRequests(connection, null,
            "WHERE seller_id=$1 AND id=$2", [sellerId, id], cancellationToken);
        return items.SingleOrDefault();
    }

    private static async Task<List<SellerCatalogRequest>> ReadRequests(NpgsqlConnection connection,
        NpgsqlTransaction? transaction, string whereOrder, object[] parameters, CancellationToken cancellationToken)
    {
        using var command = new NpgsqlCommand($"""
            SELECT id,seller_id,status,brand,model,color,category,suggested_name,suggested_description,
                measurement_method,variants::text,images::text,revision,decision_reason,matched_product_id,
                created_at,updated_at,rights_attested_by,rights_attested_at
            FROM seller_catalog_requests {whereOrder}
            """, connection, transaction);
        foreach (var parameter in parameters) command.Parameters.AddWithValue(parameter);
        return await ReadRequestRows(command, cancellationToken);
    }

    private static async Task<List<SellerCatalogRequest>> ReadRequestRows(NpgsqlCommand command, CancellationToken cancellationToken)
    {
        var result = new List<SellerCatalogRequest>();
        await using var rows = await command.ExecuteReaderAsync(cancellationToken);
        while (await rows.ReadAsync(cancellationToken))
        {
            var variantsInput = JsonSerializer.Deserialize<SellerCatalogRequestVariantInput[]>(rows.GetString(10), RequestJson) ?? [];
            var variants = variantsInput.Select(variant => new SellerCatalogRequestVariant(variant.Label ?? "",
                (variant.Measurements ?? []).Select(item => new ProductMeasurement(item.Key ?? "", item.LabelTr ?? "",
                    item.LabelEn ?? "", item.Value, item.Unit ?? "cm")).ToArray())).ToArray();
            var images = JsonSerializer.Deserialize<SellerCatalogRequestImageInput[]>(rows.GetString(11), RequestJson) ?? [];
            result.Add(new(rows.GetGuid(0), rows.GetString(1), rows.GetString(2), rows.GetString(3), rows.GetString(4),
                rows.GetString(5), rows.GetString(6), rows.GetString(7), rows.GetString(8), rows.GetString(9), variants,
                images.Select(image => new SellerCatalogRequestImage(image.Url ?? "", image.AltText ?? "",
                    image.RightsBasis ?? "", image.RightsConfirmed)).ToArray(), rows.GetInt32(12),
                rows.IsDBNull(13) ? null : rows.GetString(13), rows.IsDBNull(14) ? null : rows.GetGuid(14),
                rows.GetFieldValue<DateTimeOffset>(15), rows.GetFieldValue<DateTimeOffset>(16), rows.GetString(17),
                rows.GetFieldValue<DateTimeOffset>(18)));
        }
        return result;
    }

    private static void AddSubmissionParameters(NpgsqlCommand command, string sellerId, string actorId, Guid key,
        SellerCatalogRequestInput input, string fingerprint, string payloadHash, string json)
    {
        command.Parameters.AddWithValue(sellerId);
        command.Parameters.AddWithValue(actorId);
        command.Parameters.AddWithValue(key);
        AddInputParameters(command, input, json);
        command.Parameters.AddWithValue(fingerprint);
        command.Parameters.AddWithValue(payloadHash);
    }

    private static void AddInputParameters(NpgsqlCommand command, SellerCatalogRequestInput input, string json)
    {
        command.Parameters.AddWithValue(input.Brand!);
        command.Parameters.AddWithValue(input.Model!);
        command.Parameters.AddWithValue(input.Color!);
        command.Parameters.AddWithValue(input.Category!);
        command.Parameters.AddWithValue(input.SuggestedName!);
        command.Parameters.AddWithValue(input.SuggestedDescription!);
        command.Parameters.AddWithValue(input.MeasurementMethod!);
        command.Parameters.AddWithValue(jsonVariants(input));
        command.Parameters.AddWithValue(jsonImages(input));

        static string jsonVariants(SellerCatalogRequestInput value) => JsonSerializer.Serialize(value.Variants, RequestJson);
        static string jsonImages(SellerCatalogRequestInput value) => JsonSerializer.Serialize(value.Images, RequestJson);
    }

    private static async Task InsertEvent(NpgsqlConnection connection, NpgsqlTransaction transaction, Guid requestId,
        string sellerId, int revision, string actorType, string actorId, string action, string? reason, string payload,
        string? idempotencyOperation, Guid? idempotencyKey, string? payloadHash, CancellationToken cancellationToken)
    {
        using var command = new NpgsqlCommand("""
            INSERT INTO seller_catalog_request_events(request_id,seller_id,revision,actor_type,actor_id,action,
                idempotency_operation,idempotency_key,payload_hash,reason,payload)
            VALUES($1,$2,$3,$4,$5,$6,$7,$8,$9,$10,$11::jsonb)
            """, connection, transaction);
        command.Parameters.AddWithValue(requestId);
        command.Parameters.AddWithValue(sellerId);
        command.Parameters.AddWithValue(revision);
        command.Parameters.AddWithValue(actorType);
        command.Parameters.AddWithValue(actorId);
        command.Parameters.AddWithValue(action);
        command.Parameters.AddWithValue(NpgsqlTypes.NpgsqlDbType.Text, (object?)idempotencyOperation ?? DBNull.Value);
        command.Parameters.AddWithValue(NpgsqlTypes.NpgsqlDbType.Uuid, (object?)idempotencyKey ?? DBNull.Value);
        command.Parameters.AddWithValue(NpgsqlTypes.NpgsqlDbType.Text, (object?)payloadHash ?? DBNull.Value);
        command.Parameters.AddWithValue(NpgsqlTypes.NpgsqlDbType.Text, (object?)reason ?? DBNull.Value);
        command.Parameters.AddWithValue(payload);
        await command.ExecuteNonQueryAsync(cancellationToken);
    }
}

static class SellerCatalogRequestEndpoints
{
    public static IEndpointRouteBuilder MapSellerCatalogRequestEndpoints(this IEndpointRouteBuilder endpoints)
    {
        var seller = endpoints.MapGroup("/api/v1/seller/catalog-requests").RequireAuthorization(policy => policy.RequireRole("Seller"));
        seller.MapGet("", async (ClaimsPrincipal user, ISellerCatalogRequests requests, CancellationToken cancellationToken) =>
        {
            var sellerId = user.FindFirstValue("moda:seller-id");
            if (string.IsNullOrWhiteSpace(sellerId)) return Results.Forbid();
            return Results.Ok(new { items = await requests.Mine(sellerId, cancellationToken) });
        });
        seller.MapPost("", async (SellerCatalogRequestInput input, HttpRequest request, ClaimsPrincipal user,
            ISellerCatalogRequests requests, CancellationToken cancellationToken) =>
        {
            var sellerId = user.FindFirstValue("moda:seller-id");
            var actorId = user.FindFirstValue(ClaimTypes.NameIdentifier);
            if (string.IsNullOrWhiteSpace(sellerId) || string.IsNullOrWhiteSpace(actorId)) return Results.Forbid();
            if (!Guid.TryParse(request.Headers["Idempotency-Key"], out var key) ||
                !SellerCatalogRequestRules.TryNormalize(input, out _)) return Results.BadRequest();
            var result = await requests.Submit(sellerId, actorId, key, input, cancellationToken);
            return result.Result switch
            {
                SellerCatalogRequestSubmitResult.Created => Results.Created($"/api/v1/seller/catalog-requests/{result.Request!.Id}", result.Request),
                SellerCatalogRequestSubmitResult.Existing => Results.Ok(result.Request),
                _ => Results.Conflict(new { code = "duplicate_submission_mismatch" })
            };
        });
        seller.MapPut("/{id:guid}", async (Guid id, SellerCatalogRequestInput input, HttpRequest request,
            ClaimsPrincipal user, ISellerCatalogRequests requests, CancellationToken cancellationToken) =>
        {
            var sellerId = user.FindFirstValue("moda:seller-id");
            var actorId = user.FindFirstValue(ClaimTypes.NameIdentifier);
            if (string.IsNullOrWhiteSpace(sellerId) || string.IsNullOrWhiteSpace(actorId)) return Results.Forbid();
            if (!Guid.TryParse(request.Headers["Idempotency-Key"], out var key) ||
                !SellerCatalogRequestRules.TryNormalize(input, out _)) return Results.BadRequest();
            (SellerCatalogRequestRevisionResult Result, SellerCatalogRequest? Request) result;
            try { result = await requests.Revise(id, sellerId, actorId, key, input, cancellationToken); }
            catch (PostgresException exception) when (exception.SqlState == "23505")
            { return Results.Conflict(new { code = "duplicate_product_request" }); }
            return result.Result switch
            {
                SellerCatalogRequestRevisionResult.Revised => Results.Ok(result.Request),
                SellerCatalogRequestRevisionResult.Existing => Results.Ok(result.Request),
                SellerCatalogRequestRevisionResult.Missing => Results.NotFound(),
                _ => Results.Conflict(new { code = "request_not_revisable" })
            };
        });

        var admin = endpoints.MapGroup("/api/v1/admin/catalog-requests").RequireAuthorization(policy => policy.RequireRole("Admin"));
        admin.MapGet("", async (string? status, int? limit, int? page, ClaimsPrincipal user, HttpContext context,
            ISellerCatalogRequests requests, ICatalog catalog, IAdminGrantAuthorization authorization,
            CancellationToken cancellationToken) =>
        {
            var permission = "catalog.products.read";
            if (!authorization.HasGlobal(user, permission))
                return await Deny(context, user, catalog, permission, "seller-request-list", null, null);
            if (limit is < 1 or > 100 || page is < 0 or > 10000 ||
                status is not null && status is not ("pending" or "changes_required" or "matched" or "draft_created"))
                return Results.BadRequest();
            var pageSize = limit ?? 50;
            var results = await requests.Queue(status, pageSize + 1, (page ?? 0) * pageSize, cancellationToken);
            return Results.Ok(new { items = results.Take(pageSize).ToArray(), page = page ?? 0,
                limit = pageSize, hasMore = results.Count > pageSize });
        });
        admin.MapPost("/{id:guid}/decisions", async (Guid id, AdminCatalogRequestDecision input,
            ClaimsPrincipal user, HttpContext context, ISellerCatalogRequests requests, ICatalog catalog,
            IAdminGrantAuthorization authorization, CancellationToken cancellationToken) =>
        {
            var action = input.Action;
            if (action is not ("match" or "create-draft" or "request-changes") ||
                input.ExpectedRevision is null or < 0 || !CatalogRules.IsValidReason(input.Reason)) return Results.BadRequest();
            if (action == "match" && (input.ProductId is null || input.Draft is not null) ||
                action == "request-changes" && (input.ProductId is not null || input.Draft is not null) ||
                action == "create-draft" && (input.ProductId is not null || input.Draft is null)) return Results.BadRequest();
            var permission = action == "match" ? "catalog.products.edit" : "catalog.products.create";
            var scopeId = action == "match" ? input.ProductId?.ToString("D") : null;
            var hasGrant = action == "match"
                ? input.ProductId is { } productId && authorization.Has(user, permission, "product", productId.ToString("D"))
                : authorization.HasGlobal(user, permission);
            if (!hasGrant) return await Deny(context, user, catalog, permission, "seller-request-" + action, id.ToString("D"), scopeId);
            ProductDraftInput? draft = null;
            if (action == "create-draft")
            {
                draft = input.Draft! with { Reason = input.Reason };
                if (!CatalogRules.CanSaveDraft(draft) || draft.Variants!.Any(variant => variant.Id is not null) ||
                    draft.Images?.Any(image => image.Id is not null) == true ||
                    draft.Images is { Length: > 0 } && !input.ImageRightsReviewed) return Results.BadRequest();
            }
            var actor = user.FindFirstValue(ClaimTypes.NameIdentifier);
            if (string.IsNullOrWhiteSpace(actor)) return Results.Forbid();
            var audit = new AdminAuditContext(actor, permission, "seller-request-" + action,
                "seller-catalog-request", id.ToString("D"), action == "match" ? "product" : "global",
                action == "match" ? scopeId : null, input.Reason,
                "succeeded", RequestCorrelation.Get(context));
            SellerCatalogRequestDecisionResult result;
            try
            {
                result = await requests.Decide(id, actor, input.ExpectedRevision.Value, action, input.ProductId,
                    input.Reason!, draft, input.ImageRightsReviewed, audit, cancellationToken);
            }
            catch (PostgresException exception) when (exception.SqlState == "23505")
            {
                await AuditFailure(catalog, audit, "conflict");
                return Results.Conflict(new { code = "catalog_product_conflict" });
            }
            catch (ArgumentException)
            {
                await AuditFailure(catalog, audit, "conflict");
                return Results.BadRequest();
            }
            return result switch
            {
                SellerCatalogRequestDecisionResult.Decided => Results.NoContent(),
                SellerCatalogRequestDecisionResult.Missing => await AuditNotFound(catalog, audit),
                SellerCatalogRequestDecisionResult.ProductMissing => await AuditNotFoundProduct(catalog, audit),
                SellerCatalogRequestDecisionResult.ProductNotPublished => await AuditNotPublished(catalog, audit),
                _ => await AuditConflict(catalog, audit)
            };
        });
        return endpoints;
    }

    private static async Task<IResult> Deny(HttpContext context, ClaimsPrincipal user, ICatalog catalog,
        string permission, string action, string? requestId, string? productId)
    {
        var actor = user.FindFirstValue(ClaimTypes.NameIdentifier);
        if (!string.IsNullOrWhiteSpace(actor))
            await catalog.RecordAdminAudit(new(actor, permission, action, "seller-catalog-request", requestId,
                productId is null ? "global" : "product", productId,
                "Missing required Admin grant or scope.", "denied", RequestCorrelation.Get(context)));
        return Results.Forbid();
    }

    private static async Task<IResult> AuditNotFound(ICatalog catalog, AdminAuditContext audit)
    {
        await AuditFailure(catalog, audit, "not-found");
        return Results.NotFound();
    }

    private static async Task<IResult> AuditNotFoundProduct(ICatalog catalog, AdminAuditContext audit)
    {
        await AuditFailure(catalog, audit, "not-found");
        return Results.NotFound(new { code = "product_missing" });
    }

    private static async Task<IResult> AuditConflict(ICatalog catalog, AdminAuditContext audit)
    {
        await AuditFailure(catalog, audit, "conflict");
        return Results.Conflict(new { code = "request_changed" });
    }

    private static async Task<IResult> AuditNotPublished(ICatalog catalog, AdminAuditContext audit)
    {
        await AuditFailure(catalog, audit, "conflict");
        return Results.Conflict(new { code = "product_not_published" });
    }

    private static Task AuditFailure(ICatalog catalog, AdminAuditContext audit, string outcome) =>
        catalog.RecordAdminAudit(audit with { Outcome = outcome });
}
