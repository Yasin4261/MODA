using Microsoft.AspNetCore.Http.Features;

static class ServiceRelay
{
    public static HttpRequestMessage CreateRequest(HttpContext context)
    {
        var incoming = context.Request;
        var request = new HttpRequestMessage(new HttpMethod(incoming.Method), (incoming.Path + incoming.QueryString).ToString());
        if (context.Features.Get<IHttpRequestBodyDetectionFeature>()?.CanHaveBody == true)
        {
            request.Content = new StreamContent(incoming.Body);
            if (incoming.ContentType is { } contentType)
                request.Content.Headers.TryAddWithoutValidation("Content-Type", contentType);
        }
        return request;
    }

    public static async Task Send(HttpClient client, HttpRequestMessage request, HttpContext context)
    {
        using var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, context.RequestAborted);
        context.Response.StatusCode = (int)response.StatusCode;
        context.Response.ContentType = response.Content.Headers.ContentType?.ToString();
        context.Response.Headers.CacheControl = "no-store";
        if (response.Headers.TryGetValues("Set-Cookie", out var cookies))
            foreach (var value in cookies) context.Response.Headers.Append("Set-Cookie", value);
        if (response.Headers.Location is { } location) context.Response.Headers.Location = location.ToString();
        if (response.Headers.RetryAfter is { } retryAfter) context.Response.Headers.RetryAfter = retryAfter.ToString();
        if (context.Response.StatusCode is not (204 or 304))
            await response.Content.CopyToAsync(context.Response.Body, context.RequestAborted);
    }
}
