using JGF.Domain.Entities;
using JGF.Domain.Enums;

namespace JGF.Application.Loans;

/// <summary>
/// Standard Gold Loan interest calculation engine adhering to Tamil Nadu pawn broker conventions.
/// Handles simple, compound, and slab-based interest, minimum 1-month rule, tenure maturity, grace periods, and penal rates.
/// </summary>
public class StandardInterestCalculator : IInterestCalculator
{
    public InterestCalculationResult CalculateInterest(
        Scheme scheme,
        decimal principal,
        DateOnly pledgeDate,
        DateOnly calculateUpToDate,
        DateOnly? lastInterestPaidDate = null,
        bool roundUpToNextMonth = false)
    {
        ArgumentNullException.ThrowIfNull(scheme);

        if (principal <= 0)
        {
            return new InterestCalculationResult(
                calculateUpToDate, principal, principal, 0, 0, 0, 0, 0, 0, new List<InterestPeriodBreakdown>());
        }

        var effectiveMonthlyRate = GetEffectiveMonthlyRate(scheme, principal);

        var effectiveMinDays = scheme.MinimumInterestDays > 0
            ? scheme.MinimumInterestDays
            : Math.Max(0, scheme.MinimumInterestMonths * 30);

        if (scheme.InterestMethod == InterestMethod.Compound)
        {
            return CalculateCompoundInterest(
                principal,
                effectiveMonthlyRate,
                scheme.PenalInterestRatePerMonth,
                pledgeDate,
                calculateUpToDate,
                lastInterestPaidDate,
                scheme.TenureMonths,
                scheme.GraceDaysAfterExpiry,
                effectiveMinDays,
                roundUpToNextMonth);
        }

        return CalculateInterest(
            principal,
            effectiveMonthlyRate,
            scheme.PenalInterestRatePerMonth,
            pledgeDate,
            calculateUpToDate,
            lastInterestPaidDate,
            scheme.TenureMonths,
            scheme.GraceDaysAfterExpiry,
            effectiveMinDays,
            roundUpToNextMonth);
    }

