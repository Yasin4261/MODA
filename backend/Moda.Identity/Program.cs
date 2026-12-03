using System.Globalization;
using System.Security.Claims;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.RateLimiting;
using Microsoft.EntityFrameworkCore;
using Moda.Identity;
using Npgsql;
using System.Threading.RateLimiting;

var builder = WebApplication.CreateBuilder(args);
var connectionString = builder.Configuration.GetConnectionString("Store")
    ?? throw new InvalidOperationException("ConnectionStrings:Store is required.");
var serviceKey = builder.Configuration["ServiceKey"];
if (string.IsNullOrWhiteSpace(serviceKey))
{
    if (!builder.Environment.IsDevelopment())
        throw new InvalidOperationException("ServiceKey must be set outside Development.");
    serviceKey = "local-identity-service-key";
}

builder.Services.AddDbContext<ModaIdentityDbContext>(options => options.UseNpgsql(connectionString));
builder.Services.AddSingleton(NpgsqlDataSource.Create(connectionString));
builder.Services.AddIdentity<ModaUser, IdentityRole>(options =>
{
    options.User.RequireUniqueEmail = true;
    options.SignIn.RequireConfirmedEmail = true;
    options.Password.RequiredLength = 12;
    options.Password.RequireDigit = true;
    options.Password.RequireLowercase = true;
    options.Password.RequireUppercase = true;
    options.Password.RequireNonAlphanumeric = true;
    options.Lockout.AllowedForNewUsers = true;
    options.Lockout.MaxFailedAccessAttempts = 5;
    options.Lockout.DefaultLockoutTimeSpan = TimeSpan.FromMinutes(15);
})
    .AddEntityFrameworkStores<ModaIdentityDbContext>()
    .AddDefaultTokenProviders();

var cookieName = builder.Configuration["Session:CookieName"] ?? "moda.session";
var cookieLifetime = int.TryParse(builder.Configuration["Session:LifetimeMinutes"], out var configuredLifetime)
    ? Math.Clamp(configuredLifetime, 5, 1440)
    : 120;
var secureCookie = bool.TryParse(builder.Configuration["Session:SecureCookie"], out var configuredSecure)
    ? configuredSecure
    : !builder.Environment.IsDevelopment();

builder.Services.PostConfigure<CookieAuthenticationOptions>(IdentityConstants.ApplicationScheme, options =>
{
    options.Cookie.Name = cookieName;
    options.Cookie.HttpOnly = true;
    options.Cookie.SameSite = SameSiteMode.Strict;
    options.Cookie.SecurePolicy = secureCookie ? CookieSecurePolicy.Always : CookieSecurePolicy.SameAsRequest;
    options.ExpireTimeSpan = TimeSpan.FromMinutes(cookieLifetime);
    options.SlidingExpiration = false;
    options.Events.OnRedirectToLogin = context =>
    {
        context.Response.StatusCode = StatusCodes.Status401Unauthorized;
        return Task.CompletedTask;
    };
    options.Events.OnRedirectToAccessDenied = context =>
    {
        context.Response.StatusCode = StatusCodes.Status403Forbidden;
        return Task.CompletedTask;
    };
    var validateSecurityStamp = options.Events.OnValidatePrincipal;
    options.Events.OnValidatePrincipal = async context =>
    {
        var previousPrincipal = context.Principal;
        var previousSessionId = previousPrincipal?.FindFirstValue("moda:session_id");
        var previousSellerId = previousPrincipal?.FindFirstValue("seller_id");
        var previousUserId = previousPrincipal?.FindFirstValue(ClaimTypes.NameIdentifier);
        if (validateSecurityStamp is not null)
            await validateSecurityStamp(context);
        if (context.Principal?.Identity?.IsAuthenticated != true) return;

        // SecurityStampValidator may replace the cookie principal with a fresh Identity
        // principal. Keep only the opaque session context from the original ticket; the
        // database ticket below remains the authority for both user and boutique scope.
        var sessionClaim = context.Principal.FindFirstValue("moda:session_id") ?? previousSessionId;
        if (!Guid.TryParse(sessionClaim, out var sessionId))
        {
            context.RejectPrincipal();
            await context.HttpContext.SignOutAsync(IdentityConstants.ApplicationScheme);
            return;
        }

        var database = context.HttpContext.RequestServices.GetRequiredService<ModaIdentityDbContext>();
        var session = await database.SessionTickets.SingleOrDefaultAsync(x => x.Id == sessionId);
        var now = DateTimeOffset.UtcNow;
        var currentUserId = context.Principal.FindFirstValue(ClaimTypes.NameIdentifier);
        var valid = session is not null && session.RevokedAt is null && session.ExpiresAt > now &&
            session.UserId == currentUserId && session.UserId == previousUserId;
        if (valid && session!.SellerId is not null)
        {
            var approvedMembership = await database.Sellers.AnyAsync(x => x.Id == session.SellerId && x.Status == SellerStatuses.Approved)
                && await database.SellerMemberships.AnyAsync(x => x.SellerId == session.SellerId &&
                    x.UserId == session.UserId && x.Status == SellerStatuses.MembershipActive);
            var pendingMembership = context.Principal.IsInRole(IdentityRoles.SellerApplicant)
                && await database.Sellers.AnyAsync(x => x.Id == session.SellerId && x.Status == SellerStatuses.Pending)
                && await database.SellerMemberships.AnyAsync(x => x.SellerId == session.SellerId &&
                    x.UserId == session.UserId && x.Status == SellerStatuses.Pending);
            valid = approvedMembership || pendingMembership;
        }
        if (valid && context.Principal.Identity is ClaimsIdentity identity &&
            identity.FindFirst("moda:session_id") is null)
        {
            identity.AddClaim(new Claim("moda:session_id", sessionId.ToString("D")));
            if (session!.SellerId is not null && identity.FindFirst("seller_id") is null &&
                session.SellerId == previousSellerId)
                identity.AddClaim(new Claim("seller_id", session.SellerId));
        }
        if (!valid)
        {
            context.RejectPrincipal();
            await context.HttpContext.SignOutAsync(IdentityConstants.ApplicationScheme);
        }
    };
});

