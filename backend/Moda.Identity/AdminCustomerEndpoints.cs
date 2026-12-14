using System.Security.Claims;
using System.Security.Cryptography;
using System.Text;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;

namespace Moda.Identity;

/// <summary>
/// Identity-owned Admin support operations for customer accounts. The host maps these
/// endpoints after configuring authentication and authorization.
/// </summary>
public static class AdminCustomerEndpoints
{
    public const string ReadCapability = "identity.customers.read";
    public const string StatusCapability = "identity.customers.status";
    public const string SuspendedCustomerRole = "CustomerSuspended";

    public static IEndpointRouteBuilder MapIdentityCustomerAdminEndpoints(this IEndpointRouteBuilder endpoints)
    {
        endpoints.MapGet("/api/v1/admin/customers", Search)
            .RequireAuthorization(policy => policy.RequireRole(IdentityRoles.Admin));
        endpoints.MapGet("/api/v1/admin/customers/{customerId}", ReadCustomer)
            .RequireAuthorization(policy => policy.RequireRole(IdentityRoles.Admin));
        endpoints.MapPost("/api/v1/admin/customers/{customerId}/status-transitions", TransitionStatus)
            .RequireAuthorization(policy => policy.RequireRole(IdentityRoles.Admin));
        return endpoints;
    }

    private static async Task<IResult> Search(
        string? q,
        string? status,
        int? limit,
        ClaimsPrincipal principal,
        HttpContext context,
        ModaIdentityDbContext database,
        CancellationToken cancellationToken)
    {
        var caseReference = context.Request.Headers["X-Moda-Case-Reference"].ToString().Trim();
        var reason = context.Request.Headers["X-Moda-Case-Reason"].ToString().Trim();
        if (!ValidCase(caseReference) || !ValidReason(reason) ||
            string.IsNullOrWhiteSpace(q) || q.Trim().Length is < 3 or > 128 ||
            limit is < 1 or > 50 || status is not (null or "active" or "suspended"))
            return Results.BadRequest(new { error = "Provide a valid search, case reference, reason, status, and result limit." });

        var actorId = principal.FindFirstValue(ClaimTypes.NameIdentifier);
        if (string.IsNullOrWhiteSpace(actorId)) return Results.Forbid();
        var queryText = q.Trim();
        var grants = await CurrentGrants(database, actorId, ReadCapability, cancellationToken);
        var global = grants.Any(grant => MatchesGrant(
            grant, ReadCapability, AdminScopes.Global, AdminScopes.GlobalId));
        if (!global)
        {
            await RecordAudit(database, actorId, ReadCapability, "customer-search", "customer-search",
                QueryReference(queryText), AdminScopes.Global, AdminScopes.GlobalId,
                AuditReason(caseReference, reason), "denied", CorrelationId(context), cancellationToken);
            return Results.Forbid();
        }

        var customerRoleId = await database.Roles.AsNoTracking()
            .Where(role => role.Name == IdentityRoles.Customer)
            .Select(role => role.Id).SingleOrDefaultAsync(cancellationToken);
        if (customerRoleId is null) return Results.Ok(new { items = Array.Empty<CustomerSearchItem>() });
        var suspendedRoleId = await database.Roles.AsNoTracking()
            .Where(role => role.Name == SuspendedCustomerRole)
            .Select(role => role.Id).SingleOrDefaultAsync(cancellationToken);

        var pattern = "%" + EscapeLike(queryText) + "%";
        var userQuery = database.Users.AsNoTracking()
            .Where(user => database.UserRoles.Any(role => role.UserId == user.Id && role.RoleId == customerRoleId))
            .Where(user => EF.Functions.ILike(user.DisplayName, pattern) ||
                (user.Email != null && EF.Functions.ILike(user.Email, pattern)) ||
                (user.PhoneNumber != null && EF.Functions.ILike(user.PhoneNumber, pattern)) || user.Id == queryText);
        if (status == "active")
            userQuery = suspendedRoleId is null
                ? userQuery
                : userQuery.Where(user => !database.UserRoles.Any(role => role.UserId == user.Id && role.RoleId == suspendedRoleId));
        else if (status == "suspended")
            userQuery = suspendedRoleId is null
                ? userQuery.Where(_ => false)
                : userQuery.Where(user => database.UserRoles.Any(role => role.UserId == user.Id && role.RoleId == suspendedRoleId));

        var rows = await userQuery
            .OrderBy(user => user.DisplayName).ThenBy(user => user.Id)
            .Take(limit ?? 50)
            .Select(user => new
            {
                user.Id,
                user.DisplayName,
                user.Email,
                user.PhoneNumber,
                Suspended = suspendedRoleId != null && database.UserRoles.Any(role =>
                    role.UserId == user.Id && role.RoleId == suspendedRoleId)
            })
            .ToListAsync(cancellationToken);
        var items = rows.Select(row => new CustomerSearchItem(
            row.Id, row.DisplayName, MaskEmail(row.Email), MaskPhone(row.PhoneNumber),
            row.Suspended ? "Suspended" : "Active")).ToArray();

        await RecordAudit(database, actorId, ReadCapability, "customer-search", "customer-search",
            QueryReference(queryText), AdminScopes.Global, AdminScopes.GlobalId,
            AuditReason(caseReference, reason), "succeeded", CorrelationId(context), cancellationToken);
        return Results.Ok(new { items });
    }

