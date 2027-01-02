using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using JGF.Application.Loans;
using JGF.Application.Receipts;
using JGF.Application.Security;
using JGF.Application.Services;
using JGF.Desktop.Common;
using JGF.Domain.Entities;
using JGF.Domain.Enums;
using JGF.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.Win32;
using Serilog;

namespace JGF.Desktop.Views.Controls;

public class LoanDirectoryItemViewModel
{
    public Guid LoanId { get; set; }
    public string LoanNumber { get; set; } = string.Empty;
    public string CustomerDisplayName { get; set; } = string.Empty;
    public string CustomerMobile { get; set; } = string.Empty;
    public DateOnly PledgeDate { get; set; }
    public DateOnly MaturityDate { get; set; }
    public string SchemeInfo { get; set; } = string.Empty;
    public string JewelDetails { get; set; } = string.Empty;
    public decimal DisbursedAmount { get; set; }
    public decimal PrincipalPaid { get; set; }
    public decimal RemainingPrincipal { get; set; }
    public decimal MonthlyInterest { get; set; }
    public decimal AccruedInterest { get; set; }
    public decimal PayToCloseNow { get; set; }
    public LoanStatus Status { get; set; }
    public string StatusText { get; set; } = string.Empty;
    public Brush BadgeBackground { get; set; } = Brushes.LightGray;
    public Brush BadgeForeground { get; set; } = Brushes.Black;
    public string ClosedOrLastPaidText { get; set; } = string.Empty;
    public string PacketNumber { get; set; } = string.Empty;
    public bool IsClosed { get; set; }
    public bool IsOpen { get; set; }
}

public partial class LoanDirectoryControl : UserControl
{
    private readonly IDbContextFactory<JgfDbContext> _contextFactory;
    private readonly ILoanService _loanService;
    private readonly IReceiptService _receiptService;
    private readonly ISchemeService _schemeService;
    private readonly IInterestCalculator _interestCalculator;
    private readonly IPasswordHasher _passwordHasher;
    private readonly User? _currentUser;

    private static SolidColorBrush CreateFrozenBrush(byte r, byte g, byte b)
    {
        var brush = new SolidColorBrush(Color.FromRgb(r, g, b));
        brush.Freeze();
        return brush;
    }

    private static readonly SolidColorBrush ClosedBgBrush = CreateFrozenBrush(220, 252, 231);
    private static readonly SolidColorBrush ClosedFgBrush = CreateFrozenBrush(22, 101, 52);
    private static readonly SolidColorBrush OverdueBgBrush = CreateFrozenBrush(254, 226, 226);
    private static readonly SolidColorBrush OverdueFgBrush = CreateFrozenBrush(153, 27, 27);
    private static readonly SolidColorBrush PartPaidBgBrush = CreateFrozenBrush(254, 243, 199);
    private static readonly SolidColorBrush PartPaidFgBrush = CreateFrozenBrush(180, 83, 9);
    private static readonly SolidColorBrush AuctionBgBrush = CreateFrozenBrush(241, 245, 249);
    private static readonly SolidColorBrush AuctionFgBrush = CreateFrozenBrush(71, 85, 105);
    private static readonly SolidColorBrush ActiveBgBrush = CreateFrozenBrush(239, 246, 255);
    private static readonly SolidColorBrush ActiveFgBrush = CreateFrozenBrush(30, 64, 175);

    private bool _isInitialized = false;
    private bool _isSuppressingFilterEvents = false;
    private readonly Debouncer _searchDebouncer = new(350);
    private System.Threading.CancellationTokenSource? _loadCts;
    private List<LoanDirectoryItemViewModel> _allItems = new();
    private List<Scheme> _schemes = new();
    private Dictionary<Guid, Scheme> _schemesById = new();

