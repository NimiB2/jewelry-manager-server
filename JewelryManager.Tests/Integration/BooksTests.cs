using System.IO.Compression;
using System.Text;
using JewelryManager.Api.Common.Exceptions;
using JewelryManager.Api.Data.Entities;
using JewelryManager.Api.Features.Books;
using JewelryManager.Api.Features.Books.Dtos;
using JewelryManager.Api.Features.Expenses.Dtos;
using JewelryManager.Api.Features.Invoices;
using JewelryManager.Api.Features.Payments.Dtos;
using JewelryManager.Api.Features.RecurringCharges.Dtos;
using JewelryManager.Api.Features.Suppliers.Dtos;
using Microsoft.EntityFrameworkCore;

namespace JewelryManager.Tests.Integration;

/// <summary>
/// The books against real PostgreSQL, with invented suppliers and amounts. Each test owns one business, and
/// dates are far from today so "today" never changes what a test sees unless the test is about today.
/// </summary>
[Collection("postgres")]
public class BooksTests(PostgresFixture pg)
{
    private static DateOnly D(int y, int m, int d) => new(y, m, d);

    private async Task<T> With<T>(Guid business, Func<BooksHarness, Task<T>> action, IInvoiceReader? reader = null, IInvoiceStorage? storage = null)
    {
        await using var db = pg.NewDb();
        return await action(new BooksHarness(db, business, reader, storage));
    }

    private Task With(Guid business, Func<BooksHarness, Task> action, IInvoiceReader? reader = null, IInvoiceStorage? storage = null) =>
        With(business, async h => { await action(h); return 0; }, reader, storage);

    /// <summary>Reads every file as the same invoice, so a test controls what "the reader saw".</summary>
    private sealed class FakeReader(InvoiceSuggestion suggestion) : IInvoiceReader
    {
        public bool IsAvailable => true;

        public Task<InvoiceSuggestion?> ReadAsync(Stream content, string fileName, string contentType, IReadOnlyList<string> expenseTypes) =>
            Task.FromResult<InvoiceSuggestion?>(suggestion);
    }

    private static Stream File(string text) => new MemoryStream(Encoding.UTF8.GetBytes(text));

    private static LocalInvoiceStorage TempStorage() => new(Path.Combine(Path.GetTempPath(), "books-tests", Guid.NewGuid().ToString("N")));

    // ── Typed expenses and suppliers ──────────────────────────────────────────

    [Fact]
    public async Task TheTidyPreview_ReadsTheRealBooks_AndChangesNothing()
    {
        var b = pg.BusinessF;
        var typed = await With(b, h => h.Intake.CreateManualAsync(new SaveExpenseDto(D(2034, 5, 3), 260, "חרוזים", SupplierName: "ספק חרוזים לדוגמה")));
        await AddLineAsync(b, D(2034, 5, 4), 260, "ספק חרוזים לדוגמה");
        await AddLineAsync(b, D(2034, 5, 9), 75, "משהו שאף אחד לא מכיר");

        var preview = await With(b, h => Tidy(h).PreviewAsync());
        var year = preview.Years.Single(y => y.Year == 2034);
        Assert.Equal(1, year.Expenses);
        Assert.Equal(1, year.NoCharge);
        Assert.Equal(2, year.OpenCharges);
        Assert.Equal(1, preview.Actions.ChargeLinks);
        Assert.Equal(1, preview.Actions.ChargesUnknownPayee);

        // Only a look: the charge is still open and the expense still has none.
        var again = await With(b, h => h.Expenses.GetAsync(typed.Expense!.Id));
        Assert.Empty(again.Charges);

        // Doing it: the charge joins its expense, the unknown one stays a question, no supplier is added.
        var suppliersBefore = (await With(b, h => h.Suppliers.ListAsync())).Count;
        var done = await With(b, h => Tidy(h).ApplyAsync());
        Assert.Equal(1, done.ChargesLinked);
        Assert.Equal(1, done.LeftAsQuestions);
        Assert.Single((await With(b, h => h.Expenses.GetAsync(typed.Expense!.Id))).Charges);
        Assert.Equal(suppliersBefore, (await With(b, h => h.Suppliers.ListAsync())).Count);

        // A second run finds nothing more to do.
        var second = await With(b, h => Tidy(h).ApplyAsync());
        Assert.Equal(0, second.ChargesLinked + second.Merged + second.ExpensesFromCharges + second.CategoriesFilled);
    }

    private static TidyService Tidy(BooksHarness h) => new(h.Db, h.Tenant, h.Expenses, h.Intake);

    [Fact]
    public async Task ASalary_ToldByTheButtonAndByTheBank_IsCountedOnce()
    {
        var b = pg.BusinessK;
        // The button first, then the transfer shows up in the bank and she marks it as her salary.
        await With(b, h => h.Books.AddDrawAsync(new SaveDrawDto(D(2033, 2, 10), 4000)));
        var line = await AddLineAsync(b, D(2033, 2, 11), 4000, "העברה לחשבון פרטי");
        await With(b, h => h.Inbox.ChargeAsDrawAsync(line, h.Books));
        var draws = await With(b, h => h.Books.DrawsAsync(D(2033, 2, 1), D(2033, 2, 28)));
        Assert.Single(draws);
        Assert.True(draws[0].FromBank);

        // The other way round: the transfer is already in, and the button takes it instead of adding one.
        await AddLineAsync(b, D(2033, 3, 5), 2500, "העברה לחשבון פרטי", source: StatementSource.Bank);
        await With(b, h => h.Books.AddDrawAsync(new SaveDrawDto(D(2033, 3, 6), 2500)));
        var march = await With(b, h => h.Books.DrawsAsync(D(2033, 3, 1), D(2033, 3, 31)));
        Assert.Single(march);
        Assert.True(march[0].FromBank);
        var inbox = await With(b, h => h.Inbox.ListAsync());
        Assert.DoesNotContain(inbox.Items, i => i.Kind == InboxKind.Charge && i.Amount == 2500);
    }

