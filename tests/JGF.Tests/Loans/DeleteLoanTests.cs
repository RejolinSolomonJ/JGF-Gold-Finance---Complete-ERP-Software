using FluentAssertions;
using JGF.Application.Loans;
using JGF.Application.Receipts;
using JGF.Application.Security;
using JGF.Domain.Entities;
using JGF.Domain.Enums;
using JGF.Infrastructure.Persistence;
using JGF.Infrastructure.Services;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace JGF.Tests.Loans;

public class DeleteLoanTests
{
    private static JgfDbContext CreateInMemoryContext()
    {
        var options = new DbContextOptionsBuilder<JgfDbContext>()
            .UseInMemoryDatabase(databaseName: $"JgfDeleteLoanTest_{Guid.NewGuid():N}")
            .Options;

        var context = new JgfDbContext(options);

        context.LedgerHeads.AddRange(
            new LedgerHead { Code = "1001", Name = "Cash on Hand", AccountGroup = LedgerHeadType.Asset, NormalBalance = "Debit", OpeningBalance = 100000m },
            new LedgerHead { Code = "1002", Name = "Jewel Loan Receivable", AccountGroup = LedgerHeadType.Asset, NormalBalance = "Debit" },
            new LedgerHead { Code = "4001", Name = "Interest Income", AccountGroup = LedgerHeadType.Income, NormalBalance = "Credit" },
            new LedgerHead { Code = "4002", Name = "Penal Interest Income", AccountGroup = LedgerHeadType.Income, NormalBalance = "Credit" },
            new LedgerHead { Code = "4004", Name = "Postal Charges", AccountGroup = LedgerHeadType.Income, NormalBalance = "Credit" }
        );

        context.SaveChanges();
        return context;
    }

    private static async Task<(Customer Customer, Scheme Scheme, JewelType JewelType)> SeedLoanPrereqsAsync(JgfDbContext context)
    {
        var customer = new Customer
        {
            Code = "C0001",
            FullName = "Test Customer",
            Phone = "9876543210",
            NomineeName = "Test Nominee",
            AadhaarNumber = "123456789012"
        };
        var scheme = new Scheme
        {
            Code = "GL",
            Name = "Gold Loan",
            TenureMonths = 12,
            InterestMethod = InterestMethod.Simple,
            InterestRatePerMonth = 1.5m,
            MaxLtvPercentage = 75m,
            IsActive = true
        };
        var jewelType = new JewelType
        {
            Code = "CH",
            Name = "Chain",
            IsActive = true
        };

        context.Customers.Add(customer);
        context.Schemes.Add(scheme);
        context.JewelTypes.Add(jewelType);
        await context.SaveChangesAsync();

        return (customer, scheme, jewelType);
    }

    [Fact]
    public async Task DeleteLoanAsync_ByOwner_SoftDeletesLoanVouchersAndRestoresDayBook()
    {
        using var context = CreateInMemoryContext();
        var (customer, scheme, jewelType) = await SeedLoanPrereqsAsync(context);
        var permissionService = new PermissionService();
        var masterService = new MasterDataService(context);
        var loanService = new LoanService(context, masterService, permissionService);
        var reportService = new AccountingReportService(context, masterService, permissionService);

        var today = DateOnly.FromDateTime(DateTime.Today);
        var ownerId = Guid.NewGuid();

        var loan = await loanService.IssueNewLoanAsync(new CreateLoanDto(
            CustomerId: customer.Id,
            SchemeId: scheme.Id,
            PledgeDate: today,
            LoanAmount: 25000m,
            Items: new List<CreateLoanItemDto>
            {
                new(jewelType.Id, "Gold Chain", 1, 10m, 0m, 10m, 91.6m, 6500m, 65000m)
            },
            NomineeName: "Test Nominee",
            NomineeRelationship: "Spouse",
            PacketNumber: null,
            JewelPhotoPath: null,
            OwnerOverrideReason: null,
            UserId: ownerId,
            UserRole: UserRole.Owner));

        var dayBookBefore = await reportService.GetDayBookAsync(today, today);
        dayBookBefore.ClosingCash.Should().Be(75000m);

        var deleted = await loanService.DeleteLoanAsync(new DeleteLoanDto(
            loan.Id,
            "Entered duplicate loan by mistake",
            ownerId,
            UserRole.Owner,
            "admin@jgf"));

        deleted.Should().BeTrue();
        (await loanService.GetLoanByIdAsync(loan.Id)).Should().BeNull();

        var deletedLoanRaw = await context.Loans.IgnoreQueryFilters().FirstAsync(l => l.Id == loan.Id);
        deletedLoanRaw.IsDeleted.Should().BeTrue();

        var deletedVoucherRaw = await context.Vouchers.IgnoreQueryFilters()
            .Include(v => v.Lines)
            .FirstAsync(v => v.ReferenceType == "Loan" && v.ReferenceId == loan.Id);
        deletedVoucherRaw.IsDeleted.Should().BeTrue();
        deletedVoucherRaw.IsCancelled.Should().BeTrue();
        deletedVoucherRaw.IsPosted.Should().BeFalse();

        var dayBookAfter = await reportService.GetDayBookAsync(today, today);
        dayBookAfter.ClosingCash.Should().Be(100000m);
        dayBookAfter.TotalPayments.Should().Be(0m);

        var audit = await context.AuditLogs.FirstOrDefaultAsync(a => a.RecordId == loan.Id && a.Action == AuditAction.Delete);
        audit.Should().NotBeNull();
        audit!.UserName.Should().Be("admin@jgf");
    }

