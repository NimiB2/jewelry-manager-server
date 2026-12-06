using JewelryManager.Api.Common.Configuration;
using JewelryManager.Api.Data;
using JewelryManager.Tools;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;

// Usage (from server-dotnet/):
//   dotnet run --project JewelryManager.Tools -- import-products <file.json> [--dry-run]
//   dotnet run --project JewelryManager.Tools -- import-orders <orders_export.csv> [--dry-run]
//   dotnet run --project JewelryManager.Tools -- export-products <products.xlsx>
//   dotnet run --project JewelryManager.Tools -- update-products <products.xlsx> [--dry-run]
// The connection string comes from JewelryManager.Api/appsettings.Development.json or the
// ConnectionStrings__Default environment variable. Nothing secret is printed.

if (args.Length < 1 || (args[0] is not ("status" or "relink-orders" or "backfill-order-rates" or "expenses-report") && args.Length < 2)
    || args[0] is not ("status" or "expenses-report" or "replace-products" or "import-products" or "import-orders" or "export-products" or "update-products" or "prepare-review" or "make-single-sheet" or "relink-orders" or "reprice-products" or "read-invoices" or "export-settings" or "import-settings" or "backfill-order-rates" or "import-expenses"))
{
    Console.WriteLine("Usage: status   (what is in the database this tool points at)");
    Console.WriteLine("       import-products <file.json> [--dry-run]");
    Console.WriteLine("       replace-products <file.json> [--dry-run]   (deletes ALL products, then imports the file; order lines keep their snapshot)");
    Console.WriteLine("       import-orders <orders_export.csv> [--dry-run]   (the store's old orders, as finished sales)");
    Console.WriteLine("       export-products <products.xlsx>   (every product in an Excel file to fill in)");
    Console.WriteLine("       update-products <products.xlsx> [--dry-run] [--delete-missing]   (applies the edited Excel file back; --delete-missing also removes products that are not in the file)");
    Console.WriteLine("       make-single-sheet <in.xlsx> <out.xlsx> [--orders <orders_export.csv>] [--hints <hints.json>]   (the one-sheet layout; needs no database)");
    Console.WriteLine("       relink-orders [--dry-run] [--hints <hints.json>]   (ties old order lines that have no product to catalog products by name)");
    Console.WriteLine("       prepare-review <in.xlsx> <out.xlsx>   (fills what can be worked out from the names and marks the rest, for a careful look; needs no database)");
    Console.WriteLine("       reprice-products <file.json> [--dry-run]   (rows without a sheet price get the recommended price)");
    Console.WriteLine("       export-settings <file.json>   (saves the settings of this database)");
    Console.WriteLine("       import-settings <file.json> [--dry-run]   (replaces the settings of this database)");
    Console.WriteLine("       backfill-order-rates [--dry-run]   (gives each order the hourly rate of its time: 80 before 2026, 100 until last month, the current rate this month)");
    Console.WriteLine("       import-expenses <expenses.csv> [--dry-run]   (reviewed expenses, one row per receipt; skips rows already there)");
    Console.WriteLine("       expenses-report   (read only: similar suppliers and expenses that may be counted twice; saved to ../imports/expenses-report.txt)");
    Console.WriteLine("       read-invoices <folder> [--provider gemini|openai|claude] [--model <name>] [--key-env <ENV_VAR>] [--types a,b,c]");
    return 1;
}

var config = new ConfigurationBuilder()
    .SetBasePath(Directory.GetCurrentDirectory())
    .AddJsonFile(Path.Combine("JewelryManager.Api", "appsettings.json"), optional: true)
    .AddJsonFile(Path.Combine("JewelryManager.Api", "appsettings.Development.json"), optional: true)
    .AddEnvironmentVariables()
    .Build();

