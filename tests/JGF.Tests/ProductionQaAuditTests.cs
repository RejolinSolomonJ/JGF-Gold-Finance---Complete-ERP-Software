using System.Text.Json;
using FluentAssertions;
using JGF.Application.Accounting;
using JGF.Application.Loans;
using JGF.Application.Receipts;
using JGF.Application.Security;
using JGF.Application.Services;
using JGF.Domain.Entities;
using JGF.Domain.Enums;
using JGF.Infrastructure.Persistence;
using JGF.Infrastructure.Services;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace JGF.Tests;

public class ProductionQaAuditTests
{
    private static JgfDbContext CreateContext()
    {
        var options = new DbContextOptionsBuilder<JgfDbContext>()
            .UseInMemoryDatabase($"JgfProdQa_{Guid.NewGuid():N}")
            .Options;

        var ctx = new JgfDbContext(options);
        ctx.LedgerHeads.AddRange(
            new LedgerHead { Code = "1001", Name = "Cash on Hand", AccountGroup = LedgerHeadType.Asset, NormalBalance = "Debit", OpeningBalance = 500000m, IsSystemAccount = true },
            new LedgerHead { Code = "1002", Name = "Jewel Loan Receivable", AccountGroup = LedgerHeadType.Asset, NormalBalance = "Debit", IsSystemAccount = true },
            new LedgerHead { Code = "2001", Name = "Bank Repledge Loan Payable", AccountGroup = LedgerHeadType.Liability, NormalBalance = "Credit", IsSystemAccount = true },
            new LedgerHead { Code = "2002", Name = "Auction Surplus Payable", AccountGroup = LedgerHeadType.Liability, NormalBalance = "Credit", IsSystemAccount = true },
            new LedgerHead { Code = "3001", Name = "Owner Capital", AccountGroup = LedgerHeadType.Capital, NormalBalance = "Credit", OpeningBalance = 500000m, IsSystemAccount = true },
            new LedgerHead { Code = "4001", Name = "Interest Income", AccountGroup = LedgerHeadType.Income, NormalBalance = "Credit", IsSystemAccount = true },
            new LedgerHead { Code = "4002", Name = "Penal Interest Income", AccountGroup = LedgerHeadType.Income, NormalBalance = "Credit", IsSystemAccount = true },
            new LedgerHead { Code = "4003", Name = "Document Charges", AccountGroup = LedgerHeadType.Income, NormalBalance = "Credit" },
            new LedgerHead { Code = "4004", Name = "Postal Charges Recovered", AccountGroup = LedgerHeadType.Income, NormalBalance = "Credit" },
            new LedgerHead { Code = "5005", Name = "General Office Expenses", AccountGroup = LedgerHeadType.Expense, NormalBalance = "Debit" }
        );
        ctx.SaveChanges();
        return ctx;
    }

    [Fact]
    public async Task AuthService_FailedAndSuccessLogin_ShouldWriteNonNullRecordIdAndValidJsonAuditLog()
    {
        using var ctx = CreateContext();
        var hasher = new BCryptPasswordHasher();
        var auth = new AuthService(ctx, hasher, NullLogger<AuthService>.Instance);

        var user = await auth.CreateUserAsync("admin@jgf", "Pass@123", "Admin", UserRole.Owner);

        var failUnknown = await auth.LoginAsync("nonexistent@jgf", "bad", "127.0.0.1");
        failUnknown.Succeeded.Should().BeFalse();

        var ok = await auth.LoginAsync("admin@jgf", "Pass@123", "127.0.0.1");
        ok.Succeeded.Should().BeTrue();

        var logs = await ctx.AuditLogs.ToListAsync();
        logs.Should().HaveCount(2);
        foreach (var log in logs)
        {
            log.RecordId.Should().NotBeNull("PostgreSQL AuditLogs.RecordId is NOT NULL");
            log.UserName!.Length.Should().BeLessOrEqualTo(50);
            var doc = JsonDocument.Parse(log.NewValues!);
            doc.RootElement.ValueKind.Should().Be(JsonValueKind.Object);
        }

        logs.First(l => l.Action == AuditAction.Login).RecordId.Should().Be(user.Id);
    }

