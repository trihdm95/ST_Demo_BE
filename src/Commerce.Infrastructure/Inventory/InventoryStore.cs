using System.Data;
using System.Diagnostics.Metrics;
using System.Linq.Expressions;
using Commerce.Application.Catalog;
using Commerce.Application.Inventory;
using Commerce.Domain.Inventory;
using Microsoft.EntityFrameworkCore;

namespace Commerce.Infrastructure.Inventory;

public sealed class InventoryStore(CommerceDbContext database, TimeProvider clock)
{
    public const string MeterName = "Commerce.Inventory";
    private static readonly Meter Meter = new(MeterName);
    private static readonly Counter<long> Operations = Meter.CreateCounter<long>("commerce.inventory.operations");
    private static readonly Expression<Func<InventoryStock, InventoryView>> View = stock =>
        new InventoryView(stock.VariantId, stock.OnHand, stock.Reserved, stock.Version, stock.UpdatedAt, null, null);

    public Task<InventoryView?> FindAsync(Guid variantId, CancellationToken cancellationToken) => database.Inventory.AsNoTracking()
        .Where(stock => stock.VariantId == variantId).Select(View).SingleOrDefaultAsync(cancellationToken);

    public async Task<InventoryPage> ListAsync(Guid? productId, CatalogPage page, CancellationToken cancellationToken)
    {
        var stock = database.Inventory.AsNoTracking();
        if (productId is { } id)
        {
            stock = stock.Where(row => database.ProductVariants.Any(variant => variant.Id == row.VariantId && variant.ProductId == id));
        }

        await using var transaction = await database.Database.BeginTransactionAsync(IsolationLevel.RepeatableRead, cancellationToken);
        var count = await stock.CountAsync(cancellationToken);
        var items = await (from row in stock
            join variant in database.ProductVariants on row.VariantId equals variant.Id
            join product in database.Products on variant.ProductId equals product.Id
            orderby row.VariantId
            select new InventoryView(row.VariantId, row.OnHand, row.Reserved, row.Version, row.UpdatedAt, variant.Sku, product.Name))
            .Skip(page.Offset).Take(page.Size).ToArrayAsync(cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        return new InventoryPage(items, page.Number, page.Size, count);
    }

    public Task<ProductAvailability?> AvailabilityAsync(Guid productId, CancellationToken cancellationToken) =>
        database.Products.AsNoTracking().Where(product => product.Id == productId && product.IsActive && product.Category.IsActive)
            .Select(product => new ProductAvailability(product.Id, (
                from variant in product.Variants
                join stock in database.Inventory on variant.Id equals stock.VariantId
                where variant.IsActive
                orderby variant.Id
                select new VariantAvailability(variant.Id, stock.OnHand - stock.Reserved, stock.Version)).ToArray()))
            .SingleOrDefaultAsync(cancellationToken);

    public Task<InventoryChange> AdjustAsync(Guid variantId, int delta, IReadOnlyCollection<long> expectedVersions,
        CancellationToken cancellationToken) => ChangeAsync("adjust", variantId, (stock, now) =>
            expectedVersions.Contains(stock.Version) ? stock.Adjust(delta, now) : InventoryOutcome.VersionConflict, cancellationToken);

    public Task<InventoryChange> ReserveAsync(Guid variantId, int quantity, CancellationToken cancellationToken,
        Guid? admissionGeneration = null) => ChangeAsync("reserve", variantId, (stock, now) =>
        admissionGeneration is { } generation && (stock.AdmissionRebuildRequired || stock.AdmissionGeneration != generation)
            ? InventoryOutcome.StaleAdmission : stock.Reserve(quantity, now), cancellationToken,
        requireEligibleVariant: true, admittedInRedis: admissionGeneration.HasValue);

    public Task<InventoryChange> ReleaseAsync(Guid variantId, int quantity, CancellationToken cancellationToken) =>
        ChangeAsync("release", variantId, (stock, now) => stock.Release(quantity, now), cancellationToken);

    public Task<InventoryChange> ConfirmAsync(Guid variantId, int quantity, CancellationToken cancellationToken) =>
        ChangeAsync("confirm", variantId, (stock, now) => stock.Confirm(quantity, now), cancellationToken);

    private async Task<InventoryChange> ChangeAsync(string operation, Guid variantId,
        Func<InventoryStock, DateTimeOffset, InventoryOutcome> apply, CancellationToken cancellationToken, bool requireEligibleVariant = false,
        bool admittedInRedis = false)
    {
        await using var ownedTransaction = database.Database.CurrentTransaction is null
            ? await database.Database.BeginTransactionAsync(IsolationLevel.ReadCommitted, cancellationToken)
            : null;
        var query = requireEligibleVariant ? LockEligibleStock(variantId)
            : database.Inventory.FromSql($"SELECT * FROM inventory WHERE variant_id = {variantId} FOR UPDATE");
        var stock = await query.AsNoTracking().SingleOrDefaultAsync(cancellationToken);
        if (stock is null) return Record(operation, requireEligibleVariant ? InventoryOutcome.UnavailableVariant : InventoryOutcome.NotFound);
        var version = stock.Version;
        var available = stock.Available;

        var outcome = apply(stock, clock.GetUtcNow());
        if (outcome != InventoryOutcome.Applied) return Record(operation, outcome);

        var rebuildRequired = stock.AdmissionRebuildRequired || (!admittedInRedis && stock.Available != available);
        var rows = await database.Inventory.Where(row => row.VariantId == variantId && row.Version == version)
            .ExecuteUpdateAsync(update => update.SetProperty(row => row.OnHand, stock.OnHand)
                .SetProperty(row => row.Reserved, stock.Reserved).SetProperty(row => row.Version, stock.Version)
                .SetProperty(row => row.UpdatedAt, stock.UpdatedAt)
                .SetProperty(row => row.AdmissionRebuildRequired, rebuildRequired), cancellationToken);
        if (rows != 1) throw new InvalidOperationException("The locked inventory row did not update.");
        if (ownedTransaction is not null) await ownedTransaction.CommitAsync(cancellationToken);
        return Record(operation, outcome, new InventoryView(variantId, stock.OnHand, stock.Reserved, stock.Version, stock.UpdatedAt));
    }

    private IQueryable<InventoryStock> LockEligibleStock(Guid variantId) => database.Inventory.FromSql($"""
        WITH eligible AS MATERIALIZED (
            SELECT variant.id
            FROM categories AS category
            JOIN products AS product ON product.category_id = category.id
            JOIN product_variants AS variant ON variant.product_id = product.id
            WHERE variant.id = {variantId} AND category.is_active AND product.is_active AND variant.is_active
            FOR SHARE OF category, product, variant
        )
        SELECT stock.* FROM eligible JOIN inventory AS stock ON stock.variant_id = eligible.id
        FOR UPDATE OF stock
        """);

    private static InventoryChange Record(string operation, InventoryOutcome outcome, InventoryView? view = null)
    {
        Operations.Add(1, new KeyValuePair<string, object?>("operation", operation),
            new KeyValuePair<string, object?>("outcome", outcome.ToString()));
        return new InventoryChange(outcome, view);
    }
}
