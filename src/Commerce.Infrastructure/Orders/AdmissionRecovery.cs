using Commerce.Domain.Inventory;
using Microsoft.EntityFrameworkCore;
using StackExchange.Redis;

namespace Commerce.Infrastructure.Orders;

public enum RecoveryOutcome { Ready, Rebuilt, NotFound, Unavailable }

public sealed class AdmissionRecovery(CommerceDbContext database, RedisAdmission redis, PurchaseSettings settings)
{
    public async Task<RecoveryOutcome> RefreshAsync(Guid variantId, CancellationToken cancellationToken)
    {
        using var trace = PurchaseTelemetry.Source.StartActivity("purchase.admission.refresh");
        RecoveryOutcome outcome;
        try
        {
            outcome = await RefreshLockedAsync(variantId, cancellationToken);
        }
        catch (Exception error) when (error is RedisConnectionException or RedisTimeoutException)
        {
            outcome = RecoveryOutcome.Unavailable;
        }

        trace?.SetTag("outcome", outcome.ToString());
        PurchaseTelemetry.RecordRecovery(outcome.ToString());
        return outcome;
    }

    public async Task<Guid?> SweepAsync(Guid? after, CancellationToken cancellationToken)
    {
        var query = database.Inventory.AsNoTracking();
        if (after is { } cursor) query = query.Where(row => row.VariantId.CompareTo(cursor) > 0);
        var stock = await query.OrderBy(row => row.VariantId).Take(64)
            .Select(row => new { row.VariantId, row.AdmissionGeneration, row.AdmissionRebuildRequired })
            .ToArrayAsync(cancellationToken);
        foreach (var row in stock)
        {
            if (!row.AdmissionRebuildRequired)
            {
                var gate = await redis.InspectAsync(row.VariantId, cancellationToken);
                if (gate.Matches(row.AdmissionGeneration)) continue;
            }

            var result = await RefreshAsync(row.VariantId, cancellationToken);
            if (result == RecoveryOutcome.Unavailable) return after;
        }
        return stock.Length == 64 ? stock[^1].VariantId : null;
    }

    private async Task<RecoveryOutcome> RefreshLockedAsync(Guid variantId, CancellationToken cancellationToken)
    {
        await using var transaction = await database.Database.BeginTransactionAsync(cancellationToken);
        var stock = await database.Inventory.FromSql($"SELECT * FROM inventory WHERE variant_id = {variantId} FOR UPDATE")
            .AsNoTracking().SingleOrDefaultAsync(cancellationToken);
        if (stock is null) return RecoveryOutcome.NotFound;
        var observed = await redis.InspectAsync(variantId, cancellationToken);
        if (!stock.AdmissionRebuildRequired && observed.Matches(stock.AdmissionGeneration)) return RecoveryOutcome.Ready;

        var generation = Guid.NewGuid();
        if (!await redis.ReplaceAsync(variantId, observed, generation, stock.Available, settings.GateLifetime, cancellationToken))
        {
            return RecoveryOutcome.Unavailable;
        }

        await database.Inventory.Where(row => row.VariantId == variantId).ExecuteUpdateAsync(update => update
            .SetProperty(row => row.AdmissionGeneration, generation).SetProperty(row => row.AdmissionRebuildRequired, false),
            cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        return RecoveryOutcome.Rebuilt;
    }
}