    [Fact]
    public async Task DeleteLoan_ShouldWriteValidJsonbAuditLogAndRespectUserForeignKey()
    {
        using var ctx = CreateContext();
        var cust = new Customer { Code = "C0001", Name = "Customer 1", Phone = "9486179255" };
        var sch = new Scheme { Code = "GL", Name = "Gold Loan", InterestRatePerMonth = 1.5m, MaxLtvPercentage = 75m, IsActive = true };
        var jt = new JewelType { Code = "BG", Name = "Bangle", IsActive = true };
        ctx.Customers.Add(cust);
        ctx.Schemes.Add(sch);
        ctx.JewelTypes.Add(jt);
        await ctx.SaveChangesAsync();

        var master = new MasterDataService(ctx);
        var loans = new LoanService(ctx, master, new PermissionService());

        var loan = await loans.IssueNewLoanAsync(new CreateLoanDto(
            cust.Id, sch.Id, DateOnly.FromDateTime(DateTime.Today), 50000m,
            new List<CreateLoanItemDto> { new(jt.Id, "Bangle", 1, 15m, 0m, 15m, 91.6m, 5500m, 82500m) },
            "Nominee", "Spouse", null, null, null, Guid.NewGuid(), UserRole.Owner));

        var voucher = await ctx.Vouchers.FirstAsync(v => v.ReferenceId == loan.Id);
        voucher.PostedByUserId.Should().BeNull("Unpersisted user IDs must not violate FK_Vouchers_Users_PostedByUserId");

        var deleted = await loans.DeleteLoanAsync(new DeleteLoanDto(loan.Id, "Mistake with \"quotes\" & details", Guid.NewGuid(), UserRole.Owner, "admin@jgf"));
        deleted.Should().BeTrue();

        var audit = await ctx.AuditLogs.FirstAsync(a => a.RecordId == loan.Id && a.Action == AuditAction.Delete);
        var oldJson = JsonDocument.Parse(audit.OldValues!);
        var newJson = JsonDocument.Parse(audit.NewValues!);
        oldJson.RootElement.GetProperty("LoanNumber").GetString().Should().Be(loan.LoanNumber);
        newJson.RootElement.GetProperty("IsDeleted").GetBoolean().Should().BeTrue();
    }

    [Fact]
    public async Task RenewLoan_ShouldCreateValidVoucherAndLinkReceiptVoucherId()
    {
        using var ctx = CreateContext();
        var cust = new Customer { Code = "C0001", Name = "Customer 1", Phone = "9486179255" };
        var sch = new Scheme { Code = "GL", Name = "Gold Loan", InterestRatePerMonth = 1.5m, MaxLtvPercentage = 75m, IsActive = true };
        var jt = new JewelType { Code = "CH", Name = "Chain", IsActive = true };
        ctx.Customers.Add(cust);
        ctx.Schemes.Add(sch);
        ctx.JewelTypes.Add(jt);
        await ctx.SaveChangesAsync();

        var master = new MasterDataService(ctx);
        var loans = new LoanService(ctx, master, new PermissionService());

        var oldLoan = await loans.IssueNewLoanAsync(new CreateLoanDto(
            cust.Id, sch.Id, DateOnly.FromDateTime(DateTime.Today.AddDays(-10)), 40000m,
            new List<CreateLoanItemDto> { new(jt.Id, "Chain", 1, 12m, 0m, 12m, 91.6m, 5500m, 66000m) },
            "Nominee", "Spouse", null, null, null, Guid.NewGuid(), UserRole.Owner));

        var (closingReceipt, newLoan) = await loans.RenewLoanAsync(new RenewalDto(
            oldLoan.Id, sch.Id, DateOnly.FromDateTime(DateTime.Today), 600m, null, Guid.NewGuid(), UserRole.Owner));

        closingReceipt.VoucherId.Should().NotBe(Guid.Empty, "PostgreSQL requires Receipt.VoucherId to reference an existing Voucher");
        var voucher = await ctx.Vouchers.Include(v => v.Lines).FirstOrDefaultAsync(v => v.Id == closingReceipt.VoucherId);
        voucher.Should().NotBeNull();
        voucher!.TotalDebit.Should().Be(600m);
        voucher.TotalCredit.Should().Be(600m);
        voucher.Lines.Sum(l => l.DebitAmount).Should().Be(voucher.Lines.Sum(l => l.CreditAmount));
        newLoan.LoanNumber.Should().NotBe(oldLoan.LoanNumber);
    }