    private static InterestCalculationResult CalculateCompoundInterest(
        decimal principal,
        decimal monthlyInterestRate,
        decimal monthlyPenalRate,
        DateOnly pledgeDate,
        DateOnly calculateUpToDate,
        DateOnly? lastInterestPaidDate,
        int tenureMonths,
        int gracePeriodDays,
        int minimumInterestDays,
        bool roundUpToNextMonth)
    {
        var startDate = lastInterestPaidDate ?? pledgeDate;
        if (calculateUpToDate <= startDate)
        {
            return new InterestCalculationResult(
                calculateUpToDate, principal, principal, 0, 0, 0, 0, 0, principal, new List<InterestPeriodBreakdown>());
        }

        var breakdown = new List<InterestPeriodBreakdown>();
        var elapsedDays = calculateUpToDate.DayNumber - startDate.DayNumber;
        var effectiveDays = (!lastInterestPaidDate.HasValue && elapsedDays < minimumInterestDays)
            ? minimumInterestDays
            : elapsedDays;

        var maturityDate = pledgeDate.AddMonths(tenureMonths);
        var graceExpiryDate = maturityDate.AddDays(gracePeriodDays);

        decimal regularInterest = 0m;
        decimal penalInterest = 0m;

        static decimal CompoundAmount(decimal basePrincipal, decimal monthlyRatePct, decimal months)
        {
            if (months <= 0m || monthlyRatePct <= 0m) return 0m;
            var factor = (decimal)Math.Pow(1.0 + (double)(monthlyRatePct / 100m), (double)months);
            return Math.Round(basePrincipal * (factor - 1m), 2, MidpointRounding.AwayFromZero);
        }

        if (calculateUpToDate <= graceExpiryDate)
        {
            var monthsCharged = CalculateMonthsCharged(effectiveDays, roundUpToNextMonth);
            regularInterest = CompoundAmount(principal, monthlyInterestRate, monthsCharged);

            breakdown.Add(new InterestPeriodBreakdown(
                startDate,
                calculateUpToDate,
                principal,
                effectiveDays,
                monthsCharged,
                monthlyInterestRate,
                regularInterest,
                false,
                "Compound regular interest"));
        }
        else
        {
            var regularDays = Math.Max(0, graceExpiryDate.DayNumber - startDate.DayNumber);
            if (regularDays < minimumInterestDays && !lastInterestPaidDate.HasValue)
            {
                regularDays = minimumInterestDays;
            }

            var regularMonths = CalculateMonthsCharged(regularDays, roundUpToNextMonth);
            regularInterest = CompoundAmount(principal, monthlyInterestRate, regularMonths);

            breakdown.Add(new InterestPeriodBreakdown(
                startDate,
                graceExpiryDate,
                principal,
                regularDays,
                regularMonths,
                monthlyInterestRate,
                regularInterest,
                false,
                "Compound regular tenure interest"));

            var penalDays = calculateUpToDate.DayNumber - graceExpiryDate.DayNumber;
            var penalMonths = CalculateMonthsCharged(penalDays, roundUpToNextMonth);
            var totalOverdueRate = monthlyInterestRate + monthlyPenalRate;
            var compoundedBalance = principal + regularInterest;
            penalInterest = CompoundAmount(compoundedBalance, totalOverdueRate, penalMonths);

            breakdown.Add(new InterestPeriodBreakdown(
                graceExpiryDate,
                calculateUpToDate,
                compoundedBalance,
                penalDays,
                penalMonths,
                totalOverdueRate,
                penalInterest,
                true,
                $"Compound overdue penal interest on principal + accrued interest ({monthlyInterestRate}% + {monthlyPenalRate}%)"));
        }

        var totalInterest = regularInterest + penalInterest;
        var totalOutstanding = principal + totalInterest;
        var totalChargedMonths = breakdown.Sum(b => b.Months);

        return new InterestCalculationResult(
            calculateUpToDate,
            principal,
            principal,
            effectiveDays,
            totalChargedMonths,
            regularInterest,
            penalInterest,
            totalInterest,
            totalOutstanding,
            breakdown);
    }
    public InterestCalculationResult CalculateInterest(
        decimal principal,
        decimal monthlyInterestRate,
        decimal monthlyPenalRate,
        DateOnly pledgeDate,
        DateOnly calculateUpToDate,
        DateOnly? lastInterestPaidDate = null,
        int tenureMonths = 12,
        int gracePeriodDays = 7,
        int minimumInterestDays = 30,
        bool roundUpToNextMonth = false)
    {
        if (principal <= 0)
        {
            return new InterestCalculationResult(
                calculateUpToDate, principal, principal, 0, 0, 0, 0, 0, 0, new List<InterestPeriodBreakdown>());
        }

        var startDate = lastInterestPaidDate ?? pledgeDate;
        if (calculateUpToDate <= startDate)
        {
            return new InterestCalculationResult(
                calculateUpToDate, principal, principal, 0, 0, 0, 0, 0, principal, new List<InterestPeriodBreakdown>());
        }

        var breakdown = new List<InterestPeriodBreakdown>();

        // Actual calendar days between start and calculate-up-to
        var elapsedDays = calculateUpToDate.DayNumber - startDate.DayNumber;

        // Apply minimum interest period rule if this is the first payment since pledge
        var effectiveDays = elapsedDays;
        if (!lastInterestPaidDate.HasValue && elapsedDays < minimumInterestDays)
        {
            effectiveDays = minimumInterestDays;
        }

        // Calculate maturity date and grace expiry date relative to pledgeDate
        var maturityDate = pledgeDate.AddMonths(tenureMonths);
        var graceExpiryDate = maturityDate.AddDays(gracePeriodDays);

        decimal regularInterest = 0m;
        decimal penalInterest = 0m;

        // Split calculation into normal tenure and overdue penal period
        if (calculateUpToDate <= graceExpiryDate)
        {
            // All within tenure + grace period: Regular interest only
            var monthsCharged = CalculateMonthsCharged(effectiveDays, roundUpToNextMonth);
            var interest = Math.Round(principal * (monthlyInterestRate / 100m) * monthsCharged, 2, MidpointRounding.AwayFromZero);
            regularInterest += interest;

            breakdown.Add(new InterestPeriodBreakdown(
                startDate,
                calculateUpToDate,
                principal,
                effectiveDays,
                monthsCharged,
                monthlyInterestRate,
                interest,
                false,
                effectiveDays > elapsedDays 
                    ? $"Regular interest (Min {minimumInterestDays} days applied)" 
                    : "Regular interest"));
        }
        else
        {
            // Crosses past grace period: Portion up to maturity/grace is regular, excess is penal
            var regularEndDate = graceExpiryDate;
            var regularDays = Math.Max(0, regularEndDate.DayNumber - startDate.DayNumber);
            if (regularDays < minimumInterestDays && !lastInterestPaidDate.HasValue)
            {
                regularDays = minimumInterestDays;
            }

            var regularMonths = CalculateMonthsCharged(regularDays, roundUpToNextMonth);
            var regularAmt = Math.Round(principal * (monthlyInterestRate / 100m) * regularMonths, 2, MidpointRounding.AwayFromZero);
            regularInterest += regularAmt;

            breakdown.Add(new InterestPeriodBreakdown(
                startDate,
                regularEndDate,
                principal,
                regularDays,
                regularMonths,
                monthlyInterestRate,
                regularAmt,
                false,
                "Regular tenure interest"));

            // Overdue penal portion
            var penalDays = calculateUpToDate.DayNumber - regularEndDate.DayNumber;
            var penalMonths = CalculateMonthsCharged(penalDays, roundUpToNextMonth);
            
            // Penal rate is regular rate + penal surcharge rate
            var totalOverdueRate = monthlyInterestRate + monthlyPenalRate;
            var penalAmt = Math.Round(principal * (totalOverdueRate / 100m) * penalMonths, 2, MidpointRounding.AwayFromZero);
            penalInterest += penalAmt;

            breakdown.Add(new InterestPeriodBreakdown(
                regularEndDate,
                calculateUpToDate,
                principal,
                penalDays,
                penalMonths,
                totalOverdueRate,
                penalAmt,
                true,
                $"Overdue penal interest ({monthlyInterestRate}% + {monthlyPenalRate}% penal)"));
        }

        var totalInterest = regularInterest + penalInterest;
        var totalOutstanding = principal + totalInterest;

        var totalChargedMonths = breakdown.Sum(b => b.Months);

        return new InterestCalculationResult(
            calculateUpToDate,
            principal,
            principal,
            effectiveDays,
            totalChargedMonths,
            regularInterest,
            penalInterest,
            totalInterest,
            totalOutstanding,
            breakdown);
    }

