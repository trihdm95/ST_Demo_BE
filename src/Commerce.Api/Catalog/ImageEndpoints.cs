using Commerce.Domain.Catalog;
using Commerce.Infrastructure;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;

namespace Commerce.Api.Catalog;

internal static class ImageEndpoints
{
    public static void Map(RouteGroupBuilder catalog, RouteGroupBuilder admin)
    {
        catalog.MapGet("/products/{productId:guid}/images/{imageId:guid}/content", PublicContent)
            .Produces(200, contentType: "image/webp").ProducesProblem(404);
        var images = admin.MapGroup("/products/{productId:guid}/images").WithTags("Admin images");
        images.MapPost("", Upload).DisableAntiforgery().Produces<ImageResponse>(201).ProducesProblem(413).ProducesProblem(415)
            .ProducesProblem(412).ProducesProblem(428).ProducesProblem(409);
        images.MapGet("/{imageId:guid}/content", AdminContent).Produces(200, contentType: "image/webp").ProducesProblem(404);
        images.MapPut("/{imageId:guid}", Update).Produces<ImageResponse>().ProducesValidationProblem().ProducesProblem(412);
        images.MapDelete("/{imageId:guid}", Delete).Produces(204).ProducesProblem(404).ProducesProblem(412).ProducesProblem(428);
    }

    private static async Task<IResult> Upload(Guid productId, IFormFile file, [FromHeader(Name = "If-Match")] string? etag,
        CommerceDbContext database, ImageStorage storage, HttpResponse response, CancellationToken token)
    {
        var product = await database.Products.SingleOrDefaultAsync(row => row.Id == productId, token);
        if (product is null) return Results.NotFound();
        if (CatalogHttp.CheckVersion(etag, product.Version) is { } invalid) return invalid;
        if (file.Length > storage.MaxBytes) return CatalogHttp.Problem(413, "image_too_large", "The image exceeds the upload size limit.");
        var positions = await database.ProductImages.Where(row => row.ProductId == productId).Select(row => row.Position).ToListAsync(token);
        if (positions.Count >= 12) return CatalogHttp.Problem(409, "image_limit", "A product can have at most twelve images.");
        var id = Guid.NewGuid();
        using var stream = file.OpenReadStream();
        if (storage.Write(id, stream) is not { } size)
        {
            return CatalogHttp.Problem(415, "invalid_image", "Upload a supported JPEG, PNG or WebP within the image dimension limit.");
        }

        var image = new ProductImage(id, productId, size.Width, size.Height, product.Name,
            positions.Count == 0 ? 0 : positions.Max() + 1);
        database.ProductImages.Add(image);
        product.Touch();
        if (await CatalogHttp.Save(database, token) is { } error)
        {
            File.Delete(storage.PathFor(id));
            return error;
        }
        CatalogHttp.SetVersion(response, product.Version);
        return Results.Created(ImageResponse.PublicUrl(productId, id), ImageResponse.From(image));
    }

    private static async Task<IResult> Update(Guid productId, Guid imageId, ImageEdit body,
        [FromHeader(Name = "If-Match")] string? etag, CommerceDbContext database, HttpResponse response, CancellationToken token)
    {
        var product = await database.Products.SingleOrDefaultAsync(row => row.Id == productId, token);
        var image = await database.ProductImages.SingleOrDefaultAsync(row => row.Id == imageId && row.ProductId == productId, token);
        if (product is null || image is null) return Results.NotFound();
        if (CatalogHttp.CheckVersion(etag, product.Version) is { } invalid) return invalid;
        if (body.AltText?.Trim() is not { Length: >= 1 and <= 160 } alt || alt.Contains('\0') ||
            body.Position is not (>= 0 and <= 1000))
        {
            return Results.ValidationProblem(new Dictionary<string, string[]> { ["image"] = ["Enter alt text and a display position from 0 to 1000."] });
        }

        image.Update(alt, body.Position.Value);
        product.Touch();
        if (await CatalogHttp.Save(database, token) is { } error) return error;
        CatalogHttp.SetVersion(response, product.Version);
        return Results.Ok(ImageResponse.From(image));
    }

    private static async Task<IResult> Delete(Guid productId, Guid imageId, [FromHeader(Name = "If-Match")] string? etag,
        CommerceDbContext database, ImageStorage storage, HttpResponse response, ILogger<ImageStorage> logger, CancellationToken token)
    {
        var product = await database.Products.SingleOrDefaultAsync(row => row.Id == productId, token);
        var image = await database.ProductImages.SingleOrDefaultAsync(row => row.Id == imageId && row.ProductId == productId, token);
        if (product is null || image is null) return Results.NotFound();
        if (CatalogHttp.CheckVersion(etag, product.Version) is { } invalid) return invalid;
        database.ProductImages.Remove(image);
        product.Touch();
        if (await CatalogHttp.Save(database, token) is { } error) return error;
        try { File.Delete(storage.PathFor(imageId)); }
        catch (IOException) { logger.LogWarning("Failed to remove orphan image file for {ImageId}", imageId); }
        catch (UnauthorizedAccessException) { logger.LogWarning("Failed to remove orphan image file for {ImageId}", imageId); }
        CatalogHttp.SetVersion(response, product.Version);
        return Results.NoContent();
    }

    private static Task<IResult> PublicContent(Guid productId, Guid imageId, CommerceDbContext database,
        ImageStorage storage, HttpResponse response, CancellationToken token) =>
        Content(productId, imageId, false, database, storage, response, token);

    private static Task<IResult> AdminContent(Guid productId, Guid imageId, CommerceDbContext database,
        ImageStorage storage, HttpResponse response, CancellationToken token) =>
        Content(productId, imageId, true, database, storage, response, token);

    private static async Task<IResult> Content(Guid productId, Guid imageId, bool admin, CommerceDbContext database,
        ImageStorage storage, HttpResponse response, CancellationToken token)
    {
        var exists = await (from image in database.ProductImages
            join product in database.Products on image.ProductId equals product.Id
            where image.Id == imageId && product.Id == productId && (admin || product.IsActive && product.Category.IsActive)
            select image.Id).AnyAsync(token);
        var path = storage.PathFor(imageId);
        if (!exists || !File.Exists(path)) return Results.NotFound();
        response.Headers.CacheControl = admin ? "no-store" : "public, max-age=15";
        return Results.File(path, "image/webp");
    }

    private sealed record ImageEdit(string? AltText, int? Position);
}

internal sealed record ImageResponse(Guid Id, string AltText, int Position, int Width, int Height, string Url)
{
    public static string PublicUrl(Guid productId, Guid imageId) => $"/api/v1/products/{productId:D}/images/{imageId:D}/content";

    public static ImageResponse From(ProductImage image) =>
        new(image.Id, image.AltText, image.Position, image.Width, image.Height, PublicUrl(image.ProductId, image.Id));
}