var keyPath = builder.Configuration["DataProtection:KeyPath"];
if (!string.IsNullOrWhiteSpace(keyPath))
    builder.Services.AddDataProtection()
        .SetApplicationName(builder.Configuration["DataProtection:ApplicationName"] ?? "MODA.Identity")
        .PersistKeysToFileSystem(new DirectoryInfo(keyPath));

builder.Services.AddAuthorization();
builder.Services.AddHealthChecks();
builder.Services.AddScoped<IAccountEmailDelivery, AccountEmailDelivery>();
var authPermitLimit = builder.Configuration.GetValue("AuthRateLimit:PermitLimit", 20);
if (authPermitLimit is < 1 or > 1000)
    throw new InvalidOperationException("AuthRateLimit:PermitLimit must be between 1 and 1000.");
builder.Services.AddRateLimiter(options =>
{
    options.RejectionStatusCode = StatusCodes.Status429TooManyRequests;
    options.AddPolicy("auth", context => RateLimitPartition.GetFixedWindowLimiter(
        partitionKey: TrustedClientAddress(context),
        factory: _ => new FixedWindowRateLimiterOptions
        {
            PermitLimit = authPermitLimit,
            Window = TimeSpan.FromMinutes(1),
            QueueLimit = 0,
            AutoReplenishment = true
        }));
});

var app = builder.Build();
var databaseSource = app.Services.GetRequiredService<NpgsqlDataSource>();
await IdentityMigrations.Apply(databaseSource);
await SeedIdentityAsync(app.Services, app.Configuration, app.Environment);

app.Use(async (context, next) =>
{
    if (context.Request.Path == "/health" && HttpMethods.IsGet(context.Request.Method))
    {
        await next();
        return;
    }

    if (!HasServiceKey(context.Request.Headers["X-Service-Key"].ToString(), serviceKey))
    {
        context.Response.StatusCode = StatusCodes.Status401Unauthorized;
        return;
    }

    if (!HttpMethods.IsGet(context.Request.Method) && !HttpMethods.IsHead(context.Request.Method) &&
        !context.Request.Path.StartsWithSegments("/internal") && context.Request.Headers["X-Moda-Request"] != "1")
    {
        context.Response.StatusCode = StatusCodes.Status403Forbidden;
        return;
    }

    await next();
});

app.UseRateLimiter();
app.UseAuthentication();
app.UseAuthorization();
app.MapHealthChecks("/health");

app.MapPost("/api/v1/auth/customers/register", async (
    CustomerRegistration input,
    ModaIdentityDbContext database,
    UserManager<ModaUser> users,
    RoleManager<IdentityRole> roles,
    IAccountEmailDelivery email,
    IConfiguration configuration,
    CancellationToken cancellationToken) =>
{
    if (!ValidRegistration(input.Email, input.Password, input.DisplayName)) return Results.BadRequest();
    var user = NewUser(input.Email!, input.DisplayName!);
    await using var transaction = await database.Database.BeginTransactionAsync(cancellationToken);
    var create = await users.CreateAsync(user, input.Password!);
    if (!create.Succeeded) return IdentityFailure(create, emailConflict: true);
    await EnsureRoleAsync(roles, IdentityRoles.Customer);
    var addRole = await users.AddToRoleAsync(user, IdentityRoles.Customer);
    if (!addRole.Succeeded) return Results.Problem("Could not assign the customer role.", statusCode: 500);
    await transaction.CommitAsync(cancellationToken);
    await SendConfirmationAsync(users, email, configuration, user, cancellationToken);
    return Results.Created($"/api/v1/auth/customers/{user.Id}", new
    {
        id = user.Id,
        email = user.Email,
        verificationRequired = true
    });
}).RequireRateLimiting("auth");

