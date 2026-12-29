using JGF.Application.Loans;
using JGF.Application.Receipts;
using JGF.Application.Security;
using JGF.Application.Services;
using JGF.Domain.Common;
using JGF.Domain.Entities;
using JGF.Domain.Enums;
using JGF.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace JGF.Infrastructure.Services;

public class LoanService : DbServiceBase, ILoanService
{
    private readonly INumberSeriesService _numberSeries;
    private readonly IPermissionService _permissionService;

    [ActivatorUtilitiesConstructor]
    public LoanService(
        IDbContextFactory<JgfDbContext> contextFactory,
        INumberSeriesService numberSeries,
        IPermissionService permissionService)
        : base(contextFactory)
    {
        _numberSeries = numberSeries;
        _permissionService = permissionService;
    }

    internal LoanService(
        JgfDbContext context,
        INumberSeriesService numberSeries,
        IPermissionService permissionService)
        : base(context)
    {
        _numberSeries = numberSeries;
        _permissionService = permissionService;
    }

    public async Task<Loan?> GetLoanByIdAsync(Guid loanId, CancellationToken ct = default)
    {
        await using var scope = await GetContextAsync(ct);
        return await scope.Context.Loans
            .AsNoTracking()
            .Include(l => l.Customer)
            .Include(l => l.Scheme).ThenInclude(s => s.Slabs)
            .Include(l => l.Items).ThenInclude(i => i.JewelType)
            .Include(l => l.Receipts)
            .Include(l => l.LedgerEntries)
            .FirstOrDefaultAsync(l => l.Id == loanId, ct);
    }

    public async Task<Loan?> FindLoanByNumberOrBarcodeAsync(string query, CancellationToken ct = default)
    {
        await using var scope = await GetContextAsync(ct);
        var q = query.Trim().ToUpper();
        return await scope.Context.Loans
            .AsNoTracking()
            .Include(l => l.Customer)
            .Include(l => l.Scheme).ThenInclude(s => s.Slabs)
            .Include(l => l.Items).ThenInclude(i => i.JewelType)
            .FirstOrDefaultAsync(l => l.LoanNumber.ToUpper() == q || (l.PacketNumber != null && l.PacketNumber.ToUpper() == q), ct);
    }

    public async Task<List<Loan>> SearchLoansAsync(string query, int take = 50, CancellationToken ct = default)
    {
        await using var scope = await GetContextAsync(ct);
        var q = query.Trim().ToLower();
        return await scope.Context.Loans
            .AsNoTracking()
            .Include(l => l.Customer)
            .Include(l => l.Scheme).ThenInclude(s => s.Slabs)
            .Include(l => l.Items).ThenInclude(i => i.JewelType)
            .Where(l => l.LoanNumber.ToLower().Contains(q) ||
                        l.Customer.Code.ToLower().Contains(q) ||
                        l.Customer.Name.ToLower().Contains(q) ||
                        l.Customer.Phone.Contains(q) ||
                        (l.PacketNumber != null && l.PacketNumber.ToLower().Contains(q)))
            .OrderByDescending(l => l.PledgeDate)
            .Take(take)
            .ToListAsync(ct);
    }

