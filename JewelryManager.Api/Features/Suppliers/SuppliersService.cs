using JewelryManager.Api.Auth;
using JewelryManager.Api.Common.Exceptions;
using JewelryManager.Api.Data;
using JewelryManager.Api.Data.Entities;
using JewelryManager.Api.Features.Books;
using JewelryManager.Api.Features.Suppliers.Dtos;
using Microsoft.EntityFrameworkCore;

namespace JewelryManager.Api.Features.Suppliers;

/// <summary>
/// One name per supplier. Every other spelling is an alias, so an invoice, a bank line and a typed name all
/// end at the same supplier. A name nobody has seen becomes a provisional supplier that she confirms or merges.
/// </summary>
public class SuppliersService(AppDbContext db, CurrentUserAccessor tenant)
{
    public async Task<List<SupplierResponse>> ListAsync()
    {
        var businessId = tenant.GetBusinessId();
        var suppliers = await db.Suppliers.AsNoTracking().Where(s => s.BusinessId == businessId).ToListAsync();
        var aliases = await db.SupplierAliases.AsNoTracking().Where(a => a.BusinessId == businessId).ToListAsync();
        var categories = await db.CostCategories.AsNoTracking().Where(c => c.BusinessId == businessId).ToDictionaryAsync(c => c.Id, c => c.Name);
        var stats = await db.Expenses.AsNoTracking()
            .Where(e => e.BusinessId == businessId && e.SupplierId != null)
            .GroupBy(e => e.SupplierId!.Value)
            .Select(g => new { Id = g.Key, Count = g.Count(), Total = g.Sum(e => e.Amount), Last = g.Max(e => e.Date) })
            .ToDictionaryAsync(x => x.Id);

        return suppliers
            .Select(s =>
            {
                var stat = stats.GetValueOrDefault(s.Id);
                return new SupplierResponse(
                    s.Id, s.Name, s.TaxId, s.DefaultCategoryId,
                    s.DefaultCategoryId is { } c ? categories.GetValueOrDefault(c) : null,
                    s.ReceiptExpected, s.IgnoreCharges, s.IsProvisional, s.IsArchived,
                    stat?.Count ?? 0, stat?.Total ?? 0, stat?.Last,
                    aliases.Where(a => a.SupplierId == s.Id && !string.Equals(a.Text, s.Name, StringComparison.OrdinalIgnoreCase))
                        .Select(a => a.Text).OrderBy(t => t).ToList());
            })
            .OrderBy(s => s.IsArchived).ThenByDescending(s => s.IsProvisional).ThenByDescending(s => s.ExpenseCount).ThenBy(s => s.Name)
            .ToList();
    }

    public async Task<SupplierResponse> GetAsync(Guid id)
    {
        await FindAsync(id);
        return (await ListAsync()).First(s => s.Id == id);
    }

    public async Task<SupplierResponse> CreateAsync(SaveSupplierDto dto)
    {
        var businessId = tenant.GetBusinessId();
        var name = Clean(dto.Name);
        var existing = await FindByNameAsync(name);
        if (existing is not null) throw new BadRequestException($"כבר יש ספק בשם \"{existing.Name}\"");

        var supplier = new Supplier { Id = Guid.NewGuid(), BusinessId = businessId, CreatedAt = DateTime.UtcNow };
        await ApplyAsync(supplier, dto);
        db.Suppliers.Add(supplier);
        AddAliasRow(supplier, name, AliasSource.Manual, await KnownKeysAsync());
        await SaveAsync();
        return await GetAsync(supplier.Id);
    }

    public async Task<SupplierResponse> UpdateAsync(Guid id, SaveSupplierDto dto)
    {
        var supplier = await FindAsync(id, tracking: true);
        var name = Clean(dto.Name);
        var other = await FindByNameAsync(name);
        if (other is not null && other.Id != id) throw new BadRequestException($"כבר יש ספק בשם \"{other.Name}\". אפשר לאחד ביניהם");

        await ApplyAsync(supplier, dto);
        supplier.IsProvisional = false;
        AddAliasRow(supplier, name, AliasSource.Manual, await KnownKeysAsync());
        await SaveAsync();
        return await GetAsync(id);
    }

