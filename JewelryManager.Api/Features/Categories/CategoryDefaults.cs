using JewelryManager.Api.Data;
using JewelryManager.Api.Data.Entities;
using Microsoft.EntityFrameworkCore;

namespace JewelryManager.Api.Features.Categories;

/// <summary>The categories a business starts with, one or more per bucket. She can rename, add and remove them.</summary>
public static class CategoryDefaults
{
    public const string VatPayment = "תשלום מע\"מ";

    private static readonly (string Name, CostBucket Bucket, bool IsVat)[] Defaults =
    [
        ("חומרי גלם", CostBucket.OrderCosts, false),
        ("יציקה ושיבוץ", CostBucket.OrderCosts, false),
        ("אריזה ומשלוח", CostBucket.Operations, false),
        ("תוכנות ומנויים", CostBucket.Operations, false),
        ("עמלות", CostBucket.Operations, false),
        ("ציוד וכלים", CostBucket.Operations, false),
        ("שיווק ופרסום", CostBucket.Marketing, false),
        ("מקדמות מס וביטוח לאומי", CostBucket.Authorities, false),
        (VatPayment, CostBucket.Authorities, true),
    ];

    /// <summary>Adds the defaults whose name is not there yet. Not saved here.</summary>
    public static async Task EnsureAsync(AppDbContext db, Guid businessId)
    {
        var existing = await db.CostCategories.Where(c => c.BusinessId == businessId).ToListAsync();
        var names = existing.Select(c => c.Name).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var next = existing.Count == 0 ? 0 : existing.Max(c => c.SortOrder) + 1;

        // Only one category settles VAT; if she already has one, the default is not added again.
        var hasVat = existing.Any(c => c.IsVatPayment);
        foreach (var (name, bucket, isVat) in Defaults)
        {
            if (names.Contains(name) || (isVat && hasVat)) continue;
            db.CostCategories.Add(new CostCategory
            {
                Id = Guid.NewGuid(), BusinessId = businessId, Name = name, Bucket = bucket, IsVatPayment = isVat, SortOrder = next++,
            });
        }
    }

    /// <summary>The bucket a first-model group name most likely meant.</summary>
    public static CostBucket BucketForGroup(string? group, string? type)
    {
        var text = $"{group} {type}";
        if (text.Contains("הזמנ") || text.Contains("חומר") || text.Contains("יציק") || text.Contains("שיבוץ") || text.Contains("אבנ") || text.Contains("זהב") || text.Contains("כסף"))
            return CostBucket.OrderCosts;
        if (text.Contains("שיווק") || text.Contains("פרסום") || text.Contains("קידום"))
            return CostBucket.Marketing;
        if (text.Contains("מס") && (text.Contains("מקדמ") || text.Contains("ביטוח לאומי") || text.Contains("מע\"מ") || text.Contains("מע״מ")))
            return CostBucket.Authorities;
        return CostBucket.Operations;
    }
}
