using System.Text;
using System.Text.Json;

namespace Commerce.Domain.Catalog;

public static class CatalogRules
{
    public static JsonElement EmptyAttributes { get; } = JsonSerializer.SerializeToElement(new object());

    public static bool IsNameValid(string? name) => IsRequiredText(name, 160);

    public static bool IsDescriptionValid(string? description) => IsRequiredText(description, 2000);

    public static string? NormalizeSlug(string? slug)
    {
        var value = slug?.Trim();
        return value is { Length: >= 1 and <= 64 } && char.IsAsciiLetterOrDigit(value[0])
            && char.IsAsciiLetterOrDigit(value[^1]) && value.All(character => char.IsAsciiLetterOrDigit(character) || character == '-')
            ? value.ToLowerInvariant() : null;
    }

    public static string? NormalizeSku(string? sku)
    {
        var value = sku?.Trim();
        return value is { Length: >= 1 and <= 64 } && char.IsAsciiLetterOrDigit(value[0])
            && value.All(character => char.IsAsciiLetterOrDigit(character) || character is '.' or '_' or '-')
            ? value.ToUpperInvariant() : null;
    }

    public static bool IsPriceValid(decimal price) => price is >= 0.01m and <= 9_999_999_999.99m
        && decimal.Round(price, 2) == price;

    public static bool AreAttributesValid(JsonElement attributes)
    {
        if (attributes.ValueKind != JsonValueKind.Object || Encoding.UTF8.GetByteCount(attributes.GetRawText()) > 4096)
        {
            return false;
        }

        try
        {
            var keys = new HashSet<string>(StringComparer.Ordinal);
            foreach (var property in attributes.EnumerateObject())
            {
                var key = property.Name;
                if (key.Length is < 1 or > 32 || !char.IsAsciiLetterLower(key[0])
                    || key.Any(character => !char.IsAsciiLetterLower(character) && !char.IsAsciiDigit(character) && character != '_')
                    || !keys.Add(key) || keys.Count > 16 || !IsAttributeValueValid(property.Value))
                {
                    return false;
                }
            }

            return true;
        }
        catch (InvalidOperationException)
        {
            // JsonElement can parse a document before discovering an invalid Unicode escape during string decoding.
            return false;
        }
    }

    private static bool IsRequiredText(string? input, int maxLength) =>
        input?.Trim() is { Length: > 0 } value && value.Length <= maxLength && !value.Contains('\0');

    private static bool IsAttributeValueValid(JsonElement value) => value.ValueKind switch
    {
        JsonValueKind.String => value.GetString() is { Length: >= 1 and <= 128 } text
            && !string.IsNullOrWhiteSpace(text) && !text.Contains('\0'),
        JsonValueKind.Number => value.TryGetDecimal(out _),
        JsonValueKind.True or JsonValueKind.False => true,
        _ => false
    };
}