    [Fact]
    public async Task AnOldSupplier_GoesToTheBottom_AndComesBackByItself_WhenSheBuysFromItAgain()
    {
        var b = pg.BusinessN;
        var first = await With(b, h => h.Intake.CreateManualAsync(new SaveExpenseDto(D(2032, 1, 5), 90, "קופסאות", SupplierName: "ספק קופסאות ישן")));
        var supplierId = first.Expense!.SupplierId!.Value;
        await With(b, h => h.Intake.CreateManualAsync(new SaveExpenseDto(D(2032, 1, 6), 40, "חוט", SupplierName: "ספק חוטים פעיל")));

        await With(b, h => h.Suppliers.ArchiveAsync(supplierId, true));
        var list = await With(b, h => h.Suppliers.ListAsync());
        Assert.True(list.Single(s => s.Id == supplierId).IsArchived);
        Assert.Equal(supplierId, list[^1].Id);

        // A new expense under its name brings it back, with nothing lost.
        await With(b, h => h.Intake.CreateManualAsync(new SaveExpenseDto(D(2032, 3, 1), 120, "קופסאות", SupplierName: "ספק קופסאות ישן")));
        var back = await With(b, h => h.Suppliers.GetAsync(supplierId));
        Assert.False(back.IsArchived);
        Assert.Equal(2, back.ExpenseCount);
    }

    [Fact]
    public async Task ATypedExpense_TwiceForTheSamePayment_IsCaught_UnlessSheSaysItIsAnotherOne()
    {
        var b = pg.BusinessO;
        var first = await With(b, h => h.Intake.CreateManualAsync(new SaveExpenseDto(D(2031, 3, 10), 250, "חוט", SupplierName: "ספק חוטים בע\"מ")));
        Assert.Equal(IntakeOutcome.Created, first.Outcome);
        Assert.True(first.Expense!.SupplierIsProvisional);

        // The same supplier written without "בע״מ", two days later: the same payment.
        var again = await With(b, h => h.Intake.CreateManualAsync(new SaveExpenseDto(D(2031, 3, 12), 250, "חוט", SupplierName: "ספק חוטים")));
        Assert.Equal(IntakeOutcome.Duplicate, again.Outcome);
        Assert.Equal(first.Expense.Id, again.Expense!.Id);

        var forced = await With(b, h => h.Intake.CreateManualAsync(new SaveExpenseDto(D(2031, 3, 12), 250, "חוט", SupplierName: "ספק חוטים", Force: true)));
        Assert.Equal(IntakeOutcome.Created, forced.Outcome);
        Assert.Equal(first.Expense.SupplierId, forced.Expense!.SupplierId);

        var suppliers = await With(b, h => h.Suppliers.ListAsync());
        Assert.Single(suppliers, s => s.Name.StartsWith("ספק חוטים"));
    }

    [Fact]
    public async Task MergingSuppliers_MovesTheirExpenses_AndTheOldSpellingIsRecognisedAfterwards()
    {
        var b = pg.BusinessO;
        var x = await With(b, h => h.Intake.CreateManualAsync(new SaveExpenseDto(D(2031, 5, 1), 80, "שקיות", SupplierName: "אריזות שחר")));
        var y = await With(b, h => h.Intake.CreateManualAsync(new SaveExpenseDto(D(2031, 5, 20), 90, "קופסאות", SupplierName: "שחר אריזות ומיתוג")));
        Assert.NotEqual(x.Expense!.SupplierId, y.Expense!.SupplierId);

        await With(b, h => h.Suppliers.MergeAsync(new MergeSuppliersDto(x.Expense.SupplierId!.Value, [y.Expense.SupplierId!.Value])));

        Assert.Equal(x.Expense.SupplierId, (await With(b, h => h.Expenses.GetAsync(y.Expense.Id))).SupplierId);
        var typed = await With(b, h => h.Intake.CreateManualAsync(new SaveExpenseDto(D(2031, 6, 1), 15, "מדבקות", SupplierName: "שחר אריזות ומיתוג")));
        Assert.Equal(x.Expense.SupplierId, typed.Expense!.SupplierId);
        Assert.DoesNotContain(await With(b, h => h.Suppliers.ListAsync()), s => s.Id == y.Expense.SupplierId);
    }

    // ── Receipts ──────────────────────────────────────────────────────────────