    /// <summary>Moves a supplier to the old ones, or back. Nothing about it is deleted.</summary>
    public async Task ArchiveAsync(Guid id, bool archived)
    {
        var supplier = await FindAsync(id, tracking: true);
        supplier.IsArchived = archived;
        if (archived) supplier.IsProvisional = false;
        await db.SaveChangesAsync();
    }

    /// <summary>She confirms a supplier that was created by itself from a new name.</summary>
    public async Task ConfirmAsync(Guid id)
    {
        var supplier = await FindAsync(id, tracking: true);
        supplier.IsProvisional = false;
        await db.SaveChangesAsync();
    }

    /// <summary>
    /// The sources become the target: their expenses, recurring charges and spellings move to it, and their
    /// names stay as aliases, so the old spelling is recognised from now on. Nothing is deleted but the duplicates.
    /// </summary>
    public async Task<SupplierResponse> MergeAsync(MergeSuppliersDto dto)
    {
        var businessId = tenant.GetBusinessId();
        var target = await FindAsync(dto.TargetId, tracking: true);
        var sourceIds = dto.SourceIds.Where(s => s != target.Id).Distinct().ToList();
        var sources = await db.Suppliers.Where(s => s.BusinessId == businessId && sourceIds.Contains(s.Id)).ToListAsync();
        if (sources.Count == 0) throw new BadRequestException("Choose at least one other supplier");

        await using var tx = await db.Database.BeginTransactionAsync();
        var ids = sources.Select(s => s.Id).ToList();

        await db.Expenses.Where(e => e.BusinessId == businessId && e.SupplierId != null && ids.Contains(e.SupplierId.Value))
            .ExecuteUpdateAsync(s => s.SetProperty(e => e.SupplierId, target.Id));
        await db.ExpectedCharges.Where(c => c.BusinessId == businessId && c.SupplierId != null && ids.Contains(c.SupplierId.Value))
            .ExecuteUpdateAsync(s => s.SetProperty(c => c.SupplierId, target.Id));
        await db.SupplierAliases.Where(a => a.BusinessId == businessId && ids.Contains(a.SupplierId))
            .ExecuteUpdateAsync(s => s.SetProperty(a => a.SupplierId, target.Id));

        // The tax id moves to the target. The sources lose it in a save of their own first: in one save the
        // database may see the target take it while a source still has it, and the unique index refuses that.
        var taxId = target.TaxId ?? sources.Select(s => s.TaxId).FirstOrDefault(t => t is not null);
        foreach (var source in sources) source.TaxId = null;
        await db.SaveChangesAsync();

        target.TaxId = taxId;
        target.DefaultCategoryId ??= sources.Select(s => s.DefaultCategoryId).FirstOrDefault(c => c is not null);
        target.IsProvisional = false;
        await db.SaveChangesAsync();

        db.Suppliers.RemoveRange(sources);
        await db.SaveChangesAsync();
        await tx.CommitAsync();
        db.ChangeTracker.Clear();
        return await GetAsync(target.Id);
    }

    public async Task DeleteAsync(Guid id)
    {
        var businessId = tenant.GetBusinessId();
        var supplier = await FindAsync(id, tracking: true);
        if (await db.Expenses.AnyAsync(e => e.BusinessId == businessId && e.SupplierId == id))
            throw new BadRequestException("לספק יש הוצאות. אפשר לאחד אותו עם ספק אחר במקום למחוק");

        db.Suppliers.Remove(supplier);
        await db.SaveChangesAsync();
    }