    [Fact]
    public async Task ReceiptWithAdjustmentAndPartPrincipal_ShouldBalanceVoucherAndPassIntegrityAudit()
    {
        using var ctx = CreateContext();
        var cust = new Customer { Code = "C0001", Name = "Customer 1", Phone = "9486179255" };
        var sch = new Scheme { Code = "GL", Name = "Gold Loan", InterestRatePerMonth = 1.5m, MaxLtvPercentage = 75m, IsActive = true };
        var jt = new JewelType { Code = "CH", Name = "Chain", IsActive = true };
        ctx.Customers.Add(cust);
        ctx.Schemes.Add(sch);
        ctx.JewelTypes.Add(jt);
        await ctx.SaveChangesAsync();

        var perm = new PermissionService();
        var master = new MasterDataService(ctx);
        var loans = new LoanService(ctx, master, perm);
        var receipts = new ReceiptService(ctx, master, perm);
        var accounting = new AccountingReportService(ctx, master, perm);

        var today = DateOnly.FromDateTime(DateTime.Today);
        var loan = await loans.IssueNewLoanAsync(new CreateLoanDto(
            cust.Id, sch.Id, today, 50000m,
            new List<CreateLoanItemDto> { new(jt.Id, "Chain", 1, 15m, 0m, 15m, 91.6m, 5500m, 82500m) },
            "Nominee", "Spouse", null, null, null, Guid.NewGuid(), UserRole.Owner));

        var receipt = await receipts.ProcessReceiptAsync(new CreateReceiptDto(
            LoanId: loan.Id,
            ReceiptDate: today,
            ReceiptType: ReceiptType.PartPrincipal,
            PaymentMode: PaymentMode.Cash,
            PrincipalAmount: 10000m,
            InterestAmount: 750m,
            PenalInterestAmount: 0m,
            PostalCharges: 0m,
            OtherCharges: 50m,
            OtherChargesDescription: "Doc Fee",
            AdjustmentAmount: 25m,
            AdjustmentReason: "Rounding",
            ReferenceNumber: null,
            InterestFromDate: today,
            InterestToDate: today,
            DaysCharged: 1,
            UserId: Guid.NewGuid(),
            UserRole: UserRole.Owner));

        var voucher = await ctx.Vouchers.Include(v => v.Lines).FirstAsync(v => v.Id == receipt.VoucherId);
        voucher.Lines.Sum(l => l.DebitAmount).Should().Be(10800m);
        voucher.Lines.Sum(l => l.CreditAmount).Should().Be(10800m);
        voucher.TotalDebit.Should().Be(voucher.TotalCredit);

        var audit = await accounting.RunIntegrityAuditAsync(today);
        audit.HasDiscrepancies.Should().BeFalse();
        audit.UnbalancedVouchersCount.Should().Be(0);
        audit.LoanModuleVsLedgerDifference.Should().Be(0m);
    }

    [Fact]
    public async Task MasterDataAndDayClose_ShouldHandleSoftDeletedDuplicatesCleanly()
    {
        using var ctx = CreateContext();
        var perm = new PermissionService();
        var master = new MasterDataService(ctx);
        var backup = new BackupService(ctx, new AesEncryptionService(), NullLogger<BackupService>.Instance);
        var accounting = new AccountingReportService(ctx, master, perm);
        var dayClose = new DayCloseService(ctx, accounting, backup, perm, NullLogger<DayCloseService>.Instance);

        var today = DateOnly.FromDateTime(DateTime.Today);

        // Soft-deleted GoldRate should be reactivated instead of crashing IX_GoldRates_Date
        ctx.GoldRates.Add(new GoldRate { Date = today, RatePerGram = 5000m, Rate22K = 5000m, IsDeleted = true });
        await ctx.SaveChangesAsync();

        var updatedRate = await master.SetDailyRateAsync(new GoldRate { Date = today, RatePerGram = 5600m, Rate22K = 5600m });
        updatedRate.IsDeleted.Should().BeFalse();
        updatedRate.Rate22K.Should().Be(5600m);

        // Duplicate LedgerHead code check
        var dupHead = () => master.CreateLedgerHeadAsync(new LedgerHead { Code = "1001", Name = "Dup", AccountGroup = LedgerHeadType.Asset, NormalBalance = "Debit" });
        await dupHead.Should().ThrowAsync<InvalidOperationException>();

        // Soft-deleted DayClose reactivated cleanly & Reopen produces valid JSON audit log
        ctx.DayCloses.Add(new DayClose { CloseDate = today, Status = DayCloseStatus.Closed, IsDeleted = true });
        await ctx.SaveChangesAsync();

        var closed = await dayClose.ExecuteDayEndCloseAsync(today, 500000m, "OK", Guid.NewGuid(), UserRole.Owner);
        closed.IsDeleted.Should().BeFalse();
        closed.Status.Should().Be(DayCloseStatus.Closed);

        var reopened = await dayClose.ReopenDayAsync(today, "Need \"adjustment\"", Guid.NewGuid(), UserRole.Owner);
        reopened.Status.Should().Be(DayCloseStatus.Reopened);
        var dcAudit = await ctx.AuditLogs.FirstAsync(a => a.TableName == "DayCloses");
        JsonDocument.Parse(dcAudit.NewValues!).RootElement.GetProperty("Action").GetString().Should().Be("DayReopened");
    }

