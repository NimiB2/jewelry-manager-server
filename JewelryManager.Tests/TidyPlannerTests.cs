using JewelryManager.Api.Features.Books;

namespace JewelryManager.Tests;

/// <summary>The tidy-up plan on invented books: it does only what is certain and leaves the rest as a question.</summary>
public class TidyPlannerTests
{
    private static readonly Guid Stones = Guid.NewGuid();
    private static readonly Guid Software = Guid.NewGuid();
    private static readonly Guid Transfers = Guid.NewGuid();
    private static readonly Guid Materials = Guid.NewGuid();
    private static readonly Guid Vat = Guid.NewGuid();

    private static DateOnly D(int m, int d) => new(2030, m, d);

    private static TidyExpense E(Guid? supplier, decimal amount, DateOnly date, Guid? category = null, bool receipt = false, bool charge = false) =>
        new(Guid.NewGuid(), date, amount, supplier, category, false, false, receipt, charge, null);

    private static TidyCharge C(Guid? supplier, decimal amount, DateOnly date) => new(Guid.NewGuid(), date, amount, supplier);

    private static List<TidySupplier> Suppliers(Guid? stonesDefault = null) =>
    [
        new(Stones, stonesDefault, true, false, false),
        new(Software, null, true, false, false),
        new(Transfers, null, true, true, false),
    ];

    private static TidyPlan Plan(List<TidyExpense> expenses, List<TidyCharge> charges, List<TidySupplier>? suppliers = null) =>
        TidyPlanner.Plan(new TidyInput(expenses, charges, suppliers ?? Suppliers(), [Vat]));

    [Fact]
    public void AnExpenseWithoutCategory_TakesWhatMostOfItsSupplierExpensesHave()
    {
        var empty = E(Stones, 100, D(1, 5));
        var plan = Plan([E(Stones, 50, D(1, 1), Materials), E(Stones, 60, D(2, 1), Materials), E(Stones, 70, D(3, 1), Materials), empty], []);
        Assert.Contains((Stones, Materials), plan.SupplierDefaults);
        Assert.Contains((empty.Id, Materials), plan.CategoryFills);
    }

    [Fact]
    public void ACategory_IsNotLearned_WithoutAClearMajority_NorFromVatPayments()
    {
        var plan = Plan([E(Stones, 50, D(1, 1), Materials), E(Stones, 60, D(2, 1), Software), E(Stones, 70, D(3, 1)),
            E(Software, 10, D(1, 1), Vat), E(Software, 10, D(2, 1), Vat), E(Software, 10, D(3, 1))], []);
        Assert.Empty(plan.SupplierDefaults);
        Assert.Empty(plan.CategoryFills);
    }

    [Fact]
    public void AChargeJoinsItsExpense_OnlyWhenEachHasExactlyOneMatch()
    {
        var receipt = E(Stones, 300, D(4, 2), receipt: true);
        var charge = C(Stones, 300, D(4, 3));
        Assert.Contains((charge.Id, receipt.Id), Plan([receipt], [charge]).ChargeLinks);

        // Two receipts of the same amount in the month and one charge: which one is it? She is asked.
        var plan = Plan([receipt, E(Stones, 300, D(4, 20), receipt: true)], [charge]);
        Assert.Empty(plan.ChargeLinks);
        Assert.Equal(1, plan.ChargesAmbiguous);
    }

    [Fact]
    public void AChargeOfAnotherSupplierOrAnotherAmount_IsNotLinked()
    {
        var receipt = E(Stones, 300, D(4, 2), receipt: true);
        var plan = Plan([receipt], [C(Software, 300, D(4, 3)), C(Stones, 310, D(4, 3))]);
        Assert.Empty(plan.ChargeLinks);
    }

    [Fact]
    public void AChargeOfAnUnknownPayee_StaysAQuestion_AndNoSupplierIsMade()
    {
        var plan = Plan([], [C(null, 80, D(5, 1))]);
        Assert.Equal(1, plan.ChargesUnknownPayee);
        Assert.Empty(plan.ExpensesFromCharges);
    }

    [Fact]
    public void AChargeOfAKnownSupplierWithNoExpense_BecomesOne_UnlessSomethingNearMightBeIt()
    {
        var alone = C(Software, 49, D(6, 1));
        Assert.Contains((alone.Id, Software), Plan([], [alone]).ExpensesFromCharges);

        // A receipt of 50 the same month may be this 49 charge (a price change): not created, she is asked.
        var plan = Plan([E(Software, 50, D(6, 2), receipt: true)], [alone]);
        Assert.Empty(plan.ExpensesFromCharges);
        Assert.Equal(1, plan.ChargesAmbiguous);
    }

    [Fact]
    public void ChargesOfAnIgnoredPayee_AreFiledAway()
    {
        var mine = C(Transfers, 1000, D(7, 1));
        Assert.Contains(mine.Id, Plan([], [mine]).IgnoredCharges);
    }

    [Fact]
    public void ThePaymentWrittenTwice_KeepsTheCopyWithTheReceipt()
    {
        var fromReceipt = E(Stones, 450, D(8, 10), receipt: true);
        var fromBank = E(Stones, 450, D(8, 12), charge: true);
        Assert.Contains((fromBank.Id, fromReceipt.Id), Plan([fromReceipt, fromBank], []).Merges);

        // Two receipt copies that could be the bank one: nothing is joined.
        var plan = Plan([fromReceipt, fromBank, E(Stones, 450, D(8, 25), receipt: true)], []);
        Assert.Empty(plan.Merges);
    }

    [Theory]
    [InlineData("העברה ב BIT בנה\"פ", true)]
    [InlineData("PAYBOX ", true)]
    [InlineData("תשלום בביט", true)]
    [InlineData("ספק חוטים לדוגמה", false)]
    [InlineData("BITUACH LEUMI", false)]
    public void PaymentApps_AreNeverASupplierName(string payee, bool generic) =>
        Assert.Equal(generic, SupplierNames.IsGenericPayee(payee));

    [Fact]
    public void ABitTransfer_JoinsTheOneExpenseOfItsExactAmount_AFewDaysApart()
    {
        var receipt = E(Stones, 958, D(9, 12), receipt: true);
        var transfer = new TidyCharge(Guid.NewGuid(), D(9, 14), 958, null, Generic: true);
        Assert.Contains((transfer.Id, receipt.Id), Plan([receipt, E(Software, 958, D(9, 28), receipt: true)], [transfer]).TransferLinks);

        // Two expenses of 958 on the same days: which one did BIT pay? She is asked.
        var plan = Plan([receipt, E(Software, 958, D(9, 12), receipt: true)], [transfer]);
        Assert.Empty(plan.TransferLinks);
        Assert.Equal(1, plan.ChargesUnknownPayee);
    }

    [Theory]
    [InlineData("ADSHOP *22PQQGS3Z4", "adshop")]
    [InlineData("ADSHOP *Z5XJHF63Z4", "adshop")]
    [InlineData("PAYPAL *SHOPNAME", "paypalshopname")]
    public void ACardReference_IsNotPartOfTheSupplierName(string text, string key) =>
        Assert.Equal(key, SupplierNames.Key(text));
}
