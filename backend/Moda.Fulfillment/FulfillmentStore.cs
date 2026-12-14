using Npgsql;
using NpgsqlTypes;
using System.Data;
using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text;

namespace Moda.Fulfillment;

public sealed record FulfillmentAudit(string ActorType, string ActorId, string Action, Guid? OrderId,
    Guid? SellerOrderId, Guid? ResourceId, string Outcome, string? ReasonCode, string? CorrelationId);

public interface IFulfillmentStore
{
    Task<ShipmentView> CreateShipmentAsync(CheckoutFulfillmentOrder source, CheckoutFulfillmentSellerOrder sellerOrder,
        string sellerId, string idempotencyKey, string fingerprint, CreateShipmentInput input,
        string? correlationId, CancellationToken cancellationToken);
    Task<ShipmentView> MarkDeliveredAsync(CheckoutFulfillmentOrder source, CheckoutFulfillmentSellerOrder sellerOrder,
        string sellerId, Guid shipmentId, string? correlationId, CancellationToken cancellationToken);
    Task<OrderShipmentsView> GetShipmentsAsync(Guid orderId, CancellationToken cancellationToken);
    Task<IReadOnlyList<ShipmentView>> GetSellerShipmentsAsync(Guid orderId, Guid sellerOrderId,
        string sellerId, CancellationToken cancellationToken);
    Task<bool> HasReturnRequestAsync(Guid orderId, CancellationToken cancellationToken);
    Task<ReturnRequestView> CreateReturnRequestAsync(CheckoutFulfillmentOrder source, string customerId,
        string idempotencyKey, string fingerprint, CreateReturnInput input, string? correlationId,
        CancellationToken cancellationToken);
    Task<IReadOnlyList<ReturnRequestView>> GetReturnRequestsAsync(Guid orderId, CancellationToken cancellationToken);
    Task<FulfillmentOrderTimeline?> ReadAdminOrderTimelineAsync(Guid orderId,
        AdminOrderTimelineAuditContext audit, CancellationToken cancellationToken);
    Task RecordAdminOrderTimelineAuditAsync(AdminOrderTimelineAuditContext audit, string outcome,
        int resultCount, CancellationToken cancellationToken);
    Task<AdminReturnQueuePage> ReadSyntheticReturnRequestsAsync(int limit, AdminReturnRequestCursor? cursor,
        FulfillmentAdminAuditContext audit, CancellationToken cancellationToken);
    Task RecordAdminReturnQueueAuditAsync(FulfillmentAdminAuditContext audit, string outcome, int resultCount,
        CancellationToken cancellationToken);
    Task RecordAuditAsync(FulfillmentAudit audit, CancellationToken cancellationToken);
}

public sealed class PostgresFulfillmentStore(NpgsqlDataSource database) : IFulfillmentStore
{
    public async Task<ShipmentView> CreateShipmentAsync(CheckoutFulfillmentOrder source,
        CheckoutFulfillmentSellerOrder sellerOrder, string sellerId, string idempotencyKey,
        string fingerprint, CreateShipmentInput input, string? correlationId,
        CancellationToken cancellationToken)
    {
        await using var connection = await database.OpenConnectionAsync(cancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken);
        await LockAndSyncSourceAsync(connection, transaction, source, cancellationToken, sellerId);
        await AcquireIdempotencyLockAsync(connection, transaction, "seller", sellerId, idempotencyKey, cancellationToken);

        var existing = await ReadShipmentIdempotencyAsync(connection, transaction, sellerId, idempotencyKey, cancellationToken);
        if (existing is not null)
        {
            if (!CryptographicText.FixedEquals(existing.Value.Fingerprint, fingerprint))
                throw Conflict("idempotency_key_reused", "This shipment key was already used with a different request.");
            await InsertAuditAsync(connection, transaction, new("seller", sellerId, "shipment-replayed",
                source.OrderId, sellerOrder.SellerOrderId, existing.Value.ShipmentId, "succeeded", null, correlationId), cancellationToken);
            var replay = await ReadShipmentAsync(connection, transaction, existing.Value.ShipmentId, cancellationToken)
                ?? throw new InvalidOperationException("The idempotent shipment record is missing.");
            await transaction.CommitAsync(cancellationToken);
            return replay;
        }

        foreach (var line in input.Items)
        {
            var ordered = sellerOrder.Items.Single(item => item.OrderItemId == line.OrderItemId).Quantity;
            var shipped = await SumShipmentQuantityAsync(connection, transaction, sellerOrder.SellerOrderId,
                line.OrderItemId, deliveredOnly: false, cancellationToken);
            if (shipped >= ordered || line.Quantity > ordered - shipped)
                throw Conflict("shipment_quantity_exceeded", "Shipment quantities cannot exceed the confirmed seller-order quantity.");
        }

        var id = Guid.NewGuid();
        await using (var insert = new NpgsqlCommand("""
            INSERT INTO shipments
                (id,order_id,seller_order_id,seller_id,carrier,tracking_number,status,idempotency_key,payload_fingerprint)
            VALUES ($1,$2,$3,$4,$5,$6,'in_transit',$7,$8)
            """, connection, transaction))
        {
            insert.Parameters.AddWithValue(id);
            insert.Parameters.AddWithValue(source.OrderId);
            insert.Parameters.AddWithValue(sellerOrder.SellerOrderId);
            insert.Parameters.AddWithValue(sellerId);
            insert.Parameters.AddWithValue(input.Carrier.Trim());
            insert.Parameters.AddWithValue(input.TrackingNumber.Trim());
            insert.Parameters.AddWithValue(idempotencyKey);
            insert.Parameters.AddWithValue(fingerprint);
            await insert.ExecuteNonQueryAsync(cancellationToken);
        }
        foreach (var line in input.Items.OrderBy(item => item.OrderItemId))
        {
            await using var item = new NpgsqlCommand("""
                INSERT INTO shipment_items(shipment_id,seller_order_id,order_item_id,quantity)
                VALUES ($1,$2,$3,$4)
                """, connection, transaction);
            item.Parameters.AddWithValue(id);
            item.Parameters.AddWithValue(sellerOrder.SellerOrderId);
            item.Parameters.AddWithValue(line.OrderItemId);
            item.Parameters.AddWithValue(line.Quantity);
            await item.ExecuteNonQueryAsync(cancellationToken);
        }
        await InsertAuditAsync(connection, transaction, new("seller", sellerId, "shipment-created",
            source.OrderId, sellerOrder.SellerOrderId, id, "succeeded", null, correlationId), cancellationToken);
        var created = await ReadShipmentAsync(connection, transaction, id, cancellationToken)
            ?? throw new InvalidOperationException("The created shipment could not be read.");
        await transaction.CommitAsync(cancellationToken);
        return created;
    }