    [Fact]
    public async Task CreateOrUpdateSeriesAsync_NewEntityWithGeneratedGuid_ShouldInsertAndDetectDuplicates()
    {
        using var ctx = CreateContext();
        var master = new MasterDataService(ctx);

        var created = await master.CreateOrUpdateSeriesAsync(new NumberSeries
        {
            SeriesType = NumberSeriesType.LoanNumber,
            Prefix = "GL",
            FinancialYear = "2024-25",
            LastNumber = 7,
            PadLength = 4,
            Separator = "/"
        });
        created.LastNumber.Should().Be(7);

        created.LastNumber = 8;
        var updated = await master.CreateOrUpdateSeriesAsync(created);
        updated.LastNumber.Should().Be(8);

        var dupAct = () => master.CreateOrUpdateSeriesAsync(new NumberSeries
        {
            SeriesType = NumberSeriesType.LoanNumber,
            Prefix = "GL",
            FinancialYear = "2024-25",
            LastNumber = 1,
            PadLength = 4,
            Separator = "/"
        });
        await dupAct.Should().ThrowAsync<InvalidOperationException>();
    }

    [Fact]
    public async Task DeleteLoanAsync_WhenPaymentInProcess_ShouldDeleteLoanAndAllReceiptsAndReconcile()
    {
        using var ctx = CreateContext();
        var perm = new PermissionService();
        var master = new MasterDataService(ctx);
        var loans = new LoanService(ctx, master, perm);
        var receipts = new ReceiptService(ctx, master, perm);
        var accounting = new AccountingReportService(ctx, master, perm);

        var cust = new Customer { Code = "C0001", Name = "Customer 1", Phone = "9486179255" };
        var sch = new Scheme { Code = "1P", Name = "1 Paisa Scheme", InterestRatePerMonth = 1.0m, MaxLtvPercentage = 75m, IsActive = true };
        var jt = new JewelType { Code = "BG", Name = "Bangle", IsActive = true };
        ctx.Customers.Add(cust);
        ctx.Schemes.Add(sch);
        ctx.JewelTypes.Add(jt);
        await ctx.SaveChangesAsync();

        var today = DateOnly.FromDateTime(DateTime.Today);
        var ownerId = Guid.NewGuid();
        var loan = await loans.IssueNewLoanAsync(new CreateLoanDto(
            cust.Id, sch.Id, today, 50000m,
            new List<CreateLoanItemDto> { new(jt.Id, "Bangle", 1, 15m, 0m, 15m, 91.6m, 5500m, 82500m) },
            "Nominee", "Spouse", null, null, null, ownerId, UserRole.Owner));

        // Payment in process: 1 Interest receipt + 1 PartPrincipal receipt
        var r1 = await receipts.ProcessReceiptAsync(new CreateReceiptDto(
            loan.Id, today, ReceiptType.InterestOnly, PaymentMode.Cash,
            0m, 500m, 0m, 0m, 0m, null, 0m, null, null, today, today, 1, ownerId, UserRole.Owner));

        var r2 = await receipts.ProcessReceiptAsync(new CreateReceiptDto(
            loan.Id, today, ReceiptType.PartPrincipal, PaymentMode.Cash,
            10000m, 0m, 0m, 0m, 0m, null, 0m, null, null, today, today, 1, ownerId, UserRole.Owner));

        var reloaded = await loans.GetLoanByIdAsync(loan.Id);
        reloaded!.Status.Should().Be(LoanStatus.PartiallyPaid);

        // Owner deletes loan while payments are in process
        var deleted = await loans.DeleteLoanAsync(new DeleteLoanDto(loan.Id, "Payment in process, entered wrong loan", ownerId, UserRole.Owner, "admin@jgf"));
        deleted.Should().BeTrue();

        (await loans.GetLoanByIdAsync(loan.Id)).Should().BeNull();
        (await ctx.Receipts.ToListAsync()).Should().BeEmpty();

        var dayBook = await accounting.GetDayBookAsync(today, today);
        dayBook.ClosingCash.Should().Be(500000m);
        var audit = await accounting.RunIntegrityAuditAsync(today);
        audit.HasDiscrepancies.Should().BeFalse();
    }

