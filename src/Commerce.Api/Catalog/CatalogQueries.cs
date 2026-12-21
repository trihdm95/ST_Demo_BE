using System.Data;
using System.Text.Json;
using System.Text.Json.Serialization;
using Commerce.Application.Catalog;
using Commerce.Infrastructure;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;

namespace Commerce.Api.Catalog;

internal static class CatalogQueries
{
    public static Task<IResult> PublicList([AsParameters] ProductFilters filters, [FromHeader(Name = "If-None-Match")] string? ifNoneMatch,
        CommerceDbContext database, IConfiguration configuration, HttpContext context, CancellationToken cancellationToken) =>
        List(filters, false, null, ifNoneMatch, database, configuration, context, cancellationToken);

    public static Task<IResult> AdminList([AsParameters] ProductFilters filters, bool? isActive, CommerceDbContext database,
        IConfiguration configuration, HttpContext context, CancellationToken cancellationToken) =>
        List(filters, true, isActive, null, database, configuration, context, cancellationToken);

    internal static CatalogPage? Page(int? number, int? size, IConfiguration configuration) =>
        CatalogPage.Create(number, size, configuration.GetValue("Catalog:MaxPageSize", 100));

    internal static IResult InvalidPage(IConfiguration configuration) => Results.ValidationProblem(new Dictionary<string, string[]>
    {
        ["page"] = [$"Use a positive page and a page size from 1 to {configuration.GetValue("Catalog:MaxPageSize", 100)}."]
    });

    private static async Task<IResult> List(ProductFilters filters, bool admin, bool? active, string? ifNoneMatch, CommerceDbContext database,
        IConfiguration configuration, HttpContext context, CancellationToken cancellationToken)
    {
        var page = Page(filters.Page, filters.PageSize, configuration);
        if (page is null) return InvalidPage(configuration);

        var sort = filters.Sort ?? "newest";
        if (sort is not ("newest" or "nameAsc" or "nameDesc" or "priceAsc" or "priceDesc"))
        {
            return CatalogHttp.Problem(400, "invalid_sort", "Sort by newest, nameAsc, nameDesc, priceAsc, or priceDesc.");
        }

        var search = filters.Q?.Trim();
        var productAttributes = Attributes(("material", filters.Material), ("brand", filters.Brand), ("style", filters.Style),
            ("occasion", filters.Occasion));
        var variantAttributes = Attributes(("color", filters.Color), ("size", filters.Size));
        if (search is { Length: > 100 } || search?.Contains('\0') == true || productAttributes == null || variantAttributes == null)
        {
            return CatalogHttp.Problem(400, "validation_failed", "Use up to 100 search characters and 1 to 128 per attribute filter.");
        }

        var products = database.Products.AsNoTracking();
        if (!admin) products = products.Where(product => product.IsActive && product.Category.IsActive);
        if (active is { } isActive) products = products.Where(product => product.IsActive == isActive);
        if (filters.CategoryId is { } categoryId) products = products.Where(product => product.CategoryId == categoryId);
        if (!string.IsNullOrEmpty(search))
        {
            var term = $"%{search.Replace("\\", "\\\\").Replace("%", "\\%").Replace("_", "\\_")}%";
            products = products.Where(product => EF.Functions.ILike(product.Name, term, "\\")
                || product.Variants.Any(variant => (admin || variant.IsActive) && EF.Functions.ILike(variant.Sku, term, "\\")));
        }

        if (productAttributes != "{}") products = products.Where(product => EF.Functions.JsonContains(product.Attributes, productAttributes));
        if (variantAttributes != "{}")
        {
            products = products.Where(product => product.Variants.Any(variant =>
                variant.IsActive && EF.Functions.JsonContains(variant.Attributes, variantAttributes)));
        }

        var summaries = products.Select(product => new
        {
            product.Id, product.CategoryId, product.Name, product.IsActive, product.CreatedAt, product.Version,
            CoverImageId = product.Images.OrderBy(image => image.Position).ThenBy(image => image.Id)
                .Select(image => (Guid?)image.Id).FirstOrDefault(),
            PriceFrom = product.Variants.Where(variant => variant.IsActive).Min(variant => (decimal?)variant.Price)
        });
        var ordered = sort switch
        {
            "nameAsc" => summaries.OrderBy(product => product.Name),
            "nameDesc" => summaries.OrderByDescending(product => product.Name),
            "priceAsc" => summaries.OrderBy(product => product.PriceFrom == null).ThenBy(product => product.PriceFrom),
            "priceDesc" => summaries.OrderBy(product => product.PriceFrom == null).ThenByDescending(product => product.PriceFrom),
            _ => summaries.OrderByDescending(product => product.CreatedAt)
        };

        // A single snapshot keeps the total and page consistent during administrative writes.
        await using var transaction = await database.Database.BeginTransactionAsync(IsolationLevel.RepeatableRead, cancellationToken);
        var count = await products.CountAsync(cancellationToken);
        ProductSummary[] items = count <= page.Offset ? [] : await ordered.ThenBy(product => product.Id).Skip(page.Offset).Take(page.Size)
            .Select(product => new ProductSummary(product.Id, product.CategoryId, product.Name, product.IsActive,
                product.CreatedAt, product.PriceFrom, admin ? product.Version : null, product.CoverImageId)).ToArrayAsync(cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        var result = new ProductPageResponse(items, page.Number, page.Size, count);
        return admin ? Results.Ok(result) : CatalogHttp.Revalidate(result, ifNoneMatch, context);
    }

    private static string? Attributes(params (string Key, string? Value)[] arguments)
    {
        var filters = new Dictionary<string, string>();
        foreach (var (key, value) in arguments)
        {
            if (value is null) continue;
            if (string.IsNullOrWhiteSpace(value) || value.Length > 128 || value.Contains('\0')) return null;
            filters.Add(key, value);
        }

        return JsonSerializer.Serialize(filters);
    }
}

internal sealed class ProductFilters
{
    [FromQuery(Name = "q")] public string? Q { get; init; }
    [FromQuery(Name = "categoryId")] public Guid? CategoryId { get; init; }
    [FromQuery(Name = "sort")] public string? Sort { get; init; }
    [FromQuery(Name = "page")] public int? Page { get; init; }
    [FromQuery(Name = "pageSize")] public int? PageSize { get; init; }
    [FromQuery(Name = "material")] public string? Material { get; init; }
    [FromQuery(Name = "brand")] public string? Brand { get; init; }
    [FromQuery(Name = "style")] public string? Style { get; init; }
    [FromQuery(Name = "occasion")] public string? Occasion { get; init; }
    [FromQuery(Name = "color")] public string? Color { get; init; }
    [FromQuery(Name = "size")] public string? Size { get; init; }
}

internal sealed record ProductSummary(Guid Id, Guid CategoryId, string Name, bool IsActive, DateTimeOffset CreatedAt, decimal? PriceFrom,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] Guid? Version, Guid? CoverImageId);

internal sealed record ProductPageResponse(ProductSummary[] Items, int Page, int PageSize, int TotalCount);
