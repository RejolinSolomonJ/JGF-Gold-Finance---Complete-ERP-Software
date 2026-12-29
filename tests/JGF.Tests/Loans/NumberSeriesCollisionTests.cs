using FluentAssertions;
using JGF.Application.Loans;
using JGF.Domain.Common;
using JGF.Domain.Entities;
using JGF.Domain.Enums;
using JGF.Infrastructure.Persistence;
using JGF.Infrastructure.Services;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace JGF.Tests.Loans;

public class NumberSeriesCollisionTests
{
    private static JgfDbContext CreateInMemoryContext()
    {
        var options = new DbContextOptionsBuilder<JgfDbContext>()
            .UseInMemoryDatabase(databaseName: $"JgfNumSeriesTest_{Guid.NewGuid():N}")
            .Options;

        var context = new JgfDbContext(options);
        context.LedgerHeads.AddRange(
            new LedgerHead { Code = "1001", Name = "Cash on Hand", AccountGroup = LedgerHeadType.Asset, NormalBalance = "Debit", OpeningBalance = 500000m },
            new LedgerHead { Code = "1002", Name = "Jewel Loan Receivable", AccountGroup = LedgerHeadType.Asset, NormalBalance = "Debit" }
        );
        context.SaveChanges();
        return context;
    }

    [Fact]
    public async Task GetNextNumberAsync_MultipleSchemesAndStaleSeries_ShouldNeverProduceDuplicateLoanNumber()
    {
        using var context = CreateInMemoryContext();

        var customer = new Customer { Code = "C0001", Name = "Customer 1", Phone = "9486179255" };
        var scheme1 = new Scheme { Code = "GL", Name = "Gold Loan", InterestMethod = InterestMethod.Simple, InterestRatePerMonth = 1.5m, MaxLtvPercentage = 75m, IsActive = true };
        var scheme2 = new Scheme { Code = "1P", Name = "1 Paisa Scheme", InterestMethod = InterestMethod.Simple, InterestRatePerMonth = 1.0m, MaxLtvPercentage = 75m, IsActive = true };
        var jewelType = new JewelType { Code = "BG", Name = "Gold Bangle", IsActive = true };

        context.Customers.Add(customer);
        context.Schemes.AddRange(scheme1, scheme2);
        context.JewelTypes.Add(jewelType);

        // Seed existing loans (including a soft-deleted one and stale scheme-specific series with LastNumber = 0)
        var fy = FinancialYearHelper.CurrentFinancialYear;
        context.Loans.AddRange(
            new Loan { LoanNumber = $"GL/{fy}/0001", CustomerId = customer.Id, SchemeId = scheme1.Id, PledgeDate = DateOnly.FromDateTime(DateTime.Today), MaturityDate = DateOnly.FromDateTime(DateTime.Today.AddMonths(12)), LoanAmount = 10000m, IsDeleted = true },
            new Loan { LoanNumber = $"GL/{fy}/0007", CustomerId = customer.Id, SchemeId = scheme1.Id, PledgeDate = DateOnly.FromDateTime(DateTime.Today), MaturityDate = DateOnly.FromDateTime(DateTime.Today.AddMonths(12)), LoanAmount = 50000m }
        );
        context.NumberSerieses.Add(new NumberSeries
        {
            SeriesType = NumberSeriesType.LoanNumber,
            FinancialYear = fy,
            SchemeId = scheme2.Id,
            Prefix = "GL",
            LastNumber = 0,
            PadLength = 4,
            Separator = "/"
        });
        await context.SaveChangesAsync();

        var masterService = new MasterDataService(context);
        var loanService = new LoanService(context, masterService, new JGF.Application.Security.PermissionService());

        var issued = await loanService.IssueNewLoanAsync(new CreateLoanDto(
            CustomerId: customer.Id,
            SchemeId: scheme2.Id,
            PledgeDate: DateOnly.FromDateTime(DateTime.Today),
            LoanAmount: 200000m,
            Items: new List<CreateLoanItemDto> { new(jewelType.Id, "Gold Bangle", 2, 35m, 0m, 35m, 91.6m, 5500m, 176330m) },
            NomineeName: "Nominee",
            NomineeRelationship: "Spouse",
            PacketNumber: null,
            JewelPhotoPath: null,
            OwnerOverrideReason: null,
            UserId: Guid.NewGuid(),
            UserRole: UserRole.Owner));

        issued.LoanNumber.Should().Be($"GL/{fy}/0008");
    }

    [Fact]
    public async Task GetNextNumberAsync_BrandNewSchemeWithoutSeries_ShouldContinueGlobalSequence()
    {
        using var context = CreateInMemoryContext();

        var scheme1 = new Scheme { Code = "GL", Name = "Gold Loan", InterestMethod = InterestMethod.Simple, InterestRatePerMonth = 1.5m, MaxLtvPercentage = 75m, IsActive = true };
        var scheme2 = new Scheme { Code = "1P", Name = "1 Paisa Scheme", InterestMethod = InterestMethod.Simple, InterestRatePerMonth = 1.0m, MaxLtvPercentage = 75m, IsActive = true };
        context.Schemes.AddRange(scheme1, scheme2);
        await context.SaveChangesAsync();

        var masterService = new MasterDataService(context);

        var fy = FinancialYearHelper.CurrentFinancialYear;
        var n1 = await masterService.GetNextNumberAsync(NumberSeriesType.LoanNumber, fy, scheme1.Id);
        var n2 = await masterService.GetNextNumberAsync(NumberSeriesType.LoanNumber, fy, scheme2.Id);

        n1.Should().Be($"GL/{fy}/0001");
        n2.Should().Be($"GL/{fy}/0002");
    }
}
