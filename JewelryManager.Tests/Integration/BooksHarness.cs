using JewelryManager.Api.Auth;
using JewelryManager.Api.Data;
using JewelryManager.Api.Features.Books;
using JewelryManager.Api.Features.Categories;
using JewelryManager.Api.Features.Documents;
using JewelryManager.Api.Features.Expenses;
using JewelryManager.Api.Features.Finances;
using JewelryManager.Api.Features.Invoices;
using JewelryManager.Api.Features.Payments;
using JewelryManager.Api.Features.RecurringCharges;
using JewelryManager.Api.Features.Statements;
using JewelryManager.Api.Features.Suppliers;
using Microsoft.Extensions.Logging.Abstractions;

namespace JewelryManager.Tests.Integration;

/// <summary>The books' services wired the way the app wires them, for one business and one DbContext.</summary>
public sealed class BooksHarness
{
    public static readonly LocalInvoiceStorage DefaultStorage = new(Path.Combine(Path.GetTempPath(), "jewelry-manager-tests-invoices"));

    public BooksHarness(AppDbContext db, Guid businessId, IInvoiceReader? reader = null, IInvoiceStorage? storage = null)
    {
        Db = db;
        Tenant = PostgresFixture.TenantFor(businessId);
        Storage = storage ?? DefaultStorage;
        Suppliers = new SuppliersService(db, Tenant);
        Categories = new CategoriesService(db, Tenant);
        Expenses = new ExpensesService(db, Tenant, Suppliers);
        Documents = new DocumentsService(db, Tenant, Storage, new InvoiceReadingService(db, Tenant, reader ?? new NullInvoiceReader()));
        Intake = new ExpenseIntakeService(db, Tenant, Expenses, Suppliers, Documents);
        Recurring = new RecurringChargesService(db, Tenant, Suppliers, Intake);
        Payments = new OrderPaymentsService(db, Tenant);
        Inbox = new InboxService(db, Tenant, Expenses, Intake, Suppliers, Recurring);
        Finances = new FinancesService(db, Tenant, Expenses);
        Books = new BooksService(db, Tenant, Recurring, Inbox, Finances);
        Export = new AccountantExportService(db, Tenant, Storage);
        Statements = new StatementsService(db, Tenant, new StatementFileParser(), Intake);
        Importer = new LegacyBooksImporter(db, Storage, NullLogger<LegacyBooksImporter>.Instance);
    }

    public AppDbContext Db { get; }
    public CurrentUserAccessor Tenant { get; }
    public IInvoiceStorage Storage { get; }
    public SuppliersService Suppliers { get; }
    public CategoriesService Categories { get; }
    public ExpensesService Expenses { get; }
    public DocumentsService Documents { get; }
    public ExpenseIntakeService Intake { get; }
    public RecurringChargesService Recurring { get; }
    public OrderPaymentsService Payments { get; }
    public InboxService Inbox { get; }
    public BooksService Books { get; }
    public AccountantExportService Export { get; }
    public StatementsService Statements { get; }
    public FinancesService Finances { get; }
    public LegacyBooksImporter Importer { get; }
}
