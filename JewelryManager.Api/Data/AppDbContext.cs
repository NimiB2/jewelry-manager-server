using JewelryManager.Api.Data.Entities;
using Microsoft.EntityFrameworkCore;

namespace JewelryManager.Api.Data;

/// <summary>
/// The single gateway to the PostgreSQL database.
/// EF Core creates one instance of this per HTTP request (scoped lifetime).
/// DbSet properties represent database tables — one per entity.
/// </summary>
public class AppDbContext(DbContextOptions<AppDbContext> options) : DbContext(options)
{
    public DbSet<Business> Businesses => Set<Business>();
    public DbSet<User> Users => Set<User>();
    public DbSet<Collection> Collections => Set<Collection>();
    public DbSet<Settings> Settings => Set<Settings>();
    public DbSet<Material> Materials => Set<Material>();
    public DbSet<FeeItem> FeeItems => Set<FeeItem>();
    public DbSet<PricingAdditionCategory> PricingAdditionCategories => Set<PricingAdditionCategory>();
    public DbSet<PricingAdditionItem> PricingAdditionItems => Set<PricingAdditionItem>();
    public DbSet<PreparationStage> PreparationStages => Set<PreparationStage>();
    public DbSet<ProductAdditionType> ProductAdditionTypes => Set<ProductAdditionType>();
    public DbSet<DiscountPreset> DiscountPresets => Set<DiscountPreset>();
    public DbSet<Order> Orders => Set<Order>();
    public DbSet<OrderLineItem> OrderLineItems => Set<OrderLineItem>();
    public DbSet<Product> Products => Set<Product>();
    public DbSet<ProductCollection> ProductCollections => Set<ProductCollection>();
    public DbSet<ProductAddition> ProductAdditions => Set<ProductAddition>();

    // The first expenses model, read-only since the finances redesign (its tables keep their names).
    public DbSet<LegacyExpense> LegacyExpenses => Set<LegacyExpense>();
    public DbSet<LegacyRecurringExpense> LegacyRecurringExpenses => Set<LegacyRecurringExpense>();

    public DbSet<Expense> Expenses => Set<Expense>();
    public DbSet<Document> Documents => Set<Document>();
    public DbSet<ExpenseDocument> ExpenseDocuments => Set<ExpenseDocument>();
    public DbSet<ExpenseStatementLine> ExpenseStatementLines => Set<ExpenseStatementLine>();
    public DbSet<Supplier> Suppliers => Set<Supplier>();
    public DbSet<SupplierAlias> SupplierAliases => Set<SupplierAlias>();
    public DbSet<CostCategory> CostCategories => Set<CostCategory>();
    public DbSet<ExpectedCharge> ExpectedCharges => Set<ExpectedCharge>();
    public DbSet<OwnerDraw> OwnerDraws => Set<OwnerDraw>();
    public DbSet<OrderPayment> OrderPayments => Set<OrderPayment>();
    public DbSet<MarketingBudget> MarketingBudgets => Set<MarketingBudget>();
    public DbSet<DataMigrationRun> DataMigrationRuns => Set<DataMigrationRun>();
    public DbSet<SupplierDistinctPair> SupplierDistinctPairs => Set<SupplierDistinctPair>();
    public DbSet<Income> Incomes => Set<Income>();
    public DbSet<TaskItem> Tasks => Set<TaskItem>();
    public DbSet<ExpenseType> ExpenseTypes => Set<ExpenseType>();
    public DbSet<ExpenseSupplier> ExpenseSuppliers => Set<ExpenseSupplier>();
    public DbSet<ExpenseGroup> ExpenseGroups => Set<ExpenseGroup>();
    public DbSet<TaskCategory> TaskCategories => Set<TaskCategory>();
    public DbSet<StatementFile> StatementFiles => Set<StatementFile>();
    public DbSet<StatementLine> StatementLines => Set<StatementLine>();
    public DbSet<CardSettlementKeyword> CardSettlementKeywords => Set<CardSettlementKeyword>();
    public DbSet<StatementMonthClose> StatementMonthCloses => Set<StatementMonthClose>();

