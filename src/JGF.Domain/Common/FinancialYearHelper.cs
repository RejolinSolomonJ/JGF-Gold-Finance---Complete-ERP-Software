namespace JGF.Domain.Common;

/// <summary>
/// Resolves Indian financial years (April 1 to March 31) in YYYY-YYYY format (e.g. "2026-2027").
/// </summary>
public static class FinancialYearHelper
{
    public static string GetFinancialYear(DateOnly date)
    {
        int startYear = date.Month >= 4 ? date.Year : date.Year - 1;
        return $"{startYear}-{startYear + 1}";
    }

    public static string GetFinancialYear(DateTime dateTime)
        => GetFinancialYear(DateOnly.FromDateTime(dateTime));

    public static string CurrentFinancialYear
        => GetFinancialYear(DateTime.Today);
}