    [Fact]
    public async Task AReceipt_JoinsTheExpenseThatWaitsForIt_TheSameFileIsNotAddedAgain_NorTheSameInvoiceNumber()
    {
        var b = pg.BusinessP;
        var storage = TempStorage();
        var typed = await With(b, h => h.Intake.CreateManualAsync(new SaveExpenseDto(D(2031, 7, 10), 236, "יציקה", SupplierName: "יציקות הדר")));

        var reader = new FakeReader(new InvoiceSuggestion(236, D(2031, 7, 9), "יציקות הדר בע\"מ", "יציקת כסף", null, 36, "1001", "512345678", "ILS"));
        var uploaded = await With(b, h => h.Intake.FromUploadAsync("scan.pdf", 9, File("%PDF-scan"), DocumentSource.App), reader, storage);
        Assert.Equal(IntakeOutcome.Attached, uploaded.Outcome);
        Assert.Equal(typed.Expense!.Id, uploaded.Expense!.Id);
        Assert.Equal(36, uploaded.Expense.VatAmount);
        Assert.Single(uploaded.Expense.Documents);

        var sameFile = await With(b, h => h.Intake.FromUploadAsync("again.pdf", 9, File("%PDF-scan"), DocumentSource.App), reader, storage);
        Assert.Equal(IntakeOutcome.Duplicate, sameFile.Outcome);

        // A photo of the same invoice (another file, the same supplier tax id and number).
        var photo = await With(b, h => h.Intake.FromUploadAsync("photo.jpg", 10, File("jpeg-photo"), DocumentSource.WhatsApp), reader, storage);
        Assert.Equal(IntakeOutcome.Duplicate, photo.Outcome);
        Assert.Equal(typed.Expense.Id, photo.Expense!.Id);

        Assert.Equal(1, await With(b, h => h.Db.Expenses.CountAsync(e => e.BusinessId == b && e.SupplierId == typed.Expense.SupplierId)));
        Assert.Equal("512345678", (await With(b, h => h.Suppliers.GetAsync(typed.Expense.SupplierId!.Value))).TaxId);
    }

    [Fact]
    public async Task AReceiptThatCannotBeRead_WaitsInTheInbox_AndBecomesAnExpenseWithTheTypedDetails()
    {
        var b = pg.BusinessP;
        var storage = TempStorage();
        var result = await With(b, h => h.Intake.FromUploadAsync("blurry.jpg", 6, File("blurry"), DocumentSource.App), storage: storage);
        Assert.Equal(IntakeOutcome.NeedsDetails, result.Outcome);

        var inbox = await With(b, h => h.Inbox.ListAsync());
        Assert.Contains(inbox.Items, i => i.Kind == InboxKind.ReceiptNeedsDetails && i.DocumentId == result.DocumentId);

        var done = await With(b, h => h.Intake.CompleteDocumentAsync(result.DocumentId!.Value, new SaveExpenseDto(D(2031, 8, 1), 45, "בולים", SupplierName: "דואר")), storage: storage);
        Assert.Single(done.Expense!.Documents);
        Assert.DoesNotContain((await With(b, h => h.Inbox.ListAsync())).Items, i => i.DocumentId == result.DocumentId);
    }

    // ── Bank and card charges ─────────────────────────────────────────────────

    [Fact]
    public async Task ChargesOfOneName_AreOneQuestion_AndOneAnswerFilesThemAll()
    {
        var b = pg.BusinessZ;
        var supplier = await With(b, h => h.Suppliers.CreateAsync(new SaveSupplierDto("ספק מנוי לדוגמה", null, null)));
        var first = await AddLineAsync(b, D(2038, 1, 3), 40, "CLOUDBOX *A1B2C3D4");
        var second = await AddLineAsync(b, D(2038, 2, 3), 40, "CLOUDBOX *Z9Y8X7W6");
        await AddLineAsync(b, D(2038, 2, 9), 120, "העברה ב BIT");
        await AddLineAsync(b, D(2038, 2, 19), 120, "העברה ב BIT");

        var inbox = await With(b, h => h.Inbox.ListAsync());
        var group = Assert.Single(inbox.Items, i => i.Kind == InboxKind.ChargeGroup);
        Assert.Equal(2, group.LineIds!.Count);
        // Each BIT transfer stays its own question.
        Assert.Equal(2, inbox.Items.Count(i => i.Kind == InboxKind.Charge));

        await With(b, h => h.Inbox.ChargesAsExpensesAsync(group.LineIds!, new ChargeAsExpenseDto(supplier.Id, null, null, null)));
        Assert.DoesNotContain((await With(b, h => h.Inbox.ListAsync())).Items, i => i.Kind == InboxKind.ChargeGroup);
        Assert.Equal(2, (await With(b, h => h.Suppliers.GetAsync(supplier.Id))).ExpenseCount);
    }

    [Fact]
    public async Task JoiningASupplierWithATaxId_IntoOneWithout_KeepsTheTaxId()
    {
        var b = pg.BusinessZ;
        var withTax = await With(b, h => h.Suppliers.CreateAsync(new SaveSupplierDto("שירות ענן לדוגמה בעמ", "512345670", null)));
        var plain = await With(b, h => h.Suppliers.CreateAsync(new SaveSupplierDto("CLOUDSERVICE.COM", null, null)));
        var joined = await With(b, h => h.Suppliers.MergeAsync(new MergeSuppliersDto(plain.Id, [withTax.Id])));
        Assert.Equal("512345670", joined.TaxId);
    }

    [Fact]
    public async Task NoReceipt_ClosesTheQuestion_AndForTheSupplierAlwaysClosesItsNextOnes()
    {
        var b = pg.BusinessZ;
        var first = await With(b, h => h.Intake.CreateManualAsync(new SaveExpenseDto(D(2040, 3, 1), 210, "ביטוח", SupplierName: "ביטוח עסק לדוגמה")));
        await With(b, h => h.Inbox.NoReceiptAsync(first.Expense!.Id, always: true));
        Assert.NotEqual(ExpenseStatus.MissingReceipt, (await With(b, h => h.Expenses.GetAsync(first.Expense!.Id))).Status);

        var next = await With(b, h => h.Intake.CreateManualAsync(new SaveExpenseDto(D(2040, 4, 1), 210, "ביטוח", SupplierName: "ביטוח עסק לדוגמה")));
        Assert.NotEqual(ExpenseStatus.MissingReceipt, (await With(b, h => h.Expenses.GetAsync(next.Expense!.Id))).Status);
    }