    public async Task<SupplierResponse> AddAliasAsync(Guid id, string text)
    {
        var supplier = await FindAsync(id, tracking: true);
        var key = SupplierNames.Key(text);
        if (key.Length == 0) throw new BadRequestException("The name has no letters");

        var taken = await db.SupplierAliases.AsNoTracking()
            .FirstOrDefaultAsync(a => a.BusinessId == supplier.BusinessId && a.Key == key);
        if (taken is not null && taken.SupplierId != id)
        {
            var owner = await db.Suppliers.AsNoTracking().Where(s => s.Id == taken.SupplierId).Select(s => s.Name).FirstAsync();
            throw new BadRequestException($"השם הזה כבר שייך לספק \"{owner}\"");
        }

        AddAliasRow(supplier, text.Trim(), AliasSource.Manual, await KnownKeysAsync());
        await SaveAsync();
        return await GetAsync(id);
    }

    /// <summary>Groups of suppliers whose names look like one supplier written differently. Only a suggestion.</summary>
    public async Task<List<List<SupplierResponse>>> SimilarAsync()
    {
        var all = await ListAsync();
        var keys = all.Select(s => SupplierNames.Key(s.Name)).ToList();
        var businessId = tenant.GetBusinessId();
        var different = (await db.SupplierDistinctPairs.AsNoTracking().Where(p => p.BusinessId == businessId).ToListAsync())
            .Select(p => (p.FirstId, p.SecondId)).ToHashSet();
        bool Dismissed(Guid a, Guid b) => different.Contains(a.CompareTo(b) < 0 ? (a, b) : (b, a));
        var parent = Enumerable.Range(0, all.Count).ToArray();
        int Find(int i) => parent[i] == i ? i : parent[i] = Find(parent[i]);

        for (var i = 0; i < all.Count; i++)
            for (var j = i + 1; j < all.Count; j++)
                if (!Dismissed(all[i].Id, all[j].Id) && (LooksSame(keys[i], keys[j]) || (all[i].TaxId is not null && all[i].TaxId == all[j].TaxId)))
                    parent[Find(i)] = Find(j);

        return Enumerable.Range(0, all.Count).GroupBy(Find)
            .Where(g => g.Count() > 1)
            .Select(g => g.Select(i => all[i]).ToList())
            .ToList();
    }

    public const string KeysRunName = "supplier-keys-v2";

    /// <summary>
    /// Once per business, after the rule for a supplier's key changed (card references are ignored now): every
    /// spelling gets its new key, and suppliers that turn out to have the same key are joined into one (the one
    /// with the most expenses stays, its name without the reference). Expenses and spellings all stay.
    /// </summary>
    public async Task<int> RekeyAsync()
    {
        var businessId = tenant.GetBusinessId();
        if (await db.DataMigrationRuns.AnyAsync(r => r.BusinessId == businessId && r.Name == KeysRunName)) return 0;

        // 1. Suppliers whose spellings now share a key are the same supplier.
        var aliases = await db.SupplierAliases.AsNoTracking().Where(a => a.BusinessId == businessId).ToListAsync();
        var suppliers = await db.Suppliers.AsNoTracking().Where(s => s.BusinessId == businessId).ToListAsync();
        var keyOf = aliases.Select(a => (a.SupplierId, Key: SupplierNames.Key(a.Text)))
            .Concat(suppliers.Select(s => (SupplierId: s.Id, Key: SupplierNames.Key(s.Name))))
            .Where(x => x.Key.Length >= 3).ToList();
        var parent = suppliers.ToDictionary(s => s.Id, s => s.Id);
        Guid Find(Guid id) => parent[id] == id ? id : parent[id] = Find(parent[id]);
        foreach (var group in keyOf.GroupBy(x => x.Key))
        {
            var ids = group.Select(x => x.SupplierId).Where(parent.ContainsKey).Distinct().ToList();
            foreach (var other in ids.Skip(1)) parent[Find(other)] = Find(ids[0]);
        }
        var counts = await db.Expenses.Where(e => e.BusinessId == businessId && e.SupplierId != null)
            .GroupBy(e => e.SupplierId!.Value).Select(g => new { g.Key, Count = g.Count() }).ToDictionaryAsync(x => x.Key, x => x.Count);
        var merged = 0;
        foreach (var family in suppliers.GroupBy(s => Find(s.Id)).Where(g => g.Count() > 1))
        {
            var keep = family.OrderByDescending(s => counts.GetValueOrDefault(s.Id)).ThenBy(s => s.IsProvisional).ThenBy(s => s.CreatedAt).First();
            await MergeAsync(new MergeSuppliersDto(keep.Id, family.Where(s => s.Id != keep.Id).Select(s => s.Id).ToList()));
            merged += family.Count() - 1;
        }

        // 2. One spelling row per key, each with its new key; names lose their reference.
        var rows = await db.SupplierAliases.Where(a => a.BusinessId == businessId).ToListAsync();
        var seen = new HashSet<string>();
        foreach (var row in rows.OrderBy(r => r.Id))
        {
            var key = SupplierNames.Key(row.Text);
            if (key.Length == 0 || !seen.Add(key)) db.SupplierAliases.Remove(row);
        }
        await db.SaveChangesAsync();
        foreach (var row in rows.Where(r => db.Entry(r).State != EntityState.Detached)) row.Key = SupplierNames.Key(row.Text);
        foreach (var supplier in await db.Suppliers.Where(s => s.BusinessId == businessId).ToListAsync())
        {
            var clean = SupplierNames.WithoutReference(supplier.Name);
            if (clean.Length > 0 && clean != supplier.Name) supplier.Name = await FreeNameAsync(clean);
        }
        db.DataMigrationRuns.Add(new DataMigrationRun
        {
            Id = Guid.NewGuid(), BusinessId = businessId, Name = KeysRunName, RanAt = DateTime.UtcNow, Summary = $"{{\"merged\":{merged}}}",
        });
        await db.SaveChangesAsync();
        payeeAliases = null;
        return merged;
    }