    public async Task<Loan> IssueNewLoanAsync(CreateLoanDto dto, CancellationToken ct = default)
    {
        _permissionService.EnsurePermission(dto.UserRole, Permission.CreateLoan);

        // Check back-dated rule: Back-dated entries are Owner only
        var today = DateOnly.FromDateTime(DateTime.Today);
        if (dto.PledgeDate < today && dto.UserRole != UserRole.Owner)
        {
            throw new UnauthorizedAccessException("Back-dated loan pledge is restricted to the Owner role only.");
        }

        await using var scope = await GetContextAsync(ct);
        var context = scope.Context;

        var scheme = await context.Schemes.FindAsync(new object[] { dto.SchemeId }, ct)
            ?? throw new ArgumentException("Selected scheme does not exist.");

        var customer = await context.Customers.FindAsync(new object[] { dto.CustomerId }, ct)
            ?? throw new ArgumentException("Selected customer does not exist.");

        // Calculate totals from items
        decimal totalGross = dto.Items.Sum(i => i.GrossWeight);
        decimal totalDeduction = dto.Items.Sum(i => i.DeductionWeight);
        decimal totalNet = dto.Items.Sum(i => i.NetWeight);
        decimal totalAppraisedValue = dto.Items.Sum(i => i.AppraisedValue);

        // Validate positive loan amount (manual amounts above scheme MaxLtvPercentage are allowed)
        if (dto.LoanAmount <= 0)
        {
            throw new ArgumentException("Loan amount must be greater than zero.");
        }

        var strategy = context.Database.CreateExecutionStrategy();
        return await strategy.ExecuteAsync(async () =>
        {
            var isRelational = context.Database.IsRelational();
            await using var tx = isRelational ? await context.Database.BeginTransactionAsync(ct) : null;

            // 1. Issue unique gapless loan number
            var fy = FinancialYearHelper.GetFinancialYear(dto.PledgeDate);
            var loanNumber = await _numberSeries.GetNextNumberAsync(NumberSeriesType.LoanNumber, fy, scheme.Id, ct);

            // Default packet number if empty
            var packet = string.IsNullOrWhiteSpace(dto.PacketNumber)
                ? $"PKT-{loanNumber.Replace("/", "-")}"
                : dto.PacketNumber.Trim();

            var loan = new Loan
            {
                LoanNumber = loanNumber,
                CustomerId = dto.CustomerId,
                SchemeId = dto.SchemeId,
                PledgeDate = dto.PledgeDate,
                MaturityDate = dto.PledgeDate.AddMonths(scheme.TenureMonths),
                LoanAmount = dto.LoanAmount,
                MarketValue = totalAppraisedValue,
                NetWeight = totalNet,
                GrossWeight = totalGross,
                DeductionWeight = totalDeduction,
                ApplicableGoldRate = dto.Items.FirstOrDefault()?.RatePerGram ?? 0m,
                Status = LoanStatus.Active,
                NomineeName = dto.NomineeName,
                NomineeRelationship = dto.NomineeRelationship,
                PacketNumber = packet,
                JewelPhotoPath = string.IsNullOrWhiteSpace(dto.JewelPhotoPath) ? null : dto.JewelPhotoPath.Trim(),
                OwnerLtvOverrideReason = dto.OwnerOverrideReason,
                LastInterestPaidDate = dto.PledgeDate
            };

            await context.Loans.AddAsync(loan, ct);

            // 2. Add LoanItems
            int itemIndex = 1;
            var defaultJewelType = await context.JewelTypes.FirstOrDefaultAsync(ct);
            if (defaultJewelType == null)
            {
                defaultJewelType = new JewelType { Code = "OR", Name = "Gold Ornament", Description = "Gold Ornament", IsActive = true };
                await context.JewelTypes.AddAsync(defaultJewelType, ct);
                await context.SaveChangesAsync(ct);
            }

            var validJewelTypeIds = await context.JewelTypes.Select(jt => jt.Id).ToListAsync(ct);

            foreach (var itemDto in dto.Items)
            {
                var jewelTypeId = itemDto.JewelTypeId;
                if (jewelTypeId == Guid.Empty || !validJewelTypeIds.Contains(jewelTypeId))
                {
                    jewelTypeId = defaultJewelType.Id;
                }

                var item = new LoanItem
                {
                    LoanId = loan.Id,
                    JewelTypeId = jewelTypeId,
                    Description = itemDto.Description,
                    Quantity = itemDto.Quantity,
                    GrossWeight = itemDto.GrossWeight,
                    StoneWeight = itemDto.DeductionWeight,
                    NetWeight = itemDto.NetWeight,
                    PurityPercentage = itemDto.PurityPercent,
                    AppraisedValue = itemDto.AppraisedValue,
                    MarketValue = itemDto.AppraisedValue
                };
                await context.LoanItems.AddAsync(item, ct);
                itemIndex++;
            }

            // 3. Create LoanLedgerEntry for Disbursement
            var ledgerEntry = new LoanLedgerEntry
            {
                LoanId = loan.Id,
                EntryDate = dto.PledgeDate,
                EntryType = LoanLedgerEntryType.Disbursement,
                DebitAmount = dto.LoanAmount,
                CreditAmount = 0m,
                Balance = dto.LoanAmount,
                Narration = $"Gold loan disbursement against {loan.LoanNumber} (Net: {totalNet:F3}g)"
            };
            await context.LoanLedgerEntries.AddAsync(ledgerEntry, ct);

            // 4. Double-Entry Accounting Voucher:
            // Debit: Jewel Loan Receivable (1002)
            // Credit: Cash on Hand (1001)
            var headJewelLoan = await context.LedgerHeads.FirstOrDefaultAsync(l => l.Code == "1002", ct);
            var headCash = await context.LedgerHeads.FirstOrDefaultAsync(l => l.Code == "1001", ct);

            if (headJewelLoan != null && headCash != null)
            {
                Guid? postedById = (dto.UserId != Guid.Empty && await context.Users.AsNoTracking().AnyAsync(u => u.Id == dto.UserId, ct))
                    ? dto.UserId : null;
                var voucherNumber = await _numberSeries.GetNextNumberAsync(NumberSeriesType.VoucherNumber, fy, null, ct);
                var voucher = new Voucher
                {
                    VoucherNumber = voucherNumber,
                    VoucherDate = dto.PledgeDate,
                    VoucherType = VoucherType.Payment,
                    TotalDebit = dto.LoanAmount,
                    TotalCredit = dto.LoanAmount,
                    Narration = $"Disbursement for Loan {loan.LoanNumber} to {customer.FullName}",
                    IsPosted = true,
                    PostedAtUtc = DateTime.UtcNow,
                    PostedByUserId = postedById,
                    ReferenceType = "Loan",
                    ReferenceId = loan.Id
                };

                voucher.Lines.Add(new VoucherLine
                {
                    LedgerHeadId = headJewelLoan.Id,
                    DebitAmount = dto.LoanAmount,
                    CreditAmount = 0m,
                    Narration = $"Loan disbursed {loan.LoanNumber}",
                    LineOrder = 1
                });

                voucher.Lines.Add(new VoucherLine
                {
                    LedgerHeadId = headCash.Id,
                    DebitAmount = 0m,
                    CreditAmount = dto.LoanAmount,
                    Narration = $"Cash paid for loan {loan.LoanNumber}",
                    LineOrder = 2
                });

                await context.Vouchers.AddAsync(voucher, ct);
            }

            await context.SaveChangesAsync(ct);
            if (tx != null) await tx.CommitAsync(ct);

            return loan;
        });
    }

