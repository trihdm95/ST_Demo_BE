using Commerce.Domain.Catalog;
using Commerce.Domain.Inventory;
using Commerce.Infrastructure;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;

namespace Commerce.Api.Catalog;

internal static class VariantEndpoints
{
    public static void Map(RouteGroupBuilder admin)
    {
        var variants = admin.MapGroup("/products/{productId:guid}/variants").WithTags("Admin variants");
        variants.MapGet("/{variantId:guid}", Get).Produces<VariantResponse>().ProducesProblem(404);
        variants.MapPost("", Create).Produces<VariantResponse>(201).ProducesValidationProblem().ProducesProblem(404).ProducesProblem(409);
        variants.MapPut("/{variantId:guid}", Update).Produces<VariantResponse>().ProducesValidationProblem()
            .ProducesProblem(404).ProducesProblem(409).ProducesProblem(412).ProducesProblem(428);
        variants.MapDelete("/{variantId:guid}", Deactivate).Produces(204).ProducesProblem(404).ProducesProblem(412).ProducesProblem(428);
    }

    private static async Task<IResult> Get(Guid productId, Guid variantId, CommerceDbContext database, HttpResponse response,
        CancellationToken cancellationToken)
    {
        var variant = await database.ProductVariants.AsNoTracking().SingleOrDefaultAsync(row => row.Id == variantId && row.ProductId == productId,
            cancellationToken);
        return variant is null ? Results.NotFound() : Respond(variant, response);
    }

    private static async Task<IResult> Create(Guid productId, VariantWrite body, CommerceDbContext database, TimeProvider clock,
        HttpResponse response, CancellationToken cancellationToken)
    {
        var errors = body.Validate();
        if (errors.Count > 0) return Results.ValidationProblem(errors);

        await using var transaction = await database.Database.BeginTransactionAsync(cancellationToken);
        var product = await LockProduct(database, productId, cancellationToken);
        if (product is null) return Results.NotFound();

        var createdAt = clock.GetUtcNow();
        var variant = new ProductVariant(productId, CatalogRules.NormalizeSku(body.Sku)!, body.Name!.Trim(), body.Price!.Value,
            body.Attributes ?? CatalogRules.EmptyAttributes, body.IsActive!.Value, createdAt);
        database.ProductVariants.Add(variant);
        database.Inventory.Add(new InventoryStock(variant.Id, 0, createdAt));
        product.Touch();
        if (await CatalogHttp.Save(database, cancellationToken) is { } failure) return failure;
        await transaction.CommitAsync(cancellationToken);
        return Respond(variant, response, created: true);
    }

    private static async Task<IResult> Update(Guid productId, Guid variantId, VariantWrite body, CommerceDbContext database,
        [FromHeader(Name = "If-Match")] string? ifMatch, HttpResponse response, CancellationToken cancellationToken)
    {
        var errors = body.Validate();
        if (errors.Count > 0) return Results.ValidationProblem(errors);

        await using var transaction = await database.Database.BeginTransactionAsync(cancellationToken);
        var product = await LockProduct(database, productId, cancellationToken);
        if (product is null) return Results.NotFound();
        var variant = await Find(database, productId, variantId, cancellationToken);
        if (variant is null) return Results.NotFound();
        if (CatalogHttp.CheckVersion(ifMatch, variant.Version) is { } invalid) return invalid;

        variant.Update(CatalogRules.NormalizeSku(body.Sku)!, body.Name!.Trim(), body.Price!.Value,
            body.Attributes ?? CatalogRules.EmptyAttributes, body.IsActive!.Value);
        product.Touch();
        if (await CatalogHttp.Save(database, cancellationToken) is { } failure) return failure;
        await transaction.CommitAsync(cancellationToken);
        return Respond(variant, response);
    }

    private static async Task<IResult> Deactivate(Guid productId, Guid variantId, CommerceDbContext database,
        [FromHeader(Name = "If-Match")] string? ifMatch, HttpResponse response, CancellationToken cancellationToken)
    {
        await using var transaction = await database.Database.BeginTransactionAsync(cancellationToken);
        var product = await LockProduct(database, productId, cancellationToken);
        if (product is null) return Results.NotFound();
        var variant = await Find(database, productId, variantId, cancellationToken);
        if (variant is null) return Results.NotFound();
        if (CatalogHttp.CheckVersion(ifMatch, variant.Version) is { } invalid) return invalid;

        variant.Deactivate();
        product.Touch();
        if (await CatalogHttp.Save(database, cancellationToken) is { } failure) return failure;
        await transaction.CommitAsync(cancellationToken);
        CatalogHttp.SetVersion(response, variant.Version);
        return Results.NoContent();
    }

    private static Task<Product?> LockProduct(CommerceDbContext database, Guid id, CancellationToken cancellationToken) =>
        database.Products.FromSql($"SELECT * FROM products WHERE id = {id} FOR UPDATE").SingleOrDefaultAsync(cancellationToken);

    private static Task<ProductVariant?> Find(CommerceDbContext database, Guid productId, Guid variantId, CancellationToken cancellationToken) =>
        database.ProductVariants.SingleOrDefaultAsync(row => row.Id == variantId && row.ProductId == productId, cancellationToken);

    private static IResult Respond(ProductVariant variant, HttpResponse response, bool created = false)
    {
        CatalogHttp.SetVersion(response, variant.Version);
        var result = new VariantResponse(variant.Id, variant.Sku, variant.Name, variant.Price, variant.Attributes, variant.IsActive, variant.Version);
        return created ? Results.Created($"{CatalogEndpoints.AdminPrefix}/products/{variant.ProductId}/variants/{variant.Id}", result) : Results.Ok(result);
    }
}
