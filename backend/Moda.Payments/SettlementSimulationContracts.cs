namespace Moda.Payments;

public sealed record SettlementSimulationRequest(DateOnly StartDate, DateOnly EndDate);
public sealed record SettlementWindowView(DateOnly StartDate, DateOnly EndDate, string TimeZone,
    DateTimeOffset StartsAtInclusive, DateTimeOffset EndsAtExclusive);
public sealed record SettlementCommissionView(int RateBasisPoints, decimal RatePercent, long TotalMinor,
    string Policy, string PostFirstYearPolicy);
public sealed record SettlementProviderFeeView(bool Calculated, bool Deducted, string AllocationStatus);
public sealed record SettlementSellerView(string SellerId, long GrossCapturedMinor, long CommissionMinor,
    long GrossBeforeUnknownProviderFeesMinor, int SellerOrderCount);
public sealed record SettlementOrderView(Guid OrderId, DateTimeOffset CapturedAt, long GrossCapturedMinor,
    long UnallocatedDeliveryMinor, string Currency, bool ReturnReviewRequired);
public sealed record SettlementSimulationView(Guid RunId, string Status, SettlementWindowView Window,
    DateTimeOffset GeneratedAt, string GeneratedBy, string Currency, long GrossCapturedMinor,
    long UnallocatedDeliveryMinor,
    SettlementCommissionView Commission, SettlementProviderFeeView ProviderFees,
    bool MoneyTransferExecuted, int OrderCount, int SellerCount,
    IReadOnlyList<SettlementSellerView> Sellers, IReadOnlyList<SettlementOrderView> Orders);
public sealed record SettlementSimulationResult(SettlementSimulationView Simulation, bool Replayed);

public sealed record FulfillmentReturnReviewView(Guid OrderId, bool ReturnReviewRequired);

public sealed class SettlementWindow(DateOnly startDate, DateOnly endDate, TimeZoneInfo timeZone,
    DateTimeOffset startsAtInclusive, DateTimeOffset endsAtExclusive)
{
    public DateOnly StartDate { get; } = startDate;
    public DateOnly EndDate { get; } = endDate;
    public TimeZoneInfo TimeZone { get; } = timeZone;
    public DateTimeOffset StartsAtInclusive { get; } = startsAtInclusive;
    public DateTimeOffset EndsAtExclusive { get; } = endsAtExclusive;
}

internal sealed record CapturedSellerSplit(Guid AttemptId, Guid OrderId, long AttemptAmountMinor,
    long NonSellerAmountMinor,
    string Currency, DateTimeOffset CapturedAt, Guid SellerOrderId, string SellerId,
    long GrossAmountMinor, long CommissionAmountMinor, long SellerAmountMinor);

internal sealed record SettlementSimulationMaterial(SettlementWindow Window, DateTimeOffset GeneratedAt,
    string GeneratedBy, long GrossCapturedMinor, long UnallocatedDeliveryMinor,
    IReadOnlyList<SettlementSellerView> Sellers,
    IReadOnlyList<SettlementOrderView> Orders, IReadOnlyList<CapturedSellerSplit> Splits);
