namespace JewelryManager.Api.Data.Entities;

/// <summary>
/// One row per business: the scalar pricing settings. List-like settings (materials, fees,
/// packaging, stages) live in their own tables.
/// </summary>
public class Settings
{
    public Guid Id { get; set; }
    public Guid BusinessId { get; set; }
    public Business Business { get; set; } = null!;

    public decimal LaborHourRate { get; set; }
    public decimal ProfitFloorPercent { get; set; }

    // A customer name starting with this marks a test order (numbered from 500 instead of 1000).
    public string TestOrderPrefix { get; set; } = "בדיקה";

    // VAT is reported every this many months (1 or 2). The rate itself is the "vat" fee of the pricing settings.
    public int VatReportingMonths { get; set; } = 2;

    // An amount always kept in the account, taken off what she can draw.
    public decimal SafetyBuffer { get; set; }

    // The marketing budget suggested for a month: this percent of the sales expected in it.
    public decimal MarketingPercent { get; set; } = 8;

    public DateTime CreatedAt { get; set; }
    public DateTime UpdatedAt { get; set; }
}
