using System.Net;
using System.Security.Claims;
using System.Text.Encodings.Web;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authorization;
using Microsoft.Extensions.Options;

sealed class IdentityGateway(HttpClient client) : IActiveSellerDirectory
{
    public const string CookieName = "moda.session";

    public async Task<IdentitySession?> Validate(string cookie, string correlationId, CancellationToken cancellationToken)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, "internal/sessions/validate");
        request.Headers.Add("Cookie", $"{CookieName}={cookie}");
        request.Headers.TryAddWithoutValidation(RequestCorrelation.HeaderName, correlationId);
        using var response = await client.SendAsync(request, cancellationToken);
        if (response.StatusCode == HttpStatusCode.Unauthorized) return null;
        response.EnsureSuccessStatusCode();
        return await response.Content.ReadFromJsonAsync<IdentitySession>(cancellationToken);
    }

    public async Task<HashSet<string>> ActiveSellers(string[] ids, CancellationToken cancellationToken)
    {
        var active = new HashSet<string>(StringComparer.Ordinal);
        foreach (var batch in ids.Chunk(500))
        {
            using var response = await client.PostAsJsonAsync("internal/sellers/active", new SellerIds(batch), cancellationToken);
            response.EnsureSuccessStatusCode();
            var result = await response.Content.ReadFromJsonAsync<SellerIds>(cancellationToken);
            active.UnionWith(result!.Ids);
        }
        return active;
    }

    public async Task Relay(HttpContext context)
    {
        var incoming = context.Request;
        using var request = ServiceRelay.CreateRequest(context);
        if (incoming.Headers.TryGetValue("X-Moda-Request", out var requestHeader))
            request.Headers.TryAddWithoutValidation("X-Moda-Request", requestHeader.ToArray());
        foreach (var header in new[] { "X-Moda-Case-Reference", "X-Moda-Case-Reason" })
            if (incoming.Headers.TryGetValue(header, out var value))
                request.Headers.TryAddWithoutValidation(header, value.ToArray());
        RequestCorrelation.AddHeader(request, context);
        var clientAddress = IPAddress.TryParse(incoming.Headers["X-Forwarded-For"].ToString(), out var forwarded)
            ? forwarded : context.Connection.RemoteIpAddress;
        if (clientAddress is not null) request.Headers.Add("X-Moda-Client-IP", clientAddress.ToString());
        var cookies = new List<string>();
        if (incoming.Cookies.TryGetValue(CookieName, out var cookie))
            cookies.Add($"{CookieName}={cookie}");
        if (incoming.Cookies.TryGetValue("moda.mfa", out var challenge))
            cookies.Add($"moda.mfa={challenge}");
        if (cookies.Count > 0) request.Headers.Add("Cookie", string.Join("; ", cookies));
        await ServiceRelay.Send(client, request, context);
    }
}

record IdentitySession(string Id, string SubjectId, string Name, string Role, string? SellerId,
    IdentityAdminGrant[]? AdminGrants);
record IdentityAdminGrant(string Capability, string ScopeType, string ScopeId);
record SellerIds(string[] Ids);

sealed class IdentityAuthenticationHandler(
    IOptionsMonitor<AuthenticationSchemeOptions> options, ILoggerFactory logger, UrlEncoder encoder, IdentityGateway identity)
    : AuthenticationHandler<AuthenticationSchemeOptions>(options, logger, encoder)
{
    protected override async Task<AuthenticateResult> HandleAuthenticateAsync()
    {
        // Public account routes are authenticated by Identity itself.
        if (Context.GetEndpoint()?.Metadata.GetMetadata<IAuthorizeData>() is null ||
            !Request.Cookies.TryGetValue(IdentityGateway.CookieName, out var cookie))
            return AuthenticateResult.NoResult();

        var session = await identity.Validate(cookie, RequestCorrelation.Get(Context), Context.RequestAborted);
        if (session is null) return AuthenticateResult.NoResult();

        var claims = new List<Claim>
        {
            new(ClaimTypes.NameIdentifier, session.SubjectId),
            new(ClaimTypes.Name, session.Name),
            new(ClaimTypes.Role, session.Role),
        };
        if (session.SellerId is { } sellerId) claims.Add(new("moda:seller-id", sellerId));
        foreach (var grant in session.AdminGrants ?? [])
            claims.Add(new("moda:admin-grant", System.Text.Json.JsonSerializer.Serialize(grant)));
        var principal = new ClaimsPrincipal(new ClaimsIdentity(claims, Scheme.Name));
        return AuthenticateResult.Success(new AuthenticationTicket(principal, Scheme.Name));
    }
}
