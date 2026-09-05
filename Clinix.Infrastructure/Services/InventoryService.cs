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

    public InventoryService(ClinixDbContext db)
        {
        _db = db;
        }

    public async Task<InventoryItem> AddItemAsync(InventoryItem item)
        {
        _db.InventoryItems.Add(item);
        await _db.SaveChangesAsync();
        return item;
        }

    public async Task<InventoryItem> UpdateItemAsync(InventoryItem item)
        {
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
        => await _db.InventoryItems.AsNoTracking().OrderBy(i => i.Name).ToListAsync();

    public Task<InventoryItem?> GetItemByIdAsync(int itemId)
        => _db.InventoryItems.FirstOrDefaultAsync(i => i.Id == itemId);

    public Task<InventoryTransaction> StockInAsync(int itemId, int quantity, string user, string? description = null)
        => MoveStockAsync(itemId, quantity, "IN", user, description);

    public Task<InventoryTransaction> StockOutAsync(int itemId, int quantity, string user, string? description = null)
        => MoveStockAsync(itemId, -quantity, "OUT", user, description);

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
        int itemId, int delta, string transactionType, string user, string? description)
        {
        if (delta == 0)
            throw new ArgumentException("Quantity must be non-zero.", nameof(delta));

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
                        $"Insufficient stock for item {itemId}: {-delta} requested.")
                    : new KeyNotFoundException($"Inventory item {itemId} not found.");
                }

            var transaction = new InventoryTransaction
                {
                InventoryItemId = itemId,
                TransactionType = transactionType,
                Quantity = Math.Abs(delta),
                Description = description,
                CreatedBy = user
                };

            _db.InventoryTransactions.Add(transaction);
            await _db.SaveChangesAsync();
            await tx.CommitAsync();

            return transaction;
        });
        }

    public async Task DeleteItemAsync(int itemId)
        {
        var item = await _db.InventoryItems.FindAsync(itemId)
            ?? throw new KeyNotFoundException($"Inventory item {itemId} not found.");

        _db.InventoryItems.Remove(item);
        await _db.SaveChangesAsync();
        }
    }
