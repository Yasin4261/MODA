using System.Net;
using System.Net.Http.Json;
using System.Security.Claims;
using System.Text.Json;

sealed class AdminOrderTimelineGateway(IHttpClientFactory clients)
{
    public const string Capability = "orders.timeline.read";
    public const string SyntheticReview = "synthetic_order_timeline_review";
    public const string InvalidCaseContext = "invalid_case_context";
    public const string InvalidReasonCode = "invalid_reason_code";
    public const string MissingRequestMarker = "missing_request_marker";
    public const string DeniedRoleOrGrant = "denied_role_or_grant";

    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        PropertyNameCaseInsensitive = true,
    };

    public static bool IsValidCaseReference(string? value) =>
        value is { Length: >= 3 and <= 64 } && IsAsciiAlphaNumeric(value[0]) && IsAsciiAlphaNumeric(value[^1]) &&
        value.All(character => IsAsciiAlphaNumeric(character) || character is '-' or '_' or '.');

    public async Task<IResult> ReadAsync(Guid orderId, HttpContext context, ClaimsPrincipal user,
        IAdminGrantAuthorization authorization)
    {
        if (user.Identity?.IsAuthenticated != true)
            return Results.Problem(statusCode: StatusCodes.Status401Unauthorized, title: "Admin session required.");

        var actorId = user.FindFirstValue(ClaimTypes.NameIdentifier);
        if (string.IsNullOrWhiteSpace(actorId) || actorId.Length > 450 || actorId.Any(char.IsControl))
            return Results.Problem(statusCode: StatusCodes.Status401Unauthorized, title: "Admin session required.");

        var caseReference = context.Request.Headers["X-Moda-Case-Reference"].ToString();
        var reasonCode = context.Request.Headers["X-Moda-Reason-Code"].ToString();
        string? denial = null;
        if (!IsValidCaseReference(caseReference)) denial = InvalidCaseContext;
        else if (reasonCode != SyntheticReview) denial = InvalidReasonCode;
        else if (context.Request.Headers["X-Moda-Request"] != "1") denial = MissingRequestMarker;
        else if (!user.IsInRole("Admin") || !authorization.HasGlobal(user, Capability)) denial = DeniedRoleOrGrant;

        if (denial is not null)
        {
            try
            {
                await RecordDeniedReadAsync(orderId, context, user, actorId, denial);
            }
            catch (Exception exception) when (IsDependencyFailure(exception))
            {
                return Unavailable();
            }
            return Results.Problem(statusCode: denial is MissingRequestMarker or DeniedRoleOrGrant
                    ? StatusCodes.Status403Forbidden : StatusCodes.Status400BadRequest,
                title: denial is MissingRequestMarker or DeniedRoleOrGrant
                    ? "Order timeline read is not authorized." : "Order timeline context is invalid.");
        }

        try
        {
            using var checkoutRequest = CreateReadRequest("admin-order-timeline-checkout",
                $"internal/v1/admin/orders/{orderId:D}/timeline", context, user, actorId, caseReference);
            using var checkoutResponse = await clients.CreateClient("admin-order-timeline-checkout")
                .SendAsync(checkoutRequest, context.RequestAborted);
            if (checkoutResponse.StatusCode == HttpStatusCode.NotFound)
                return Results.Problem(statusCode: StatusCodes.Status404NotFound, title: "Order not found.");
            if (!checkoutResponse.IsSuccessStatusCode) return Unavailable();
            var checkout = await checkoutResponse.Content.ReadFromJsonAsync<CheckoutTimeline>(Json,
                context.RequestAborted);
            if (checkout is null || checkout.OrderId != orderId || !checkout.IsSynthetic || checkout.StatusEvents is null)
                return Unavailable();

            var paymentTask = ReadServiceAsync<PaymentTimeline>("admin-order-timeline-payments",
                $"internal/v1/admin/orders/{orderId:D}/timeline", context, user, actorId, caseReference);
            var fulfillmentTask = ReadServiceAsync<FulfillmentTimeline>("admin-order-timeline-fulfillment",
                $"internal/v1/admin/orders/{orderId:D}/timeline", context, user, actorId, caseReference,
                checkoutVerifiedSynthetic: true);
            await Task.WhenAll(paymentTask, fulfillmentTask);
            var payments = await paymentTask;
            var fulfillment = await fulfillmentTask;
            if (payments.Attempts is null || payments.Events is null || fulfillment.Shipments is null ||
                fulfillment.Returns is null)
                return Unavailable();

            return Results.Ok(new AdminOrderTimelineResponse(orderId, checkout.Status, checkout.Currency,
                checkout.PayableTotalMinor, checkout.CreatedAt, checkout.StatusEvents, payments, fulfillment));
        }
        catch (Exception exception) when (IsDependencyFailure(exception))
        {
            return Unavailable();
        }
    }

    public async Task RecordDeniedReadAsync(Guid orderId, HttpContext context, ClaimsPrincipal user,
        string actorId, string reasonCode)
    {
        var caseReference = context.Request.Headers["X-Moda-Case-Reference"].ToString();
        if (!IsValidCaseReference(caseReference)) caseReference = "missing-case";
        var actorType = user.IsInRole("Admin") ? "admin" : user.IsInRole("Seller") ? "seller" :
            user.IsInRole("Customer") ? "customer" : "other";
        await Task.WhenAll(
            RecordDeniedAsync("admin-order-timeline-checkout", orderId, context, actorId, actorType,
                caseReference, reasonCode),
            RecordDeniedAsync("admin-order-timeline-payments", orderId, context, actorId, actorType,
                caseReference, reasonCode),
            RecordDeniedAsync("admin-order-timeline-fulfillment", orderId, context, actorId, actorType,
                caseReference, reasonCode));
    }

    private async Task<T> ReadServiceAsync<T>(string clientName, string path, HttpContext context,
        ClaimsPrincipal user, string actorId, string caseReference, bool checkoutVerifiedSynthetic = false)
    {
        using var request = CreateReadRequest(clientName, path, context, user, actorId, caseReference,
            checkoutVerifiedSynthetic);
        using var response = await clients.CreateClient(clientName).SendAsync(request, context.RequestAborted);
        if (!response.IsSuccessStatusCode)
            throw new HttpRequestException("An order timeline service rejected or could not complete the read.",
                null, response.StatusCode);
        return await response.Content.ReadFromJsonAsync<T>(Json, context.RequestAborted)
            ?? throw new HttpRequestException("An order timeline service returned an empty response.");
    }

    private async Task RecordDeniedAsync(string clientName, Guid orderId, HttpContext context,
        string actorId, string actorType, string caseReference, string reasonCode)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post,
            $"internal/v1/admin/orders/{orderId:D}/timeline/denied-read");
        AddTrustedHeaders(request, context, actorId, actorType, caseReference, reasonCode);
        using var response = await clients.CreateClient(clientName).SendAsync(request, context.RequestAborted);
        if (!response.IsSuccessStatusCode)
            throw new HttpRequestException("An order timeline service could not record a denied read.",
                null, response.StatusCode);
    }

    private HttpRequestMessage CreateReadRequest(string clientName, string path, HttpContext context,
        ClaimsPrincipal user, string actorId, string caseReference, bool checkoutVerifiedSynthetic = false)
    {
        var request = new HttpRequestMessage(HttpMethod.Get, path);
        var actorType = user.IsInRole("Admin") ? "admin" : user.IsInRole("Seller") ? "seller" :
            user.IsInRole("Customer") ? "customer" : "other";
        AddTrustedHeaders(request, context, actorId, actorType, caseReference, SyntheticReview);
        if (checkoutVerifiedSynthetic)
            request.Headers.TryAddWithoutValidation("X-Moda-Checkout-Verified-Synthetic", "true");
        return request;
    }

    private static void AddTrustedHeaders(HttpRequestMessage request, HttpContext context,
        string actorId, string actorType, string caseReference, string reasonCode)
    {
        request.Headers.TryAddWithoutValidation("X-Moda-Request", "1");
        request.Headers.TryAddWithoutValidation("X-Moda-Admin-Id", actorId);
        request.Headers.TryAddWithoutValidation("X-Moda-Admin-Actor-Type", actorType);
        request.Headers.TryAddWithoutValidation("X-Moda-Admin-Capability", Capability);
        request.Headers.TryAddWithoutValidation("X-Moda-Case-Reference", caseReference);
        request.Headers.TryAddWithoutValidation("X-Moda-Reason-Code", reasonCode);
        RequestCorrelation.AddHeader(request, context);
    }

    private static bool IsDependencyFailure(Exception exception) =>
        exception is HttpRequestException or TimeoutException or JsonException or TaskCanceledException;

    private static IResult Unavailable() => Results.Problem(statusCode: StatusCodes.Status503ServiceUnavailable,
        title: "Order timeline is temporarily unavailable.");

    private static bool IsAsciiAlphaNumeric(char value) =>
        value is >= 'a' and <= 'z' or >= 'A' and <= 'Z' or >= '0' and <= '9';
}