// Needs no database: it only rewrites an Excel file.
if (args[0] == "make-single-sheet")
{
    if (args.Length < 3)
    {
        Console.WriteLine("Usage: make-single-sheet <in.xlsx> <out.xlsx> [--orders <orders_export.csv>] [--hints <hints.json>]");
        return 1;
    }

    string? Option(string name)
    {
        var at = Array.IndexOf(args, name);
        return at >= 0 && at + 1 < args.Length ? args[at + 1] : null;
    }

    List<(string Title, decimal Price)>? sold = null;
    if (Option("--orders") is { } ordersPath)
    {
        var csv = JewelryManager.Api.Features.Shopify.ShopifyOrdersCsvReader.Read(await File.ReadAllTextAsync(ordersPath));
        sold = csv.Orders.SelectMany(o => o.Lines).Select(l => (l.Title, l.UnitPrice)).ToList();
    }

    List<JewelryManager.Api.Features.Orders.Dtos.ProductAlias>? hints = null;
    if (Option("--hints") is { } hintsPath)
    {
        hints = System.Text.Json.JsonSerializer.Deserialize<List<JewelryManager.Api.Features.Orders.Dtos.ProductAlias>>(
            await File.ReadAllTextAsync(hintsPath), new System.Text.Json.JsonSerializerOptions(System.Text.Json.JsonSerializerDefaults.Web));
    }

    var converted = ProductSheet.Convert(args[1], args[2], sold, hints);
    Console.WriteLine($"Saved {args[2]}: {converted.Rows} products ({converted.Hinted} tied to a store name, {converted.FromOrders} added from the old orders)");
    return 0;
}

if (args[0] == "prepare-review")
{
    if (args.Length < 3)
    {
        Console.WriteLine("Usage: prepare-review <in.xlsx> <out.xlsx>");
        return 1;
    }

    var review = ReviewSheet.Prepare(args[1], args[2]);
    Console.WriteLine($"Saved {args[2]}");
    Console.WriteLine($"Products: {review.Products}   Complete: {review.Complete}");
    Console.WriteLine($"Material filled: {review.MaterialsSuggested} clear (gold), {review.MaterialsGuessed} guessed (silver, to check)   Type filled: {review.TypesSuggested}");
    Console.WriteLine($"Still without: type {review.StillNoType}, material {review.StillNoMaterial}, weight {review.NoWeight}, price {review.NoPrice}");
    foreach (var name in review.Unresolved) Console.WriteLine("UNRESOLVED  " + name);
    return 0;
}

// Needs no database: it only sends invoice files to the configured AI provider.
if (args[0] == "read-invoices")
    return await InvoiceReaderRunner.RunAsync(args[1], args, config);

// Accepts the key=value form and the postgres:// URL that hosting dashboards hand out (e.g. Render).
var connectionString = PostgresConnectionString.Normalize(
    config.GetConnectionString("Default")
    ?? throw new InvalidOperationException("ConnectionStrings:Default is not configured."));

await using var db = new AppDbContext(new DbContextOptionsBuilder<AppDbContext>().UseNpgsql(connectionString).Options);

if (args[0] == "status")
{
    await StatusReport.PrintAsync(db, connectionString);
    return 0;
}

var business = await db.Businesses.AsNoTracking().ToListAsync();
if (business.Count != 1)
    throw new InvalidOperationException($"Expected exactly one business, found {business.Count}.");

var dryRun = args.Contains("--dry-run");
Console.WriteLine($"{(dryRun ? "DRY RUN — nothing is saved. " : "")}Business: {business[0].Name}");

if (args[0] == "expenses-report")
{
    var text = await new ExpensesReport(db, business[0].Id).BuildAsync();
    var reportFile = Path.Combine("..", "imports", "expenses-report.txt");
    Directory.CreateDirectory(Path.GetDirectoryName(reportFile)!);
    await File.WriteAllTextAsync(reportFile, text);
    Console.WriteLine($"Saved the report to {Path.GetFullPath(reportFile)}");
    return 0;
}

if (args[0] is "export-settings" or "import-settings")
{
    var exporting = args[0] == "export-settings";
    var settings = exporting
        ? await SettingsTransfer.ExportAsync(db, business[0].Id, args[1])
        : await SettingsTransfer.ImportAsync(db, business[0].Id, args[1], dryRun);

    Console.WriteLine(exporting ? $"Saved the settings to {args[1]}" : dryRun ? "Would replace the settings with:" : "Settings replaced with:");
    foreach (var line in SettingsTransfer.Describe(settings)) Console.WriteLine("  " + line);
    return 0;
}

