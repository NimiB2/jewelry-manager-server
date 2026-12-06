using JewelryManager.Api.Auth;
using JewelryManager.Api.Data;
using JewelryManager.Api.Data.Entities;
using JewelryManager.Api.Features.Books.Dtos;
using JewelryManager.Api.Features.Documents;
using Microsoft.EntityFrameworkCore;

namespace JewelryManager.Api.Features.Books;

/// <summary>The check screen of the move to the new books, for the signed-in business.</summary>
public class BooksMaintenanceService(AppDbContext db, CurrentUserAccessor tenant, LegacyBooksImporter importer, DocumentsService documents)
{
    public Task<MigrationStatusResponse> StatusAsync() => importer.StatusAsync(tenant.GetBusinessId());

    public async Task<MigrationStatusResponse> RunAsync()
    {
        var businessId = tenant.GetBusinessId();
        await importer.RunAsync(businessId);
        await importer.FillHashesAsync(businessId);
        return await importer.StatusAsync(businessId);
    }

    public async Task<MigrationStatusResponse> AdoptLooseFilesAsync()
    {
        var businessId = tenant.GetBusinessId();
        await importer.AdoptLooseFilesAsync(businessId);
        await importer.FillHashesAsync(businessId);
        return await importer.StatusAsync(businessId);
    }

    /// <summary>
    /// Reads copied receipts again with the invoice reader (one AI call each), to fill the VAT, the invoice
    /// number and the supplier's tax id the first model never kept. A few at a time, so she controls the cost.
    /// </summary>
    public async Task<int> ReReadAsync(int max)
    {
        var businessId = tenant.GetBusinessId();
        var batch = await db.Documents
            .Where(d => d.BusinessId == businessId && d.Source == DocumentSource.Legacy && d.ReadStatus == DocumentReadStatus.NotRead)
            .OrderByDescending(d => d.DocumentDate).Take(Math.Clamp(max, 1, 50)).ToListAsync();

        var done = 0;
        foreach (var document in batch)
        {
            var read = await documents.ReReadAsync(document);
            if (read is null) continue;
            done++;

            var expenseIds = await db.ExpenseDocuments.Where(l => l.DocumentId == document.Id).Select(l => l.ExpenseId).ToListAsync();
            var linked = await db.Expenses.Where(e => expenseIds.Contains(e.Id)).ToListAsync();
            foreach (var expense in linked.Where(e => e.VatAmount is null && document.Currency == "ILS" && document.VatAmount is not null && document.VatAmount <= e.Amount))
                expense.VatAmount = document.VatAmount;

            var supplierIds = linked.Where(e => e.SupplierId != null).Select(e => e.SupplierId!.Value).Distinct().ToList();
            if (document.SupplierTaxId is { } taxId && supplierIds.Count == 1
                && !await db.Suppliers.AnyAsync(s => s.BusinessId == businessId && s.TaxId == taxId))
            {
                var supplier = await db.Suppliers.FirstAsync(s => s.Id == supplierIds[0]);
                supplier.TaxId ??= taxId;
            }
            await db.SaveChangesAsync();
        }
        return done;
    }
}
