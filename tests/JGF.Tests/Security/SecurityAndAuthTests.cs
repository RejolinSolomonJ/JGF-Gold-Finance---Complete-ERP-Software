using FluentAssertions;
using JGF.Application.Security;
using JGF.Domain.Enums;
using Xunit;

namespace JGF.Tests.Security;

public class SecurityAndAuthTests
{
    private readonly BCryptPasswordHasher _hasher = new();
    private readonly PermissionService _permissions = new();

    [Fact]
    public void PasswordHasher_ShouldHashAndVerifyCorrectly()
    {
        var password = "SecurePassword@123";
        var hash = _hasher.HashPassword(password);

        hash.Should().NotBeNullOrWhiteSpace();
        _hasher.VerifyPassword(password, hash).Should().BeTrue();
        _hasher.VerifyPassword("WrongPassword", hash).Should().BeFalse();
    }

    [Theory]
    [InlineData(UserRole.Owner, Permission.ViewAuditLogs, true)]
    [InlineData(UserRole.Manager, Permission.ViewAuditLogs, false)]
    [InlineData(UserRole.Cashier, Permission.ViewAuditLogs, false)]
    [InlineData(UserRole.Manager, Permission.ManageJewelTypes, true)]
    [InlineData(UserRole.Cashier, Permission.ManageJewelTypes, false)]
    [InlineData(UserRole.Cashier, Permission.CreateReceipt, true)]
    [InlineData(UserRole.Cashier, Permission.CancelReceipt, false)]
    public void PermissionMatrix_ShouldEnforceRoleBoundaries(UserRole role, Permission permission, bool expected)
    {
        var hasAccess = _permissions.HasPermission(role, permission);
        hasAccess.Should().Be(expected);
    }

    [Fact]
    public void LicenseVerifier_ShouldBindToSpecificMachineFingerprint()
    {
        var fp1 = LicenseVerifier.ComputeMachineFingerprint("COUNTER-PC1", "11111111-2222-3333-4444-555555555555");
        var fp2 = LicenseVerifier.ComputeMachineFingerprint("COUNTER-PC2", "AAAAAAAA-BBBB-CCCC-DDDD-EEEEEEEEEEEE");

        var keyForPc1 = LicenseVerifier.ComputeExpectedKey(fp1);

        LicenseVerifier.VerifyLicenseKey(fp1, keyForPc1).Should().BeTrue();
        LicenseVerifier.VerifyLicenseKey(fp2, keyForPc1).Should().BeFalse();
        LicenseVerifier.VerifyLicenseKey(fp1, "INVALID-KEY").Should().BeFalse();
    }
}