    [Fact]
    public async Task AnExpenseThatIsNotOfTheBusiness_Goes_ButOneWithAReceiptStays()
    {
        var b = pg.BusinessZ;
        var line = await AddLineAsync(b, D(2039, 4, 2), 300, "ביטוח פרטי לדוגמה");
        var expense = await With(b, h => h.Intake.CreateFromChargeAsync(h.Db.StatementLines.Single(l => l.Id == line), new SaveExpenseDto(D(2039, 4, 2), 300, null, SupplierName: "ביטוח פרטי לדוגמה")));
        await With(b, h => h.Inbox.NotBusinessAsync(expense.Id, always: true));
        await Assert.ThrowsAsync<NotFoundException>(() => With(b, h => h.Expenses.GetAsync(expense.Id)));
        Assert.DoesNotContain((await With(b, h => h.Inbox.ListAsync())).Items, i => i.LineId == line);

        // The next charge of that name is filed by itself.
        var next = await AddLineAsync(b, D(2039, 5, 2), 300, "ביטוח פרטי לדוגמה");
        Assert.Equal(1, await With(b, h => h.Intake.ProcessChargesAsync([next])));

        var storage = TempStorage();
        var reader = new FakeReader(new InvoiceSuggestion(77, D(2039, 6, 1), "ספק עם קבלה לדוגמה", "x", null, 11, "9", null, "ILS"));
        var withReceipt = await With(b, h => h.Intake.FromUploadAsync("r.pdf", 3, File("r6"), DocumentSource.App), reader, storage);
        await Assert.ThrowsAsync<BadRequestException>(() => With(b, h => h.Inbox.NotBusinessAsync(withReceipt.Expense!.Id, false)));
    }

    [Fact]
    public async Task SuppliersThatDifferOnlyByACardReference_BecomeOne_WithTheirExpenses()
    {
        var b = pg.BusinessD;
        await using (var db = pg.NewDb())
        {
            foreach (var text in new[] { "ADSHOP *22PQQGS3Z4", "ADSHOP *Z5XJHF63Z4" })
            {
                var id = Guid.NewGuid();
                db.Suppliers.Add(new Supplier { Id = id, BusinessId = b, Name = text, CreatedAt = DateTime.UtcNow });
                // Stored the way the old rule wrote the key, reference and all.
                db.SupplierAliases.Add(new SupplierAlias { Id = Guid.NewGuid(), BusinessId = b, SupplierId = id, Text = text, Key = text.ToLowerInvariant().Replace(" ", "").Replace("*", ""), Source = AliasSource.Bank });
            }
            await db.SaveChangesAsync();
        }
        var first = (await With(b, h => h.Suppliers.ListAsync())).First(s => s.Name.EndsWith("3Z4") && s.Name.Contains("22P"));
        await With(b, h => h.Intake.CreateManualAsync(new SaveExpenseDto(D(2037, 1, 5), 50, "מודעה", SupplierId: first.Id)));

        Assert.Equal(1, await With(b, h => h.Suppliers.RekeyAsync()));
        var one = Assert.Single(await With(b, h => h.Suppliers.ListAsync()));
        Assert.Equal("ADSHOP", one.Name);
        Assert.Equal(1, one.ExpenseCount);

        // A new charge with yet another reference is that supplier, and the run does not repeat.
        Assert.Equal(one.Id, (await With(b, h => h.Suppliers.MatchPayeeAsync("ADSHOP *QQ77RR88")))?.Id);
        Assert.Equal(0, await With(b, h => h.Suppliers.RekeyAsync()));
    }

    [Fact]
    public async Task AFreshStart_KeepsOnlyExpensesWithAReceipt_AndRemovesEveryBankLine()
    {
        var b = pg.BusinessE;
        var storage = TempStorage();
        var reader = new FakeReader(new InvoiceSuggestion(340, D(2035, 2, 3), "ספק שקיות לדוגמה", "שקיות", null, 52, "77", null, "ILS"));
        var withReceipt = await With(b, h => h.Intake.FromUploadAsync("bag.pdf", 3, File("bag"), DocumentSource.App), reader, storage);
        var typed = await With(b, h => h.Intake.CreateManualAsync(new SaveExpenseDto(D(2035, 2, 8), 90, "משהו מהבנק", SupplierName: "ספק שקיות לדוגמה")));
        var line = await AddLineAsync(b, D(2035, 2, 4), 340, "ספק שקיות לדוגמה");
        await With(b, h => h.Expenses.LinkChargeAsync(withReceipt.Expense!.Id, line, null));
        await With(b, h => h.Books.AddDrawAsync(new SaveDrawDto(D(2035, 2, 20), 3000)));

        var before = await With(b, h => new FreshStartService(h.Db, h.Tenant).PreviewAsync());
        Assert.Equal(1, before.ExpensesKept);
        Assert.Equal(1, before.ExpensesRemoved);

        var after = await With(b, h => new FreshStartService(h.Db, h.Tenant).ApplyAsync());
        Assert.Equal(1, after.ExpensesKept);
        Assert.Equal(0, after.ExpensesRemoved);
        Assert.Equal(0, after.ChargesRemoved);
        Assert.NotNull(after.LastRun);

        var kept = await With(b, h => h.Expenses.GetAsync(withReceipt.Expense!.Id));
        Assert.Single(kept.Documents);
        Assert.Empty(kept.Charges);
        await Assert.ThrowsAsync<NotFoundException>(() => With(b, h => h.Expenses.GetAsync(typed.Expense!.Id)));
        Assert.Single(await With(b, h => h.Books.DrawsAsync(D(2035, 2, 1), D(2035, 2, 28))));
    }

