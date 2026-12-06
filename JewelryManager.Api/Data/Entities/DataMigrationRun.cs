namespace JewelryManager.Api.Data.Entities;

/// <summary>A one-time data job that already ran, so it is never run twice, with what it did.</summary>
public class DataMigrationRun
{
    public Guid Id { get; set; }
    public Guid BusinessId { get; set; }

    public string Name { get; set; } = "";
    public DateTime RanAt { get; set; }

    // A short report (counts), shown on the check screen.
    public string Summary { get; set; } = "";
}
