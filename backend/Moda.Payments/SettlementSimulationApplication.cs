namespace Moda.Payments;

public sealed class SettlementSimulationApplication(
    SettlementSimulationStore store,
    IFulfillmentReturnReviewReader fulfillment)
{
    public const string TimeZoneId = "Europe/Istanbul";
    public const string CommissionPolicy = "0% MODA commission during the owner-confirmed first 12 months from live launch; no launch date is configured, so this report applies the selected pilot assumption to the supplied window.";
    public const string PostFirstYearPolicy = "Undecided; no post-first-year commission is calculated.";

    public async Task<SettlementSimulationResult> RunAsync(SettlementSimulationRequest? request,
        string actorId, string? correlationId, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(actorId) || actorId.Length > 450 || actorId.Any(char.IsControl))
            throw new PaymentsFailure(401, "admin_session_required", "A validated Admin session is required.");
        var window = CreateWindow(request);

        var existing = await store.GetByWindowAsync(window.StartDate, window.EndDate, cancellationToken);
        if (existing is not null)
        {
            await store.RecordReplayAsync(existing.RunId, actorId, NormalizeCorrelationId(correlationId), cancellationToken);
            return new(existing, true);
        }

        var splits = await store.ReadCapturedSplitsAsync(window, cancellationToken);
        var capturedOrders = ValidateAndGroupCapturedOrders(splits);
        var returnReviewByOrder = new Dictionary<Guid, bool>();
        foreach (var orderId in capturedOrders.Select(order => order.OrderId).Order())
        {
            // Fail closed: never create a report that silently treats an unavailable return lookup as false.
            returnReviewByOrder.Add(orderId, await fulfillment.HasReturnRequestAsync(orderId,
                NormalizeCorrelationId(correlationId) ?? string.Empty, cancellationToken));
        }

        var sellers = AggregateSellers(splits);
        var orders = capturedOrders.Select(order => new SettlementOrderView(order.OrderId, order.CapturedAt,
            order.AmountMinor, order.NonSellerAmountMinor, "TRY", returnReviewByOrder[order.OrderId]))
            .OrderBy(order => order.OrderId).ToArray();
        var grossTotal = SumChecked(capturedOrders.Select(order => order.AmountMinor));
        var unallocatedDeliveryTotal = SumChecked(capturedOrders.Select(order => order.NonSellerAmountMinor));
        var material = new SettlementSimulationMaterial(window, DateTimeOffset.UtcNow, actorId,
            grossTotal, unallocatedDeliveryTotal, sellers, orders, splits);
        return await store.CreateOrReplayAsync(material, cancellationToken);
    }

    public Task<SettlementSimulationView?> GetAsync(DateOnly startDate, DateOnly endDate,
        CancellationToken cancellationToken)
    {
        _ = CreateWindow(new(startDate, endDate));
        return store.GetByWindowAsync(startDate, endDate, cancellationToken);
    }

    public static SettlementWindow CreateWindow(SettlementSimulationRequest? request)
    {
        if (request is null)
            throw new PaymentsFailure(400, "invalid_settlement_window", "Provide an explicit Monday-to-Sunday date window.");
        var start = request.StartDate;
        var end = request.EndDate;
        if (start == default || end == default || start.DayOfWeek != DayOfWeek.Monday ||
            end.DayNumber - start.DayNumber != 6)
            throw new PaymentsFailure(400, "invalid_settlement_window", "The report window must be exactly Monday through Sunday.");

        var timeZone = TimeZoneInfo.FindSystemTimeZoneById(TimeZoneId);
        var today = DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(DateTimeOffset.UtcNow, timeZone).DateTime);
        if (start > today)
            throw new PaymentsFailure(400, "future_settlement_window", "A report window cannot start in the future.");

        var startLocal = DateTime.SpecifyKind(start.ToDateTime(TimeOnly.MinValue), DateTimeKind.Unspecified);
        var endExclusiveLocal = DateTime.SpecifyKind(end.AddDays(1).ToDateTime(TimeOnly.MinValue), DateTimeKind.Unspecified);
        var startUtc = TimeZoneInfo.ConvertTimeToUtc(startLocal, timeZone);
        var endUtc = TimeZoneInfo.ConvertTimeToUtc(endExclusiveLocal, timeZone);
        return new(start, end, timeZone,
            new DateTimeOffset(startUtc, TimeSpan.Zero), new DateTimeOffset(endUtc, TimeSpan.Zero));
    }

    private IReadOnlyList<SettlementSellerView> AggregateSellers(IReadOnlyList<CapturedSellerSplit> splits)
    {
        var sellers = new List<SettlementSellerView>();
        foreach (var group in splits.GroupBy(split => split.SellerId, StringComparer.Ordinal).OrderBy(group => group.Key, StringComparer.Ordinal))
        {
            var gross = SumChecked(group.Select(split => split.GrossAmountMinor));
            var sellerOrderCount = group.Select(split => split.SellerOrderId).Distinct().Count();
            sellers.Add(new(group.Key, gross, 0, gross, sellerOrderCount));
        }
        return sellers;
    }

    private IReadOnlyList<CapturedOrderTotal> ValidateAndGroupCapturedOrders(IReadOnlyList<CapturedSellerSplit> splits)
    {
        var output = new List<CapturedOrderTotal>();
        foreach (var attempt in splits.GroupBy(split => split.AttemptId))
        {
            var first = attempt.First();
            if (first.AttemptAmountMinor <= 0 || first.NonSellerAmountMinor < 0 || first.Currency != "TRY" || first.CapturedAt == default ||
                attempt.Any(split => split.OrderId != first.OrderId || split.AttemptAmountMinor != first.AttemptAmountMinor ||
                    split.NonSellerAmountMinor != first.NonSellerAmountMinor ||
                    split.Currency != first.Currency || split.CapturedAt != first.CapturedAt ||
                    split.GrossAmountMinor <= 0 || split.CommissionAmountMinor != 0 ||
                    split.SellerAmountMinor != split.GrossAmountMinor || string.IsNullOrWhiteSpace(split.SellerId) ||
                    split.SellerId.Length > 64 || split.SellerId.Any(char.IsControl) ||
                    split.SellerOrderId == Guid.Empty || split.OrderId == Guid.Empty))
                throw new PaymentsFailure(409, "captured_split_invalid", "A captured payment split is not eligible for settlement simulation.");
            var splitGross = SumChecked(attempt.Select(split => split.GrossAmountMinor));
            if (checked(splitGross + first.NonSellerAmountMinor) != first.AttemptAmountMinor)
                throw new PaymentsFailure(409, "captured_split_mismatch", "Seller merchandise and unallocated delivery amounts do not match the payment total.");
            if (attempt.Select(split => split.SellerOrderId).Distinct().Count() != attempt.Count())
                throw new PaymentsFailure(409, "captured_split_invalid", "A captured payment contains duplicate seller-order splits.");
            output.Add(new(first.OrderId, first.CapturedAt, first.AttemptAmountMinor, first.NonSellerAmountMinor));
        }
        if (output.Select(order => order.OrderId).Distinct().Count() != output.Count)
            throw new PaymentsFailure(409, "duplicate_captured_order", "More than one captured attempt exists for an order; reconcile it before reporting.");
        return output;
    }

    private static long SumChecked(IEnumerable<long> values)
    {
        try { return values.Aggregate(0L, (sum, value) => checked(sum + value)); }
        catch (OverflowException)
        {
            throw new PaymentsFailure(409, "settlement_total_overflow", "Captured seller totals exceed the supported report amount.");
        }
    }

    private static string? NormalizeCorrelationId(string? correlationId) =>
        !string.IsNullOrWhiteSpace(correlationId) && correlationId.Length <= 128 && !correlationId.Any(char.IsControl)
            ? correlationId : null;

    private sealed record CapturedOrderTotal(Guid OrderId, DateTimeOffset CapturedAt, long AmountMinor,
        long NonSellerAmountMinor);
}