    private static async Task<IResult> ReadCustomer(
        string customerId,
        ClaimsPrincipal principal,
        HttpContext context,
        ModaIdentityDbContext database,
        CancellationToken cancellationToken)
    {
        var caseReference = context.Request.Headers["X-Moda-Case-Reference"].ToString().Trim();
        var reason = context.Request.Headers["X-Moda-Case-Reason"].ToString().Trim();
        if (!ValidAccountId(customerId) || !ValidCase(caseReference) || !ValidReason(reason))
            return Results.BadRequest(new { error = "Provide a valid customer, case reference, and reason." });

        var actorId = principal.FindFirstValue(ClaimTypes.NameIdentifier);
        if (string.IsNullOrWhiteSpace(actorId)) return Results.Forbid();
        var grants = await CurrentGrants(database, actorId, ReadCapability, cancellationToken);
        if (!HasAccountGrant(grants, ReadCapability, customerId))
        {
            await RecordAudit(database, actorId, ReadCapability, "authorization-denied", "customer",
                customerId, AdminScopes.Account, customerId, null, "denied", CorrelationId(context), cancellationToken);
            return Results.Forbid();
        }

        var customerRoleId = await database.Roles.AsNoTracking()
            .Where(role => role.Name == IdentityRoles.Customer)
            .Select(role => role.Id).SingleOrDefaultAsync(cancellationToken);
        var suspendedRoleId = await database.Roles.AsNoTracking()
            .Where(role => role.Name == SuspendedCustomerRole)
            .Select(role => role.Id).SingleOrDefaultAsync(cancellationToken);
        var row = customerRoleId is null ? null : await database.Users.AsNoTracking()
            .Where(user => user.Id == customerId && database.UserRoles.Any(role =>
                role.UserId == user.Id && role.RoleId == customerRoleId))
            .Select(user => new
            {
                user.Id,
                user.DisplayName,
                user.Email,
                user.EmailConfirmed,
                user.PhoneNumber,
                user.PhoneNumberConfirmed,
                Suspended = suspendedRoleId != null && database.UserRoles.Any(role =>
                    role.UserId == user.Id && role.RoleId == suspendedRoleId)
            })
            .SingleOrDefaultAsync(cancellationToken);
        if (row is null)
        {
            await RecordAudit(database, actorId, ReadCapability, "customer-read", "customer",
                customerId, AdminScopes.Account, customerId, AuditReason(caseReference, reason),
                "not-found", CorrelationId(context), cancellationToken);
            return Results.NotFound();
        }

        await RecordAudit(database, actorId, ReadCapability, "customer-read", "customer",
            customerId, AdminScopes.Account, customerId, AuditReason(caseReference, reason),
            "succeeded", CorrelationId(context), cancellationToken);
        return Results.Ok(new CustomerDetails(
            row.Id, row.DisplayName, row.Email, row.EmailConfirmed, row.PhoneNumber,
            row.PhoneNumberConfirmed, row.Suspended ? "Suspended" : "Active"));
    }

