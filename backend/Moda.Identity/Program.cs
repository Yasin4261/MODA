using Microsoft.AspNetCore.Diagnostics.HealthChecks;
using Moda.Infrastructure;
using System.Globalization;
using System.Data;
using System.Security.Claims;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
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

var migrationOnly = args.Contains("--migrate", StringComparer.Ordinal);
if (migrationOnly && (args.Length != 1 || args[0] != "--migrate"))
    throw new ArgumentException("--migrate must be the only command-line argument.");
var builder = WebApplication.CreateBuilder(migrationOnly ? Array.Empty<string>() : args);
Moda.Infrastructure.ContractOpenApi.Add(builder.Services, gateway: false);
var connectionString = builder.Configuration.GetConnectionString("Store")
    ?? throw new InvalidOperationException("ConnectionStrings:Store is required.");
var isDevelopment = builder.Environment.IsDevelopment();
var databasePassword = ServiceSecrets.RequireDatabasePassword(connectionString, isDevelopment);
if (migrationOnly)
{
    await using var migrationDataSource = NpgsqlDataSource.Create(connectionString);
    await IdentityMigrations.Apply(migrationDataSource);
    return;
}

ModaTelemetry.Configure(builder, "moda-identity");

var serviceKey = ServiceSecrets.RequireWithDevelopmentDefault("ServiceKey", builder.Configuration["ServiceKey"],
    "local-identity-service-key", isDevelopment);
ServiceSecrets.RequireDistinct(isDevelopment, ("StoreDatabasePassword", databasePassword), ("ServiceKey", serviceKey));
var developmentDemoPasswordConfigured = new[] { "admin", "operator", "deniz", "kiyi", "adim" }
    .Any(alias => !string.IsNullOrWhiteSpace(builder.Configuration[$"DemoPasswords:{alias}"]));
if (!isDevelopment && developmentDemoPasswordConfigured)
    throw new InvalidOperationException("DemoPasswords are allowed only in Development.");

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
var supportMfaRecoveryEnabled = bool.TryParse(builder.Configuration["Mfa:SupportRecoveryEnabled"],
    out var configuredSupportMfaRecoveryEnabled)
    ? configuredSupportMfaRecoveryEnabled
    : builder.Environment.IsDevelopment();