    [Fact]
    public async Task ARecurringPayment_IsKnownByItsName_EvenWhenTheAmountChanged()
    {
        var b = pg.BusinessY;
        await With(b, h => h.Recurring.CreateAsync(new SaveRecurringChargeDto("ביטוח לאומי לדוגמה", 500, 1, 15, D(2036, 1, 1), NoReceiptNeeded: true)));
        var line = await AddLineAsync(b, D(2036, 3, 15), 780, "ביטוח לאומי לדוגמה", source: StatementSource.Bank);
        Assert.Equal(1, await With(b, h => h.Intake.ProcessChargesAsync([line])));
        Assert.Equal(OccurrenceState.Arrived, Assert.Single(await With(b, h => h.Recurring.MonthAsync("2036-03"))).State);
    }

    private async Task<Guid> AddLineAsync(Guid business, DateOnly date, decimal amount, string payee, int? installment = null, int? installments = null, StatementSource source = StatementSource.Card)
    {
        await using var db = pg.NewDb();
        var file = new StatementFile
        {
            Id = Guid.NewGuid(), BusinessId = business, Source = source, FileName = "t.csv",
            FileHash = Guid.NewGuid().ToString("N"), UploadedAt = DateTime.UtcNow,
        };
        var line = new StatementLine
        {
            Id = Guid.NewGuid(), BusinessId = business, FileId = file.Id, Source = source, Date = date,
            Amount = amount, Description = payee, Fingerprint = Guid.NewGuid().ToString("N"), Status = StatementLineStatus.Pending,
            InstallmentNumber = installment, InstallmentTotal = installments,
            CreatedAt = DateTime.UtcNow,
        };
        db.StatementFiles.Add(file);
        db.StatementLines.Add(line);
        await db.SaveChangesAsync();
        return line.Id;
    }

    [Fact]
    public async Task AChargeAcrossTheMonthEdge_JoinsItsExpense_ButOneMuchLaterWaitsInTheInbox()
    {
        var b = pg.BusinessQ;
        var expense = await With(b, h => h.Intake.CreateManualAsync(new SaveExpenseDto(D(2031, 5, 30), 300, "אבנים", SupplierName: "אבני חן לדוגמה")));

        var near = await AddLineAsync(b, D(2031, 6, 2), 300, "אבני חן לדוגמה תל אביב");
        var far = await AddLineAsync(b, D(2031, 6, 20), 300, "ספק אחר");
        Assert.Equal(1, await With(b, h => h.Intake.ProcessChargesAsync([near, far])));

        var linked = await With(b, h => h.Expenses.GetAsync(expense.Expense!.Id));
        Assert.Equal(near, Assert.Single(linked.Charges).LineId);
        Assert.Equal(ExpenseStatus.MissingReceipt, linked.Status);

        // The payee text was learned: the supplier now recognises the bank's spelling.
        Assert.Contains("אבני חן לדוגמה תל אביב", (await With(b, h => h.Suppliers.GetAsync(linked.SupplierId!.Value))).Aliases);
        Assert.Equal(StatementLineStatus.Pending, (await With(b, h => h.Db.StatementLines.SingleAsync(l => l.Id == far))).Status);
    }

    [Fact]
    public async Task ARecurringCharge_BecomesItsMonthsExpense_AndASupplierWithoutReceipts_IsSettledByItself()
    {
        var b = pg.BusinessQ;
        var rent = await With(b, h => h.Recurring.CreateAsync(new SaveRecurringChargeDto(
            "שכירות סטודיו", 2000, 1, 5, D(2031, 1, 1), SupplierName: "משכיר לדוגמה", NoReceiptNeeded: true)));
        var feeSupplier = await With(b, h => h.Suppliers.CreateAsync(new SaveSupplierDto("עמלות בנק לדוגמה", null, null, ReceiptExpected: false)));

        var rentLine = await AddLineAsync(b, D(2031, 9, 6), 2000, "משכיר לדוגמה");
        var feeLine = await AddLineAsync(b, D(2031, 9, 30), 12.5m, "עמלות בנק לדוגמה");
        Assert.Equal(2, await With(b, h => h.Intake.ProcessChargesAsync([rentLine, feeLine])));

        var month = await With(b, h => h.Recurring.MonthAsync("2031-09"));
        var occurrence = Assert.Single(month);
        Assert.Equal(OccurrenceState.Arrived, occurrence.State);

        var fee = (await With(b, h => h.Expenses.ListAsync(D(2031, 9, 1), D(2031, 9, 30), null, null, feeSupplier.Id, null, null))).Items.Single();
        Assert.Equal(ExpenseStatus.Complete, fee.Status);

        // A charge that did not come is missing once its due date passed by a few days.
        var october = await With(b, h => h.Recurring.MonthAsync("2031-10"));
        Assert.Equal(rent.Id, Assert.Single(october).ChargeId);
    }

    // ── The month: VAT, buckets and what she can draw ───────────────────────

