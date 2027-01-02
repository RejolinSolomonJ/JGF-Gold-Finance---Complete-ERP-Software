using System.Text;
using JGF.Application.Loans;
using JGF.Application.Notices;
using JGF.Application.Security;
using JGF.Application.Services;
using JGF.Domain.Common;
using JGF.Domain.Entities;
using JGF.Domain.Enums;
using JGF.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace JGF.Infrastructure.Services;

public class OverdueNoticeService : DbServiceBase, IOverdueNoticeService
{
    private readonly IInterestCalculator _calculator;
    private readonly INumberSeriesService _numberSeries;
    private readonly IPermissionService _permissionService;

    [ActivatorUtilitiesConstructor]
    public OverdueNoticeService(
        IDbContextFactory<JgfDbContext> contextFactory,
        IInterestCalculator calculator,
        INumberSeriesService numberSeries,
        IPermissionService permissionService)
        : base(contextFactory)
    {
        _calculator = calculator;
        _numberSeries = numberSeries;
        _permissionService = permissionService;
    }

    internal OverdueNoticeService(
        JgfDbContext context,
        IInterestCalculator calculator,
        INumberSeriesService numberSeries,
        IPermissionService permissionService)
        : base(context)
    {
        _calculator = calculator;
        _numberSeries = numberSeries;
        _permissionService = permissionService;
    }

    public async Task<List<OverdueLoanSummaryDto>> GetOverdueLoansAsync(CancellationToken ct = default)
    {
        await using var scope = await GetContextAsync(ct);
        var context = scope.Context;

        var today = DateOnly.FromDateTime(DateTime.Today);

        // Fetch latest gold rate
        var todayGoldRate = await context.GoldRates
            .AsNoTracking()
            .OrderByDescending(g => g.Date)
            .FirstOrDefaultAsync(ct);
        var currentRate22K = todayGoldRate?.Rate22K ?? 5500.00m;

        var activeLoans = await context.Loans
            .AsNoTracking()
            .Include(l => l.Customer)
            .Include(l => l.Scheme).ThenInclude(s => s.Slabs)
            .Include(l => l.Items)
            .Include(l => l.Receipts)
            .Include(l => l.Notices)
            .Where(l => l.Status == LoanStatus.Active || l.Status == LoanStatus.PartiallyPaid)
            .AsSplitQuery()
            .ToListAsync(ct);

        var list = new List<OverdueLoanSummaryDto>(activeLoans.Count);

        foreach (var loan in activeLoans)
        {
            var refDate = loan.LastInterestPaidDate ?? loan.PledgeDate;
            var elapsedDays = today.DayNumber - loan.PledgeDate.DayNumber;
            var elapsedMonths = (int)Math.Floor(elapsedDays / 30.0);
            var interestPaid = loan.Receipts.Where(r => !r.IsDeleted).Sum(r => r.InterestAmount + r.PenalInterestAmount);

            var calc = loan.Scheme != null
                ? _calculator.CalculateInterest(
                    loan.Scheme,
                    loan.LoanAmount,
                    loan.PledgeDate,
                    today,
                    loan.LastInterestPaidDate,
                    roundUpToNextMonth: false)
                : _calculator.CalculateInterest(
                    loan.LoanAmount,
                    1.50m,
                    0.50m,
                    loan.PledgeDate,
                    today,
                    loan.LastInterestPaidDate,
                    12,
                    7,
                    30,
                    roundUpToNextMonth: false);
            calc = StandardInterestCalculator.AdjustForPriorPaidInterest(calc, loan.LastInterestPaidDate, interestPaid);

            // Re-value gold at current daily market rate
            var currentGoldVal = loan.NetWeight * currentRate22K;
            var totalOutstanding = loan.LoanAmount + calc.TotalInterest;
            var currentLtv = currentGoldVal > 0 ? Math.Round((totalOutstanding / currentGoldVal) * 100m, 2) : 100m;

            var bucket = OverdueBucket.Normal;
            if (elapsedMonths >= 12 || today > loan.MaturityDate)
            {
                bucket = OverdueBucket.TwelveMonthMatured;
            }
            else if (elapsedMonths >= 6)
            {
                bucket = OverdueBucket.SixMonthReminder;
            }

            if (currentLtv >= 90m)
            {
                bucket = OverdueBucket.OverdueCritical;
            }

            var noticesSent = loan.Notices.Count;
            var lastNoticeDate = loan.Notices.OrderByDescending(n => n.NoticeDate).FirstOrDefault()?.NoticeDate;

            // Legally eligible for auction if:
            // 1. Matured (12+ months or past maturity date)
            // 2. Final/Auction Notice was served at least 15 days ago
            var hasServedAuctionNotice = loan.Notices.Any(n => 
                (n.NoticeType == NoticeType.AuctionNotice || n.NoticeType == NoticeType.FinalNotice) &&
                n.NoticeDate.AddDays(15) <= today);

            var isAuctionEligible = (bucket == OverdueBucket.TwelveMonthMatured || bucket == OverdueBucket.OverdueCritical) 
                                    && hasServedAuctionNotice;

            list.Add(new OverdueLoanSummaryDto(
                loan.Id,
                loan.LoanNumber,
                loan.Customer?.FullName ?? "-",
                loan.Customer?.MobileNumber ?? "-",
                loan.PledgeDate,
                loan.LastInterestPaidDate,
                elapsedMonths,
                loan.LoanAmount,
                calc.TotalInterest,
                totalOutstanding,
                currentGoldVal,
                currentLtv,
                bucket,
                noticesSent,
                lastNoticeDate,
                isAuctionEligible
            ));
        }

        return list.OrderByDescending(x => x.TotalOutstanding).ToList();
    }

