using System.IdentityModel.Tokens.Jwt;
using System.Security.Claims;
using Commerce.Api.Catalog;
using Commerce.Application.Orders;
using Commerce.Domain.Orders;
using Commerce.Domain.Users;
using Commerce.Infrastructure.Orders;

namespace Commerce.Api.Orders;

internal static class OrderEndpoints
{
    public static void MapOrderQueries(this IEndpointRouteBuilder routes)
    {
        var customer = routes.MapGroup("/api/v1/orders").WithTags("Orders").RequireAuthorization(nameof(UserRole.Customer));
        var admin = routes.MapGroup("/api/v1/admin/orders").WithTags("Admin orders").RequireAuthorization(nameof(UserRole.Admin));
        customer.MapGet("", List).Produces<OrderPage>().ProducesProblem(400);
        admin.MapGet("", List).Produces<OrderPage>().ProducesProblem(400);
        customer.MapGet("/{orderId:guid}", Find).Produces<OrderView>().ProducesProblem(404);
        admin.MapGet("/{orderId:guid}", Find).Produces<OrderView>().ProducesProblem(404);
        customer.MapPost("/{orderId:guid}/cancel", Cancel).Produces<OrderView>().ProducesProblem(404).ProducesProblem(409);
    }

    private static async Task<IResult> List(int? page, int? pageSize, string? status, IConfiguration configuration,
        ClaimsPrincipal user, HttpResponse response, OrderWorkflow orders, CancellationToken cancellationToken)
    {
        response.Headers.CacheControl = "no-store";
        if (!TryOwner(user, out var owner)) return Results.Unauthorized();
        var pagination = CatalogQueries.Page(page, pageSize, configuration);
        if (pagination is null) return CatalogQueries.InvalidPage(configuration);
        if (status is not (null or PurchaseOrder.PendingPayment or PurchaseOrder.Paid or PurchaseOrder.Expired or PurchaseOrder.Cancelled))
        {
            return Results.ValidationProblem(new Dictionary<string, string[]> { ["status"] = ["Choose a valid order status."] });
        }
        return Results.Ok(await orders.ListAsync(owner, status, pagination, cancellationToken));
    }

    private static async Task<IResult> Find(Guid orderId, ClaimsPrincipal user, HttpResponse response, OrderWorkflow orders,
        CancellationToken cancellationToken)
    {
        response.Headers.CacheControl = "no-store";
        if (!TryOwner(user, out var owner)) return Results.Unauthorized();
        return await orders.FindAsync(orderId, owner, cancellationToken) is { } order ? Results.Ok(order) : Results.NotFound();
    }

    private static async Task<IResult> Cancel(Guid orderId, ClaimsPrincipal user, HttpResponse response, OrderWorkflow orders,
        CancellationToken cancellationToken)
    {
        response.Headers.CacheControl = "no-store";
        if (!Guid.TryParse(user.FindFirstValue(JwtRegisteredClaimNames.Sub), out var owner)) return Results.Unauthorized();
        var order = await orders.CancelAsync(orderId, owner, cancellationToken);
        if (order is null) return Results.NotFound();
        return order.Status == PurchaseOrder.Cancelled && order.PaymentStatus == "Cancelled" ? Results.Ok(order)
            : CatalogHttp.Problem(409, "invalid_order_state", "The order is no longer eligible for cancellation.");
    }

    private static bool TryOwner(ClaimsPrincipal user, out Guid? owner)
    {
        owner = null;
        if (user.IsInRole(nameof(UserRole.Admin))) return true;
        if (!Guid.TryParse(user.FindFirstValue(JwtRegisteredClaimNames.Sub), out var id)) return false;
        owner = id;
        return true;
    }
}
