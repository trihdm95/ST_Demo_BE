using System.Globalization;
using Commerce.Api.Catalog;
using Commerce.Application.Inventory;
using Commerce.Domain.Inventory;
using Commerce.Domain.Users;
using Commerce.Infrastructure.Inventory;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Net.Http.Headers;

namespace Commerce.Api.Inventory;

internal static class InventoryEndpoints
{
    public static void MapInventory(this IEndpointRouteBuilder endpoints)
    {
        endpoints.MapGet("/api/v1/products/{productId:guid}/availability", Availability).WithTags("Catalog")
            .Produces<ProductAvailability>().ProducesProblem(404);
        var admin = endpoints.MapGroup("/api/v1/admin/inventory").WithTags("Admin inventory")
            .RequireAuthorization(nameof(UserRole.Admin));
        admin.MapGet("", List).Produces<InventoryPage>().ProducesValidationProblem().ProducesProblem(401).ProducesProblem(403);
        admin.MapGet("/{variantId:guid}", Get).Produces<InventoryView>().ProducesProblem(401).ProducesProblem(403).ProducesProblem(404);
        admin.MapPost("/{variantId:guid}/adjustments", Adjust).Produces<InventoryView>().ProducesProblem(400).ProducesProblem(401)
            .ProducesProblem(403).ProducesProblem(404).ProducesProblem(409).ProducesProblem(412).ProducesProblem(428);
    }

    private static async Task<IResult> Availability(Guid productId, InventoryStore inventory, HttpResponse response,
        CancellationToken cancellationToken)
    {
        response.Headers.CacheControl = "no-store";
        var product = await inventory.AvailabilityAsync(productId, cancellationToken);
        return product is null ? Results.NotFound() : Results.Ok(product);
    }

    private static async Task<IResult> List(Guid? productId, int? page, int? pageSize, InventoryStore inventory,
        IConfiguration configuration, HttpResponse response, CancellationToken cancellationToken)
    {
        response.Headers.CacheControl = "no-store";
        var paging = CatalogQueries.Page(page, pageSize, configuration);
        return paging is null ? CatalogQueries.InvalidPage(configuration)
            : Results.Ok(await inventory.ListAsync(productId, paging, cancellationToken));
    }

    private static async Task<IResult> Get(Guid variantId, InventoryStore inventory, HttpResponse response, CancellationToken cancellationToken)
    {
        response.Headers.CacheControl = "no-store";
        var stock = await inventory.FindAsync(variantId, cancellationToken);
        return stock is null ? Results.NotFound() : Respond(response, stock);
    }

    private static async Task<IResult> Adjust(Guid variantId, AdjustmentRequest body, InventoryStore inventory,
        [FromHeader(Name = "If-Match")] string? ifMatch, HttpResponse response, ILogger<InventoryStore> logger,
        CancellationToken cancellationToken)
    {
        response.Headers.CacheControl = "no-store";
        if (ifMatch is null) return CatalogHttp.Problem(428, "precondition_required", "Supply the current inventory ETag in If-Match.");
        if (!EntityTagHeaderValue.TryParseStrictList([ifMatch], out var tags) || tags.Count == 0 || tags.Any(tag => tag.Equals(EntityTagHeaderValue.Any)))
        {
            return CatalogHttp.Problem(400, "validation_failed", "If-Match must contain an inventory ETag.");
        }

        if (body.Delta is null or 0)
        {
            return Results.ValidationProblem(new Dictionary<string, string[]> { ["delta"] = ["Supply a nonzero signed stock adjustment."] });
        }

        var versions = new List<long>(tags.Count);
        foreach (var tag in tags)
        {
            var value = tag.Tag.Value!;
            if (!tag.IsWeak && long.TryParse(value.AsSpan(1, value.Length - 2), NumberStyles.None, CultureInfo.InvariantCulture,
                out var parsed) && value == Tag(parsed)) versions.Add(parsed);
        }

        var change = await inventory.AdjustAsync(variantId, body.Delta.Value, versions, cancellationToken);
        if (change.Stock is { } stock)
        {
            logger.LogInformation("Inventory adjusted for variant {VariantId} by {Delta} to {OnHand} at stock version {StockVersion}",
                variantId, body.Delta.Value, stock.OnHand, stock.Version);
            return Respond(response, stock);
        }

        return change.Outcome switch
        {
            InventoryOutcome.NotFound => Results.NotFound(),
            InventoryOutcome.VersionConflict => CatalogHttp.Problem(412, "version_conflict", "Inventory has changed."),
            InventoryOutcome.BelowReserved => CatalogHttp.Problem(409, "stock_below_reserved", "On-hand stock cannot be less than reserved stock."),
            InventoryOutcome.QuantityLimit => CatalogHttp.Problem(400, "validation_failed", "The adjustment exceeds the inventory quantity limit."),
            InventoryOutcome.VersionLimit => CatalogHttp.Problem(409, "stock_version_exhausted", "The inventory version cannot advance."),
            _ => throw new InvalidOperationException($"Unexpected inventory adjustment outcome {change.Outcome}.")
        };
    }

    private static IResult Respond(HttpResponse response, InventoryView stock)
    {
        response.Headers.ETag = Tag(stock.Version);
        return Results.Ok(stock);
    }

    private static string Tag(long version) => $"\"{version.ToString(CultureInfo.InvariantCulture)}\"";

    private sealed record AdjustmentRequest(int? Delta);
}
