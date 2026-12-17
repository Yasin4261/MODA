namespace Moda.Engagement;

static class ReviewEndpoints
{
    public static void Map(WebApplication app)
    {
        var routes = app.MapGroup("/internal/v1/reviews").WithMetadata(new Moda.Infrastructure.ContractAudience("internal"));
        routes.MapGet("/products/{product:guid}", async (Guid product, Guid? cursor, ReviewApplication reviews, CancellationToken ct) =>
            Results.Ok(await reviews.Public(product, cursor, ct)));
        routes.MapGet("/customers/{customer}/order-items/{item:guid}", async (string customer, Guid item, ReviewApplication reviews, CancellationToken ct) =>
        {
            if (!FavoriteApplication.IsValidCustomer(customer)) return Results.BadRequest();
            var review = await reviews.ByOrderItem(customer, item, ct);
            return review is null ? Results.NotFound() : Results.Ok(review);
        });
        routes.MapPut("/customers/{customer}/order-items/{item:guid}/products/{product:guid}", async (
            string customer, Guid item, Guid product, ReviewInput input, ReviewApplication reviews, CancellationToken ct) =>
        {
            var normalized = ReviewApplication.Normalize(input);
            if (!FavoriteApplication.IsValidCustomer(customer) || normalized is null) return Results.BadRequest();
            return Write(await reviews.Create(customer, item, product, normalized, ct));
        });
        routes.MapPut("/customers/{customer}/{id:guid}", async (
            string customer, Guid id, ReviewInput input, ReviewApplication reviews, CancellationToken ct) =>
        {
            var normalized = ReviewApplication.Normalize(input);
            if (!FavoriteApplication.IsValidCustomer(customer) || normalized?.Version is not > 0) return Results.BadRequest();
            return Write(await reviews.Edit(customer, id, normalized, ct));
        });
        routes.MapDelete("/customers/{customer}/{id:guid}", async (
            string customer, Guid id, ReviewApplication reviews, CancellationToken ct) =>
        {
            if (!FavoriteApplication.IsValidCustomer(customer)) return Results.BadRequest();
            return await reviews.Delete(customer, id, ct) ? Results.NoContent() : Results.NotFound();
        });
        routes.MapGet("/pending", async (Guid? cursor, ReviewApplication reviews, CancellationToken ct) =>
            Results.Ok(await reviews.Pending(cursor, ct)));
        routes.MapPost("/{id:guid}/decision", async (
            Guid id, ReviewDecision decision, ReviewApplication reviews, CancellationToken ct) =>
        {
            if (decision.Decision is not ("approved" or "rejected") || decision.Version < 1 ||
                !FavoriteApplication.IsValidCustomer(decision.ActorId))
                return Results.BadRequest();
            return Write(await reviews.Decide(id, decision, ct));
        });
    }

    private static IResult Write(ReviewWrite result) => result.Result switch
    {
        ReviewWriteResult.Saved => Results.Ok(result.Review),
        ReviewWriteResult.Missing => Results.NotFound(),
        _ => Results.Conflict(new { code = "review_conflict" })
    };
}
