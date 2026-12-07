using System.Globalization;
using System.Text.RegularExpressions;
using JewelryManager.Api.Common.Exceptions;

namespace JewelryManager.Api.Features.Books;

/// <summary>Supplier names are written in many ways ("X Ltd", "X", "x בע״מ"); the key ignores case, spacing, punctuation and company suffixes.</summary>
public static class SupplierNames
{
    private static readonly HashSet<string> CompanySuffixes = ["בע\"מ", "בע״מ", "בע'מ", "בעמ", "ltd", "inc", "llc"];

    // A card charge often ends with a reference that changes every time ("FACEBK *22PQQGS3Z4"): letters and
    // digits after a star. A name after a star ("PAYPAL *ETSY") has no digits and stays.
    private static readonly Regex Reference = new(@"\*\s*(?=[A-Za-z0-9]*\d)[A-Za-z0-9]{4,}", RegexOptions.Compiled);

    /// <summary>The name without a changing card reference.</summary>
    public static string WithoutReference(string name) => Reference.Replace(name, "").Trim().TrimEnd('*').Trim();

    public static string Key(string? name)
    {
        if (string.IsNullOrWhiteSpace(name)) return "";
        var words = WithoutReference(name).ToLowerInvariant()
            .Split([' ', '\t'], StringSplitOptions.RemoveEmptyEntries)
            .Where(w => !CompanySuffixes.Contains(w.Trim('.', ',')));
        return new string(string.Concat(words).Where(char.IsLetterOrDigit).ToArray());
    }

    /// <summary>One key inside the other (a bank line often adds a branch or a city to the name).</summary>
    public static bool Overlap(string a, string b) =>
        a.Length >= 3 && b.Length >= 3 && (a.Contains(b, StringComparison.Ordinal) || b.Contains(a, StringComparison.Ordinal));

    // Payment apps and plain transfers: the bank shows the app, not who was paid.
    private static readonly string[] PaymentApps = ["bit", "ביט", "paybox", "פייבוקס", "פייבקס"];

    /// <summary>
    /// A payee text that says how the money was sent (BIT, PayBox, a transfer) and not to whom. It is never a
    /// supplier's spelling, so such a charge is matched by amount and date only.
    /// </summary>
    public static bool IsGenericPayee(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return false;
        var lower = text.ToLowerInvariant();
        if (lower.Contains("העברה")) return true;
        return Regex.Split(lower, @"[^\p{L}\p{N}]+").Any(word => PaymentApps.Any(app =>
            word == app || (word.Length == app.Length + 1 && word.EndsWith(app, StringComparison.Ordinal) && "בלמו".Contains(word[0]))));
    }

    /// <summary>Digits only: a tax id is written with dashes or spaces on some invoices.</summary>
    public static string? TaxId(string? text)
    {
        var digits = new string((text ?? "").Where(char.IsDigit).ToArray());
        return digits.Length is >= 8 and <= 10 ? digits : null;
    }
}

/// <summary>When a bank or card charge is the same payment as an expense.</summary>
public static class BankMatching
{
    // A charge near the edge of a month may land in the next one.
    public const int MonthEdgeDays = 3;

    /// <summary>The same calendar month, or a few days apart across the month boundary.</summary>
    public static bool DatesFit(DateOnly expenseDate, DateOnly chargeDate) =>
        (expenseDate.Year == chargeDate.Year && expenseDate.Month == chargeDate.Month)
        || Math.Abs(expenseDate.DayNumber - chargeDate.DayNumber) <= MonthEdgeDays;

    /// <summary>Exact to the agora, or within a percent when a foreign currency or a price change is involved.</summary>
    public static bool AmountsFit(decimal expected, decimal charged, decimal tolerancePercent = 0)
    {
        if (expected <= 0 || charged <= 0) return false;
        var gap = Math.Abs(expected - charged);
        return gap < 0.005m || gap <= expected * tolerancePercent / 100m;
    }
}

public static class VatMath
{
    /// <summary>The VAT inside an amount that includes it, at a rate given as a fraction (0.18).</summary>
    public static decimal Inside(decimal gross, decimal rate) =>
        rate <= 0 ? 0 : Math.Round(gross * rate / (1 + rate), 2);
}

