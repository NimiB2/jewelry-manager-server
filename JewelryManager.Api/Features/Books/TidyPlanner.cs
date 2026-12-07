namespace JewelryManager.Api.Features.Books;

// ── What the tidy-up looks at: the books as they are, already read from the database ──

public record TidyExpense(
    Guid Id, DateOnly Date, decimal Amount, Guid? SupplierId, Guid? CategoryId,
    bool PaidOutsideBank, bool NoReceiptNeeded, bool HasReceipt, bool HasCharge, Guid? PossibleDuplicateOfId);

/// <summary>
/// An open bank or card charge, with the supplier its payee text already belongs to (never a new one). Generic:
/// the payee is a payment app or a transfer (BIT, PayBox), so it says nothing about who was paid.
/// </summary>
public record TidyCharge(Guid Id, DateOnly Date, decimal Amount, Guid? SupplierId, bool Generic = false);

public record TidySupplier(Guid Id, Guid? DefaultCategoryId, bool ReceiptExpected, bool IgnoreCharges, bool IsProvisional);

public record TidyInput(
    List<TidyExpense> Expenses, List<TidyCharge> Charges, List<TidySupplier> Suppliers, HashSet<Guid> VatPaymentCategories);

// ── What it would do ──

public record TidyPlan(
    // An expense without a category gets its supplier's usual one.
    List<(Guid ExpenseId, Guid CategoryId)> CategoryFills,
    // A supplier without a usual category learns the one most of its expenses have.
    List<(Guid SupplierId, Guid CategoryId)> SupplierDefaults,
    // An open charge joins the one expense it pays.
    List<(Guid ChargeId, Guid ExpenseId)> ChargeLinks,
    // A BIT or PayBox charge joins the one expense of exactly its amount, a few days apart, that no other such charge fits.
    List<(Guid ChargeId, Guid ExpenseId)> TransferLinks,
    // The same payment written twice (once from the receipt, once from the bank): the bank copy joins the receipt one.
    List<(Guid RemoveId, Guid KeepId)> Merges,
    // A charge of a known supplier with no expense at all becomes one (waiting for its receipt).
    List<(Guid ChargeId, Guid SupplierId)> ExpensesFromCharges,
    // Charges of a supplier marked "not an expense" (her own transfers) are filed away.
    List<Guid> IgnoredCharges,
    // Left for her: charges whose payee is not any known supplier, and charges that fit more than one expense.
    int ChargesUnknownPayee,
    int ChargesAmbiguous);

/// <summary>
/// The one-time tidy-up of the books, worked out without touching them. Everything it would do is safe to do
/// alone: a link is made only when exactly one charge fits exactly one expense (in both directions), a supplier
/// is never created or merged, a receipt is never removed, and anything unclear stays a question for her.
/// </summary>
public static class TidyPlanner
{
    // A supplier's usual category is learned only from a clear majority of at least this many expenses.
    public const int MinExpensesToLearn = 2;
    public const decimal MajorityToLearn = 0.75m;

    // Around a charge with no expense, an expense of the same supplier this close in amount may still be its
    // payment (a foreign currency, a price change): then a new expense is not made, she is asked instead.
    private const decimal NearAmountPercent = 5;

    // A transfer by app is paid on the day of the purchase or close to it; the receipt carries that day.
    public const int TransferDays = 7;

