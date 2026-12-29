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

    /// <summary>
    /// Extracts the trailing numeric sequence from a document number (e.g. "GL/2024-25/0005" -> 5, "C0042" -> 42).
    /// </summary>
    public static int ExtractTrailingSequence(string? documentNumber, string prefix, string separator)
    {
        if (string.IsNullOrWhiteSpace(documentNumber)) return 0;

        string tail;
        if (string.IsNullOrEmpty(separator))
        {
            if (!documentNumber.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)) return 0;
            tail = documentNumber[prefix.Length..];
        }
        else
        {
            var expectedStart = prefix + separator;
            if (!documentNumber.StartsWith(expectedStart, StringComparison.OrdinalIgnoreCase)) return 0;
            var lastSep = documentNumber.LastIndexOf(separator, StringComparison.Ordinal);
            if (lastSep < 0 || lastSep + separator.Length >= documentNumber.Length) return 0;
            tail = documentNumber[(lastSep + separator.Length)..];
        }

        return int.TryParse(tail, System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out var num) && num > 0
            ? num
            : 0;
    }
}