    [Fact]
    public async Task GenerateReceiptAndReleasePdf_WithAndWithoutCustomerPhoto_ShouldProduceValidPdfs()
    {
        using var ctx = CreateContext();
        var perm = new PermissionService();
        var master = new MasterDataService(ctx);
        var loans = new LoanService(ctx, master, perm);
        var receipts = new ReceiptService(ctx, master, perm);

        var logoPath = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", "..", "src", "JGF.Desktop", "Assets", "logo.png"));
        File.Exists(logoPath).Should().BeTrue();

        var cust = new Customer
        {
            Code = "C0001",
            Name = "Perinba Dhas",
            Phone = "9600563134",
            AadhaarNumber = "123456789012",
            PhotoPath = logoPath
        };
        var sch = new Scheme { Code = "1P", Name = "1 Paisa Scheme", InterestRatePerMonth = 1.0m, MaxLtvPercentage = 75m, IsActive = true };
        var jt = new JewelType { Code = "CH", Name = "Gold Chain", IsActive = true };
        ctx.Customers.Add(cust);
        ctx.Schemes.Add(sch);
        ctx.JewelTypes.Add(jt);
        await ctx.SaveChangesAsync();

        var today = DateOnly.FromDateTime(DateTime.Today);
        var ownerId = Guid.NewGuid();
        var loan = await loans.IssueNewLoanAsync(new CreateLoanDto(
            cust.Id, sch.Id, today, 50000m,
            new List<CreateLoanItemDto> { new(jt.Id, "Gold Chain", 1, 15m, 0m, 15m, 91.6m, 5500m, 82500m) },
            "Nominee", "Spouse", null, null, null, ownerId, UserRole.Owner));

        var receipt = await receipts.ProcessReceiptAsync(new CreateReceiptDto(
            loan.Id, today, ReceiptType.Closure, PaymentMode.Cash,
            50000m, 500m, 0m, 0m, 0m, null, 0m, null, null, today, today, 30, ownerId, UserRole.Owner));

        var receiptPdf = await receipts.GenerateReceiptPdfAsync(receipt.Id);
        receiptPdf.Length.Should().BeGreaterThan(1000);
        System.Text.Encoding.ASCII.GetString(receiptPdf, 0, 5).Should().Be("%PDF-");

        var releasePdf = await receipts.GenerateReleaseSlipPdfAsync(loan.Id);
        releasePdf.Length.Should().BeGreaterThan(1000);
        System.Text.Encoding.ASCII.GetString(releasePdf, 0, 5).Should().Be("%PDF-");

        // Missing/corrupt photo path must fall back gracefully without throwing
        cust.PhotoPath = @"C:\nonexistent\missing_photo.jpg";
        await ctx.SaveChangesAsync();

        var receiptFallback = await receipts.GenerateReceiptPdfAsync(receipt.Id);
        receiptFallback.Length.Should().BeGreaterThan(1000);
    }

