using System.Diagnostics;
using Commerce.Application.Orders;
using Commerce.Domain.Inventory;
using Commerce.Domain.Orders;
using Commerce.Infrastructure.Inventory;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Npgsql;

namespace Commerce.Infrastructure.Orders;

public sealed class PurchaseService(CommerceDbContext database, InventoryStore inventory, RedisAdmission redis,
    AdmissionRecovery recovery, PurchaseSettings settings, [FromKeyedServices("Purchase")] TimeProvider time,
    ILogger<PurchaseService> logger)
{
    public async Task<PurchaseResult> BuyAsync(Guid customerId, string key, PurchaseRequest request, CancellationToken cancellationToken)
    {
        var started = Stopwatch.GetTimestamp();
        using var activity = PurchaseTelemetry.Source.StartActivity("purchase.execute");
        try
        {
            var result = await ExecuteAsync(customerId, key, request, cancellationToken);
            PurchaseTelemetry.RecordAttempt(result.Outcome.ToString(), started);
            return result;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            PurchaseTelemetry.RecordAttempt("Cancelled", started);
            throw;
        }
        catch
        {
            PurchaseTelemetry.RecordAttempt("Failed", started);
            throw;
        }
    }

    private async Task<PurchaseResult> ExecuteAsync(Guid customerId, string key, PurchaseRequest request,
        CancellationToken cancellationToken)
    {
        try
        {
            var decision = await redis.AdmitAsync(customerId, key, request.VariantId, request.Quantity, cancellationToken);
            var result = await ApplyDecision(decision, customerId, key, request, canRefresh: true, cancellationToken);
            if (result is not null) return result;

            // One synchronous repair attempt. Redis and PostgreSQL are never retried in an unbounded loop.
            var repaired = await recovery.RefreshAsync(request.VariantId, cancellationToken);
            if (repaired == RecoveryOutcome.NotFound) return new(PurchaseOutcome.NotFound);
            if (repaired == RecoveryOutcome.Unavailable) return new(PurchaseOutcome.TemporarilyUnavailable);
            decision = await redis.AdmitAsync(customerId, key, request.VariantId, request.Quantity, cancellationToken);
            return await ApplyDecision(decision, customerId, key, request, canRefresh: false, cancellationToken)
                ?? new(PurchaseOutcome.TemporarilyUnavailable);
        }
        catch (Exception error) when (IsDatabaseUnavailable(error))
        {
            logger.LogWarning("Purchase database operation reported a transient failure");
            return await ResolveUncertainAsync(customerId, key, request, cancellationToken);
        }
    }

    private async Task<PurchaseResult?> ApplyDecision(AdmissionDecision decision, Guid customerId, string key,
        PurchaseRequest request, bool canRefresh, CancellationToken cancellationToken)
    {
        if (decision.Outcome is AdmissionOutcome.Admitted or AdmissionOutcome.Duplicate)
        {
            var result = await PersistAsync(customerId, key, request, decision.Generation, cancellationToken);
            if (result.Outcome is PurchaseOutcome.Created or PurchaseOutcome.Replay or PurchaseOutcome.Conflict) return result;

            // A same-key transaction may have committed while this one waited for the inventory row.
            return await FindCommittedAsync(customerId, key, request, cancellationToken)
                ?? (result.Outcome == PurchaseOutcome.TemporarilyUnavailable && canRefresh ? null : result);
        }

        var replay = await FindCommittedAsync(customerId, key, request, cancellationToken);
        if (replay is not null) return replay;
        if (decision.Outcome is AdmissionOutcome.Uncertain or AdmissionOutcome.Unavailable)
        {
            return new(PurchaseOutcome.TemporarilyUnavailable);
        }
        if (decision.Outcome is AdmissionOutcome.Missing or AdmissionOutcome.Stale) return null;

        var state = await (from variant in database.ProductVariants.AsNoTracking()
            join stock in database.Inventory on variant.Id equals stock.VariantId
            join product in database.Products on variant.ProductId equals product.Id
            join category in database.Categories on product.CategoryId equals category.Id
            where variant.Id == request.VariantId && variant.IsActive && product.IsActive && category.IsActive
            select new { stock.AdmissionGeneration, stock.AdmissionRebuildRequired }).SingleOrDefaultAsync(cancellationToken);
        if (state is null) return new(PurchaseOutcome.NotFound);
        return state.AdmissionRebuildRequired || state.AdmissionGeneration != decision.Generation
            ? null : new(PurchaseOutcome.SoldOut);
    }

    private async Task<PurchaseResult> PersistAsync(Guid customerId, string key, PurchaseRequest request, Guid generation,
        CancellationToken cancellationToken)
    {
        try
        {
            return await CommitAsync(customerId, key, request, generation, cancellationToken);
        }
        catch (DbUpdateException error) when (error.InnerException is PostgresException
            { SqlState: PostgresErrorCodes.UniqueViolation, ConstraintName: PurchaseMapping.UniqueCustomerKey })
        {
            return await FindCommittedAsync(customerId, key, request, cancellationToken)
                ?? new(PurchaseOutcome.TemporarilyUnavailable);
        }
    }

    private async Task<PurchaseResult> CommitAsync(Guid customerId, string key, PurchaseRequest request, Guid generation,
        CancellationToken cancellationToken)
    {
        await using var transaction = await database.Database.BeginTransactionAsync(cancellationToken);
        var previous = await FindCommittedAsync(customerId, key, request, cancellationToken);
        if (previous is not null) return previous;

        var reserved = await inventory.ReserveAsync(request.VariantId, request.Quantity, cancellationToken, generation);
        if (reserved.Outcome != InventoryOutcome.Applied)
        {
            return new PurchaseResult(reserved.Outcome switch
            {
                InventoryOutcome.UnavailableVariant => PurchaseOutcome.NotFound,
                InventoryOutcome.InsufficientAvailable => PurchaseOutcome.SoldOut,
                _ => PurchaseOutcome.TemporarilyUnavailable
            });
        }

        PurchaseOrder order;
        try
        {
            // ReserveAsync still holds the catalog share locks. These values cannot change before commit.
            var snapshot = await (from variant in database.ProductVariants.AsNoTracking()
                join product in database.Products on variant.ProductId equals product.Id
                where variant.Id == request.VariantId
                select new PurchaseSnapshot(product.Id, variant.Id, product.Name, product.Description, variant.Sku, variant.Price))
                .SingleAsync(cancellationToken);
            order = new PurchaseOrder(customerId, key, snapshot, request.Quantity, time.GetUtcNow(), settings.ReservationDuration);
            database.Orders.Add(order);
            database.Outbox.Add(OutboxMessage.PaymentRequested(order));
            await database.SaveChangesAsync(cancellationToken);
            cancellationToken.ThrowIfCancellationRequested();
        }
        catch
        {
            PurchaseTelemetry.RecordRollback();
            throw;
        }

        // After handing off COMMIT, an interrupted HTTP request must not cause a second logical purchase.
        await transaction.CommitAsync(CancellationToken.None);
        PurchaseTelemetry.RecordCommit();
        logger.LogInformation("Purchase committed for order {OrderId}", order.Id);
        return new(PurchaseOutcome.Created, ToView(order));
    }

    private async Task<PurchaseResult?> FindCommittedAsync(Guid customerId, string key, PurchaseRequest request,
        CancellationToken cancellationToken)
    {
        var order = await database.Orders.AsNoTracking().Include(row => row.Item).Include(row => row.Reservation)
            .SingleOrDefaultAsync(row => row.CustomerId == customerId && row.IdempotencyKey == key, cancellationToken);
        if (order is null) return null;
        return order.Item.Matches(request.VariantId, request.Quantity)
            ? new(PurchaseOutcome.Replay, ToView(order))
            : new(PurchaseOutcome.Conflict);
    }

    private async Task<PurchaseResult> ResolveUncertainAsync(Guid customerId, string key, PurchaseRequest request,
        CancellationToken cancellationToken)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        deadline.CancelAfter(TimeSpan.FromSeconds(3));
        try
        {
            return await FindCommittedAsync(customerId, key, request, deadline.Token) ?? new(PurchaseOutcome.TemporarilyUnavailable);
        }
        catch (Exception error) when (IsDatabaseUnavailable(error) ||
            (error is OperationCanceledException && !cancellationToken.IsCancellationRequested))
        {
            return new(PurchaseOutcome.TemporarilyUnavailable);
        }
    }

    private static bool IsDatabaseUnavailable(Exception error) => error is NpgsqlException { IsTransient: true }
        or DbUpdateException { InnerException: NpgsqlException { IsTransient: true } }
        or InvalidOperationException { InnerException: NpgsqlException { IsTransient: true } };

    private static OrderView ToView(PurchaseOrder order) => new(order.Id, order.Status, order.Version, order.CreatedAt, order.ExpiresAt,
        new OrderItemView(order.Item.ProductId, order.Item.VariantId, order.Item.ProductName, order.Item.Description,
            order.Item.Sku, order.Item.Quantity, order.Item.UnitPrice, order.Item.Currency), order.Item.Total, order.Reservation.State);
}
