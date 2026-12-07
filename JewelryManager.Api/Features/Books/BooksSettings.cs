using JewelryManager.Api.Data;
using JewelryManager.Api.Data.Entities;
using Microsoft.EntityFrameworkCore;

namespace JewelryManager.Api.Features.Books;

/// <summary>The settings the books read. The VAT rate is the one the prices are built with.</summary>
public static class BooksSettings
{
    /// <summary>The VAT rate as a fraction (0.18), from the "vat" fee of the pricing settings.</summary>
    public static async Task<decimal> VatRateAsync(AppDbContext db, Guid businessId)
    {
        var percent = await db.FeeItems.AsNoTracking()
            .Where(f => f.BusinessId == businessId && f.Key == FeeKeys.Vat)
            .Select(f => (decimal?)f.Percent)
            .FirstOrDefaultAsync();
        return (percent ?? 0) / 100m;
    }

    public static async Task<decimal> MarketingPercentAsync(AppDbContext db, Guid businessId) =>
        await db.Settings.AsNoTracking().Where(s => s.BusinessId == businessId).Select(s => (decimal?)s.MarketingPercent).FirstOrDefaultAsync() ?? 8;

    public static async Task<(int VatReportingMonths, decimal SafetyBuffer)> ScalarsAsync(AppDbContext db, Guid businessId)
    {
        var row = await db.Settings.AsNoTracking()
            .Where(s => s.BusinessId == businessId)
            .Select(s => new { s.VatReportingMonths, s.SafetyBuffer })
            .FirstOrDefaultAsync();
        return (row?.VatReportingMonths ?? 2, row?.SafetyBuffer ?? 0);
    }
}