    // The WhatsApp agent (tables are configured in AgentModelConfiguration).
    public DbSet<AgentUser> AgentUsers => Set<AgentUser>();
    public DbSet<AgentMessage> AgentMessages => Set<AgentMessage>();
    public DbSet<AgentPendingAction> AgentPendingActions => Set<AgentPendingAction>();
    public DbSet<AgentPreference> AgentPreferences => Set<AgentPreference>();
    public DbSet<AgentAlias> AgentAliases => Set<AgentAlias>();
    public DbSet<AgentUsage> AgentUsages => Set<AgentUsage>();
    public DbSet<AgentAuditEntry> AgentAuditEntries => Set<AgentAuditEntry>();
    public DbSet<AgentProcessedMessage> AgentProcessedMessages => Set<AgentProcessedMessage>();
    public DbSet<AgentProactiveSent> AgentProactiveLog => Set<AgentProactiveSent>();
    public DbSet<CoachItem> CoachItems => Set<CoachItem>();
    public DbSet<CoachFocus> CoachFocuses => Set<CoachFocus>();
    public DbSet<CoachOccasion> CoachOccasions => Set<CoachOccasion>();
    public DbSet<RecurringObligation> RecurringObligations => Set<RecurringObligation>();
    public DbSet<MetalMapping> MetalMappings => Set<MetalMapping>();
    public DbSet<MetalPriceReading> MetalPriceReadings => Set<MetalPriceReading>();
    public DbSet<TaskChange> TaskChanges => Set<TaskChange>();

    // More DbSets will be added here as features are built.

