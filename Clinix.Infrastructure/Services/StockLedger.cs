using Clinix.Domain.Entities.Inventory;
using Clinix.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;

namespace Clinix.Infrastructure.Services;

/// <summary>
/// The one way stock changes, shared by manual movements and dispensing.
///
/// The balance is changed with a single conditional UPDATE rather than
/// read-modify-write, so two concurrent dispensers cannot both observe enough
/// stock and both decrement it. The "stock >= quantity" guard lives in the
/// WHERE clause, and a zero row count means another transaction won the race -
/// which surfaces as InsufficientStockException, not a silent negative balance.
/// </summary>
internal static class StockLedger
    {
    /// <summary>Changes the balance and stages the ledger entry. The caller saves and commits.</summary>
    public static async Task<InventoryTransaction> MoveAsync(
        ClinixDbContext db, int itemId, int quantity, bool isInbound, string? description, string by, CancellationToken ct)
        {
        if (db.Database.CurrentTransaction is null)
            throw new InvalidOperationException("The balance and its ledger entry must share a transaction.");

        var rowsAffected = isInbound
            ? await db.Database.ExecuteSqlInterpolatedAsync($@"
                UPDATE [InventoryItems]
                SET [CurrentStock] = [CurrentStock] + {quantity}, [UpdatedAt] = {DateTime.UtcNow}
                WHERE [Id] = {itemId}", ct)
            : await db.Database.ExecuteSqlInterpolatedAsync($@"
                UPDATE [InventoryItems]
                SET [CurrentStock] = [CurrentStock] - {quantity}, [UpdatedAt] = {DateTime.UtcNow}
                WHERE [Id] = {itemId} AND [CurrentStock] >= {quantity}", ct);

        if (rowsAffected == 0)
            throw await db.InventoryItems.AnyAsync(i => i.Id == itemId, ct)
                ? new InsufficientStockException("There is not enough stock for that quantity.")
                : new KeyNotFoundException("That inventory item no longer exists.");

        var transaction = new InventoryTransaction
            {
            InventoryItemId = itemId,
            TransactionType = isInbound ? "IN" : "OUT",
            Quantity = quantity,
            Description = description,
            CreatedBy = by
            };
        db.InventoryTransactions.Add(transaction);
        return transaction;
        }
    }