if (args[0] == "import-orders")
{
    var history = await new OrderHistoryImporter(db, business[0].Id).ImportAsync(args[1], dryRun);

    Console.WriteLine($"{(dryRun ? "Would create" : "Created")}: {history.Created} (completed: {history.Completed}, still open: {history.Open})   Already there (skipped): {history.AlreadyThere}");
    Console.WriteLine($"Item lines tied to a catalog product: {history.MatchedLines}   Not found in the catalog (kept with their store name): {history.UnmatchedLines}");
    Console.WriteLine($"Left out on purpose: {history.Skipped.Count}   Failed: {history.Failed.Count}");

    foreach (var title in history.UnmatchedTitles) Console.WriteLine($"NO PRODUCT  {title}");
    foreach (var skipped in history.Skipped) Console.WriteLine($"SKIPPED  {skipped.Name} — {skipped.Reason}");
    foreach (var line in history.Failed) Console.WriteLine($"FAILED  {line}");
    return history.Failed.Count == 0 ? 0 : 2;
}

if (args[0] == "import-expenses")
{
    var imported = await new ExpenseCsvImporter(db, business[0].Id).ImportAsync(args[1], dryRun);

    foreach (var line in imported.Lines) Console.WriteLine(line);
    foreach (var type in imported.NewTypes) Console.WriteLine($"NEW TYPE  {type}");
    foreach (var supplier in imported.NewSuppliers) Console.WriteLine($"NEW SUPPLIER  {supplier}");
    foreach (var line in imported.Failed) Console.WriteLine($"FAILED  {line}");
    Console.WriteLine($"{(dryRun ? "Would add" : "Added")}: {imported.Created}   Already there (skipped): {imported.AlreadyThere}   Without amount: {imported.WithoutAmount}   Failed: {imported.Failed.Count}   Total: {imported.Total:0.00}");
    return imported.Failed.Count == 0 ? 0 : 2;
}

if (args[0] == "backfill-order-rates")
{
    var today = DateOnly.FromDateTime(TimeZoneInfo.ConvertTimeBySystemTimeZoneId(DateTime.UtcNow, OperatingSystem.IsWindows() ? "Israel Standard Time" : "Asia/Jerusalem"));
    var plan = new OrderRatesBackfill.Plan(OldRate: 80, FromYear: 2026, YearRate: 100, CurrentMonthStart: new DateOnly(today.Year, today.Month, 1));
    var backupFile = Path.Combine("..", "imports", $"order-rates-before-{today:yyyy-MM-dd}.csv");
    Directory.CreateDirectory(Path.GetDirectoryName(backupFile)!);
    var filled = await new OrderRatesBackfill(db, business[0].Id).RunAsync(plan, dryRun, backupFile);
    if (!dryRun) Console.WriteLine($"The old rates were saved to {Path.GetFullPath(backupFile)}");

    Console.WriteLine($"Current rate in the settings: {filled.CurrentRate}  (used for orders from {plan.CurrentMonthStart:yyyy-MM-dd})");
    foreach (var b in filled.Buckets)
        Console.WriteLine($"{b.Name}: {b.Orders} orders, {b.Hours:0.#} hours, salary now {OrderRatesBackfill.Money(b.SalaryNow)} -> after {OrderRatesBackfill.Money(b.SalaryAfter)}");
    foreach (var m in filled.Months)
        Console.WriteLine($"  {m.Year}-{m.Month:00}: {m.Orders} orders, {m.Hours:0.#} hours, salary {OrderRatesBackfill.Money(m.Salary)}");
    Console.WriteLine($"{(dryRun ? "Would change" : "Changed")}: {filled.OrdersChanged} orders, {filled.IncomesChanged} incomes   Deleted orders (not counted above): {filled.DeletedOrders}   Orders with no work hours: {filled.WithoutHours}");
    return 0;
}

if (args[0] == "export-products")
{
    var exported = await ProductSheet.ExportAsync(db, business[0].Id, args[1]);
    Console.WriteLine($"Saved {exported.Products} products ({exported.Additions} additions) to {args[1]}");
    Console.WriteLine($"Still missing a type or a material: {exported.NeedingDetails}");
    return 0;
}

