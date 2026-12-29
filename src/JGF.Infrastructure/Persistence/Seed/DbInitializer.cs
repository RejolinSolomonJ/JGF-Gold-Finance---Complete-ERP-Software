using JGF.Domain.Common;
using JGF.Domain.Entities;
using JGF.Domain.Enums;
using Microsoft.EntityFrameworkCore;

namespace JGF.Infrastructure.Persistence.Seed;

public static class DbInitializer
{
    public static async Task SeedAsync(JgfDbContext context)
    {
        await context.Database.EnsureCreatedAsync();

        // Ensure incremental schema additions exist on pre-existing PostgreSQL databases
        if (string.Equals(context.Database.ProviderName, "Npgsql.EntityFrameworkCore.PostgreSQL", StringComparison.OrdinalIgnoreCase))
        {
            try
            {
                await context.Database.ExecuteSqlRawAsync(@"
                    ALTER TABLE ""Customers"" ADD COLUMN IF NOT EXISTS ""NomineeName"" character varying(200);
                    ALTER TABLE ""Customers"" ADD COLUMN IF NOT EXISTS ""NomineeRelationship"" character varying(50);
                    CREATE INDEX IF NOT EXISTS ""IX_Loans_PledgeDate"" ON ""Loans"" (""PledgeDate"");
                    CREATE INDEX IF NOT EXISTS ""IX_Loans_Status_MaturityDate"" ON ""Loans"" (""Status"", ""MaturityDate"") WHERE ""IsDeleted"" = false;
                    CREATE INDEX IF NOT EXISTS ""IX_Receipts_LoanId_Active"" ON ""Receipts"" (""LoanId"") WHERE ""IsDeleted"" = false;
                ");
            }
            catch
            {
                // Ignore if user lacks DDL ownership; installer script also applies these columns as postgres
            }
        }

        if (!await context.LedgerHeads.AnyAsync())
        {
            var heads = new List<LedgerHead>
            {
                // Assets
                new() { Code = "1001", Name = "Cash on Hand", AccountGroup = LedgerHeadType.Asset, NormalBalance = "Debit", IsSystemAccount = true },
                new() { Code = "1002", Name = "Jewel Loan Receivable", AccountGroup = LedgerHeadType.Asset, NormalBalance = "Debit", IsSystemAccount = true },
                new() { Code = "1003", Name = "Bank Account (Primary)", AccountGroup = LedgerHeadType.Asset, NormalBalance = "Debit", IsSystemAccount = true },
                new() { Code = "1004", Name = "Furniture & Fixtures", AccountGroup = LedgerHeadType.Asset, NormalBalance = "Debit", IsSystemAccount = false },
                new() { Code = "1005", Name = "Locker & Safe", AccountGroup = LedgerHeadType.Asset, NormalBalance = "Debit", IsSystemAccount = false },

                // Liabilities
                new() { Code = "2001", Name = "Bank Repledge Loan Payable", AccountGroup = LedgerHeadType.Liability, NormalBalance = "Credit", IsSystemAccount = true },
                new() { Code = "2002", Name = "Auction Surplus Payable", AccountGroup = LedgerHeadType.Liability, NormalBalance = "Credit", IsSystemAccount = true },

                // Capital
                new() { Code = "3001", Name = "Owner's Capital", AccountGroup = LedgerHeadType.Capital, NormalBalance = "Credit", IsSystemAccount = true },

                // Income
                new() { Code = "4001", Name = "Jewel Loan Interest Income", AccountGroup = LedgerHeadType.Income, NormalBalance = "Credit", IsSystemAccount = true },
                new() { Code = "4002", Name = "Penal Interest Income", AccountGroup = LedgerHeadType.Income, NormalBalance = "Credit", IsSystemAccount = true },
                new() { Code = "4003", Name = "Document & Processing Charges", AccountGroup = LedgerHeadType.Income, NormalBalance = "Credit", IsSystemAccount = false },
                new() { Code = "4004", Name = "Postal Charges Recovered", AccountGroup = LedgerHeadType.Income, NormalBalance = "Credit", IsSystemAccount = false },

                // Expense
                new() { Code = "5001", Name = "Bank Repledge Interest Expense", AccountGroup = LedgerHeadType.Expense, NormalBalance = "Debit", IsSystemAccount = true },
                new() { Code = "5002", Name = "Shop Rent", AccountGroup = LedgerHeadType.Expense, NormalBalance = "Debit", IsSystemAccount = false },
                new() { Code = "5003", Name = "Staff Salary", AccountGroup = LedgerHeadType.Expense, NormalBalance = "Debit", IsSystemAccount = false },
                new() { Code = "5004", Name = "Postal & Courier Expenses", AccountGroup = LedgerHeadType.Expense, NormalBalance = "Debit", IsSystemAccount = false },
                new() { Code = "5005", Name = "General Office Expenses", AccountGroup = LedgerHeadType.Expense, NormalBalance = "Debit", IsSystemAccount = false }
            };

            await context.LedgerHeads.AddRangeAsync(heads);
        }

        if (!await context.JewelTypes.AnyAsync())
        {
            var types = new List<JewelType>
            {
                new() { Code = "CH", Name = "Gold Chain", Description = "Gold Neck Chain", IsActive = true },
                new() { Code = "RG", Name = "Gold Ring", Description = "Finger Ring (Plain/Stone)", IsActive = true },
                new() { Code = "BG", Name = "Gold Bangle", Description = "Pair or Single Bangle", IsActive = true },
                new() { Code = "NK", Name = "Necklace", Description = "Traditional / Modern Gold Necklace", IsActive = true },
                new() { Code = "ER", Name = "Ear Studs / Jimikki", Description = "Ear Ornaments", IsActive = true },
                new() { Code = "CN", Name = "Gold Coin", Description = "Bullion / Purity Hallmarked Coin", IsActive = true }
            };

            await context.JewelTypes.AddRangeAsync(types);
        }

        var currentFy = FinancialYearHelper.CurrentFinancialYear;

        // Upgrade legacy short-year (e.g. "2024-25") series and ensure active YYYY-YYYY (e.g. "2026-2027") series exist
        var legacySeries = await context.NumberSerieses
            .Where(n => n.IsActive && n.FinancialYear.Length < 9)
            .ToListAsync();
        foreach (var legacy in legacySeries)
        {
            legacy.IsActive = false;
        }

        int maxCustomerSeq = await context.NumberSerieses
            .IgnoreQueryFilters()
            .Where(n => n.SeriesType == NumberSeriesType.CustomerCode)
            .Select(n => (int?)n.LastNumber)
            .MaxAsync() ?? 0;

        var existingCurrentSeries = await context.NumberSerieses
            .IgnoreQueryFilters()
            .Where(n => n.FinancialYear == currentFy && n.SchemeId == null)
            .ToListAsync();

        void EnsureSeries(NumberSeriesType type, string prefix, int defaultLastNo, int padLength, string separator)
        {
            var match = existingCurrentSeries.FirstOrDefault(n => n.SeriesType == type && n.Prefix == prefix);
            if (match == null)
            {
                context.NumberSerieses.Add(new NumberSeries
                {
                    SeriesType = type,
                    Prefix = prefix,
                    FinancialYear = currentFy,
                    LastNumber = defaultLastNo,
                    PadLength = padLength,
                    Separator = separator,
                    IsActive = true
                });
            }
            else if (match.IsDeleted || !match.IsActive)
            {
                match.IsDeleted = false;
                match.DeletedAtUtc = null;
                match.IsActive = true;
            }
        }

        EnsureSeries(NumberSeriesType.CustomerCode, "C", maxCustomerSeq, 4, "");
        EnsureSeries(NumberSeriesType.LoanNumber, "GL", 0, 4, "/");
        EnsureSeries(NumberSeriesType.ReceiptNumber, "R", 0, 5, "/");
        EnsureSeries(NumberSeriesType.VoucherNumber, "V", 0, 5, "/");

        if (!await context.SchemaVersions.AnyAsync())
        {
            var initialVersion = new SchemaVersion
            {
                AppVersion = "1.2.0",
                AppliedMigrations = "Initial_Create",
                AppliedAtUtc = DateTime.UtcNow,
                AppliedBy = "System",
                IsSuccess = true,
                ExecutionTimeMs = 0,
                PreUpdateBackupPath = "N/A (Initial Setup)",
                IntegrityCheckStatus = "Integrity Status: PASSED (Zero Discrepancies)",
                Notes = "Initial production database creation"
            };

            await context.SchemaVersions.AddAsync(initialVersion);
        }

        // Note: Users table is intentionally left empty on fresh databases so FirstRunWizardDialog
        // prompts the shop owner to create their own private administrator credentials on first launch.

        if (!await context.Settings.AnyAsync(s => s.Key == "Company.Name"))
        {
            var companySettings = new List<Setting>
            {
                new() { Key = "Company.Name", Value = "Jeba Gold Finance", Description = "Company Legal Name" },
                new() { Key = "Company.Address", Value = "South Thamaraikulam, Kanyakumari.", Description = "Shop Address" },
                new() { Key = "Company.Phone", Value = "8220557680", Description = "Contact Phone" },
                new() { Key = "Company.RegNo", Value = "TN-2020261208108", Description = "Pawnbroker License Number" },
                new() { Key = "Company.GstNo", Value = "", Description = "GSTIN" },
                new() { Key = "Company.LogoPath", Value = "Assets/logo.png", Description = "Company Logo File Path" },
                new() { Key = "Company.FinancialYear", Value = currentFy, Description = "Current Financial Year" }
            };
            await context.Settings.AddRangeAsync(companySettings);
        }
        else
        {
            var fySetting = await context.Settings.FirstOrDefaultAsync(s => s.Key == "Company.FinancialYear");
            if (fySetting != null && fySetting.Value != currentFy && fySetting.Value.Length < 9)
            {
                fySetting.Value = currentFy;
            }
        }

        if (!await context.Schemes.AnyAsync())
        {
            var schemes = new List<Scheme>
            {
                new()
                {
                    Code = "S1",
                    Name = "Standard Gold Loan 12%",
                    InterestMethod = InterestMethod.Simple,
                    InterestRatePerMonth = 1.0m, // 12% p.a.
                    MinimumInterestDays = 7,
                    MinimumInterestMonths = 1,
                    MaxLtvPercent = 75.0m,
                    MaxTenureMonths = 12,
                    GraceDaysAfterExpiry = 7,
                    PenalInterestRatePerMonth = 0.5m
                },
                new()
                {
                    Code = "S2",
                    Name = "Slab Interest Scheme 12-18%",
                    InterestMethod = InterestMethod.Simple,
                    InterestRatePerMonth = 1.5m, // 18% p.a.
                    MinimumInterestDays = 15,
                    MinimumInterestMonths = 1,
                    MaxLtvPercent = 75.0m,
                    MaxTenureMonths = 12,
                    GraceDaysAfterExpiry = 7,
                    PenalInterestRatePerMonth = 0.5m
                }
            };
            await context.Schemes.AddRangeAsync(schemes);
        }

        if (!await context.GoldRates.AnyAsync())
        {
            var today = DateOnly.FromDateTime(DateTime.UtcNow);
            var goldRate = new GoldRate
            {
                Date = today,
                RatePerGram = 6850.00m,
                Rate22K = 6850.00m,
                Rate24K = 7450.00m,
                Rate18K = 5600.00m,
                Source = "Nagercoil / Kanyakumari Bullion Rate",
                Remarks = "Standard Lending Rate 22K 916"
            };
            await context.GoldRates.AddAsync(goldRate);
        }

        if (!await context.Banks.AnyAsync())
        {
            var banks = new List<Bank>
            {
                new()
                {
                    Code = "SBI",
                    Name = "State Bank of India",
                    Branch = "Main Branch, Nagercoil",
                    AccountNumber = "",
                    IfscCode = "",
                    ContactPerson = "",
                    ContactPhone = "",
                    InterestRate = 8.5m,
                    SanctionedLimit = 5000000m,
                    IsActive = true
                },
                new()
                {
                    Code = "CNB",
                    Name = "Canara Bank",
                    Branch = "Nagercoil, Kanyakumari",
                    AccountNumber = "",
                    IfscCode = "",
                    ContactPerson = "",
                    ContactPhone = "",
                    InterestRate = 9.0m,
                    SanctionedLimit = 3000000m,
                    IsActive = true
                }
            };
            await context.Banks.AddRangeAsync(banks);
        }

        await context.SaveChangesAsync();
    }
}

