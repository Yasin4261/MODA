static class RequestCorrelation
{
    public const string HeaderName = "X-Correlation-ID";
    public const string ItemKey = "moda:correlation-id";

    public static string Get(HttpContext context)
    {
        if (context.Items.TryGetValue(ItemKey, out var value) && value is string id) return id;
        id = Guid.NewGuid().ToString("N");
        context.Items[ItemKey] = id;
        return id;
    }

    public static void AddHeader(HttpRequestMessage request, HttpContext context)
    {
        request.Headers.Remove(HeaderName);
        request.Headers.TryAddWithoutValidation(HeaderName, Get(context));
    }
}
