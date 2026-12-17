using System.Net;
using System.Net.Http.Json;
using System.Security.Claims;

record ReviewInput(int Rating, string? Comment, long? Version = null);
record ReviewDecisionInput(string Decision, long Version);
record ReviewEligibility(Guid VariantId);

sealed class ReviewsGateway(HttpClient client, IHttpClientFactory clients, ICatalog catalog, IAdminGrantAuthorization grants)
{
    private const string Moderate = "engagement.reviews.moderate";
    private static string Subject(ClaimsPrincipal user) => user.FindFirstValue(ClaimTypes.NameIdentifier)
        ?? throw new InvalidOperationException("A verified account is required.");
    private static string CustomerPath(ClaimsPrincipal user) =>
        "internal/v1/reviews/customers/" + Uri.EscapeDataString(Subject(user));

    private async Task<IResult> Send(HttpMethod method, string path, object? body, CancellationToken ct)
    {
        using var request = new HttpRequestMessage(method, path);
        if (method != HttpMethod.Get) request.Headers.Add("X-Moda-Request", "1");
        if (body is not null) request.Content = JsonContent.Create(body);
        using var response = await client.SendAsync(request, ct);
        var content = await response.Content.ReadAsStringAsync(ct);
        return Results.Content(content, "application/json", statusCode: (int)response.StatusCode);
    }

    public async Task<IResult> Public(Guid id, Guid? cursor, CancellationToken ct)
    {
        if (!(await catalog.PublishedSlugs([id])).ContainsKey(id)) return Results.NotFound();
        return await Send(HttpMethod.Get, "internal/v1/reviews/products/" + id.ToString("D") +
            (cursor is { } c ? "?cursor=" + c.ToString("D") : ""), null, ct);
    }

    public Task<IResult> ByOrderItem(ClaimsPrincipal user, Guid id, CancellationToken ct) =>
        Send(HttpMethod.Get, CustomerPath(user) + "/order-items/" + id.ToString("D"), null, ct);

    public async Task<IResult> Create(ClaimsPrincipal user, Guid item, ReviewInput input, CancellationToken ct)
    {
        using var checkout = clients.CreateClient("review-checkout");
        using var request = new HttpRequestMessage(HttpMethod.Get, "internal/v1/review-eligibility/" + item.ToString("D"));
        request.Headers.Add("X-Moda-Customer-Id", Subject(user));
        using var response = await checkout.SendAsync(request, ct);
        if (response.StatusCode == HttpStatusCode.NotFound) return Results.NotFound();
        response.EnsureSuccessStatusCode();
        var eligible = await response.Content.ReadFromJsonAsync<ReviewEligibility>(ct)
            ?? throw new HttpRequestException("Invalid checkout response.");
        var product = await catalog.PublishedProductForVariant(eligible.VariantId, ct);
        if (product is null) return Results.NotFound();
        return await Send(HttpMethod.Put, CustomerPath(user) + "/order-items/" + item.ToString("D") +
            "/products/" + product.Value.ToString("D"), input, ct);
    }

    public Task<IResult> Edit(ClaimsPrincipal user, Guid id, ReviewInput input, CancellationToken ct) =>
        Send(HttpMethod.Put, CustomerPath(user) + "/" + id.ToString("D"), input, ct);
    public Task<IResult> Delete(ClaimsPrincipal user, Guid id, CancellationToken ct) =>
        Send(HttpMethod.Delete, CustomerPath(user) + "/" + id.ToString("D"), null, ct);

    public Task<IResult> Pending(ClaimsPrincipal user, Guid? cursor, CancellationToken ct)
    {
        if (!grants.HasGlobal(user, Moderate)) return Task.FromResult(Results.Forbid());
        return Send(HttpMethod.Get, "internal/v1/reviews/pending" +
            (cursor is { } c ? "?cursor=" + c.ToString("D") : ""), null, ct);
    }

    public Task<IResult> Decide(ClaimsPrincipal user, Guid id, ReviewDecisionInput input, CancellationToken ct)
    {
        if (!grants.HasGlobal(user, Moderate)) return Task.FromResult(Results.Forbid());
        return Send(HttpMethod.Post, "internal/v1/reviews/" + id.ToString("D") + "/decision",
            new { input.Decision, input.Version, ActorId = Subject(user) }, ct);
    }
}
