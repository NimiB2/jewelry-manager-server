namespace JewelryManager.Api.Data.Entities;

/// <summary>
/// A supplier with one fixed name. Every other way its name is written (on an invoice, in the bank, in
/// RiseUp) is a <see cref="SupplierAlias"/> that points here.
/// </summary>
public class Supplier
{
    public Guid Id { get; set; }
    public Guid BusinessId { get; set; }

    public string Name { get; set; } = "";

    // ח.פ. / עוסק מורשה number. When an invoice shows it, the supplier is known for sure.
    public string? TaxId { get; set; }

    // Filled in on a new expense of this supplier.
    public Guid? DefaultCategoryId { get; set; }

    // Bank fees, taxes and the like: no receipt ever comes, so a charge alone is a complete expense.
    public bool ReceiptExpected { get; set; } = true;

    // Charges of this payee are not expenses at all (own transfers, salary draws) and are skipped.
    public bool IgnoreCharges { get; set; }

    // Created by itself from a name nobody had seen; waits in the inbox for her to confirm or merge it.
    public bool IsProvisional { get; set; }

    // An old supplier she no longer buys from: kept (its expenses and spellings stay), only moved out of the
    // way in her lists. A new expense of it brings it back by itself.
    public bool IsArchived { get; set; }

    public DateTime CreatedAt { get; set; }
}

public enum AliasSource
{
    Manual,
    Document,
    Bank,
    WhatsApp,
}

/// <summary>One more way a supplier's name is written. Looked up by its normalized key.</summary>
public class SupplierAlias
{
    public Guid Id { get; set; }
    public Guid BusinessId { get; set; }
    public Guid SupplierId { get; set; }

    public string Text { get; set; } = "";
    public string Key { get; set; } = "";
    public AliasSource Source { get; set; }
}
