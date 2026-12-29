using Clinix.Application.Security;
using Clinix.Application.Services;
using Clinix.Application.Interfaces.Functionalities;
using Clinix.Domain.Entities.Inventory;
using Clinix.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;

namespace Clinix.Infrastructure.Services;

/// <summary>Raised when a stock movement cannot be satisfied from the balance on hand.</summary>
public sealed class InsufficientStockException : Exception
    {
    public InsufficientStockException(string message) : base(message) { }
    }

public class InventoryService : IInventoryService
    {
    private readonly ClinixDbContext _db;
    private readonly AccessGuard _guard;

    public InventoryService(ClinixDbContext db, AccessGuard guard)
        {
        _db = db;
        _guard = guard;
        }

    public async Task<InventoryItem> AddItemAsync(InventoryItem item)
        {
        await RequirePharmacyAsync();
        Validate(item);
        if (item.CurrentStock < 0) throw new BusinessRuleException("Opening stock cannot be negative.");

        _db.InventoryItems.Add(item);
        await _db.SaveChangesAsync();
        return item;
        }

    public async Task<InventoryItem> UpdateItemAsync(InventoryItem item)
        {
        await RequirePharmacyAsync();
        Validate(item);

        var existing = await _db.InventoryItems.FindAsync(item.Id)
            ?? throw new KeyNotFoundException($"Inventory item {item.Id} not found.");

        existing.Name = item.Name;
        existing.Type = item.Type;
        existing.Category = item.Category;
        existing.Unit = item.Unit;
        existing.MinStock = item.MinStock;
        existing.StockLocation = item.StockLocation;
        existing.UpdatedAt = DateTime.UtcNow;

        await _db.SaveChangesAsync();
        return existing;
        }

    public async Task<IEnumerable<InventoryItem>> GetInventoryAsync()
        {
        await _guard.RequireAnyRoleAsync(default, Roles.Admin, Roles.Staff);
        return await _db.InventoryItems.AsNoTracking().OrderBy(i => i.Name).ToListAsync();
        }

    public async Task<InventoryItem?> GetItemByIdAsync(int itemId)
        {
        await RequirePharmacyAsync();
        return await _db.InventoryItems.AsNoTracking().FirstOrDefaultAsync(i => i.Id == itemId);
        }

    public Task<InventoryTransaction> StockInAsync(int itemId, int quantity, string? description = null)
        => MoveStockAsync(itemId, quantity, isInbound: true, description);

    public Task<InventoryTransaction> StockOutAsync(int itemId, int quantity, string? description = null)
        => MoveStockAsync(itemId, quantity, isInbound: false, description);

    /// <summary>
    /// Applies a stock movement and records the ledger entry atomically.
    ///
    /// The balance is changed with a single conditional UPDATE rather than
    /// read-modify-write, so two concurrent dispensers cannot both observe
    /// enough stock and both decrement it. The "stock >= @qty" guard lives in
    /// the WHERE clause, and a zero row count means another transaction won
    /// the race - which surfaces as InsufficientStockException, not a silent
    /// negative balance.
    /// </summary>
    private async Task<InventoryTransaction> MoveStockAsync(
        int itemId, int quantity, bool isInbound, string? description)
        {
        // The direction comes from the method called, never from the sign. A
        // negative "stock out" would otherwise add stock under an OUT entry.
        if (quantity <= 0)
            throw new BusinessRuleException("Quantity must be at least 1.");

        var actor = await RequirePharmacyAsync();
        var delta = isInbound ? quantity : -quantity;

        var strategy = _db.Database.CreateExecutionStrategy();

        return await strategy.ExecuteAsync(async () =>
        {
            _db.ChangeTracker.Clear();

            await using var tx = await _db.Database.BeginTransactionAsync();

            // Guard only applies to outbound movement; inbound can always proceed.
            var rowsAffected = delta < 0
                ? await _db.Database.ExecuteSqlInterpolatedAsync($@"
                    UPDATE [InventoryItems]
                    SET [CurrentStock] = [CurrentStock] + {delta},
                        [UpdatedAt]    = {DateTime.UtcNow}
                    WHERE [Id] = {itemId} AND [CurrentStock] >= {-delta}")
                : await _db.Database.ExecuteSqlInterpolatedAsync($@"
                    UPDATE [InventoryItems]
                    SET [CurrentStock] = [CurrentStock] + {delta},
                        [UpdatedAt]    = {DateTime.UtcNow}
                    WHERE [Id] = {itemId}");

            if (rowsAffected == 0)
                {
                var exists = await _db.InventoryItems.AnyAsync(i => i.Id == itemId);

                throw exists
                    ? new InsufficientStockException(
                        "There is not enough stock for that quantity.")
                    : new KeyNotFoundException($"Inventory item {itemId} not found.");
                }

            var transaction = new InventoryTransaction
                {
                InventoryItemId = itemId,
                TransactionType = isInbound ? "IN" : "OUT",
                Quantity = quantity,
                Description = description,
                CreatedBy = actor.Name
                };

            _db.InventoryTransactions.Add(transaction);
            await _db.SaveChangesAsync();
            await tx.CommitAsync();

            return transaction;
        });
        }

    public async Task DeleteItemAsync(int itemId)
        {
        await RequirePharmacyAsync();

        // The ledger must outlive the item, so an item with history stays.
        if (await _db.InventoryTransactions.AnyAsync(t => t.InventoryItemId == itemId))
            throw new BusinessRuleException("This item has stock movements on record, so it cannot be deleted.");

        var item = await _db.InventoryItems.FindAsync(itemId)
            ?? throw new KeyNotFoundException($"Inventory item {itemId} not found.");

        _db.InventoryItems.Remove(item);
        await _db.SaveChangesAsync();
        }

    private Task<Actor> RequirePharmacyAsync()
        => _guard.RequireAnyRoleAsync(default, Roles.Admin, Roles.Chemist);

    private static void Validate(InventoryItem item)
        {
        if (string.IsNullOrWhiteSpace(item.Name)) throw new BusinessRuleException("Item name is required.");
        if (item.MinStock < 0) throw new BusinessRuleException("Minimum stock cannot be negative.");
        }
    }
