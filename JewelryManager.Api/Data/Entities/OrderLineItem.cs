namespace JewelryManager.Api.Data.Entities;

/// <summary>One line of an order: a frozen copy of the catalog product at the time of the order.</summary>
public class OrderLineItem
{
    public Guid Id { get; set; }
    public Guid BusinessId { get; set; }
    public Guid OrderId { get; set; }
    public Order Order { get; set; } = null!;

    // Link back to the catalog; cleared (not cascaded) if the product is later deleted.
    public Guid? ProductId { get; set; }

    public string Name { get; set; } = string.Empty;
    public string Type { get; set; } = string.Empty;
    public string Material { get; set; } = string.Empty;

    public decimal UnitPrice { get; set; }

    // The catalog's price for this product when the order was made, to tell a deposit from a full payment
    // in the customer message. Null when the line is not tied to a catalog product.
    public decimal? ListPrice { get; set; }

    public int Quantity { get; set; } = 1;

    // Work hours for one piece when the order was made, for the profit calculation later.
    public decimal WorkHours { get; set; }

    // What the material of one piece was expected to cost when the order was made (catalog weight times the
    // metal price, plus the product's additions). Compared with the material actually bought. Null when unknown.
    public decimal? ExpectedMaterialCost { get; set; }

    // A free note about this item (engraving text, size, a request...).
    public string? Note { get; set; }

    // For a line that came from the store: the store's product id, so linking it to a catalog product
    // teaches the system the match. Empty for manual lines.
    public string? ExternalProductId { get; set; }

    public int SortOrder { get; set; }
}