app.MapPost("/api/v1/auth/sellers/register", async (
    SellerRegistration input,
    ModaIdentityDbContext database,
    UserManager<ModaUser> users,
    RoleManager<IdentityRole> roles,
    IAccountEmailDelivery email,
    IConfiguration configuration,
    CancellationToken cancellationToken) =>
{
    if (!ValidRegistration(input.Email, input.Password, input.DisplayName) ||
        string.IsNullOrWhiteSpace(input.BoutiqueName) || input.BoutiqueName.Trim().Length > 160 ||
        !IsSlug(input.Slug) || (input.Description?.Length ?? 0) > 1200 ||
        (input.ContactPhone?.Length ?? 0) > 40 || (input.City?.Length ?? 0) > 80)
        return Results.BadRequest();

    var user = NewUser(input.Email!, input.DisplayName!);
    await using var transaction = await database.Database.BeginTransactionAsync(cancellationToken);
    var create = await users.CreateAsync(user, input.Password!);
    if (!create.Succeeded) return IdentityFailure(create, emailConflict: true);
    await EnsureRoleAsync(roles, IdentityRoles.SellerApplicant);
    var addRole = await users.AddToRoleAsync(user, IdentityRoles.SellerApplicant);
    if (!addRole.Succeeded) return Results.Problem("Could not assign the seller applicant role.", statusCode: 500);

    var sellerId = Guid.NewGuid().ToString("N");
    var now = DateTimeOffset.UtcNow;
    var seller = new Seller
    {
        Id = sellerId,
        Slug = input.Slug!.Trim(),
        Name = input.BoutiqueName!.Trim(),
        Description = OptionalTrim(input.Description),
        City = OptionalTrim(input.City),
        Status = SellerStatuses.Pending,
        CreatedAt = now
    };
    database.Sellers.Add(seller);
    var application = new SellerApplication
    {
        Id = Guid.NewGuid(),
        SellerId = sellerId,
        ApplicantUserId = user.Id,
        Status = SellerStatuses.Pending,
        BusinessName = seller.Name,
        ContactPhone = OptionalTrim(input.ContactPhone),
        SubmittedAt = now
    };
    database.SellerApplications.Add(application);
    database.SellerMemberships.Add(new SellerMembership
    {
        Id = Guid.NewGuid(),
        SellerId = sellerId,
        UserId = user.Id,
        Role = "Owner",
        Status = SellerStatuses.Pending,
        CreatedAt = now
    });
    try
    {
        await database.SaveChangesAsync(cancellationToken);
        await transaction.CommitAsync(cancellationToken);
    }
    catch (DbUpdateException exception) when (IsUniqueViolation(exception))
    {
        return Results.Conflict();
    }

    await SendConfirmationAsync(users, email, configuration, user, cancellationToken);
    return Results.Created($"/api/v1/admin/seller-applications/{application.Id}", new
    {
        applicationId = application.Id,
        sellerId,
        status = SellerStatuses.Pending,
        verificationRequired = true
    });
}).RequireRateLimiting("auth");

app.MapPost("/api/v1/auth/login", LoginAsync).RequireRateLimiting("auth");
app.MapPost("/api/v1/session", async (
    LegacyLogin input,
    HttpContext context,
    UserManager<ModaUser> users,
    SignInManager<ModaUser> signIn,
    ModaIdentityDbContext database) =>
{
    if (!app.Environment.IsDevelopment() || input.Account is not ("admin" or "deniz" or "kiyi" or "adim") ||
        string.IsNullOrWhiteSpace(input.Password))
        return Results.Unauthorized();
    var user = await users.FindByNameAsync(input.Account);
    if (user is null || !user.EmailConfirmed) return Results.Unauthorized();
    var check = await signIn.CheckPasswordSignInAsync(user, input.Password, lockoutOnFailure: true);
    if (!check.Succeeded) return Results.Unauthorized();
    var result = await CreateSessionAsync(user, context, users, signIn, database);
    return result is null ? Results.Forbid() : Results.Ok(result);
}).RequireRateLimiting("auth");

app.MapGet("/api/v1/session", async (ClaimsPrincipal principal, ModaIdentityDbContext database, UserManager<ModaUser> users) =>
    Results.Ok(await BuildSessionAsync(principal, database, users)));

app.MapGet("/api/v1/auth/session", async (ClaimsPrincipal principal, ModaIdentityDbContext database, UserManager<ModaUser> users) =>
    Results.Ok(await BuildSessionAsync(principal, database, users)));

app.MapPost("/api/v1/auth/logout", LogoutAsync);
app.MapDelete("/api/v1/session", LogoutAsync);

app.MapPost("/api/v1/auth/email/verify", async (
    VerifyEmail input,
    UserManager<ModaUser> users) =>
{
    if (string.IsNullOrWhiteSpace(input.UserId) || string.IsNullOrWhiteSpace(input.Token)) return Results.BadRequest();
    var user = await users.FindByIdAsync(input.UserId);
    if (user is null || user.EmailConfirmed) return Results.BadRequest();
    var result = await users.ConfirmEmailAsync(user, input.Token);
    return result.Succeeded ? Results.NoContent() : Results.BadRequest();
}).RequireRateLimiting("auth");

app.MapPost("/api/v1/auth/email/resend", async (
    EmailInput input,
    UserManager<ModaUser> users,
    IAccountEmailDelivery email,
    IConfiguration configuration,
    ILogger<Program> logger,
    CancellationToken cancellationToken) =>
{
    var user = string.IsNullOrWhiteSpace(input.Email) ? null : await users.FindByEmailAsync(input.Email.Trim());
    if (user is not null && !user.EmailConfirmed)
    {
        try { await SendConfirmationAsync(users, email, configuration, user, cancellationToken); }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            logger.LogWarning("Verification email delivery failed ({ExceptionType}).", exception.GetType().Name);
        }
    }
    return Results.Accepted(value: new { message = "If the account exists, an email will be sent." });
}).RequireRateLimiting("auth");

app.MapPost("/api/v1/auth/password/forgot", async (
    EmailInput input,
    UserManager<ModaUser> users,
    IAccountEmailDelivery email,
    IConfiguration configuration,
    ILogger<Program> logger,
    CancellationToken cancellationToken) =>
{
    var user = string.IsNullOrWhiteSpace(input.Email) ? null : await users.FindByEmailAsync(input.Email.Trim());
    if (user is not null && user.EmailConfirmed)
    {
        var token = await users.GeneratePasswordResetTokenAsync(user);
        var url = BuildActionLink(configuration, "/reset-password", user.Id, token);
        try { await email.SendPasswordResetAsync(user.Email!, user.DisplayName, url, cancellationToken); }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            logger.LogWarning("Password reset email delivery failed ({ExceptionType}).", exception.GetType().Name);
        }
    }
    return Results.Accepted(value: new { message = "If the account exists, an email will be sent." });
}).RequireRateLimiting("auth");