    public async Task<ShipmentView> MarkDeliveredAsync(CheckoutFulfillmentOrder source,
        CheckoutFulfillmentSellerOrder sellerOrder, string sellerId, Guid shipmentId,
        string? correlationId, CancellationToken cancellationToken)
    {
        await using var connection = await database.OpenConnectionAsync(cancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken);
        await LockAndSyncSourceAsync(connection, transaction, source, cancellationToken, sellerId);
        string? status;
        await using (var find = new NpgsqlCommand("""
            SELECT status FROM shipments
            WHERE id=$1 AND order_id=$2 AND seller_order_id=$3 AND seller_id=$4 FOR UPDATE
            """, connection, transaction))
        {
            find.Parameters.AddWithValue(shipmentId);
            find.Parameters.AddWithValue(source.OrderId);
            find.Parameters.AddWithValue(sellerOrder.SellerOrderId);
            find.Parameters.AddWithValue(sellerId);
            status = await find.ExecuteScalarAsync(cancellationToken) as string;
        }
        if (status is null)
            throw new FulfillmentFailure(404, "shipment_not_found", "The shipment was not found for this seller order.");
        if (status == "in_transit")
        {
            await using var update = new NpgsqlCommand("""
                UPDATE shipments SET status='delivered', delivered_at=clock_timestamp()
                WHERE id=$1 AND status='in_transit'
                """, connection, transaction);
            update.Parameters.AddWithValue(shipmentId);
            await update.ExecuteNonQueryAsync(cancellationToken);
            await InsertAuditAsync(connection, transaction, new("seller", sellerId, "shipment-marked-delivered",
                source.OrderId, sellerOrder.SellerOrderId, shipmentId, "succeeded", null, correlationId), cancellationToken);
        }
        var result = await ReadShipmentAsync(connection, transaction, shipmentId, cancellationToken)
            ?? throw new InvalidOperationException("The delivered shipment could not be read.");
        await transaction.CommitAsync(cancellationToken);
        return result;
    }

    public async Task<OrderShipmentsView> GetShipmentsAsync(Guid orderId, CancellationToken cancellationToken)
    {
        await using var connection = await database.OpenConnectionAsync(cancellationToken);
        var shipmentIds = new List<Guid>();
        await using (var command = new NpgsqlCommand(
            "SELECT id FROM shipments WHERE order_id=$1 ORDER BY created_at,id", connection))
        {
            command.Parameters.AddWithValue(orderId);
            await using var rows = await command.ExecuteReaderAsync(cancellationToken);
            while (await rows.ReadAsync(cancellationToken)) shipmentIds.Add(rows.GetGuid(0));
        }
        var shipments = new List<ShipmentView>(shipmentIds.Count);
        foreach (var id in shipmentIds)
            if (await ReadShipmentAsync(connection, null, id, cancellationToken) is { } shipment)
                shipments.Add(shipment);
        return new(orderId, shipments);
    }

    public async Task<IReadOnlyList<ShipmentView>> GetSellerShipmentsAsync(Guid orderId, Guid sellerOrderId,
        string sellerId, CancellationToken cancellationToken)
    {
        await using var connection = await database.OpenConnectionAsync(cancellationToken);
        var shipmentIds = new List<Guid>();
        await using (var command = new NpgsqlCommand("""
            SELECT id FROM shipments
            WHERE order_id=$1 AND seller_order_id=$2 AND seller_id=$3
            ORDER BY created_at,id
            """, connection))
        {
            command.Parameters.AddWithValue(orderId);
            command.Parameters.AddWithValue(sellerOrderId);
            command.Parameters.AddWithValue(sellerId);
            await using var rows = await command.ExecuteReaderAsync(cancellationToken);
            while (await rows.ReadAsync(cancellationToken)) shipmentIds.Add(rows.GetGuid(0));
        }
        var shipments = new List<ShipmentView>(shipmentIds.Count);
        foreach (var id in shipmentIds)
            if (await ReadShipmentAsync(connection, null, id, cancellationToken) is { } shipment)
                shipments.Add(shipment);
        return shipments;
    }