    public static TidyPlan Plan(TidyInput input)
    {
        var suppliers = input.Suppliers.ToDictionary(s => s.Id);

        // 1. Categories.
        var defaults = new Dictionary<Guid, Guid>();
        var learned = new List<(Guid, Guid)>();
        foreach (var supplier in input.Suppliers)
        {
            if (supplier.DefaultCategoryId is { } known && !input.VatPaymentCategories.Contains(known))
            {
                defaults[supplier.Id] = known;
                continue;
            }
            var counted = input.Expenses
                .Where(e => e.SupplierId == supplier.Id && e.CategoryId is { } c && !input.VatPaymentCategories.Contains(c))
                .GroupBy(e => e.CategoryId!.Value).Select(g => (Category: g.Key, Count: g.Count())).OrderByDescending(g => g.Count).ToList();
            var total = counted.Sum(c => c.Count);
            if (total < MinExpensesToLearn || counted[0].Count < total * MajorityToLearn) continue;
            defaults[supplier.Id] = counted[0].Category;
            learned.Add((supplier.Id, counted[0].Category));
        }
        var fills = input.Expenses
            .Where(e => e.CategoryId is null && e.SupplierId is { } s && defaults.ContainsKey(s))
            .Select(e => (e.Id, defaults[e.SupplierId!.Value])).ToList();

        // 2. Charges that are the payment of an expense already written: one to one, or not at all.
        var ignored = new List<Guid>();
        var unknown = 0;
        var candidates = new Dictionary<Guid, List<TidyExpense>>();
        var waiting = input.Expenses.Where(e => !e.HasCharge && !e.PaidOutsideBank && e.SupplierId is not null).ToList();
        foreach (var charge in input.Charges.Where(c => !c.Generic))
        {
            if (charge.SupplierId is not { } supplierId) { unknown++; continue; }
            if (suppliers.TryGetValue(supplierId, out var s) && s.IgnoreCharges) { ignored.Add(charge.Id); continue; }
            candidates[charge.Id] = waiting
                .Where(e => e.SupplierId == supplierId && BankMatching.AmountsFit(e.Amount, charge.Amount) && BankMatching.DatesFit(e.Date, charge.Date))
                .ToList();
        }
        var wanted = candidates.Values.SelectMany(c => c).GroupBy(e => e.Id).ToDictionary(g => g.Key, g => g.Count());
        var links = candidates
            .Where(c => c.Value.Count == 1 && wanted[c.Value[0].Id] == 1)
            .Select(c => (c.Key, c.Value[0].Id)).ToList();
        var linkedExpenses = links.Select(l => l.Item2).ToHashSet();

        // 2b. BIT and PayBox: no name to go by, so only an exact amount a few days apart, one to one.
        var generic = input.Charges.Where(c => c.Generic).ToList();
        var transferFits = generic.ToDictionary(c => c.Id, c => waiting
            .Where(e => !linkedExpenses.Contains(e.Id) && BankMatching.AmountsFit(e.Amount, c.Amount)
                && Math.Abs(e.Date.DayNumber - c.Date.DayNumber) <= TransferDays)
            .ToList());
        var transferWanted = transferFits.Values.SelectMany(f => f).GroupBy(e => e.Id).ToDictionary(g => g.Key, g => g.Count());
        var transfers = transferFits
            .Where(f => f.Value.Count == 1 && transferWanted[f.Value[0].Id] == 1)
            .Select(f => (f.Key, f.Value[0].Id)).ToList();
        foreach (var t in transfers) linkedExpenses.Add(t.Item2);
        var transferLeft = generic.Count - transfers.Count;

        // 3. A charge of a known supplier that no expense explains: it becomes the expense, unless something
        //    near it might be its payment after all.
        var fromCharges = new List<(Guid, Guid)>();
        var ambiguous = 0;
        foreach (var (chargeId, fits) in candidates)
        {
            if (links.Any(l => l.Item1 == chargeId)) continue;
            if (fits.Count > 0) { ambiguous++; continue; }
            var charge = input.Charges.First(c => c.Id == chargeId);
            var supplier = suppliers[charge.SupplierId!.Value];
            var near = input.Expenses.Any(e => e.SupplierId == supplier.Id && !e.HasCharge && !e.PaidOutsideBank
                && BankMatching.DatesFit(e.Date, charge.Date) && BankMatching.AmountsFit(e.Amount, charge.Amount, NearAmountPercent));
            if (near || supplier.IsProvisional) { ambiguous++; continue; }
            fromCharges.Add((chargeId, supplier.Id));
        }

        // 4. The same payment written twice: one copy with the receipt and no charge, one with the charge and no
        //    receipt. Joined only when each has exactly one twin.
        var withReceipt = input.Expenses.Where(e => e.HasReceipt && !e.HasCharge && !e.PaidOutsideBank && e.SupplierId is not null && !linkedExpenses.Contains(e.Id)).ToList();
        var fromBank = input.Expenses.Where(e => e.HasCharge && !e.HasReceipt && e.SupplierId is not null).ToList();
        bool Twins(TidyExpense a, TidyExpense b) =>
            a.SupplierId == b.SupplierId && BankMatching.AmountsFit(a.Amount, b.Amount) && BankMatching.DatesFit(a.Date, b.Date);
        var merges = new List<(Guid, Guid)>();
        foreach (var bank in fromBank)
        {
            var twins = withReceipt.Where(r => Twins(r, bank)).ToList();
            if (twins.Count != 1) continue;
            if (fromBank.Count(b => Twins(twins[0], b)) != 1) continue;
            merges.Add((bank.Id, twins[0].Id));
        }

        return new TidyPlan(fills, learned, links, transfers, merges, fromCharges, ignored, unknown + transferLeft, ambiguous);
    }
}