    public async Task<Loan> TopUpLoanAsync(TopUpLoanDto dto, CancellationToken ct = default)
    {
        _permissionService.EnsurePermission(dto.UserRole, Permission.EditLoan);

        await using var scope = await GetContextAsync(ct);
        var context = scope.Context;

        var loan = await context.Loans
            .Include(l => l.Customer)
            .Include(l => l.Scheme).ThenInclude(s => s.Slabs)
            .FirstOrDefaultAsync(l => l.Id == dto.LoanId, ct)
            ?? throw new ArgumentException("Loan not found.");

        if (loan.Status != LoanStatus.Active && loan.Status != LoanStatus.PartiallyPaid)
        {
            throw new InvalidOperationException("Top-up is only allowed on active loans.");
        }

        var strategy = context.Database.CreateExecutionStrategy();
        return await strategy.ExecuteAsync(async () =>
        {
            var isRelational = context.Database.IsRelational();
            await using var tx = isRelational ? await context.Database.BeginTransactionAsync(ct) : null;

            loan.LoanAmount += dto.TopUpAmount;

            // Sub-ledger
            var lastBalance = await context.LoanLedgerEntries
                .Where(e => e.LoanId == loan.Id)
                .OrderByDescending(e => e.EntryDate).ThenByDescending(e => e.CreatedAtUtc)
                .Select(e => e.Balance)
                .FirstOrDefaultAsync(ct);

            var newBalance = lastBalance + dto.TopUpAmount;

            var ledgerEntry = new LoanLedgerEntry
            {
                LoanId = loan.Id,
                EntryDate = DateOnly.FromDateTime(DateTime.Today),
                EntryType = LoanLedgerEntryType.Disbursement,
                DebitAmount = dto.TopUpAmount,
                CreditAmount = 0m,
                Balance = newBalance,
                Narration = $"Top-up loan disbursement: ₹{dto.TopUpAmount:N2}. Reason: {dto.Reason ?? "Market appreciation"}"
            };
            await context.LoanLedgerEntries.AddAsync(ledgerEntry, ct);

            // Voucher
            var fy = FinancialYearHelper.CurrentFinancialYear;
            var headJewelLoan = await context.LedgerHeads.FirstOrDefaultAsync(l => l.Code == "1002", ct);
            var headCash = await context.LedgerHeads.FirstOrDefaultAsync(l => l.Code == "1001", ct);

            if (headJewelLoan != null && headCash != null)
            {
                Guid? postedById = (dto.UserId != Guid.Empty && await context.Users.AsNoTracking().AnyAsync(u => u.Id == dto.UserId, ct))
                    ? dto.UserId : null;
                var voucherNumber = await _numberSeries.GetNextNumberAsync(NumberSeriesType.VoucherNumber, fy, null, ct);
                var voucher = new Voucher
                {
                    VoucherNumber = voucherNumber,
                    VoucherDate = DateOnly.FromDateTime(DateTime.Today),
                    VoucherType = VoucherType.Payment,
                    TotalDebit = dto.TopUpAmount,
                    TotalCredit = dto.TopUpAmount,
                    Narration = $"Top-up on Loan {loan.LoanNumber}",
                    IsPosted = true,
                    PostedAtUtc = DateTime.UtcNow,
                    PostedByUserId = postedById,
                    ReferenceType = "LoanTopUp",
                    ReferenceId = loan.Id
                };

                voucher.Lines.Add(new VoucherLine
                {
                    LedgerHeadId = headJewelLoan.Id,
                    DebitAmount = dto.TopUpAmount,
                    CreditAmount = 0m,
                    Narration = $"Top-up {loan.LoanNumber}",
                    LineOrder = 1
                });

                voucher.Lines.Add(new VoucherLine
                {
                    LedgerHeadId = headCash.Id,
                    DebitAmount = 0m,
                    CreditAmount = dto.TopUpAmount,
                    Narration = $"Cash paid for top-up {loan.LoanNumber}",
                    LineOrder = 2
                });

                await context.Vouchers.AddAsync(voucher, ct);
            }

            await context.SaveChangesAsync(ct);
            if (tx != null) await tx.CommitAsync(ct);

            return loan;
        });
    }

