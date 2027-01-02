using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Collections.Specialized;
using System.ComponentModel;
using System.Linq;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using JGF.Application.Loans;
using JGF.Application.Services;
using JGF.Desktop.Common;
using JGF.Desktop.Views.Controls;
using JGF.Domain.Entities;
using JGF.Domain.Enums;
using JGF.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.Win32;
using Serilog;

namespace JGF.Desktop.Views;

public partial class EditLoanDialog : Window
{
    private readonly Guid _loanId;
    private readonly IDbContextFactory<JgfDbContext> _contextFactory;
    private readonly ILoanService _loanService;
    private readonly ISchemeService _schemeService;
    private readonly IInterestCalculator _interestCalculator;
    private readonly User? _currentUser;

    private Loan? _loan;
    private List<Scheme> _schemes = new();
    private List<JewelType> _jewelTypes = new();
    private decimal _defaultGoldRate = 5500.00m;
    private decimal _principalPaidSoFar;
    private decimal _interestPaidSoFar;
    private Guid _originalSchemeId;
    private DateOnly _originalPledgeDate;
    private decimal _originalLoanAmount;
    private bool _isLoading = true;

    public ObservableCollection<LoanItemRowViewModel> Items { get; } = new();
    public bool SavedSuccessfully { get; private set; }

    public EditLoanDialog(
        Guid loanId,
        IDbContextFactory<JgfDbContext> contextFactory,
        ILoanService loanService,
        ISchemeService schemeService,
        IInterestCalculator interestCalculator,
        User? currentUser)
    {
        InitializeComponent();
        _loanId = loanId;
        _contextFactory = contextFactory;
        _loanService = loanService;
        _schemeService = schemeService;
        _interestCalculator = interestCalculator;
        _currentUser = currentUser;

        GridItems.ItemsSource = Items;
        Items.CollectionChanged += OnItemsCollectionChanged;

        Loaded += async (_, _) => await LoadAsync();
    }

    private async Task LoadAsync()
    {
        try
        {
            _isLoading = true;
            _schemes = (await _schemeService.GetAllSchemesAsync()).Where(s => s.IsActive).ToList();
            CmbScheme.ItemsSource = _schemes;

            await using (var ctx = await _contextFactory.CreateDbContextAsync())
            {
                _jewelTypes = await ctx.JewelTypes.AsNoTracking().Where(j => j.IsActive && !j.IsDeleted).OrderBy(j => j.Name).ToListAsync();
                var latestRate = await ctx.GoldRates.AsNoTracking().OrderByDescending(g => g.Date).FirstOrDefaultAsync();
                if (latestRate != null && latestRate.Rate22K > 0)
                {
                    _defaultGoldRate = latestRate.Rate22K;
                }
            }

            CmbOrnamentType.ItemsSource = _jewelTypes.Select(j => j.Name).ToList();
            if (CmbOrnamentType.Items.Count > 0) CmbOrnamentType.SelectedIndex = 0;
            TxtItemRate.Text = _defaultGoldRate.ToString("0.00");

            _loan = await _loanService.GetLoanByIdAsync(_loanId);
            if (_loan == null)
            {
                MessageBox.Show("Selected loan could not be found.", "Not Found", MessageBoxButton.OK, MessageBoxImage.Warning);
                Close();
                return;
            }

            _originalSchemeId = _loan.SchemeId;
            _originalPledgeDate = _loan.PledgeDate;
            _originalLoanAmount = _loan.LoanAmount;

            var activeReceipts = (_loan.Receipts ?? Enumerable.Empty<Receipt>()).Where(r => !r.IsDeleted).ToList();
            _principalPaidSoFar = activeReceipts.Sum(r => r.PrincipalAmount);
            _interestPaidSoFar = activeReceipts.Sum(r => r.InterestAmount + r.PenalInterestAmount);

            TxtLoanIdentity.Text = $"GL Number: {_loan.LoanNumber}   |   Customer: {_loan.Customer?.FullName} ({_loan.Customer?.Code})   |   Status: {_loan.Status}";

            CmbScheme.SelectedItem = _schemes.FirstOrDefault(s => s.Id == _loan.SchemeId) ?? _schemes.FirstOrDefault();
            DpPledgeDate.SelectedDate = _loan.PledgeDate.ToDateTime(TimeOnly.MinValue);
            TxtLoanAmount.Text = _loan.LoanAmount.ToString("0.00");
            TxtPacketNumber.Text = _loan.PacketNumber ?? string.Empty;
            TxtNomineeName.Text = _loan.NomineeName ?? _loan.Customer?.NomineeName ?? string.Empty;
            TxtNomineeRel.Text = _loan.NomineeRelationship ?? "Spouse";
            TxtJewelPhotoPath.Text = _loan.JewelPhotoPath ?? string.Empty;
            TxtNotes.Text = _loan.Notes ?? string.Empty;

            Items.Clear();
            foreach (var it in (_loan.Items ?? Enumerable.Empty<LoanItem>()).Where(i => !i.IsDeleted))
            {
                decimal derivedRate = _loan.ApplicableGoldRate > 0 ? _loan.ApplicableGoldRate : _defaultGoldRate;
                if (it.NetWeight > 0m && it.PurityPercentage > 0m && it.AppraisedValue > 0m)
                {
                    derivedRate = Math.Round(it.AppraisedValue / (it.NetWeight * (it.PurityPercentage / 100m)), 2);
                }

                var vm = new LoanItemRowViewModel
                {
                    JewelTypeId = it.JewelTypeId,
                    Description = it.Description,
                    Quantity = Math.Max(1, it.Quantity),
                    GrossWeight = it.GrossWeight,
                    DeductionWeight = it.DeductionWeight,
                    PurityPercent = it.PurityPercentage > 0 ? it.PurityPercentage : 91.60m,
                    RatePerGram = derivedRate
                };
                vm.PropertyChanged += OnItemPropertyChanged;
                Items.Add(vm);
            }

            _isLoading = false;
            UpdateLivePreview();
        }
        catch (Exception ex)
        {
            _isLoading = false;
            Log.Error(ex, "Failed to load loan details for editing.");
            MessageBox.Show($"Error loading loan details:\n\n{ex.InnerException?.Message ?? ex.Message}", "Load Error", MessageBoxButton.OK, MessageBoxImage.Error);
            Close();
        }
    }

