namespace JewelryManager.Api.Data.Entities;

/// <summary>
/// Two suppliers she said are different ones, so their similar names are never suggested for merging again.
/// The smaller id is always first, so a pair is stored once.
/// </summary>
public class SupplierDistinctPair
{
    public Guid BusinessId { get; set; }
    public Guid FirstId { get; set; }
    public Guid SecondId { get; set; }
}
