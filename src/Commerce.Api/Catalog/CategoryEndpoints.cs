using Commerce.Application.Catalog;
using Commerce.Domain.Catalog;
using Commerce.Infrastructure;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;

namespace Commerce.Api.Catalog;

internal static class CategoryEndpoints
{
    public static void Map(RouteGroupBuilder catalog, RouteGroupBuilder admin)
    {
        catalog.MapGet("/categories", PublicList).WithTags("Catalog").Produces<CategoryResponse[]>().Produces(304).ProducesValidationProblem();
        var categories = admin.MapGroup("/categories").WithTags("Admin categories");
        categories.MapGet("", AdminList).Produces<CategoryResponse[]>().ProducesValidationProblem();
        categories.MapGet("/{categoryId:guid}", Get).Produces<CategoryResponse>().ProducesProblem(404);
        categories.MapPost("", Create).Produces<CategoryResponse>(201).ProducesValidationProblem().ProducesProblem(409);
        categories.MapPut("/{categoryId:guid}", Update).Produces<CategoryResponse>().ProducesValidationProblem()
            .ProducesProblem(404).ProducesProblem(409).ProducesProblem(412).ProducesProblem(428);
        categories.MapDelete("/{categoryId:guid}", Deactivate).Produces(204).ProducesProblem(404)
            .ProducesProblem(409).ProducesProblem(412).ProducesProblem(428);
    }

    private static async Task<IResult> PublicList(int? page, int? pageSize, [FromHeader(Name = "If-None-Match")] string? ifNoneMatch,
        CommerceDbContext database, IConfiguration configuration, HttpContext context, CancellationToken cancellationToken)
    {
        var paging = CatalogQueries.Page(page, pageSize, configuration);
        return paging is null ? CatalogQueries.InvalidPage(configuration)
            : CatalogHttp.Revalidate(await List(database, false, paging, cancellationToken), ifNoneMatch, context);
    }

    private static async Task<IResult> AdminList(int? page, int? pageSize, CommerceDbContext database, IConfiguration configuration,
        CancellationToken cancellationToken)
    {
        var paging = CatalogQueries.Page(page, pageSize, configuration);
        return paging is null ? CatalogQueries.InvalidPage(configuration) : Results.Ok(await List(database, true, paging, cancellationToken));
    }

    private static Task<CategoryResponse[]> List(CommerceDbContext database, bool admin, CatalogPage page, CancellationToken cancellationToken) =>
        database.Categories.AsNoTracking().Where(category => admin || category.IsActive)
            .OrderBy(category => category.Name).ThenBy(category => category.Id).Skip(page.Offset).Take(page.Size)
            .Select(category => new CategoryResponse(category.Id, category.Name, category.Slug, category.IsActive,
                admin ? category.Version : null)).ToArrayAsync(cancellationToken);

    private static async Task<IResult> Get(Guid categoryId, CommerceDbContext database, HttpResponse response,
        CancellationToken cancellationToken)
    {
        var category = await database.Categories.AsNoTracking().SingleOrDefaultAsync(row => row.Id == categoryId, cancellationToken);
        return category is null ? Results.NotFound() : Respond(category, response);
    }

    private static async Task<IResult> Create(CategoryWrite request, CommerceDbContext database, TimeProvider clock,
        HttpResponse response, CancellationToken cancellationToken)
    {
        var errors = request.Validate();
        if (errors.Count > 0) return Results.ValidationProblem(errors);

        var category = new Category(request.Name!.Trim(), CatalogRules.NormalizeSlug(request.Slug)!, request.IsActive!.Value,
            clock.GetUtcNow());
        database.Categories.Add(category);
        return await CatalogHttp.Save(database, cancellationToken) ?? Respond(category, response, created: true);
    }

    private static async Task<IResult> Update(Guid categoryId, CategoryWrite body, CommerceDbContext database,
        [FromHeader(Name = "If-Match")] string? ifMatch, HttpResponse response, CancellationToken cancellationToken)
    {
        var errors = body.Validate();
        if (errors.Count > 0) return Results.ValidationProblem(errors);

        await using var transaction = await database.Database.BeginTransactionAsync(cancellationToken);
        var category = await Lock(database, categoryId, cancellationToken);
        if (category is null) return Results.NotFound();
        if (CatalogHttp.CheckVersion(ifMatch, category.Version) is { } invalid) return invalid;
        if (body.IsActive is false && await HasActiveProducts(database, categoryId, cancellationToken)) return InUse();

        category.Update(body.Name!.Trim(), CatalogRules.NormalizeSlug(body.Slug)!, body.IsActive!.Value);
        if (await CatalogHttp.Save(database, cancellationToken) is { } failure) return failure;
        await transaction.CommitAsync(cancellationToken);
        return Respond(category, response);
    }

    private static async Task<IResult> Deactivate(Guid categoryId, CommerceDbContext database, [FromHeader(Name = "If-Match")] string? ifMatch,
        HttpResponse response, CancellationToken cancellationToken)
    {
        await using var transaction = await database.Database.BeginTransactionAsync(cancellationToken);
        var category = await Lock(database, categoryId, cancellationToken);
        if (category is null) return Results.NotFound();
        if (CatalogHttp.CheckVersion(ifMatch, category.Version) is { } invalid) return invalid;
        if (await HasActiveProducts(database, categoryId, cancellationToken)) return InUse();

        category.Deactivate();
        if (await CatalogHttp.Save(database, cancellationToken) is { } failure) return failure;
        await transaction.CommitAsync(cancellationToken);
        CatalogHttp.SetVersion(response, category.Version);
        return Results.NoContent();
    }

    private static Task<Category?> Lock(CommerceDbContext database, Guid categoryId, CancellationToken cancellationToken) =>
        database.Categories.FromSql($"SELECT * FROM categories WHERE id = {categoryId} FOR UPDATE")
            .SingleOrDefaultAsync(cancellationToken);

    private static Task<bool> HasActiveProducts(CommerceDbContext database, Guid categoryId, CancellationToken cancellationToken) =>
        database.Products.AnyAsync(product => product.CategoryId == categoryId && product.IsActive, cancellationToken);

    private static IResult InUse() => CatalogHttp.Problem(409, "category_in_use", "The category still has active products.");

    private static IResult Respond(Category category, HttpResponse response, bool created = false)
    {
        CatalogHttp.SetVersion(response, category.Version);
        var result = new CategoryResponse(category.Id, category.Name, category.Slug, category.IsActive, category.Version);
        return created ? Results.Created($"{CatalogEndpoints.AdminPrefix}/categories/{category.Id}", result) : Results.Ok(result);
    }
}
