using System.Diagnostics;
using System.IdentityModel.Tokens.Jwt;
using System.Security.Claims;
using Commerce.Api.Catalog;
using Commerce.Application.Orders;
using Commerce.Domain.Orders;
using Commerce.Domain.Users;
using Commerce.Infrastructure.Orders;
using Microsoft.AspNetCore.Mvc;
using Microsoft.OpenApi;

namespace Commerce.Api.Orders;

internal static class PurchaseEndpoints
{
    public static void MapPurchase(this IEndpointRouteBuilder routes)
    {
        routes.MapPost("/api/v1/orders", Buy).WithTags("Orders")
            .RequireAuthorization(nameof(UserRole.Customer))
            .Produces<OrderView>(201).Produces<OrderView>()
            .ProducesValidationProblem().ProducesProblem(401).ProducesProblem(403).ProducesProblem(404).ProducesProblem(409)
            .ProducesProblem(503)
            .AddOpenApiOperationTransformer((operation, _, _) =>
            {
                var header = operation.Parameters?.OfType<OpenApiParameter>()
                    .Single(parameter => parameter.Name == "Idempotency-Key");
                if (header is not null) header.Required = true;
                return Task.CompletedTask;
            });
    }

    private static async Task<IResult> Buy(PurchaseRequest request, [FromHeader(Name = "Idempotency-Key")] string? idempotencyKey,
        ClaimsPrincipal principal, HttpContext context, PurchaseService purchases, CancellationToken cancellationToken)
    {
        context.Response.Headers.CacheControl = "no-store";
        var started = Stopwatch.GetTimestamp();
        if (!Guid.TryParse(principal.FindFirstValue(JwtRegisteredClaimNames.Sub), out var customerId))
        {
            return Results.Unauthorized();
        }

        if (string.IsNullOrWhiteSpace(idempotencyKey))
        {
            PurchaseTelemetry.RecordAttempt("InvalidRequest", started);
            return CatalogHttp.Problem(400, "idempotency_key_required", "Supply an Idempotency-Key.");
        }

        var errors = new Dictionary<string, string[]>();
        var key = PurchaseOrder.NormalizeKey(idempotencyKey);
        if (key is null || context.Request.Headers["Idempotency-Key"].Count != 1)
        {
            errors["idempotencyKey"] = ["Supply one key of 1 to 128 ASCII letters, digits, dots, underscores, or hyphens."];
        }
        if (request.VariantId == Guid.Empty) errors["variantId"] = ["Supply a variant ID."];
        if (request.Quantity is < 1 or > OrderItem.MaximumQuantity) errors["quantity"] = ["Enter a quantity from 1 to 100."];
        if (errors.Count > 0)
        {
            PurchaseTelemetry.RecordAttempt("InvalidRequest", started);
            return Results.ValidationProblem(errors);
        }

        var result = await purchases.BuyAsync(customerId, key!, request, cancellationToken);
        return result.Outcome switch
        {
            PurchaseOutcome.Created => Results.Json(result.Order, statusCode: 201),
            PurchaseOutcome.Replay => Results.Ok(result.Order),
            PurchaseOutcome.Conflict => CatalogHttp.Problem(409, "idempotency_conflict", "This key was used for a different purchase."),
            PurchaseOutcome.SoldOut => CatalogHttp.Problem(409, "sold_out", "The requested quantity is unavailable."),
            PurchaseOutcome.NotFound => CatalogHttp.Problem(404, "not_found", "The variant is unavailable."),
            _ => CatalogHttp.Problem(503, "purchase_temporarily_unavailable", "Purchase temporarily unavailable. Retry with the same key.")
        };
    }
}