app.MapPost("/api/v1/auth/password/reset", async (ResetPassword input, UserManager<ModaUser> users, ModaIdentityDbContext database) =>
{
    if (string.IsNullOrWhiteSpace(input.UserId) || string.IsNullOrWhiteSpace(input.Token) || string.IsNullOrWhiteSpace(input.NewPassword))
        return Results.BadRequest();
    var user = await users.FindByIdAsync(input.UserId);
    if (user is null || !user.EmailConfirmed) return Results.BadRequest();
    await using var transaction = await database.Database.BeginTransactionAsync();
    var result = await users.ResetPasswordAsync(user, input.Token, input.NewPassword);
    if (!result.Succeeded) return Results.BadRequest();
    await RevokeUserSessionsAsync(database, input.UserId, "password-reset");
    await transaction.CommitAsync();
    return Results.NoContent();
}).RequireRateLimiting("auth");

app.MapGet("/api/v1/sellers", async (ModaIdentityDbContext database) =>
{
    var items = await database.Sellers.AsNoTracking()
        .Where(x => x.Status == SellerStatuses.Approved)
        .OrderBy(x => x.Name).ThenBy(x => x.Id)
        .Select(x => new PublicSeller(x.Id, x.Slug, x.Name, x.Description, x.City))
        .ToListAsync();
    return Results.Ok(new { items });
});

app.MapGet("/api/v1/sellers/{slug}", async (string slug, ModaIdentityDbContext database) =>
{
    var seller = await database.Sellers.AsNoTracking()
        .Where(x => x.Status == SellerStatuses.Approved && x.Slug == slug)
        .Select(x => new PublicSeller(x.Id, x.Slug, x.Name, x.Description, x.City))
        .SingleOrDefaultAsync();
    return seller is null ? Results.NotFound() : Results.Ok(seller);
});

app.MapGet("/api/v1/admin/seller-applications", async (
    string? status,
    ModaIdentityDbContext database) =>
{
    var query = from application in database.SellerApplications.AsNoTracking()
                join seller in database.Sellers.AsNoTracking() on application.SellerId equals seller.Id
                join user in database.Users.AsNoTracking() on application.ApplicantUserId equals user.Id
                select new { application, seller, user };
    if (!string.IsNullOrWhiteSpace(status)) query = query.Where(x => x.seller.Status == status.Trim());
    var items = await query.OrderBy(x => x.application.SubmittedAt).ThenBy(x => x.application.Id)
        .Select(x => new SellerApplicationView(
            x.application.Id, x.seller.Id, x.user.Email!, x.user.DisplayName, x.seller.Name, x.seller.Slug,
            x.seller.Description, x.application.ContactPhone, x.seller.City, x.application.Status,
            x.seller.Status, x.application.SubmittedAt, x.application.BusinessName))
        .ToListAsync();
    return Results.Ok(new { items });
}).RequireAuthorization(policy => policy.RequireRole(IdentityRoles.Admin));

app.MapPost("/api/v1/admin/seller-applications/{applicationId:guid}/decisions", async (
    Guid applicationId,
    SellerDecision input,
    ClaimsPrincipal principal,
    ModaIdentityDbContext database,
    UserManager<ModaUser> users,
    CancellationToken cancellationToken) =>
{
    var action = input.Decision?.Trim().ToLowerInvariant();
    if (action is not ("approve" or "reject") || (input.Reason?.Length ?? 0) > 500 ||
        (action == "reject" && string.IsNullOrWhiteSpace(input.Reason))) return Results.BadRequest();
    await using var transaction = await database.Database.BeginTransactionAsync(cancellationToken);
    var application = await database.SellerApplications.FromSqlInterpolated(
        $"SELECT * FROM seller_applications WHERE \"Id\" = {applicationId} FOR UPDATE")
        .SingleOrDefaultAsync(cancellationToken);
    if (application is null) return Results.NotFound();
    if (application.Status != SellerStatuses.Pending) return Results.Conflict();
    var seller = await database.Sellers.FromSqlInterpolated(
        $"SELECT * FROM sellers WHERE \"Id\" = {application.SellerId} FOR UPDATE")
        .SingleOrDefaultAsync(cancellationToken);
    if (seller is null || seller.Status != SellerStatuses.Pending) return Results.Conflict();
    var membership = await database.SellerMemberships.SingleAsync(x => x.SellerId == seller.Id && x.UserId == application.ApplicantUserId, cancellationToken);
    var actorId = principal.FindFirstValue(ClaimTypes.NameIdentifier)!;
    var applicant = await users.FindByIdAsync(application.ApplicantUserId);
    if (applicant is null) return Results.Conflict();
    var now = DateTimeOffset.UtcNow;
    application.Status = action == "approve" ? SellerStatuses.Approved : SellerStatuses.Rejected;
    application.ReviewedAt = now;
    application.ReviewedByUserId = actorId;
    application.DecisionReason = OptionalTrim(input.Reason);
    seller.Status = action == "approve" ? SellerStatuses.Approved : SellerStatuses.Rejected;
    membership.Status = action == "approve" ? SellerStatuses.MembershipActive : SellerStatuses.MembershipRemoved;
    database.SellerAuditEvents.Add(new SellerAuditEvent
    {
        Id = Guid.NewGuid(), SellerId = seller.Id, ActorUserId = actorId,
        Action = action == "approve" ? "application-approved" : "application-rejected",
        Reason = application.DecisionReason, CreatedAt = now
    });
    await RevokeSessionsForSellerAsync(database, seller.Id, action == "approve" ? "seller-approved" : "seller-rejected", now, cancellationToken);
    if (action == "approve")
    {
        await users.RemoveFromRoleAsync(applicant, IdentityRoles.SellerApplicant);
        await users.AddToRoleAsync(applicant, IdentityRoles.Seller);
    }
    else
    {
        await users.RemoveFromRoleAsync(applicant, IdentityRoles.SellerApplicant);
    }
    await database.SaveChangesAsync(cancellationToken);
    await transaction.CommitAsync(cancellationToken);
    return Results.NoContent();
}).RequireAuthorization(policy => policy.RequireRole(IdentityRoles.Admin));