    [Fact]
    public async Task TheMonth_SetsTheVatAside_LeavesVatPaymentsOutOfTheCosts_AndCountsWhatWasDrawn()
    {
        var b = pg.BusinessR;
        await using (var db = pg.NewDb())
        {
            db.FeeItems.Add(new FeeItem { Id = Guid.NewGuid(), BusinessId = b, Name = "מע\"מ", Percent = 18, Key = FeeKeys.Vat });
            db.Incomes.Add(new Income
            {
                Id = Guid.NewGuid(), BusinessId = b, Date = D(2031, 1, 15), Category = IncomeCategory.Sales, Description = "מכירה בשוק",
                Amount = 1180, CreatedAt = DateTime.UtcNow, UpdatedAt = DateTime.UtcNow,
            });
            await db.SaveChangesAsync();
        }

        var categories = await With(b, h => h.Categories.ListAsync());
        var operations = categories.First(c => c.Bucket == CostBucket.Operations && !c.IsVatPayment);
        var vat = categories.Single(c => c.IsVatPayment);

        await With(b, h => h.Intake.CreateManualAsync(new SaveExpenseDto(D(2031, 1, 20), 590, "תוכנה", VatAmount: 90, CategoryId: operations.Id, PaidOutsideBank: true)));
        await With(b, h => h.Intake.CreateManualAsync(new SaveExpenseDto(D(2031, 1, 14), 700, "מע\"מ נוב-דצמ", CategoryId: vat.Id, PaidOutsideBank: true)));
        await With(b, h => h.Books.AddDrawAsync(new SaveDrawDto(D(2031, 1, 31), 100)));

        var month = await With(b, h => h.Books.MonthAsync("2031-01"));
        Assert.Equal(1180, month.Sold);
        Assert.Equal(1180, month.Received);
        Assert.Equal(590, month.Expenses);
        Assert.Equal(700, month.VatPaymentsThisMonth);
        Assert.Equal(180, month.Vat.OnSales);
        Assert.Equal(90, month.Vat.Owed);
        Assert.Equal(500, month.Draw.FreeForSalary); // 1180 in, 590 out, 90 VAT set aside
        Assert.Equal(100, month.Draw.AlreadyDrawn);
        Assert.Equal(500, month.Profit); // 1000 without VAT, less 500 without VAT

        // Salary and profit: the VAT on the sales is not hers, and the VAT payment is not a cost.
        var earned = await With(b, h => h.Books.EarningsAsync(2031, 1));
        Assert.Equal(180, earned.VatOnSales);
        Assert.Equal(500, earned.OperationsCosts);
        Assert.Equal(0, earned.TaxAdvances); // the VAT payment is not a tax advance
        Assert.Equal(500, earned.ProfitBeforeSalary);

        // The VAT payment settles the period before it (November-December), not January's.
        var periods = await With(b, h => h.Books.VatPeriodsAsync(2030));
        Assert.Equal(700, periods.Single(p => p.Period == "2030-11").Paid);
    }

    [Fact]
    public async Task TheMarketingBudget_IsSetPerMonth_AndShowsWhatIsLeft()
    {
        // A business with no sales at all, so the suggestion falls back to the last budget she set.
        var b = pg.BusinessL;
        var marketing = (await With(b, h => h.Categories.ListAsync())).First(c => c.Bucket == CostBucket.Marketing);
        await With(b, h => h.Books.SetBudgetAsync("2031-02", 500));
        await With(b, h => h.Intake.CreateManualAsync(new SaveExpenseDto(D(2031, 2, 3), 120, "מודעה", CategoryId: marketing.Id, PaidOutsideBank: true)));

        var february = await With(b, h => h.Books.MonthAsync("2031-02"));
        Assert.Equal(500, february.Marketing.Budget);
        Assert.Equal(380, february.Marketing.Remaining);

        var march = await With(b, h => h.Books.MonthAsync("2031-03"));
        Assert.Null(march.Marketing.Budget);
        Assert.Equal(500, march.Marketing.SuggestedBudget);
    }

    // ── Payments of orders ────────────────────────────────────────────────────

    [Fact]
    public async Task Payments_DepositThenTheRest_ARefundCannotExceedWhatCameIn_AndADeletedOrderKeepsItsMoney()
    {
        var b = pg.BusinessS;
        var orderId = Guid.NewGuid();
        await using (var db = pg.NewDb())
        {
            var now = DateTime.UtcNow;
            db.Orders.Add(new Order
            {
                Id = orderId, BusinessId = b, Number = 1000, Customer = "לקוחה לדוגמה", Date = D(2031, 4, 1),
                Amount = 1000, FinalAmount = 1000, Status = OrderStatus.InProgress, CreatedAt = now, UpdatedAt = now,
            });
            await db.SaveChangesAsync();
        }

        await With(b, h => h.Payments.AddAsync(orderId, new SavePaymentDto(D(2031, 4, 1), 300, PaymentKind.Deposit, PaymentMethod.Bit)));
        var paid = await With(b, h => h.Payments.PayRestAsync(orderId, new PayRestDto(D(2031, 4, 20), PaymentMethod.Cash)));
        Assert.Equal(0, paid.Balance);
        Assert.Equal(1000, paid.Received);

        await Assert.ThrowsAsync<BadRequestException>(() => With(b, h => h.Payments.AddAsync(orderId,
            new SavePaymentDto(D(2031, 4, 25), 1200, PaymentKind.Refund, PaymentMethod.Bit))));

        await using (var db = pg.NewDb())
        {
            var order = await db.Orders.SingleAsync(o => o.Id == orderId);
            order.IsDeleted = true;
            await db.SaveChangesAsync();
        }

        var inbox = await With(b, h => h.Inbox.ListAsync());
        Assert.Contains(inbox.Items, i => i.Kind == InboxKind.DeletedOrderWithPayment && i.OrderId == orderId && i.Amount == 1000);

        await With(b, h => h.Payments.AddAsync(orderId, new SavePaymentDto(D(2031, 5, 1), 1000, PaymentKind.Refund, PaymentMethod.Bit)));
        Assert.DoesNotContain((await With(b, h => h.Inbox.ListAsync())).Items, i => i.OrderId == orderId);
    }

    // ── The move from the first expenses model ────────────────────────────────