    /// <summary>She said these are different suppliers: their names are never suggested together again.</summary>
    public async Task MarkDifferentAsync(List<Guid> ids)
    {
        var businessId = tenant.GetBusinessId();
        var known = await db.Suppliers.Where(s => s.BusinessId == businessId && ids.Contains(s.Id)).Select(s => s.Id).ToListAsync();
        var existing = (await db.SupplierDistinctPairs.Where(p => p.BusinessId == businessId).ToListAsync())
            .Select(p => (p.FirstId, p.SecondId)).ToHashSet();
        for (var i = 0; i < known.Count; i++)
            for (var j = i + 1; j < known.Count; j++)
            {
                var pair = known[i].CompareTo(known[j]) < 0 ? (known[i], known[j]) : (known[j], known[i]);
                if (existing.Add(pair))
                    db.SupplierDistinctPairs.Add(new SupplierDistinctPair { BusinessId = businessId, FirstId = pair.Item1, SecondId = pair.Item2 });
            }
        await db.SaveChangesAsync();
    }

    // ── Resolving a name to a supplier (used by every way an expense comes in) ──

    /// <summary>
    /// The supplier a name (and tax id, when known) belongs to. Unknown: a provisional supplier is created,
    /// so nothing waits for her; it shows in the inbox to confirm or merge. Not saved here.
    /// </summary>
    public async Task<(Supplier? Supplier, bool Created)> ResolveAsync(string? name, string? taxId, AliasSource source)
    {
        var businessId = tenant.GetBusinessId();
        var cleanTax = SupplierNames.TaxId(taxId);
        var key = SupplierNames.Key(name);

        if (cleanTax is not null)
        {
            var byTax = await db.Suppliers.FirstOrDefaultAsync(s => s.BusinessId == businessId && s.TaxId == cleanTax);
            if (byTax is not null)
            {
                byTax.IsArchived = false;
                if (key.Length > 0) AddAliasRow(byTax, name!.Trim(), source, await KnownKeysAsync());
                return (byTax, false);
            }
        }

        if (key.Length == 0) return (null, false);

        var known = await FindByKeyAsync(key);
        if (known is not null)
        {
            // Buying from an old supplier again brings it back to the list.
            known.IsArchived = false;
            if (cleanTax is not null && known.TaxId is null && !await TaxIdTakenAsync(cleanTax)) known.TaxId = cleanTax;
            return (known, false);
        }

        var created = new Supplier
        {
            Id = Guid.NewGuid(), BusinessId = businessId, Name = await FreeNameAsync(Clean(name!)),
            TaxId = cleanTax, IsProvisional = true, CreatedAt = DateTime.UtcNow,
        };
        db.Suppliers.Add(created);
        AddAliasRow(created, name!.Trim(), source, await KnownKeysAsync());
        return (created, true);
    }

