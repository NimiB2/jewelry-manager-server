namespace JewelryManager.Api.Data.Entities;

/// <summary>The places money goes. Every category of hers belongs to exactly one of them.</summary>
public enum CostBucket
{
    // Materials, casting, setting... what the orders themselves cost.
    OrderCosts,
    // Running the business: software, fees, packaging, studio.
    Operations,
    // Promoting the business: ads, photography, fairs.
    Marketing,
    // Tax advances, national insurance, VAT payments.
    Authorities,
    // Tools and machines that last for years. The accountant spreads them over years (depreciation);
    // on her screens they are money spent in the month they were paid.
    Equipment,
}

/// <summary>One of her expense categories, and the bucket it counts under.</summary>
public class CostCategory
{
    public Guid Id { get; set; }
    public Guid BusinessId { get; set; }

    public string Name { get; set; } = "";
    public CostBucket Bucket { get; set; }

    // A VAT payment to the tax authority. It settles a VAT period and is not counted as a cost of that month.
    public bool IsVatPayment { get; set; }

    public int SortOrder { get; set; }
}