    public async Task<bool> HasReturnRequestAsync(Guid orderId, CancellationToken cancellationToken)
    {
        await using var connection = await database.OpenConnectionAsync(cancellationToken);
        await using var command = new NpgsqlCommand(
            "SELECT EXISTS (SELECT 1 FROM return_requests WHERE order_id=$1)", connection);
        command.Parameters.AddWithValue(orderId);
        return (bool)(await command.ExecuteScalarAsync(cancellationToken) ?? false);
    }

    public async Task<ReturnRequestView> CreateReturnRequestAsync(CheckoutFulfillmentOrder source,
        string customerId, string idempotencyKey, string fingerprint, CreateReturnInput input,
        string? correlationId, CancellationToken cancellationToken)
    {
        await using var connection = await database.OpenConnectionAsync(cancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken);
        await LockAndSyncSourceAsync(connection, transaction, source, cancellationToken);
        await AcquireIdempotencyLockAsync(connection, transaction, "customer", customerId, idempotencyKey, cancellationToken);

        var existing = await ReadReturnIdempotencyAsync(connection, transaction, customerId, idempotencyKey, cancellationToken);
        if (existing is not null)
        {
            if (!CryptographicText.FixedEquals(existing.Value.Fingerprint, fingerprint))
                throw Conflict("idempotency_key_reused", "This return key was already used with a different request.");
            await InsertAuditAsync(connection, transaction, new("customer", customerId, "return-request-replayed",
                source.OrderId, null, existing.Value.ReturnId, "succeeded", null, correlationId), cancellationToken);
            var replay = await ReadReturnRequestAsync(connection, transaction, existing.Value.ReturnId, cancellationToken)
                ?? throw new InvalidOperationException("The idempotent return request is missing.");
            await transaction.CommitAsync(cancellationToken);
            return replay;
        }

        foreach (var line in input.Items)
        {
            var delivered = await SumShipmentQuantityAsync(connection, transaction, null, line.OrderItemId,
                deliveredOnly: true, cancellationToken);
            var alreadyRequested = await SumRequestedReturnQuantityAsync(connection, transaction, source.OrderId,
                line.OrderItemId, cancellationToken);
            if (alreadyRequested >= delivered || line.Quantity > delivered - alreadyRequested)
                throw Conflict("return_quantity_exceeded", "A return request cannot exceed the delivered quantity that remains eligible for return.");
        }

        var id = Guid.NewGuid();
        await using (var insert = new NpgsqlCommand("""
            INSERT INTO return_requests
                (id,order_id,customer_id,idempotency_key,payload_fingerprint,reason,is_synthetic)
            VALUES ($1,$2,$3,$4,$5,$6,$7)
            """, connection, transaction))
        {
            insert.Parameters.AddWithValue(id);
            insert.Parameters.AddWithValue(source.OrderId);
            insert.Parameters.AddWithValue(customerId);
            insert.Parameters.AddWithValue(idempotencyKey);
            insert.Parameters.AddWithValue(fingerprint);
            insert.Parameters.AddWithValue(input.Reason.Trim());
            insert.Parameters.AddWithValue(source.IsSynthetic);
            await insert.ExecuteNonQueryAsync(cancellationToken);
        }
        foreach (var line in input.Items.OrderBy(item => item.OrderItemId))
        {
            var sellerOrder = source.SellerOrders.Single(order => order.Items.Any(item => item.OrderItemId == line.OrderItemId));
            await using var item = new NpgsqlCommand("""
                INSERT INTO return_request_items(return_request_id,order_id,seller_order_id,seller_id,order_item_id,quantity)
                VALUES ($1,$2,$3,$4,$5,$6)
                """, connection, transaction);
            item.Parameters.AddWithValue(id);
            item.Parameters.AddWithValue(source.OrderId);
            item.Parameters.AddWithValue(sellerOrder.SellerOrderId);
            item.Parameters.AddWithValue(sellerOrder.SellerId);
            item.Parameters.AddWithValue(line.OrderItemId);
            item.Parameters.AddWithValue(line.Quantity);
            await item.ExecuteNonQueryAsync(cancellationToken);
        }
        await InsertAuditAsync(connection, transaction, new("customer", customerId, "return-requested",
            source.OrderId, null, id, "succeeded", null, correlationId), cancellationToken);
        var result = await ReadReturnRequestAsync(connection, transaction, id, cancellationToken)
            ?? throw new InvalidOperationException("The return request could not be read after creation.");
        await transaction.CommitAsync(cancellationToken);
        return result;
    }

    public async Task<IReadOnlyList<ReturnRequestView>> GetReturnRequestsAsync(Guid orderId,
        CancellationToken cancellationToken)
    {
        await using var connection = await database.OpenConnectionAsync(cancellationToken);
        var returnIds = new List<Guid>();
        await using (var command = new NpgsqlCommand(
            "SELECT id FROM return_requests WHERE order_id=$1 ORDER BY created_at,id", connection))
        {
            command.Parameters.AddWithValue(orderId);
            await using var rows = await command.ExecuteReaderAsync(cancellationToken);
            while (await rows.ReadAsync(cancellationToken)) returnIds.Add(rows.GetGuid(0));
        }
        var requests = new List<ReturnRequestView>(returnIds.Count);
        foreach (var id in returnIds)
            if (await ReadReturnRequestAsync(connection, null, id, cancellationToken) is { } request)
                requests.Add(request);
        return requests;
    }

