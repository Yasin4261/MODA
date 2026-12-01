using System.Text.RegularExpressions;

static class CatalogRules
{
    public static bool CanPublish(PublishProduct product)
    {
        if (product.Slug is not { Length: > 0 and <= 120 } ||
            !Regex.IsMatch(product.Slug, @"\A[a-z0-9]+(?:-[a-z0-9]+)*\z"))
            return false;
        if (string.IsNullOrWhiteSpace(product.Name) || product.Name.Length > 150 ||
            string.IsNullOrWhiteSpace(product.Category) || product.Category.Length > 80)
            return false;
        if (product.Sizes is not { Length: > 0 and <= 50 } ||
            product.Sizes.Any(size => string.IsNullOrWhiteSpace(size) || size.Length > 80))
            return false;
        return product.Sizes.Select(size => size.Trim()).Distinct(StringComparer.OrdinalIgnoreCase).Count() == product.Sizes.Length;
    }
}