app.MapPost("/api/v1/admin/sellers/{sellerId}/suspension", async (
    string sellerId,
    SellerReason input,
    ClaimsPrincipal principal,
    ModaIdentityDbContext database,
    CancellationToken cancellationToken) =>
{
    if (string.IsNullOrWhiteSpace(input.Reason) || input.Reason.Trim().Length > 500) return Results.BadRequest();
    await using var transaction = await database.Database.BeginTransactionAsync(cancellationToken);
    var seller = await database.Sellers.FromSqlInterpolated(
        $"SELECT * FROM sellers WHERE \"Id\" = {sellerId} FOR UPDATE")
        .SingleOrDefaultAsync(cancellationToken);
    if (seller is null) return Results.NotFound();
    if (seller.Status != SellerStatuses.Approved) return Results.Conflict();
    var now = DateTimeOffset.UtcNow;
    seller.Status = SellerStatuses.Suspended;
    seller.SuspensionReason = input.Reason.Trim();
    seller.SuspendedAt = now;
    var memberships = await database.SellerMemberships.Where(x => x.SellerId == sellerId && x.Status == SellerStatuses.MembershipActive).ToListAsync(cancellationToken);
    foreach (var membership in memberships) membership.Status = "Suspended";
    await RevokeSessionsForSellerAsync(database, sellerId, "seller-suspended", now, cancellationToken);
    database.SellerAuditEvents.Add(new SellerAuditEvent
    {
        Id = Guid.NewGuid(), SellerId = sellerId, ActorUserId = principal.FindFirstValue(ClaimTypes.NameIdentifier)!,
        Action = "seller-suspended", Reason = input.Reason.Trim(), CreatedAt = now
    });
    await database.SaveChangesAsync(cancellationToken);
    await transaction.CommitAsync(cancellationToken);
    return Results.NoContent();
}).RequireAuthorization(policy => policy.RequireRole(IdentityRoles.Admin));

app.MapPost("/api/v1/admin/sellers/{sellerId}/reactivation", async (
    string sellerId,
    SellerReason input,
    ClaimsPrincipal principal,
    ModaIdentityDbContext database,
    UserManager<ModaUser> users,
    CancellationToken cancellationToken) =>
{
    if ((input.Reason?.Length ?? 0) > 500) return Results.BadRequest();
    await using var transaction = await database.Database.BeginTransactionAsync(cancellationToken);
    var seller = await database.Sellers.FromSqlInterpolated(
        $"SELECT * FROM sellers WHERE \"Id\" = {sellerId} FOR UPDATE")
        .SingleOrDefaultAsync(cancellationToken);
    if (seller is null) return Results.NotFound();
    if (seller.Status != SellerStatuses.Suspended) return Results.Conflict();
    var now = DateTimeOffset.UtcNow;
    seller.Status = SellerStatuses.Approved;
    seller.SuspensionReason = null;
    seller.SuspendedAt = null;
    var memberships = await database.SellerMemberships.Where(x => x.SellerId == sellerId && x.Status == "Suspended").ToListAsync(cancellationToken);
    foreach (var membership in memberships)
    {
        membership.Status = SellerStatuses.MembershipActive;
        var user = await users.FindByIdAsync(membership.UserId);
        if (user is not null)
        {
            await users.RemoveFromRoleAsync(user, IdentityRoles.SellerSuspended);
            if (!await users.IsInRoleAsync(user, IdentityRoles.Seller))
                await users.AddToRoleAsync(user, IdentityRoles.Seller);
        }
    }
    database.SellerAuditEvents.Add(new SellerAuditEvent
    {
        Id = Guid.NewGuid(), SellerId = sellerId, ActorUserId = principal.FindFirstValue(ClaimTypes.NameIdentifier)!,
        Action = "seller-reactivated", Reason = OptionalTrim(input.Reason), CreatedAt = now
    });
    await database.SaveChangesAsync(cancellationToken);
    await transaction.CommitAsync(cancellationToken);
    return Results.NoContent();
}).RequireAuthorization(policy => policy.RequireRole(IdentityRoles.Admin));

app.MapPost("/internal/sessions/validate", async (
    HttpContext context,
    ClaimsPrincipal principal,
    ModaIdentityDbContext database,
    UserManager<ModaUser> users) =>
{
    if (principal.Identity?.IsAuthenticated != true) return Results.Unauthorized();
    var dto = await BuildSessionAsync(principal, database, users);
    return dto.Role is null ? Results.Unauthorized() : Results.Ok(dto);
});

app.MapPost("/internal/sellers/active", async (SellerIdsInput input, ModaIdentityDbContext database) =>
{
    if (input.Ids is null || input.Ids.Length > 500 || input.Ids.Any(id => string.IsNullOrWhiteSpace(id) || id.Length > 64))
        return Results.BadRequest();
    var requestedIds = input.Ids.Distinct(StringComparer.Ordinal).ToArray();
    var activeIds = await database.Sellers.AsNoTracking()
        .Where(x => requestedIds.Contains(x.Id) && x.Status == SellerStatuses.Approved)
        .Select(x => x.Id).ToListAsync();
    return Results.Ok(new { ids = activeIds });
});

