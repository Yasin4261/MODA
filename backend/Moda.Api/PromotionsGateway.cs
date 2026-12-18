using System.Net.Http.Json;
using System.Security.Claims;

sealed class PromotionsGateway(HttpClient client)
{
    public Task RelaySeller(HttpContext context, ClaimsPrincipal user) =>
        Send(context, new HttpRequestMessage(context.Request.Method == "GET" ? HttpMethod.Get : HttpMethod.Post,
            SellerPath(user, "") + context.Request.QueryString.Value), user.FindFirstValue("moda:seller-id"));

    public Task Create(HttpContext context, ClaimsPrincipal user, ShareLinkCreateRequest input)
    {
        var request = new HttpRequestMessage(HttpMethod.Post, SellerPath(user, ""))
        {
            Content = JsonContent.Create(input, options: JsonDefaults.Web),
        };
        return Send(context, request, user.FindFirstValue("moda:seller-id"));
    }

    public Task Revoke(HttpContext context, ClaimsPrincipal user, Guid id)
    {
        var request = new HttpRequestMessage(HttpMethod.Post, SellerPath(user, "/" + id.ToString("D") + "/revoke"))
        {
            Content = JsonContent.Create(new { }, options: JsonDefaults.Web),
        };
        return Send(context, request);
    }

    public Task RelayView(HttpContext context, ShareLinkViewRequest input)
    {
        var request = new HttpRequestMessage(HttpMethod.Post, "internal/v1/share-links/views")
        {
            Content = JsonContent.Create(input, options: JsonDefaults.Web),
        };
        return Send(context, request);
    }

    public Task RelayInteraction(HttpContext context, CampaignInteractionRequest input, string kind)
    {
        var request = new HttpRequestMessage(HttpMethod.Post, "internal/v1/share-links/interactions/" + kind)
        {
            Content = JsonContent.Create(input, options: JsonDefaults.Web),
        };
        return Send(context, request);
    }

    private async Task Send(HttpContext context, HttpRequestMessage request, string? sellerId = null)
    {
        using (request)
        {
            request.Headers.TryAddWithoutValidation("X-Moda-Request", "1");
            using var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, context.RequestAborted);
            context.Response.StatusCode = (int)response.StatusCode;
            context.Response.Headers.CacheControl = "no-store";
            if (response.Headers.Location is not null)
                context.Response.Headers.Location = request.Method == HttpMethod.Post && request.RequestUri?.AbsolutePath.EndsWith("/share-links", StringComparison.Ordinal) == true
                    ? "/api/v1/seller/share-links"
                    : response.Headers.Location.ToString();
            if (response.Content.Headers.ContentLength == 0) return;
            context.Response.ContentType = response.Content.Headers.ContentType?.ToString() ?? "application/json";
            if (response.IsSuccessStatusCode && request.Method == HttpMethod.Get)
            {
                var result = await response.Content.ReadFromJsonAsync<ShareLinkListResponse>(JsonDefaults.Web, context.RequestAborted);
                var items = result?.Items.Select(item => item with
                {
                    ShareUrl = item.Code is null ? null : SharePath(item, sellerId),
                }).ToArray() ?? [];
                await context.Response.WriteAsJsonAsync(new ShareLinkListResponse(items, result?.HasMore ?? false,
                    result?.NextCursor), JsonDefaults.Web, context.RequestAborted);
                return;
            }
            if (response.IsSuccessStatusCode && request.Method == HttpMethod.Post && request.RequestUri?.AbsolutePath.EndsWith("/share-links", StringComparison.Ordinal) == true)
            {
                var created = await response.Content.ReadFromJsonAsync<ShareLinkView>(JsonDefaults.Web, context.RequestAborted);
                if (created?.Code is { Length: > 0 })
                {
                    created = created with
                    {
                        ShareUrl = SharePath(created, sellerId),
                    };
                    await context.Response.WriteAsJsonAsync(created, JsonDefaults.Web, context.RequestAborted);
                    return;
                }
            }
            await response.Content.CopyToAsync(context.Response.Body, context.RequestAborted);
        }
    }

    private static string SharePath(ShareLinkView link, string? sellerId) =>
        "/products/" + link.ProductSlug + "?variant=" + link.VariantId.ToString("D") +
        (sellerId is null ? "" : "&seller=" + Uri.EscapeDataString(sellerId)) +
        "#campaign=" + Uri.EscapeDataString(link.Code!);

    private static string SellerPath(ClaimsPrincipal user, string suffix)
    {
        var sellerId = user.FindFirstValue("moda:seller-id");
        if (string.IsNullOrWhiteSpace(sellerId)) throw new InvalidOperationException("The signed-in Seller has no seller identity.");
        return "internal/v1/sellers/" + Uri.EscapeDataString(sellerId) + "/share-links" + suffix;
    }
}

sealed record ShareLinkListResponse(IReadOnlyList<ShareLinkView> Items, bool HasMore = false, string? NextCursor = null);
sealed record ShareLinkView(Guid Id, Guid OfferId, Guid VariantId, string ProductSlug, string Channel, string? Code,
    long ProductPageLoads, DateTimeOffset CreatedAt, DateTimeOffset? RevokedAt, long ConfirmedOrders = 0,
    Guid? CategoryId = null, string? CategoryName = null, long SuccessfulCartAdds = 0, long QuotesCreated = 0,
    long PaymentAttemptsStarted = 0, long PaymentAttemptsFailed = 0, long PaymentAttemptsCaptured = 0,
    int PurchasedBoutiquesOmitted = 0, bool PurchasedBoutiquesHasMore = false,
    IReadOnlyList<PurchasedBoutiqueSummary>? PurchasedBoutiques = null,
    IReadOnlyList<CampaignFitVariantSummary>? FitVariants = null, int FitVariantsOmitted = 0,
    bool FitVariantsHasMore = false, string? ShareUrl = null);
sealed record PurchasedBoutiqueSummary(string SellerId, string SellerName, long ConfirmedOrders);
sealed record CampaignFitVariantSummary(Guid VariantId, string VariantLabel, long SizeSelections, long MeasurementGuideOpens);
sealed record ShareLinkCreateRequest(Guid OfferId, string Channel);
sealed record ShareLinkViewRequest(string Code, string Slug, Guid VariantId);
sealed record CampaignInteractionRequest(string Code, string Slug, Guid LinkVariantId,
    Guid SelectedVariantId);
static class JsonDefaults
{
    public static readonly System.Text.Json.JsonSerializerOptions Web =
        new(System.Text.Json.JsonSerializerDefaults.Web) { PropertyNameCaseInsensitive = true };
}
