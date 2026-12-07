using System.Text.Json;
using JewelryManager.Api.Auth;
using JewelryManager.Api.Data;
using JewelryManager.Api.Data.Entities;
using JewelryManager.Api.Features.Books.Dtos;
using Microsoft.EntityFrameworkCore;

namespace JewelryManager.Api.Features.Books;

/// <summary>
/// A clean start for the expenses: only the expenses that have a receipt stay, and the bank, card and RiseUp
/// lines go, so she can bring them in again from one source and let them match from scratch. Receipts,
/// suppliers, categories, recurring payments, salary draws and income are never touched. What is removed is
/// written first, in full, to a run record, so nothing is lost without a trace.
/// </summary>
public class FreshStartService(AppDbContext db, CurrentUserAccessor tenant)
{
    public const string RunPrefix = "fresh-start-";

    public async Task<FreshStartPreviewResponse> PreviewAsync()
    {
        var businessId = tenant.GetBusinessId();
        var withReceipt = db.ExpenseDocuments.Where(l => l.BusinessId == businessId).Select(l => l.ExpenseId);
        return new FreshStartPreviewResponse(
            await db.Expenses.CountAsync(e => e.BusinessId == businessId && withReceipt.Contains(e.Id)),
            await db.Expenses.CountAsync(e => e.BusinessId == businessId && !withReceipt.Contains(e.Id)),
            await db.StatementLines.CountAsync(l => l.BusinessId == businessId),
            await db.Documents.CountAsync(d => d.BusinessId == businessId),
            await db.DataMigrationRuns.Where(r => r.BusinessId == businessId && r.Name.StartsWith(RunPrefix)).MaxAsync(r => (DateTime?)r.RanAt));
    }

    public async Task<FreshStartPreviewResponse> ApplyAsync()
    {
        var businessId = tenant.GetBusinessId();
        var strategy = db.Database.CreateExecutionStrategy();
        await strategy.ExecuteAsync(async () =>
        {
            await using var tx = await db.Database.BeginTransactionAsync();
            var withReceipt = db.ExpenseDocuments.Where(l => l.BusinessId == businessId).Select(l => l.ExpenseId);

            // The record of what goes, before it goes.
            var removed = await db.Expenses.AsNoTracking()
                .Where(e => e.BusinessId == businessId && !withReceipt.Contains(e.Id))
                .Select(e => new { e.Id, e.Date, e.Amount, e.VatAmount, e.Description, e.Notes, e.SupplierId, e.CategoryId, e.OrderId, e.ExpectedChargeId })
                .ToListAsync();
            var lines = await db.StatementLines.AsNoTracking()
                .Where(l => l.BusinessId == businessId)
                .Select(l => new { l.Id, l.Source, l.Date, l.Amount, l.Description, l.Status })
                .ToListAsync();
            db.DataMigrationRuns.Add(new DataMigrationRun
            {
                Id = Guid.NewGuid(), BusinessId = businessId, Name = $"{RunPrefix}{DateTime.UtcNow:yyyyMMddHHmmss}", RanAt = DateTime.UtcNow,
                Summary = JsonSerializer.Serialize(new { removedExpenses = removed, removedLines = lines }),
            });
            await db.SaveChangesAsync();

            await db.ExpenseStatementLines.Where(l => l.BusinessId == businessId).ExecuteDeleteAsync();
            // A salary she took stays; only its link to the bank line goes (the line comes back with the next import).
            await db.OwnerDraws.Where(d => d.BusinessId == businessId && d.StatementLineId != null)
                .ExecuteUpdateAsync(s => s.SetProperty(d => d.StatementLineId, (Guid?)null));
            await db.Expenses.Where(e => e.BusinessId == businessId && e.PossibleDuplicateOfId != null)
                .ExecuteUpdateAsync(s => s.SetProperty(e => e.PossibleDuplicateOfId, (Guid?)null));
            await db.Expenses.Where(e => e.BusinessId == businessId && !withReceipt.Contains(e.Id)).ExecuteDeleteAsync();
            await db.StatementLines.Where(l => l.BusinessId == businessId).ExecuteDeleteAsync();
            await db.StatementFiles.Where(f => f.BusinessId == businessId).ExecuteDeleteAsync();

            await tx.CommitAsync();
        });
        return await PreviewAsync();
    }
}