    [Fact]
    public async Task FinancialYearHelper_And_DbInitializer_ShouldUseFourDigitFormatAndUpgradeLegacySeries()
    {
        JGF.Domain.Common.FinancialYearHelper.GetFinancialYear(new DateOnly(2026, 12, 29)).Should().Be("2026-2027");
        JGF.Domain.Common.FinancialYearHelper.GetFinancialYear(new DateOnly(2027, 3, 31)).Should().Be("2026-2027");
        JGF.Domain.Common.FinancialYearHelper.GetFinancialYear(new DateOnly(2027, 4, 1)).Should().Be("2027-2028");

        var options = new DbContextOptionsBuilder<JgfDbContext>()
            .UseInMemoryDatabase($"JgfFyUpgrade_{Guid.NewGuid():N}")
            .Options;
        using var ctx = new JgfDbContext(options);

        // Simulate existing client database seeded on an older build with 2024-25 series
        ctx.NumberSerieses.AddRange(
            new NumberSeries { SeriesType = NumberSeriesType.CustomerCode, Prefix = "C", FinancialYear = "2024-25", LastNumber = 42, PadLength = 4, Separator = "", IsActive = true },
            new NumberSeries { SeriesType = NumberSeriesType.LoanNumber, Prefix = "GL", FinancialYear = "2024-25", LastNumber = 7, PadLength = 4, Separator = "/", IsActive = true },
            new NumberSeries { SeriesType = NumberSeriesType.ReceiptNumber, Prefix = "R", FinancialYear = "2024-25", LastNumber = 15, PadLength = 5, Separator = "/", IsActive = true },
            new NumberSeries { SeriesType = NumberSeriesType.VoucherNumber, Prefix = "V", FinancialYear = "2024-25", LastNumber = 22, PadLength = 5, Separator = "/", IsActive = true }
        );
        ctx.Settings.Add(new Setting { Key = "Company.Name", Value = "Jeba Gold Finance" });
        ctx.Settings.Add(new Setting { Key = "Company.FinancialYear", Value = "2024-25" });
        await ctx.SaveChangesAsync();

        await JGF.Infrastructure.Persistence.Seed.DbInitializer.SeedAsync(ctx);

        var expectedFy = JGF.Domain.Common.FinancialYearHelper.CurrentFinancialYear;
        var fySetting = await ctx.Settings.FirstAsync(s => s.Key == "Company.FinancialYear");
        fySetting.Value.Should().Be(expectedFy);

        var activeSeries = await ctx.NumberSerieses.Where(n => n.IsActive).ToListAsync();
        activeSeries.Should().OnlyContain(s => s.FinancialYear == expectedFy);
        activeSeries.Select(s => s.SeriesType).Should().Contain(new[]
        {
            NumberSeriesType.CustomerCode,
            NumberSeriesType.LoanNumber,
            NumberSeriesType.ReceiptNumber,
            NumberSeriesType.VoucherNumber
        });
        activeSeries.First(s => s.SeriesType == NumberSeriesType.CustomerCode).LastNumber.Should().Be(42);
        activeSeries.First(s => s.SeriesType == NumberSeriesType.LoanNumber).LastNumber.Should().Be(7);
        activeSeries.First(s => s.SeriesType == NumberSeriesType.ReceiptNumber).LastNumber.Should().Be(15);

        var perm = new PermissionService();
        var master = new MasterDataService(ctx);
        var loans = new LoanService(ctx, master, perm);
        var receipts = new ReceiptService(ctx, master, perm);

        var sch = await ctx.Schemes.FirstAsync();
        var jt = await ctx.JewelTypes.FirstAsync();
        var cust = new Customer { Name = "Customer 43", Phone = "9486179255", NomineeName = "Nominee", AadhaarNumber = "123456789012" };
        await master.CreateCustomerAsync(cust);
        cust.Code.Should().Be("C0043");

        var today = new DateOnly(2026, 12, 29);
        var ownerId = Guid.NewGuid();
        var loan = await loans.IssueNewLoanAsync(new CreateLoanDto(
            cust.Id, sch.Id, today, 50000m,
            new List<CreateLoanItemDto> { new(jt.Id, "Chain", 1, 15m, 0m, 15m, 91.6m, 5500m, 82500m) },
            "Nominee", "Spouse", null, null, null, ownerId, UserRole.Owner));
        loan.LoanNumber.Should().Be("GL/2026-2027/0008");

        var rec = await receipts.ProcessReceiptAsync(new CreateReceiptDto(
            loan.Id, today, ReceiptType.InterestOnly, PaymentMode.Cash,
            0m, 500m, 0m, 0m, 0m, null, 0m, null, null, today, today, 30, ownerId, UserRole.Owner));
        rec.ReceiptNumber.Should().Be("R/2026-2027/00016");
    }