    protected override void OnModelCreating(ModelBuilder b)
    {
        AgentModelConfiguration.Configure(b);

        // ── Business ──────────────────────────────────────────────────────────
        b.Entity<Business>(e =>
        {
            e.Property(x => x.Branding).HasColumnType("jsonb");
            e.Property(x => x.ShopifySettings).HasColumnType("jsonb");
        });

        // Enums are stored as readable strings instead of integers.
        b.Entity<User>().Property(u => u.Role).HasConversion<string>();

        // ── Settings ──────────────────────────────────────────────────────────
        b.Entity<Settings>(e =>
        {
            e.ToTable("Settings");
            e.Property(s => s.LaborHourRate).HasPrecision(18, 4);
            e.Property(s => s.ProfitFloorPercent).HasPrecision(18, 4);
            e.Property(s => s.TestOrderPrefix).HasMaxLength(50).HasDefaultValue("בדיקה");
            e.Property(s => s.VatReportingMonths).HasDefaultValue(2);
            e.Property(s => s.SafetyBuffer).HasPrecision(18, 2);
            e.Property(s => s.MarketingPercent).HasPrecision(5, 2);

            // One settings row per business.
            e.HasIndex(s => s.BusinessId).IsUnique();

            e.HasOne(s => s.Business)
             .WithMany()
             .HasForeignKey(s => s.BusinessId)
             .OnDelete(DeleteBehavior.Cascade);
        });

        // ── Settings lists ────────────────────────────────────────────────────
        // Names are unique per business: the UI identifies rows by name and the
        // pricing code looks materials up by it.
        b.Entity<Material>(e =>
        {
            e.HasIndex(m => new { m.BusinessId, m.Name }).IsUnique();
            e.Property(m => m.PricePerGram).HasPrecision(18, 4);
            e.Property(m => m.LaborHours).HasPrecision(18, 4);
            e.Property(m => m.ProfitMultiplier).HasPrecision(18, 4);
            e.HasOne<Business>().WithMany().HasForeignKey(m => m.BusinessId).OnDelete(DeleteBehavior.Cascade);
        });

        b.Entity<FeeItem>(e =>
        {
            e.HasIndex(f => new { f.BusinessId, f.Name }).IsUnique();

            // At most one fee per formula role in a business; extra fees have no key.
            e.HasIndex(f => new { f.BusinessId, f.Key }).IsUnique().HasFilter("\"Key\" IS NOT NULL");
            e.Property(f => f.Percent).HasPrecision(18, 4);
            e.HasOne<Business>().WithMany().HasForeignKey(f => f.BusinessId).OnDelete(DeleteBehavior.Cascade);
        });

        b.Entity<PricingAdditionCategory>(e =>
        {
            e.HasIndex(c => new { c.BusinessId, c.Name }).IsUnique();
            e.Property(c => c.BasePrice).HasPrecision(18, 4);
            e.HasOne<Business>().WithMany().HasForeignKey(c => c.BusinessId).OnDelete(DeleteBehavior.Cascade);
        });

        b.Entity<PricingAdditionItem>(e =>
        {
            e.HasIndex(i => new { i.CategoryId, i.Name }).IsUnique();
            e.HasIndex(i => i.BusinessId);
            e.Property(i => i.Price).HasPrecision(18, 4);
            e.HasOne(i => i.Category).WithMany(c => c.Items).HasForeignKey(i => i.CategoryId).OnDelete(DeleteBehavior.Cascade);
            e.HasOne<Business>().WithMany().HasForeignKey(i => i.BusinessId).OnDelete(DeleteBehavior.Cascade);
        });

        // ── Orders ────────────────────────────────────────────────────────────
        b.Entity<Order>(e =>
        {
            e.HasIndex(o => new { o.BusinessId, o.Number }).IsUnique();
            e.HasIndex(o => new { o.BusinessId, o.Date });
            e.Property(o => o.ExternalId).HasMaxLength(40);
            e.Property(o => o.ExternalName).HasMaxLength(50);

            // The same store order can arrive twice (the store retries); it must become one order.
            e.HasIndex(o => new { o.BusinessId, o.ExternalId }).IsUnique().HasFilter("\"ExternalId\" IS NOT NULL");
            e.Property(o => o.Amount).HasPrecision(18, 2);
            e.Property(o => o.FinalAmount).HasPrecision(18, 2);
            e.Property(o => o.LaborHourRate).HasPrecision(18, 4);
            e.Property(o => o.Status).HasConversion<string>();
            e.Property(o => o.Source).HasConversion<string>();
            e.Property(o => o.StoreAlert).HasConversion<string>().HasMaxLength(20).HasDefaultValue(StoreOrderAlert.None);
            e.Property(o => o.StoreFingerprint).HasMaxLength(64);
            e.Property(o => o.CustomerPhone).HasMaxLength(30);
            e.HasOne<Business>().WithMany().HasForeignKey(o => o.BusinessId).OnDelete(DeleteBehavior.Cascade);
        });

        b.Entity<OrderLineItem>(e =>
        {
            e.HasIndex(i => i.OrderId);
            e.HasIndex(i => i.BusinessId);
            e.Property(i => i.UnitPrice).HasPrecision(18, 2);
            e.Property(i => i.WorkHours).HasPrecision(18, 4);
            e.Property(i => i.ListPrice).HasPrecision(18, 2);
            e.Property(i => i.ExpectedMaterialCost).HasPrecision(18, 2);
            e.Property(i => i.Note).HasMaxLength(500);
            e.Property(i => i.ExternalProductId).HasMaxLength(40);
            e.HasOne(i => i.Order).WithMany(o => o.Items).HasForeignKey(i => i.OrderId).OnDelete(DeleteBehavior.Cascade);

            // Deleting a product must not rewrite history: the line keeps its snapshot, only the link goes.
            e.HasOne<Product>().WithMany().HasForeignKey(i => i.ProductId).OnDelete(DeleteBehavior.SetNull);
            e.HasOne<Business>().WithMany().HasForeignKey(i => i.BusinessId).OnDelete(DeleteBehavior.Cascade);
        });

        b.Entity<DiscountPreset>(e =>
        {
            e.HasIndex(d => new { d.BusinessId, d.Percent }).IsUnique();
            e.Property(d => d.Percent).HasPrecision(5, 2);
            e.HasOne<Business>().WithMany().HasForeignKey(d => d.BusinessId).OnDelete(DeleteBehavior.Cascade);
        });

        b.Entity<ProductAdditionType>(e =>
        {
            e.HasIndex(t => new { t.BusinessId, t.Name }).IsUnique();
            e.HasOne<Business>().WithMany().HasForeignKey(t => t.BusinessId).OnDelete(DeleteBehavior.Cascade);
        });

        // ── Products ──────────────────────────────────────────────────────────
        b.Entity<Product>(e =>
        {
            e.HasIndex(p => p.BusinessId);
            e.Property(p => p.Weight).HasPrecision(18, 4);
            e.Property(p => p.AdditionalWorkHours).HasPrecision(18, 4);
            e.Property(p => p.SitePrice).HasPrecision(18, 4);
            e.Property(p => p.ShopifyName).HasMaxLength(300);
            e.Property(p => p.ShopifyProductId).HasMaxLength(40);
            e.Property(p => p.ShopifyVariants).HasColumnType("jsonb");

            // A store product can be linked to only one catalog product.
            e.HasIndex(p => new { p.BusinessId, p.ShopifyProductId }).IsUnique().HasFilter("\"ShopifyProductId\" IS NOT NULL");
            e.HasOne<Business>().WithMany().HasForeignKey(p => p.BusinessId).OnDelete(DeleteBehavior.Cascade);
        });

        b.Entity<ProductCollection>(e =>
        {
            e.HasKey(pc => new { pc.ProductId, pc.CollectionId });
            e.HasIndex(pc => pc.BusinessId);
            e.HasIndex(pc => pc.CollectionId);
            e.HasOne(pc => pc.Product).WithMany(p => p.Collections).HasForeignKey(pc => pc.ProductId).OnDelete(DeleteBehavior.Cascade);
            e.HasOne(pc => pc.Collection).WithMany(c => c.Products).HasForeignKey(pc => pc.CollectionId).OnDelete(DeleteBehavior.Cascade);
            e.HasOne<Business>().WithMany().HasForeignKey(pc => pc.BusinessId).OnDelete(DeleteBehavior.Cascade);
        });

        b.Entity<ProductAddition>(e =>
        {
            e.HasIndex(a => a.ProductId);
            e.HasIndex(a => a.BusinessId);
            e.Property(a => a.Price).HasPrecision(18, 4);
            e.HasOne(a => a.Product).WithMany(p => p.Additions).HasForeignKey(a => a.ProductId).OnDelete(DeleteBehavior.Cascade);
            e.HasOne<Business>().WithMany().HasForeignKey(a => a.BusinessId).OnDelete(DeleteBehavior.Cascade);
        });

        b.Entity<PreparationStage>(e =>
        {
            e.HasIndex(s => new { s.BusinessId, s.Name }).IsUnique();
            e.HasOne<Business>().WithMany().HasForeignKey(s => s.BusinessId).OnDelete(DeleteBehavior.Cascade);
        });

        // ── Finances ──────────────────────────────────────────────────────────
        b.Entity<LegacyRecurringExpense>(e =>
        {
            e.ToTable("RecurringExpenses");
            e.HasIndex(r => new { r.BusinessId, r.IsActive });
            e.Property(r => r.Amount).HasPrecision(18, 2);
            e.Property(r => r.Category).HasConversion<string>();
            e.Property(r => r.Description).HasMaxLength(300);
            e.Property(r => r.TypeName).HasMaxLength(100);
            e.Property(r => r.Supplier).HasMaxLength(100);
            e.HasOne<Business>().WithMany().HasForeignKey(r => r.BusinessId).OnDelete(DeleteBehavior.Cascade);
        });

        b.Entity<LegacyExpense>(e =>
        {
            e.ToTable("Expenses");
            e.HasIndex(x => new { x.BusinessId, x.Date });
            e.HasIndex(x => x.SeriesId);
            e.Property(x => x.Amount).HasPrecision(18, 2);
            e.Property(x => x.Category).HasConversion<string>();
            e.Property(x => x.Description).HasMaxLength(300);
            e.Property(x => x.TypeName).HasMaxLength(100);
            e.Property(x => x.Supplier).HasMaxLength(100);
            e.Property(x => x.Notes).HasMaxLength(1000);
            e.Property(x => x.InvoiceStoredName).HasMaxLength(100);
            e.Property(x => x.InvoiceFileName).HasMaxLength(260);
            e.Property(x => x.InvoiceContentType).HasMaxLength(100);
            e.HasIndex(x => x.OrderId);
            e.HasOne<Business>().WithMany().HasForeignKey(x => x.BusinessId).OnDelete(DeleteBehavior.Cascade);

            // An order is only soft-deleted, but if one is ever removed the expense stays.
            e.HasOne<Order>().WithMany().HasForeignKey(x => x.OrderId).OnDelete(DeleteBehavior.SetNull);

            // Stopping a series must not erase the expenses it already produced.
            e.HasOne<LegacyRecurringExpense>().WithMany().HasForeignKey(x => x.SeriesId).OnDelete(DeleteBehavior.SetNull);
        });

        b.Entity<Income>(e =>
        {
            e.HasIndex(x => new { x.BusinessId, x.Date });

            // One income per order: completing an order twice can never double the books.
            e.HasIndex(x => x.OrderId).IsUnique().HasFilter("\"OrderId\" IS NOT NULL");
            e.Property(x => x.Amount).HasPrecision(18, 2);
            e.Property(x => x.WorkHours).HasPrecision(18, 4);
            e.Property(x => x.LaborHourRate).HasPrecision(18, 4);
            e.Property(x => x.Category).HasConversion<string>();
            e.Property(x => x.Description).HasMaxLength(300);
            e.HasOne<Business>().WithMany().HasForeignKey(x => x.BusinessId).OnDelete(DeleteBehavior.Cascade);
            e.HasOne<Order>().WithMany().HasForeignKey(x => x.OrderId).OnDelete(DeleteBehavior.Cascade);
        });

        b.Entity<ExpenseType>(e =>
        {
            e.HasIndex(t => new { t.BusinessId, t.Name }).IsUnique();
            e.HasOne<Business>().WithMany().HasForeignKey(t => t.BusinessId).OnDelete(DeleteBehavior.Cascade);
        });

        b.Entity<ExpenseSupplier>(e =>
        {
            e.HasIndex(s => new { s.BusinessId, s.Name }).IsUnique();
            e.Property(s => s.Name).HasMaxLength(100);
            e.HasOne<Business>().WithMany().HasForeignKey(s => s.BusinessId).OnDelete(DeleteBehavior.Cascade);
        });

        b.Entity<ExpenseGroup>(e =>
        {
            e.HasIndex(g => new { g.BusinessId, g.Name }).IsUnique();
            e.Property(g => g.Name).HasMaxLength(100);
            e.HasOne<Business>().WithMany().HasForeignKey(g => g.BusinessId).OnDelete(DeleteBehavior.Cascade);
        });

        b.Entity<TaskCategory>(e =>
        {
            e.HasIndex(c => new { c.BusinessId, c.Name }).IsUnique();
            e.Property(c => c.Name).HasMaxLength(100);
            e.HasOne<Business>().WithMany().HasForeignKey(c => c.BusinessId).OnDelete(DeleteBehavior.Cascade);
        });

        // ── Statements ────────────────────────────────────────────────────────
        b.Entity<StatementFile>(e =>
        {
            // The same file cannot be uploaded twice.
            e.HasIndex(f => new { f.BusinessId, f.FileHash }).IsUnique();
            e.Property(f => f.FileName).HasMaxLength(260);
            e.Property(f => f.FileHash).HasMaxLength(64);
            e.Property(f => f.Source).HasConversion<string>().HasMaxLength(10);
            e.Property(f => f.TotalOut).HasPrecision(18, 2);
            e.HasOne<Business>().WithMany().HasForeignKey(f => f.BusinessId).OnDelete(DeleteBehavior.Cascade);
        });

        b.Entity<StatementLine>(e =>
        {
            e.HasIndex(l => new { l.BusinessId, l.Date });
            e.HasIndex(l => l.FileId);

            // The same row in two overlapping statements is one row.
            e.HasIndex(l => new { l.BusinessId, l.Fingerprint }).IsUnique();

            // An expense belongs to at most one statement line: the database itself blocks a double link.
            e.HasIndex(l => l.ExpenseId).IsUnique().HasFilter("\"ExpenseId\" IS NOT NULL");
            e.Property(l => l.Amount).HasPrecision(18, 2);
            e.Property(l => l.Description).HasMaxLength(300);
            e.Property(l => l.Reference).HasMaxLength(60);
            e.Property(l => l.Fingerprint).HasMaxLength(64);
            e.Property(l => l.Source).HasConversion<string>().HasMaxLength(10);
            e.Property(l => l.Status).HasConversion<string>().HasMaxLength(20);
            e.HasOne<StatementFile>().WithMany().HasForeignKey(l => l.FileId).OnDelete(DeleteBehavior.Cascade);
            e.HasOne<Business>().WithMany().HasForeignKey(l => l.BusinessId).OnDelete(DeleteBehavior.Cascade);

            // Deleting an expense sends its line back to pending, so the money is never silently lost.
            e.HasOne<LegacyExpense>().WithMany().HasForeignKey(l => l.ExpenseId).OnDelete(DeleteBehavior.SetNull);
            e.HasOne<StatementFile>().WithMany().HasForeignKey(l => l.CoveredByFileId).OnDelete(DeleteBehavior.SetNull);
        });

        b.Entity<CardSettlementKeyword>(e =>
        {
            e.HasIndex(k => new { k.BusinessId, k.Keyword }).IsUnique();
            e.Property(k => k.Keyword).HasMaxLength(60);
            e.HasOne<Business>().WithMany().HasForeignKey(k => k.BusinessId).OnDelete(DeleteBehavior.Cascade);
        });

        b.Entity<StatementMonthClose>(e =>
        {
            e.HasIndex(m => new { m.BusinessId, m.Month }).IsUnique();
            e.Property(m => m.Month).HasMaxLength(7);
            e.HasOne<Business>().WithMany().HasForeignKey(m => m.BusinessId).OnDelete(DeleteBehavior.Cascade);
        });

        // ── Books (the finances model since the redesign) ─────────────────────
        b.Entity<Document>(e =>
        {
            e.HasIndex(d => new { d.BusinessId, d.FileHash });
            e.HasIndex(d => new { d.BusinessId, d.SupplierTaxId, d.DocumentNumber });
            // A first-model expense is copied once at most.
            e.HasIndex(d => d.LegacyExpenseId).IsUnique().HasFilter("\"LegacyExpenseId\" IS NOT NULL");
            e.Property(d => d.StoredName).HasMaxLength(100);
            e.Property(d => d.FileName).HasMaxLength(260);
            e.Property(d => d.ContentType).HasMaxLength(100);
            e.Property(d => d.FileHash).HasMaxLength(64);
            e.Property(d => d.DocumentNumber).HasMaxLength(60);
            e.Property(d => d.SupplierTaxId).HasMaxLength(20);
            e.Property(d => d.SupplierName).HasMaxLength(100);
            e.Property(d => d.Description).HasMaxLength(300);
            e.Property(d => d.Currency).HasMaxLength(3);
            e.Property(d => d.Total).HasPrecision(18, 2);
            e.Property(d => d.VatAmount).HasPrecision(18, 2);
            e.Property(d => d.Source).HasConversion<string>().HasMaxLength(10);
            e.Property(d => d.ReadStatus).HasConversion<string>().HasMaxLength(10);
            e.HasIndex(d => new { d.BusinessId, d.Dismissed });
            e.HasOne<Business>().WithMany().HasForeignKey(d => d.BusinessId).OnDelete(DeleteBehavior.Cascade);
        });

        b.Entity<CostCategory>(e =>
        {
            e.HasIndex(c => new { c.BusinessId, c.Name }).IsUnique();
            e.Property(c => c.Name).HasMaxLength(100);
            e.Property(c => c.Bucket).HasConversion<string>().HasMaxLength(20);
            e.HasOne<Business>().WithMany().HasForeignKey(c => c.BusinessId).OnDelete(DeleteBehavior.Cascade);
        });

        b.Entity<Supplier>(e =>
        {
            e.HasIndex(x => new { x.BusinessId, x.Name }).IsUnique();
            // A tax id names one supplier: two suppliers with it would be the same one twice.
            e.HasIndex(x => new { x.BusinessId, x.TaxId }).IsUnique().HasFilter("\"TaxId\" IS NOT NULL");
            e.Property(x => x.Name).HasMaxLength(100);
            e.Property(x => x.TaxId).HasMaxLength(20);
            e.HasOne<CostCategory>().WithMany().HasForeignKey(x => x.DefaultCategoryId).OnDelete(DeleteBehavior.SetNull);
            e.HasOne<Business>().WithMany().HasForeignKey(x => x.BusinessId).OnDelete(DeleteBehavior.Cascade);
        });

        b.Entity<SupplierAlias>(e =>
        {
            // One spelling points to one supplier, so a name can never be resolved two ways.
            e.HasIndex(a => new { a.BusinessId, a.Key }).IsUnique();
            e.HasIndex(a => a.SupplierId);
            e.Property(a => a.Text).HasMaxLength(300);
            e.Property(a => a.Key).HasMaxLength(300);
            e.Property(a => a.Source).HasConversion<string>().HasMaxLength(10);
            e.HasOne<Supplier>().WithMany().HasForeignKey(a => a.SupplierId).OnDelete(DeleteBehavior.Cascade);
            e.HasOne<Business>().WithMany().HasForeignKey(a => a.BusinessId).OnDelete(DeleteBehavior.Cascade);
        });

        b.Entity<SupplierDistinctPair>(e =>
        {
            e.HasKey(p => new { p.BusinessId, p.FirstId, p.SecondId });
            e.HasOne<Supplier>().WithMany().HasForeignKey(p => p.FirstId).OnDelete(DeleteBehavior.Cascade);
            e.HasOne<Supplier>().WithMany().HasForeignKey(p => p.SecondId).OnDelete(DeleteBehavior.Cascade);
            e.HasOne<Business>().WithMany().HasForeignKey(p => p.BusinessId).OnDelete(DeleteBehavior.Cascade);
        });

        b.Entity<ExpectedCharge>(e =>
        {
            e.HasIndex(c => new { c.BusinessId, c.IsActive });
            e.Property(c => c.Description).HasMaxLength(300);
            e.Property(c => c.Amount).HasPrecision(18, 2);
            e.Property(c => c.TolerancePercent).HasPrecision(9, 2);
            e.HasOne<Supplier>().WithMany().HasForeignKey(c => c.SupplierId).OnDelete(DeleteBehavior.SetNull);
            e.HasOne<CostCategory>().WithMany().HasForeignKey(c => c.CategoryId).OnDelete(DeleteBehavior.SetNull);
            e.HasOne<Business>().WithMany().HasForeignKey(c => c.BusinessId).OnDelete(DeleteBehavior.Cascade);
        });

        b.Entity<Expense>(e =>
        {
            e.ToTable("ExpenseEntries");
            e.HasIndex(x => new { x.BusinessId, x.Date });
            e.HasIndex(x => x.SupplierId);
            e.HasIndex(x => x.OrderId);
            e.HasIndex(x => x.ExpectedChargeId);
            e.HasIndex(x => x.LegacyExpenseId).IsUnique().HasFilter("\"LegacyExpenseId\" IS NOT NULL");
            e.Property(x => x.Amount).HasPrecision(18, 2);
            e.Property(x => x.VatAmount).HasPrecision(18, 2);
            e.Property(x => x.Description).HasMaxLength(300);
            e.Property(x => x.Notes).HasMaxLength(1000);
            e.Property(x => x.VatPeriod).HasMaxLength(7);
            e.HasOne<Supplier>().WithMany().HasForeignKey(x => x.SupplierId).OnDelete(DeleteBehavior.SetNull);
            e.HasOne<CostCategory>().WithMany().HasForeignKey(x => x.CategoryId).OnDelete(DeleteBehavior.SetNull);
            e.HasOne<Order>().WithMany().HasForeignKey(x => x.OrderId).OnDelete(DeleteBehavior.SetNull);
            e.HasOne<ExpectedCharge>().WithMany().HasForeignKey(x => x.ExpectedChargeId).OnDelete(DeleteBehavior.SetNull);
            e.HasOne<Expense>().WithMany().HasForeignKey(x => x.PossibleDuplicateOfId).OnDelete(DeleteBehavior.SetNull);
            e.HasOne<Business>().WithMany().HasForeignKey(x => x.BusinessId).OnDelete(DeleteBehavior.Cascade);
        });

        // Links are rows of their own, so the database keeps them consistent: removing an expense removes
        // its links, and a receipt or a charge can never be removed while an expense still points to it.
        b.Entity<ExpenseDocument>(e =>
        {
            e.HasKey(x => new { x.ExpenseId, x.DocumentId });
            e.HasIndex(x => x.DocumentId);
            e.HasIndex(x => x.BusinessId);
            e.Property(x => x.Amount).HasPrecision(18, 2);
            e.HasOne<Expense>().WithMany().HasForeignKey(x => x.ExpenseId).OnDelete(DeleteBehavior.Cascade);
            e.HasOne<Document>().WithMany().HasForeignKey(x => x.DocumentId).OnDelete(DeleteBehavior.Restrict);
            e.HasOne<Business>().WithMany().HasForeignKey(x => x.BusinessId).OnDelete(DeleteBehavior.Cascade);
        });

        b.Entity<ExpenseStatementLine>(e =>
        {
            e.HasKey(x => new { x.ExpenseId, x.StatementLineId });
            e.HasIndex(x => x.StatementLineId);
            e.HasIndex(x => x.BusinessId);
            e.Property(x => x.Amount).HasPrecision(18, 2);
            e.HasOne<Expense>().WithMany().HasForeignKey(x => x.ExpenseId).OnDelete(DeleteBehavior.Cascade);
            e.HasOne<StatementLine>().WithMany().HasForeignKey(x => x.StatementLineId).OnDelete(DeleteBehavior.Restrict);
            e.HasOne<Business>().WithMany().HasForeignKey(x => x.BusinessId).OnDelete(DeleteBehavior.Cascade);
        });

        b.Entity<OwnerDraw>(e =>
        {
            e.HasIndex(d => new { d.BusinessId, d.Date });
            e.HasIndex(d => d.StatementLineId).IsUnique().HasFilter("\"StatementLineId\" IS NOT NULL");
            e.Property(d => d.Amount).HasPrecision(18, 2);
            e.Property(d => d.Note).HasMaxLength(300);
            e.HasOne<StatementLine>().WithMany().HasForeignKey(d => d.StatementLineId).OnDelete(DeleteBehavior.SetNull);
            e.HasOne<Business>().WithMany().HasForeignKey(d => d.BusinessId).OnDelete(DeleteBehavior.Cascade);
        });

        b.Entity<OrderPayment>(e =>
        {
            e.HasIndex(p => new { p.BusinessId, p.Date });
            e.HasIndex(p => p.OrderId);
            e.Property(p => p.Amount).HasPrecision(18, 2);
            e.Property(p => p.OrderLabel).HasMaxLength(200);
            e.Property(p => p.Note).HasMaxLength(300);
            e.Property(p => p.Kind).HasConversion<string>().HasMaxLength(10);
            e.Property(p => p.Method).HasConversion<string>().HasMaxLength(10);
            e.HasOne<Order>().WithMany().HasForeignKey(p => p.OrderId).OnDelete(DeleteBehavior.SetNull);
            e.HasOne<Business>().WithMany().HasForeignKey(p => p.BusinessId).OnDelete(DeleteBehavior.Cascade);
        });

        b.Entity<MarketingBudget>(e =>
        {
            e.HasIndex(m => new { m.BusinessId, m.Month }).IsUnique();
            e.Property(m => m.Month).HasMaxLength(7);
            e.Property(m => m.Amount).HasPrecision(18, 2);
            e.HasOne<Business>().WithMany().HasForeignKey(m => m.BusinessId).OnDelete(DeleteBehavior.Cascade);
        });

        b.Entity<DataMigrationRun>(e =>
        {
            e.HasIndex(r => new { r.BusinessId, r.Name }).IsUnique();
            e.Property(r => r.Name).HasMaxLength(100);
            e.HasOne<Business>().WithMany().HasForeignKey(r => r.BusinessId).OnDelete(DeleteBehavior.Cascade);
        });

        // ── Tasks ─────────────────────────────────────────────────────────────
        b.Entity<TaskItem>(e =>
        {
            e.ToTable("Tasks");
            e.Property(t => t.Category).HasMaxLength(100);
            e.HasIndex(t => new { t.BusinessId, t.Status });
            e.HasIndex(t => t.OrderId);
            e.Property(t => t.Title).HasMaxLength(200);
            e.Property(t => t.Content).HasMaxLength(4000);
            e.Property(t => t.Status).HasConversion<string>();
            e.HasOne<Business>().WithMany().HasForeignKey(t => t.BusinessId).OnDelete(DeleteBehavior.Cascade);

            // Orders are only soft-deleted, but if one is ever removed the task stays.
            e.HasOne<Order>().WithMany().HasForeignKey(t => t.OrderId).OnDelete(DeleteBehavior.SetNull);
        });

        // ── User ──────────────────────────────────────────────────────────────
        b.Entity<User>(e =>
        {
            // FirebaseUid must be unique across all users (replaces @@unique in Prisma).
            // IsUnique(false) is NOT what we want — just omit the false to make it unique.
            e.HasIndex(u => u.FirebaseUid).IsUnique();

            // Index on BusinessId speeds up queries that filter by tenant.
            e.HasIndex(u => u.BusinessId);

            // Defines the FK relationship: User.BusinessId → Business.Id
            e.HasOne(u => u.Business)
             .WithMany(b => b.Users)
             .HasForeignKey(u => u.BusinessId)
             .OnDelete(DeleteBehavior.SetNull); // if a business is deleted, don't delete the user
        });

        // ── Collection ────────────────────────────────────────────────────────
        b.Entity<Collection>(e =>
        {
            e.Property(c => c.FixedWorkHours).HasPrecision(18, 4);
            e.HasIndex(c => c.BusinessId);

            e.HasOne(c => c.Business)
             .WithMany(b => b.Collections)
             .HasForeignKey(c => c.BusinessId)
             .OnDelete(DeleteBehavior.Cascade);
        });

        base.OnModelCreating(b);
    }
}
