using System.Security.Claims;
using Npgsql;

namespace Moda.Identity;

public sealed record CustomerAddressInput(
    string? Recipient, string? Phone, string? CountryCode, string? City, string? District,
    string? Neighborhood, string? PostalCode, string? AddressLine1, string? AddressLine2,
    string? DeliveryInstructions, long? ExpectedVersion = null);

public sealed record CustomerAddress(
    Guid Id, string Recipient, string Phone, string CountryCode, string City, string District,
    string Neighborhood, string? PostalCode, string AddressLine1, string? AddressLine2,
    string? DeliveryInstructions, long Version, DateTimeOffset UpdatedAt);

public static class CustomerAddressEndpoints
{
    public static void MapCustomerAddressEndpoints(this IEndpointRouteBuilder app)
    {
        var customer = app.MapGroup("/api/v1/customer/addresses")
            .RequireAuthorization(policy => policy.RequireRole(IdentityRoles.Customer));

        customer.MapGet("", async (ClaimsPrincipal principal, NpgsqlDataSource database, CancellationToken cancellationToken) =>
        {
            var customerId = RequireCustomer(principal);
            await using var connection = await database.OpenConnectionAsync(cancellationToken);
            await using var command = new NpgsqlCommand("""
                SELECT id,recipient,phone,country_code,city,district,neighborhood,postal_code,address_line1,
                       address_line2,delivery_instructions,version,updated_at
                FROM customer_addresses WHERE customer_id=$1 ORDER BY updated_at DESC,id
                """, connection);
            command.Parameters.AddWithValue(customerId);
            await using var reader = await command.ExecuteReaderAsync(cancellationToken);
            var addresses = new List<CustomerAddress>();
            while (await reader.ReadAsync(cancellationToken)) addresses.Add(ReadAddress(reader));
            return Results.Ok(new { items = addresses });
        });

        customer.MapPost("", async (CustomerAddressInput input, ClaimsPrincipal principal,
            NpgsqlDataSource database, CancellationToken cancellationToken) =>
        {
            if (!TryNormalize(input, out var normalized))
                return Results.Problem(statusCode: StatusCodes.Status400BadRequest,
                    title: "Address is invalid.", extensions: new Dictionary<string, object?> { ["code"] = "invalid_address" });
            var customerId = RequireCustomer(principal);
            var id = Guid.NewGuid();
            await using var connection = await database.OpenConnectionAsync(cancellationToken);
            await using var command = new NpgsqlCommand("""
                INSERT INTO customer_addresses
                    (id,customer_id,recipient,phone,country_code,city,district,neighborhood,postal_code,address_line1,
                     address_line2,delivery_instructions)
                VALUES($1,$2,$3,$4,$5,$6,$7,$8,$9,$10,$11,$12)
                RETURNING id,recipient,phone,country_code,city,district,neighborhood,postal_code,address_line1,
                          address_line2,delivery_instructions,version,updated_at
                """, connection);
            Bind(command, id, customerId, normalized);
            await using var reader = await command.ExecuteReaderAsync(cancellationToken);
            if (!await reader.ReadAsync(cancellationToken)) throw new InvalidOperationException("Customer address insert returned no row.");
            var address = ReadAddress(reader);
            return Results.Created($"/api/v1/customer/addresses/{id:D}", address);
        });

        customer.MapPut("/{addressId:guid}", async (Guid addressId, CustomerAddressInput input,
            ClaimsPrincipal principal, NpgsqlDataSource database, CancellationToken cancellationToken) =>
        {
            if (addressId == Guid.Empty || input.ExpectedVersion is not > 0 || !TryNormalize(input, out var normalized))
                return Results.Problem(statusCode: StatusCodes.Status400BadRequest,
                    title: "Address or expected version is invalid.", extensions: new Dictionary<string, object?> { ["code"] = "invalid_address" });
            var customerId = RequireCustomer(principal);
            await using var connection = await database.OpenConnectionAsync(cancellationToken);
            await using var command = new NpgsqlCommand("""
                UPDATE customer_addresses SET recipient=$3,phone=$4,country_code=$5,city=$6,district=$7,
                    neighborhood=$8,postal_code=$9,address_line1=$10,address_line2=$11,delivery_instructions=$12,
                    version=version+1,updated_at=clock_timestamp()
                WHERE id=$1 AND customer_id=$2 AND version=$13
                RETURNING id,recipient,phone,country_code,city,district,neighborhood,postal_code,address_line1,
                          address_line2,delivery_instructions,version,updated_at
                """, connection);
            Bind(command, addressId, customerId, normalized);
            command.Parameters.AddWithValue(input.ExpectedVersion.Value);
            await using (var reader = await command.ExecuteReaderAsync(cancellationToken))
            {
                if (await reader.ReadAsync(cancellationToken)) return Results.Ok(ReadAddress(reader));
            }
            var owned = await AddressExistsAsync(connection, addressId, customerId, cancellationToken);
            return owned
                ? Results.Problem(statusCode: StatusCodes.Status409Conflict, title: "Address changed. Refresh and try again.",
                    extensions: new Dictionary<string, object?> { ["code"] = "address_version_conflict" })
                : Results.NotFound();
        });

        customer.MapDelete("/{addressId:guid}", async (Guid addressId, ClaimsPrincipal principal,
            NpgsqlDataSource database, CancellationToken cancellationToken) =>
        {
            if (addressId == Guid.Empty) return Results.NotFound();
            var customerId = RequireCustomer(principal);
            await using var connection = await database.OpenConnectionAsync(cancellationToken);
            await using var command = new NpgsqlCommand(
                "DELETE FROM customer_addresses WHERE id=$1 AND customer_id=$2", connection);
            command.Parameters.AddWithValue(addressId);
            command.Parameters.AddWithValue(customerId);
            return await command.ExecuteNonQueryAsync(cancellationToken) == 1 ? Results.NoContent() : Results.NotFound();
        });

        app.MapGet("/internal/customer-addresses/{addressId:guid}", async (Guid addressId, string customerId,
            NpgsqlDataSource database, CancellationToken cancellationToken) =>
        {
            if (addressId == Guid.Empty || string.IsNullOrWhiteSpace(customerId) || customerId.Length > 450)
                return Results.NotFound();
            await using var connection = await database.OpenConnectionAsync(cancellationToken);
            await using var command = new NpgsqlCommand("""
                SELECT id,recipient,phone,country_code,city,district,neighborhood,postal_code,address_line1,
                       address_line2,delivery_instructions,version,updated_at
                FROM customer_addresses WHERE id=$1 AND customer_id=$2
                """, connection);
            command.Parameters.AddWithValue(addressId);
            command.Parameters.AddWithValue(customerId);
            await using var reader = await command.ExecuteReaderAsync(cancellationToken);
            return await reader.ReadAsync(cancellationToken) ? Results.Ok(ReadAddress(reader)) : Results.NotFound();
        });
    }