sealed record AdminOrderTimelineResponse(Guid OrderId, string Status, string Currency,
    long PayableTotalMinor, DateTimeOffset CreatedAt, IReadOnlyList<CheckoutTimelineStatusEvent> StatusEvents,
    PaymentTimeline Payments, FulfillmentTimeline Fulfillment);
sealed record CheckoutTimeline(Guid OrderId, string Status, string Currency, long PayableTotalMinor,
    DateTimeOffset CreatedAt, bool IsSynthetic, IReadOnlyList<CheckoutTimelineStatusEvent> StatusEvents);
sealed record CheckoutTimelineStatusEvent(long EventId, string? PreviousStatus, string Status,
    DateTimeOffset OccurredAt, bool IsBaseline);
sealed record PaymentTimeline(IReadOnlyList<PaymentTimelineAttempt> Attempts,
    IReadOnlyList<PaymentTimelineEvent> Events);
sealed record PaymentTimelineAttempt(Guid AttemptId, string Status, long AmountMinor, string Currency,
    DateTimeOffset CreatedAt, DateTimeOffset UpdatedAt, DateTimeOffset? CapturedAt);
sealed record PaymentTimelineEvent(Guid AttemptId, string Outcome, string Status,
    DateTimeOffset ReceivedAt, DateTimeOffset? ProcessedAt);
sealed record FulfillmentTimeline(IReadOnlyList<FulfillmentTimelineShipment> Shipments,
    IReadOnlyList<FulfillmentTimelineReturn> Returns);
sealed record FulfillmentTimelineShipment(Guid ShipmentId, Guid SellerOrderId, string SellerId,
    string Status, DateTimeOffset CreatedAt, DateTimeOffset? DeliveredAt,
    IReadOnlyList<FulfillmentTimelineLine> Items);
sealed record FulfillmentTimelineReturn(Guid ReturnRequestId, string Status, DateTimeOffset CreatedAt,
    IReadOnlyList<FulfillmentTimelineLine> Items);
sealed record FulfillmentTimelineLine(Guid OrderItemId, Guid SellerOrderId, string SellerId, int Quantity);