const string mfaChallengeCookieName = "moda.mfa";
var developmentMfaSecret = builder.Configuration["Mfa:DevelopmentSecret"];
if (!string.IsNullOrWhiteSpace(developmentMfaSecret) &&
    (!builder.Environment.IsDevelopment() || developmentMfaSecret.Length < 32 ||
        developmentMfaSecret.Any(character => !"ABCDEFGHIJKLMNOPQRSTUVWXYZ234567".Contains(char.ToUpperInvariant(character)))))
    throw new InvalidOperationException("Mfa:DevelopmentSecret is allowed only in Development and must be a Base32 secret with at least 32 characters.");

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
        if (valid && (context.Principal.IsInRole(IdentityRoles.Admin) || context.Principal.IsInRole(IdentityRoles.Seller)))
        {
            valid = await HasCurrentMfaAsync(database, session!, CancellationToken.None);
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
builder.Services.AddHealthChecks().AddCheck<DatabaseReadinessCheck>("database");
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
Moda.Infrastructure.ContractOpenApi.Map(app);
var contractRoutes = app.MapGroup("").WithMetadata(new Moda.Infrastructure.ContractAudience("internal"));

var databaseSource = app.Services.GetRequiredService<NpgsqlDataSource>();
if (isDevelopment)
    await IdentityMigrations.Apply(databaseSource);
else
    await RequireMigrationHistoryAsync(databaseSource, "identity_schema_versions");
await SeedIdentityAsync(app.Services, app.Configuration, app.Environment);

app.Use(async (context, next) =>
{
    var suppliedCorrelationId = context.Request.Headers["X-Correlation-ID"].ToString();
    var correlationId = Guid.TryParseExact(suppliedCorrelationId, "N", out var parsedCorrelationId)
        ? parsedCorrelationId.ToString("N")
        : Guid.NewGuid().ToString("N");
    context.Items["moda:correlation-id"] = correlationId;
    context.Response.Headers["X-Correlation-ID"] = correlationId;

    if ((context.Request.Path == "/health" || context.Request.Path == "/ready") &&
        HttpMethods.IsGet(context.Request.Method))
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
app.MapHealthChecks("/health", new HealthCheckOptions { Predicate = _ => false });
app.MapHealthChecks("/ready");
contractRoutes.MapIdentityCustomerAdminEndpoints();

contractRoutes.MapPost("/api/v1/auth/customers/register", async (
    CustomerRegistration input,
    ModaIdentityDbContext database,
    UserManager<ModaUser> users,
    RoleManager<IdentityRole> roles,
    IAccountEmailDelivery email,
    IConfiguration configuration,
    CancellationToken cancellationToken) =>
{
    if (!ValidRegistration(input.Email, input.Password, input.DisplayName) ||
        input.ReturnTo is not null && SafeProductReturnPath(input.ReturnTo) is null) return Results.BadRequest();
    var user = NewUser(input.Email!, input.DisplayName!);
    await using var transaction = await database.Database.BeginTransactionAsync(cancellationToken);
    var create = await users.CreateAsync(user, input.Password!);
    if (!create.Succeeded) return IdentityFailure(create, emailConflict: true);
    await EnsureRoleAsync(roles, IdentityRoles.Customer);
    var addRole = await users.AddToRoleAsync(user, IdentityRoles.Customer);
    if (!addRole.Succeeded) return Results.Problem("Could not assign the customer role.", statusCode: 500);
    await transaction.CommitAsync(cancellationToken);
    await SendConfirmationAsync(users, email, configuration, user, cancellationToken,
        SafeProductReturnPath(input.ReturnTo));
    return Results.Created($"/api/v1/auth/customers/{user.Id}", new
    {
        id = user.Id,
        email = user.Email,
        verificationRequired = true
    });
}).RequireRateLimiting("auth");

contractRoutes.MapPost("/api/v1/auth/sellers/register", async (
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

contractRoutes.MapPost("/api/v1/auth/login", LoginAsync).RequireRateLimiting("auth");
contractRoutes.MapPost("/api/v1/session", async (
    LegacyLogin input,
    HttpContext context,
    UserManager<ModaUser> users,
    SignInManager<ModaUser> signIn,
    ModaIdentityDbContext database) =>
{
    if (!app.Environment.IsDevelopment() || input.Account is not ("admin" or "operator" or "deniz" or "kiyi" or "adim") ||
        string.IsNullOrWhiteSpace(input.Password))
        return Results.Unauthorized();
    var user = await users.FindByNameAsync(input.Account);
    if (user is null || !user.EmailConfirmed) return Results.Unauthorized();
    var check = await signIn.CheckPasswordSignInAsync(user, input.Password, lockoutOnFailure: true);
    if (!check.Succeeded) return Results.Unauthorized();
    return await CompletePasswordLoginAsync(user, context, users, signIn, database, app.Configuration);
}).RequireRateLimiting("auth");

contractRoutes.MapPost("/api/v1/auth/mfa/enrollment", async (
    HttpContext context,
    ModaIdentityDbContext database,
    IDataProtectionProvider dataProtection,
    CancellationToken cancellationToken) =>
{
    var challenge = await FindMfaChallengeAsync(context, database, mfaChallengeCookieName, cancellationToken);
    if (challenge is null || challenge.Purpose is not (MfaPurposes.Enrollment or MfaPurposes.Change))
        return Results.Unauthorized();

    if (challenge.Purpose == MfaPurposes.Enrollment &&
        await database.MfaFactors.AsNoTracking().AnyAsync(x => x.UserId == challenge.UserId, cancellationToken))
    {
        ClearMfaChallengeCookie(context, mfaChallengeCookieName);
        return Results.Conflict();
    }
    if (challenge.Purpose == MfaPurposes.Change && !await MfaFactorVersionMatchesAsync(database, challenge, cancellationToken))
    {
        ClearMfaChallengeCookie(context, mfaChallengeCookieName);
        return Results.Unauthorized();
    }

    if (string.IsNullOrWhiteSpace(challenge.PendingSecretProtected))
    {
        challenge.PendingSecretProtected = dataProtection.CreateProtector(MfaPurposes.SecretProtector).Protect(MfaAuthenticator.CreateSecret());
        await database.SaveChangesAsync(cancellationToken);
    }
    var secret = dataProtection.CreateProtector(MfaPurposes.SecretProtector).Unprotect(challenge.PendingSecretProtected);
    var user = await database.Users.AsNoTracking().SingleOrDefaultAsync(x => x.Id == challenge.UserId, cancellationToken);
    if (user is null)
    {
        ClearMfaChallengeCookie(context, mfaChallengeCookieName);
        return Results.Unauthorized();
    }
    return Results.Ok(new
    {
        secret,
        otpauthUri = MfaAuthenticator.BuildOtpAuthUri(secret, user.Email ?? user.UserName ?? user.Id),
        issuer = "MODA",
        accountName = user.Email ?? user.UserName ?? user.Id
    });
}).RequireRateLimiting("auth");

contractRoutes.MapPut("/api/v1/auth/mfa/enrollment", async (
    MfaEnrollmentConfirmation input,
    HttpContext context,
    ModaIdentityDbContext database,
    UserManager<ModaUser> users,
    SignInManager<ModaUser> signIn,
    IDataProtectionProvider dataProtection,
    IConfiguration configuration,
    CancellationToken cancellationToken) =>
{
    var challenge = await FindMfaChallengeAsync(context, database, mfaChallengeCookieName, cancellationToken);
    if (challenge is null || challenge.Purpose is not (MfaPurposes.Enrollment or MfaPurposes.Change) ||
        string.IsNullOrWhiteSpace(challenge.PendingSecretProtected))
        return Results.Unauthorized();

    if (challenge.Purpose == MfaPurposes.Enrollment &&
        await database.MfaFactors.AsNoTracking().AnyAsync(x => x.UserId == challenge.UserId, cancellationToken))
    {
        ClearMfaChallengeCookie(context, mfaChallengeCookieName);
        return Results.Conflict();
    }
    if (challenge.Purpose == MfaPurposes.Change && !await MfaFactorVersionMatchesAsync(database, challenge, cancellationToken))
    {
        ClearMfaChallengeCookie(context, mfaChallengeCookieName);
        return Results.Unauthorized();
    }

    var secret = dataProtection.CreateProtector(MfaPurposes.SecretProtector).Unprotect(challenge.PendingSecretProtected);
    var now = DateTimeOffset.UtcNow;
    if (!MfaAuthenticator.TryVerify(secret, input.Code, now, out var matchedStep))
    {
        if (await RecordMfaChallengeFailureAsync(database, challenge, now, cancellationToken))
            ClearMfaChallengeCookie(context, mfaChallengeCookieName);
        return Results.Unauthorized();
    }

    var recoveryCodes = Enumerable.Range(0, MfaPurposes.RecoveryCodeCount)
        .Select(_ => MfaAuthenticator.CreateRecoveryCode()).ToArray();
    await using (var transaction = await database.Database.BeginTransactionAsync(cancellationToken))
    {
        if (!await ConsumeMfaChallengeAsync(database, challenge, now, cancellationToken))
        {
            await transaction.RollbackAsync(cancellationToken);
            ClearMfaChallengeCookie(context, mfaChallengeCookieName);
            return Results.Unauthorized();
        }

        if (challenge.Purpose == MfaPurposes.Enrollment)
        {
            database.MfaFactors.Add(new MfaFactor
            {
                UserId = challenge.UserId,
                ProtectedSecret = challenge.PendingSecretProtected,
                EnabledAt = now,
                LastUsedStep = matchedStep,
                Version = 1
            });
        }
        else
        {
            var updated = await database.MfaFactors
                .Where(x => x.UserId == challenge.UserId && x.Version == challenge.FactorVersion)
                .ExecuteUpdateAsync(setters => setters
                    .SetProperty(x => x.ProtectedSecret, challenge.PendingSecretProtected)
                    .SetProperty(x => x.EnabledAt, now)
                    .SetProperty(x => x.LastUsedStep, matchedStep)
                    .SetProperty(x => x.Version, x => x.Version + 1), cancellationToken);
            if (updated != 1)
            {
                await transaction.RollbackAsync(cancellationToken);
                ClearMfaChallengeCookie(context, mfaChallengeCookieName);
                return Results.Conflict();
            }
            await database.MfaRecoveryCodes.Where(x => x.UserId == challenge.UserId).ExecuteDeleteAsync(cancellationToken);
            await InvalidateUserMfaChallengesAsync(database, challenge.UserId, now, cancellationToken);
        }

        database.MfaRecoveryCodes.AddRange(recoveryCodes.Select(code => new MfaRecoveryCode
        {
            Id = Guid.NewGuid(),
            UserId = challenge.UserId,
            CodeHash = MfaAuthenticator.HashRecoveryCode(challenge.UserId, code),
            CreatedAt = now
        }));
        database.MfaAuditEvents.Add(new MfaAuditEvent
        {
            Id = Guid.NewGuid(),
            ActorUserId = challenge.UserId,
            TargetUserId = challenge.UserId,
            Action = challenge.Purpose == MfaPurposes.Change ? "factor-changed" : "enrolled",
            CreatedAt = now
        });
        database.AdminAuditEvents.Add(NewAdminAudit(challenge.UserId, "identity.mfa.self",
            challenge.Purpose == MfaPurposes.Change ? "mfa-factor-changed" : "mfa-enrolled",
            "account", challenge.UserId, AdminScopes.Account, challenge.UserId, null,
            "succeeded", CorrelationId(context), now));
        await RevokeUserSessionsAsync(database, challenge.UserId,
            challenge.Purpose == MfaPurposes.Change ? "mfa-factor-changed" : "mfa-enrolled", cancellationToken);
        try
        {
            await database.SaveChangesAsync(cancellationToken);
        }
        catch (DbUpdateException exception) when (IsUniqueViolation(exception))
        {
            await transaction.RollbackAsync(cancellationToken);
            ClearMfaChallengeCookie(context, mfaChallengeCookieName);
            return Results.Conflict();
        }
        await transaction.CommitAsync(cancellationToken);
    }

    ClearMfaChallengeCookie(context, mfaChallengeCookieName);
    var user = await users.FindByIdAsync(challenge.UserId);
    if (user is null) return Results.Unauthorized();
    var session = await CreateSessionAsync(user, context, users, signIn, database,
        mfaAuthenticated: true, cancellationToken: cancellationToken);
    return session is null ? Results.Forbid() : Results.Ok(new { session, recoveryCodes });
}).RequireRateLimiting("auth");

contractRoutes.MapPost("/api/v1/auth/mfa/challenge", async (
    MfaChallengeResponse input,
    HttpContext context,
    ModaIdentityDbContext database,
    UserManager<ModaUser> users,
    SignInManager<ModaUser> signIn,
    IDataProtectionProvider dataProtection,
    CancellationToken cancellationToken) =>
{
    var challenge = await FindMfaChallengeAsync(context, database, mfaChallengeCookieName, cancellationToken);
    if (challenge is null || challenge.Purpose != MfaPurposes.Login)
        return Results.Unauthorized();
    var factor = await database.MfaFactors.AsNoTracking().SingleOrDefaultAsync(x => x.UserId == challenge.UserId, cancellationToken);
    if (factor is null)
    {
        ClearMfaChallengeCookie(context, mfaChallengeCookieName);
        return Results.Unauthorized();
    }

    var now = DateTimeOffset.UtcNow;
    var proofShapeValid = IsOneMfaProofProvided(input.Code, input.RecoveryCode);
    long matchedStep = -1;
    var codeValid = proofShapeValid && input.Code is not null &&
        TryVerifyFactorCode(factor, input.Code, dataProtection, now, out matchedStep);
    var recoveryHash = proofShapeValid && input.RecoveryCode is not null
        ? MfaAuthenticator.HashRecoveryCode(challenge.UserId, input.RecoveryCode)
        : null;
    var recoveryExists = recoveryHash is not null && await database.MfaRecoveryCodes.AsNoTracking()
        .AnyAsync(x => x.UserId == challenge.UserId && x.CodeHash == recoveryHash && x.ConsumedAt == null, cancellationToken);
    if (!codeValid && !recoveryExists)
    {
        if (await RecordMfaChallengeFailureAsync(database, challenge, now, cancellationToken))
            ClearMfaChallengeCookie(context, mfaChallengeCookieName);
        return Results.Unauthorized();
    }

    await using (var transaction = await database.Database.BeginTransactionAsync(cancellationToken))
    {
        if (!await ConsumeMfaChallengeAsync(database, challenge, now, cancellationToken))
        {
            await transaction.RollbackAsync(cancellationToken);
            ClearMfaChallengeCookie(context, mfaChallengeCookieName);
            return Results.Unauthorized();
        }
        var proofConsumed = codeValid
            ? await ConsumeTotpStepAsync(database, factor, matchedStep, cancellationToken)
            : await ConsumeRecoveryCodeAsync(database, challenge.UserId, recoveryHash!, now, cancellationToken);
        if (!proofConsumed)
        {
            await transaction.RollbackAsync(cancellationToken);
            if (await RecordMfaChallengeFailureAsync(database, challenge, now, cancellationToken))
                ClearMfaChallengeCookie(context, mfaChallengeCookieName);
            return Results.Unauthorized();
        }
        await transaction.CommitAsync(cancellationToken);
    }

    ClearMfaChallengeCookie(context, mfaChallengeCookieName);
    var user = await users.FindByIdAsync(challenge.UserId);
    if (user is null) return Results.Unauthorized();
    var session = await CreateSessionAsync(user, context, users, signIn, database,
        mfaAuthenticated: true, cancellationToken: cancellationToken);
    return session is null ? Results.Forbid() : Results.Ok(session);
}).RequireRateLimiting("auth");

contractRoutes.MapPost("/api/v1/auth/mfa/change", async (
    MfaChallengeResponse input,
    HttpContext context,
    ModaIdentityDbContext database,
    UserManager<ModaUser> users,
    IDataProtectionProvider dataProtection,
    IConfiguration configuration,
    CancellationToken cancellationToken) =>
{
    var userId = context.User.FindFirstValue(ClaimTypes.NameIdentifier);
    if (userId is null) return Results.Unauthorized();
    var user = await users.FindByIdAsync(userId);
    if (user is null) return Results.Unauthorized();
    var roles = await users.GetRolesAsync(user);
    if (!roles.Contains(IdentityRoles.Admin) && !roles.Contains(IdentityRoles.Seller)) return Results.Forbid();
    if (!IsOneMfaProofProvided(input.Code, input.RecoveryCode)) return Results.BadRequest();
    var factor = await database.MfaFactors.AsNoTracking().SingleOrDefaultAsync(x => x.UserId == userId, cancellationToken);
    if (factor is null) return Results.Unauthorized();
    var now = DateTimeOffset.UtcNow;
    long matchedStep = -1;
    var codeValid = input.Code is not null && TryVerifyFactorCode(factor, input.Code, dataProtection, now, out matchedStep);
    var recoveryHash = input.RecoveryCode is not null ? MfaAuthenticator.HashRecoveryCode(userId, input.RecoveryCode) : null;
    var recoveryExists = recoveryHash is not null && await database.MfaRecoveryCodes.AsNoTracking()
        .AnyAsync(x => x.UserId == userId && x.CodeHash == recoveryHash && x.ConsumedAt == null, cancellationToken);
    if (!codeValid && !recoveryExists) return Results.Unauthorized();

    await using (var transaction = await database.Database.BeginTransactionAsync(cancellationToken))
    {
        var proofConsumed = codeValid
            ? await ConsumeTotpStepAsync(database, factor, matchedStep, cancellationToken)
            : await ConsumeRecoveryCodeAsync(database, userId, recoveryHash!, now, cancellationToken);
        if (!proofConsumed)
        {
            await transaction.RollbackAsync(cancellationToken);
            return Results.Unauthorized();
        }
        var token = await CreateMfaChallengeAsync(database, userId, MfaPurposes.Change, factor.Version, configuration, cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        SetMfaChallengeCookie(context, mfaChallengeCookieName, token, configuration);
    }
    return Results.Ok(new { enrollmentRequired = true });
}).RequireAuthorization().RequireRateLimiting("auth");

contractRoutes.MapGet("/api/v1/session", async (ClaimsPrincipal principal, ModaIdentityDbContext database,
    UserManager<ModaUser> users, CancellationToken cancellationToken) =>
    Results.Ok(await BuildSessionAsync(principal, database, users, cancellationToken)));

contractRoutes.MapGet("/api/v1/auth/session", async (ClaimsPrincipal principal, ModaIdentityDbContext database,
    UserManager<ModaUser> users, CancellationToken cancellationToken) =>
    Results.Ok(await BuildSessionAsync(principal, database, users, cancellationToken)));

contractRoutes.MapPost("/api/v1/auth/logout", LogoutAsync);
contractRoutes.MapDelete("/api/v1/session", LogoutAsync);

contractRoutes.MapPost("/api/v1/auth/email/verify", async (
    VerifyEmail input,
    UserManager<ModaUser> users) =>
{
    if (string.IsNullOrWhiteSpace(input.UserId) || string.IsNullOrWhiteSpace(input.Token)) return Results.BadRequest();
    var user = await users.FindByIdAsync(input.UserId);
    if (user is null || user.EmailConfirmed) return Results.BadRequest();
    var result = await users.ConfirmEmailAsync(user, input.Token);
    return result.Succeeded ? Results.NoContent() : Results.BadRequest();
}).RequireRateLimiting("auth");

contractRoutes.MapPost("/api/v1/auth/email/resend", async (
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

contractRoutes.MapPost("/api/v1/auth/password/forgot", async (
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

contractRoutes.MapPost("/api/v1/auth/password/reset", async (
    ResetPassword input,
    UserManager<ModaUser> users,
    ModaIdentityDbContext database,
    CancellationToken cancellationToken) =>
{
    if (string.IsNullOrWhiteSpace(input.UserId) || string.IsNullOrWhiteSpace(input.Token) || string.IsNullOrWhiteSpace(input.NewPassword))
        return Results.BadRequest();
    var user = await users.FindByIdAsync(input.UserId);
    if (user is null || !user.EmailConfirmed) return Results.BadRequest();
    await using var transaction = await database.Database.BeginTransactionAsync(cancellationToken);
    var result = await users.ResetPasswordAsync(user, input.Token, input.NewPassword);
    if (!result.Succeeded) return Results.BadRequest();
    await RevokeUserSessionsAsync(database, input.UserId, "password-reset", cancellationToken);
    await InvalidateUserMfaChallengesAsync(database, input.UserId, DateTimeOffset.UtcNow, cancellationToken);
    await transaction.CommitAsync(cancellationToken);
    return Results.NoContent();
}).RequireRateLimiting("auth");

contractRoutes.MapGet("/api/v1/sellers", async (ModaIdentityDbContext database) =>
{
    var items = await database.Sellers.AsNoTracking()
        .Where(x => x.Status == SellerStatuses.Approved)
        .OrderBy(x => x.Name).ThenBy(x => x.Id)
        .Select(x => new PublicSeller(x.Id, x.Slug, x.Name, x.Description, x.City))
        .ToListAsync();
    return Results.Ok(new { items });
});

contractRoutes.MapGet("/api/v1/sellers/{slug}", async (string slug, ModaIdentityDbContext database) =>
{
    var seller = await database.Sellers.AsNoTracking()
        .Where(x => x.Status == SellerStatuses.Approved && x.Slug == slug)
        .Select(x => new PublicSeller(x.Id, x.Slug, x.Name, x.Description, x.City))
        .SingleOrDefaultAsync();
    return seller is null ? Results.NotFound() : Results.Ok(seller);
});

contractRoutes.MapGet("/api/v1/admin/seller-applications", async (
    string? status,
    int? limit,
    ClaimsPrincipal principal,
    HttpContext context,
    ModaIdentityDbContext database,
    CancellationToken cancellationToken) =>
{
    var actorId = principal.FindFirstValue(ClaimTypes.NameIdentifier)!;
    var pageSize = limit ?? 50;
    if (pageSize is < 1 or > 100) return Results.BadRequest();
    var grants = await CurrentAdminGrantsAsync(database, actorId, cancellationToken);
    var global = grants.Any(grant => AdminAuthorization.Matches(
        grant, AdminCapabilities.IdentitySellersRead, AdminScopes.Global, AdminScopes.GlobalId));
    var sellerIds = grants.Where(grant => grant.Capability == AdminCapabilities.IdentitySellersRead &&
            grant.ScopeType == AdminScopes.Seller && grant.RevokedAt is null)
        .Select(grant => grant.ScopeId).Distinct(StringComparer.Ordinal).ToArray();
    if (!global && sellerIds.Length == 0)
        return await DenyAdminAccessAsync(database, principal, context, AdminCapabilities.IdentitySellersRead,
            "seller-application-search", "*", AdminScopes.Global, AdminScopes.GlobalId, cancellationToken);

    var query = from application in database.SellerApplications.AsNoTracking()
                join seller in database.Sellers.AsNoTracking() on application.SellerId equals seller.Id
                join user in database.Users.AsNoTracking() on application.ApplicantUserId equals user.Id
                select new { application, seller, user };
    if (!global) query = query.Where(x => sellerIds.Contains(x.seller.Id));
    if (!string.IsNullOrWhiteSpace(status)) query = query.Where(x => x.seller.Status == status.Trim());
    var items = await query.OrderBy(x => x.application.SubmittedAt).ThenBy(x => x.application.Id).Take(pageSize)
        .Select(x => new SellerApplicationView(
            x.application.Id, x.seller.Id, x.user.Email!, x.user.DisplayName, x.seller.Name, x.seller.Slug,
            x.seller.Description, x.application.ContactPhone, x.seller.City, x.application.Status,
            x.seller.Status, x.application.SubmittedAt, x.application.BusinessName))
        .ToListAsync(cancellationToken);
    foreach (var item in items)
        database.AdminAuditEvents.Add(NewAdminAudit(actorId, AdminCapabilities.IdentitySellersRead, "application-read",
            "seller-application", item.Id.ToString("D"), AdminScopes.Seller, item.SellerId, null,
            "succeeded", CorrelationId(context)));
    if (items.Count == 0)
        database.AdminAuditEvents.Add(NewAdminAudit(actorId, AdminCapabilities.IdentitySellersRead, "application-search",
            "seller-application-search", status?.Trim() ?? "*", global ? AdminScopes.Global : AdminScopes.Seller,
            global ? AdminScopes.GlobalId : sellerIds[0], null, "succeeded", CorrelationId(context)));
    await database.SaveChangesAsync(cancellationToken);
    return Results.Ok(new { items });
}).RequireAuthorization(policy => policy.RequireRole(IdentityRoles.Admin));

contractRoutes.MapGet("/api/v1/admin/seller-applications/{applicationId:guid}", async (
    Guid applicationId,
    ClaimsPrincipal principal,
    HttpContext context,
    ModaIdentityDbContext database,
    CancellationToken cancellationToken) =>
{
    var item = await (from application in database.SellerApplications.AsNoTracking()
                      join seller in database.Sellers.AsNoTracking() on application.SellerId equals seller.Id
                      join user in database.Users.AsNoTracking() on application.ApplicantUserId equals user.Id
                      where application.Id == applicationId
                      select new SellerApplicationView(
                          application.Id, seller.Id, user.Email!, user.DisplayName, seller.Name, seller.Slug,
                          seller.Description, application.ContactPhone, seller.City, application.Status,
                          seller.Status, application.SubmittedAt, application.BusinessName))
        .SingleOrDefaultAsync(cancellationToken);
    if (item is null) return Results.NotFound();
    var actorId = principal.FindFirstValue(ClaimTypes.NameIdentifier)!;
    if (!await HasAdminGrantAsync(database, actorId, AdminCapabilities.IdentitySellersRead,
            AdminScopes.Seller, item.SellerId, cancellationToken))
        return await DenyAdminAccessAsync(database, principal, context, AdminCapabilities.IdentitySellersRead,
            "seller-application", item.Id.ToString("D"), AdminScopes.Seller, item.SellerId, cancellationToken);
    database.AdminAuditEvents.Add(NewAdminAudit(actorId, AdminCapabilities.IdentitySellersRead, "application-read",
        "seller-application", item.Id.ToString("D"), AdminScopes.Seller, item.SellerId, null,
        "succeeded", CorrelationId(context)));
    await database.SaveChangesAsync(cancellationToken);
    return Results.Ok(item);
}).RequireAuthorization(policy => policy.RequireRole(IdentityRoles.Admin));

contractRoutes.MapGet("/api/v1/admin/sellers/{sellerId}", async (
    string sellerId,
    ClaimsPrincipal principal,
    HttpContext context,
    ModaIdentityDbContext database,
    CancellationToken cancellationToken) =>
{
    var seller = await database.Sellers.AsNoTracking().SingleOrDefaultAsync(x => x.Id == sellerId, cancellationToken);
    if (seller is null) return Results.NotFound();
    var actorId = principal.FindFirstValue(ClaimTypes.NameIdentifier)!;
    if (!await HasAdminGrantAsync(database, actorId, AdminCapabilities.IdentitySellersRead,
            AdminScopes.Seller, sellerId, cancellationToken))
        return await DenyAdminAccessAsync(database, principal, context, AdminCapabilities.IdentitySellersRead,
            "seller", sellerId, AdminScopes.Seller, sellerId, cancellationToken);
    database.AdminAuditEvents.Add(NewAdminAudit(actorId, AdminCapabilities.IdentitySellersRead, "seller-read",
        "seller", sellerId, AdminScopes.Seller, sellerId, null, "succeeded", CorrelationId(context)));
    await database.SaveChangesAsync(cancellationToken);
    return Results.Ok(new AdminSellerView(seller.Id, seller.Slug, seller.Name, seller.Status,
        seller.SuspensionReason, seller.CreatedAt, seller.SuspendedAt));
}).RequireAuthorization(policy => policy.RequireRole(IdentityRoles.Admin));

contractRoutes.MapPost("/api/v1/admin/seller-applications/{applicationId:guid}/decisions", async (
    Guid applicationId,
    SellerDecision input,
    ClaimsPrincipal principal,
    HttpContext context,
    ModaIdentityDbContext database,
    UserManager<ModaUser> users,
    CancellationToken cancellationToken) =>
{
    var action = input.Decision?.Trim().ToLowerInvariant();
    if (action is not ("approve" or "reject") || string.IsNullOrWhiteSpace(input.Reason) || input.Reason.Trim().Length > 500)
        return Results.BadRequest();
    var actorId = principal.FindFirstValue(ClaimTypes.NameIdentifier)!;
    var sellerIdForAuthorization = await database.SellerApplications.AsNoTracking()
        .Where(x => x.Id == applicationId).Select(x => x.SellerId).SingleOrDefaultAsync(cancellationToken);
    if (sellerIdForAuthorization is null)
    {
        await using var missingTransaction = await database.Database.BeginTransactionAsync(cancellationToken);
        if (await LockAdminGrantAsync(database, actorId, AdminCapabilities.IdentitySellersDecide,
                AdminScopes.Global, AdminScopes.GlobalId, cancellationToken))
        {
            await RecordIdentityAdminFailureAsync(database, actorId, AdminCapabilities.IdentitySellersDecide,
                "application-decision", "seller-application", applicationId.ToString("D"), AdminScopes.Global,
                AdminScopes.GlobalId, input.Reason.Trim(), "not-found", CorrelationId(context), cancellationToken);
        }
        await missingTransaction.CommitAsync(cancellationToken);
        return Results.NotFound();
    }
    await using var transaction = await database.Database.BeginTransactionAsync(cancellationToken);
    if (!await LockAdminGrantAsync(database, actorId, AdminCapabilities.IdentitySellersDecide,
            AdminScopes.Seller, sellerIdForAuthorization, cancellationToken))
    {
        var denied = await DenyAdminAccessAsync(database, principal, context, AdminCapabilities.IdentitySellersDecide,
            "seller-application", applicationId.ToString("D"), AdminScopes.Seller, sellerIdForAuthorization, cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        return denied;
    }
    var application = await database.SellerApplications.FromSqlInterpolated(
        $"SELECT * FROM seller_applications WHERE \"Id\" = {applicationId} FOR UPDATE")
        .SingleOrDefaultAsync(cancellationToken);
    if (application is null)
    {
        await RecordIdentityAdminFailureAsync(database, actorId, AdminCapabilities.IdentitySellersDecide,
            "application-decision", "seller-application", applicationId.ToString("D"), AdminScopes.Seller,
            sellerIdForAuthorization, input.Reason.Trim(), "not-found", CorrelationId(context), cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        return Results.NotFound();
    }
    if (application.Status != SellerStatuses.Pending)
    {
        await RecordIdentityAdminFailureAsync(database, actorId, AdminCapabilities.IdentitySellersDecide,
            "application-decision", "seller-application", applicationId.ToString("D"), AdminScopes.Seller,
            sellerIdForAuthorization, input.Reason.Trim(), "conflict", CorrelationId(context), cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        return Results.Conflict();
    }
    var seller = await database.Sellers.FromSqlInterpolated(
        $"SELECT * FROM sellers WHERE \"Id\" = {application.SellerId} FOR UPDATE")
        .SingleOrDefaultAsync(cancellationToken);
    if (seller is null)
    {
        await RecordIdentityAdminFailureAsync(database, actorId, AdminCapabilities.IdentitySellersDecide,
            "application-decision", "seller-application", applicationId.ToString("D"), AdminScopes.Seller,
            sellerIdForAuthorization, input.Reason.Trim(), "not-found", CorrelationId(context), cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        return Results.NotFound();
    }
    if (seller.Status != SellerStatuses.Pending)
    {
        await RecordIdentityAdminFailureAsync(database, actorId, AdminCapabilities.IdentitySellersDecide,
            "application-decision", "seller-application", applicationId.ToString("D"), AdminScopes.Seller,
            sellerIdForAuthorization, input.Reason.Trim(), "conflict", CorrelationId(context), cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        return Results.Conflict();
    }
    var membership = await database.SellerMemberships.SingleOrDefaultAsync(
        x => x.SellerId == seller.Id && x.UserId == application.ApplicantUserId, cancellationToken);
    if (membership is null)
    {
        await RecordIdentityAdminFailureAsync(database, actorId, AdminCapabilities.IdentitySellersDecide,
            "application-decision", "seller-application", applicationId.ToString("D"), AdminScopes.Seller,
            sellerIdForAuthorization, input.Reason.Trim(), "conflict", CorrelationId(context), cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        return Results.Conflict();
    }
    var applicant = await users.FindByIdAsync(application.ApplicantUserId);
    if (applicant is null)
    {
        await RecordIdentityAdminFailureAsync(database, actorId, AdminCapabilities.IdentitySellersDecide,
            "application-decision", "seller-application", applicationId.ToString("D"), AdminScopes.Seller,
            sellerIdForAuthorization, input.Reason.Trim(), "conflict", CorrelationId(context), cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        return Results.Conflict();
    }
    var now = DateTimeOffset.UtcNow;
    application.Status = action == "approve" ? SellerStatuses.Approved : SellerStatuses.Rejected;
    application.ReviewedAt = now;
    application.ReviewedByUserId = actorId;
    application.DecisionReason = input.Reason.Trim();
    seller.Status = action == "approve" ? SellerStatuses.Approved : SellerStatuses.Rejected;
    membership.Status = action == "approve" ? SellerStatuses.MembershipActive : SellerStatuses.MembershipRemoved;
    AddSellerAuditRecords(database, seller.Id, actorId, AdminCapabilities.IdentitySellersDecide,
        action == "approve" ? "application-approved" : "application-rejected", application.DecisionReason,
        CorrelationId(context), now);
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

contractRoutes.MapPost("/api/v1/admin/sellers/{sellerId}/suspension", async (
    string sellerId,
    SellerReason input,
    ClaimsPrincipal principal,
    HttpContext context,
    ModaIdentityDbContext database,
    CancellationToken cancellationToken) =>
{
    if (string.IsNullOrWhiteSpace(sellerId) || sellerId.Length > 64) return Results.BadRequest();
    if (string.IsNullOrWhiteSpace(input.Reason) || input.Reason.Trim().Length > 500) return Results.BadRequest();
    var actorId = principal.FindFirstValue(ClaimTypes.NameIdentifier)!;
    await using var transaction = await database.Database.BeginTransactionAsync(cancellationToken);
    if (!await LockAdminGrantAsync(database, actorId, AdminCapabilities.IdentitySellersStatus,
            AdminScopes.Seller, sellerId, cancellationToken))
    {
        var denied = await DenyAdminAccessAsync(database, principal, context, AdminCapabilities.IdentitySellersStatus,
            "seller", sellerId, AdminScopes.Seller, sellerId, cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        return denied;
    }
    var seller = await database.Sellers.FromSqlInterpolated(
        $"SELECT * FROM sellers WHERE \"Id\" = {sellerId} FOR UPDATE")
        .SingleOrDefaultAsync(cancellationToken);
    if (seller is null)
    {
        await RecordIdentityAdminFailureAsync(database, actorId, AdminCapabilities.IdentitySellersStatus,
            "seller-suspension", "seller", sellerId, AdminScopes.Seller, sellerId, input.Reason.Trim(),
            "not-found", CorrelationId(context), cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        return Results.NotFound();
    }
    if (seller.Status != SellerStatuses.Approved)
    {
        await RecordIdentityAdminFailureAsync(database, actorId, AdminCapabilities.IdentitySellersStatus,
            "seller-suspension", "seller", sellerId, AdminScopes.Seller, sellerId, input.Reason.Trim(),
            "conflict", CorrelationId(context), cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        return Results.Conflict();
    }
    var now = DateTimeOffset.UtcNow;
    seller.Status = SellerStatuses.Suspended;
    seller.SuspensionReason = input.Reason.Trim();
    seller.SuspendedAt = now;
    var memberships = await database.SellerMemberships.Where(x => x.SellerId == sellerId && x.Status == SellerStatuses.MembershipActive).ToListAsync(cancellationToken);
    foreach (var membership in memberships) membership.Status = "Suspended";
    await RevokeSessionsForSellerAsync(database, sellerId, "seller-suspended", now, cancellationToken);
    AddSellerAuditRecords(database, sellerId, actorId, AdminCapabilities.IdentitySellersStatus,
        "seller-suspended", input.Reason.Trim(), CorrelationId(context), now);
    await database.SaveChangesAsync(cancellationToken);
    await transaction.CommitAsync(cancellationToken);
    return Results.NoContent();
}).RequireAuthorization(policy => policy.RequireRole(IdentityRoles.Admin));

contractRoutes.MapPost("/api/v1/admin/sellers/{sellerId}/reactivation", async (
    string sellerId,
    SellerReason input,
    ClaimsPrincipal principal,
    HttpContext context,
    ModaIdentityDbContext database,
    UserManager<ModaUser> users,
    CancellationToken cancellationToken) =>
{
    if (string.IsNullOrWhiteSpace(sellerId) || sellerId.Length > 64) return Results.BadRequest();
    if (string.IsNullOrWhiteSpace(input.Reason) || input.Reason.Trim().Length > 500) return Results.BadRequest();
    var actorId = principal.FindFirstValue(ClaimTypes.NameIdentifier)!;
    await using var transaction = await database.Database.BeginTransactionAsync(cancellationToken);
    if (!await LockAdminGrantAsync(database, actorId, AdminCapabilities.IdentitySellersStatus,
            AdminScopes.Seller, sellerId, cancellationToken))
    {
        var denied = await DenyAdminAccessAsync(database, principal, context, AdminCapabilities.IdentitySellersStatus,
            "seller", sellerId, AdminScopes.Seller, sellerId, cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        return denied;
    }
    var seller = await database.Sellers.FromSqlInterpolated(
        $"SELECT * FROM sellers WHERE \"Id\" = {sellerId} FOR UPDATE")
        .SingleOrDefaultAsync(cancellationToken);
    if (seller is null)
    {
        await RecordIdentityAdminFailureAsync(database, actorId, AdminCapabilities.IdentitySellersStatus,
            "seller-reactivation", "seller", sellerId, AdminScopes.Seller, sellerId, input.Reason.Trim(),
            "not-found", CorrelationId(context), cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        return Results.NotFound();
    }
    if (seller.Status != SellerStatuses.Suspended)
    {
        await RecordIdentityAdminFailureAsync(database, actorId, AdminCapabilities.IdentitySellersStatus,
            "seller-reactivation", "seller", sellerId, AdminScopes.Seller, sellerId, input.Reason.Trim(),
            "conflict", CorrelationId(context), cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        return Results.Conflict();
    }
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
    AddSellerAuditRecords(database, sellerId, actorId, AdminCapabilities.IdentitySellersStatus,
        "seller-reactivated", input.Reason.Trim(), CorrelationId(context), now);
    await database.SaveChangesAsync(cancellationToken);
    await transaction.CommitAsync(cancellationToken);
    return Results.NoContent();
}).RequireAuthorization(policy => policy.RequireRole(IdentityRoles.Admin));

contractRoutes.MapGet("/api/v1/admin/accounts/{targetUserId}/grants", async (
    string targetUserId,
    ClaimsPrincipal principal,
    HttpContext context,
    ModaIdentityDbContext database,
    UserManager<ModaUser> users,
    CancellationToken cancellationToken) =>
{
    if (string.IsNullOrWhiteSpace(targetUserId) || targetUserId.Length > 450) return Results.BadRequest();
    var actorId = principal.FindFirstValue(ClaimTypes.NameIdentifier)!;
    if (!await HasAdminGrantAsync(database, actorId, AdminCapabilities.IdentityGrantsManage,
            AdminScopes.Global, AdminScopes.GlobalId, cancellationToken))
        return await DenyAdminAccessAsync(database, principal, context, AdminCapabilities.IdentityGrantsManage,
            "account-grants", targetUserId, AdminScopes.Global, AdminScopes.GlobalId, cancellationToken);
    var target = await users.FindByIdAsync(targetUserId);
    if (target is null || !await users.IsInRoleAsync(target, IdentityRoles.Admin)) return Results.NotFound();
    var grants = await CurrentAdminGrantsAsync(database, targetUserId, cancellationToken);
    database.AdminAuditEvents.Add(NewAdminAudit(actorId, AdminCapabilities.IdentityGrantsManage, "grants-read",
        "account", targetUserId, AdminScopes.Global, AdminScopes.GlobalId, null, "succeeded", CorrelationId(context)));
    await database.SaveChangesAsync(cancellationToken);
    return Results.Ok(new { items = grants.OrderBy(x => x.Capability).ThenBy(x => x.ScopeType).ThenBy(x => x.ScopeId)
        .Select(x => new AdminGrantView(x.Id, x.Capability, x.ScopeType, x.ScopeId, x.Reason, x.GrantedByUserId, x.GrantedAt)) });
}).RequireAuthorization(policy => policy.RequireRole(IdentityRoles.Admin));

contractRoutes.MapPut("/api/v1/admin/accounts/{targetUserId}/grants", async (
    string targetUserId,
    AdminGrantUpdate input,
    ClaimsPrincipal principal,
    HttpContext context,
    ModaIdentityDbContext database,
    UserManager<ModaUser> users,
    CancellationToken cancellationToken) =>
{
    if (string.IsNullOrWhiteSpace(targetUserId) || targetUserId.Length > 450) return Results.BadRequest();
    var actorId = principal.FindFirstValue(ClaimTypes.NameIdentifier)!;
    if (!await HasAdminGrantAsync(database, actorId, AdminCapabilities.IdentityGrantsManage,
            AdminScopes.Global, AdminScopes.GlobalId, cancellationToken))
        return await DenyAdminAccessAsync(database, principal, context, AdminCapabilities.IdentityGrantsManage,
            "account-grants", targetUserId, AdminScopes.Global, AdminScopes.GlobalId, cancellationToken);
    if (string.Equals(actorId, targetUserId, StringComparison.Ordinal))
        return await DenyAdminAccessAsync(database, principal, context, AdminCapabilities.IdentityGrantsManage,
            "account-grants", targetUserId, AdminScopes.Global, AdminScopes.GlobalId, cancellationToken);
    if (input.Changes is not { Length: > 0 and <= 100 } changes) return Results.BadRequest();
    var normalized = new List<(string Capability, AdminScope Scope, bool Granted, string Reason)>();
    foreach (var change in changes)
    {
        if (!AdminAuthorization.TryValidate(change.Capability, change.ScopeType, change.ScopeId,
                out _, out var scope) || string.IsNullOrWhiteSpace(change.Reason) || change.Reason.Trim().Length > 500)
            return Results.BadRequest();
        normalized.Add((change.Capability!.Trim(), scope, change.Granted, change.Reason.Trim()));
    }
    if (normalized.Select(x => (x.Capability, x.Scope.Type, x.Scope.Id)).Distinct().Count() != normalized.Count)
        return Results.BadRequest();

    var target = await users.FindByIdAsync(targetUserId);
    if (target is null || !await users.IsInRoleAsync(target, IdentityRoles.Admin))
    {
        await RecordIdentityAdminFailureAsync(database, actorId, AdminCapabilities.IdentityGrantsManage,
            "grant-change-target", "account", targetUserId, AdminScopes.Global, AdminScopes.GlobalId,
            normalized[0].Reason, target is null ? "not-found" : "invalid-reference", CorrelationId(context), cancellationToken);
        return Results.NotFound();
    }
    foreach (var item in normalized)
    {
        if (item.Scope.Type == AdminScopes.Seller &&
            !await database.Sellers.AsNoTracking().AnyAsync(x => x.Id == item.Scope.Id, cancellationToken))
        {
            await RecordIdentityAdminFailureAsync(database, actorId, AdminCapabilities.IdentityGrantsManage,
                "grant-change-invalid-reference", "seller", item.Scope.Id, AdminScopes.Seller, item.Scope.Id,
                item.Reason, "invalid-reference", CorrelationId(context), cancellationToken);
            return Results.BadRequest();
        }
        if (item.Scope.Type == AdminScopes.Account && await users.FindByIdAsync(item.Scope.Id) is null)
        {
            await RecordIdentityAdminFailureAsync(database, actorId, AdminCapabilities.IdentityGrantsManage,
                "grant-change-invalid-reference", "account", item.Scope.Id, AdminScopes.Global, AdminScopes.GlobalId,
                item.Reason, "invalid-reference", CorrelationId(context), cancellationToken);
            return Results.BadRequest();
        }
    }

    try
    {
        await using var transaction = await database.Database.BeginTransactionAsync(IsolationLevel.Serializable, cancellationToken);
        await database.Database.ExecuteSqlRawAsync("LOCK TABLE admin_grants IN SHARE ROW EXCLUSIVE MODE", cancellationToken);
        var actorGrants = await CurrentAdminGrantsAsync(database, actorId, cancellationToken);
        foreach (var item in normalized)
            if (!AdminAuthorization.CanDelegate(actorGrants, actorId, targetUserId, item.Capability,
                    item.Scope.Type, item.Scope.Id))
            {
                database.AdminAuditEvents.Add(NewAdminAudit(actorId, item.Capability, "authorization-denied",
                    "account", targetUserId, item.Scope.Type, item.Scope.Id, null, "denied", CorrelationId(context)));
                await database.SaveChangesAsync(cancellationToken);
                await transaction.CommitAsync(cancellationToken);
                return Results.Forbid();
            }

        foreach (var item in normalized)
        {
            var grant = await database.AdminGrants.SingleOrDefaultAsync(x => x.UserId == targetUserId &&
                x.Capability == item.Capability && x.ScopeType == item.Scope.Type && x.ScopeId == item.Scope.Id &&
                x.RevokedAt == null, cancellationToken);
            var now = DateTimeOffset.UtcNow;
            if (item.Granted)
            {
                if (grant is not null)
                {
                    database.ChangeTracker.Clear();
                    database.AdminAuditEvents.Add(NewAdminAudit(actorId, AdminCapabilities.IdentityGrantsManage,
                        "grant-change-conflict", "account", targetUserId, AdminScopes.Global, AdminScopes.GlobalId,
                        item.Reason, "conflict", CorrelationId(context), now));
                    await database.SaveChangesAsync(cancellationToken);
                    await transaction.CommitAsync(cancellationToken);
                    return Results.Conflict();
                }
                database.AdminGrants.Add(new AdminGrant
                {
                    Id = Guid.NewGuid(), UserId = targetUserId, Capability = item.Capability,
                    ScopeType = item.Scope.Type, ScopeId = item.Scope.Id, GrantedByUserId = actorId,
                    Reason = item.Reason, GrantedAt = now
                });
            }
            else
            {
                if (grant is null)
                {
                    database.ChangeTracker.Clear();
                    database.AdminAuditEvents.Add(NewAdminAudit(actorId, AdminCapabilities.IdentityGrantsManage,
                        "grant-change-not-found", "account", targetUserId, AdminScopes.Global, AdminScopes.GlobalId,
                        item.Reason, "not-found", CorrelationId(context), now));
                    await database.SaveChangesAsync(cancellationToken);
                    await transaction.CommitAsync(cancellationToken);
                    return Results.NotFound();
                }
                grant.RevokedAt = now;
                grant.RevokedByUserId = actorId;
                grant.RevocationReason = item.Reason;
            }
            database.AdminAuditEvents.Add(NewAdminAudit(actorId, item.Capability,
                item.Granted ? "grant-added" : "grant-revoked", "account", targetUserId,
                item.Scope.Type, item.Scope.Id, item.Reason, "succeeded", CorrelationId(context), now));
        }

        var adminRoleId = await database.Roles.AsNoTracking().Where(role => role.Name == IdentityRoles.Admin)
            .Select(role => role.Id).SingleAsync(cancellationToken);
        var managerUserIds = await (from grant in database.AdminGrants.AsNoTracking()
                                    join role in database.UserRoles.AsNoTracking() on grant.UserId equals role.UserId
                                    where role.RoleId == adminRoleId && grant.Capability == AdminCapabilities.IdentityGrantsManage &&
                                        grant.ScopeType == AdminScopes.Global && grant.ScopeId == AdminScopes.GlobalId &&
                                        grant.RevokedAt == null && grant.GrantedAt <= DateTimeOffset.UtcNow
                                    select grant.UserId).Distinct().ToListAsync(cancellationToken);
        var effectiveManagers = managerUserIds.ToHashSet(StringComparer.Ordinal);
        foreach (var item in normalized.Where(x => x.Capability == AdminCapabilities.IdentityGrantsManage &&
                     x.Scope.Type == AdminScopes.Global && x.Scope.Id == AdminScopes.GlobalId))
        {
            if (item.Granted) effectiveManagers.Add(targetUserId);
            else effectiveManagers.Remove(targetUserId);
        }
        if (effectiveManagers.Count == 0)
        {
            database.ChangeTracker.Clear();
            database.AdminAuditEvents.Add(NewAdminAudit(actorId, AdminCapabilities.IdentityGrantsManage,
                "grant-change-conflict", "account", targetUserId, AdminScopes.Global, AdminScopes.GlobalId,
                normalized[0].Reason, "conflict", CorrelationId(context)));
            await database.SaveChangesAsync(cancellationToken);
            await transaction.CommitAsync(cancellationToken);
            return Results.Conflict();
        }
        await database.SaveChangesAsync(cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        return Results.NoContent();
    }
    catch (PostgresException exception) when (exception.SqlState is "23505" or "40001")
    {
        database.ChangeTracker.Clear();
        database.AdminAuditEvents.Add(NewAdminAudit(actorId, AdminCapabilities.IdentityGrantsManage,
            "grant-change-conflict", "account", targetUserId, AdminScopes.Global, AdminScopes.GlobalId,
            normalized[0].Reason, "conflict", CorrelationId(context)));
        await database.SaveChangesAsync(cancellationToken);
        return Results.Conflict();
    }
}).RequireAuthorization(policy => policy.RequireRole(IdentityRoles.Admin));

contractRoutes.MapPost("/api/v1/admin/accounts/{targetUserId}/mfa-recovery", async (
    string targetUserId,
    MfaRecoveryRequestInput input,
    ClaimsPrincipal principal,
    HttpContext context,
    ModaIdentityDbContext database,
    UserManager<ModaUser> users,
    IAccountEmailDelivery email,
    ILogger<Program> logger,
    CancellationToken cancellationToken) =>
{
    if (!supportMfaRecoveryEnabled)
        return Results.Problem(statusCode: StatusCodes.Status503ServiceUnavailable,
            title: "Support MFA recovery is disabled.");
    var actorId = principal.FindFirstValue(ClaimTypes.NameIdentifier)!;
    if (actorId == targetUserId)
    {
        database.AdminAuditEvents.Add(NewAdminAudit(actorId, AdminCapabilities.IdentityMfaRecover,
            "mfa-recovery-self-reset-denied", "account", targetUserId, AdminScopes.Account, targetUserId,
            null, "denied", CorrelationId(context)));
        await database.SaveChangesAsync(cancellationToken);
        return Results.Forbid();
    }

    if (string.IsNullOrWhiteSpace(targetUserId) || targetUserId.Length > 450 ||
        !TryNormalizeMfaRecoveryInput(input, out var requestInput))
        return Results.BadRequest();

    var now = DateTimeOffset.UtcNow;
    var challengeCode = CreateMfaRecoveryCode();
    var recoveryRequest = new MfaRecoveryRequest
    {
        Id = Guid.NewGuid(),
        TargetUserId = targetUserId,
        RequestedByAdminUserId = actorId,
        CaseReference = IdentityCaseReferenceRules.NormalizeMfaRecoveryReference(requestInput.CaseReference),
        Reason = requestInput.Reason,
        VerificationMethod = requestInput.VerificationMethod,
        VerificationReference = requestInput.VerificationReference,
        EmailChallengeHash = HashMfaChallengeToken(challengeCode),
        CreatedAt = now,
        ExpiresAt = now.AddMinutes(10)
    };

    await using var transaction = await database.Database.BeginTransactionAsync(IsolationLevel.Serializable, cancellationToken);
    if (!await LockAccountScopedMfaRecoveryGrantAsync(database, actorId, targetUserId, cancellationToken))
    {
        database.AdminAuditEvents.Add(NewAdminAudit(actorId, AdminCapabilities.IdentityMfaRecover,
            "authorization-denied", "account", targetUserId, AdminScopes.Account, targetUserId,
            null, "denied", CorrelationId(context)));
        await database.SaveChangesAsync(cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        return Results.Forbid();
    }

    await database.MfaRecoveryRequests
        .Where(x => x.TargetUserId == targetUserId && x.ConsumedAt == null && x.ExpiresAt <= now)
        .ExecuteUpdateAsync(setters => setters.SetProperty(x => x.ConsumedAt, now), cancellationToken);

    var target = await users.FindByIdAsync(targetUserId);
    if (target is null)
    {
        database.AdminAuditEvents.Add(NewAdminAudit(actorId, AdminCapabilities.IdentityMfaRecover,
            "mfa-recovery-challenge-rejected", "account", targetUserId, AdminScopes.Account, targetUserId,
            requestInput.Reason, "not-found", CorrelationId(context)));
        await database.SaveChangesAsync(cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        return Results.NotFound();
    }
    var targetRoles = await users.GetRolesAsync(target);
    if (!target.EmailConfirmed || string.IsNullOrWhiteSpace(target.Email) ||
        (!targetRoles.Contains(IdentityRoles.Admin) && !targetRoles.Contains(IdentityRoles.Seller)) ||
        !await database.MfaFactors.AsNoTracking().AnyAsync(x => x.UserId == targetUserId, cancellationToken))
    {
        database.AdminAuditEvents.Add(NewAdminAudit(actorId, AdminCapabilities.IdentityMfaRecover,
            "mfa-recovery-challenge-rejected", "account", targetUserId, AdminScopes.Account, targetUserId,
            requestInput.Reason, "conflict", CorrelationId(context)));
        await database.SaveChangesAsync(cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        return Results.Conflict();
    }

    if (await database.MfaRecoveryRequests.AnyAsync(x => x.TargetUserId == targetUserId && x.ConsumedAt == null, cancellationToken))
    {
        database.AdminAuditEvents.Add(NewAdminAudit(actorId, AdminCapabilities.IdentityMfaRecover,
            "mfa-recovery-challenge-conflict", "account", targetUserId, AdminScopes.Account, targetUserId,
            requestInput.Reason, "conflict", CorrelationId(context)));
        await database.SaveChangesAsync(cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        return Results.Conflict();
    }

    database.MfaRecoveryRequests.Add(recoveryRequest);
    try
    {
        await database.SaveChangesAsync(cancellationToken);
        await email.SendMfaRecoveryChallengeAsync(target.Email!, target.DisplayName,
            recoveryRequest.CaseReference, challengeCode, cancellationToken);
        database.AdminAuditEvents.Add(NewAdminAudit(actorId, AdminCapabilities.IdentityMfaRecover,
            "mfa-recovery-challenge-sent", "account", targetUserId, AdminScopes.Account, targetUserId,
            MfaRecoveryAuditReason(recoveryRequest), "succeeded", CorrelationId(context), now));
        await database.SaveChangesAsync(cancellationToken);
        await transaction.CommitAsync(cancellationToken);
    }
    catch (DbUpdateException exception) when (IsUniqueViolation(exception))
    {
        await transaction.RollbackAsync(CancellationToken.None);
        database.ChangeTracker.Clear();
        database.AdminAuditEvents.Add(NewAdminAudit(actorId, AdminCapabilities.IdentityMfaRecover,
            "mfa-recovery-challenge-conflict", "account", targetUserId,
            AdminScopes.Account, targetUserId, requestInput.Reason, "conflict", CorrelationId(context)));
        await database.SaveChangesAsync(CancellationToken.None);
        return Results.Conflict();
    }
    catch (Exception exception) when (exception is not OperationCanceledException)
    {
        await transaction.RollbackAsync(CancellationToken.None);
        database.ChangeTracker.Clear();
        logger.LogWarning("MFA recovery email delivery failed ({ExceptionType}).", exception.GetType().Name);
        database.AdminAuditEvents.Add(NewAdminAudit(actorId, AdminCapabilities.IdentityMfaRecover,
            "mfa-recovery-challenge-delivery-failed", "account", targetUserId,
            AdminScopes.Account, targetUserId, MfaRecoveryAuditReason(recoveryRequest),
            "failed", CorrelationId(context)));
        await database.SaveChangesAsync(CancellationToken.None);
        return Results.Problem("The recovery challenge could not be delivered.", statusCode: StatusCodes.Status503ServiceUnavailable);
    }

    return Results.Accepted(value: new { recoveryRequestId = recoveryRequest.Id, expiresAt = recoveryRequest.ExpiresAt });
}).RequireAuthorization(policy => policy.RequireRole(IdentityRoles.Admin)).RequireRateLimiting("auth");

contractRoutes.MapPost("/api/v1/admin/accounts/{targetUserId}/mfa-recovery/{recoveryRequestId:guid}/complete", async (
    string targetUserId,
    Guid recoveryRequestId,
    MfaRecoveryCompletionInput input,
    ClaimsPrincipal principal,
    HttpContext context,
    ModaIdentityDbContext database,
    UserManager<ModaUser> users,
    IAccountEmailDelivery email,
    ILogger<Program> logger,
    CancellationToken cancellationToken) =>
{
    if (!supportMfaRecoveryEnabled)
        return Results.Problem(statusCode: StatusCodes.Status503ServiceUnavailable,
            title: "Support MFA recovery is disabled.");
    var actorId = principal.FindFirstValue(ClaimTypes.NameIdentifier)!;
    var correlationId = CorrelationId(context);
    if (actorId == targetUserId)
    {
        database.AdminAuditEvents.Add(NewAdminAudit(actorId, AdminCapabilities.IdentityMfaRecover,
            "mfa-recovery-self-reset-denied", "account", targetUserId, AdminScopes.Account, targetUserId,
            null, "denied", correlationId));
        await database.SaveChangesAsync(cancellationToken);
        return Results.Forbid();
    }
    if (string.IsNullOrWhiteSpace(targetUserId) || targetUserId.Length > 450 ||
        input.Code is null || input.Code.Length is < 40 or > 64 ||
        !Regex.IsMatch(input.Code, @"\A[A-Za-z0-9_-]+\z", RegexOptions.CultureInvariant) ||
        !IsMfaRecoveryReference(input.CaseReference, 64))
        return Results.BadRequest();

    await using var transaction = await database.Database.BeginTransactionAsync(IsolationLevel.Serializable, cancellationToken);
    if (!await LockAccountScopedMfaRecoveryGrantAsync(database, actorId, targetUserId, cancellationToken))
    {
        database.AdminAuditEvents.Add(NewAdminAudit(actorId, AdminCapabilities.IdentityMfaRecover,
            "authorization-denied", "account", targetUserId, AdminScopes.Account, targetUserId,
            null, "denied", correlationId));
        await database.SaveChangesAsync(cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        return Results.Forbid();
    }

    var target = await users.FindByIdAsync(targetUserId);
    if (target is null)
    {
        database.AdminAuditEvents.Add(NewAdminAudit(actorId, AdminCapabilities.IdentityMfaRecover,
            "mfa-recovery-completion-denied", "account", targetUserId,
            AdminScopes.Account, targetUserId, null, "not-found", correlationId));
        await database.SaveChangesAsync(cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        return Results.NotFound();
    }
    var targetRoles = await users.GetRolesAsync(target);
    if (!target.EmailConfirmed || string.IsNullOrWhiteSpace(target.Email) ||
        (!targetRoles.Contains(IdentityRoles.Admin) && !targetRoles.Contains(IdentityRoles.Seller)))
    {
        database.AdminAuditEvents.Add(NewAdminAudit(actorId, AdminCapabilities.IdentityMfaRecover,
            "mfa-recovery-completion-denied", "account", targetUserId,
            AdminScopes.Account, targetUserId, null, "conflict", correlationId));
        await database.SaveChangesAsync(cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        return Results.Conflict();
    }

    var recoveryRequest = await database.MfaRecoveryRequests.FromSqlInterpolated($"""
        SELECT * FROM mfa_recovery_requests
        WHERE "Id" = {recoveryRequestId} AND "TargetUserId" = {targetUserId}
        FOR UPDATE
        """).SingleOrDefaultAsync(cancellationToken);
    if (recoveryRequest is null || recoveryRequest.ConsumedAt is not null ||
        recoveryRequest.ExpiresAt <= DateTimeOffset.UtcNow || recoveryRequest.Attempts >= MfaRecoveryPolicy.MaxAttempts ||
        recoveryRequest.RequestedByAdminUserId != actorId || recoveryRequest.CaseReference != input.CaseReference)
    {
        database.AdminAuditEvents.Add(NewAdminAudit(actorId, AdminCapabilities.IdentityMfaRecover,
            "mfa-recovery-completion-denied", "account", targetUserId, AdminScopes.Account, targetUserId,
            IdentityCaseReferenceRules.NormalizeMfaRecoveryReference(input.CaseReference),
            recoveryRequest is null ? "not-found" : "denied", correlationId));
        await database.SaveChangesAsync(cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        return Results.Unauthorized();
    }

    var expectedHash = Convert.FromHexString(recoveryRequest.EmailChallengeHash);
    var suppliedHash = Convert.FromHexString(HashMfaChallengeToken(input.Code));
    if (!CryptographicOperations.FixedTimeEquals(expectedHash, suppliedHash))
    {
        recoveryRequest.Attempts++;
        if (recoveryRequest.Attempts >= MfaRecoveryPolicy.MaxAttempts)
            recoveryRequest.ConsumedAt = DateTimeOffset.UtcNow;
        database.AdminAuditEvents.Add(NewAdminAudit(actorId, AdminCapabilities.IdentityMfaRecover,
            "mfa-recovery-completion-denied", "account", targetUserId, AdminScopes.Account, targetUserId,
            MfaRecoveryAuditReason(recoveryRequest), "denied", correlationId));
        await database.SaveChangesAsync(cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        return Results.Unauthorized();
    }

    var factorRemoved = await database.MfaFactors.Where(x => x.UserId == targetUserId).ExecuteDeleteAsync(cancellationToken);
    if (factorRemoved != 1)
    {
        database.AdminAuditEvents.Add(NewAdminAudit(actorId, AdminCapabilities.IdentityMfaRecover,
            "mfa-recovery-completion-conflict", "account", targetUserId, AdminScopes.Account, targetUserId,
            MfaRecoveryAuditReason(recoveryRequest), "conflict", correlationId));
        await database.SaveChangesAsync(cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        return Results.Conflict();
    }

    var now = DateTimeOffset.UtcNow;
    recoveryRequest.ConsumedAt = now;
    await database.MfaRecoveryCodes.Where(x => x.UserId == targetUserId).ExecuteDeleteAsync(cancellationToken);
    await InvalidateUserMfaChallengesAsync(database, targetUserId, now, cancellationToken);
    await RevokeUserSessionsAsync(database, targetUserId, "support-mfa-recovery", cancellationToken);
    var securityStampUpdated = await users.UpdateSecurityStampAsync(target);
    if (!securityStampUpdated.Succeeded)
    {
        await transaction.RollbackAsync(cancellationToken);
        database.ChangeTracker.Clear();
        database.AdminAuditEvents.Add(NewAdminAudit(actorId, AdminCapabilities.IdentityMfaRecover,
            "mfa-recovery-completion-failed", "account", targetUserId, AdminScopes.Account, targetUserId,
            MfaRecoveryAuditReason(recoveryRequest), "failed", correlationId));
        await database.SaveChangesAsync(cancellationToken);
        return Results.Problem("The account recovery could not be completed.", statusCode: StatusCodes.Status503ServiceUnavailable);
    }
    database.MfaAuditEvents.Add(new MfaAuditEvent
    {
        Id = Guid.NewGuid(),
        ActorUserId = actorId,
        TargetUserId = targetUserId,
        Action = "support-recovery-reset",
        Reason = MfaRecoveryAuditReason(recoveryRequest),
        CreatedAt = now
    });
    database.AdminAuditEvents.Add(NewAdminAudit(actorId, AdminCapabilities.IdentityMfaRecover,
        "mfa-recovery-completed", "account", targetUserId, AdminScopes.Account, targetUserId,
        MfaRecoveryAuditReason(recoveryRequest), "succeeded", correlationId, now));
    await database.SaveChangesAsync(cancellationToken);
    await transaction.CommitAsync(cancellationToken);

    try
    {
        await email.SendMfaRecoveryNoticeAsync(target.Email!, target.DisplayName,
            recoveryRequest.CaseReference, CancellationToken.None);
        database.AdminAuditEvents.Add(NewAdminAudit(actorId, AdminCapabilities.IdentityMfaRecover,
            "mfa-recovery-owner-notified", "account", targetUserId, AdminScopes.Account, targetUserId,
            IdentityCaseReferenceRules.NormalizeMfaRecoveryReference(recoveryRequest.CaseReference),
            "succeeded", correlationId));
        await database.SaveChangesAsync(CancellationToken.None);
        return Results.NoContent();
    }
    catch (Exception exception) when (exception is not OperationCanceledException)
    {
        logger.LogWarning("MFA recovery owner notification failed ({ExceptionType}).", exception.GetType().Name);
        database.AdminAuditEvents.Add(NewAdminAudit(actorId, AdminCapabilities.IdentityMfaRecover,
            "mfa-recovery-owner-notification-failed", "account", targetUserId,
            AdminScopes.Account, targetUserId,
            IdentityCaseReferenceRules.NormalizeMfaRecoveryReference(recoveryRequest.CaseReference),
            "failed", correlationId));
        await database.SaveChangesAsync(CancellationToken.None);
        return Results.Accepted(value: new { resetCompleted = true, ownerNotified = false });
    }
}).RequireAuthorization(policy => policy.RequireRole(IdentityRoles.Admin)).RequireRateLimiting("auth");

contractRoutes.MapGet("/api/v1/admin/audit-events", async (
    string? actorUserId,
    string? action,
    string? targetType,
    string? targetId,
    string? outcome,
    string? correlationId,
    DateTimeOffset? from,
    DateTimeOffset? until,
    string? cursor,
    int? limit,
    ClaimsPrincipal principal,
    HttpContext context,
    ModaIdentityDbContext database,
    CancellationToken cancellationToken) =>
{
    var actorId = principal.FindFirstValue(ClaimTypes.NameIdentifier)!;
    var pageSize = limit ?? 50;
    if (pageSize is < 1 or > 100 || (from is not null && from.Value.Offset != TimeSpan.Zero) ||
        (until is not null && until.Value.Offset != TimeSpan.Zero) || (from is not null && until is not null && from >= until))
        return Results.BadRequest();
    var grants = await CurrentAdminGrantsAsync(database, actorId, cancellationToken);
    var global = grants.Any(grant => AdminAuthorization.Matches(
        grant, AdminCapabilities.IdentityAuditRead, AdminScopes.Global, AdminScopes.GlobalId));
    var sellerIds = grants.Where(grant => grant.Capability == AdminCapabilities.IdentityAuditRead &&
            grant.ScopeType == AdminScopes.Seller && grant.RevokedAt is null)
        .Select(grant => grant.ScopeId).Distinct(StringComparer.Ordinal).ToArray();
    if (!global && sellerIds.Length == 0)
        return await DenyAdminAccessAsync(database, principal, context, AdminCapabilities.IdentityAuditRead,
            "audit-search", "*", AdminScopes.Global, AdminScopes.GlobalId, cancellationToken);

    if (actorUserId?.Length > 450 || action?.Length > 64 || targetType?.Length > 32 || targetId?.Length > 450 ||
        outcome is not (null or "success" or "succeeded" or "denied" or "conflict" or "not-found" or "invalid-reference") || correlationId?.Length > 128)
        return Results.BadRequest();
    var normalizedActorFilter = OptionalTrim(actorUserId);
    var normalizedAction = OptionalTrim(action);
    var normalizedTargetType = OptionalTrim(targetType);
    var normalizedTargetId = OptionalTrim(targetId);
    var normalizedOutcome = OptionalTrim(outcome);
    var normalizedCorrelationId = OptionalTrim(correlationId);
    var orderedSellerScopes = sellerIds.OrderBy(id => id, StringComparer.Ordinal).ToArray();
    var filterHash = AuditFilterHash("identity", actorId, global ? "global" : string.Join(',', orderedSellerScopes),
        normalizedActorFilter, normalizedAction, normalizedTargetType, normalizedTargetId, normalizedOutcome,
        normalizedCorrelationId, from?.ToUniversalTime().ToString("O", CultureInfo.InvariantCulture),
        until?.ToUniversalTime().ToString("O", CultureInfo.InvariantCulture), pageSize.ToString(CultureInfo.InvariantCulture));
    if (!TryDecodeIdentityAuditCursor(cursor, filterHash, out var before)) return Results.BadRequest();
    var query = database.AdminAuditEvents.AsNoTracking().AsQueryable();
    if (!global) query = query.Where(x => x.ScopeType == AdminScopes.Seller && sellerIds.Contains(x.ScopeId));
    if (normalizedActorFilter is not null) query = query.Where(x => x.ActorUserId == normalizedActorFilter);
    if (normalizedAction is not null) query = query.Where(x => x.Action == normalizedAction);
    if (normalizedTargetType is not null) query = query.Where(x => x.TargetType == normalizedTargetType);
    if (normalizedTargetId is not null) query = query.Where(x => x.TargetId == normalizedTargetId);
    if (normalizedOutcome is not null) query = query.Where(x => x.Outcome == normalizedOutcome);
    if (normalizedCorrelationId is not null) query = query.Where(x => x.CorrelationId == normalizedCorrelationId);
    if (from is not null) query = query.Where(x => x.CreatedAt >= from.Value);
    if (until is not null) query = query.Where(x => x.CreatedAt < until.Value);
    if (before is not null) query = query.Where(x => x.CreatedAt < before.CreatedAt ||
        (x.CreatedAt == before.CreatedAt && x.Id.CompareTo(before.Id) < 0));
    var events = await query.OrderByDescending(x => x.CreatedAt).ThenByDescending(x => x.Id)
        .Take(pageSize + 1).ToListAsync(cancellationToken);
    var hasMore = events.Count > pageSize;
    if (hasMore) events.RemoveAt(events.Count - 1);
    var nextCursor = hasMore && events.Count > 0
        ? EncodeIdentityAuditCursor(new AdminAuditCursor(events[^1].CreatedAt, events[^1].Id, filterHash))
        : null;
    if (global)
        database.AdminAuditEvents.Add(NewAdminAudit(actorId, AdminCapabilities.IdentityAuditRead, "audit-search",
            "audit-query", CorrelationId(context), AdminScopes.Global, AdminScopes.GlobalId, null,
            "succeeded", CorrelationId(context)));
    else
        foreach (var sellerScope in orderedSellerScopes)
            database.AdminAuditEvents.Add(NewAdminAudit(actorId, AdminCapabilities.IdentityAuditRead, "audit-search",
                "audit-query", CorrelationId(context), AdminScopes.Seller, sellerScope, null,
                "succeeded", CorrelationId(context)));
    await database.SaveChangesAsync(cancellationToken);
    return Results.Ok(new { service = "identity", items = events, nextCursor });
}).RequireAuthorization(policy => policy.RequireRole(IdentityRoles.Admin));

contractRoutes.MapPost("/internal/sessions/validate", async (
    HttpContext context,
    ClaimsPrincipal principal,
    ModaIdentityDbContext database,
    UserManager<ModaUser> users,
    CancellationToken cancellationToken) =>
{
    if (principal.Identity?.IsAuthenticated != true) return Results.Unauthorized();
    var dto = await BuildSessionAsync(principal, database, users, cancellationToken);
    return dto.Role is null ? Results.Unauthorized() : Results.Ok(dto);
});

contractRoutes.MapPost("/internal/sellers/active", async (SellerIdsInput input, ModaIdentityDbContext database) =>
{
    if (input.Ids is null || input.Ids.Length > 500 || input.Ids.Any(id => string.IsNullOrWhiteSpace(id) || id.Length > 64))
        return Results.BadRequest();
    var requestedIds = input.Ids.Distinct(StringComparer.Ordinal).ToArray();
    var activeIds = await database.Sellers.AsNoTracking()
        .Where(x => requestedIds.Contains(x.Id) && x.Status == SellerStatuses.Approved)
        .Select(x => x.Id).ToListAsync();
    return Results.Ok(new { ids = activeIds });
});

contractRoutes.MapCustomerAddressEndpoints();
static async Task RequireMigrationHistoryAsync(NpgsqlDataSource database, string historyTable)
{
    if (string.IsNullOrWhiteSpace(historyTable) ||
        historyTable.Any(character => !(char.IsAsciiLetterOrDigit(character) || character == '_')))
        throw new ArgumentException("The migration history table name must be a trusted SQL identifier.", nameof(historyTable));

    await using var connection = await database.OpenConnectionAsync();
    await using var existsCommand = new NpgsqlCommand("SELECT to_regclass($1) IS NOT NULL", connection);
    existsCommand.Parameters.AddWithValue(historyTable);
    if (await existsCommand.ExecuteScalarAsync() is not true)
        throw new InvalidOperationException($"Migration history table '{historyTable}' is missing. Run this service with --migrate before starting it in Staging or Production.");

    var appliedFiles = new HashSet<string>(StringComparer.Ordinal);
    await using (var historyCommand = new NpgsqlCommand($"SELECT file FROM {historyTable}", connection))
    await using (var reader = await historyCommand.ExecuteReaderAsync())
    {
        while (await reader.ReadAsync()) appliedFiles.Add(reader.GetString(0));
    }

    var migrationDirectory = Path.Combine(AppContext.BaseDirectory, "Migrations");
    var expectedFiles = Directory.GetFiles(migrationDirectory, "*.sql")
        .Select(path => Path.GetFileName(path)!)
        .OrderBy(file => file, StringComparer.Ordinal)
        .ToArray();
    if (expectedFiles.Length == 0)
        throw new InvalidOperationException($"No migration files were found in '{migrationDirectory}'.");

    var expectedFileSet = new HashSet<string>(expectedFiles, StringComparer.Ordinal);
    var missingFiles = expectedFiles.Where(file => !appliedFiles.Contains(file)).ToArray();
    var unexpectedFiles = appliedFiles.Where(file => !expectedFileSet.Contains(file))
        .OrderBy(file => file, StringComparer.Ordinal)
        .ToArray();
    if (missingFiles.Length > 0 || unexpectedFiles.Length > 0)
    {
        var differences = new List<string>();
        if (missingFiles.Length > 0)
            differences.Add($"Missing: {string.Join(", ", missingFiles)}");
        if (unexpectedFiles.Length > 0)
            differences.Add($"Unexpected: {string.Join(", ", unexpectedFiles)}");
        var guidance = unexpectedFiles.Length > 0
            ? "Review the database schema and migration history before starting this service in Staging or Production."
            : "Run this service with --migrate before starting it in Staging or Production.";
        throw new InvalidOperationException($"Database migration history does not exactly match the migration files shipped with this service. {string.Join(". ", differences)}. {guidance}");
    }
}

app.Run();

static async Task<string> CreateMfaChallengeAsync(
    ModaIdentityDbContext database,
    string userId,
    string purpose,
    int? factorVersion,
    IConfiguration configuration,
    CancellationToken cancellationToken)
{
    var token = Convert.ToBase64String(RandomNumberGenerator.GetBytes(32))
        .TrimEnd('=').Replace('+', '-').Replace('/', '_');
    var createdAt = DateTimeOffset.UtcNow;
    var challenge = new MfaChallenge
    {
        Id = Guid.NewGuid(),
        TokenHash = HashMfaChallengeToken(token),
        UserId = userId,
        Purpose = purpose,
        CreatedAt = createdAt,
        ExpiresAt = createdAt.AddMinutes(MfaChallengeLifetime(configuration)),
        FactorVersion = factorVersion
    };
    database.MfaChallenges.Add(challenge);
    await database.SaveChangesAsync(cancellationToken);
    return token;
}

static async Task<MfaChallenge?> FindMfaChallengeAsync(
    HttpContext context,
    ModaIdentityDbContext database,
    string cookieName,
    CancellationToken cancellationToken)
{
    var token = context.Request.Cookies[cookieName];
    if (string.IsNullOrWhiteSpace(token)) return null;
    var tokenHash = HashMfaChallengeToken(token);
    var challenge = await database.MfaChallenges
        .SingleOrDefaultAsync(x => x.TokenHash == tokenHash, cancellationToken);
    if (challenge is null || challenge.ConsumedAt is not null || challenge.ExpiresAt <= DateTimeOffset.UtcNow ||
        challenge.Attempts >= MfaPurposes.MaxAttempts)
    {
        ClearMfaChallengeCookie(context, cookieName);
        return null;
    }
    return challenge;
}

static async Task<bool> ConsumeMfaChallengeAsync(
    ModaIdentityDbContext database,
    MfaChallenge challenge,
    DateTimeOffset now,
    CancellationToken cancellationToken) =>
    await database.MfaChallenges
        .Where(x => x.Id == challenge.Id && x.TokenHash == challenge.TokenHash && x.ConsumedAt == null &&
            x.ExpiresAt > now && x.Attempts < MfaPurposes.MaxAttempts)
        .ExecuteUpdateAsync(setters => setters.SetProperty(x => x.ConsumedAt, now), cancellationToken) == 1;

static async Task<bool> RecordMfaChallengeFailureAsync(
    ModaIdentityDbContext database,
    MfaChallenge challenge,
    DateTimeOffset now,
    CancellationToken cancellationToken)
{
    var updated = await database.MfaChallenges
        .Where(x => x.Id == challenge.Id && x.TokenHash == challenge.TokenHash && x.ConsumedAt == null &&
            x.ExpiresAt > now && x.Attempts < MfaPurposes.MaxAttempts)
        .ExecuteUpdateAsync(setters => setters.SetProperty(x => x.Attempts, x => x.Attempts + 1), cancellationToken);
    if (updated != 1) return true;
    var attempts = await database.MfaChallenges.AsNoTracking()
        .Where(x => x.Id == challenge.Id)
        .Select(x => x.Attempts)
        .SingleOrDefaultAsync(cancellationToken);
    if (attempts < MfaPurposes.MaxAttempts) return false;
    await database.MfaChallenges.Where(x => x.Id == challenge.Id && x.ConsumedAt == null)
        .ExecuteUpdateAsync(setters => setters.SetProperty(x => x.ConsumedAt, now), cancellationToken);
    return true;
}

static async Task<bool> MfaFactorVersionMatchesAsync(
    ModaIdentityDbContext database,
    MfaChallenge challenge,
    CancellationToken cancellationToken)
{
    if (challenge.FactorVersion is null) return false;
    var version = await database.MfaFactors.AsNoTracking().Where(x => x.UserId == challenge.UserId)
        .Select(x => (int?)x.Version).SingleOrDefaultAsync(cancellationToken);
    return version == challenge.FactorVersion;
}

static Task<int> InvalidateUserMfaChallengesAsync(
    ModaIdentityDbContext database,
    string userId,
    DateTimeOffset now,
    CancellationToken cancellationToken) =>
    database.MfaChallenges.Where(x => x.UserId == userId && x.ConsumedAt == null)
        .ExecuteUpdateAsync(setters => setters.SetProperty(x => x.ConsumedAt, now), cancellationToken);

static async Task<bool> HasCurrentMfaAsync(
    ModaIdentityDbContext database,
    SessionTicket session,
    CancellationToken cancellationToken) =>
    session.MfaFactorVersion is not null &&
    await database.MfaFactors.AsNoTracking().AnyAsync(
        x => x.UserId == session.UserId && x.Version == session.MfaFactorVersion, cancellationToken);

static bool TryVerifyFactorCode(
    MfaFactor factor,
    string code,
    IDataProtectionProvider dataProtection,
    DateTimeOffset now,
    out long matchedStep)
{
    var secret = dataProtection.CreateProtector(MfaPurposes.SecretProtector).Unprotect(factor.ProtectedSecret);
    return MfaAuthenticator.TryVerify(secret, code, now, out matchedStep);
}

static bool IsOneMfaProofProvided(string? code, string? recoveryCode)
{
    if ((code is null) == (recoveryCode is null)) return false;
    if (code is not null) return code.Length == 6 && code.All(character => character is >= '0' and <= '9');
    return MfaAuthenticator.HasRecoveryCodeShape(recoveryCode);
}

static async Task<bool> ConsumeTotpStepAsync(
    ModaIdentityDbContext database,
    MfaFactor factor,
    long matchedStep,
    CancellationToken cancellationToken) =>
    await database.MfaFactors
        .Where(x => x.UserId == factor.UserId && x.Version == factor.Version &&
            x.ProtectedSecret == factor.ProtectedSecret && (x.LastUsedStep == null || x.LastUsedStep < matchedStep))
        .ExecuteUpdateAsync(setters => setters.SetProperty(x => x.LastUsedStep, (long?)matchedStep), cancellationToken) == 1;

static async Task<bool> ConsumeRecoveryCodeAsync(
    ModaIdentityDbContext database,
    string userId,
    string codeHash,
    DateTimeOffset now,
    CancellationToken cancellationToken) =>
    await database.MfaRecoveryCodes
        .Where(x => x.UserId == userId && x.CodeHash == codeHash && x.ConsumedAt == null)
        .ExecuteUpdateAsync(setters => setters.SetProperty(x => x.ConsumedAt, now), cancellationToken) == 1;

static string HashMfaChallengeToken(string token) =>
    Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(token)));

static string CreateMfaRecoveryCode() => Convert.ToBase64String(RandomNumberGenerator.GetBytes(32))
    .TrimEnd('=').Replace('+', '-').Replace('/', '_');

static bool IsMfaRecoveryReference(string? value, int maximumLength) =>
    IdentityCaseReferenceRules.IsMfaRecoveryReference(value, maximumLength);

static bool IsMfaVerificationReference(string? value, int maximumLength) =>
    IdentityCaseReferenceRules.IsMfaVerificationReference(value, maximumLength);

static bool TryNormalizeMfaRecoveryInput(MfaRecoveryRequestInput input, out NormalizedMfaRecoveryInput normalized)
{
    var caseReference = input.CaseReference?.Trim();
    var reason = input.Reason?.Trim();
    var verificationMethod = input.VerificationMethod?.Trim();
    var verificationReference = input.VerificationReference?.Trim();
    if (!IsMfaRecoveryReference(caseReference, 64) ||
        reason is null || reason.Length is < 8 or > 200 || reason.Contains('\r') || reason.Contains('\n') ||
        verificationMethod is null || !MfaRecoveryPolicy.VerificationMethods.Contains(verificationMethod) ||
        !IsMfaVerificationReference(verificationReference, 96))
    {
        normalized = default!;
        return false;
    }

    normalized = new NormalizedMfaRecoveryInput(caseReference!, reason, verificationMethod!, verificationReference!);
    return true;
}

static string MfaRecoveryAuditReason(MfaRecoveryRequest recoveryRequest) =>
    $"case={IdentityCaseReferenceRules.NormalizeMfaRecoveryReference(recoveryRequest.CaseReference)}; method={recoveryRequest.VerificationMethod}; " +
    $"verification={recoveryRequest.VerificationReference}; reason={recoveryRequest.Reason}";

static int MfaChallengeLifetime(IConfiguration configuration) =>
    int.TryParse(configuration["Mfa:ChallengeLifetimeMinutes"], out var configured)
        ? Math.Clamp(configured, 1, 10)
        : 5;

static void SetMfaChallengeCookie(HttpContext context, string cookieName, string token, IConfiguration configuration)
{
    var lifetime = TimeSpan.FromMinutes(MfaChallengeLifetime(configuration));
    var expires = DateTimeOffset.UtcNow.Add(lifetime);
    context.Response.Cookies.Append(cookieName, token, new CookieOptions
    {
        HttpOnly = true,
        Secure = SecureCookiesEnabled(context, configuration),
        SameSite = SameSiteMode.Strict,
        Path = "/api/v1/auth",
        IsEssential = true,
        MaxAge = lifetime,
        Expires = expires
    });
}

static void ClearMfaChallengeCookie(HttpContext context, string cookieName)
{
    var configuration = context.RequestServices.GetRequiredService<IConfiguration>();
    context.Response.Cookies.Delete(cookieName, new CookieOptions
    {
        HttpOnly = true,
        Secure = SecureCookiesEnabled(context, configuration),
        SameSite = SameSiteMode.Strict,
        Path = "/api/v1/auth",
        IsEssential = true
    });
}

static bool SecureCookiesEnabled(HttpContext context, IConfiguration configuration) =>
    bool.TryParse(configuration["Session:SecureCookie"], out var secure)
        ? secure
        : !context.RequestServices.GetRequiredService<IWebHostEnvironment>().IsDevelopment();

static async Task<IResult> CompletePasswordLoginAsync(
    ModaUser user,
    HttpContext context,
    UserManager<ModaUser> users,
    SignInManager<ModaUser> signIn,
    ModaIdentityDbContext database,
    IConfiguration configuration,
    CancellationToken cancellationToken = default)
{
    var roles = await users.GetRolesAsync(user);
    if (roles.Contains(IdentityRoles.Admin) || roles.Contains(IdentityRoles.Seller))
    {
        var factorEnabled = await database.MfaFactors.AsNoTracking().AnyAsync(x => x.UserId == user.Id, cancellationToken);
        var purpose = factorEnabled ? MfaPurposes.Login : MfaPurposes.Enrollment;
        var token = await CreateMfaChallengeAsync(database, user.Id, purpose, factorVersion: null, configuration, cancellationToken);
        SetMfaChallengeCookie(context, "moda.mfa", token, configuration);
        return Results.Json(new { mfaRequired = true, enrollmentRequired = !factorEnabled },
            statusCode: factorEnabled ? StatusCodes.Status202Accepted : StatusCodes.Status428PreconditionRequired);
    }

    var session = await CreateSessionAsync(user, context, users, signIn, database, cancellationToken: cancellationToken);
    return session is null ? Results.Forbid() : Results.Ok(session);
}

static async Task<IResult> LoginAsync(
    LoginRequest input,
    HttpContext context,
    UserManager<ModaUser> users,
    SignInManager<ModaUser> signIn,
    ModaIdentityDbContext database,
    IConfiguration configuration,
    CancellationToken cancellationToken)
{
    if (string.IsNullOrWhiteSpace(input.Email) || string.IsNullOrWhiteSpace(input.Password)) return Results.Unauthorized();
    var login = input.Email.Trim();
    var user = login.Contains('@') ? await users.FindByEmailAsync(login) : await users.FindByNameAsync(login);
    if (user is null || !user.EmailConfirmed) return Results.Unauthorized();
    var result = await signIn.CheckPasswordSignInAsync(user, input.Password, lockoutOnFailure: true);
    if (!result.Succeeded) return Results.Unauthorized();
    return await CompletePasswordLoginAsync(user, context, users, signIn, database, configuration, cancellationToken);
}

static async Task<SessionResponse?> CreateSessionAsync(
    ModaUser user,
    HttpContext context,
    UserManager<ModaUser> users,
    SignInManager<ModaUser> signIn,
    ModaIdentityDbContext database,
    bool mfaAuthenticated = false,
    CancellationToken cancellationToken = default)
{
    var roles = await users.GetRolesAsync(user);
    var role = roles.Contains(IdentityRoles.Admin) ? IdentityRoles.Admin
        : roles.Contains(IdentityRoles.Customer) ? IdentityRoles.Customer
        : roles.Contains(IdentityRoles.SellerApplicant) ? IdentityRoles.SellerApplicant
        : roles.Contains(IdentityRoles.SellerSuspended) ? IdentityRoles.SellerSuspended
        : roles.Contains(IdentityRoles.Seller) ? IdentityRoles.Seller
        : null;
    if (role is null || role == IdentityRoles.SellerSuspended) return null;

    var needsMfa = roles.Contains(IdentityRoles.Admin) || roles.Contains(IdentityRoles.Seller);
    MfaFactor? mfaFactor = null;
    if (needsMfa)
    {
        if (!mfaAuthenticated) return null;
        mfaFactor = await database.MfaFactors.AsNoTracking().SingleOrDefaultAsync(x => x.UserId == user.Id, cancellationToken);
        if (mfaFactor is null) return null;
    }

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
        ExpiresAt = now.AddMinutes(lifetimeMinutes),
        MfaFactorVersion = mfaFactor?.Version
    });
    await database.SaveChangesAsync(cancellationToken);

    var claims = new List<Claim> { new("moda:session_id", sessionId.ToString("D")) };
    if (seller is not null) claims.Add(new Claim("seller_id", seller.Id));
    await signIn.SignInWithClaimsAsync(user, isPersistent: false, claims);
    var adminGrants = role == IdentityRoles.Admin
        ? await CurrentAdminGrantClaimsAsync(database, user.Id, cancellationToken)
        : null;
    return new SessionResponse(
        seller?.Id ?? user.Id, user.Id,
        role == IdentityRoles.Seller ? seller!.Name : user.DisplayName,
        role, seller?.Id, seller?.Status, adminGrants);
}

static async Task<SessionResponse> BuildSessionAsync(
    ClaimsPrincipal principal,
    ModaIdentityDbContext database,
    UserManager<ModaUser> users,
    CancellationToken cancellationToken = default)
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
        if (active && !await HasCurrentMfaAsync(database, ticket, cancellationToken: default)) return SessionResponse.Visitor;
        return new SessionResponse(seller.Id, user.Id, active ? seller.Name : user.DisplayName, role, seller.Id, seller.Status);
    }

    var userRole = roles.Contains(IdentityRoles.Admin) ? IdentityRoles.Admin
        : roles.Contains(IdentityRoles.Customer) ? IdentityRoles.Customer
        : null;
    if (userRole == IdentityRoles.Admin && !await HasCurrentMfaAsync(database, ticket, cancellationToken: default))
        return SessionResponse.Visitor;
    if (userRole is null) return SessionResponse.Visitor;
    var adminGrants = userRole == IdentityRoles.Admin
        ? await CurrentAdminGrantClaimsAsync(database, user.Id, cancellationToken)
        : null;
    return new SessionResponse(user.Id, user.Id, user.DisplayName, userRole, null, null, adminGrants);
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
    var challengeToken = context.Request.Cookies["moda.mfa"];
    if (!string.IsNullOrWhiteSpace(challengeToken))
    {
        var challengeHash = HashMfaChallengeToken(challengeToken);
        await database.MfaChallenges.Where(x => x.TokenHash == challengeHash && x.ConsumedAt == null)
            .ExecuteUpdateAsync(setters => setters.SetProperty(x => x.ConsumedAt, DateTimeOffset.UtcNow));
    }
    ClearMfaChallengeCookie(context, "moda.mfa");
    await context.SignOutAsync(IdentityConstants.ApplicationScheme);
    return Results.NoContent();
}

static async Task SendConfirmationAsync(
    UserManager<ModaUser> users,
    IAccountEmailDelivery email,
    IConfiguration configuration,
    ModaUser user,
    CancellationToken cancellationToken,
    string? returnTo = null)
{
    var token = await users.GenerateEmailConfirmationTokenAsync(user);
    var link = BuildActionLink(configuration, "/verify-email", user.Id, token, returnTo);
    await email.SendConfirmationAsync(user.Email!, user.DisplayName, link, cancellationToken);
}

static string BuildActionLink(IConfiguration configuration, string path, string userId, string token, string? returnTo = null)
{
    var baseUrl = (configuration["Email:PublicBaseUrl"] ?? "http://localhost:5173").TrimEnd('/');
    var returnParameter = SafeProductReturnPath(returnTo) is { } safeReturn
        ? "#returnTo=" + Uri.EscapeDataString(safeReturn)
        : "";
    return $"{baseUrl}{path}?userId={Uri.EscapeDataString(userId)}&token={Uri.EscapeDataString(token)}{returnParameter}";
}

static string? SafeProductReturnPath(string? value)
{
    if (string.IsNullOrEmpty(value) || value.Length > 600 || !value.StartsWith("/products/", StringComparison.Ordinal) ||
        value.StartsWith("//", StringComparison.Ordinal) || value.Contains('\\') || value.Any(char.IsControl) ||
        value.Contains('%') || value.Contains(' ')) return null;
    var hashIndex = value.IndexOf('#');
    if (hashIndex != value.LastIndexOf('#')) return null;
    var pathAndQuery = hashIndex < 0 ? value : value[..hashIndex];
    var fragment = hashIndex < 0 ? "" : value[(hashIndex + 1)..];
    var queryIndex = pathAndQuery.IndexOf('?');
    if (queryIndex < 0 || queryIndex != pathAndQuery.LastIndexOf('?')) return null;
    var path = pathAndQuery[..queryIndex];
    var query = pathAndQuery[(queryIndex + 1)..];
    var slug = path["/products/".Length..];
    string? variantValue = null;
    string? campaignVariantValue = null;
    string? sellerValue = null;
    var queryParts = query.Split('&', StringSplitOptions.None);
    if (queryParts.Length is < 1 or > 3) return null;
    foreach (var part in queryParts)
    {
        if (part.StartsWith("variant=", StringComparison.Ordinal) && variantValue is null)
            variantValue = part["variant=".Length..];
        else if (part.StartsWith("campaignVariant=", StringComparison.Ordinal) && campaignVariantValue is null)
            campaignVariantValue = part["campaignVariant=".Length..];
        else if (part.StartsWith("seller=", StringComparison.Ordinal) && sellerValue is null)
            sellerValue = part["seller=".Length..];
        else return null;
    }
    if (slug.Length is 0 or > 120 || slug[0] == '-' || slug[^1] == '-' || slug.Contains("--", StringComparison.Ordinal) ||
        slug.Any(character => !(char.IsAsciiLetterOrDigit(character) || character == '-')) ||
        !Guid.TryParseExact(variantValue, "D", out var variantId) ||
        (sellerValue is not null && (sellerValue.Length is < 1 or > 128 ||
            !char.IsAsciiLetterOrDigit(sellerValue[0]) ||
            sellerValue.Any(character => !(char.IsAsciiLetterOrDigit(character) || character == '-')))) ||
        (campaignVariantValue is not null && !Guid.TryParseExact(campaignVariantValue, "D", out _))) return null;
    if (fragment.Length > 0 && (!fragment.StartsWith("campaign=", StringComparison.Ordinal) ||
        fragment["campaign=".Length..].Length != 43 ||
        fragment["campaign=".Length..].Any(character => !(char.IsAsciiLetterOrDigit(character) || character is '-' or '_')))) return null;
    if (campaignVariantValue is not null && fragment.Length == 0) return null;
    return "/products/" + slug + "?variant=" + variantId.ToString("D") +
        (sellerValue is not null ? "&seller=" + sellerValue : "") +
        (campaignVariantValue is not null ? "&campaignVariant=" + Guid.ParseExact(campaignVariantValue, "D").ToString("D") : "") +
        (fragment.Length > 0 ? "#campaign=" + fragment["campaign=".Length..] : "");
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

static async Task RevokeUserSessionsAsync(ModaIdentityDbContext database, string userId, string reason, CancellationToken cancellationToken = default)
{
    await database.SessionTickets.Where(x => x.UserId == userId && x.RevokedAt == null)
        .ExecuteUpdateAsync(setters => setters.SetProperty(x => x.RevokedAt, DateTimeOffset.UtcNow).SetProperty(x => x.RevocationReason, reason), cancellationToken);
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
            new DemoAccount("operator", "Limited Admin", IdentityRoles.Admin, null, null),
            new DemoAccount("deniz", "Atelier Deniz", IdentityRoles.Seller, "deniz", "atelier-deniz"),
            new DemoAccount("kiyi", "Kıyı Studio", IdentityRoles.Seller, "kiyi", "kiyi-studio"),
            new DemoAccount("adim", "Adım Workshop", IdentityRoles.Seller, "adim", "adim-workshop")
        };
        var developmentSecret = configuration["Mfa:DevelopmentSecret"];
        var developmentSecretProtector = string.IsNullOrWhiteSpace(developmentSecret)
            ? null
            : services.GetRequiredService<IDataProtectionProvider>().CreateProtector(MfaPurposes.SecretProtector);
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
            if (developmentSecretProtector is not null &&
                (fixture.Role == IdentityRoles.Admin || fixture.Role == IdentityRoles.Seller) &&
                !await database.MfaFactors.AnyAsync(x => x.UserId == user.Id))
            {
                database.MfaFactors.Add(new MfaFactor
                {
                    UserId = user.Id,
                    ProtectedSecret = developmentSecretProtector.Protect(developmentSecret!),
                    EnabledAt = DateTimeOffset.UtcNow,
                    Version = 1
                });
            }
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

    var bootstrapEmails = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
    if (environment.IsDevelopment()) bootstrapEmails.Add("admin@moda.local");
    if (!string.IsNullOrWhiteSpace(adminEmail) && !string.IsNullOrWhiteSpace(adminPassword))
        bootstrapEmails.Add(adminEmail.Trim());
    var configuredBootstrapEmails = configuration["AdminGrants:BootstrapEmails"];
    if (!string.IsNullOrWhiteSpace(configuredBootstrapEmails))
        foreach (var email in configuredBootstrapEmails.Split([',', ';', '\n'], StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries))
            bootstrapEmails.Add(email);
    foreach (var email in bootstrapEmails)
    {
        var bootstrapAdmin = await users.FindByEmailAsync(email);
        if (bootstrapAdmin is null || !await users.IsInRoleAsync(bootstrapAdmin, IdentityRoles.Admin))
            throw new InvalidOperationException($"Configured Admin grant bootstrap principal '{email}' must be an existing Admin account.");
        await ProvisionBootstrapAdminGrantsAsync(database, bootstrapAdmin.Id);
    }
}

static async Task ProvisionBootstrapAdminGrantsAsync(ModaIdentityDbContext database, string userId)
{
    await using var transaction = await database.Database.BeginTransactionAsync(IsolationLevel.Serializable);
    await database.Database.ExecuteSqlRawAsync("LOCK TABLE admin_bootstrap_markers IN SHARE ROW EXCLUSIVE MODE");
    var marker = await database.AdminBootstrapMarkers.SingleOrDefaultAsync(x => x.PrincipalUserId == userId);
    if (marker is not null)
    {
        await transaction.CommitAsync();
        return;
    }

    var now = DateTimeOffset.UtcNow;
    const string reason = "Environment-provisioned initial Admin authority.";
    foreach (var capability in AdminCapabilities.RegistryEntries.Where(x => x.AllowedScopeTypes.Contains(AdminScopes.Global)))
    {
        database.AdminGrants.Add(new AdminGrant
        {
            Id = Guid.NewGuid(), UserId = userId, Capability = capability.Name,
            ScopeType = AdminScopes.Global, ScopeId = AdminScopes.GlobalId,
            Reason = reason, GrantedAt = now
        });
        database.AdminAuditEvents.Add(NewAdminAudit(AdminAuthorization.BootstrapActor, capability.Name,
            "bootstrap-grant", "account", userId, AdminScopes.Global, AdminScopes.GlobalId,
            reason, "succeeded", Guid.NewGuid().ToString("N"), now));
    }
    database.AdminBootstrapMarkers.Add(new AdminBootstrapMarker
    {
        PrincipalUserId = userId, CapabilityVersion = "v1", CreatedAt = now
    });
    await database.SaveChangesAsync();
    await transaction.CommitAsync();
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

static string CorrelationId(HttpContext context) =>
    context.Items.TryGetValue("moda:correlation-id", out var value) && value is string id
        ? id
        : Guid.NewGuid().ToString("N");

static async Task<List<AdminGrant>> CurrentAdminGrantsAsync(
    ModaIdentityDbContext database,
    string userId,
    CancellationToken cancellationToken) =>
    await database.AdminGrants.AsNoTracking()
        .Where(grant => grant.UserId == userId && grant.RevokedAt == null && grant.GrantedAt <= DateTimeOffset.UtcNow)
        .OrderBy(grant => grant.Capability).ThenBy(grant => grant.ScopeType).ThenBy(grant => grant.ScopeId)
        .ToListAsync(cancellationToken);

static async Task<AdminGrantClaim[]> CurrentAdminGrantClaimsAsync(
    ModaIdentityDbContext database,
    string userId,
    CancellationToken cancellationToken) =>
    (await CurrentAdminGrantsAsync(database, userId, cancellationToken))
        .Select(grant => new AdminGrantClaim(grant.Capability, grant.ScopeType, grant.ScopeId)).ToArray();

static Task<bool> HasAdminGrantAsync(
    ModaIdentityDbContext database,
    string userId,
    string capability,
    string scopeType,
    string scopeId,
    CancellationToken cancellationToken)
{
    var now = DateTimeOffset.UtcNow;
    return database.AdminGrants.AsNoTracking().AnyAsync(grant => grant.UserId == userId &&
        grant.Capability == capability && grant.RevokedAt == null && grant.GrantedAt <= now &&
        ((grant.ScopeType == AdminScopes.Global && grant.ScopeId == AdminScopes.GlobalId) ||
         (grant.ScopeType == scopeType && grant.ScopeId == scopeId)), cancellationToken);
}

static async Task<bool> LockAdminGrantAsync(
    ModaIdentityDbContext database,
    string userId,
    string capability,
    string scopeType,
    string scopeId,
    CancellationToken cancellationToken)
{
    var now = DateTimeOffset.UtcNow;
    var grants = await database.AdminGrants.FromSqlInterpolated($"""
        SELECT * FROM admin_grants
        WHERE "UserId" = {userId} AND "Capability" = {capability}
            AND "RevokedAt" IS NULL AND "GrantedAt" <= {now}
            AND (("ScopeType" = {AdminScopes.Global} AND "ScopeId" = {AdminScopes.GlobalId})
                 OR ("ScopeType" = {scopeType} AND "ScopeId" = {scopeId}))
        FOR UPDATE
        """).ToListAsync(cancellationToken);
    return grants.Any(grant => AdminAuthorization.Matches(grant, capability, scopeType, scopeId, now));
}

static async Task<bool> LockAccountScopedMfaRecoveryGrantAsync(
    ModaIdentityDbContext database,
    string userId,
    string targetUserId,
    CancellationToken cancellationToken)
{
    var now = DateTimeOffset.UtcNow;
    var grants = await database.AdminGrants.FromSqlInterpolated($"""
        SELECT * FROM admin_grants
        WHERE "UserId" = {userId} AND "Capability" = {AdminCapabilities.IdentityMfaRecover}
            AND "ScopeType" = {AdminScopes.Account} AND "ScopeId" = {targetUserId}
            AND "RevokedAt" IS NULL AND "GrantedAt" <= {now}
        FOR UPDATE
        """).ToListAsync(cancellationToken);
    return grants.Any(grant => grant.Capability == AdminCapabilities.IdentityMfaRecover &&
        grant.ScopeType == AdminScopes.Account && grant.ScopeId == targetUserId &&
        grant.RevokedAt is null && grant.GrantedAt <= now);
}

static AdminAuditEvent NewAdminAudit(
    string? actorUserId,
    string permission,
    string action,
    string targetType,
    string targetId,
    string scopeType,
    string scopeId,
    string? reason,
    string outcome,
    string correlationId,
    DateTimeOffset? createdAt = null) => new()
{
    Id = Guid.NewGuid(),
    ActorUserId = actorUserId,
    Permission = permission,
    Action = action,
    TargetType = targetType,
    TargetId = targetId,
    ScopeType = scopeType,
    ScopeId = scopeId,
    Reason = reason,
    Outcome = outcome,
    CorrelationId = correlationId,
    CreatedAt = createdAt ?? DateTimeOffset.UtcNow
};

static async Task RecordIdentityAdminFailureAsync(
    ModaIdentityDbContext database,
    string actorUserId,
    string permission,
    string action,
    string targetType,
    string targetId,
    string scopeType,
    string scopeId,
    string reason,
    string outcome,
    string correlationId,
    CancellationToken cancellationToken)
{
    if (outcome is not ("conflict" or "not-found" or "invalid-reference"))
        throw new ArgumentOutOfRangeException(nameof(outcome));
    database.AdminAuditEvents.Add(NewAdminAudit(actorUserId, permission, action, targetType, targetId,
        scopeType, scopeId, reason, outcome, correlationId));
    await database.SaveChangesAsync(cancellationToken);
}

static async Task<IResult> DenyAdminAccessAsync(
    ModaIdentityDbContext database,
    ClaimsPrincipal principal,
    HttpContext context,
    string permission,
    string targetType,
    string targetId,
    string scopeType,
    string scopeId,
    CancellationToken cancellationToken)
{
    database.AdminAuditEvents.Add(NewAdminAudit(
        principal.FindFirstValue(ClaimTypes.NameIdentifier), permission, "authorization-denied",
        targetType, targetId, scopeType, scopeId, null, "denied", CorrelationId(context)));
    await database.SaveChangesAsync(cancellationToken);
    return Results.Forbid();
}

static void AddSellerAuditRecords(
    ModaIdentityDbContext database,
    string sellerId,
    string actorUserId,
    string permission,
    string action,
    string? reason,
    string correlationId,
    DateTimeOffset createdAt)
{
    database.SellerAuditEvents.Add(new SellerAuditEvent
    {
        Id = Guid.NewGuid(), SellerId = sellerId, ActorUserId = actorUserId, Action = action,
        Reason = reason, Permission = permission, TargetType = "seller", TargetId = sellerId,
        ScopeType = AdminScopes.Seller, ScopeId = sellerId, Outcome = "succeeded",
        CorrelationId = correlationId, CreatedAt = createdAt
    });
    database.AdminAuditEvents.Add(NewAdminAudit(actorUserId, permission, action, "seller", sellerId,
        AdminScopes.Seller, sellerId, reason, "succeeded", correlationId, createdAt));
}

static bool TryDecodeIdentityAuditCursor(string? value, string filterHash, out AdminAuditCursor? cursor)
{
    cursor = null;
    if (string.IsNullOrWhiteSpace(value)) return true;
    if (value.Length > 1024) return false;
    try
    {
        var base64 = value.Replace('-', '+').Replace('_', '/');
        base64 = base64.PadRight(base64.Length + (4 - base64.Length % 4) % 4, '=');
        cursor = JsonSerializer.Deserialize<AdminAuditCursor>(Convert.FromBase64String(base64));
        return cursor is not null && cursor.Id != Guid.Empty && cursor.CreatedAt.Offset == TimeSpan.Zero &&
            string.Equals(cursor.FilterHash, filterHash, StringComparison.Ordinal);
    }
    catch (Exception exception) when (exception is FormatException or JsonException)
    {
        cursor = null;
        return false;
    }
}

static string EncodeIdentityAuditCursor(AdminAuditCursor cursor) =>
    Convert.ToBase64String(JsonSerializer.SerializeToUtf8Bytes(cursor)).TrimEnd('=').Replace('+', '-').Replace('/', '_');

static string AuditFilterHash(params string?[] filters) =>
    Convert.ToHexString(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(filters)));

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

record CustomerRegistration(string? Email, string? Password, string? DisplayName, string? ReturnTo = null);
record SellerRegistration(string? Email, string? Password, string? DisplayName, string? BoutiqueName,
    string? Slug, string? Description, string? ContactPhone, string? City);
record LoginRequest(string? Email, string? Password);
record LegacyLogin(string? Account, string? Password);
record MfaEnrollmentConfirmation(string? Code);
record MfaChallengeResponse(string? Code, string? RecoveryCode);
record VerifyEmail(string? UserId, string? Token);
record EmailInput(string? Email);
record ResetPassword(string? UserId, string? Token, string? NewPassword);
record MfaRecoveryRequestInput(string? CaseReference, string? Reason, string? VerificationMethod, string? VerificationReference);
record MfaRecoveryCompletionInput(string? CaseReference, string? Code);
record NormalizedMfaRecoveryInput(string CaseReference, string Reason, string VerificationMethod, string VerificationReference);
record SellerDecision(string? Decision, string? Reason);
record SellerReason(string? Reason);
record AdminGrantChange(string? Capability, string? ScopeType, string? ScopeId, bool Granted, string? Reason);
record AdminGrantUpdate(AdminGrantChange[]? Changes);
record AdminGrantView(Guid Id, string Capability, string ScopeType, string ScopeId, string? Reason,
    string? GrantedByUserId, DateTimeOffset GrantedAt);
record AdminGrantClaim(string Capability, string ScopeType, string ScopeId);
record AdminAuditCursor(DateTimeOffset CreatedAt, Guid Id, string FilterHash);
record SellerIdsInput(string[]? Ids);
record SessionResponse(string? Id, string? SubjectId, string? Name, string? Role, string? SellerId,
    string? SellerStatus, AdminGrantClaim[]? AdminGrants = null)
{
    public static readonly SessionResponse Visitor = new(null, null, null, null, null, null, null);
}
record PublicSeller(string Id, string Slug, string Name, string? Description, string? City);
record AdminSellerView(string Id, string Slug, string Name, string Status, string? SuspensionReason,
    DateTimeOffset CreatedAt, DateTimeOffset? SuspendedAt);
record SellerApplicationView(Guid Id, string SellerId, string Email, string DisplayName, string BoutiqueName,
    string Slug, string? Description, string? ContactPhone, string? City, string ApplicationStatus, string Status,
    DateTimeOffset SubmittedAt, string? BusinessName);
record DemoAccount(string Alias, string DisplayName, string Role, string? SellerId, string? Slug);
