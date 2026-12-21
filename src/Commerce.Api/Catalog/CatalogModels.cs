using System.Text.Json;
using System.Text.Json.Serialization;
using Commerce.Domain.Catalog;

namespace Commerce.Api.Catalog;

internal sealed record CategoryWrite(string? Name, string? Slug, bool? IsActive)
{
    public Dictionary<string, string[]> Validate()
    {
        var errors = CatalogFields.Validate(Name, IsActive);
        if (CatalogRules.NormalizeSlug(Slug) is null)
        {
            errors["slug"] = ["Use 1 to 64 ASCII letters, digits, or hyphens and start and end with a letter or digit."];
        }

        return errors;
    }
}

internal sealed record ProductWrite(Guid? CategoryId, string? Name, string? Description, JsonElement? Attributes, bool? IsActive)
{
    public Dictionary<string, string[]> Validate()
    {
        var errors = CatalogFields.Validate(Name, IsActive, Attributes);
        if (CategoryId is null || CategoryId == Guid.Empty) errors["categoryId"] = ["Select a category."];
        if (!CatalogRules.IsDescriptionValid(Description)) errors["description"] = ["Enter a description of 1 to 2000 characters."];
        return errors;
    }
}

internal sealed record VariantWrite(string? Sku, string? Name, decimal? Price, JsonElement? Attributes, bool? IsActive)
{
    public Dictionary<string, string[]> Validate()
    {
        var errors = CatalogFields.Validate(Name, IsActive, Attributes);
        if (CatalogRules.NormalizeSku(Sku) is null)
        {
            errors["sku"] = ["Use 1 to 64 ASCII letters, digits, dots, underscores, or hyphens. Start with a letter or digit."];
        }

        if (Price is not { } price || !CatalogRules.IsPriceValid(price))
        {
            errors["price"] = ["Enter USD 0.01 to 9999999999.99 with at most two decimal places."];
        }

        return errors;
    }
}

internal static class CatalogFields
{
    public static Dictionary<string, string[]> Validate(string? name, bool? active, JsonElement? attributes = null)
    {
        var errors = new Dictionary<string, string[]>();
        if (!CatalogRules.IsNameValid(name)) errors["name"] = ["Enter a name of 1 to 160 characters."];
        if (active is null) errors["isActive"] = ["Specify whether the resource is active."];
        if (attributes is { } json && !CatalogRules.AreAttributesValid(json))
        {
            errors["attributes"] = ["Use a JSON object of up to 4 KiB with at most 16 lowercase keys and scalar values."];
        }

        return errors;
    }
}

internal sealed record CategoryResponse(Guid Id, string Name, string Slug, bool IsActive,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] Guid? Version);

internal sealed record ProductResponse(Guid Id, Guid CategoryId, string Name, string Description, JsonElement Attributes,
    bool IsActive, DateTimeOffset CreatedAt, VariantResponse[] Variants,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] Guid? Version, ImageResponse[]? Images = null);

internal sealed record VariantResponse(Guid Id, string Sku, string Name, decimal Price, JsonElement Attributes,
    bool IsActive, [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] Guid? Version);