    public async Task<(Receipt ClosingReceipt, Loan NewLoan)> RenewLoanAsync(RenewalDto dto, CancellationToken ct = default)
    {
        _permissionService.EnsurePermission(dto.UserRole, Permission.CreateLoan);

        await using var scope = await GetContextAsync(ct);
        var context = scope.Context;

        var oldLoan = await context.Loans
            .Include(l => l.Customer)
            .Include(l => l.Items)
            .FirstOrDefaultAsync(l => l.Id == dto.ExistingLoanId, ct)
            ?? throw new ArgumentException("Existing loan not found.");

        var strategy = context.Database.CreateExecutionStrategy();
        return await strategy.ExecuteAsync(async () =>
        {
            var isRelational = context.Database.IsRelational();
            await using var tx = isRelational ? await context.Database.BeginTransactionAsync(ct) : null;

            // 1. Create renewal voucher (required by Receipt.VoucherId FK) and renewal closure receipt
            var fy = FinancialYearHelper.GetFinancialYear(dto.RenewalDate);
            var rNumber = await _numberSeries.GetNextNumberAsync(NumberSeriesType.ReceiptNumber, fy, null, ct);
            var vNumber = await _numberSeries.GetNextNumberAsync(NumberSeriesType.VoucherNumber, fy, null, ct);
            Guid? renewalPostedById = (dto.UserId != Guid.Empty && await context.Users.AsNoTracking().AnyAsync(u => u.Id == dto.UserId, ct))
                ? dto.UserId : null;

            var headCash = await context.LedgerHeads.FirstOrDefaultAsync(l => l.Code == "1001", ct);
            var headInterest = await context.LedgerHeads.FirstOrDefaultAsync(l => l.Code == "4001", ct);
            var headJewelLoan = await context.LedgerHeads.FirstOrDefaultAsync(l => l.Code == "1002", ct);

            var renewalVoucher = new Voucher
            {
                VoucherNumber = vNumber,
                VoucherDate = dto.RenewalDate,
                VoucherType = dto.InterestPaidAmount > 0 ? VoucherType.Receipt : VoucherType.Journal,
                TotalDebit = dto.InterestPaidAmount,
                TotalCredit = dto.InterestPaidAmount,
                Narration = $"Loan renewal settlement for {oldLoan.LoanNumber}",
                IsPosted = true,
                PostedAtUtc = DateTime.UtcNow,
                PostedByUserId = renewalPostedById,
                ReferenceType = "LoanRenewal",
                ReferenceId = oldLoan.Id
            };

            if (dto.InterestPaidAmount > 0 && headCash != null && headInterest != null)
            {
                renewalVoucher.Lines.Add(new VoucherLine
                {
                    LedgerHeadId = headCash.Id,
                    DebitAmount = dto.InterestPaidAmount,
                    CreditAmount = 0m,
                    Narration = $"Renewal interest received on {oldLoan.LoanNumber}",
                    LineOrder = 1
                });
                renewalVoucher.Lines.Add(new VoucherLine
                {
                    LedgerHeadId = headInterest.Id,
                    DebitAmount = 0m,
                    CreditAmount = dto.InterestPaidAmount,
                    Narration = $"Renewal interest income {oldLoan.LoanNumber}",
                    LineOrder = 2
                });
            }
            else if (headJewelLoan != null)
            {
                renewalVoucher.Lines.Add(new VoucherLine
                {
                    LedgerHeadId = headJewelLoan.Id,
                    DebitAmount = 0m,
                    CreditAmount = 0m,
                    Narration = $"Principal rolled over on renewal of {oldLoan.LoanNumber}",
                    LineOrder = 1
                });
            }

            await context.Vouchers.AddAsync(renewalVoucher, ct);

            var closingReceipt = new Receipt
            {
                ReceiptNumber = rNumber,
                LoanId = oldLoan.Id,
                VoucherId = renewalVoucher.Id,
                ReceiptDate = dto.RenewalDate,
                ReceiptType = ReceiptType.Renewal,
                PaymentMode = PaymentMode.Cash,
                InterestAmount = dto.InterestPaidAmount,
                PrincipalAmount = 0m, // Principal carried forward
                TotalAmount = dto.InterestPaidAmount,
                InterestCalculatedFromDate = oldLoan.LastInterestPaidDate ?? oldLoan.PledgeDate,
                InterestCalculatedToDate = dto.RenewalDate,
                Notes = "Loan renewal: interest settled, principal rolled into new loan"
            };
            await context.Receipts.AddAsync(closingReceipt, ct);

            // 2. Mark old loan closed
            oldLoan.Status = LoanStatus.Closed;
            oldLoan.ClosedDate = dto.RenewalDate;
            oldLoan.ClosingReceiptId = closingReceipt.Id;

            // 3. Issue new loan under selected scheme
            var newScheme = await context.Schemes.FindAsync(new object[] { dto.NewSchemeId }, ct)
                ?? throw new ArgumentException("New scheme not found.");

            var newPrincipal = dto.AdjustedPrincipal ?? oldLoan.LoanAmount;
            var newLoanNumber = await _numberSeries.GetNextNumberAsync(NumberSeriesType.LoanNumber, fy, newScheme.Id, ct);

            var newLoan = new Loan
            {
                LoanNumber = newLoanNumber,
                CustomerId = oldLoan.CustomerId,
                SchemeId = dto.NewSchemeId,
                PledgeDate = dto.RenewalDate,
                MaturityDate = dto.RenewalDate.AddMonths(newScheme.TenureMonths),
                LoanAmount = newPrincipal,
                MarketValue = oldLoan.MarketValue,
                NetWeight = oldLoan.NetWeight,
                GrossWeight = oldLoan.GrossWeight,
                DeductionWeight = oldLoan.DeductionWeight,
                ApplicableGoldRate = oldLoan.ApplicableGoldRate,
                Status = LoanStatus.Active,
                PacketNumber = oldLoan.PacketNumber,
                RenewalLoanId = oldLoan.Id,
                LastInterestPaidDate = dto.RenewalDate,
                Notes = $"Renewed from previous loan {oldLoan.LoanNumber}"
            };
            await context.Loans.AddAsync(newLoan, ct);

            // Copy collateral items
            foreach (var oldItem in oldLoan.Items)
            {
                var newItem = new LoanItem
                {
                    LoanId = newLoan.Id,
                    JewelTypeId = oldItem.JewelTypeId,
                    Description = oldItem.Description,
                    Quantity = oldItem.Quantity,
                    GrossWeight = oldItem.GrossWeight,
                    StoneWeight = oldItem.StoneWeight,
                    NetWeight = oldItem.NetWeight,
                    PurityPercentage = oldItem.PurityPercentage,
                    AppraisedValue = oldItem.AppraisedValue,
                    MarketValue = oldItem.MarketValue
                };
                await context.LoanItems.AddAsync(newItem, ct);
            }

            // Sub-ledger entries
            await context.LoanLedgerEntries.AddAsync(new LoanLedgerEntry
            {
                LoanId = oldLoan.Id,
                EntryDate = dto.RenewalDate,
                EntryType = LoanLedgerEntryType.Closure,
                DebitAmount = 0m,
                CreditAmount = oldLoan.LoanAmount,
                Balance = 0m,
                Narration = $"Rolled over to new loan {newLoan.LoanNumber}"
            }, ct);

            await context.LoanLedgerEntries.AddAsync(new LoanLedgerEntry
            {
                LoanId = newLoan.Id,
                EntryDate = dto.RenewalDate,
                EntryType = LoanLedgerEntryType.Disbursement,
                DebitAmount = newPrincipal,
                CreditAmount = 0m,
                Balance = newPrincipal,
                Narration = $"Disbursed from renewal of {oldLoan.LoanNumber}"
            }, ct);

            await context.SaveChangesAsync(ct);
            if (tx != null) await tx.CommitAsync(ct);

            return (closingReceipt, newLoan);
        });
    }

