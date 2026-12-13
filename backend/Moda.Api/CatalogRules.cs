using System.Text.RegularExpressions;

static class CatalogRules
{
    public static bool CanPublish(PublishProduct product)
    {
        if (product.Slug is not { Length: > 0 and <= 120 } ||
            !Regex.IsMatch(product.Slug, @"\A[a-z0-9]+(?:-[a-z0-9]+)*\z"))
            return false;
        if (product.Translations is { Count: > 2 } ||
            product.Translations?.Any(pair => pair.Key is not ("tr" or "en") || !IsValidText(pair.Value)) == true)
            return false;
        var hasLegacyText = IsValidText(product.Name, 150) && IsValidText(product.Category, 80);
        if ((product.Translations is null || product.Translations.Count == 0) && !hasLegacyText)
            return false;
        if (product.Sizes is not { Length: > 0 and <= 50 } ||
            product.Sizes.Any(size => string.IsNullOrWhiteSpace(size) || size.Length > 80))
            return false;
        return product.Sizes.Select(size => size.Trim()).Distinct(StringComparer.OrdinalIgnoreCase).Count() == product.Sizes.Length &&
            ValidImages(product.Images ?? []);
    }

    public static bool CanSaveDraft(ProductDraftInput product) =>
        IsValidSlug(product.Slug) && HasBothTranslations(product.Translations) &&
        product.Variants is { Length: > 0 and <= 50 } && product.Variants.Any(variant => variant.Active) &&
        product.Variants.All(variant => !string.IsNullOrWhiteSpace(variant.Label) && variant.Label.Trim().Length <= 80) &&
        product.Variants.All(variant => ValidMeasurements(variant.Measurements ?? [])) &&
        product.Variants.Where(variant => variant.Active).Select(variant => variant.Label!.Trim())
            .Distinct(StringComparer.OrdinalIgnoreCase).Count() == product.Variants.Count(variant => variant.Active) &&
        ValidImages(product.Images ?? []);

    public static bool CanUpdateTranslations(UpdateProductTranslations product) =>
        product.Translations is { Count: > 0 and <= 2 } &&
        product.Translations.All(pair => (pair.Key is "tr" or "en") && IsValidText(pair.Value));

    public static bool IsValidReason(string? reason) =>
        reason is { Length: > 0 and <= 500 } && !string.IsNullOrWhiteSpace(reason) && reason == reason.Trim();

    public static bool TryNormalizeLanguage(string? language, out string normalized)
    {
        normalized = string.IsNullOrWhiteSpace(language) ? "tr" : language.Trim().ToLowerInvariant();
        return normalized is "tr" or "en";
    }

    public static ProductText FallbackText(PublishProduct product)
    {
        var fallback = product.Translations?.GetValueOrDefault("tr") ??
            product.Translations?.GetValueOrDefault("en");
        return new((fallback?.Name ?? product.Name)!.Trim(), (fallback?.Category ?? product.Category)!.Trim(),
            Clean(fallback?.Color), Clean(fallback?.Material), Clean(fallback?.Description), Clean(fallback?.MeasurementMethod));
    }

    private static bool IsValidText(ProductTextInput? text) =>
        text is not null && IsValidText(text.Name, 150) && IsValidText(text.Category, 80) &&
        IsValidOptionalText(text.Color, 80) && IsValidOptionalText(text.Material, 300) &&
        IsValidOptionalText(text.Description, 3000) && IsValidOptionalText(text.MeasurementMethod, 1500);

    public static bool ValidImages(ProductImageInput[] images) =>
        images.Length <= 12 &&
        images.All(image => IsSafeImageUrl(image.Url) && IsValidText(image.AltText, 300) && image.SortOrder >= 0) &&
        images.Select(image => image.SortOrder).Distinct().Count() == images.Length;

    private static bool HasBothTranslations(Dictionary<string, ProductTextInput?>? translations) =>
        translations is { Count: 2 } && translations.Keys.All(key => key is "tr" or "en") &&
        translations.TryGetValue("tr", out var turkish) && IsValidText(turkish) &&
        translations.TryGetValue("en", out var english) && IsValidText(english);

    private static bool IsValidSlug(string? slug) =>
        slug is { Length: > 0 and <= 120 } && Regex.IsMatch(slug, @"\A[a-z0-9]+(?:-[a-z0-9]+)*\z");

    private static bool IsSafeImageUrl(string? value)
    {
        if (string.IsNullOrWhiteSpace(value) || value.Length > 2048 || value.Contains('\\')) return false;
        if (value.StartsWith('/'))
            return value.StartsWith("/catalog/", StringComparison.Ordinal) && !value.StartsWith("//", StringComparison.Ordinal) &&
                !value.Split('/').Any(part => part is "." or "..");
        return Uri.TryCreate(value, UriKind.Absolute, out var uri) && uri.Scheme == Uri.UriSchemeHttps &&
            !string.IsNullOrWhiteSpace(uri.Host) && string.IsNullOrEmpty(uri.UserInfo);
    }

    private static bool IsValidText(string? value, int maxLength) =>
        !string.IsNullOrWhiteSpace(value) && value.Trim().Length <= maxLength;

    private static bool IsValidOptionalText(string? value, int maxLength) =>
        value is null || value.Length <= maxLength;

    private static string? Clean(string? value) =>
        string.IsNullOrWhiteSpace(value) ? null : value.Trim();

    private static bool ValidMeasurements(ProductMeasurementInput[] measurements) =>
        measurements.Length <= 20 &&
        measurements.All(measurement =>
            measurement is not null && measurement.Key is { Length: > 0 and <= 40 } &&
            Regex.IsMatch(measurement.Key, @"\A[a-z][a-z0-9_-]*\z") &&
            IsValidText(measurement.LabelTr, 80) && IsValidText(measurement.LabelEn, 80) &&
            measurement.Value > 0 && measurement.Value <= 1000 && decimal.Round(measurement.Value, 2) == measurement.Value &&
            measurement.Unit == "cm") &&
        measurements.Select(measurement => measurement.Key).Distinct(StringComparer.Ordinal).Count() == measurements.Length;
}
