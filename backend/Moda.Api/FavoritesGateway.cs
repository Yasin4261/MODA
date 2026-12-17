using System.Security.Claims;

sealed class FavoritesGateway(HttpClient client, ICatalog catalog)
{
    private static string Path(ClaimsPrincipal user) =>
        "internal/v1/customers/" + Uri.EscapeDataString(user.FindFirstValue(ClaimTypes.NameIdentifier)
            ?? throw new InvalidOperationException("Customer identity is required.")) + "/favorites";

    public async Task<IResult> List(ClaimsPrincipal user, Guid? cursor, string? lang, CancellationToken ct)
    {
        if (!CatalogRules.TryNormalizeLanguage(lang, out var language))
            return Results.BadRequest(new { code = "invalid_language" });
        var path = Path(user) + (cursor is { } value ? "?cursor=" + value.ToString("D") : "");
        var page = await client.GetFromJsonAsync<EngagementFavoritePage>(path, ct)
            ?? throw new HttpRequestException("Invalid engagement response.");
        var products = await catalog.PublishedFavorites(page.ProductIds, language);
        return Results.Ok(new FavoriteListPage(page.ProductIds.Where(products.ContainsKey)
            .Select(id => products[id]).ToArray(), page.NextCursor));
    }

    public async Task<IResult> Status(ClaimsPrincipal user, Guid id, CancellationToken ct)
    {
        using var response = await client.GetAsync(Path(user) + "/" + id.ToString("D"), ct);
        response.EnsureSuccessStatusCode();
        var status = await response.Content.ReadFromJsonAsync<FavoriteStatus>(ct);
        return Results.Ok(status ?? throw new HttpRequestException("Invalid engagement response."));
    }

    public async Task<IResult> Set(ClaimsPrincipal user, Guid id, bool save, CancellationToken ct)
    {
        if (save && !(await catalog.PublishedSlugs([id])).ContainsKey(id))
            return Results.NotFound(new { code = "product_unavailable" });
        using var request = new HttpRequestMessage(save ? HttpMethod.Put : HttpMethod.Delete,
            Path(user) + "/" + id.ToString("D"));
        request.Headers.Add("X-Moda-Request", "1");
        using var response = await client.SendAsync(request, ct);
        response.EnsureSuccessStatusCode();
        return Results.NoContent();
    }
}

record EngagementFavoritePage(Guid[] ProductIds, Guid? NextCursor);
record FavoriteItem(Guid ProductId, string Slug, string Name);
record FavoriteListPage(FavoriteItem[] Items, Guid? NextCursor);
record FavoriteStatus(bool Saved);