    public async Task<List<LoanLedgerEntry>> GetLoanHistoryAsync(Guid loanId, CancellationToken ct = default)
    {
        await using var scope = await GetContextAsync(ct);
        return await scope.Context.LoanLedgerEntries
            .AsNoTracking()
            .Where(e => e.LoanId == loanId)
            .OrderBy(e => e.EntryDate).ThenBy(e => e.CreatedAtUtc)
            .ToListAsync(ct);
    }

    public async Task<bool> DeleteLoanAsync(DeleteLoanDto dto, CancellationToken ct = default)
    {
        _permissionService.EnsurePermission(dto.UserRole, Permission.DeleteLoan);

        await using var scope = await GetContextAsync(ct);
        var context = scope.Context;

        var loan = await context.Loans
            .Include(l => l.Items)
            .Include(l => l.LedgerEntries)
            .Include(l => l.Receipts)
            .Include(l => l.Notices)
            .FirstOrDefaultAsync(l => l.Id == dto.LoanId, ct);

        if (loan == null) return false;

        if (await context.BankPledgeLoans.AnyAsync(b => b.LoanId == loan.Id && !b.IsReleased && !b.IsDeleted, ct))
        {
            throw new InvalidOperationException(
                $"Cannot delete loan '{loan.LoanNumber}' because its jewels are currently pledged to a Bank/NBFC. Release it from Bank Re-Pledge first.");
        }

        if (await context.Auctions.AnyAsync(a => a.LoanId == loan.Id && !a.IsDeleted, ct))
        {
            throw new InvalidOperationException(
                $"Cannot delete loan '{loan.LoanNumber}' because it has auction records.");
        }

        if (loan.RenewalLoanId.HasValue || await context.Loans.AnyAsync(l => l.RenewalLoanId == loan.Id && !l.IsDeleted, ct))
        {
            throw new InvalidOperationException(
                $"Cannot delete loan '{loan.LoanNumber}' because it is part of a loan renewal chain.");
        }

        if (await context.DayCloses.AnyAsync(d => d.CloseDate == loan.PledgeDate && d.Status == DayCloseStatus.Closed && !d.IsDeleted, ct))
        {
            throw new InvalidOperationException(
                $"Cannot delete loan '{loan.LoanNumber}' because Day Book for {loan.PledgeDate:dd-MM-yyyy} is already closed. Reopen the day first or close the loan via Receipts.");
        }

        var activeReceipts = loan.Receipts.Where(r => !r.IsDeleted).ToList();
        var activeReceiptIds = activeReceipts.Select(r => r.Id).ToList();
        var activeReceiptVoucherIds = activeReceipts.Where(r => r.VoucherId != Guid.Empty).Select(r => r.VoucherId).Distinct().ToList();

        var reason = string.IsNullOrWhiteSpace(dto.Reason) ? "Entered by mistake" : dto.Reason.Trim();
        var utcNow = DateTime.UtcNow;

        var strategy = context.Database.CreateExecutionStrategy();
        return await strategy.ExecuteAsync(async () =>
        {
            var isRelational = context.Database.IsRelational();
            await using var tx = isRelational ? await context.Database.BeginTransactionAsync(ct) : null;

            // Cancel and soft-delete disbursement, top-up, and receipt vouchers linked to this loan
            var loanVouchers = await context.Vouchers
                .Include(v => v.Lines)
                .Where(v => !v.IsDeleted &&
                            (v.ReferenceType == "Loan" || v.ReferenceType == "LoanTopUp") &&
                            v.ReferenceId == loan.Id)
                .ToListAsync(ct);

            var vouchersById = loanVouchers.ToDictionary(v => v.Id);

            if (activeReceiptIds.Count > 0 || activeReceiptVoucherIds.Count > 0)
            {
                var receiptVouchersByRef = activeReceiptIds.Count > 0
                    ? await context.Vouchers
                        .Include(v => v.Lines)
                        .Where(v => !v.IsDeleted &&
                                    v.ReferenceType == "Receipt" &&
                                    v.ReferenceId != null &&
                                    activeReceiptIds.Contains(v.ReferenceId.Value))
                        .ToListAsync(ct)
                    : new List<Voucher>();

                foreach (var rv in receiptVouchersByRef) vouchersById[rv.Id] = rv;

                if (activeReceiptVoucherIds.Count > 0)
                {
                    var receiptVouchersById = await context.Vouchers
                        .Include(v => v.Lines)
                        .Where(v => !v.IsDeleted && activeReceiptVoucherIds.Contains(v.Id))
                        .ToListAsync(ct);

                    foreach (var rv in receiptVouchersById) vouchersById[rv.Id] = rv;
                }
            }

            var vouchers = vouchersById.Values.ToList();

            foreach (var voucher in vouchers)
            {
                if (await context.DayCloses.AnyAsync(d => d.CloseDate == voucher.VoucherDate && d.Status == DayCloseStatus.Closed && !d.IsDeleted, ct))
                {
                    throw new InvalidOperationException(
                        $"Cannot delete loan '{loan.LoanNumber}' because voucher {voucher.VoucherNumber} ({voucher.VoucherDate:dd-MM-yyyy}) falls in a closed Day Book.");
                }

                voucher.IsCancelled = true;
                voucher.CancelledAtUtc = utcNow;
                voucher.CancellationReason = $"Loan {loan.LoanNumber} deleted: {reason}";
                voucher.IsPosted = false;

                MarkSoftDeleted(voucher.Lines, utcNow);
                MarkSoftDeleted(voucher, utcNow);
            }

            MarkSoftDeleted(activeReceipts, utcNow);
            MarkSoftDeleted(loan.Notices, utcNow);
            MarkSoftDeleted(loan.LedgerEntries, utcNow);
            MarkSoftDeleted(loan.Items, utcNow);
            loan.ClosingReceiptId = null;
            MarkSoftDeleted(loan, utcNow);

            var rawAuditUser = string.IsNullOrWhiteSpace(dto.UserName) ? dto.UserId.ToString() : dto.UserName.Trim();
            var safeAuditUser = rawAuditUser.Length > 50 ? rawAuditUser[..50] : rawAuditUser;
            Guid? auditUserId = (dto.UserId != Guid.Empty && await context.Users.AsNoTracking().AnyAsync(u => u.Id == dto.UserId, ct))
                ? dto.UserId : null;

            await context.AuditLogs.AddAsync(new AuditLog
            {
                TableName = "Loans",
                RecordId = loan.Id,
                Action = AuditAction.Delete,
                Timestamp = utcNow,
                UserId = auditUserId,
                UserName = safeAuditUser,
                OldValues = System.Text.Json.JsonSerializer.Serialize(new
                {
                    loan.LoanNumber,
                    Amount = loan.LoanAmount,
                    loan.CustomerId,
                    PledgeDate = loan.PledgeDate.ToString("yyyy-MM-dd"),
                    loan.NetWeight,
                    ReceiptsDeleted = activeReceipts.Count
                }),
                NewValues = System.Text.Json.JsonSerializer.Serialize(new
                {
                    IsDeleted = true,
                    Reason = reason
                }),
                AffectedColumns = "IsDeleted,DeletedAtUtc"
            }, ct);

            await context.SaveChangesAsync(ct);
            if (tx != null) await tx.CommitAsync(ct);

            return true;
        });
    }

    private static void MarkSoftDeleted(Domain.Common.ISoftDeletable entity, DateTime utcNow)
    {
        entity.IsDeleted = true;
        entity.DeletedAtUtc = utcNow;
    }

    private static void MarkSoftDeleted(IEnumerable<Domain.Common.ISoftDeletable> entities, DateTime utcNow)
    {
        foreach (var entity in entities)
        {
            entity.IsDeleted = true;
            entity.DeletedAtUtc = utcNow;
        }
    }
}