if (args[0] == "update-products")
{
    var deleteMissing = args.Contains("--delete-missing");
    var sheet = await ProductSheet.ImportAsync(db, business[0].Id, args[1], dryRun, deleteMissing);

    Console.WriteLine($"{(dryRun ? "Would update" : "Updated")}: {sheet.Updated}   Unchanged: {sheet.Unchanged}   New products: {sheet.Created}   Problems: {sheet.Problems.Count}");
    Console.WriteLine($"In the system but not in the file: {sheet.NotInFile.Count}   {(deleteMissing ? (dryRun ? "(would be deleted)" : $"Deleted: {sheet.Deleted}") : "(kept: add --delete-missing to remove them)")}");
    foreach (var change in sheet.Changes) Console.WriteLine("CHANGE   " + change);
    foreach (var gone in sheet.NotInFile) Console.WriteLine((deleteMissing ? "DELETE   " : "NOT IN FILE   ") + gone);
    foreach (var problem in sheet.Problems) Console.WriteLine("PROBLEM  " + problem);
    return sheet.Problems.Count == 0 ? 0 : 2;
}

if (args[0] == "relink-orders")
{
    List<JewelryManager.Api.Features.Orders.Dtos.ProductAlias>? aliases = null;
    var hintsAt = Array.IndexOf(args, "--hints");
    if (hintsAt >= 0 && hintsAt + 1 < args.Length)
    {
        aliases = System.Text.Json.JsonSerializer.Deserialize<List<JewelryManager.Api.Features.Orders.Dtos.ProductAlias>>(
            await File.ReadAllTextAsync(args[hintsAt + 1]), new System.Text.Json.JsonSerializerOptions(System.Text.Json.JsonSerializerDefaults.Web));
    }

    var relink = await new JewelryManager.Api.Features.Orders.OrdersService(db, ProductImporter.TenantFor(business[0].Id)).RelinkLinesAsync(dryRun, aliases);
    Console.WriteLine($"{(dryRun ? "Would tie" : "Tied")}: {relink.LinesLinked} order lines in {relink.Orders} orders to catalog products");
    Console.WriteLine($"Still without a product: {relink.StillWithoutProduct.Count}");
    foreach (var name in relink.StillWithoutProduct) Console.WriteLine("NO PRODUCT  " + name);
    return 0;
}

var importer = new ProductImporter(db, business[0].Id);

if (args[0] == "replace-products")
{
    var removed = await importer.DeleteAllAsync(dryRun);
    Console.WriteLine($"{(dryRun ? "Would delete" : "Deleted")}: {removed.Products} products (order lines losing their product link: {removed.LinkedOrderLines})");

    var replaced = await importer.ImportAsync(args[1], dryRun, assumeEmpty: true);
    Console.WriteLine($"{(dryRun ? "Would create" : "Created")}: {replaced.Created}   Failed: {replaced.Failed.Count}");
    foreach (var line in replaced.Failed) Console.WriteLine($"FAILED  {line}");
    return replaced.Failed.Count == 0 ? 0 : 2;
}

if (args[0] == "reprice-products")
{
    var reprice = await importer.RepriceFromRecommendationAsync(args[1], dryRun);
    Console.WriteLine($"Updated: {reprice.Updated}   Already at the recommended price: {reprice.Unchanged}   Not found: {reprice.NotFound}   Failed: {reprice.Failed.Count}");
    foreach (var line in reprice.Failed) Console.WriteLine($"FAILED  {line}");
    return reprice.Failed.Count == 0 ? 0 : 2;
}

var result = await importer.ImportAsync(args[1], dryRun);

Console.WriteLine($"Created: {result.Created}   Already existed (skipped): {result.Skipped}   Failed: {result.Failed.Count}");
Console.WriteLine($"Priced from the recommended price (no price in the sheet): {result.PricedFromRecommendation.Count}");
foreach (var line in result.Failed) Console.WriteLine($"FAILED  {line}");
return result.Failed.Count == 0 ? 0 : 2;