    public async Task<List<Notice>> GetNoticesForLoanAsync(Guid loanId, CancellationToken ct = default)
    {
        await using var scope = await GetContextAsync(ct);
        return await scope.Context.Notices
            .AsNoTracking()
            .Where(n => n.LoanId == loanId)
            .OrderByDescending(n => n.NoticeDate)
            .ToListAsync(ct);
    }

    public async Task<List<Notice>> IssueNoticeBatchAsync(CreateNoticeBatchDto dto, CancellationToken ct = default)
    {
        _permissionService.EnsurePermission(dto.UserRole, Permission.CreateLoan);

        await using var scope = await GetContextAsync(ct);
        var context = scope.Context;

        var notices = new List<Notice>();
        foreach (var loanId in dto.LoanIds)
        {
            var content = await GenerateNoticeInternalAsync(context, loanId, dto.NoticeType, dto.NoticeDate, dto.DueDate, inTamil: true, ct);

            var notice = new Notice
            {
                LoanId = loanId,
                NoticeType = dto.NoticeType,
                NoticeDate = dto.NoticeDate,
                DueDate = dto.DueDate,
                Content = content,
                IsSent = true,
                SentAtUtc = DateTime.UtcNow,
                DeliveryMode = dto.DeliveryMode,
                Remarks = dto.Remarks ?? "Batch notice generated"
            };

            notices.Add(notice);
        }

        await context.Notices.AddRangeAsync(notices, ct);
        await context.SaveChangesAsync(ct);
        return notices;
    }

    public async Task<string> GenerateNoticeHtmlOrTextAsync(
        Guid loanId,
        NoticeType noticeType,
        DateOnly noticeDate,
        DateOnly dueDate,
        bool inTamil = true,
        CancellationToken ct = default)
    {
        await using var scope = await GetContextAsync(ct);
        return await GenerateNoticeInternalAsync(scope.Context, loanId, noticeType, noticeDate, dueDate, inTamil, ct);
    }