    /// <summary>The supplier of a bank line's payee text, by alias, never creating one (bank text is too noisy).</summary>
    public async Task<Supplier?> MatchPayeeAsync(string payee)
    {
        if (SupplierNames.IsGenericPayee(payee)) return null;
        var key = SupplierNames.Key(payee);
        if (key.Length < 3) return null;

        var exact = await FindByKeyAsync(key);
        if (exact is not null) return exact;

        var businessId = tenant.GetBusinessId();
        payeeAliases ??= await db.SupplierAliases.AsNoTracking().Where(a => a.BusinessId == businessId).ToListAsync();
        var owners = payeeAliases.Where(a => SupplierNames.Overlap(key, a.Key)).Select(a => a.SupplierId).Distinct().ToList();
        return owners.Count == 1 ? await db.Suppliers.FirstAsync(s => s.Id == owners[0]) : null;
    }

    /// <summary>Remembers that a bank payee text means this supplier, so the next charge is recognised.</summary>
    public async Task LearnPayeeAsync(Supplier supplier, string payee)
    {
        // "BIT" paid this supplier today and another tomorrow: it is never learned as anyone's name.
        if (SupplierNames.IsGenericPayee(payee)) return;
        AddAliasRow(supplier, payee.Trim(), AliasSource.Bank, await KnownKeysAsync());
    }

    // ── helpers ──

    private static bool LooksSame(string a, string b)
    {
        if (a.Length < 3 || b.Length < 3) return false;
        if (a == b || a.Contains(b) || b.Contains(a)) return true;
        return Math.Min(a.Length, b.Length) >= 5 && EditDistance(a, b) <= 1;
    }

    private static int EditDistance(string a, string b)
    {
        var row = Enumerable.Range(0, b.Length + 1).ToArray();
        for (var i = 1; i <= a.Length; i++)
        {
            var diagonal = row[0];
            row[0] = i;
            for (var j = 1; j <= b.Length; j++)
            {
                var above = row[j];
                row[j] = Math.Min(Math.Min(row[j] + 1, row[j - 1] + 1), diagonal + (a[i - 1] == b[j - 1] ? 0 : 1));
                diagonal = above;
            }
        }
        return row[b.Length];
    }

    // Aliases added in this unit of work are not in the database yet, so their keys are tracked too.
    private async Task<HashSet<string>> KnownKeysAsync()
    {
        var businessId = tenant.GetBusinessId();
        var stored = await db.SupplierAliases.AsNoTracking().Where(a => a.BusinessId == businessId).Select(a => a.Key).ToListAsync();
        var pending = db.ChangeTracker.Entries<SupplierAlias>().Where(e => e.State == EntityState.Added).Select(e => e.Entity.Key);
        return stored.Concat(pending).ToHashSet();
    }

    // The aliases read once per request for matching bank payees (an inbox asks for many lines in a row).
    private List<SupplierAlias>? payeeAliases;

    private void AddAliasRow(Supplier supplier, string text, AliasSource source, HashSet<string> knownKeys)
    {
        payeeAliases = null;
        var key = SupplierNames.Key(text);
        if (key.Length == 0 || !knownKeys.Add(key)) return;
        db.SupplierAliases.Add(new SupplierAlias
        {
            Id = Guid.NewGuid(), BusinessId = supplier.BusinessId, SupplierId = supplier.Id,
            Text = text.Length > 300 ? text[..300] : text, Key = key.Length > 300 ? key[..300] : key, Source = source,
        });
    }