app.Run();

static async Task<IResult> LoginAsync(
    LoginRequest input,
    HttpContext context,
    UserManager<ModaUser> users,
    SignInManager<ModaUser> signIn,
    ModaIdentityDbContext database)
{
    if (string.IsNullOrWhiteSpace(input.Email) || string.IsNullOrWhiteSpace(input.Password)) return Results.Unauthorized();
    var login = input.Email.Trim();
    var user = login.Contains('@') ? await users.FindByEmailAsync(login) : await users.FindByNameAsync(login);
    if (user is null || !user.EmailConfirmed) return Results.Unauthorized();
    var result = await signIn.CheckPasswordSignInAsync(user, input.Password, lockoutOnFailure: true);
    if (!result.Succeeded) return Results.Unauthorized();
    var session = await CreateSessionAsync(user, context, users, signIn, database);
    return session is null ? Results.Forbid() : Results.Ok(session);
}

static async Task<SessionResponse?> CreateSessionAsync(
    ModaUser user,
    HttpContext context,
    UserManager<ModaUser> users,
    SignInManager<ModaUser> signIn,
    ModaIdentityDbContext database)
{
    var roles = await users.GetRolesAsync(user);
    var role = roles.Contains(IdentityRoles.Admin) ? IdentityRoles.Admin
        : roles.Contains(IdentityRoles.Customer) ? IdentityRoles.Customer
        : roles.Contains(IdentityRoles.SellerApplicant) ? IdentityRoles.SellerApplicant
        : roles.Contains(IdentityRoles.SellerSuspended) ? IdentityRoles.SellerSuspended
        : roles.Contains(IdentityRoles.Seller) ? IdentityRoles.Seller
        : null;
    if (role is null || role == IdentityRoles.SellerSuspended) return null;

    Seller? seller = null;
    if (role is IdentityRoles.Seller or IdentityRoles.SellerApplicant)
    {
        var membership = await database.SellerMemberships.AsNoTracking()
            .Where(x => x.UserId == user.Id && x.Role == "Owner" &&
                (x.Status == SellerStatuses.MembershipActive || x.Status == SellerStatuses.Pending))
            .OrderBy(x => x.CreatedAt).FirstOrDefaultAsync();
        if (membership is null) return null;
        seller = await database.Sellers.SingleOrDefaultAsync(x => x.Id == membership.SellerId);
        if (seller is null) return null;
        if (role == IdentityRoles.Seller && (seller.Status != SellerStatuses.Approved || membership.Status != SellerStatuses.MembershipActive))
            return null;
        if (role == IdentityRoles.SellerApplicant && seller.Status != SellerStatuses.Pending)
            return null;
    }

    var lifetimeMinutes = int.TryParse(context.RequestServices.GetRequiredService<IConfiguration>()["Session:LifetimeMinutes"], out var configured)
        ? Math.Clamp(configured, 5, 1440)
        : 120;
    var sessionId = Guid.NewGuid();
    var now = DateTimeOffset.UtcNow;
    database.SessionTickets.Add(new SessionTicket
    {
        Id = sessionId,
        UserId = user.Id,
        SellerId = seller?.Id,
        IssuedAt = now,
        ExpiresAt = now.AddMinutes(lifetimeMinutes)
    });
    await database.SaveChangesAsync();

    var claims = new List<Claim> { new("moda:session_id", sessionId.ToString("D")) };
    if (seller is not null) claims.Add(new Claim("seller_id", seller.Id));
    await signIn.SignInWithClaimsAsync(user, isPersistent: false, claims);
    return new SessionResponse(
        seller?.Id ?? user.Id, user.Id,
        role == IdentityRoles.Seller ? seller!.Name : user.DisplayName,
        role, seller?.Id, seller?.Status);
}

static async Task<SessionResponse> BuildSessionAsync(
    ClaimsPrincipal principal,
    ModaIdentityDbContext database,
    UserManager<ModaUser> users)
{
    var userId = principal.FindFirstValue(ClaimTypes.NameIdentifier);
    if (userId is null) return SessionResponse.Visitor;
    var user = await users.FindByIdAsync(userId);
    if (user is null) return SessionResponse.Visitor;
    var sessionId = Guid.TryParse(principal.FindFirstValue("moda:session_id"), out var parsed) ? parsed : Guid.Empty;
    var ticket = sessionId == Guid.Empty ? null : await database.SessionTickets.AsNoTracking().SingleOrDefaultAsync(x => x.Id == sessionId);
    if (ticket is null || ticket.RevokedAt is not null || ticket.ExpiresAt <= DateTimeOffset.UtcNow)
        return SessionResponse.Visitor;

    var roles = await users.GetRolesAsync(user);
    if (ticket.SellerId is not null)
    {
        var seller = await database.Sellers.AsNoTracking().SingleOrDefaultAsync(x => x.Id == ticket.SellerId);
        var membership = await database.SellerMemberships.AsNoTracking().SingleOrDefaultAsync(x =>
            x.SellerId == ticket.SellerId && x.UserId == userId);
        if (seller is null || membership is null) return SessionResponse.Visitor;
        var active = seller.Status == SellerStatuses.Approved && membership.Status == SellerStatuses.MembershipActive;
        var pending = seller.Status == SellerStatuses.Pending && membership.Status == SellerStatuses.Pending;
        if (!active && !pending) return SessionResponse.Visitor;
        var role = active ? IdentityRoles.Seller : IdentityRoles.SellerApplicant;
        if (!roles.Contains(role)) return SessionResponse.Visitor;
        return new SessionResponse(seller.Id, user.Id, active ? seller.Name : user.DisplayName, role, seller.Id, seller.Status);
    }

    var userRole = roles.Contains(IdentityRoles.Admin) ? IdentityRoles.Admin
        : roles.Contains(IdentityRoles.Customer) ? IdentityRoles.Customer
        : null;
    return userRole is null ? SessionResponse.Visitor : new SessionResponse(user.Id, user.Id, user.DisplayName, userRole, null, null);
}

