using Commerce.Domain.Catalog;
using Commerce.Infrastructure;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;

namespace Commerce.Api.Catalog;

internal static class ProductEndpoints
{
    public static void Map(RouteGroupBuilder catalog, RouteGroupBuilder admin)
    {
        ImageEndpoints.Map(catalog, admin);
        catalog.MapGet("/products", CatalogQueries.PublicList).WithTags("Catalog")
            .Produces<ProductPageResponse>().Produces(304).ProducesProblem(400);
        catalog.MapGet("/products/{productId:guid}", PublicGet).WithTags("Catalog")
            .Produces<ProductResponse>().Produces(304).ProducesProblem(404);
        var products = admin.MapGroup("/products").WithTags("Admin products");
        products.MapGet("", CatalogQueries.AdminList).Produces<ProductPageResponse>().ProducesProblem(400);
        products.MapGet("/{productId:guid}", AdminGet).Produces<ProductResponse>().ProducesProblem(404);
        products.MapPost("", Create).Produces<ProductResponse>(201).ProducesValidationProblem();
        products.MapPut("/{productId:guid}", Update).Produces<ProductResponse>().ProducesValidationProblem()
            .ProducesProblem(404).ProducesProblem(412).ProducesProblem(428);
        products.MapDelete("/{productId:guid}", Deactivate).Produces(204).ProducesProblem(404)
            .ProducesProblem(412).ProducesProblem(428);
    }

    private static async Task<IResult> PublicGet(Guid productId, CommerceDbContext database, HttpContext context,
        [FromHeader(Name = "If-None-Match")] string? ifNoneMatch, CancellationToken cancellationToken)
    {
        var product = await Detail(database, productId, false, cancellationToken);
        if (product is null)
        {
            context.Response.Headers.CacheControl = "no-store";
            return Results.NotFound();
        }

        return CatalogHttp.Revalidate(product, ifNoneMatch, context);
    }

    private static async Task<IResult> AdminGet(Guid productId, CommerceDbContext database, HttpResponse response,
        CancellationToken cancellationToken)
    {
        var product = await Detail(database, productId, true, cancellationToken);
        if (product is null) return Results.NotFound();
        CatalogHttp.SetVersion(response, product.Version!.Value);
        return Results.Ok(product);
    }

    private static async Task<IResult> Create(ProductWrite body, CommerceDbContext database, TimeProvider clock,
        HttpResponse response, CancellationToken cancellationToken)
    {
        var errors = body.Validate();
        if (errors.Count > 0) return Results.ValidationProblem(errors);

        await using var transaction = await database.Database.BeginTransactionAsync(cancellationToken);
        if (await ValidateCategory(database, body, cancellationToken) is { } invalid) return invalid;

        var product = new Product(body.CategoryId!.Value, body.Name!.Trim(), body.Description!.Trim(),
            body.Attributes ?? CatalogRules.EmptyAttributes, body.IsActive!.Value, clock.GetUtcNow());
        database.Products.Add(product);
        if (await CatalogHttp.Save(database, cancellationToken) is { } failure) return failure;
        await transaction.CommitAsync(cancellationToken);
        CatalogHttp.SetVersion(response, product.Version);
        var result = new ProductResponse(product.Id, product.CategoryId, product.Name, product.Description, product.Attributes,
            product.IsActive, product.CreatedAt, [], product.Version);
        return Results.Created($"{CatalogEndpoints.AdminPrefix}/products/{product.Id}", result);
    }

    private static async Task<IResult> Update(Guid productId, ProductWrite body, CommerceDbContext database,
        [FromHeader(Name = "If-Match")] string? ifMatch,
        HttpResponse response, CancellationToken cancellationToken)
    {
        var errors = body.Validate();
        if (errors.Count > 0) return Results.ValidationProblem(errors);

        await using var transaction = await database.Database.BeginTransactionAsync(cancellationToken);
        var product = await database.Products.SingleOrDefaultAsync(row => row.Id == productId, cancellationToken);
        if (product is null) return Results.NotFound();
        if (CatalogHttp.CheckVersion(ifMatch, product.Version) is { } precondition) return precondition;
        if (await ValidateCategory(database, body, cancellationToken) is { } invalid) return invalid;

        product.Update(body.CategoryId!.Value, body.Name!.Trim(), body.Description!.Trim(), body.Attributes ?? CatalogRules.EmptyAttributes,
            body.IsActive!.Value);
        if (await CatalogHttp.Save(database, cancellationToken) is { } failure) return failure;
        var result = await Detail(database, productId, true, cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        CatalogHttp.SetVersion(response, product.Version);
        return Results.Ok(result);
    }

    private static async Task<IResult> Deactivate(Guid productId, CommerceDbContext database, [FromHeader(Name = "If-Match")] string? ifMatch,
        HttpResponse response, CancellationToken cancellationToken)
    {
        var product = await database.Products.SingleOrDefaultAsync(row => row.Id == productId, cancellationToken);
        if (product is null) return Results.NotFound();
        if (CatalogHttp.CheckVersion(ifMatch, product.Version) is { } invalid) return invalid;
        product.Deactivate();
        if (await CatalogHttp.Save(database, cancellationToken) is { } failure) return failure;
        CatalogHttp.SetVersion(response, product.Version);
        return Results.NoContent();
    }

    private static async Task<IResult?> ValidateCategory(CommerceDbContext database, ProductWrite body, CancellationToken cancellationToken)
    {
        // Shared locks allow parallel product writes while blocking category deactivation.
        var category = await database.Categories.FromSql($"SELECT * FROM categories WHERE id = {body.CategoryId!.Value} FOR SHARE")
            .SingleOrDefaultAsync(cancellationToken);
        return category is null || (body.IsActive is true && !category.IsActive)
            ? Results.ValidationProblem(new Dictionary<string, string[]> { ["categoryId"] = ["Select an existing category that is active for an active product."] })
            : null;
    }

    private static Task<ProductResponse?> Detail(CommerceDbContext database, Guid id, bool admin, CancellationToken cancellationToken) =>
        database.Products.AsNoTracking().Where(product => product.Id == id && (admin || (product.IsActive && product.Category.IsActive)))
            .Select(product => new ProductResponse(product.Id, product.CategoryId, product.Name, product.Description, product.Attributes,
                product.IsActive, product.CreatedAt,
                product.Variants.Where(variant => admin || variant.IsActive).OrderBy(variant => variant.Sku).ThenBy(variant => variant.Id)
                    .Select(variant => new VariantResponse(variant.Id, variant.Sku, variant.Name, variant.Price, variant.Attributes,
                        variant.IsActive, admin ? variant.Version : null)).ToArray(), admin ? product.Version : null,
                product.Images.OrderBy(image => image.Position).ThenBy(image => image.Id)
                    .Select(image => new ImageResponse(image.Id, image.AltText, image.Position, image.Width, image.Height,
                        "/api/v1/products/" + product.Id + "/images/" + image.Id + "/content")).ToArray()))
            .SingleOrDefaultAsync(cancellationToken);
}