    public LoanDirectoryControl(
        IDbContextFactory<JgfDbContext> contextFactory,
        ILoanService loanService,
        IReceiptService receiptService,
        ISchemeService schemeService,
        IInterestCalculator interestCalculator,
        User? currentUser = null,
        IPasswordHasher? passwordHasher = null)
    {
        InitializeComponent();
        _contextFactory = contextFactory;
        _loanService = loanService;
        _receiptService = receiptService;
        _schemeService = schemeService;
        _interestCalculator = interestCalculator;
        _currentUser = currentUser;
        _passwordHasher = passwordHasher ?? new BCryptPasswordHasher();

        Loaded += async (s, e) => await InitializeAsync();
    }

    private async Task InitializeAsync()
    {
        if (_isInitialized) return;

        try
        {
            await LoadSchemesAsync();
            await LoadLoanDirectoryAsync();
            _isInitialized = true;
        }
        catch (Exception ex)
        {
            Log.Error(ex, "Failed to initialize Loan Directory Control.");
            MessageBox.Show($"Failed to load loan directory: {ex.Message}", "Error", MessageBoxButton.OK, MessageBoxImage.Error);
        }
    }

    private async Task LoadSchemesAsync()
    {
        try
        {
            _schemes = await _schemeService.GetAllSchemesAsync();
            _schemesById = _schemes.ToDictionary(s => s.Id);
            CmbSchemeFilter.Items.Clear();
            CmbSchemeFilter.Items.Add(new ComboBoxItem { Content = "All Schemes (அனைத்தும்)", Tag = null });

            foreach (var s in _schemes)
            {
                CmbSchemeFilter.Items.Add(new ComboBoxItem
                {
                    Content = $"{s.Name} ({s.InterestRatePerMonth:F2}%)",
                    Tag = s.Id
                });
            }
            CmbSchemeFilter.SelectedIndex = 0;
        }
        catch (Exception ex)
        {
            Log.Error(ex, "Failed to load schemes for filter.");
        }
    }