static async Task<IResult> LogoutAsync(HttpContext context, ModaIdentityDbContext database)
{
    var sessionClaim = context.User.FindFirstValue("moda:session_id");
    if (Guid.TryParse(sessionClaim, out var sessionId))
    {
        var ticket = await database.SessionTickets.SingleOrDefaultAsync(x => x.Id == sessionId);
        if (ticket is not null && ticket.RevokedAt is null)
        {
            ticket.RevokedAt = DateTimeOffset.UtcNow;
            ticket.RevocationReason = "logout";
            await database.SaveChangesAsync();
        }
    }
    await context.SignOutAsync(IdentityConstants.ApplicationScheme);
    return Results.NoContent();
}

static async Task SendConfirmationAsync(
    UserManager<ModaUser> users,
    IAccountEmailDelivery email,
    IConfiguration configuration,
    ModaUser user,
    CancellationToken cancellationToken)
{
    var token = await users.GenerateEmailConfirmationTokenAsync(user);
    var link = BuildActionLink(configuration, "/verify-email", user.Id, token);
    await email.SendConfirmationAsync(user.Email!, user.DisplayName, link, cancellationToken);
}

static string BuildActionLink(IConfiguration configuration, string path, string userId, string token)
{
    var baseUrl = (configuration["Email:PublicBaseUrl"] ?? "http://localhost:5173").TrimEnd('/');
    return $"{baseUrl}{path}?userId={Uri.EscapeDataString(userId)}&token={Uri.EscapeDataString(token)}";
}

static async Task RevokeSessionsForSellerAsync(
    ModaIdentityDbContext database,
    string sellerId,
    string reason,
    DateTimeOffset now,
    CancellationToken cancellationToken)
{
    await database.SessionTickets.Where(x => x.SellerId == sellerId && x.RevokedAt == null)
        .ExecuteUpdateAsync(setters => setters.SetProperty(x => x.RevokedAt, now).SetProperty(x => x.RevocationReason, reason), cancellationToken);
}

static async Task RevokeUserSessionsAsync(ModaIdentityDbContext database, string userId, string reason)
{
    await database.SessionTickets.Where(x => x.UserId == userId && x.RevokedAt == null)
        .ExecuteUpdateAsync(setters => setters.SetProperty(x => x.RevokedAt, DateTimeOffset.UtcNow).SetProperty(x => x.RevocationReason, reason));
}

static async Task SeedIdentityAsync(IServiceProvider services, IConfiguration configuration, IWebHostEnvironment environment)
{
    using var scope = services.CreateScope();
    var database = scope.ServiceProvider.GetRequiredService<ModaIdentityDbContext>();
    var users = scope.ServiceProvider.GetRequiredService<UserManager<ModaUser>>();
    var roles = scope.ServiceProvider.GetRequiredService<RoleManager<IdentityRole>>();
    foreach (var role in new[] { IdentityRoles.Admin, IdentityRoles.Customer, IdentityRoles.Seller, IdentityRoles.SellerApplicant, IdentityRoles.SellerSuspended })
        await EnsureRoleAsync(roles, role);

    if (environment.IsDevelopment())
    {
        var fixtures = new[]
        {
            new DemoAccount("admin", "MODA Admin", IdentityRoles.Admin, null, null),
            new DemoAccount("deniz", "Atelier Deniz", IdentityRoles.Seller, "deniz", "atelier-deniz"),
            new DemoAccount("kiyi", "Kıyı Studio", IdentityRoles.Seller, "kiyi", "kiyi-studio"),
            new DemoAccount("adim", "Adım Workshop", IdentityRoles.Seller, "adim", "adim-workshop")
        };
        foreach (var fixture in fixtures)
        {
            var user = await users.FindByNameAsync(fixture.Alias);
            if (user is null)
            {
                var password = configuration[$"DemoPasswords:{fixture.Alias}"] ?? $"{fixture.Alias}-local";
                user = new ModaUser
                {
                    Id = fixture.Alias,
                    UserName = fixture.Alias,
                    Email = $"{fixture.Alias}@moda.local",
                    EmailConfirmed = true,
                    DisplayName = fixture.DisplayName,
                    LockoutEnabled = true,
                    SecurityStamp = Guid.NewGuid().ToString("N")
                };
                var create = await users.CreateAsync(user);
                if (!create.Succeeded) throw new InvalidOperationException(string.Join("; ", create.Errors.Select(x => x.Description)));
                user.PasswordHash = users.PasswordHasher.HashPassword(user, password);
                var update = await users.UpdateAsync(user);
                if (!update.Succeeded) throw new InvalidOperationException(string.Join("; ", update.Errors.Select(x => x.Description)));
            }
            if (!await users.IsInRoleAsync(user, fixture.Role))
                await users.AddToRoleAsync(user, fixture.Role);
            if (fixture.SellerId is not null && fixture.Slug is not null)
            {
                var seller = await database.Sellers.SingleOrDefaultAsync(x => x.Id == fixture.SellerId);
                if (seller is null)
                {
                    seller = new Seller
                    {
                        Id = fixture.SellerId,
                        Slug = fixture.Slug,
                        Name = fixture.DisplayName,
                        Status = SellerStatuses.Approved,
                        CreatedAt = DateTimeOffset.UtcNow
                    };
                    database.Sellers.Add(seller);
                    database.SellerMemberships.Add(new SellerMembership
                    {
                        Id = Guid.NewGuid(), SellerId = fixture.SellerId, UserId = user.Id,
                        Role = "Owner", Status = SellerStatuses.MembershipActive, CreatedAt = DateTimeOffset.UtcNow
                    });
                }
            }
        }
        await database.SaveChangesAsync();
    }

    var adminEmail = configuration["BootstrapAdmin:Email"];
    var adminPassword = configuration["BootstrapAdmin:Password"];
    if (!environment.IsDevelopment() && !string.IsNullOrWhiteSpace(adminEmail) && !string.IsNullOrWhiteSpace(adminPassword))
    {
        var admin = await users.FindByEmailAsync(adminEmail);
        if (admin is null)
        {
            admin = NewUser(adminEmail, configuration["BootstrapAdmin:DisplayName"] ?? "MODA Admin");
            admin.EmailConfirmed = true;
            admin.UserName = configuration["BootstrapAdmin:UserName"] ?? adminEmail;
            var result = await users.CreateAsync(admin, adminPassword);
            if (!result.Succeeded) throw new InvalidOperationException("Bootstrap Admin could not be created: " + string.Join("; ", result.Errors.Select(x => x.Description)));
            await users.AddToRoleAsync(admin, IdentityRoles.Admin);
        }
        else if (!await users.IsInRoleAsync(admin, IdentityRoles.Admin))
        {
            await users.AddToRoleAsync(admin, IdentityRoles.Admin);
        }
    }
}