    [Fact]
    public async Task TheCopy_TurnsOldExpensesWithAFileIntoReceiptsAndExpenses_LeavesTheOldRowsAlone_AndRunsOnce()
    {
        var b = pg.BusinessT;
        var storage = TempStorage();
        var now = DateTime.UtcNow;
        var withFile = Guid.NewGuid();
        var twin = Guid.NewGuid();
        var withoutFile = Guid.NewGuid();
        var seriesId = Guid.NewGuid();
        Guid tiedLine, reopenedLine;

        await storage.SaveAsync(b, "a.pdf", File("same-file"));
        await storage.SaveAsync(b, "b.pdf", File("same-file"));
        await using (var db = pg.NewDb())
        {
            db.ExpenseTypes.Add(new ExpenseType { Id = Guid.NewGuid(), BusinessId = b, Name = "חומר גלם", GroupName = "הוצאות הזמנות" });
            db.LegacyRecurringExpenses.Add(new LegacyRecurringExpense
            {
                Id = seriesId, BusinessId = b, Description = "תוכנה", Amount = 50, EveryMonths = 1, DayOfMonth = 3,
                NextDate = D(2031, 11, 3), IsActive = true, Supplier = "תוכנה לדוגמה", CreatedAt = now,
            });
            db.LegacyExpenses.AddRange(
                new LegacyExpense
                {
                    Id = withFile, BusinessId = b, Date = D(2031, 10, 5), Description = "כסף 925", Amount = 400, TypeName = "חומר גלם",
                    Supplier = "מתכות לדוגמה", InvoiceStoredName = "a.pdf", InvoiceFileName = "חשבונית.pdf", InvoiceContentType = "application/pdf",
                    HasReceipt = true, SeriesId = seriesId, CreatedAt = now, UpdatedAt = now,
                },
                new LegacyExpense
                {
                    Id = twin, BusinessId = b, Date = D(2031, 10, 5), Description = "כסף 925", Amount = 400,
                    Supplier = "מתכות לדוגמה בע\"מ", InvoiceStoredName = "b.pdf", HasReceipt = true, CreatedAt = now, UpdatedAt = now,
                },
                new LegacyExpense
                {
                    Id = withoutFile, BusinessId = b, Date = D(2031, 10, 7), Description = "בלי קבלה", Amount = 30, CreatedAt = now, UpdatedAt = now,
                });
            var file = new StatementFile { Id = Guid.NewGuid(), BusinessId = b, FileName = "x", FileHash = Guid.NewGuid().ToString("N"), UploadedAt = now };
            var line1 = new StatementLine
            {
                Id = Guid.NewGuid(), BusinessId = b, FileId = file.Id, Date = D(2031, 10, 6), Amount = 400, Description = "מתכות",
                Fingerprint = Guid.NewGuid().ToString("N"), Status = StatementLineStatus.Matched, ExpenseId = withFile, CreatedAt = now,
            };
            var line2 = new StatementLine
            {
                Id = Guid.NewGuid(), BusinessId = b, FileId = file.Id, Date = D(2031, 10, 7), Amount = 30, Description = "משהו",
                Fingerprint = Guid.NewGuid().ToString("N"), Status = StatementLineStatus.Created, ExpenseId = withoutFile, CreatedAt = now,
            };
            db.StatementFiles.Add(file);
            db.StatementLines.AddRange(line1, line2);
            await db.SaveChangesAsync();
            (tiedLine, reopenedLine) = (line1.Id, line2.Id);
        }

        Assert.True(await With(b, h => h.Importer.RunAsync(b), storage: storage));
        Assert.False(await With(b, h => h.Importer.RunAsync(b), storage: storage));

        await using (var db = pg.NewDb())
        {
            var copied = await db.Expenses.Where(e => e.BusinessId == b).ToListAsync();
            Assert.Equal(2, copied.Count);
            var main = copied.Single(e => e.LegacyExpenseId == withFile);
            Assert.NotNull(main.ExpectedChargeId);
            Assert.Equal(CostBucket.OrderCosts, (await db.CostCategories.SingleAsync(c => c.Id == main.CategoryId)).Bucket);

            // Both spellings are one supplier; the document points at the very same stored file.
            Assert.Single(copied.Select(e => e.SupplierId).Distinct());
            var document = await db.Documents.SingleAsync(d => d.LegacyExpenseId == withFile);
            Assert.Equal("a.pdf", document.StoredName);
            Assert.Equal("חשבונית.pdf", document.FileName);

            Assert.Equal(main.Id, (await db.ExpenseStatementLines.SingleAsync(l => l.StatementLineId == tiedLine)).ExpenseId);
            Assert.Equal(StatementLineStatus.Pending, (await db.StatementLines.SingleAsync(l => l.Id == reopenedLine)).Status);

            // The first model is untouched.
            Assert.Equal(3, await db.LegacyExpenses.CountAsync(e => e.BusinessId == b));
            Assert.Equal("a.pdf", (await db.LegacyExpenses.SingleAsync(e => e.Id == withFile)).InvoiceStoredName);
            Assert.Single(await db.ExpectedCharges.Where(c => c.BusinessId == b).ToListAsync());
        }

        // Identical files are found by their hash, and the second expense is marked as a possible double.
        await With(b, h => h.Importer.FillHashesAsync(b), storage: storage);
        await using (var db = pg.NewDb())
        {
            Assert.DoesNotContain(await db.Documents.Where(d => d.BusinessId == b).ToListAsync(), d => d.FileHash == null);
            Assert.Single(await db.Expenses.Where(e => e.BusinessId == b && e.PossibleDuplicateOfId != null).ToListAsync());
        }

        var status = await With(b, h => h.Importer.StatusAsync(b), storage: storage);
        Assert.Equal(2, status.DocumentsFromLegacy);
        Assert.Equal(0, status.FilesMissing);
    }

    // ── The accountant's package ──────────────────────────────────────────────