    [Fact]
    public async Task DbInitializer_WhenExisting2026SeriesRestartedAt0002After0005_ShouldContinueFrom0006()
    {
        var options = new DbContextOptionsBuilder<JgfDbContext>()
            .UseInMemoryDatabase($"JgfContinueSeq_{Guid.NewGuid():N}")
            .Options;
        using var ctx = new JgfDbContext(options);

        await JGF.Infrastructure.Persistence.Seed.DbInitializer.SeedAsync(ctx);
        var sch = await ctx.Schemes.FirstAsync();
        var jt = await ctx.JewelTypes.FirstAsync();
        var cust = new Customer { Code = "C0001", Name = "Cust 1", Phone = "9486179255", NomineeName = "Nom", AadhaarNumber = "123456789012" };
        ctx.Customers.Add(cust);

        // Simulate client DB that had GL/2024-25/0005 and then 2026-2027 restarted at 0001, 0002
        var today = new DateOnly(2026, 12, 29);
        ctx.Loans.AddRange(
            new Loan { LoanNumber = "GL/2024-25/0005", CustomerId = cust.Id, SchemeId = sch.Id, PledgeDate = today, MaturityDate = today.AddMonths(12), LoanAmount = 50000m },
            new Loan { LoanNumber = "GL/2026-2027/0001", CustomerId = cust.Id, SchemeId = sch.Id, PledgeDate = today, MaturityDate = today.AddMonths(12), LoanAmount = 50000m },
            new Loan { LoanNumber = "GL/2026-2027/0002", CustomerId = cust.Id, SchemeId = sch.Id, PledgeDate = today, MaturityDate = today.AddMonths(12), LoanAmount = 50000m }
        );
        var series2026 = await ctx.NumberSerieses.FirstAsync(s => s.SeriesType == NumberSeriesType.LoanNumber && s.FinancialYear == "2026-2027");
        series2026.LastNumber = 2;
        await ctx.SaveChangesAsync();

        // Re-running startup SeedAsync should align LastNumber to 5 so the next loan continues at 0006
        await JGF.Infrastructure.Persistence.Seed.DbInitializer.SeedAsync(ctx);

        var perm = new PermissionService();
        var master = new MasterDataService(ctx);
        var loans = new LoanService(ctx, master, perm);
        var nextLoan = await loans.IssueNewLoanAsync(new CreateLoanDto(
            cust.Id, sch.Id, today, 50000m,
            new List<CreateLoanItemDto> { new(jt.Id, "Chain", 1, 15m, 0m, 15m, 91.6m, 5500m, 82500m) },
            "Nom", "Spouse", null, null, null, Guid.NewGuid(), UserRole.Owner));

        nextLoan.LoanNumber.Should().Be("GL/2026-2027/0006");
    }

    [Fact]
    public async Task UpdateLoanAsync_WhenSlabOrPledgeDateChanged_ShouldRecalculateFromLoanDateAndReconcile()
    {
        using var ctx = CreateContext();
        var perm = new PermissionService();
        var master = new MasterDataService(ctx);
        var loans = new LoanService(ctx, master, perm);
        var accounting = new AccountingReportService(ctx, master, perm);
        var calc = new StandardInterestCalculator();

        var cust = new Customer { Code = "C0001", Name = "Cust 1", Phone = "9486179255", NomineeName = "Old Nominee", AadhaarNumber = "123456789012" };
        var sch1 = new Scheme { Code = "S1", Name = "1% Slab", InterestRatePerMonth = 1.0m, MaxLtvPercentage = 75m, TenureMonths = 12, GraceDaysAfterExpiry = 7, MinimumInterestDays = 7, IsActive = true };
        var sch2 = new Scheme { Code = "S2", Name = "2% Slab", InterestRatePerMonth = 2.0m, MaxLtvPercentage = 75m, TenureMonths = 12, GraceDaysAfterExpiry = 7, MinimumInterestDays = 7, IsActive = true };
        var jt = new JewelType { Code = "CH", Name = "Gold Chain", IsActive = true };
        ctx.Customers.Add(cust);
        ctx.Schemes.AddRange(sch1, sch2);
        ctx.JewelTypes.Add(jt);
        await ctx.SaveChangesAsync();

        var today = DateOnly.FromDateTime(DateTime.Today);
        var oldPledgeDate = today.AddDays(-60);
        var ownerId = Guid.NewGuid();
        var loan = await loans.IssueNewLoanAsync(new CreateLoanDto(
            cust.Id, sch1.Id, oldPledgeDate, 100000m,
            new List<CreateLoanItemDto> { new(jt.Id, "Gold Chain", 1, 25m, 1m, 24m, 91.6m, 6500m, 142896m) },
            "Old Nominee", "Spouse", "PKT-10", null, null, ownerId, UserRole.Owner));

        var initialCalc = calc.CalculateInterest(sch1, loan.LoanAmount, loan.PledgeDate, today, loan.LastInterestPaidDate);
        initialCalc.TotalInterest.Should().Be(2000.00m);

        var newPledgeDate = today.AddDays(-90);
        var updated = await loans.UpdateLoanAsync(new UpdateLoanDto(
            loan.Id,
            sch2.Id,
            newPledgeDate,
            120000m,
            new List<CreateLoanItemDto> { new(jt.Id, "Heavy Gold Chain", 1, 32m, 2m, 30m, 91.6m, 6500m, 178620m) },
            "New Nominee",
            "Daughter",
            "PKT-22",
            null,
            "Changed slab to 2% and updated amount",
            "Slab change",
            ownerId,
            UserRole.Owner,
            "admin@jgf"));

        updated.SchemeId.Should().Be(sch2.Id);
        updated.PledgeDate.Should().Be(newPledgeDate);
        updated.LoanAmount.Should().Be(120000m);
        updated.LastInterestPaidDate.Should().Be(newPledgeDate);
        updated.PacketNumber.Should().Be("PKT-22");
        updated.NomineeName.Should().Be("New Nominee");

        var recalculated = calc.CalculateInterest(sch2, updated.LoanAmount, updated.PledgeDate, today, updated.LastInterestPaidDate);
        // 90 days = 3 months * 2.0%/mo * 120,000 = 7,200.00
        recalculated.TotalInterest.Should().Be(7200.00m);

        var audit = await accounting.RunIntegrityAuditAsync(today);
        audit.HasDiscrepancies.Should().BeFalse();
    }