static async Task EnsureRoleAsync(RoleManager<IdentityRole> roles, string role)
{
    if (!await roles.RoleExistsAsync(role))
    {
        var result = await roles.CreateAsync(new IdentityRole(role));
        if (!result.Succeeded && !await roles.RoleExistsAsync(role))
            throw new InvalidOperationException("Could not create role " + role + ": " + string.Join("; ", result.Errors.Select(x => x.Description)));
    }
}

static ModaUser NewUser(string email, string displayName) => new()
{
    Id = Guid.NewGuid().ToString("D"),
    UserName = email.Trim(),
    Email = email.Trim(),
    DisplayName = displayName.Trim(),
    LockoutEnabled = true
};

static bool ValidRegistration(string? email, string? password, string? displayName) =>
    !string.IsNullOrWhiteSpace(email) && email.Trim().Length <= 256 &&
    !string.IsNullOrWhiteSpace(password) && password.Length <= 256 &&
    !string.IsNullOrWhiteSpace(displayName) && displayName.Trim().Length <= 160;

static bool IsSlug(string? slug) => slug is not null && slug.Length <= 80 &&
    Regex.IsMatch(slug, "^[a-z0-9]+(?:-[a-z0-9]+)*$", RegexOptions.CultureInvariant);

static string? OptionalTrim(string? value) => string.IsNullOrWhiteSpace(value) ? null : value.Trim();

static IResult IdentityFailure(IdentityResult result, bool emailConflict)
{
    if (emailConflict && result.Errors.Any(x => x.Code is "DuplicateEmail" or "DuplicateUserName")) return Results.Conflict();
    return Results.BadRequest(new { errors = result.Errors.Select(x => new { code = x.Code, description = x.Description }) });
}

static bool IsUniqueViolation(Exception exception)
{
    for (var current = exception; current is not null; current = current.InnerException!)
        if (current is PostgresException postgres && postgres.SqlState == PostgresErrorCodes.UniqueViolation) return true;
    return false;
}

static bool HasServiceKey(string provided, string configured)
{
    var expectedBytes = Encoding.UTF8.GetBytes(configured);
    var providedBytes = Encoding.UTF8.GetBytes(provided);
    return expectedBytes.Length == providedBytes.Length && CryptographicOperations.FixedTimeEquals(expectedBytes, providedBytes);
}

static string TrustedClientAddress(HttpContext context)
{
    var address = context.Request.Headers["X-Moda-Client-IP"].ToString();
    if (System.Net.IPAddress.TryParse(address, out var parsed)) return parsed.ToString();
    return context.Connection.RemoteIpAddress?.ToString() ?? "unknown";
}

record CustomerRegistration(string? Email, string? Password, string? DisplayName);
record SellerRegistration(string? Email, string? Password, string? DisplayName, string? BoutiqueName,
    string? Slug, string? Description, string? ContactPhone, string? City);
record LoginRequest(string? Email, string? Password);
record LegacyLogin(string? Account, string? Password);
record VerifyEmail(string? UserId, string? Token);
record EmailInput(string? Email);
record ResetPassword(string? UserId, string? Token, string? NewPassword);
record SellerDecision(string? Decision, string? Reason);
record SellerReason(string? Reason);
record SellerIdsInput(string[]? Ids);
record SessionResponse(string? Id, string? SubjectId, string? Name, string? Role, string? SellerId, string? SellerStatus)
{
    public static readonly SessionResponse Visitor = new(null, null, null, null, null, null);
}
record PublicSeller(string Id, string Slug, string Name, string? Description, string? City);
record SellerApplicationView(Guid Id, string SellerId, string Email, string DisplayName, string BoutiqueName,
    string Slug, string? Description, string? ContactPhone, string? City, string ApplicationStatus, string Status,
    DateTimeOffset SubmittedAt, string? BusinessName);
record DemoAccount(string Alias, string DisplayName, string Role, string? SellerId, string? Slug);
