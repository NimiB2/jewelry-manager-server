using System.Text.Json;
using JewelryManager.Api.Auth;
using JewelryManager.Api.Data;
using JewelryManager.Api.Data.Entities;
using JewelryManager.Api.Features.Books.Dtos;
using JewelryManager.Api.Features.Categories;
using JewelryManager.Api.Features.Documents;
using JewelryManager.Api.Features.Invoices;
using JewelryManager.Api.Features.Suppliers;
using Microsoft.EntityFrameworkCore;

namespace JewelryManager.Api.Features.Books;

/// <summary>
/// Brings a business from the first expenses model into the books, once. Only reads the old tables: every
/// old expense that has a receipt file becomes a <see cref="Document"/> (same stored file, never moved) and
/// a new <see cref="Expense"/>. Old expenses without a file stay where they are, untouched. It also seeds
/// categories, copies active recurring series as expected charges, ties bank lines of copied expenses, and
/// records the payments of orders that were clearly paid.
/// </summary>
public class LegacyBooksImporter(AppDbContext db, IInvoiceStorage storage, ILogger<LegacyBooksImporter> log)
{
    public const string RunName = "books-v1";

    public async Task<bool> RunAsync(Guid businessId)
    {
        if (await db.DataMigrationRuns.AnyAsync(r => r.BusinessId == businessId && r.Name == RunName)) return false;

        var strategy = db.Database.CreateExecutionStrategy();
        await strategy.ExecuteAsync(async () =>
        {
            await using var tx = await db.Database.BeginTransactionAsync();
            var summary = await CopyAsync(businessId);
            db.DataMigrationRuns.Add(new DataMigrationRun
            {
                Id = Guid.NewGuid(), BusinessId = businessId, Name = RunName, RanAt = DateTime.UtcNow,
                Summary = JsonSerializer.Serialize(summary),
            });
            await db.SaveChangesAsync();
            await tx.CommitAsync();
            log.LogInformation("Books copied for business {Business}: {Summary}", businessId, JsonSerializer.Serialize(summary));
        });
        db.ChangeTracker.Clear();
        return true;
    }