    private async Task<string> GenerateNoticeInternalAsync(
        JgfDbContext context,
        Guid loanId,
        NoticeType noticeType,
        DateOnly noticeDate,
        DateOnly dueDate,
        bool inTamil,
        CancellationToken ct)
    {
        var loan = await context.Loans
            .AsNoTracking()
            .Include(l => l.Customer)
            .Include(l => l.Scheme).ThenInclude(s => s.Slabs)
            .Include(l => l.Items).ThenInclude(i => i.JewelType)
            .Include(l => l.Receipts)
            .FirstOrDefaultAsync(l => l.Id == loanId, ct)
            ?? throw new ArgumentException("Loan not found.");

        var interestPaid = loan.Receipts.Where(r => !r.IsDeleted).Sum(r => r.InterestAmount + r.PenalInterestAmount);
        var calc = loan.Scheme != null
            ? _calculator.CalculateInterest(loan.Scheme, loan.LoanAmount, loan.PledgeDate, noticeDate, loan.LastInterestPaidDate)
            : _calculator.CalculateInterest(
                loan.LoanAmount,
                1.50m,
                0.50m,
                loan.PledgeDate,
                noticeDate,
                loan.LastInterestPaidDate,
                12,
                7);
        calc = StandardInterestCalculator.AdjustForPriorPaidInterest(calc, loan.LastInterestPaidDate, interestPaid);

        var sb = new StringBuilder();
        if (inTamil)
        {
            sb.AppendLine("================================================================================");
            sb.AppendLine("                      ✦ JGF JEWEL LOAN FINANCE ✦                               ");
            sb.AppendLine("                 அடகு கடன் நினைவூட்டல் மற்றும் ஏல அறிவிப்பு கடிதம்              ");
            sb.AppendLine("================================================================================");
            sb.AppendLine($"தேதி / Date      : {noticeDate:dd-MMM-yyyy}");
            sb.AppendLine($"அறிவிப்பு வகை    : {noticeType}");
            sb.AppendLine($"கடன் எண் (GL No) : {loan.LoanNumber}");
            sb.AppendLine($"வாடிக்கையாளர்    : {loan.Customer.FullName} ({loan.Customer.NameTamil})");
            sb.AppendLine($"முகவரி          : {loan.Customer.Address}, {loan.Customer.City} - {loan.Customer.Pincode}");
            sb.AppendLine($"செல்போன் எண்     : {loan.Customer.MobileNumber}");
            sb.AppendLine("--------------------------------------------------------------------------------");
            sb.AppendLine("வணக்கம்,");
            sb.AppendLine($"தாங்கள் எங்களது நிதி நிறுவனத்தில் {loan.PledgeDate:dd-MMM-yyyy} அன்று தங்களது தங்க நகைகளை");
            sb.AppendLine($"அடகு வைத்து ₹ {loan.LoanAmount:N2} கடன் பெற்றுள்ளீர்கள்.");
            sb.AppendLine();
            sb.AppendLine($"அசல் தொகை (Principal)        : ₹ {loan.LoanAmount,12:N2}");
            sb.AppendLine($"நிலுவை வட்டி (Accrued Int.)  : ₹ {calc.TotalInterest,12:N2}");
            sb.AppendLine($"மொத்த நிலுவை (Total Due)     : ₹ {calc.TotalOutstandingAmount,12:N2}");
            sb.AppendLine();
            sb.AppendLine("அடகு வைக்கப்பட்ட நகைகள் விவரம்:");
            int idx = 1;
            foreach (var item in loan.Items)
            {
                var jewelName = !string.IsNullOrWhiteSpace(item.JewelType?.NameTamil) ? item.JewelType.NameTamil : item.JewelType?.Name;
                sb.AppendLine($"  {idx++}. {jewelName} - {item.Description} (எண்ணிக்கை: {item.Quantity}, நிகர எடை: {item.NetWeight:F3}g)");
            }
            sb.AppendLine("--------------------------------------------------------------------------------");
            sb.AppendLine($"மேற்படி கடன் தவணை முடிவடைந்துவிட்டதால், வரும் {dueDate:dd-MMM-yyyy} தேதிக்குள் அசலையும் வட்டியையும்");
            sb.AppendLine("செலுத்தி நகைகளை மீட்டுக்கொள்ளுமாறு கேட்டுக்கொள்கிறோம். தவறும் பட்சத்தில் சட்டப்படி");
            sb.AppendLine("தங்களது நகைகள் பொது ஏலத்தில் விடப்படும் என்பதை தெரிவித்துக்கொள்கிறோம்.");
            sb.AppendLine();
            sb.AppendLine("                                               இப்படிக்கு,");
            sb.AppendLine("                                           JGF JEWEL LOAN FINANCE");
            sb.AppendLine("================================================================================");
        }
        else
        {
            sb.AppendLine("================================================================================");
            sb.AppendLine("                      ✦ JGF JEWEL LOAN FINANCE ✦                               ");
            sb.AppendLine("                  DEMAND NOTICE & AUCTION INTIMATION                            ");
            sb.AppendLine("================================================================================");
            sb.AppendLine($"Notice Date : {noticeDate:dd-MMM-yyyy}");
            sb.AppendLine($"Notice Type : {noticeType}");
            sb.AppendLine($"Loan Number : {loan.LoanNumber}");
            sb.AppendLine($"Borrower    : {loan.Customer.FullName}");
            sb.AppendLine($"Address     : {loan.Customer.Address}, {loan.Customer.City} - {loan.Customer.Pincode}");
            sb.AppendLine("--------------------------------------------------------------------------------");
            sb.AppendLine($"This is to inform you that the gold loan availed by you on {loan.PledgeDate:dd-MMM-yyyy}");
            sb.AppendLine("has matured and is in overdue status.");
            sb.AppendLine($"Principal Balance : ₹ {loan.LoanAmount,12:N2}");
            sb.AppendLine($"Accrued Interest  : ₹ {calc.TotalInterest,12:N2}");
            sb.AppendLine($"Total Amount Due  : ₹ {calc.TotalOutstandingAmount,12:N2}");
            sb.AppendLine();
            sb.AppendLine($"Please settle the dues on or before {dueDate:dd-MMM-yyyy}, failing which the pledged");
            sb.AppendLine("gold ornaments will be auctioned in public auction under applicable laws.");
            sb.AppendLine("================================================================================");
        }

        return sb.ToString();
    }