    private static decimal CalculateMonthsCharged(int days, bool roundUpToNextMonth)
    {
        if (days <= 0) return 0m;

        if (roundUpToNextMonth)
        {
            // Any fraction of a 30-day block rounds up to next whole month
            return Math.Ceiling(days / 30m);
        }

        // Standard 30-day month pro-rata calculation
        return Math.Round(days / 30m, 4, MidpointRounding.AwayFromZero);
    }

    /// <summary>
    /// Returns the effective monthly interest rate for a scheme and principal (honoring amount slabs if configured).
    /// </summary>
    public static decimal GetEffectiveMonthlyRate(Scheme scheme, decimal principal)
    {
        ArgumentNullException.ThrowIfNull(scheme);
        var effectiveMonthlyRate = scheme.InterestRatePerMonth;

        if (scheme.Slabs != null && scheme.Slabs.Count > 0)
        {
            var matchedSlab = scheme.Slabs
                .Where(s => !s.IsDeleted && principal >= s.MinAmount && principal <= s.MaxAmount)
                .OrderBy(s => s.MinAmount)
                .FirstOrDefault()
                ?? scheme.Slabs.Where(s => !s.IsDeleted).OrderByDescending(s => s.MaxAmount).FirstOrDefault();

            if (matchedSlab != null)
            {
                effectiveMonthlyRate = matchedSlab.InterestRatePerMonth;
            }
        }

        return effectiveMonthlyRate;
    }

    /// <summary>
    /// When a loan's slab/scheme or pledge date was edited after prior interest payments (clearing LastInterestPaidDate),
    /// recalculates total lifetime interest from the loan date and deducts prior interest already paid.
    /// </summary>
    public static InterestCalculationResult AdjustForPriorPaidInterest(
        InterestCalculationResult calc,
        DateOnly? lastInterestPaidDate,
        decimal priorPaidInterest)
    {
        if (lastInterestPaidDate.HasValue || priorPaidInterest <= 0m)
        {
            return calc;
        }

        var credited = Math.Min(calc.TotalInterest, priorPaidInterest);
        var remainingTotal = Math.Max(0m, calc.TotalInterest - priorPaidInterest);
        decimal remainingRegular;
        decimal remainingPenal;

        if (calc.PenalInterest > 0m)
        {
            var regularAfterCredit = calc.RegularInterest - priorPaidInterest;
            if (regularAfterCredit >= 0m)
            {
                remainingRegular = regularAfterCredit;
                remainingPenal = calc.PenalInterest;
            }
            else
            {
                remainingRegular = 0m;
                remainingPenal = Math.Max(0m, calc.PenalInterest + regularAfterCredit);
            }
        }
        else
        {
            remainingRegular = remainingTotal;
            remainingPenal = 0m;
        }

        var breakdown = new List<InterestPeriodBreakdown>(calc.Breakdown)
        {
            new(
                calc.Breakdown.FirstOrDefault()?.FromDate ?? calc.AsOfDate,
                calc.AsOfDate,
                calc.CurrentPrincipal,
                0,
                0m,
                0m,
                -credited,
                false,
                $"Less: Prior interest already paid (recalculated from loan date): -₹{credited:N2}")
        };

        return calc with
        {
            RegularInterest = remainingRegular,
            PenalInterest = remainingPenal,
            TotalInterest = remainingTotal,
            TotalOutstandingAmount = calc.CurrentPrincipal + remainingTotal,
            Breakdown = breakdown
        };
    }
}