    private async Task<Dictionary<string, int>> CopyAsync(Guid businessId)
    {
        var now = DateTime.UtcNow;

        // Categories: her old expense types, each in the bucket its group meant, then the defaults.
        var types = await db.ExpenseTypes.AsNoTracking().Where(t => t.BusinessId == businessId).OrderBy(t => t.SortOrder).ToListAsync();
        var categories = await db.CostCategories.Where(c => c.BusinessId == businessId).ToListAsync();
        var order = categories.Count;
        foreach (var type in types.Where(t => !categories.Any(c => string.Equals(c.Name, t.Name, StringComparison.OrdinalIgnoreCase))))
        {
            var category = new CostCategory
            {
                Id = Guid.NewGuid(), BusinessId = businessId, Name = type.Name.Length > 100 ? type.Name[..100] : type.Name,
                Bucket = CategoryDefaults.BucketForGroup(type.GroupName, type.Name), SortOrder = order++,
            };
            categories.Add(category);
            db.CostCategories.Add(category);
        }
        await db.SaveChangesAsync();
        await CategoryDefaults.EnsureAsync(db, businessId);
        await db.SaveChangesAsync();
        categories = await db.CostCategories.Where(c => c.BusinessId == businessId).ToListAsync();
        Guid? CategoryFor(string? typeName) =>
            typeName is null ? null : categories.FirstOrDefault(c => string.Equals(c.Name, typeName.Trim(), StringComparison.OrdinalIgnoreCase))?.Id;

        // Suppliers: one per spelling key (the same name with or without "בע״מ" is one supplier). No guessing beyond that.
        var suppliers = await db.Suppliers.Where(s => s.BusinessId == businessId).ToListAsync();
        var keys = await db.SupplierAliases.Where(a => a.BusinessId == businessId).ToDictionaryAsync(a => a.Key, a => a.SupplierId);
        Guid? SupplierFor(string? name)
        {
            var key = SupplierNames.Key(name);
            if (key.Length == 0) return null;
            if (keys.TryGetValue(key, out var id)) return id;

            var clean = name!.Trim();
            var display = clean.Length > 100 ? clean[..100] : clean;
            if (suppliers.Any(s => string.Equals(s.Name, display, StringComparison.OrdinalIgnoreCase))) display = $"{display[..Math.Min(display.Length, 95)]} (2)";
            var supplier = new Supplier { Id = Guid.NewGuid(), BusinessId = businessId, Name = display, CreatedAt = now };
            suppliers.Add(supplier);
            db.Suppliers.Add(supplier);
            db.SupplierAliases.Add(new SupplierAlias
            {
                Id = Guid.NewGuid(), BusinessId = businessId, SupplierId = supplier.Id,
                Text = clean.Length > 300 ? clean[..300] : clean, Key = key.Length > 300 ? key[..300] : key, Source = AliasSource.Document,
            });
            keys[key] = supplier.Id;
            return supplier.Id;
        }

        // Every old expense with a receipt file: the file becomes a document, the row a new expense.
        var legacy = await db.LegacyExpenses.AsNoTracking()
            .Where(e => e.BusinessId == businessId && e.InvoiceStoredName != null)
            .OrderBy(e => e.Date).ToListAsync();
        var copied = await db.Expenses.Where(e => e.BusinessId == businessId && e.LegacyExpenseId != null)
            .Select(e => e.LegacyExpenseId!.Value).ToListAsync();
        var newIdByLegacy = new Dictionary<Guid, Guid>();
        foreach (var old in legacy.Where(e => !copied.Contains(e.Id)))
        {
            var extension = Path.GetExtension(old.InvoiceStoredName!);
            var document = new Document
            {
                Id = Guid.NewGuid(), BusinessId = businessId, StoredName = old.InvoiceStoredName!,
                FileName = old.InvoiceFileName ?? old.InvoiceStoredName!,
                ContentType = old.InvoiceContentType ?? DocumentFiles.ContentTypes.GetValueOrDefault(extension, "application/octet-stream"),
                SupplierName = old.Supplier, Total = old.Amount, DocumentDate = old.Date,
                Description = old.Description.Length > 300 ? old.Description[..300] : old.Description,
                Source = DocumentSource.Legacy, ReadStatus = DocumentReadStatus.NotRead, LegacyExpenseId = old.Id,
                UploadedAt = old.CreatedAt == default ? now : old.CreatedAt,
            };
            var expense = new Expense
            {
                Id = Guid.NewGuid(), BusinessId = businessId, Date = old.Date, Amount = old.Amount,
                Description = old.Description, Notes = old.Notes, SupplierId = SupplierFor(old.Supplier),
                CategoryId = CategoryFor(old.TypeName), OrderId = old.OrderId, LegacyExpenseId = old.Id,
                CreatedAt = old.CreatedAt == default ? now : old.CreatedAt, UpdatedAt = now,
            };
            db.Documents.Add(document);
            db.Expenses.Add(expense);
            db.ExpenseDocuments.Add(new ExpenseDocument { ExpenseId = expense.Id, DocumentId = document.Id, BusinessId = businessId, Amount = old.Amount });
            newIdByLegacy[old.Id] = expense.Id;
        }
        await db.SaveChangesAsync();

        // Bank lines: a line of a copied expense is tied to its new expense; a line of an old expense that was
        // not copied goes back to waiting, so it is decided again in the new books (its old link is kept).
        var lines = await db.StatementLines.Where(l => l.BusinessId == businessId
            && (l.Status == StatementLineStatus.Matched || l.Status == StatementLineStatus.Created)).ToListAsync();
        var tied = 0;
        foreach (var line in lines)
        {
            if (line.ExpenseId is { } oldId && newIdByLegacy.TryGetValue(oldId, out var newId))
            {
                db.ExpenseStatementLines.Add(new ExpenseStatementLine { ExpenseId = newId, StatementLineId = line.Id, BusinessId = businessId, Amount = line.Amount });
                line.Status = StatementLineStatus.Matched;
                tied++;
            }
            else
            {
                line.Status = StatementLineStatus.Pending;
            }
        }
        await db.SaveChangesAsync();

        // Active recurring series become expected charges, starting at their last occurrence.
        var series = await db.LegacyRecurringExpenses.AsNoTracking().Where(r => r.BusinessId == businessId && r.IsActive).ToListAsync();
        var chargeBySeries = new Dictionary<Guid, Guid>();
        foreach (var s in series)
        {
            var last = s.NextDate.AddMonths(-Math.Max(1, s.EveryMonths));
            var charge = new ExpectedCharge
            {
                Id = Guid.NewGuid(), BusinessId = businessId, Description = s.Description, Amount = s.Amount,
                EveryMonths = Math.Max(1, s.EveryMonths), DayOfMonth = Math.Clamp(s.DayOfMonth, 1, 31),
                StartDate = new DateOnly(last.Year, last.Month, 1), SupplierId = SupplierFor(s.Supplier),
                CategoryId = CategoryFor(s.TypeName), CreatedAt = now,
            };
            db.ExpectedCharges.Add(charge);
            chargeBySeries[s.Id] = charge.Id;
        }
        await db.SaveChangesAsync();
        foreach (var old in legacy.Where(e => e.SeriesId is not null && newIdByLegacy.ContainsKey(e.Id) && chargeBySeries.ContainsKey(e.SeriesId!.Value)))
        {
            var chargeId = chargeBySeries[old.SeriesId!.Value];
            var newId = newIdByLegacy[old.Id];
            await db.Expenses.Where(e => e.Id == newId).ExecuteUpdateAsync(x => x.SetProperty(e => e.ExpectedChargeId, chargeId));
        }

        // Payments: a store order arrived paid; a finished order of hers was paid by the time it was done.
        var paidOrders = await db.OrderPayments.Where(p => p.BusinessId == businessId && p.OrderId != null).Select(p => p.OrderId!.Value).Distinct().ToListAsync();
        var booked = db.Incomes.Where(i => i.BusinessId == businessId && i.OrderId != null).Select(i => i.OrderId!.Value);
        var orders = await db.Orders.AsNoTracking()
            .Where(o => o.BusinessId == businessId && !o.IsDeleted && !o.IsPendingApproval && booked.Contains(o.Id) && !paidOrders.Contains(o.Id)
                && (o.Source == OrderSource.Shopify || o.Status == OrderStatus.Completed) && o.FinalAmount > 0)
            .ToListAsync();
        foreach (var o in orders)
        {
            var store = o.Source == OrderSource.Shopify;
            db.OrderPayments.Add(new OrderPayment
            {
                Id = Guid.NewGuid(), BusinessId = businessId, OrderId = o.Id,
                OrderLabel = string.IsNullOrWhiteSpace(o.Customer) ? $"הזמנה {o.Number}" : $"הזמנה {o.Number} · {o.Customer}",
                // The order date, like the income: a completion date can be the day a batch of old orders was imported.
                Date = o.Date, Amount = o.FinalAmount, Kind = PaymentKind.Full,
                Method = store ? PaymentMethod.Store : PaymentMethod.Other, IsAutomatic = true,
                Note = store ? null : "נרשם אוטומטית: הזמנה שהושלמה לפני מעבר הספרים", CreatedAt = now,
            });
        }
        await db.SaveChangesAsync();

        return new Dictionary<string, int>
        {
            ["legacyExpensesWithFile"] = legacy.Count,
            ["expensesCopied"] = newIdByLegacy.Count,
            ["suppliers"] = suppliers.Count,
            ["categories"] = categories.Count,
            ["bankLinesTied"] = tied,
            ["bankLinesReopened"] = lines.Count - tied,
            ["recurringCopied"] = chargeBySeries.Count,
            ["paymentsRecorded"] = orders.Count,
        };
    }