    public async Task<Auction> ApproveAndScheduleAuctionAsync(
        Guid loanId,
        DateOnly auctionDate,
        decimal reservePrice,
        Guid ownerUserId,
        UserRole userRole,
        CancellationToken ct = default)
    {
        // Enforce Step 2: Owner approval ONLY
        if (userRole != UserRole.Owner)
        {
            throw new UnauthorizedAccessException("Auction approval is strictly restricted to the Owner.");
        }

        await using var scope = await GetContextAsync(ct);
        var context = scope.Context;

        var loan = await context.Loans
            .Include(l => l.Customer)
            .Include(l => l.Notices)
            .FirstOrDefaultAsync(l => l.Id == loanId, ct)
            ?? throw new ArgumentException("Loan not found.");

        // Enforce Step 1: Minimum notice period served
        var hasNoticeServed = loan.Notices.Any(n =>
            (n.NoticeType == NoticeType.AuctionNotice || n.NoticeType == NoticeType.FinalNotice) &&
            n.NoticeDate.AddDays(15) <= auctionDate);

        if (!hasNoticeServed)
        {
            throw new InvalidOperationException(
                $"Cannot approve auction for Loan {loan.LoanNumber}. " +
                "A mandatory Final/Auction Notice must be served at least 15 days prior to the auction date under applicable rules.");
        }

        var existing = await context.Auctions.FirstOrDefaultAsync(a => a.LoanId == loanId, ct);
        if (existing != null)
        {
            existing.AuctionDate = auctionDate;
            existing.ReservePrice = reservePrice;
            existing.Status = AuctionStatus.Scheduled;
            await context.SaveChangesAsync(ct);
            return existing;
        }

        var auction = new Auction
        {
            LoanId = loanId,
            AuctionDate = auctionDate,
            ReservePrice = reservePrice,
            Status = AuctionStatus.Scheduled,
            Notes = $"Auction approved and scheduled by Owner on {DateTime.UtcNow:dd-MMM-yyyy}"
        };

        await context.Auctions.AddAsync(auction, ct);
        await context.SaveChangesAsync(ct);
        return auction;
    }