    private async Task<Supplier?> FindByKeyAsync(string key)
    {
        var businessId = tenant.GetBusinessId();
        var pending = db.ChangeTracker.Entries<SupplierAlias>().Where(e => e.State == EntityState.Added && e.Entity.Key == key)
            .Select(e => e.Entity.SupplierId).FirstOrDefault();
        var supplierId = pending != Guid.Empty
            ? pending
            : await db.SupplierAliases.AsNoTracking().Where(a => a.BusinessId == businessId && a.Key == key).Select(a => a.SupplierId).FirstOrDefaultAsync();
        if (supplierId != Guid.Empty) return await db.Suppliers.FirstOrDefaultAsync(s => s.Id == supplierId);

        // A supplier whose own name has this key but no alias row (should not happen, but costs nothing).
        var candidates = await db.Suppliers.Where(s => s.BusinessId == businessId).ToListAsync();
        return candidates.FirstOrDefault(s => SupplierNames.Key(s.Name) == key);
    }

    private async Task<Supplier?> FindByNameAsync(string name)
    {
        var key = SupplierNames.Key(name);
        return key.Length == 0 ? null : await FindByKeyAsync(key);
    }

    private async Task<bool> TaxIdTakenAsync(string taxId)
    {
        var businessId = tenant.GetBusinessId();
        return await db.Suppliers.AnyAsync(s => s.BusinessId == businessId && s.TaxId == taxId);
    }

    // Two different suppliers may share a display name only by accident; the second gets a number.
    private async Task<string> FreeNameAsync(string name)
    {
        var businessId = tenant.GetBusinessId();
        var taken = (await db.Suppliers.AsNoTracking().Where(s => s.BusinessId == businessId).Select(s => s.Name).ToListAsync())
            .Concat(db.ChangeTracker.Entries<Supplier>().Where(e => e.State == EntityState.Added).Select(e => e.Entity.Name))
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        if (!taken.Contains(name)) return name;
        for (var n = 2; ; n++)
            if (!taken.Contains($"{name} ({n})")) return $"{name} ({n})";
    }

    private async Task ApplyAsync(Supplier supplier, SaveSupplierDto dto)
    {
        var taxId = string.IsNullOrWhiteSpace(dto.TaxId) ? null : SupplierNames.TaxId(dto.TaxId)
            ?? throw new BadRequestException("מספר ח.פ./עוסק צריך להכיל 8 עד 10 ספרות");
        if (taxId is not null && taxId != supplier.TaxId && await TaxIdTakenAsync(taxId))
            throw new BadRequestException("כבר יש ספק עם המספר הזה. אפשר לאחד ביניהם");
        if (dto.DefaultCategoryId is { } categoryId
            && !await db.CostCategories.AnyAsync(c => c.Id == categoryId && c.BusinessId == supplier.BusinessId))
            throw new BadRequestException("Unknown category");

        supplier.Name = Clean(dto.Name);
        supplier.TaxId = taxId;
        supplier.DefaultCategoryId = dto.DefaultCategoryId;
        supplier.ReceiptExpected = dto.ReceiptExpected;
        supplier.IgnoreCharges = dto.IgnoreCharges;
    }

    private async Task<Supplier> FindAsync(Guid id, bool tracking = false)
    {
        var businessId = tenant.GetBusinessId();
        var query = tracking ? db.Suppliers : db.Suppliers.AsNoTracking();
        return await query.FirstOrDefaultAsync(s => s.Id == id && s.BusinessId == businessId)
            ?? throw new NotFoundException("Supplier not found");
    }

    private async Task SaveAsync()
    {
        try
        {
            await db.SaveChangesAsync();
        }
        catch (DbUpdateException)
        {
            throw new BadRequestException("השמירה נכשלה: יש כבר ספק עם השם או המספר הזה");
        }
    }

    private static string Clean(string name)
    {
        var text = string.Join(' ', (name ?? "").Split(' ', StringSplitOptions.RemoveEmptyEntries));
        if (text.Length == 0) throw new BadRequestException("A supplier needs a name");
        return text.Length > 100 ? text[..100] : text;
    }
}
