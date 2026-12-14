using System.Net.Http.Json;
using System.Security.Claims;

sealed class PromotionsGateway(HttpClient client)
{
    public Task RelaySeller(HttpContext context, ClaimsPrincipal user) =>
        Send(context, new HttpRequestMessage(context.Request.Method == "GET" ? HttpMethod.Get : HttpMethod.Post,
            SellerPath(user, "")));

    public Task Create(HttpContext context, ClaimsPrincipal user, ShareLinkCreateRequest input)
    {
        var request = new HttpRequestMessage(HttpMethod.Post, SellerPath(user, ""))
        {
            Content = JsonContent.Create(input, options: JsonDefaults.Web),
        };
        return Send(context, request);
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

    private async Task Send(HttpContext context, HttpRequestMessage request)
    {
        using (request)
        {
            request.Headers.TryAddWithoutValidation("X-Moda-Request", "1");
            var requestPath = request.RequestUri is { } requestUri
                ? requestUri.IsAbsoluteUri ? requestUri.AbsolutePath : requestUri.OriginalString
                : string.Empty;
            var isViewRequest = request.Method == HttpMethod.Post &&
                requestPath.EndsWith("/share-links/views", StringComparison.Ordinal);
            var completionOption = isViewRequest ? HttpCompletionOption.ResponseContentRead : HttpCompletionOption.ResponseHeadersRead;
            HttpResponseMessage response;
            try
            {
                response = await client.SendAsync(request, completionOption, context.RequestAborted);
            }
            catch (OperationCanceledException) when (!context.RequestAborted.IsCancellationRequested)
            {
                context.Response.StatusCode = StatusCodes.Status504GatewayTimeout;
                return;
            }

            using (response)
            {
                context.Response.StatusCode = (int)response.StatusCode;
                context.Response.Headers.CacheControl = "no-store";
                if (response.Headers.Location is not null)
                    context.Response.Headers.Location = request.Method == HttpMethod.Post &&
                        request.RequestUri?.AbsolutePath.EndsWith("/share-links", StringComparison.Ordinal) == true
                        ? "/api/v1/seller/share-links"
                        : response.Headers.Location.ToString();

                if (response.IsSuccessStatusCode && isViewRequest)
                {
                    if (response.Content.Headers.ContentLength == 0)
                    {
                        context.Response.StatusCode = StatusCodes.Status502BadGateway;
                        return;
                    }
                    var result = await response.Content.ReadFromJsonAsync<ShareLinkViewResult>(JsonDefaults.Web, context.RequestAborted);
                    if (result is null)
                    {
                        context.Response.StatusCode = StatusCodes.Status502BadGateway;
                        return;
                    }
                    await context.Response.WriteAsJsonAsync(result, JsonDefaults.Web, context.RequestAborted);
                    return;
                }

                if (response.Content.Headers.ContentLength == 0) return;
                context.Response.ContentType = response.Content.Headers.ContentType?.ToString() ?? "application/json";
                if (response.IsSuccessStatusCode && request.Method == HttpMethod.Get)
                {
                    var result = await response.Content.ReadFromJsonAsync<ShareLinkListResponse>(JsonDefaults.Web, context.RequestAborted);
                    var items = result?.Items.Select(item => item with
                    {
                        ShareUrl = item.Code is null ? null : "/products/" + item.ProductSlug + "?variant=" + item.VariantId.ToString("D") +
                            "#campaign=" + Uri.EscapeDataString(item.Code),
                    }).ToArray() ?? [];
                    await context.Response.WriteAsJsonAsync(new ShareLinkListResponse(items), JsonDefaults.Web, context.RequestAborted);
                    return;
                }
                if (response.IsSuccessStatusCode && request.Method == HttpMethod.Post &&
                    request.RequestUri?.AbsolutePath.EndsWith("/share-links", StringComparison.Ordinal) == true)
                {
                    var created = await response.Content.ReadFromJsonAsync<ShareLinkView>(JsonDefaults.Web, context.RequestAborted);
                    if (created?.Code is { Length: > 0 })
                    {
                        created = created with
                        {
                            ShareUrl = "/products/" + created.ProductSlug + "?variant=" + created.VariantId.ToString("D") +
                                "#campaign=" + Uri.EscapeDataString(created.Code),
                        };
                        await context.Response.WriteAsJsonAsync(created, JsonDefaults.Web, context.RequestAborted);
                        return;
                    }
                }
                await response.Content.CopyToAsync(context.Response.Body, context.RequestAborted);
            }
        }
    }

    private static string SellerPath(ClaimsPrincipal user, string suffix)
    {
        var sellerId = user.FindFirstValue("moda:seller-id");
        if (string.IsNullOrWhiteSpace(sellerId)) throw new InvalidOperationException("The signed-in Seller has no seller identity.");
        return "internal/v1/sellers/" + Uri.EscapeDataString(sellerId) + "/share-links" + suffix;
    }
}

sealed record ShareLinkListResponse(IReadOnlyList<ShareLinkView> Items);
sealed record ShareLinkView(Guid Id, Guid OfferId, Guid VariantId, string ProductSlug, string Channel, string? Code,
    long ProductPageLoads, DateTimeOffset CreatedAt, DateTimeOffset? RevokedAt, long ConfirmedOrders = 0,
    IReadOnlyList<PurchasedBoutiqueSummary>? PurchasedBoutiques = null, string? ShareUrl = null);
sealed record PurchasedBoutiqueSummary(string SellerId, string SellerName, long ConfirmedOrders);
sealed record ShareLinkCreateRequest(Guid OfferId, string Channel);
sealed record ShareLinkViewRequest(string Code, string Slug, Guid VariantId);
sealed record ShareLinkViewResult(bool Counted);
static class JsonDefaults
{
    public static readonly System.Text.Json.JsonSerializerOptions Web =
        new(System.Text.Json.JsonSerializerDefaults.Web) { PropertyNameCaseInsensitive = true };
}