    private static string RequireCustomer(ClaimsPrincipal principal)
    {
        var customerId = principal.FindFirstValue(ClaimTypes.NameIdentifier);
        if (string.IsNullOrWhiteSpace(customerId)) throw new InvalidOperationException("Customer identity is missing.");
        return customerId;
    }

    private static bool TryNormalize(CustomerAddressInput input, out CustomerAddressInput normalized)
    {
        normalized = new(input.Recipient?.Trim(), input.Phone?.Trim(), input.CountryCode?.Trim().ToUpperInvariant(),
            input.City?.Trim(), input.District?.Trim(), input.Neighborhood?.Trim(), input.PostalCode?.Trim(),
            input.AddressLine1?.Trim(), input.AddressLine2?.Trim(), input.DeliveryInstructions?.Trim(), input.ExpectedVersion);
        return Valid(normalized.Recipient, 160) && Valid(normalized.Phone, 40) && normalized.CountryCode == "TR" &&
            Valid(normalized.City, 80) && Valid(normalized.District, 80) && Valid(normalized.Neighborhood, 120) &&
            OptionalValid(normalized.PostalCode, 12) && Valid(normalized.AddressLine1, 240) &&
            OptionalValid(normalized.AddressLine2, 240) && OptionalValid(normalized.DeliveryInstructions, 400) &&
            !new[] { normalized.Recipient, normalized.Phone, normalized.CountryCode, normalized.City, normalized.District,
                normalized.Neighborhood, normalized.PostalCode, normalized.AddressLine1, normalized.AddressLine2,
                normalized.DeliveryInstructions }
                .Where(value => value is not null).Any(value => value!.Any(char.IsControl));
    }

    private static bool Valid(string? value, int maximum) => value is { Length: > 0 } && value.Length <= maximum;
    private static bool OptionalValid(string? value, int maximum) => value is null or { Length: 0 } || value.Length <= maximum;

    private static void Bind(NpgsqlCommand command, Guid id, string customerId, CustomerAddressInput input)
    {
        command.Parameters.AddWithValue(id);
        command.Parameters.AddWithValue(customerId);
        command.Parameters.AddWithValue(input.Recipient!);
        command.Parameters.AddWithValue(input.Phone!);
        command.Parameters.AddWithValue(input.CountryCode!);
        command.Parameters.AddWithValue(input.City!);
        command.Parameters.AddWithValue(input.District!);
        command.Parameters.AddWithValue(input.Neighborhood!);
        command.Parameters.AddWithValue(input.PostalCode is { Length: > 0 } ? input.PostalCode : DBNull.Value);
        command.Parameters.AddWithValue(input.AddressLine1!);
        command.Parameters.AddWithValue(input.AddressLine2 is { Length: > 0 } ? input.AddressLine2 : DBNull.Value);
        command.Parameters.AddWithValue(input.DeliveryInstructions is { Length: > 0 } ? input.DeliveryInstructions : DBNull.Value);
    }

    private static CustomerAddress ReadAddress(NpgsqlDataReader reader) => new(
        reader.GetGuid(0), reader.GetString(1), reader.GetString(2), reader.GetString(3), reader.GetString(4),
        reader.GetString(5), reader.GetString(6), reader.IsDBNull(7) ? null : reader.GetString(7),
        reader.GetString(8), reader.IsDBNull(9) ? null : reader.GetString(9),
        reader.IsDBNull(10) ? null : reader.GetString(10), reader.GetInt64(11),
        new DateTimeOffset(DateTime.SpecifyKind(reader.GetDateTime(12), DateTimeKind.Utc)));

    private static async Task<bool> AddressExistsAsync(NpgsqlConnection connection, Guid id, string customerId,
        CancellationToken cancellationToken)
    {
        await using var command = new NpgsqlCommand(
            "SELECT EXISTS(SELECT 1 FROM customer_addresses WHERE id=$1 AND customer_id=$2)", connection);
        command.Parameters.AddWithValue(id);
        command.Parameters.AddWithValue(customerId);
        return await command.ExecuteScalarAsync(cancellationToken) is true;
    }
}