    public async Task<FulfillmentOrderTimeline?> ReadAdminOrderTimelineAsync(Guid orderId,
        AdminOrderTimelineAuditContext audit, CancellationToken cancellationToken)
    {
        await using var connection = await database.OpenConnectionAsync(cancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(IsolationLevel.RepeatableRead, cancellationToken);
        bool hasProjection = false;
        bool? isSynthetic = null;
        await using (var order = new NpgsqlCommand(
            "SELECT is_synthetic FROM fulfillment_orders WHERE order_id=$1 FOR UPDATE", connection, transaction))
        {
            order.Parameters.AddWithValue(orderId);
            await using var row = await order.ExecuteReaderAsync(cancellationToken);
            if (await row.ReadAsync(cancellationToken))
            {
                hasProjection = true;
                isSynthetic = row.IsDBNull(0) ? null : row.GetBoolean(0);
            }
        }
        if (hasProjection && isSynthetic == false)
        {
            await InsertAdminOrderTimelineAuditAsync(connection, transaction, audit, "not-found", "not_found", 0,
                cancellationToken);
            await transaction.CommitAsync(cancellationToken);
            return null;
        }
        if (hasProjection && isSynthetic is null)
        {
            await using var reconcile = new NpgsqlCommand("""
                UPDATE fulfillment_orders SET is_synthetic=true
                WHERE order_id=$1 AND is_synthetic IS NULL
                """, connection, transaction);
            reconcile.Parameters.AddWithValue(orderId);
            if (await reconcile.ExecuteNonQueryAsync(cancellationToken) != 1)
                throw Conflict("order_snapshot_changed", "Checkout provenance could not be reconciled with Fulfillment's projection.");
            isSynthetic = true;
        }

        // Checkout has already established that the exact ID names a synthetic order.
        // No Fulfillment projection means the order has no locally recorded shipment/return facts.
        var shipments = new List<FulfillmentOrderTimelineShipment>();
        await using (var command = new NpgsqlCommand("""
            SELECT s.id,s.seller_order_id,s.seller_id,s.status,s.created_at,s.delivered_at,
                   i.order_item_id,i.quantity
            FROM shipments s
            JOIN fulfillment_orders o ON o.order_id=s.order_id AND o.is_synthetic=true
            JOIN shipment_items i ON i.shipment_id=s.id
            WHERE s.order_id=$1
            ORDER BY s.created_at,s.id,i.order_item_id
            """, connection, transaction))
        {
            command.Parameters.AddWithValue(orderId);
            await using var rows = await command.ExecuteReaderAsync(cancellationToken);
            while (await rows.ReadAsync(cancellationToken))
            {
                var id = rows.GetGuid(0);
                var existing = shipments.FindIndex(shipment => shipment.ShipmentId == id);
                var line = new FulfillmentOrderTimelineLine(rows.GetGuid(6), rows.GetGuid(1), rows.GetString(2), rows.GetInt32(7));
                if (existing < 0)
                    shipments.Add(new FulfillmentOrderTimelineShipment(id, rows.GetGuid(1), rows.GetString(2),
                        rows.GetString(3), rows.GetFieldValue<DateTimeOffset>(4),
                        rows.IsDBNull(5) ? null : rows.GetFieldValue<DateTimeOffset>(5), [line]));
                else
                    shipments[existing] = shipments[existing] with { Items = [.. shipments[existing].Items, line] };
            }
        }

        var returns = new List<FulfillmentOrderTimelineReturn>();
        // Checkout verified this exact parent order as synthetic. Older return rows
        // defaulted their own provenance to false, so the parent is authoritative here.
        await using (var command = new NpgsqlCommand("""
            SELECT r.id,r.status,r.created_at,i.order_item_id,i.seller_order_id,i.seller_id,i.quantity
            FROM return_requests r
            JOIN fulfillment_orders o ON o.order_id=r.order_id AND o.is_synthetic=true
            JOIN return_request_items i ON i.return_request_id=r.id
            WHERE r.order_id=$1
            ORDER BY r.created_at,r.id,i.order_item_id
            """, connection, transaction))
        {
            command.Parameters.AddWithValue(orderId);
            await using var rows = await command.ExecuteReaderAsync(cancellationToken);
            while (await rows.ReadAsync(cancellationToken))
            {
                var id = rows.GetGuid(0);
                var existing = returns.FindIndex(request => request.ReturnRequestId == id);
                var line = new FulfillmentOrderTimelineLine(rows.GetGuid(3), rows.GetGuid(4), rows.GetString(5), rows.GetInt32(6));
                if (existing < 0)
                    returns.Add(new FulfillmentOrderTimelineReturn(id, rows.GetString(1),
                        rows.GetFieldValue<DateTimeOffset>(2), [line]));
                else
                    returns[existing] = returns[existing] with { Items = [.. returns[existing].Items, line] };
            }
        }

        await InsertAdminOrderTimelineAuditAsync(connection, transaction, audit, "succeeded",
            AdminOrderTimelineApplication.SyntheticReview,
            shipments.Sum(shipment => 1 + (shipment.DeliveredAt is null ? 0 : 1)) + returns.Count,
            cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        return new(shipments, returns);
    }

    public async Task RecordAdminOrderTimelineAuditAsync(AdminOrderTimelineAuditContext audit,
        string outcome, int resultCount, CancellationToken cancellationToken)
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
            INSERT INTO fulfillment_admin_order_timeline_audit_events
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

    public async Task<AdminReturnQueuePage> ReadSyntheticReturnRequestsAsync(int limit,
        AdminReturnRequestCursor? cursor, FulfillmentAdminAuditContext audit, CancellationToken cancellationToken)
    {
        await using var connection = await database.OpenConnectionAsync(cancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken);
        var requests = new List<AdminReturnRequestBuilder>(limit + 1);
        await using (var command = new NpgsqlCommand("""
            SELECT r.id,r.order_id,r.status,r.reason,r.created_at
            FROM return_requests r
            WHERE r.is_synthetic
              AND ($1::timestamptz IS NULL OR (r.created_at,r.id)<($1,$2))
            ORDER BY r.created_at DESC,r.id DESC
            LIMIT $3
            """, connection, transaction))
        {
            command.Parameters.Add(new NpgsqlParameter
            {
                NpgsqlDbType = NpgsqlDbType.TimestampTz,
                Value = (object?)cursor?.CreatedAt ?? DBNull.Value,
            });
            command.Parameters.Add(new NpgsqlParameter
            {
                NpgsqlDbType = NpgsqlDbType.Uuid,
                Value = (object?)cursor?.ReturnRequestId ?? DBNull.Value,
            });
            command.Parameters.AddWithValue(limit + 1);
            await using var rows = await command.ExecuteReaderAsync(cancellationToken);
            while (await rows.ReadAsync(cancellationToken))
                requests.Add(new AdminReturnRequestBuilder(rows.GetGuid(0), rows.GetGuid(1),
                    rows.GetString(2), rows.GetString(3), rows.GetFieldValue<DateTimeOffset>(4)));
        }

        var hasMore = requests.Count > limit;
        if (hasMore) requests.RemoveAt(requests.Count - 1);
        if (requests.Count > 0)
        {
            var byId = requests.ToDictionary(request => request.Id);
            await using var command = new NpgsqlCommand("""
                SELECT i.return_request_id,i.order_item_id,i.seller_order_id,i.seller_id,so.seller_name,i.quantity
                FROM return_request_items i
                JOIN fulfillment_seller_orders so ON so.seller_order_id=i.seller_order_id
                WHERE i.return_request_id = ANY($1)
                ORDER BY i.return_request_id,i.seller_order_id,i.order_item_id
                """, connection, transaction);
            command.Parameters.Add(new NpgsqlParameter
            {
                NpgsqlDbType = NpgsqlDbType.Array | NpgsqlDbType.Uuid,
                Value = requests.Select(request => request.Id).ToArray(),
            });
            await using var rows = await command.ExecuteReaderAsync(cancellationToken);
            while (await rows.ReadAsync(cancellationToken))
                byId[rows.GetGuid(0)].Items.Add(new ReturnItemView(rows.GetGuid(1), rows.GetGuid(2),
                    rows.GetString(3), rows.GetString(4), rows.GetInt32(5)));
        }

        var items = requests.Select(request => new AdminReturnQueueItem(request.Id, request.OrderId,
            request.CreatedAt, request.Status, request.Reason, request.Items)).ToArray();
        var nextCursor = hasMore && requests.Count > 0
            ? AdminReturnQueueCursorCodec.Encode(new AdminReturnRequestCursor(requests[^1].CreatedAt, requests[^1].Id))
            : null;
        await InsertAdminReturnQueueAuditAsync(connection, transaction, audit, "succeeded", items.Length,
            cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        return new AdminReturnQueuePage(items, nextCursor, limit);
    }

    public async Task RecordAdminReturnQueueAuditAsync(FulfillmentAdminAuditContext audit, string outcome,
        int resultCount, CancellationToken cancellationToken)
    {
        await using var connection = await database.OpenConnectionAsync(cancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken);
        await InsertAdminReturnQueueAuditAsync(connection, transaction, audit, outcome, resultCount, cancellationToken);
        await transaction.CommitAsync(cancellationToken);
    }

    public async Task RecordAuditAsync(FulfillmentAudit audit, CancellationToken cancellationToken)
    {
        await using var connection = await database.OpenConnectionAsync(cancellationToken);
        await InsertAuditAsync(connection, null, audit, cancellationToken);
    }

    private static async Task LockAndSyncSourceAsync(NpgsqlConnection connection, NpgsqlTransaction transaction,
        CheckoutFulfillmentOrder source, CancellationToken cancellationToken, string? scopedSellerId = null)
    {
        if (scopedSellerId is not null &&
            (source.SellerOrders.Count != 1 || !string.Equals(source.SellerOrders[0].SellerId, scopedSellerId, StringComparison.Ordinal)))
            throw Conflict("order_snapshot_changed", "Checkout did not return exactly the authenticated seller's order snapshot.");

        await using (var insert = new NpgsqlCommand("""
            INSERT INTO fulfillment_orders(order_id,customer_id,source_status,is_synthetic)
            VALUES ($1,$2,'confirmed',$3) ON CONFLICT (order_id) DO NOTHING
            """, connection, transaction))
        {
            insert.Parameters.AddWithValue(source.OrderId);
            insert.Parameters.AddWithValue(source.CustomerId);
            insert.Parameters.AddWithValue(source.IsSynthetic);
            await insert.ExecuteNonQueryAsync(cancellationToken);
        }
        string customerId;
        string sourceStatus;
        bool? existingSynthetic;
        await using (var row = new NpgsqlCommand(
            "SELECT customer_id,source_status,is_synthetic FROM fulfillment_orders WHERE order_id=$1 FOR UPDATE", connection, transaction))
        {
            row.Parameters.AddWithValue(source.OrderId);
            await using var reader = await row.ExecuteReaderAsync(cancellationToken);
            if (!await reader.ReadAsync(cancellationToken))
                throw Conflict("order_snapshot_changed", "The confirmed order snapshot no longer matches Fulfillment's records.");
            customerId = reader.GetString(0);
            sourceStatus = reader.GetString(1);
            existingSynthetic = reader.IsDBNull(2) ? null : reader.GetBoolean(2);
        }
        if (customerId != source.CustomerId || sourceStatus != "confirmed")
            throw Conflict("order_snapshot_changed", "The confirmed order snapshot no longer matches Fulfillment's records.");
        if (existingSynthetic is null)
        {
            await using var reconcile = new NpgsqlCommand("""
                UPDATE fulfillment_orders SET is_synthetic=$2
                WHERE order_id=$1 AND is_synthetic IS NULL
                """, connection, transaction);
            reconcile.Parameters.AddWithValue(source.OrderId);
            reconcile.Parameters.AddWithValue(source.IsSynthetic);
            if (await reconcile.ExecuteNonQueryAsync(cancellationToken) != 1)
                throw Conflict("order_snapshot_changed", "Checkout provenance could not be reconciled with Fulfillment's projection.");
            existingSynthetic = source.IsSynthetic;
        }
        if (existingSynthetic != source.IsSynthetic)
            throw Conflict("order_snapshot_changed", "The confirmed order snapshot no longer matches Fulfillment's records.");

        foreach (var sellerOrder in source.SellerOrders)
        {
            await using (var insert = new NpgsqlCommand("""
                INSERT INTO fulfillment_seller_orders(seller_order_id,order_id,seller_id,seller_name)
                VALUES ($1,$2,$3,$4) ON CONFLICT (seller_order_id) DO NOTHING
                """, connection, transaction))
            {
                insert.Parameters.AddWithValue(sellerOrder.SellerOrderId);
                insert.Parameters.AddWithValue(source.OrderId);
                insert.Parameters.AddWithValue(sellerOrder.SellerId);
                insert.Parameters.AddWithValue(sellerOrder.SellerName);
                await insert.ExecuteNonQueryAsync(cancellationToken);
            }
            await using (var check = new NpgsqlCommand("""
                SELECT 1 FROM fulfillment_seller_orders
                WHERE seller_order_id=$1 AND order_id=$2 AND seller_id=$3 AND seller_name=$4
                """, connection, transaction))
            {
                check.Parameters.AddWithValue(sellerOrder.SellerOrderId);
                check.Parameters.AddWithValue(source.OrderId);
                check.Parameters.AddWithValue(sellerOrder.SellerId);
                check.Parameters.AddWithValue(sellerOrder.SellerName);
                if (await check.ExecuteScalarAsync(cancellationToken) is null)
                    throw Conflict("order_snapshot_changed", "The seller-order snapshot no longer matches Fulfillment's records.");
            }
            foreach (var item in sellerOrder.Items)
            {
                await using var insert = new NpgsqlCommand("""
                    INSERT INTO fulfillment_order_items(order_item_id,seller_order_id,ordered_quantity)
                    VALUES ($1,$2,$3) ON CONFLICT (order_item_id) DO NOTHING
                    """, connection, transaction);
                insert.Parameters.AddWithValue(item.OrderItemId);
                insert.Parameters.AddWithValue(sellerOrder.SellerOrderId);
                insert.Parameters.AddWithValue(item.Quantity);
                await insert.ExecuteNonQueryAsync(cancellationToken);
                await using var check = new NpgsqlCommand("""
                    SELECT 1 FROM fulfillment_order_items
                    WHERE order_item_id=$1 AND seller_order_id=$2 AND ordered_quantity=$3
                    """, connection, transaction);
                check.Parameters.AddWithValue(item.OrderItemId);
                check.Parameters.AddWithValue(sellerOrder.SellerOrderId);
                check.Parameters.AddWithValue(item.Quantity);
                if (await check.ExecuteScalarAsync(cancellationToken) is null)
                    throw Conflict("order_snapshot_changed", "An order-item quantity no longer matches Fulfillment's records.");
            }
        }

        var sellerOrderCountSql = scopedSellerId is null
            ? "SELECT count(*) FROM fulfillment_seller_orders WHERE order_id=$1"
            : "SELECT count(*) FROM fulfillment_seller_orders WHERE order_id=$1 AND seller_id=$2";
        await using (var count = new NpgsqlCommand(sellerOrderCountSql, connection, transaction))
        {
            count.Parameters.AddWithValue(source.OrderId);
            if (scopedSellerId is not null) count.Parameters.AddWithValue(scopedSellerId);
            if ((long)(await count.ExecuteScalarAsync(cancellationToken) ?? 0L) != source.SellerOrders.Count)
                throw Conflict("order_snapshot_changed", "The seller-order snapshot no longer matches Fulfillment's records.");
        }
        foreach (var sellerOrder in source.SellerOrders)
        {
            await using var count = new NpgsqlCommand("""
                SELECT count(*) FROM fulfillment_order_items WHERE seller_order_id=$1
                """, connection, transaction);
            count.Parameters.AddWithValue(sellerOrder.SellerOrderId);
            if ((long)(await count.ExecuteScalarAsync(cancellationToken) ?? 0L) != sellerOrder.Items.Count)
                throw Conflict("order_snapshot_changed", "The set of order items no longer matches Fulfillment's records.");
        }
    }

    private static async Task<(Guid ShipmentId, string Fingerprint)?> ReadShipmentIdempotencyAsync(
        NpgsqlConnection connection, NpgsqlTransaction transaction, string sellerId, string key,
        CancellationToken cancellationToken)
    {
        await using var command = new NpgsqlCommand(
            "SELECT id,payload_fingerprint FROM shipments WHERE seller_id=$1 AND idempotency_key=$2", connection, transaction);
        command.Parameters.AddWithValue(sellerId);
        command.Parameters.AddWithValue(key);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        return await reader.ReadAsync(cancellationToken) ? (reader.GetGuid(0), reader.GetString(1).Trim()) : null;
    }

    private static async Task<(Guid ReturnId, string Fingerprint)?> ReadReturnIdempotencyAsync(
        NpgsqlConnection connection, NpgsqlTransaction transaction, string customerId, string key,
        CancellationToken cancellationToken)
    {
        await using var command = new NpgsqlCommand(
            "SELECT id,payload_fingerprint FROM return_requests WHERE customer_id=$1 AND idempotency_key=$2", connection, transaction);
        command.Parameters.AddWithValue(customerId);
        command.Parameters.AddWithValue(key);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        return await reader.ReadAsync(cancellationToken) ? (reader.GetGuid(0), reader.GetString(1).Trim()) : null;
    }

    private static async Task<long> SumShipmentQuantityAsync(NpgsqlConnection connection, NpgsqlTransaction transaction,
        Guid? sellerOrderId, Guid orderItemId, bool deliveredOnly, CancellationToken cancellationToken)
    {
        var filterSellerOrder = sellerOrderId.HasValue ? "AND s.seller_order_id=$2" : string.Empty;
        var status = deliveredOnly ? "AND s.status='delivered'" : string.Empty;
        var sql = $"""
            SELECT COALESCE(sum(si.quantity),0)
            FROM shipment_items si JOIN shipments s ON s.id=si.shipment_id
            WHERE si.order_item_id=$1 {filterSellerOrder} {status}
            """;
        await using var command = new NpgsqlCommand(sql, connection, transaction);
        command.Parameters.AddWithValue(orderItemId);
        if (sellerOrderId.HasValue) command.Parameters.AddWithValue(sellerOrderId.Value);
        return (long)(await command.ExecuteScalarAsync(cancellationToken) ?? 0L);
    }

    private static async Task<long> SumRequestedReturnQuantityAsync(NpgsqlConnection connection,
        NpgsqlTransaction transaction, Guid orderId, Guid orderItemId, CancellationToken cancellationToken)
    {
        await using var command = new NpgsqlCommand("""
            SELECT COALESCE(sum(i.quantity),0)
            FROM return_request_items i JOIN return_requests r ON r.id=i.return_request_id
            WHERE r.order_id=$1 AND i.order_item_id=$2 AND r.status='requested'
            """, connection, transaction);
        command.Parameters.AddWithValue(orderId);
        command.Parameters.AddWithValue(orderItemId);
        return (long)(await command.ExecuteScalarAsync(cancellationToken) ?? 0L);
    }

    private static async Task AcquireIdempotencyLockAsync(NpgsqlConnection connection, NpgsqlTransaction transaction,
        string actorType, string actorId, string key, CancellationToken cancellationToken)
    {
        var bytes = SHA256.HashData(Encoding.UTF8.GetBytes($"{actorType}\n{actorId}\n{key}"));
        var lockId = BinaryPrimitives.ReadInt64BigEndian(bytes);
        await using var command = new NpgsqlCommand("SELECT pg_advisory_xact_lock($1)", connection, transaction);
        command.Parameters.AddWithValue(lockId);
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    private static async Task<ShipmentView?> ReadShipmentAsync(NpgsqlConnection connection,
        NpgsqlTransaction? transaction, Guid shipmentId, CancellationToken cancellationToken)
    {
        Guid orderId;
        Guid sellerOrderId;
        string sellerId;
        string sellerName;
        string carrier;
        string tracking;
        string status;
        DateTimeOffset createdAt;
        DateTimeOffset? deliveredAt;
        await using (var command = new NpgsqlCommand("""
            SELECT s.order_id,s.seller_order_id,s.seller_id,so.seller_name,s.carrier,s.tracking_number,s.status,s.created_at,s.delivered_at
            FROM shipments s JOIN fulfillment_seller_orders so ON so.seller_order_id=s.seller_order_id
            WHERE s.id=$1
            """, connection, transaction))
        {
            command.Parameters.AddWithValue(shipmentId);
            await using var reader = await command.ExecuteReaderAsync(cancellationToken);
            if (!await reader.ReadAsync(cancellationToken)) return null;
            orderId = reader.GetGuid(0);
            sellerOrderId = reader.GetGuid(1);
            sellerId = reader.GetString(2);
            sellerName = reader.GetString(3);
            carrier = reader.GetString(4);
            tracking = reader.GetString(5);
            status = reader.GetString(6);
            createdAt = reader.GetFieldValue<DateTimeOffset>(7);
            deliveredAt = reader.IsDBNull(8) ? null : reader.GetFieldValue<DateTimeOffset>(8);
        }
        var items = new List<ShipmentItemView>();
        await using (var command = new NpgsqlCommand(
            "SELECT order_item_id,quantity FROM shipment_items WHERE shipment_id=$1 ORDER BY order_item_id", connection, transaction))
        {
            command.Parameters.AddWithValue(shipmentId);
            await using var reader = await command.ExecuteReaderAsync(cancellationToken);
            while (await reader.ReadAsync(cancellationToken)) items.Add(new(reader.GetGuid(0), reader.GetInt32(1)));
        }
        return new(shipmentId, orderId, sellerOrderId, sellerId, sellerName, carrier, tracking, status, createdAt, deliveredAt, items);
    }

    private static async Task<ReturnRequestView?> ReadReturnRequestAsync(NpgsqlConnection connection,
        NpgsqlTransaction? transaction, Guid returnId, CancellationToken cancellationToken)
    {
        Guid orderId;
        string status;
        string reason;
        DateTimeOffset createdAt;
        await using (var command = new NpgsqlCommand(
            "SELECT order_id,status,reason,created_at FROM return_requests WHERE id=$1", connection, transaction))
        {
            command.Parameters.AddWithValue(returnId);
            await using var reader = await command.ExecuteReaderAsync(cancellationToken);
            if (!await reader.ReadAsync(cancellationToken)) return null;
            orderId = reader.GetGuid(0);
            status = reader.GetString(1);
            reason = reader.GetString(2);
            createdAt = reader.GetFieldValue<DateTimeOffset>(3);
        }
        var items = new List<ReturnItemView>();
        await using (var command = new NpgsqlCommand("""
            SELECT i.order_item_id,i.seller_order_id,i.seller_id,so.seller_name,i.quantity
            FROM return_request_items i JOIN fulfillment_seller_orders so ON so.seller_order_id=i.seller_order_id
            WHERE i.return_request_id=$1 ORDER BY i.seller_order_id,i.order_item_id
            """, connection, transaction))
        {
            command.Parameters.AddWithValue(returnId);
            await using var reader = await command.ExecuteReaderAsync(cancellationToken);
            while (await reader.ReadAsync(cancellationToken))
                items.Add(new(reader.GetGuid(0), reader.GetGuid(1), reader.GetString(2), reader.GetString(3), reader.GetInt32(4)));
        }
        return new(returnId, orderId, status, reason, createdAt, items);
    }

    private static async Task InsertAdminReturnQueueAuditAsync(NpgsqlConnection connection,
        NpgsqlTransaction transaction, FulfillmentAdminAuditContext audit, string outcome, int resultCount,
        CancellationToken cancellationToken)
    {
        await using var command = new NpgsqlCommand("""
            INSERT INTO fulfillment_admin_audit_events
                (id,actor_id,actor_type,permission,action,target_type,scope_type,scope_id,
                 case_reference,reason_code,outcome,correlation_id,result_count)
            VALUES($1,$2,$3,'fulfillment.returns.read','return-request-list-read',
                   'return-request-list','global','*',$4,$5,$6,$7,$8)
            """, connection, transaction);
        command.Parameters.AddWithValue(Guid.NewGuid());
        command.Parameters.AddWithValue(audit.ActorId);
        command.Parameters.AddWithValue(audit.ActorType);
        command.Parameters.AddWithValue(audit.CaseReference);
        command.Parameters.AddWithValue(audit.ReasonCode);
        command.Parameters.AddWithValue(outcome);
        command.Parameters.AddWithValue(audit.CorrelationId);
        command.Parameters.AddWithValue(resultCount);
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    private sealed class AdminReturnRequestBuilder(Guid id, Guid orderId, string status, string reason,
        DateTimeOffset createdAt)
    {
        public Guid Id { get; } = id;
        public Guid OrderId { get; } = orderId;
        public string Status { get; } = status;
        public string Reason { get; } = reason;
        public DateTimeOffset CreatedAt { get; } = createdAt;
        public List<ReturnItemView> Items { get; } = [];
    }

    private static async Task InsertAuditAsync(NpgsqlConnection connection, NpgsqlTransaction? transaction,
        FulfillmentAudit audit, CancellationToken cancellationToken)
    {
        await using var command = new NpgsqlCommand("""
            INSERT INTO fulfillment_audit_events
                (id,actor_type,actor_id,action,order_id,seller_order_id,resource_id,outcome,reason_code,correlation_id)
            VALUES ($1,$2,$3,$4,$5,$6,$7,$8,$9,$10)
            """, connection, transaction);
        command.Parameters.AddWithValue(Guid.NewGuid());
        command.Parameters.AddWithValue(audit.ActorType);
        command.Parameters.AddWithValue(audit.ActorId);
        command.Parameters.AddWithValue(audit.Action);
        command.Parameters.AddWithValue(NpgsqlDbType.Uuid, audit.OrderId is null ? DBNull.Value : audit.OrderId.Value);
        command.Parameters.AddWithValue(NpgsqlDbType.Uuid, audit.SellerOrderId is null ? DBNull.Value : audit.SellerOrderId.Value);
        command.Parameters.AddWithValue(NpgsqlDbType.Uuid, audit.ResourceId is null ? DBNull.Value : audit.ResourceId.Value);
        command.Parameters.AddWithValue(audit.Outcome);
        command.Parameters.AddWithValue(NpgsqlDbType.Text, audit.ReasonCode is null ? DBNull.Value : audit.ReasonCode);
        command.Parameters.AddWithValue(NpgsqlDbType.Text, audit.CorrelationId is null ? DBNull.Value : audit.CorrelationId);
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    private static FulfillmentFailure Conflict(string code, string title) => new(409, code, title);
}

internal static class CryptographicText
{
    public static bool FixedEquals(string first, string second)
    {
        var left = System.Text.Encoding.UTF8.GetBytes(first);
        var right = System.Text.Encoding.UTF8.GetBytes(second);
        return left.Length == right.Length && System.Security.Cryptography.CryptographicOperations.FixedTimeEquals(left, right);
    }
}
