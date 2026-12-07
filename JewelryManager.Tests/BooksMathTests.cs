using JewelryManager.Api.Data.Entities;
using JewelryManager.Api.Features.Books;

namespace JewelryManager.Tests;

public class BooksMathTests
{
    private static DateOnly D(int y, int m, int d) => new(y, m, d);

    [Theory]
    [InlineData(2026, 3, 1, 2026, 3, 31, true)]   // same month, far apart
    [InlineData(2026, 3, 30, 2026, 4, 2, true)]   // across the month edge, 3 days
    [InlineData(2026, 3, 28, 2026, 4, 2, false)]  // across the edge, 5 days
    [InlineData(2026, 12, 31, 2027, 1, 2, true)]  // across the year
    public void DatesFit_SameMonth_OrAFewDaysAcrossTheEdge(int y1, int m1, int d1, int y2, int m2, int d2, bool fits) =>
        Assert.Equal(fits, BankMatching.DatesFit(D(y1, m1, d1), D(y2, m2, d2)));

    [Fact]
    public void AmountsFit_ExactlyOrWithinTheTolerance()
    {
        Assert.True(BankMatching.AmountsFit(100m, 100.004m));
        Assert.False(BankMatching.AmountsFit(100m, 101m));
        Assert.True(BankMatching.AmountsFit(100m, 104m, 5));
        Assert.False(BankMatching.AmountsFit(100m, 106m, 5));
        Assert.False(BankMatching.AmountsFit(0m, 0m));
    }

    [Fact]
    public void Vat_IsTheShareInsideAGrossAmount() => Assert.Equal(18m, VatMath.Inside(118m, 0.18m));

    [Theory]
    [InlineData(2026, 3, 15, 2, "2026-03")]
    [InlineData(2026, 4, 1, 2, "2026-03")]
    [InlineData(2026, 12, 31, 2, "2026-11")]
    [InlineData(2026, 4, 1, 1, "2026-04")]
    public void VatPeriod_StartsOnAnOddMonth_WhenReportedEveryTwoMonths(int y, int m, int d, int months, string period) =>
        Assert.Equal(period, Months.VatPeriodOf(D(y, m, d), months));

    [Fact]
    public void SafeToDraw_TakesEverythingThatIsNotHers_AndNeverGoesBelowZero()
    {
        Assert.Equal(400m, SafeToDraw.Calculate(new DrawInputs(1180, 0, 590, 90, 0, 100, 0)));
        Assert.Equal(0m, SafeToDraw.Calculate(new DrawInputs(100, 0, 590, 0, 0, 0, 0)));
        Assert.Equal(150m, SafeToDraw.Calculate(new DrawInputs(1000, 100, 300, 100, 200, 0, 150)));

        // The salary is paid up to what is free; what she already took comes off what is left to take.
        Assert.Equal((2175m, 1175m), SafeToDraw.ForSalary(5519, 2175, 1000));
        Assert.Equal((400m, 0m), SafeToDraw.ForSalary(400, 2175, 600));
    }

    [Fact]
    public void ExpectedCharge_FallsEveryFewMonths_AndItsDayIsClampedToTheMonth()
    {
        var charge = new ExpectedCharge { EveryMonths = 2, DayOfMonth = 31, StartDate = D(2026, 1, 1) };
        Assert.True(ExpectedChargeSchedule.OccursIn(charge, 2026, 3));
        Assert.False(ExpectedChargeSchedule.OccursIn(charge, 2026, 2));
        Assert.False(ExpectedChargeSchedule.OccursIn(charge, 2025, 11));
        Assert.Equal(D(2026, 3, 31), ExpectedChargeSchedule.DueDate(charge, 2026, 3));
        Assert.Equal(D(2026, 2, 28), ExpectedChargeSchedule.DueDate(new ExpectedCharge { DayOfMonth = 31 }, 2026, 2));
        Assert.Equal(D(2026, 3, 31), ExpectedChargeSchedule.OccurrenceNear(charge, D(2026, 4, 2)));
        Assert.Null(ExpectedChargeSchedule.OccurrenceNear(charge, D(2026, 2, 15)));
    }

    [Theory]
    [InlineData("51-234567-8", "512345678")]
    [InlineData("512345678", "512345678")]
    [InlineData("12345", null)]
    [InlineData(null, null)]
    public void TaxId_KeepsOnlyTheDigitsOfAValidNumber(string? text, string? expected) =>
        Assert.Equal(expected, SupplierNames.TaxId(text));

    [Theory]
    [InlineData("MISSING_RECEIPT", JewelryManager.Api.Features.Expenses.Dtos.ExpenseStatus.MissingReceipt)]
    [InlineData("missingReceipt", JewelryManager.Api.Features.Expenses.Dtos.ExpenseStatus.MissingReceipt)]
    [InlineData("NEEDS_REVIEW", JewelryManager.Api.Features.Expenses.Dtos.ExpenseStatus.NeedsReview)]
    public void EnumText_ReadsTheApiSpelling(string text, JewelryManager.Api.Features.Expenses.Dtos.ExpenseStatus expected) =>
        Assert.Equal(expected, EnumText.Parse<JewelryManager.Api.Features.Expenses.Dtos.ExpenseStatus>(text));

    [Fact]
    public void EnumText_EmptyIsNoFilter_AndNonsenseIsRefused()
    {
        Assert.Null(EnumText.Parse<CostBucket>(""));
        Assert.Equal(CostBucket.OrderCosts, EnumText.Parse<CostBucket>("ORDER_COSTS"));
        Assert.Throws<JewelryManager.Api.Common.Exceptions.BadRequestException>(() => EnumText.Parse<CostBucket>("99"));
        Assert.Throws<JewelryManager.Api.Common.Exceptions.BadRequestException>(() => EnumText.Parse<CostBucket>("SHOES"));
    }

    [Theory]
    [InlineData("רהיטים בע\"מ תשלום 3 מתוך 12", 3, 12)]
    [InlineData("ספק תשלום 1/6", 1, 6)]
    [InlineData("קפה 12/12/2026", null, null)]
    [InlineData("תשלום 13 מתוך 12", null, null)]
    public void Installment_IsReadFromTheCardLine(string text, int? number, int? total)
    {
        var found = Installment.Of(text);
        Assert.Equal(number, found?.Number);
        Assert.Equal(total, found?.Total);
    }

    [Theory]
    [InlineData(20000, 8, 1600)]
    [InlineData(13700, 8, 1100)]
    [InlineData(0, 8, 0)]
    public void MarketingSuggestion_IsAPercentOfExpectedSales_RoundedTo50(decimal sales, decimal percent, decimal expected) =>
        Assert.Equal(expected, MarketingMath.Suggest(sales, percent));
}