    private void OnItemsCollectionChanged(object? sender, NotifyCollectionChangedEventArgs e)
    {
        if (!_isLoading) UpdateLivePreview();
    }

    private void OnItemPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (!_isLoading) UpdateLivePreview();
    }

    private void OnSchemeOrDateChanged(object? sender, SelectionChangedEventArgs e)
    {
        if (!_isLoading) UpdateLivePreview();
    }

    private void OnAmountTextChanged(object sender, TextChangedEventArgs e)
    {
        if (!_isLoading) UpdateLivePreview();
    }

    private void UpdateLivePreview()
    {
        if (_loan == null) return;

        var selectedScheme = CmbScheme.SelectedItem as Scheme;
        var pledgeDate = DpPledgeDate.SelectedDate.HasValue
            ? DateOnly.FromDateTime(DpPledgeDate.SelectedDate.Value)
            : _loan.PledgeDate;

        decimal.TryParse(TxtLoanAmount.Text.Trim(), out var loanAmount);
        var remainingPrincipal = Math.Max(0m, loanAmount - _principalPaidSoFar);

        var totalNet = Items.Sum(i => i.NetWeight);
        var totalValue = Items.Sum(i => i.AppraisedValue);
        var ltvPct = selectedScheme?.MaxLtvPercentage ?? 75m;
        var maxLtv = Math.Round(totalValue * (ltvPct / 100m), 2);
        TxtTotalsSummary.Text = $"Total Net Wt: {totalNet:F3} g   |   Market Value: {ValidationHelper.FormatCurrency(totalValue)}   |   Max LTV ({ltvPct:0}%): {ValidationHelper.FormatCurrency(maxLtv)}";

        if (selectedScheme == null || loanAmount <= 0)
        {
            TxtPreviewRate.Text = "-";
            TxtPreviewMaturity.Text = "Maturity: -";
            TxtPreviewGrossInterest.Text = "₹ 0.00";
            TxtPreviewNetInterest.Text = "₹ 0.00";
            TxtPreviewPayToClose.Text = "₹ 0.00";
            return;
        }

        var today = DateOnly.FromDateTime(DateTime.Today);
        var effectiveRate = StandardInterestCalculator.GetEffectiveMonthlyRate(selectedScheme, remainingPrincipal);
        var tenureMonths = selectedScheme.TenureMonths > 0 ? selectedScheme.TenureMonths : 12;
        var maturityDate = pledgeDate.AddMonths(tenureMonths);

        bool forceFromLoanDate = _interestPaidSoFar <= 0m
                                 || selectedScheme.Id != _originalSchemeId
                                 || pledgeDate != _originalPledgeDate
                                 || loanAmount != _originalLoanAmount;

        DateOnly? effectiveLastPaid = forceFromLoanDate ? null : _loan.LastInterestPaidDate;

        var rawCalc = _interestCalculator.CalculateInterest(
            selectedScheme,
            remainingPrincipal,
            pledgeDate,
            today,
            effectiveLastPaid);

        var adjustedCalc = StandardInterestCalculator.AdjustForPriorPaidInterest(rawCalc, effectiveLastPaid, _interestPaidSoFar);
        var payToClose = remainingPrincipal + adjustedCalc.TotalInterest;

        TxtPreviewRate.Text = $"{effectiveRate:F2}% / mo";
        TxtPreviewMaturity.Text = $"Maturity: {maturityDate:dd-MMM-yyyy}";
        TxtPreviewGrossInterest.Text = ValidationHelper.FormatCurrency(rawCalc.TotalInterest);
        TxtPreviewPeriod.Text = $"{(effectiveLastPaid ?? pledgeDate):dd-MMM-yy} → {today:dd-MMM-yy} ({rawCalc.TotalDays}d)";
        TxtPreviewNetInterest.Text = ValidationHelper.FormatCurrency(adjustedCalc.TotalInterest);
        TxtPreviewPriorPaid.Text = forceFromLoanDate && _interestPaidSoFar > 0m
            ? $"Prior Paid: -{ValidationHelper.FormatCurrency(_interestPaidSoFar)}"
            : (_loan.LastInterestPaidDate.HasValue ? $"Paid Up To: {_loan.LastInterestPaidDate.Value:dd-MMM-yy}" : "Prior Paid: ₹ 0.00");
        TxtPreviewPayToClose.Text = ValidationHelper.FormatCurrency(payToClose);
        TxtPreviewRemainingPrincipal.Text = $"Remaining Principal: {ValidationHelper.FormatCurrency(remainingPrincipal)}";
    }

    private void OnBrowsePhotoClick(object sender, RoutedEventArgs e)
    {
        var dlg = new OpenFileDialog
        {
            Title = "Select Jewel Scale Photo",
            Filter = "Image Files (*.jpg;*.jpeg;*.png;*.bmp)|*.jpg;*.jpeg;*.png;*.bmp|All Files (*.*)|*.*"
        };

        if (dlg.ShowDialog(this) == true)
        {
            TxtJewelPhotoPath.Text = dlg.FileName;
        }
    }

    private void OnAddOrnamentClick(object sender, RoutedEventArgs e)
    {
        var desc = CmbOrnamentType.Text.Trim();
        if (string.IsNullOrWhiteSpace(desc)) desc = "Gold Ornament";

        if (!int.TryParse(TxtItemQty.Text.Trim(), out var qty) || qty <= 0) qty = 1;
        if (!decimal.TryParse(TxtItemGross.Text.Trim(), out var gross) || gross <= 0)
        {
            MessageBox.Show("Please enter a valid Gross Weight (grams).", "Validation Error", MessageBoxButton.OK, MessageBoxImage.Warning);
            TxtItemGross.Focus();
            return;
        }

        decimal.TryParse(TxtItemDeduct.Text.Trim(), out var deduct);
        if (deduct < 0 || deduct > gross)
        {
            MessageBox.Show("Deduction weight must be between 0 and Gross Weight.", "Validation Error", MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }

        if (!decimal.TryParse(TxtItemPurity.Text.Trim(), out var purity) || purity <= 0 || purity > 100) purity = 91.60m;
        if (!decimal.TryParse(TxtItemRate.Text.Trim(), out var rate) || rate <= 0) rate = _defaultGoldRate;

        var matchedJt = _jewelTypes.FirstOrDefault(j => desc.StartsWith(j.Name, StringComparison.OrdinalIgnoreCase))
                        ?? _jewelTypes.FirstOrDefault();

        var vm = new LoanItemRowViewModel
        {
            JewelTypeId = matchedJt?.Id ?? Guid.Empty,
            Description = desc,
            Quantity = qty,
            GrossWeight = gross,
            DeductionWeight = deduct,
            PurityPercent = purity,
            RatePerGram = rate
        };
        vm.PropertyChanged += OnItemPropertyChanged;
        Items.Add(vm);

        TxtItemGross.Text = string.Empty;
        TxtItemDeduct.Text = "0.000";
        TxtItemQty.Text = "1";
    }

    private void OnRemoveItemClick(object sender, RoutedEventArgs e)
    {
        if (sender is Button btn && btn.DataContext is LoanItemRowViewModel row)
        {
            if (Items.Count <= 1)
            {
                MessageBox.Show("A loan must retain at least one pledged jewel item.", "Cannot Remove", MessageBoxButton.OK, MessageBoxImage.Warning);
                return;
            }
            Items.Remove(row);
        }
    }

    private async void OnSaveClick(object sender, RoutedEventArgs e)
    {
        if (_loan == null) return;

        if (CmbScheme.SelectedItem is not Scheme scheme)
        {
            MessageBox.Show("Please select a Loan Slab / Scheme.", "Validation Error", MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }

        if (!DpPledgeDate.SelectedDate.HasValue)
        {
            MessageBox.Show("Please select a valid Loan Date (Pledge Date).", "Validation Error", MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }

        if (!decimal.TryParse(TxtLoanAmount.Text.Trim(), out var loanAmount) || loanAmount <= 0)
        {
            MessageBox.Show("Loan Amount must be greater than zero.", "Validation Error", MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }

        if (string.IsNullOrWhiteSpace(TxtNomineeName.Text))
        {
            MessageBox.Show("Nominee Name is required.", "Validation Error", MessageBoxButton.OK, MessageBoxImage.Warning);
            TxtNomineeName.Focus();
            return;
        }

        if (Items.Count == 0 || Items.Any(i => i.Quantity <= 0 || i.GrossWeight <= 0 || i.NetWeight <= 0))
        {
            MessageBox.Show("All jewel items must have positive quantity and net weight.", "Validation Error", MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }

        try
        {
            BtnSave.IsEnabled = false;
            var pledgeDate = DateOnly.FromDateTime(DpPledgeDate.SelectedDate.Value);
            var fallbackJtId = _jewelTypes.FirstOrDefault()?.Id ?? Guid.Empty;

            var itemDtos = Items.Select(i => new CreateLoanItemDto(
                i.JewelTypeId != Guid.Empty ? i.JewelTypeId : fallbackJtId,
                i.Description.Trim(),
                i.Quantity,
                i.GrossWeight,
                i.DeductionWeight,
                i.NetWeight,
                i.PurityPercent,
                i.RatePerGram,
                i.AppraisedValue)).ToList();

            await _loanService.UpdateLoanAsync(new UpdateLoanDto(
                _loan.Id,
                scheme.Id,
                pledgeDate,
                loanAmount,
                itemDtos,
                TxtNomineeName.Text.Trim(),
                TxtNomineeRel.Text.Trim(),
                TxtPacketNumber.Text.Trim(),
                TxtJewelPhotoPath.Text.Trim(),
                TxtNotes.Text.Trim(),
                scheme.Id != _originalSchemeId ? $"Slab changed to {scheme.Name}; recalculated from loan date" : "Edited loan details",
                _currentUser?.Id ?? Guid.Empty,
                _currentUser?.Role ?? UserRole.Owner,
                _currentUser?.Username ?? "Owner"));

            SavedSuccessfully = true;
            MessageBox.Show(
                $"Loan '{_loan.LoanNumber}' updated successfully!\nInterest has been recalculated from Loan Date ({pledgeDate:dd-MMM-yyyy}) under '{scheme.Name}'.",
                "Loan Updated",
                MessageBoxButton.OK,
                MessageBoxImage.Information);
            DialogResult = true;
            Close();
        }
        catch (Exception ex)
        {
            Log.Error(ex, "Failed to update loan {LoanNumber}", _loan?.LoanNumber);
            MessageBox.Show(
                $"Could not save loan changes:\n\n{ex.InnerException?.Message ?? ex.Message}",
                "Update Error",
                MessageBoxButton.OK,
                MessageBoxImage.Warning);
        }
        finally
        {
            BtnSave.IsEnabled = true;
        }
    }

    private void OnCancelClick(object sender, RoutedEventArgs e)
    {
        DialogResult = false;
        Close();
    }
}