    [Fact]
    public async Task DeleteLoanAsync_ByManagerOrCashier_ShouldThrowUnauthorized()
    {
        using var context = CreateInMemoryContext();
        var (customer, scheme, jewelType) = await SeedLoanPrereqsAsync(context);
        var permissionService = new PermissionService();
        var masterService = new MasterDataService(context);
        var loanService = new LoanService(context, masterService, permissionService);

        var loan = await loanService.IssueNewLoanAsync(new CreateLoanDto(
            customer.Id, scheme.Id, DateOnly.FromDateTime(DateTime.Today), 10000m,
            new List<CreateLoanItemDto> { new(jewelType.Id, "Ring", 1, 4m, 0m, 4m, 91.6m, 6500m, 26000m) },
            "Test Nominee", null, null, null, null, Guid.NewGuid(), UserRole.Owner));

        var actManager = () => loanService.DeleteLoanAsync(new DeleteLoanDto(loan.Id, "mistake", Guid.NewGuid(), UserRole.Manager));
        await actManager.Should().ThrowAsync<UnauthorizedAccessException>();

        var actCashier = () => loanService.DeleteLoanAsync(new DeleteLoanDto(loan.Id, "mistake", Guid.NewGuid(), UserRole.Cashier));
        await actCashier.Should().ThrowAsync<UnauthorizedAccessException>();
    }

    [Fact]
    public async Task DeleteLoanAsync_WithExistingReceipt_SoftDeletesReceiptsAndRestoresDayBook()
    {
        using var context = CreateInMemoryContext();
        var (customer, scheme, jewelType) = await SeedLoanPrereqsAsync(context);
        var permissionService = new PermissionService();
        var masterService = new MasterDataService(context);
        var loanService = new LoanService(context, masterService, permissionService);
        var receiptService = new ReceiptService(context, masterService, permissionService);
        var reportService = new AccountingReportService(context, masterService, permissionService);

        var today = DateOnly.FromDateTime(DateTime.Today);
        var ownerId = Guid.NewGuid();
        var loan = await loanService.IssueNewLoanAsync(new CreateLoanDto(
            customer.Id, scheme.Id, today, 15000m,
            new List<CreateLoanItemDto> { new(jewelType.Id, "Bangle", 1, 8m, 0m, 8m, 91.6m, 6500m, 52000m) },
            "Test Nominee", null, null, null, null, ownerId, UserRole.Owner));

        var receipt = await receiptService.ProcessReceiptAsync(new CreateReceiptDto(
            LoanId: loan.Id,
            ReceiptDate: today,
            ReceiptType: ReceiptType.Closure,
            PaymentMode: PaymentMode.Cash,
            PrincipalAmount: 15000m,
            InterestAmount: 225m,
            PenalInterestAmount: 0m,
            PostalCharges: 0m,
            OtherCharges: 0m,
            OtherChargesDescription: null,
            AdjustmentAmount: 0m,
            AdjustmentReason: null,
            ReferenceNumber: null,
            InterestFromDate: today,
            InterestToDate: today,
            DaysCharged: 1,
            UserId: ownerId,
            UserRole: UserRole.Owner));

        var deleted = await loanService.DeleteLoanAsync(new DeleteLoanDto(loan.Id, "mistake with receipt", ownerId, UserRole.Owner, "admin@jgf"));
        deleted.Should().BeTrue();

        (await context.Loans.FirstOrDefaultAsync(l => l.Id == loan.Id)).Should().BeNull();
        (await context.Receipts.FirstOrDefaultAsync(r => r.Id == receipt.Id)).Should().BeNull();

        var rawReceipt = await context.Receipts.IgnoreQueryFilters().FirstAsync(r => r.Id == receipt.Id);
        rawReceipt.IsDeleted.Should().BeTrue();

        var rawReceiptVoucher = await context.Vouchers.IgnoreQueryFilters()
            .FirstAsync(v => v.ReferenceType == "Receipt" && v.ReferenceId == receipt.Id);
        rawReceiptVoucher.IsDeleted.Should().BeTrue();
        rawReceiptVoucher.IsCancelled.Should().BeTrue();

        var dayBookAfter = await reportService.GetDayBookAsync(today, today);
        dayBookAfter.ClosingCash.Should().Be(100000m);
        dayBookAfter.TotalReceipts.Should().Be(0m);
        dayBookAfter.TotalPayments.Should().Be(0m);
    }

    [Fact]
    public async Task DeleteLoanAsync_OnClosedDay_ShouldThrowInvalidOperation()
    {
        using var context = CreateInMemoryContext();
        var (customer, scheme, jewelType) = await SeedLoanPrereqsAsync(context);
        var permissionService = new PermissionService();
        var masterService = new MasterDataService(context);
        var loanService = new LoanService(context, masterService, permissionService);

        var today = DateOnly.FromDateTime(DateTime.Today);
        var ownerId = Guid.NewGuid();
        var loan = await loanService.IssueNewLoanAsync(new CreateLoanDto(
            customer.Id, scheme.Id, today, 12000m,
            new List<CreateLoanItemDto> { new(jewelType.Id, "Stud", 1, 5m, 0m, 5m, 91.6m, 6500m, 32500m) },
            "Test Nominee", null, null, null, null, ownerId, UserRole.Owner));

        context.DayCloses.Add(new DayClose
        {
            CloseDate = today,
            Status = DayCloseStatus.Closed,
            OpeningCash = 100000m,
            ClosingCash = 88000m
        });
        await context.SaveChangesAsync();

        var act = () => loanService.DeleteLoanAsync(new DeleteLoanDto(loan.Id, "mistake", ownerId, UserRole.Owner));
        await act.Should().ThrowAsync<InvalidOperationException>();
    }
}
