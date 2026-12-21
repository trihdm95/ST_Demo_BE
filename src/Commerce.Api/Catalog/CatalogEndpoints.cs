using Commerce.Domain.Users;

namespace Commerce.Api.Catalog;

internal static class CatalogEndpoints
{
    public const string AdminPrefix = "/api/v1/admin";

    public static void MapCatalog(this IEndpointRouteBuilder endpoints)
    {
        var catalog = endpoints.MapGroup("/api/v1");
        var admin = endpoints.MapGroup(AdminPrefix).RequireAuthorization(nameof(UserRole.Admin));
        admin.AddEndpointFilter(async (context, next) =>
        {
            context.HttpContext.Response.Headers.CacheControl = "no-store";
            return await next(context);
        });

        CategoryEndpoints.Map(catalog, admin);
        ProductEndpoints.Map(catalog, admin);
        VariantEndpoints.Map(admin);
    }
}
