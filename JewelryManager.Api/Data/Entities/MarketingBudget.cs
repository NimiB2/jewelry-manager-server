namespace JewelryManager.Api.Data.Entities;

/// <summary>The amount she decided to spend on marketing in one month ("2026-12").</summary>
public class MarketingBudget
{
    public Guid Id { get; set; }
    public Guid BusinessId { get; set; }

    public string Month { get; set; } = "";
    public decimal Amount { get; set; }
}
