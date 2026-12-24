using System;
using System.Windows;
using System.Windows.Input;
using JGF.Application.Security;
using JGF.Domain.Entities;

namespace JGF.Desktop.Views;

public partial class ConfirmLoanDeleteDialog : Window
{
    private readonly User _ownerUser;
    private readonly IPasswordHasher _passwordHasher;

    public string DeletionReason { get; private set; } = "Entered by mistake";

    public ConfirmLoanDeleteDialog(
        string loanNumber,
        string customerName,
        DateOnly pledgeDate,
        decimal loanAmount,
        User ownerUser,
        IPasswordHasher passwordHasher)
    {
        InitializeComponent();
        _ownerUser = ownerUser;
        _passwordHasher = passwordHasher;

        TxtLoanNumber.Text = loanNumber;
        TxtCustomerName.Text = customerName;
        TxtPledgeDate.Text = pledgeDate.ToString("dd-MMM-yyyy");
        TxtLoanAmount.Text = $"₹ {loanAmount:N2}";
        TxtPasswordPrompt.Text = $"Enter Password for '{ownerUser.Username}' to confirm deletion:";

        Loaded += (s, e) => TxtPassword.Focus();
    }

    private void OnPasswordKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter)
        {
            VerifyAndConfirm();
        }
    }

    private void OnConfirmDeleteClick(object sender, RoutedEventArgs e)
    {
        VerifyAndConfirm();
    }

    private void VerifyAndConfirm()
    {
        var password = TxtPassword.Password;
        if (string.IsNullOrEmpty(password))
        {
            ShowError("Please enter your password to delete this loan.");
            TxtPassword.Focus();
            return;
        }

        if (!_passwordHasher.VerifyPassword(password, _ownerUser.PasswordHash))
        {
            ShowError("Incorrect password. Loan was not deleted.");
            TxtPassword.SelectAll();
            TxtPassword.Focus();
            return;
        }

        DeletionReason = string.IsNullOrWhiteSpace(TxtReason.Text)
            ? "Entered by mistake"
            : TxtReason.Text.Trim();

        DialogResult = true;
        Close();
    }

    private void ShowError(string message)
    {
        TxtError.Text = message;
        TxtError.Visibility = Visibility.Visible;
    }

    private void OnCancelClick(object sender, RoutedEventArgs e)
    {
        DialogResult = false;
        Close();
    }
}