    [Fact]
    public async Task ThePackage_HoldsTheReceiptsAndTheSheets_AndANameCannotRunAsAFormula()
    {
        var b = pg.BusinessU;
        var storage = TempStorage();
        var reader = new FakeReader(new InvoiceSuggestion(118, D(2031, 11, 2), "=SUM(A1)", "חומר", null, 18, "55", null, "ILS"));
        await With(b, h => h.Intake.FromUploadAsync("r.pdf", 3, File("abc"), DocumentSource.App), reader, storage);

        var zip = await With(b, h => h.Export.BuildAsync(D(2031, 11, 1), D(2031, 12, 31)), storage: storage);
        using var archive = new ZipArchive(new MemoryStream(zip));
        Assert.Contains(archive.Entries, e => e.FullName.StartsWith("קבלות/"));
        using var sheet = new StreamReader(archive.GetEntry("הוצאות.csv")!.Open());
        var text = await sheet.ReadToEndAsync();
        Assert.Contains("'=SUM(A1)", text);
        Assert.Contains("18.00", text);
        Assert.NotNull(archive.GetEntry("סיכום.csv"));
    }

    // ── Installments, deposits and different suppliers ───────────────────────

    [Fact]
    public async Task APurchaseInInstallments_CollectsEachMonthsCharge_AndTheMonthCountsOnlyWhatLeftTheAccount()
    {
        var b = pg.BusinessX;
        var purchase = await With(b, h => h.Intake.CreateManualAsync(new SaveExpenseDto(D(2032, 1, 10), 1200, "מכונת ליטוש", SupplierName: "ציוד לדוגמה")));

        var first = await AddLineAsync(b, D(2032, 1, 15), 100, "ציוד לדוגמה", 1, 12);
        var second = await AddLineAsync(b, D(2032, 2, 15), 100, "ציוד לדוגמה", 2, 12);
        Assert.Equal(2, await With(b, h => h.Intake.ProcessChargesAsync([first, second])));

        var expense = await With(b, h => h.Expenses.GetAsync(purchase.Expense!.Id));
        Assert.Equal(1200, expense.Amount);
        Assert.Equal(200, expense.Charged);
        Assert.Equal(ExpenseStatus.MissingBoth, expense.Status); // no receipt yet, and 10 installments still to come
        Assert.Equal(2, expense.Charges.Single(c => c.LineId == second).InstallmentNumber);

        // February paid one installment, not the whole machine.
        Assert.Equal(100, (await With(b, h => h.Books.MonthAsync("2032-02"))).Draw.Paid);
    }

    [Fact]
    public async Task AfterADeposit_TheBalanceChargeJoinsTheSameExpense()
    {
        var b = pg.BusinessY;
        var order = await With(b, h => h.Intake.CreateManualAsync(new SaveExpenseDto(D(2032, 3, 1), 1000, "שיבוץ", SupplierName: "משבץ לדוגמה")));

        var deposit = await AddLineAsync(b, D(2032, 3, 2), 300, "משבץ לדוגמה");
        Assert.Equal(0, await With(b, h => h.Intake.ProcessChargesAsync([deposit])));

        // The inbox offers the expense for the deposit, and she links it.
        var item = (await With(b, h => h.Inbox.ListAsync())).Items.Single(i => i.LineId == deposit);
        Assert.Contains(item.Candidates!, c => c.Id == order.Expense!.Id);
        await With(b, h => h.Inbox.LinkChargeAsync(deposit, order.Expense!.Id));

        var balance = await AddLineAsync(b, D(2032, 4, 10), 700, "משבץ לדוגמה");
        Assert.Equal(1, await With(b, h => h.Intake.ProcessChargesAsync([balance])));
        var done = await With(b, h => h.Expenses.GetAsync(order.Expense!.Id));
        Assert.Equal(1000, done.Charged);
        Assert.Equal(1000, done.Amount);
    }

    [Fact]
    public async Task SuppliersMarkedDifferent_AreNotSuggestedTogetherAgain()
    {
        var b = pg.BusinessY;
        var a = await With(b, h => h.Suppliers.CreateAsync(new SaveSupplierDto("אבני חן כהן", null, null)));
        var c = await With(b, h => h.Suppliers.CreateAsync(new SaveSupplierDto("אבני חן כהן ובניו", null, null)));
        Assert.Contains(await With(b, h => h.Suppliers.SimilarAsync()), g => g.Any(s => s.Id == a.Id) && g.Any(s => s.Id == c.Id));

        await With(b, h => h.Suppliers.MarkDifferentAsync([a.Id, c.Id]));
        Assert.DoesNotContain(await With(b, h => h.Suppliers.SimilarAsync()), g => g.Any(s => s.Id == a.Id) && g.Any(s => s.Id == c.Id));
    }

    // ── Isolation ─────────────────────────────────────────────────────────────

    [Fact]
    public async Task AnotherBusiness_NeverSeesOrTouchesTheBooks()
    {
        var mine = pg.BusinessV;
        var other = pg.BusinessW;
        var created = await With(mine, h => h.Intake.CreateManualAsync(new SaveExpenseDto(D(2031, 12, 1), 10, "פרטי", SupplierName: "ספק פרטי")));

        await Assert.ThrowsAsync<NotFoundException>(() => With(other, h => h.Expenses.GetAsync(created.Expense!.Id)));
        await Assert.ThrowsAsync<NotFoundException>(() => With(other, h => h.Expenses.DeleteAsync(created.Expense!.Id)));
        Assert.Empty(await With(other, h => h.Suppliers.ListAsync()));
        Assert.Empty((await With(other, h => h.Expenses.ListAsync(null, null, null, null, null, null, null))).Items);
    }
}