    public async Task LoadLoanDirectoryAsync()
    {
        _loadCts?.Cancel();
        _loadCts?.Dispose();
        _loadCts = new System.Threading.CancellationTokenSource();
        var ct = _loadCts.Token;

        try
        {
            await using var context = await _contextFactory.CreateDbContextAsync(ct);
            var today = DateOnly.FromDateTime(DateTime.Today);

            var query = context.Loans
                .AsNoTracking()
                .Where(l => !l.IsDeleted);

            // 1. Text Search Filter
            var search = TxtSearchQuery.Text.Trim().ToLower();
            if (!string.IsNullOrWhiteSpace(search))
            {
                query = query.Where(l =>
                    l.LoanNumber.ToLower().Contains(search) ||
                    l.Customer.Name.ToLower().Contains(search) ||
                    l.Customer.Phone.Contains(search) ||
                    l.Customer.Code.ToLower().Contains(search) ||
                    (l.PacketNumber != null && l.PacketNumber.ToLower().Contains(search)));
            }

            // 2. Scheme Filter
            if (CmbSchemeFilter.SelectedItem is ComboBoxItem schemeItem && schemeItem.Tag is Guid schemeId)
            {
                query = query.Where(l => l.SchemeId == schemeId);
            }

            // 3. Date Range Filter
            if (DpFromDate.SelectedDate.HasValue)
            {
                var fromDate = DateOnly.FromDateTime(DpFromDate.SelectedDate.Value);
                query = query.Where(l => l.PledgeDate >= fromDate);
            }
            if (DpToDate.SelectedDate.HasValue)
            {
                var toDate = DateOnly.FromDateTime(DpToDate.SelectedDate.Value);
                query = query.Where(l => l.PledgeDate <= toDate);
            }

            // 4. Status Filter
            var statusIndex = CmbStatusFilter.SelectedIndex;
            switch (statusIndex)
            {
                case 1: // Active Only
                    query = query.Where(l => l.Status == LoanStatus.Active);
                    break;
                case 2: // Partially Paid
                    query = query.Where(l => l.Status == LoanStatus.PartiallyPaid);
                    break;
                case 3: // Completely Closed
                    query = query.Where(l => l.Status == LoanStatus.Closed);
                    break;
                case 4: // Overdue
                    query = query.Where(l => (l.Status == LoanStatus.Active || l.Status == LoanStatus.PartiallyPaid) && l.MaturityDate < today);
                    break;
                case 5: // Auctioned
                    query = query.Where(l => l.Status == LoanStatus.Auctioned);
                    break;
            }

            // Project directly in SQL & cap screen rows at 500 to keep 10,000+ loan DBs instantaneous
            var loans = await query
                .OrderByDescending(l => l.PledgeDate)
                .ThenByDescending(l => l.LoanNumber)
                .Take(500)
                .Select(l => new
                {
                    l.Id,
                    l.LoanNumber,
                    CustomerName = l.Customer.Name,
                    CustomerCode = l.Customer.Code,
                    CustomerPhone = l.Customer.Phone,
                    l.PledgeDate,
                    l.MaturityDate,
                    l.ClosedDate,
                    l.LastInterestPaidDate,
                    l.SchemeId,
                    SchemeName = l.Scheme != null ? l.Scheme.Name : string.Empty,
                    SchemeRate = l.Scheme != null ? l.Scheme.InterestRatePerMonth : 1.5m,
                    PenalRate = l.Scheme != null ? l.Scheme.PenalInterestRatePerMonth : 0.5m,
                    MaxTenureMonths = l.Scheme != null ? l.Scheme.MaxTenureMonths : 12,
                    GraceDaysAfterExpiry = l.Scheme != null ? l.Scheme.GraceDaysAfterExpiry : 7,
                    MinimumInterestDays = l.Scheme != null ? l.Scheme.MinimumInterestDays : 30,
                    l.NetWeight,
                    l.LoanAmount,
                    l.Status,
                    l.PacketNumber,
                    PrincipalPaid = l.Receipts.Where(r => !r.IsDeleted).Sum(r => (decimal?)r.PrincipalAmount) ?? 0m,
                    InterestPaid = l.Receipts.Where(r => !r.IsDeleted).Sum(r => (decimal?)(r.InterestAmount + r.PenalInterestAmount)) ?? 0m,
                    Items = l.Items.Select(i => new
                    {
                        JewelName = i.JewelType != null ? i.JewelType.Name : "Item",
                        i.Quantity,
                        i.NetWeight
                    }).ToList()
                })
                .AsSplitQuery()
                .ToListAsync(ct);

            // Transform into ViewModels using pre-frozen brushes
            var viewModels = new List<LoanDirectoryItemViewModel>(loans.Count);
            foreach (var loan in loans)
            {
                var remainingPrincipal = loan.Status == LoanStatus.Closed
                    ? 0m
                    : Math.Max(0m, loan.LoanAmount - loan.PrincipalPaid);

                var isOverdue = (loan.Status == LoanStatus.Active || loan.Status == LoanStatus.PartiallyPaid) && loan.MaturityDate < today;

                string statusText;
                Brush bgBrush;
                Brush fgBrush;

                if (loan.Status == LoanStatus.Closed)
                {
                    statusText = "Closed (அடைப்பு)";
                    bgBrush = ClosedBgBrush;
                    fgBrush = ClosedFgBrush;
                }
                else if (isOverdue)
                {
                    statusText = "Overdue (தவணை தவறியவை)";
                    bgBrush = OverdueBgBrush;
                    fgBrush = OverdueFgBrush;
                }
                else if (loan.Status == LoanStatus.PartiallyPaid)
                {
                    statusText = "Partially Paid (பகுதி)";
                    bgBrush = PartPaidBgBrush;
                    fgBrush = PartPaidFgBrush;
                }
                else if (loan.Status == LoanStatus.Auctioned)
                {
                    statusText = "Auctioned (ஏலம்)";
                    bgBrush = AuctionBgBrush;
                    fgBrush = AuctionFgBrush;
                }
                else
                {
                    statusText = "Active (நடப்பு)";
                    bgBrush = ActiveBgBrush;
                    fgBrush = ActiveFgBrush;
                }

                var jewelDesc = loan.Items.Count > 0
                    ? string.Join(", ", loan.Items.Select(i => $"{i.JewelName} ({i.Quantity} pcs, {i.NetWeight:F3}g)"))
                    : $"{loan.NetWeight:F3}g Gold";

                string closedOrLastPaid;
                if (loan.Status == LoanStatus.Closed)
                {
                    closedOrLastPaid = loan.ClosedDate.HasValue
                        ? $"Closed: {loan.ClosedDate.Value:dd-MMM-yy}"
                        : "Closed";
                }
                else if (loan.LastInterestPaidDate.HasValue)
                {
                    closedOrLastPaid = $"Paid: {loan.LastInterestPaidDate.Value:dd-MMM-yy}";
                }
                else
                {
                    closedOrLastPaid = "None";
                }

                var effectiveRate = _schemesById.TryGetValue(loan.SchemeId, out var fullScheme)
                    ? StandardInterestCalculator.GetEffectiveMonthlyRate(fullScheme, remainingPrincipal > 0 ? remainingPrincipal : loan.LoanAmount)
                    : loan.SchemeRate;

                decimal monthlyInterest = 0m;
                decimal accruedInterest = 0m;
                decimal payToClose = 0m;

                if (loan.Status == LoanStatus.Active || loan.Status == LoanStatus.PartiallyPaid)
                {
                    monthlyInterest = Math.Round(remainingPrincipal * (effectiveRate / 100m), 2, MidpointRounding.AwayFromZero);

                    var calc = fullScheme != null
                        ? _interestCalculator.CalculateInterest(
                            fullScheme,
                            remainingPrincipal,
                            loan.PledgeDate,
                            today,
                            loan.LastInterestPaidDate,
                            false)
                        : _interestCalculator.CalculateInterest(
                            remainingPrincipal,
                            loan.SchemeRate,
                            loan.PenalRate,
                            loan.PledgeDate,
                            today,
                            loan.LastInterestPaidDate,
                            loan.MaxTenureMonths,
                            loan.GraceDaysAfterExpiry,
                            loan.MinimumInterestDays,
                            false);

                    calc = StandardInterestCalculator.AdjustForPriorPaidInterest(calc, loan.LastInterestPaidDate, loan.InterestPaid);
                    accruedInterest = calc.TotalInterest;
                    payToClose = remainingPrincipal + accruedInterest;
                }

                viewModels.Add(new LoanDirectoryItemViewModel
                {
                    LoanId = loan.Id,
                    LoanNumber = loan.LoanNumber,
                    CustomerDisplayName = $"{loan.CustomerName} ({loan.CustomerCode})",
                    CustomerMobile = loan.CustomerPhone,
                    PledgeDate = loan.PledgeDate,
                    MaturityDate = loan.MaturityDate,
                    SchemeInfo = $"{loan.SchemeName} ({effectiveRate:F2}%)",
                    JewelDetails = jewelDesc,
                    DisbursedAmount = loan.LoanAmount,
                    PrincipalPaid = loan.PrincipalPaid,
                    RemainingPrincipal = remainingPrincipal,
                    MonthlyInterest = monthlyInterest,
                    AccruedInterest = accruedInterest,
                    PayToCloseNow = payToClose,
                    Status = loan.Status,
                    StatusText = statusText,
                    BadgeBackground = bgBrush,
                    BadgeForeground = fgBrush,
                    ClosedOrLastPaidText = closedOrLastPaid,
                    PacketNumber = loan.PacketNumber ?? "-",
                    IsClosed = loan.Status == LoanStatus.Closed,
                    IsOpen = loan.Status == LoanStatus.Active || loan.Status == LoanStatus.PartiallyPaid
                });
            }

            _allItems = viewModels;
            GridLoans.ItemsSource = _allItems;

            // 5. Update KPI Stat Cards via projected scalar query (zero full entity/receipt hydration)
            var kpiRows = await context.Loans
                .AsNoTracking()
                .Where(l => !l.IsDeleted)
                .Select(l => new
                {
                    l.Status,
                    l.MaturityDate,
                    l.LoanAmount,
                    PrincipalPaid = l.Receipts.Where(r => !r.IsDeleted).Sum(r => (decimal?)r.PrincipalAmount) ?? 0m
                })
                .ToListAsync(ct);

            var totalLoansCount = kpiRows.Count;
            var totalDisbursedSum = kpiRows.Sum(l => l.LoanAmount);

            int activeCount = 0, partPaidCount = 0, closedCount = 0, overdueCount = 0;
            decimal activeBalSum = 0m, partPaidBalSum = 0m, partPrincipalPaidSum = 0m, closedDisbursedSum = 0m, overdueBalSum = 0m;

            foreach (var r in kpiRows)
            {
                var bal = Math.Max(0m, r.LoanAmount - r.PrincipalPaid);
                if (r.Status == LoanStatus.Active)
                {
                    activeCount++;
                    activeBalSum += bal;
                }
                else if (r.Status == LoanStatus.PartiallyPaid)
                {
                    partPaidCount++;
                    partPrincipalPaidSum += r.PrincipalPaid;
                    partPaidBalSum += bal;
                }
                else if (r.Status == LoanStatus.Closed)
                {
                    closedCount++;
                    closedDisbursedSum += r.LoanAmount;
                }

                if ((r.Status == LoanStatus.Active || r.Status == LoanStatus.PartiallyPaid) && r.MaturityDate < today)
                {
                    overdueCount++;
                    overdueBalSum += bal;
                }
            }

            // Update UI Cards
            TxtKpiTotalCount.Text = $"{totalLoansCount} Loans";
            TxtKpiTotalAmount.Text = ValidationHelper.FormatCurrency(totalDisbursedSum);

            TxtKpiActiveCount.Text = $"{activeCount} Active";
            TxtKpiActiveBalance.Text = $"Bal: {ValidationHelper.FormatCurrency(activeBalSum)}";

            TxtKpiPartiallyPaidCount.Text = $"{partPaidCount} Part-Paid";
            TxtKpiPartPrincipalPaid.Text = $"Paid: {ValidationHelper.FormatCurrency(partPrincipalPaidSum)}";

            TxtKpiClosedCount.Text = $"{closedCount} Closed";
            TxtKpiClosedAmount.Text = $"{ValidationHelper.FormatCurrency(closedDisbursedSum)} Settled";

            TxtKpiOverdueCount.Text = $"{overdueCount} Overdue";
            TxtKpiOverdueAmount.Text = $"Due: {ValidationHelper.FormatCurrency(overdueBalSum)}";

            // Footer and Summary
            var capNote = _allItems.Count >= 500 ? " (Latest 500 shown — refine search for older)" : "";
            TxtTableSummary.Text = $"Showing {_allItems.Count} Loans (of {totalLoansCount} total{capNote})";
            TxtFooterAggregate.Text = $"Visible Loans: {_allItems.Count} | Disbursed: {ValidationHelper.FormatCurrency(_allItems.Sum(i => i.DisbursedAmount))} | Balance Remaining: {ValidationHelper.FormatCurrency(_allItems.Sum(i => i.RemainingPrincipal))} | Closed: {_allItems.Count(i => i.IsClosed)}";
        }
        catch (OperationCanceledException)
        {
            // Superseded by newer filter query
        }
        catch (Exception ex)
        {
            Log.Error(ex, "Failed to load loan directory data.");
            MessageBox.Show($"Failed to load loan data: {ex.Message}", "Query Error", MessageBoxButton.OK, MessageBoxImage.Error);
        }
    }

