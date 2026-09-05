using System;
using System.Collections.Generic;

namespace Clinix.Domain.Entities.Inventory;

/// <summary>
/// Represents an inventory item (medicine, equipment, consumable)
/// </summary>
public class InventoryItem
    {
    public int Id { get; set; }
    public string Name { get; set; } = string.Empty;
    public string Type { get; set; } = string.Empty; // Medicine, Equipment, Consumable
    public string Category { get; set; } = string.Empty; // Analgesic, Surgical, etc.
    public string Unit { get; set; } = string.Empty; // Tablets, Bottles, Pieces
    public int MinStock { get; set; } = 0; 
    public string StockLocation { get; set; } = "Main Store";
    public int CurrentStock { get; set; } = 0;
    public DateTime CreatedAt { get; set; } = DateTime.UtcNow;
    public DateTime UpdatedAt { get; set; } = DateTime.UtcNow;
    public ICollection<InventoryTransaction> Transactions { get; set; } = new List<InventoryTransaction>();

    /// <summary>Optimistic concurrency token; EF throws DbUpdateConcurrencyException on a lost update.</summary>
    public byte[] RowVersion { get; set; } = Array.Empty<byte>();
    }