/// <summary>Months are written "yyyy-MM" everywhere in the books.</summary>
public static partial class Months
{
    [GeneratedRegex(@"^\d{4}-(0[1-9]|1[0-2])$")]
    private static partial Regex Pattern();

    public static (DateOnly From, DateOnly To) Range(string month)
    {
        if (!Pattern().IsMatch(month ?? "")) throw new BadRequestException("Month must look like 2026-09");
        var from = DateOnly.ParseExact(month + "-01", "yyyy-MM-dd", CultureInfo.InvariantCulture);
        return (from, from.AddMonths(1).AddDays(-1));
    }

    public static string Of(DateOnly date) => $"{date.Year:0000}-{date.Month:00}";

    /// <summary>The first month of the VAT period a date falls in (periods start in January).</summary>
    public static string VatPeriodOf(DateOnly date, int reportingMonths)
    {
        var size = reportingMonths == 1 ? 1 : 2;
        var firstMonth = (date.Month - 1) / size * size + 1;
        return $"{date.Year:0000}-{firstMonth:00}";
    }

    public static (DateOnly From, DateOnly To) VatPeriodRange(string period, int reportingMonths)
    {
        var (from, _) = Range(period);
        return (from, from.AddMonths(reportingMonths == 1 ? 1 : 2).AddDays(-1));
    }
}

/// <summary>The month's money for her salary, line by line, in the order the screen shows it.</summary>
public record DrawInputs(
    decimal Received,
    decimal Refunded,
    decimal Paid,
    decimal VatToSetAside,
    decimal RecurringStillDue,
    decimal MarketingPlanned,
    decimal SafetyBuffer);

public static class SafeToDraw
{
    /// <summary>
    /// What this month's money leaves for her salary: what came in, less what went out, less this month's VAT
    /// (not hers), less the recurring payments and the marketing still planned this month, less the buffer.
    /// Only this month counts; money left from earlier months does not. Never below zero.
    /// </summary>
    public static decimal Calculate(DrawInputs i) =>
        Math.Max(0, Math.Round(i.Received - i.Refunded - i.Paid - i.VatToSetAside - i.RecurringStillDue - i.MarketingPlanned - i.SafetyBuffer, 2));

    /// <summary>How much of the salary the month can pay, and how much of that she has not taken yet.</summary>
    public static (decimal CanPay, decimal LeftToDraw) ForSalary(decimal free, decimal salary, decimal drawn)
    {
        var canPay = Math.Min(Math.Max(0, salary), free);
        return (Math.Round(canPay, 2), Math.Round(Math.Max(0, canPay - drawn), 2));
    }
}

public static class MarketingMath
{
    /// <summary>A percent of the expected sales, rounded to 50 so it reads as a budget and not a calculation.</summary>
    public static decimal Suggest(decimal expectedSales, decimal percent) =>
        Math.Round(expectedSales * percent / 100m / 50m, MidpointRounding.AwayFromZero) * 50m;
}

/// <summary>
/// Enum values in a query string, written the way the API writes them in JSON (MISSING_RECEIPT). The JSON
/// converter does not apply to query strings, so these are read here.
/// </summary>
public static class EnumText
{
    public static T? Parse<T>(string? text) where T : struct, Enum
    {
        if (string.IsNullOrWhiteSpace(text)) return null;
        var plain = text.Replace("_", "").Trim();
        return Enum.TryParse<T>(plain, ignoreCase: true, out var value) && Enum.IsDefined(value)
            ? value
            : throw new BadRequestException($"Unknown value: {text}");
    }
}

/// <summary>"תשלום 3 מתוך 12" in a card line: which installment of how many.</summary>
public static partial class Installment
{
    [GeneratedRegex(@"תשלום\s*(\d{1,2})\s*(?:מתוך|מ-|מ|/)\s*(\d{1,2})")]
    private static partial Regex Pattern();

    public static (int Number, int Total)? Of(string? description)
    {
        var match = Pattern().Match(description ?? "");
        if (!match.Success) return null;
        var number = int.Parse(match.Groups[1].Value, CultureInfo.InvariantCulture);
        var total = int.Parse(match.Groups[2].Value, CultureInfo.InvariantCulture);
        return total > 1 && number >= 1 && number <= total ? (number, total) : null;
    }
}
