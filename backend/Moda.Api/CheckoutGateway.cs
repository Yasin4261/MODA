using System.Security.Claims;
using System.Security.Cryptography;
using System.Text;
using Npgsql;

sealed class CheckoutGateway(HttpClient client)
{
    public async Task Relay(HttpContext context)
    {
        var customerId = context.User.FindFirstValue(ClaimTypes.NameIdentifier);
        var sellerId = context.User.FindFirstValue("moda:seller-id");
        if (string.IsNullOrWhiteSpace(customerId) && string.IsNullOrWhiteSpace(sellerId))
        {
            context.Response.StatusCode = StatusCodes.Status401Unauthorized;
            return;
        }

        using var request = ServiceRelay.CreateRequest(context);
        request.Headers.Add("X-Moda-Request", "1");
        if (!string.IsNullOrWhiteSpace(customerId)) request.Headers.Add("X-Moda-Customer-Id", customerId);
        if (!string.IsNullOrWhiteSpace(sellerId)) request.Headers.Add("X-Moda-Seller-Id", sellerId);
        RequestCorrelation.AddHeader(request, context);
        if (context.Request.Headers.TryGetValue("Idempotency-Key", out var key))
            request.Headers.TryAddWithoutValidation("Idempotency-Key", key.ToArray());
        await ServiceRelay.Send(client, request, context);
    }

    public static bool IsTrusted(HttpRequest request, IConfiguration configuration)
    {
        var expected = configuration["CheckoutKey"];
        return !string.IsNullOrWhiteSpace(expected) && CryptographicOperations.FixedTimeEquals(
            Encoding.UTF8.GetBytes(expected), Encoding.UTF8.GetBytes(request.Headers["X-Service-Key"].ToString()));
    }
}

record CheckoutVariantSelection(Guid[]? Ids, string? Lang);
record CheckoutVariant(Guid VariantId, string ProductName, string VariantLabel);

static class CheckoutCatalog
{
    public static async Task<IResult> ReadVariants(CheckoutVariantSelection selection, NpgsqlDataSource database,
        CancellationToken cancellationToken)
    {
        if (selection.Ids is not { Length: <= 100 } || selection.Ids.Any(id => id == Guid.Empty) ||
            !CatalogRules.TryNormalizeLanguage(selection.Lang, out var language))
            return Results.BadRequest();

        await using var command = database.CreateCommand("""
            SELECT v.id,COALESCE(t.name,fallback.name,p.name),v.label
            FROM variants v JOIN products p ON p.id=v.product_id
            LEFT JOIN product_translations t ON t.product_id=p.id AND t.language=$2
            LEFT JOIN product_translations fallback ON fallback.product_id=p.id AND fallback.language='tr'
            WHERE v.id=ANY($1) AND v.active AND p.status='published'
            ORDER BY v.id
            """);
        command.Parameters.AddWithValue(selection.Ids);
        command.Parameters.AddWithValue(language);
        var items = new List<CheckoutVariant>();
        await using var rows = await command.ExecuteReaderAsync(cancellationToken);
        while (await rows.ReadAsync(cancellationToken))
            items.Add(new(rows.GetGuid(0), rows.GetString(1), rows.GetString(2)));
        return Results.Ok(new { items });
    }
}
