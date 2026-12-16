using Microsoft.AspNetCore.Builder;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;

namespace Moda.Infrastructure;

// Only endpoints explicitly assigned an audience are included in a document.
public sealed record ContractAudience(string Name);

public static class ContractOpenApi
{
    public static void Add(IServiceCollection services, bool gateway)
    {
        services.AddEndpointsApiExplorer();
        AddDocument(services, "internal");
        if (gateway)
            AddDocument(services, "public");
    }

    private static void AddDocument(IServiceCollection services, string audience)
    {
        services.AddOpenApi(audience, options =>
        {
            options.ShouldInclude = description =>
                description.ActionDescriptor.EndpointMetadata.OfType<ContractAudience>()
                    .LastOrDefault()?.Name == audience;
        });
    }

    public static void Map(WebApplication app)
    {
        // Contracts are collected on the private Compose network during CI.
        if (app.Environment.IsDevelopment())
            app.MapOpenApi("/openapi/{documentName}.json");
    }
}