    public async Task<AuctionSettlementResultDto> ConductAndSettleAuctionAsync(ConductAuctionDto dto, CancellationToken ct = default)
    {
        // Auction execution is restricted to Owner / Manager
        if (dto.UserRole != UserRole.Owner && dto.UserRole != UserRole.Manager)
        {
            throw new UnauthorizedAccessException("Only Owner or Manager can conduct auction settlement.");
        }

        await using var scope = await GetContextAsync(ct);
        var context = scope.Context;

        var loan = await context.Loans
            .Include(l => l.Customer)
            .Include(l => l.Scheme).ThenInclude(s => s.Slabs)
            .Include(l => l.Receipts)
            .Include(l => l.Auctions)
            .FirstOrDefaultAsync(l => l.Id == dto.LoanId, ct)
            ?? throw new ArgumentException("Loan not found.");

        var auction = loan.Auctions.FirstOrDefault(a => a.Status == AuctionStatus.Scheduled)
            ?? throw new InvalidOperationException("No scheduled auction found for this loan. Owner must approve auction first.");

        var strategy = context.Database.CreateExecutionStrategy();
        return await strategy.ExecuteAsync(async () =>
        {
            var isRelational = context.Database.IsRelational();
            await using var tx = isRelational ? await context.Database.BeginTransactionAsync(ct) : null;

        // Calculate total outstanding on auction date
        var interestPaidAuction = loan.Receipts.Where(r => !r.IsDeleted).Sum(r => r.InterestAmount + r.PenalInterestAmount);
        var calc = loan.Scheme != null
            ? _calculator.CalculateInterest(loan.Scheme, loan.LoanAmount, loan.PledgeDate, dto.AuctionDate, loan.LastInterestPaidDate)
            : _calculator.CalculateInterest(
                loan.LoanAmount,
                1.50m,
                0.50m,
                loan.PledgeDate,
                dto.AuctionDate,
                loan.LastInterestPaidDate,
                12,
                7);
        calc = StandardInterestCalculator.AdjustForPriorPaidInterest(calc, loan.LastInterestPaidDate, interestPaidAuction);

        var totalDues = loan.LoanAmount + calc.TotalInterest + dto.AuctionExpenses;
        decimal surplus = 0m;
        decimal deficit = 0m;

        if (dto.SalePrice >= totalDues)
        {
            surplus = dto.SalePrice - totalDues; // Payable to customer
        }
        else
        {
            deficit = totalDues - dto.SalePrice; // Shortfall loss
        }

        // Update auction
        auction.SalePrice = dto.SalePrice;
        auction.AuctionExpenses = dto.AuctionExpenses;
        auction.BuyerName = dto.BuyerName;
        auction.BuyerAddress = dto.BuyerAddress;
        auction.SurplusAmount = surplus;
        auction.DeficitAmount = deficit;
        auction.Status = AuctionStatus.Conducted;
        auction.Notes = dto.Remarks;

        // Close loan with status Auctioned
        loan.Status = LoanStatus.Auctioned;
        loan.ClosedDate = dto.AuctionDate;

        // Sub-ledger closure entry
        await context.LoanLedgerEntries.AddAsync(new LoanLedgerEntry
        {
            LoanId = loan.Id,
            EntryDate = dto.AuctionDate,
            EntryType = LoanLedgerEntryType.Closure,
            DebitAmount = 0m,
            CreditAmount = loan.LoanAmount,
            Balance = 0m,
            Narration = $"Auction realized: ₹{dto.SalePrice:N2}. Surplus: ₹{surplus:N2}, Shortfall: ₹{deficit:N2}"
        }, ct);

        // Accounting Vouchers:
        // Cash received: SalePrice -> Cash (1001)
        // Jewel Loan principal recovered: loan.LoanAmount -> 1002
        // Interest recovered: calc.TotalInterest -> 4001
        // Auction expenses: dto.AuctionExpenses -> 5005 (or offset)
        // Surplus: 2002 (Auction Surplus Payable - Liability)
        // Shortfall: 5006 (Auction Loss / Bad Debt Expense)
        var fy = FinancialYearHelper.GetFinancialYear(dto.AuctionDate);
        var voucherNumber = await _numberSeries.GetNextNumberAsync(NumberSeriesType.VoucherNumber, fy, null, ct);

        var headCash = await context.LedgerHeads.FirstOrDefaultAsync(l => l.Code == "1001", ct)
            ?? throw new InvalidOperationException("Cash ledger head 1001 not configured.");
        var headJewelLoan = await context.LedgerHeads.FirstOrDefaultAsync(l => l.Code == "1002", ct)
            ?? throw new InvalidOperationException("Jewel Loan Receivable ledger head 1002 not configured.");
        var headInterest = await context.LedgerHeads.FirstOrDefaultAsync(l => l.Code == "4001", ct)
            ?? throw new InvalidOperationException("Interest Income ledger head 4001 not configured.");
        var headSurplus = await context.LedgerHeads.FirstOrDefaultAsync(l => l.Code == "2002", ct);
        var headDeficit = await context.LedgerHeads.FirstOrDefaultAsync(l => l.Code == "5005", ct) ?? headCash;

        Guid? postedById = (dto.UserId != Guid.Empty && await context.Users.AsNoTracking().AnyAsync(u => u.Id == dto.UserId, ct))
            ? dto.UserId : null;

        var voucher = new Voucher
        {
            VoucherNumber = voucherNumber,
            VoucherDate = dto.AuctionDate,
            VoucherType = VoucherType.Journal,
            TotalDebit = 0m,
            TotalCredit = 0m,
            Narration = $"Auction settlement for Loan #{loan.LoanNumber} ({loan.Customer.FullName})",
            IsPosted = true,
            PostedAtUtc = DateTime.UtcNow,
            PostedByUserId = postedById,
            ReferenceType = "Auction",
            ReferenceId = auction.Id
        };

        int line = 1;
        // Dr Cash (Sale Proceeds received from Buyer)
        voucher.Lines.Add(new VoucherLine
        {
            LedgerHeadId = headCash!.Id,
            DebitAmount = dto.SalePrice,
            CreditAmount = 0m,
            Narration = $"Auction sale proceeds from {dto.BuyerName}",
            LineOrder = line++
        });

        // If Deficit: Dr Loss on Auction (5005)
        if (deficit > 0)
        {
            voucher.Lines.Add(new VoucherLine
            {
                LedgerHeadId = headDeficit!.Id,
                DebitAmount = deficit,
                CreditAmount = 0m,
                Narration = $"Auction shortfall/deficit on {loan.LoanNumber}",
                LineOrder = line++
            });
        }

        // Cr Jewel Loan Receivable (Zero out principal)
        voucher.Lines.Add(new VoucherLine
        {
            LedgerHeadId = headJewelLoan!.Id,
            DebitAmount = 0m,
            CreditAmount = loan.LoanAmount,
            Narration = $"Principal settled via auction {loan.LoanNumber}",
            LineOrder = line++
        });

        // Cr Interest Income
        if (calc.TotalInterest > 0)
        {
            voucher.Lines.Add(new VoucherLine
            {
                LedgerHeadId = headInterest!.Id,
                DebitAmount = 0m,
                CreditAmount = calc.TotalInterest,
                Narration = $"Interest recovered via auction {loan.LoanNumber}",
                LineOrder = line++
            });
        }

        // Cr Auction Charges / Expense Reimbursement
        if (dto.AuctionExpenses > 0)
        {
            var headExpenses = await context.LedgerHeads.FirstOrDefaultAsync(l => l.Code == "4003" || l.Code == "5005", ct) ?? headCash;
            voucher.Lines.Add(new VoucherLine
            {
                LedgerHeadId = headExpenses!.Id,
                DebitAmount = 0m,
                CreditAmount = dto.AuctionExpenses,
                Narration = $"Auction charges recovered on {loan.LoanNumber}",
                LineOrder = line++
            });
        }

        // If Surplus: Cr Auction Surplus Payable (2002)
        if (surplus > 0 && headSurplus != null)
        {
            voucher.Lines.Add(new VoucherLine
            {
                LedgerHeadId = headSurplus.Id,
                DebitAmount = 0m,
                CreditAmount = surplus,
                Narration = $"Auction surplus payable to customer {loan.Customer.FullName}",
                LineOrder = line++
            });
        }

        // Calculate balanced totals
        voucher.TotalDebit = voucher.Lines.Sum(l => l.DebitAmount);
        voucher.TotalCredit = voucher.Lines.Sum(l => l.CreditAmount);

        await context.Vouchers.AddAsync(voucher, ct);
        auction.VoucherId = voucher.Id;

        await context.SaveChangesAsync(ct);
        if (tx != null) await tx.CommitAsync(ct);

            return new AuctionSettlementResultDto(
                auction.Id,
                loan.LoanNumber,
                dto.SalePrice,
                totalDues,
                dto.AuctionExpenses,
                surplus,
                deficit,
                voucher.VoucherNumber
            );
        });
    }

    public async Task<List<Auction>> GetAuctionRegisterAsync(CancellationToken ct = default)
    {
        await using var scope = await GetContextAsync(ct);
        return await scope.Context.Auctions
            .AsNoTracking()
            .Include(a => a.Loan).ThenInclude(l => l.Customer)
            .Include(a => a.Loan).ThenInclude(l => l.Items)
            .OrderByDescending(a => a.AuctionDate)
            .ToListAsync(ct);
    }
}
