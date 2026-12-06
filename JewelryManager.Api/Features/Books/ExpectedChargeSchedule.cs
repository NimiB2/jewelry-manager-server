using JewelryManager.Api.Data.Entities;

namespace JewelryManager.Api.Features.Books;

/// <summary>When a recurring charge is due. It falls every EveryMonths months from its start month.</summary>
public static class ExpectedChargeSchedule
{
    public static bool OccursIn(ExpectedCharge charge, int year, int month)
    {
        var start = charge.StartDate.Year * 12 + charge.StartDate.Month - 1;
        var current = year * 12 + month - 1;
        var every = Math.Max(1, charge.EveryMonths);
        return current >= start && (current - start) % every == 0;
    }

    public static DateOnly DueDate(ExpectedCharge charge, int year, int month)
    {
        var day = Math.Clamp(charge.DayOfMonth, 1, DateTime.DaysInMonth(year, month));
        return new DateOnly(year, month, day);
    }

    /// <summary>The occurrence a real charge on this date would be, if any (the same month, or a few days across).</summary>
    public static DateOnly? OccurrenceNear(ExpectedCharge charge, DateOnly date)
    {
        foreach (var candidate in new[] { date, date.AddMonths(-1), date.AddMonths(1) })
        {
            if (!OccursIn(charge, candidate.Year, candidate.Month)) continue;
            var due = DueDate(charge, candidate.Year, candidate.Month);
            if (BankMatching.DatesFit(due, date) && (due.Month == date.Month || Math.Abs(due.DayNumber - date.DayNumber) <= 7)) return due;
        }
        return null;
    }
}
