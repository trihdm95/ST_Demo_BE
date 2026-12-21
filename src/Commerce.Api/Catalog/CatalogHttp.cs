using System.Security.Cryptography;
using System.Text.Json;
using Commerce.Infrastructure;
using Microsoft.AspNetCore.Http.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using Microsoft.Net.Http.Headers;
using Npgsql;

namespace Commerce.Api.Catalog;

internal static class CatalogHttp
{
    public static void SetVersion(HttpResponse response, Guid version) => response.Headers.ETag = Tag(version).ToString();

    public static IResult? CheckVersion(string? ifMatch, Guid version)
    {
        if (ifMatch is null)
        {
            return Problem(428, "precondition_required", "Supply the current ETag in If-Match.");
        }

        if (!EntityTagHeaderValue.TryParseStrictList([ifMatch], out var tags)
            || tags.Count == 0 || tags.Any(tag => tag.Equals(EntityTagHeaderValue.Any)))
        {
            return Problem(400, "validation_failed", "If-Match must contain a resource ETag.");
        }

        return tags.Any(tag => tag.Compare(Tag(version), useStrongComparison: true)) ? null : VersionConflict();
    }

    public static IResult Revalidate<T>(T value, string? ifNoneMatch, HttpContext context)
    {
        var options = context.RequestServices.GetRequiredService<IOptions<JsonOptions>>();
        var json = JsonSerializer.SerializeToUtf8Bytes(value, options.Value.SerializerOptions);
        var tag = new EntityTagHeaderValue($"\"{Convert.ToHexString(SHA256.HashData(json))}\"", isWeak: true);
        context.Response.Headers.ETag = tag.ToString();
        context.Response.Headers.CacheControl = "public, max-age=15, must-revalidate";

        if (ifNoneMatch is not null && EntityTagHeaderValue.TryParseList([ifNoneMatch], out var matches)
            && matches.Any(match => match.Equals(EntityTagHeaderValue.Any) || match.Compare(tag, useStrongComparison: false)))
        {
            return Results.StatusCode(StatusCodes.Status304NotModified);
        }

        return Results.Bytes(json, "application/json; charset=utf-8");
    }

    public static async Task<IResult?> Save(CommerceDbContext database, CancellationToken cancellationToken)
    {
        try
        {
            await database.SaveChangesAsync(cancellationToken);
            return null;
        }
        catch (DbUpdateConcurrencyException)
        {
            return VersionConflict();
        }
        catch (DbUpdateException error) when (error.InnerException is PostgresException
            { SqlState: PostgresErrorCodes.UniqueViolation, ConstraintName: "ux_categories_slug" })
        {
            return Problem(409, "duplicate_category_slug", "This category slug is already in use.");
        }
        catch (DbUpdateException error) when (error.InnerException is PostgresException
            { SqlState: PostgresErrorCodes.UniqueViolation, ConstraintName: "ux_product_variants_sku" })
        {
            return Problem(409, "duplicate_sku", "This SKU is already in use.");
        }
    }

    public static IResult Problem(int status, string code, string title) =>
        Results.Problem(statusCode: status, title: title, extensions: new Dictionary<string, object?> { ["code"] = code });

    private static IResult VersionConflict() => Problem(412, "version_conflict", "The resource has changed.");

    private static EntityTagHeaderValue Tag(Guid version) => new($"\"{version:N}\"");
}