    [Fact]
    public async Task UpdateLoanAsync_WhenPriorInterestPaidAndSlabChanged_ShouldRecalculateFromLoanDateMinusPaid()
    {
        using var ctx = CreateContext();
        var perm = new PermissionService();
        var master = new MasterDataService(ctx);
        var loans = new LoanService(ctx, master, perm);
        var receipts = new ReceiptService(ctx, master, perm);
        var calc = new StandardInterestCalculator();

        var cust = new Customer { Code = "C0001", Name = "Cust 1", Phone = "9486179255", NomineeName = "Nom", AadhaarNumber = "123456789012" };
        var sch1 = new Scheme { Code = "S1", Name = "1% Slab", InterestRatePerMonth = 1.0m, MaxLtvPercentage = 75m, TenureMonths = 12, GraceDaysAfterExpiry = 7, MinimumInterestDays = 7, IsActive = true };
        var sch2 = new Scheme { Code = "S2", Name = "1.5% Slab", InterestRatePerMonth = 1.5m, MaxLtvPercentage = 75m, TenureMonths = 12, GraceDaysAfterExpiry = 7, MinimumInterestDays = 7, IsActive = true };
        var jt = new JewelType { Code = "CH", Name = "Gold Chain", IsActive = true };
        ctx.Customers.Add(cust);
        ctx.Schemes.AddRange(sch1, sch2);
        ctx.JewelTypes.Add(jt);
        await ctx.SaveChangesAsync();

        var today = DateOnly.FromDateTime(DateTime.Today);
        var pledgeDate = today.AddDays(-60);
        var paidToDate = today.AddDays(-30);
        var ownerId = Guid.NewGuid();

        var loan = await loans.IssueNewLoanAsync(new CreateLoanDto(
            cust.Id, sch1.Id, pledgeDate, 100000m,
            new List<CreateLoanItemDto> { new(jt.Id, "Gold Chain", 1, 25m, 0m, 25m, 91.6m, 6500m, 148850m) },
            "Nom", "Spouse", null, null, null, ownerId, UserRole.Owner));

        // Pay Month 1 interest at old 1.0% slab = Rs 1,000
        await receipts.ProcessReceiptAsync(new CreateReceiptDto(
            loan.Id, paidToDate, ReceiptType.InterestOnly, PaymentMode.Cash,
            0m, 1000m, 0m, 0m, 0m, null, 0m, null, null, pledgeDate, paidToDate, 30, ownerId, UserRole.Owner));

        // Owner changes Loan Slab to 1.5%/mo
        var updated = await loans.UpdateLoanAsync(new UpdateLoanDto(
            loan.Id,
            sch2.Id,
            pledgeDate,
            100000m,
            new List<CreateLoanItemDto> { new(jt.Id, "Gold Chain", 1, 25m, 0m, 25m, 91.6m, 6500m, 148850m) },
            "Nom",
            "Spouse",
            null,
            null,
            null,
            "Change slab from 1% to 1.5%",
            ownerId,
            UserRole.Owner,
            "admin@jgf"));

        updated.LastInterestPaidDate.Should().BeNull();

        // Recalculated from Loan Date (60 days at 1.5%/mo = Rs 3,000) minus prior Rs 1,000 paid = Rs 2,000 due
        var reloaded = await loans.GetLoanByIdAsync(loan.Id);
        var priorPaid = reloaded!.Receipts.Where(r => !r.IsDeleted).Sum(r => r.InterestAmount + r.PenalInterestAmount);
        var rawCalc = calc.CalculateInterest(sch2, reloaded.LoanAmount, reloaded.PledgeDate, today, reloaded.LastInterestPaidDate);
        var adjusted = StandardInterestCalculator.AdjustForPriorPaidInterest(rawCalc, reloaded.LastInterestPaidDate, priorPaid);

        rawCalc.TotalInterest.Should().Be(3000.00m);
        adjusted.TotalInterest.Should().Be(2000.00m);
    }
}
