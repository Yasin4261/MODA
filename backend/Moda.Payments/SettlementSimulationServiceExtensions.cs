using System.Globalization;
using Microsoft.AspNetCore.Http;

namespace Moda.Payments;

public static class SettlementSimulationServiceExtensions
{
    public const string AdminCapability = "payments.settlements.simulate";

    public static IServiceCollection AddSettlementSimulation(this IServiceCollection services, IConfiguration configuration)
    {
        var fulfillmentUrl = configuration["FulfillmentUrl"]
            ?? throw new InvalidOperationException("FulfillmentUrl is required for settlement return checks.");
        var fulfillmentKey = configuration["FulfillmentKey"]
            ?? throw new InvalidOperationException("FulfillmentKey is required for settlement return checks.");
        if (!Uri.TryCreate(fulfillmentUrl, UriKind.Absolute, out var baseAddress))
            throw new InvalidOperationException("FulfillmentUrl must be an absolute URI.");
        if (string.IsNullOrWhiteSpace(fulfillmentKey))
            throw new InvalidOperationException("FulfillmentKey is required for settlement return checks.");

        services.AddSingleton<SettlementSimulationStore>();
        services.AddHttpClient<IFulfillmentReturnReviewReader, HttpFulfillmentReturnReviewReader>(client =>
        {
            client.BaseAddress = baseAddress;
            client.Timeout = TimeSpan.FromSeconds(8);
            client.DefaultRequestHeaders.Add("X-Service-Key", fulfillmentKey);
        });
        services.AddSingleton<SettlementSimulationApplication>();
        return services;
    }

    public static WebApplication MapSettlementSimulationEndpoints(this WebApplication app)
    {
        app.MapPost("/internal/v1/admin/settlement-simulation/runs", async (
            SettlementSimulationRequest input,
            HttpContext context,
            SettlementSimulationApplication simulation,
            CancellationToken cancellationToken) =>
        {
            var actorId = RequireAdmin(context);
            var result = await simulation.RunAsync(input, actorId, CorrelationId(context), cancellationToken);
            return result.Replayed
                ? Results.Ok(result.Simulation)
                : Results.Created($"/api/v1/admin/settlement-simulation/runs/{result.Simulation.Window.StartDate:yyyy-MM-dd}/{result.Simulation.Window.EndDate:yyyy-MM-dd}", result.Simulation);
        });

        app.MapGet("/internal/v1/admin/settlement-simulation/runs/{startDate}/{endDate}", async (
            string startDate,
            string endDate,
            HttpContext context,
            SettlementSimulationApplication simulation,
            CancellationToken cancellationToken) =>
        {
            _ = RequireAdmin(context);
            if (!DateOnly.TryParseExact(startDate, "yyyy-MM-dd", CultureInfo.InvariantCulture,
                    DateTimeStyles.None, out var start) ||
                !DateOnly.TryParseExact(endDate, "yyyy-MM-dd", CultureInfo.InvariantCulture,
                    DateTimeStyles.None, out var end))
                throw new PaymentsFailure(400, "invalid_settlement_window", "Use ISO dates in YYYY-MM-DD format.");
            var run = await simulation.GetAsync(start, end, cancellationToken);
            return run is null ? Results.NotFound(new { code = "settlement_simulation_not_found" }) : Results.Ok(run);
        });
        return app;
    }

    private static string RequireAdmin(HttpContext context)
    {
        var actorId = context.Request.Headers["X-Moda-Admin-Id"].ToString();
        if (string.IsNullOrWhiteSpace(actorId) || actorId.Length > 450 || actorId.Any(char.IsControl))
            throw new PaymentsFailure(StatusCodes.Status401Unauthorized, "admin_session_required",
                "A validated Admin session is required.");
        if (!string.Equals(context.Request.Headers["X-Moda-Admin-Capability"].ToString(), AdminCapability,
                StringComparison.Ordinal))
            throw new PaymentsFailure(StatusCodes.Status403Forbidden, "settlement_simulation_forbidden",
                "The settlement simulation capability is required.");
        return actorId;
    }

    private static string? CorrelationId(HttpContext context)
    {
        var value = context.Request.Headers["X-Correlation-ID"].ToString();
        return value.Length is > 0 and <= 128 && !value.Any(char.IsControl) ? value : null;
    }
}