    private async void OnSearchKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter)
        {
            await LoadLoanDirectoryAsync();
        }
    }

    private async void OnSearchTextChanged(object sender, TextChangedEventArgs e)
    {
        if (!_isInitialized || _isSuppressingFilterEvents) return;
        await _searchDebouncer.RunAsync(async _ => await LoadLoanDirectoryAsync());
    }

    private async void OnFilterChanged(object? sender, EventArgs e)
    {
        if (!_isInitialized || _isSuppressingFilterEvents) return;
        await LoadLoanDirectoryAsync();
    }

    private async void OnApplyFilterClick(object sender, RoutedEventArgs e)
    {
        await LoadLoanDirectoryAsync();
    }

    private async void OnResetFilterClick(object sender, RoutedEventArgs e)
    {
        _isSuppressingFilterEvents = true;
        try
        {
            TxtSearchQuery.Text = string.Empty;
            CmbStatusFilter.SelectedIndex = 0;
            if (CmbSchemeFilter.Items.Count > 0) CmbSchemeFilter.SelectedIndex = 0;
            DpFromDate.SelectedDate = null;
            DpToDate.SelectedDate = null;
        }
        finally
        {
            _isSuppressingFilterEvents = false;
        }
        await LoadLoanDirectoryAsync();
    }

    private void OnSettleLoanRowClick(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.DataContext is LoanDirectoryItemViewModel item)
        {
            var win = Window.GetWindow(this) as MainWindow;
            if (win != null)
            {
                var receiptControl = new LoanReceiptControl(
                    _loanService,
                    _receiptService,
                    _interestCalculator,
                    _currentUser);
                win.MainContentArea.Content = receiptControl;
                _ = receiptControl.LoadLoanAsync(item.LoanNumber);
            }
        }
    }

    private void OnViewHistoryRowClick(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.DataContext is LoanDirectoryItemViewModel item)
        {
            var win = Window.GetWindow(this) as MainWindow;
            if (win != null)
            {
                var historyControl = new LoanHistoryControl(_loanService);
                win.MainContentArea.Content = historyControl;
                _ = historyControl.LoadHistoryAsync(item.LoanNumber);
            }
        }
    }

    private async void OnPrintPawnTicketRowClick(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.DataContext is LoanDirectoryItemViewModel item)
        {
            await OpenPawnTicketDialogForLoanAsync(item.LoanId);
        }
    }

    private async void OnPrintSelectedPawnTicketClick(object sender, RoutedEventArgs e)
    {
        if (GridLoans.SelectedItem is LoanDirectoryItemViewModel item)
        {
            await OpenPawnTicketDialogForLoanAsync(item.LoanId);
        }
        else
        {
            MessageBox.Show("Please select a loan from the table first.", "Select Loan", MessageBoxButton.OK, MessageBoxImage.Information);
        }
    }

    private async void OnOpenSelectedInWordClick(object sender, RoutedEventArgs e)
    {
        if (GridLoans.SelectedItem is LoanDirectoryItemViewModel item)
        {
            await OpenWordDocumentForLoanAsync(item.LoanId);
        }
        else
        {
            MessageBox.Show("Please select a loan from the table first.", "Select Loan", MessageBoxButton.OK, MessageBoxImage.Information);
        }
    }

    private async void OnOpenWordRowClick(object sender, RoutedEventArgs e)
    {
        if (sender is Button btn && btn.DataContext is LoanDirectoryItemViewModel item)
        {
            await OpenWordDocumentForLoanAsync(item.LoanId);
        }
    }

    private LoanDirectoryItemViewModel? GetSelectedLoanItem()
    {
        if (GridLoans.SelectedItem is LoanDirectoryItemViewModel selected)
            return selected;

        if (GridLoans.SelectedCells.Count > 0 && GridLoans.SelectedCells[0].Item is LoanDirectoryItemViewModel cellItem)
            return cellItem;

        return null;
    }

    private async void OnDeleteSelectedLoanClick(object sender, RoutedEventArgs e)
    {
        var item = GetSelectedLoanItem();
        if (item == null)
        {
            MessageBox.Show("Please select a loan from the table first.", "Select Loan", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }

        await DeleteLoanWithPasswordAsync(item);
    }

    private async void OnEditSelectedLoanClick(object sender, RoutedEventArgs e)
    {
        var item = GetSelectedLoanItem();
        if (item == null)
        {
            MessageBox.Show("Please select a loan from the table first.", "Select Loan", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }

        await OpenEditLoanDialogAsync(item);
    }

    private async void OnEditLoanRowClick(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.DataContext is LoanDirectoryItemViewModel item)
        {
            await OpenEditLoanDialogAsync(item);
        }
    }

    private async Task OpenEditLoanDialogAsync(LoanDirectoryItemViewModel item)
    {
        if (!item.IsOpen)
        {
            MessageBox.Show($"Loan '{item.LoanNumber}' is {item.Status} and cannot be edited.", "Cannot Edit", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }

        if (_currentUser != null && _currentUser.Role == UserRole.Cashier)
        {
            MessageBox.Show("Only Owner or Manager can edit loan details.", "Permission Denied", MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }

        var dlg = new EditLoanDialog(item.LoanId, _contextFactory, _loanService, _schemeService, _interestCalculator, _currentUser)
        {
            Owner = Window.GetWindow(this)
        };

        if (dlg.ShowDialog() == true && dlg.SavedSuccessfully)
        {
            await LoadLoanDirectoryAsync();
        }
    }

    private async void OnDeleteLoanRowClick(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.DataContext is LoanDirectoryItemViewModel item)
        {
            await DeleteLoanWithPasswordAsync(item);
        }
    }

    private async Task DeleteLoanWithPasswordAsync(LoanDirectoryItemViewModel item)
    {
        if (_currentUser == null || _currentUser.Role != UserRole.Owner)
        {
            MessageBox.Show(
                "Only the Owner account can delete a loan.",
                "Owner Permission Required",
                MessageBoxButton.OK,
                MessageBoxImage.Warning);
            return;
        }

        var dlg = new ConfirmLoanDeleteDialog(
            item.LoanNumber,
            item.CustomerDisplayName,
            item.PledgeDate,
            item.DisbursedAmount,
            _currentUser,
            _passwordHasher)
        {
            Owner = Window.GetWindow(this)
        };

        if (dlg.ShowDialog() != true) return;

        try
        {
            var deleted = await _loanService.DeleteLoanAsync(new DeleteLoanDto(
                item.LoanId,
                dlg.DeletionReason,
                _currentUser.Id,
                _currentUser.Role,
                _currentUser.Username));

            if (deleted)
            {
                MessageBox.Show(
                    $"Loan {item.LoanNumber} has been deleted and its accounting voucher was reversed.",
                    "Loan Deleted",
                    MessageBoxButton.OK,
                    MessageBoxImage.Information);
                await LoadLoanDirectoryAsync();
            }
            else
            {
                MessageBox.Show("Loan record was not found or already deleted.", "Notice", MessageBoxButton.OK, MessageBoxImage.Warning);
            }
        }
        catch (Exception ex)
        {
            Log.Error(ex, "Failed to delete loan {LoanNumber}.", item.LoanNumber);
            var detail = ex.InnerException != null ? $"{ex.Message}\n\nDetails: {ex.InnerException.Message}" : ex.Message;
            MessageBox.Show($"Cannot delete loan: {detail}", "Delete Blocked", MessageBoxButton.OK, MessageBoxImage.Error);
        }
    }

    private async Task OpenWordDocumentForLoanAsync(Guid loanId)
    {
        try
        {
            var loan = await _loanService.GetLoanByIdAsync(loanId);
            if (loan == null)
            {
                MessageBox.Show("Loan record not found.", "Error", MessageBoxButton.OK, MessageBoxImage.Warning);
                return;
            }

            LoanWordDocumentHelper.OpenInWord(loan, loan.Customer, loan.Scheme);
        }
        catch (Exception ex)
        {
            Log.Error(ex, "Failed to open Word document.");
            MessageBox.Show($"Failed to open Word document: {ex.Message}", "Error", MessageBoxButton.OK, MessageBoxImage.Error);
        }
    }

    private async Task OpenPawnTicketDialogForLoanAsync(Guid loanId)
    {
        try
        {
            var loan = await _loanService.GetLoanByIdAsync(loanId);
            if (loan == null)
            {
                MessageBox.Show("Loan record not found.", "Error", MessageBoxButton.OK, MessageBoxImage.Warning);
                return;
            }

            var dlg = new LoanTicketActionsDialog(loan, loan.Customer, loan.Scheme)
            {
                Owner = Window.GetWindow(this)
            };
            dlg.ShowDialog();
        }
        catch (Exception ex)
        {
            Log.Error(ex, "Failed to open pawn ticket dialog.");
            MessageBox.Show($"Failed to open pawn ticket: {ex.Message}", "Error", MessageBoxButton.OK, MessageBoxImage.Error);
        }
    }

    private void OnGridRowDoubleClick(object sender, MouseButtonEventArgs e)
    {
        if (GridLoans.SelectedItem is LoanDirectoryItemViewModel item)
        {
            OnViewHistoryRowClick(sender, e);
        }
    }

    private void OnPrintDirectoryClick(object sender, RoutedEventArgs e)
    {
        if (_allItems.Count == 0)
        {
            MessageBox.Show("No loans available to print.", "Notice", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }

        try
        {
            var printDlg = new PrintDialog();
            if (printDlg.ShowDialog() == true)
            {
                printDlg.PrintVisual(GridLoans, "JGF All Loans & Status Directory");
                MessageBox.Show("Loan directory successfully sent to printer.", "Printed", MessageBoxButton.OK, MessageBoxImage.Information);
            }
        }
        catch (Exception ex)
        {
            Log.Error(ex, "Failed to print loan directory.");
            MessageBox.Show($"Failed to print: {ex.Message}", "Print Error", MessageBoxButton.OK, MessageBoxImage.Error);
        }
    }

    private async void OnExportCsvClick(object sender, RoutedEventArgs e)
    {
        if (_allItems.Count == 0)
        {
            MessageBox.Show("No loans to export.", "Notice", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }

        try
        {
            var sfd = new SaveFileDialog
            {
                FileName = $"JGF_All_Loans_Directory_{DateTime.Today:yyyyMMdd}.csv",
                Filter = "CSV Files (*.csv)|*.csv|Text Files (*.txt)|*.txt",
                Title = "Save Loans Directory as CSV"
            };

            if (sfd.ShowDialog() == true)
            {
                using var writer = new StreamWriter(sfd.FileName);
                await writer.WriteLineAsync("JEBA GOLD FINANCE - ALL LOANS & STATUS DIRECTORY");
                await writer.WriteLineAsync($"Generated: {DateTime.Now:dd-MMM-yyyy HH:mm}");
                await writer.WriteLineAsync();
                await writer.WriteLineAsync("GL Number,Customer,Mobile,Pledge Date,Maturity Date,Scheme,Jewels,Loan Given (₹),Principal Paid (₹),Balance Remaining (₹),Status,Closed/Paid Date,Packet #");

                foreach (var item in _allItems)
                {
                    await writer.WriteLineAsync($"\"{item.LoanNumber}\",\"{item.CustomerDisplayName}\",\"{item.CustomerMobile}\",\"{item.PledgeDate:dd-MMM-yyyy}\",\"{item.MaturityDate:dd-MMM-yyyy}\",\"{item.SchemeInfo}\",\"{item.JewelDetails}\",{item.DisbursedAmount:F2},{item.PrincipalPaid:F2},{item.RemainingPrincipal:F2},\"{item.StatusText}\",\"{item.ClosedOrLastPaidText}\",\"{item.PacketNumber}\"");
                }

                await writer.WriteLineAsync();
                await writer.WriteLineAsync($"Total Count: {_allItems.Count}");
                await writer.WriteLineAsync($"Total Loan Given: ₹ {_allItems.Sum(i => i.DisbursedAmount):N2}");
                await writer.WriteLineAsync($"Total Principal Repaid: ₹ {_allItems.Sum(i => i.PrincipalPaid):N2}");
                await writer.WriteLineAsync($"Total Remaining Balance: ₹ {_allItems.Sum(i => i.RemainingPrincipal):N2}");
                await writer.WriteLineAsync($"Total Closed Loans: {_allItems.Count(i => i.IsClosed)}");

                MessageBox.Show($"Loan directory exported successfully to:\n{sfd.FileName}", "Export Successful", MessageBoxButton.OK, MessageBoxImage.Information);
            }
        }
        catch (Exception ex)
        {
            Log.Error(ex, "Failed to export loans directory.");
            MessageBox.Show($"Failed to export: {ex.Message}", "Export Error", MessageBoxButton.OK, MessageBoxImage.Error);
        }
    }
}