    /// <summary>
    /// Computes the hashes of documents that have none, then marks expenses whose receipt is the very same
    /// file as another's as possible doubles (she decides; nothing is merged here). Returns how many were hashed.
    /// </summary>
    public async Task<int> FillHashesAsync(Guid businessId, int max = 500)
    {
        var missing = await db.Documents.Where(d => d.BusinessId == businessId && d.FileHash == null).Take(max).ToListAsync();
        var hashed = 0;
        foreach (var document in missing)
            if (await DocumentsService.FillHashAsync(document, storage)) hashed++;
        await db.SaveChangesAsync();

        var groups = (await db.Documents.AsNoTracking().Where(d => d.BusinessId == businessId && d.FileHash != null).ToListAsync())
            .GroupBy(d => d.FileHash).Where(g => g.Count() > 1).ToList();
        foreach (var group in groups)
        {
            var docIds = group.OrderBy(d => d.UploadedAt).Select(d => d.Id).ToList();
            var links = await db.ExpenseDocuments.AsNoTracking().Where(l => docIds.Contains(l.DocumentId)).ToListAsync();
            var first = links.Where(l => l.DocumentId == docIds[0]).Select(l => (Guid?)l.ExpenseId).FirstOrDefault()
                ?? links.Select(l => (Guid?)l.ExpenseId).FirstOrDefault();
            if (first is null) continue;
            var others = links.Select(l => l.ExpenseId).Where(id => id != first).Distinct().ToList();
            await db.Expenses.Where(e => others.Contains(e.Id) && e.PossibleDuplicateOfId == null)
                .ExecuteUpdateAsync(s => s.SetProperty(e => e.PossibleDuplicateOfId, first));
        }
        return hashed;
    }

