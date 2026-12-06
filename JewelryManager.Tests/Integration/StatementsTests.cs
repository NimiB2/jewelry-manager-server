using System.Text;
using JewelryManager.Api.Common.Exceptions;
using JewelryManager.Api.Data.Entities;
using JewelryManager.Api.Features.Expenses;
using JewelryManager.Api.Features.Expenses.Dtos;
using JewelryManager.Api.Features.Statements;
using JewelryManager.Api.Features.Statements.Dtos;

namespace JewelryManager.Tests.Integration;

/// <summary>Statement reconciliation against real PostgreSQL, with made-up statements.</summary>
[Collection("postgres")]
public class StatementsTests(PostgresFixture pg)
{
    private async Task<T> With<T>(Func<StatementsService, Task<T>> action)
    {
        await using var db = pg.NewDb();
        return await action(new BooksHarness(db, pg.BusinessM).Statements);
    }

    private Task With(Func<StatementsService, Task> action) => With(async s => { await action(s); return 0; });

    private Task<UploadResultResponse> Upload(StatementSource source, string name, string csv) =>
        With(s => s.UploadAsync(source, name, csv.Length, new MemoryStream(Encoding.UTF8.GetBytes(csv))));

    private const string CardCsv =
        "תאריך עסקה,שם בית עסק,סכום חיוב\n" +
        "03/01/2031,ספק חוטים,120.50\n" +
        "05/01/2031,קפה,18\n" +
        "05/01/2031,קפה,18\n" +
        "09/01/2031,החזר,-30\n";

    [Fact]
    public async Task Upload_ReadsRows_RejectsTheSameFile_AndSkipsRowsFromAnOverlappingFile()
    {
        var first = await Upload(StatementSource.Card, "card1.csv", CardCsv);
        Assert.Equal(4, first.Added);
        Assert.Equal(1, first.AutoIgnored); // the refund is money in
        Assert.Equal(3, first.Pending);     // two identical coffees are two real rows

        var again = await Upload(StatementSource.Card, "again.csv", CardCsv);
        Assert.True(again.FileWasAlreadyUploaded);
        Assert.Equal(0, again.Added);

        var overlap = await Upload(StatementSource.Card, "card2.csv", CardCsv + "20/01/2031,חדש,40\n");
        Assert.Equal(1, overlap.Added);
        Assert.Equal(4, overlap.AlreadyKnown);
    }

    [Fact]
    public async Task BankSettlement_IsNotAnExpense_AndIsCoveredByTheCardStatementWithTheSameTotal()
    {
        var bank = "תאריך,תיאור,חובה,זכות\n" +
                   "10/02/2032,ויזה כאל חיוב,100.00,\n" +
                   "11/02/2032,חשמל,250.00,\n";
        var uploaded = await Upload(StatementSource.Bank, "bank.csv", bank);
        Assert.Equal(1, uploaded.CardSettlements);
        Assert.Equal(1, uploaded.Pending);

        await Upload(StatementSource.Card, "card.csv", "תאריך עסקה,שם בית עסק,סכום חיוב\n02/02/2032,חנות,60\n03/02/2032,חנות,40\n");
        var lines = await With(s => s.GetLinesAsync("2032-02", null));
        Assert.True(lines.Single(l => l.Status == StatementLineStatus.CardSettlement).CoveredByCardStatement);
        Assert.Equal(3, lines.Count(l => l.Status == StatementLineStatus.Pending)); // the electricity bill and the two card purchases
    }

    [Fact]
    public async Task AChargeOfAnExpenseThatWaitsForIt_IsLinkedOnUpload_AndTheFileCannotBeDeletedAfterwards()
    {
        await using (var db = pg.NewDb())
        {
            var books = new BooksHarness(db, pg.BusinessM);
            await books.Intake.CreateManualAsync(new SaveExpenseDto(new DateOnly(2033, 4, 29), 77.70m, "חוט", SupplierName: "ספק חוטים לדוגמה"));
        }

        var uploaded = await Upload(StatementSource.Card, "card-2033.csv", "תאריך עסקה,שם בית עסק,סכום חיוב\n01/05/2033,ספק חוטים לדוגמה,77.70\n");
        Assert.Equal(1, uploaded.AutoMatched);
        Assert.Equal(0, uploaded.Pending);

        await Assert.ThrowsAsync<BadRequestException>(() => With(s => s.DeleteFileAsync(uploaded.FileId)));
    }
}