    private static async Task<IResult> TransitionStatus(
        string customerId,
        CustomerStatusTransition input,
        ClaimsPrincipal principal,
        HttpContext context,
        ModaIdentityDbContext database,
        UserManager<ModaUser> users,
        RoleManager<IdentityRole> roles,
        CancellationToken cancellationToken)
    {
        var nextStatus = input.Status?.Trim().ToLowerInvariant();
        if (!ValidAccountId(customerId) || nextStatus is not ("suspended" or "active") ||
            !ValidCase(input.CaseReference) || !ValidReason(input.Reason))
            return Results.BadRequest(new { error = "Provide a valid customer, status, case reference, and reason." });

        var actorId = principal.FindFirstValue(ClaimTypes.NameIdentifier);
        if (string.IsNullOrWhiteSpace(actorId)) return Results.Forbid();
        if (string.Equals(actorId, customerId, StringComparison.Ordinal))
            return Results.Forbid();

        var reason = AuditReason(input.CaseReference, input.Reason);
        var now = DateTimeOffset.UtcNow;
        await using var transaction = await database.Database.BeginTransactionAsync(cancellationToken);
        if (!await LockAccountGrant(database, actorId, customerId, cancellationToken))
        {
            await RecordAudit(database, actorId, StatusCapability, "authorization-denied", "customer",
                customerId, AdminScopes.Account, customerId, null, "denied", CorrelationId(context), cancellationToken);
            await transaction.CommitAsync(cancellationToken);
            return Results.Forbid();
        }

        if (nextStatus == "suspended" && !await roles.RoleExistsAsync(SuspendedCustomerRole))
        {
            var createRole = await roles.CreateAsync(new IdentityRole(SuspendedCustomerRole));
            if (!createRole.Succeeded && !await roles.RoleExistsAsync(SuspendedCustomerRole))
            {
                await transaction.RollbackAsync(cancellationToken);
                await RecordAudit(database, actorId, StatusCapability, "customer-status-transition", "customer",
                    customerId, AdminScopes.Account, customerId, reason, "conflict", CorrelationId(context), cancellationToken);
                return Results.Problem("Could not prepare the suspended customer role.", statusCode: 500);
            }
        }

        var user = await database.Users.FromSqlInterpolated(
                $"SELECT * FROM \"AspNetUsers\" WHERE \"Id\" = {customerId} FOR UPDATE")
            .SingleOrDefaultAsync(cancellationToken);
        if (user is null)
        {
            await RecordAudit(database, actorId, StatusCapability, "customer-status-transition", "customer",
                customerId, AdminScopes.Account, customerId, reason, "not-found", CorrelationId(context), cancellationToken);
            await transaction.CommitAsync(cancellationToken);
            return Results.NotFound();
        }

        var isCustomer = await users.IsInRoleAsync(user, IdentityRoles.Customer);
        var isSuspendedCustomer = await users.IsInRoleAsync(user, SuspendedCustomerRole);
        var isPrivileged = await users.IsInRoleAsync(user, IdentityRoles.Admin) ||
            await users.IsInRoleAsync(user, IdentityRoles.Seller) ||
            await users.IsInRoleAsync(user, IdentityRoles.SellerApplicant);
        if (isPrivileged || (!isCustomer && !isSuspendedCustomer))
        {
            await RecordAudit(database, actorId, StatusCapability, "customer-status-transition", "customer",
                customerId, AdminScopes.Account, customerId, reason, "not-found", CorrelationId(context), cancellationToken);
            await transaction.CommitAsync(cancellationToken);
            return Results.NotFound();
        }

        if (nextStatus == "suspended" && isSuspendedCustomer || nextStatus == "active" && !isSuspendedCustomer)
        {
            await RecordAudit(database, actorId, StatusCapability, "customer-status-transition", "customer",
                customerId, AdminScopes.Account, customerId, reason, "conflict", CorrelationId(context), cancellationToken);
            await transaction.CommitAsync(cancellationToken);
            return Results.Conflict();
        }

        IdentityResult roleChange;
        if (nextStatus == "suspended")
        {
            roleChange = await users.RemoveFromRoleAsync(user, IdentityRoles.Customer);
            if (roleChange.Succeeded) roleChange = await users.AddToRoleAsync(user, SuspendedCustomerRole);
        }
        else
        {
            roleChange = await users.RemoveFromRoleAsync(user, SuspendedCustomerRole);
            if (roleChange.Succeeded) roleChange = await users.AddToRoleAsync(user, IdentityRoles.Customer);
        }
        if (!roleChange.Succeeded)
        {
            await transaction.RollbackAsync(cancellationToken);
            await RecordAudit(database, actorId, StatusCapability, "customer-status-transition", "customer",
                customerId, AdminScopes.Account, customerId, reason, "conflict", CorrelationId(context), cancellationToken);
            return Results.Conflict();
        }

        var stampResult = await users.UpdateSecurityStampAsync(user);
        if (!stampResult.Succeeded)
        {
            await transaction.RollbackAsync(cancellationToken);
            return Results.Problem("Could not rotate the customer security stamp.", statusCode: 500);
        }
        await database.SessionTickets.Where(ticket => ticket.UserId == customerId && ticket.RevokedAt == null)
            .ExecuteUpdateAsync(update => update
                .SetProperty(ticket => ticket.RevokedAt, now)
                .SetProperty(ticket => ticket.RevocationReason, "customer-status-transition"), cancellationToken);
        await RecordAudit(database, actorId, StatusCapability, "customer-status-transition", "customer",
            customerId, AdminScopes.Account, customerId, reason, "succeeded", CorrelationId(context), cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        return Results.NoContent();
    }

    private static async Task<List<AdminGrant>> CurrentGrants(
        ModaIdentityDbContext database,
        string actorId,
        string capability,
        CancellationToken cancellationToken) => await database.AdminGrants.AsNoTracking()
        .Where(grant => grant.UserId == actorId && grant.Capability == capability && grant.RevokedAt == null &&
            grant.GrantedAt <= DateTimeOffset.UtcNow)
        .ToListAsync(cancellationToken);

    private static bool HasAccountGrant(IEnumerable<AdminGrant> grants, string capability, string customerId) =>
        grants.Any(grant => MatchesGrant(grant, capability, AdminScopes.Account, customerId));

    private static bool MatchesGrant(AdminGrant grant, string capability, string scopeType, string scopeId)
    {
        if (grant.Capability != capability || grant.RevokedAt is not null || grant.GrantedAt > DateTimeOffset.UtcNow)
            return false;
        return grant.ScopeType == AdminScopes.Global && grant.ScopeId == AdminScopes.GlobalId ||
            grant.ScopeType == scopeType && grant.ScopeId == scopeId;
    }

    private static async Task<bool> LockAccountGrant(
        ModaIdentityDbContext database,
        string actorId,
        string customerId,
        CancellationToken cancellationToken)
    {
        var now = DateTimeOffset.UtcNow;
        var grants = await database.AdminGrants.FromSqlInterpolated($"""
            SELECT * FROM admin_grants
            WHERE "UserId" = {actorId} AND "Capability" = {StatusCapability}
                AND "RevokedAt" IS NULL AND "GrantedAt" <= {now}
                AND (("ScopeType" = {AdminScopes.Global} AND "ScopeId" = {AdminScopes.GlobalId})
                     OR ("ScopeType" = {AdminScopes.Account} AND "ScopeId" = {customerId}))
            FOR UPDATE
            """).ToListAsync(cancellationToken);
        return grants.Any(grant => MatchesGrant(grant, StatusCapability, AdminScopes.Account, customerId));
    }

    private static async Task RecordAudit(
        ModaIdentityDbContext database,
        string? actorId,
        string permission,
        string action,
        string targetType,
        string targetId,
        string scopeType,
        string scopeId,
        string? reason,
        string outcome,
        string correlationId,
        CancellationToken cancellationToken)
    {
        database.AdminAuditEvents.Add(new AdminAuditEvent
        {
            Id = Guid.NewGuid(), ActorUserId = actorId, Permission = permission, Action = action,
            TargetType = targetType, TargetId = targetId, ScopeType = scopeType, ScopeId = scopeId,
            Reason = reason, Outcome = outcome, CorrelationId = correlationId, CreatedAt = DateTimeOffset.UtcNow
        });
        await database.SaveChangesAsync(cancellationToken);
    }

    private static string CorrelationId(HttpContext context) =>
        context.Items.TryGetValue("moda:correlation-id", out var value) && value is string correlationId
            ? correlationId
            : Guid.NewGuid().ToString("N");

    private static bool ValidCase(string? value) => value is { Length: >= 3 and <= 64 } &&
        value.All(character => char.IsAsciiLetterOrDigit(character) || character is '-' or '_' or '.' or ':' or '/');

    private static bool ValidReason(string? value) => value is { Length: >= 5 and <= 400 };

    private static bool ValidAccountId(string value) => !string.IsNullOrWhiteSpace(value) && value.Length <= 450;

    private static string AuditReason(string? caseReference, string? reason) =>
        $"case:{caseReference?.Trim()}; {reason?.Trim()}";

    private static string QueryReference(string query) =>
        "lookup:" + Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(query.ToLowerInvariant()))).ToLowerInvariant();

    private static string EscapeLike(string value) => value.Replace("\\", "\\\\").Replace("%", "\\%").Replace("_", "\\_");

    private static string? MaskEmail(string? email)
    {
        if (string.IsNullOrWhiteSpace(email)) return null;
        var separator = email.LastIndexOf('@');
        if (separator <= 0 || separator == email.Length - 1) return "***";
        var local = email[..separator];
        return (local.Length == 1 ? local : local[..1]) + "***@" + email[(separator + 1)..];
    }

    private static string? MaskPhone(string? phone)
    {
        if (string.IsNullOrWhiteSpace(phone)) return null;
        var lastDigits = new string(phone.Where(char.IsAsciiDigit).TakeLast(2).ToArray());
        return lastDigits.Length == 0 ? "***" : "***-**-" + lastDigits;
    }
}

public sealed record CustomerStatusTransition(string? Status, string? CaseReference, string? Reason);
public sealed record CustomerSearchItem(string Id, string DisplayName, string? Email, string? Phone, string Status);
public sealed record CustomerDetails(
    string Id, string DisplayName, string? Email, bool EmailConfirmed,
    string? Phone, bool PhoneConfirmed, string Status);