    public async Task<MigrationStatusResponse> StatusAsync(Guid businessId)
    {
        var run = await db.DataMigrationRuns.AsNoTracking().FirstOrDefaultAsync(r => r.BusinessId == businessId && r.Name == RunName);
        var legacyWithFile = await db.LegacyExpenses.AsNoTracking().Where(e => e.BusinessId == businessId && e.InvoiceStoredName != null)
            .Select(e => e.InvoiceStoredName!).ToListAsync();
        var documents = await db.Documents.AsNoTracking().Where(d => d.BusinessId == businessId).ToListAsync();
        var onDisk = (await storage.ListAsync(businessId)).ToHashSet();
        var known = documents.Select(d => d.StoredName).Concat(legacyWithFile).ToHashSet();
        var missing = documents.Where(d => !onDisk.Contains(d.StoredName)).Select(d => d.FileName).ToList();

        return new MigrationStatusResponse(
            run is not null, run?.RanAt, run?.Summary,
            await db.LegacyExpenses.CountAsync(e => e.BusinessId == businessId),
            legacyWithFile.Count,
            documents.Count(d => d.LegacyExpenseId != null),
            await db.Expenses.CountAsync(e => e.BusinessId == businessId && e.LegacyExpenseId != null),
            documents.Count,
            documents.Count(d => d.FileHash == null),
            documents.Count(d => d.ReadStatus == DocumentReadStatus.NotRead),
            onDisk.Count,
            missing.Count,
            onDisk.Count(name => !known.Contains(name)),
            missing.Take(30).ToList());
    }

    /// <summary>Files on disk that nothing points to (from a failed save, for example) become documents to place.</summary>
    public async Task<int> AdoptLooseFilesAsync(Guid businessId)
    {
        var onDisk = await storage.ListAsync(businessId);
        var known = (await db.Documents.AsNoTracking().Where(d => d.BusinessId == businessId).Select(d => d.StoredName).ToListAsync())
            .Concat(await db.LegacyExpenses.AsNoTracking().Where(e => e.BusinessId == businessId && e.InvoiceStoredName != null).Select(e => e.InvoiceStoredName!).ToListAsync())
            .ToHashSet();
        var adopted = 0;
        foreach (var name in onDisk.Where(n => !known.Contains(n)))
        {
            var extension = Path.GetExtension(name);
            if (!DocumentFiles.ContentTypes.TryGetValue(extension, out var type)) continue;
            db.Documents.Add(new Document
            {
                Id = Guid.NewGuid(), BusinessId = businessId, StoredName = name, FileName = name, ContentType = type,
                Source = DocumentSource.Legacy, ReadStatus = DocumentReadStatus.NotRead, UploadedAt = DateTime.UtcNow,
            });
            adopted++;
        }
        await db.SaveChangesAsync();
        return adopted;
    }
}

/// <summary>At start-up, brings every business into the books once, then fills missing file hashes.</summary>
public class BooksStartupWorker(IServiceScopeFactory scopes, ILogger<BooksStartupWorker> log) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        try
        {
            using var scope = scopes.CreateScope();
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            var importer = scope.ServiceProvider.GetRequiredService<LegacyBooksImporter>();
            var tenant = scope.ServiceProvider.GetRequiredService<CurrentUserAccessor>();
            var suppliers = scope.ServiceProvider.GetRequiredService<SuppliersService>();
            foreach (var businessId in await db.Businesses.AsNoTracking().Select(b => b.Id).ToListAsync(stoppingToken))
            {
                await importer.RunAsync(businessId);
                await importer.FillHashesAsync(businessId);
                tenant.UseBusiness(businessId);
                await suppliers.RekeyAsync();
            }
        }
        catch (Exception ex)
        {
            // The app keeps running; the check screen shows the copy did not happen and can start it again.
            log.LogError(ex, "Copying the books failed");
        }
    }
}
