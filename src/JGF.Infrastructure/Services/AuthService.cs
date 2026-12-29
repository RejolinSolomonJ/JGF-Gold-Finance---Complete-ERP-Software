using JGF.Application.Security;
using JGF.Application.Services;
using JGF.Domain.Common;
using JGF.Domain.Entities;
using JGF.Domain.Enums;
using JGF.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace JGF.Infrastructure.Services;

public class AuthService : DbServiceBase, IAuthService
{
    private readonly IPasswordHasher _passwordHasher;
    private readonly ILogger<AuthService> _logger;

    [ActivatorUtilitiesConstructor]
    public AuthService(
        IDbContextFactory<JgfDbContext> contextFactory,
        IPasswordHasher passwordHasher,
        ILogger<AuthService> logger)
        : base(contextFactory)
    {
        _passwordHasher = passwordHasher;
        _logger = logger;
    }

    internal AuthService(
        JgfDbContext context,
        IPasswordHasher passwordHasher,
        ILogger<AuthService> logger)
        : base(context)
    {
        _passwordHasher = passwordHasher;
        _logger = logger;
    }

    public async Task<bool> IsFirstRunAsync(CancellationToken ct = default)
    {
        await using var scope = await GetContextAsync(ct);
        return !await scope.Context.Users.AsNoTracking().AnyAsync(ct);
    }

    public async Task<AuthResult> LoginAsync(string username, string password, string? ipAddress = null, CancellationToken ct = default)
    {
        await using var scope = await GetContextAsync(ct);
        var context = scope.Context;

        var user = await context.Users.FirstOrDefaultAsync(u => u.Username == username, ct);
        if (user == null)
        {
            await LogLoginAttemptAsync(context, null, username, AuditAction.FailedLogin, ipAddress, "User does not exist", ct);
            return new AuthResult(false, "Invalid username or password.");
        }

        if (user.LockedUntilUtc.HasValue && user.LockedUntilUtc.Value > DateTime.UtcNow)
        {
            var remaining = user.LockedUntilUtc.Value.Subtract(DateTime.UtcNow).TotalMinutes;
            return new AuthResult(false, $"Account is locked due to multiple failed attempts. Try again in {Math.Ceiling(remaining)} minutes.");
        }

        if (!user.IsActive)
        {
            return new AuthResult(false, "User account is disabled. Please contact the Owner.");
        }

        var isValid = _passwordHasher.VerifyPassword(password, user.PasswordHash);
        if (!isValid)
        {
            user.FailedLoginAttempts++;
            if (user.FailedLoginAttempts >= 5)
            {
                user.LockedUntilUtc = DateTime.UtcNow.AddMinutes(15);
                _logger.LogWarning("User {Username} locked out due to excessive failed attempts.", username);
            }
            await context.SaveChangesAsync(ct);
            await LogLoginAttemptAsync(context, user.Id, username, AuditAction.FailedLogin, ipAddress, $"Failed attempt {user.FailedLoginAttempts}", ct);
            return new AuthResult(false, "Invalid username or password.");
        }

        // Successful login
        user.FailedLoginAttempts = 0;
        user.LockedUntilUtc = null;
        user.LastLoginAtUtc = DateTime.UtcNow;
        await context.SaveChangesAsync(ct);

        await LogLoginAttemptAsync(context, user.Id, username, AuditAction.Login, ipAddress, "Successful login", ct);
        return new AuthResult(true, null, user);
    }

    public async Task<User> CompleteFirstRunWizardAsync(
        string ownerUsername,
        string ownerPassword,
        string ownerFullName,
        CompanyProfileDto company,
        CancellationToken ct = default)
    {
        await using var scope = await GetContextAsync(ct);
        var context = scope.Context;

        if (await context.Users.AnyAsync(ct))
        {
            throw new InvalidOperationException("First-run setup has already been completed.");
        }

        var owner = new User
        {
            Username = ownerUsername,
            PasswordHash = _passwordHasher.HashPassword(ownerPassword),
            FullName = ownerFullName,
            Role = UserRole.Owner,
            IsActive = true
        };

        await context.Users.AddAsync(owner, ct);

        // Upsert company details in Settings (safe even if DbInitializer already created default keys)
        var settingsMap = new (string Key, string Value, string DisplayName)[]
        {
            ("Company.Name", company.CompanyName, "Company Name"),
            ("Company.RegNo", company.RegistrationNumber, "Registration Number"),
            ("Company.Address", company.Address, "Address"),
            ("Company.Phone", company.Phone, "Phone"),
            ("Company.GstNo", company.GstNumber ?? "", "GST Number"),
            ("Company.LogoPath", company.LogoPath ?? "", "Logo File Path"),
            ("Company.FinancialYear", string.IsNullOrWhiteSpace(company.FinancialYear) ? FinancialYearHelper.CurrentFinancialYear : company.FinancialYear, "Active Financial Year")
        };

        foreach (var item in settingsMap)
        {
            var existing = await context.Settings.FirstOrDefaultAsync(s => s.Key == item.Key, ct);
            if (existing != null)
            {
                existing.Value = item.Value;
                existing.DisplayName = item.DisplayName;
                existing.Category = "Company";
            }
            else
            {
                await context.Settings.AddAsync(new Setting
                {
                    Key = item.Key,
                    Value = item.Value,
                    DisplayName = item.DisplayName,
                    Category = "Company"
                }, ct);
            }
        }

        await context.SaveChangesAsync(ct);

        return owner;
    }

    public async Task<User> CreateUserAsync(string username, string password, string fullName, UserRole role, CancellationToken ct = default)
    {
        await using var scope = await GetContextAsync(ct);
        var context = scope.Context;

        var normUser = username.Trim().ToLower();
        var exists = await context.Users.IgnoreQueryFilters().AnyAsync(u => u.Username.ToLower() == normUser, ct);
        if (exists)
        {
            throw new InvalidOperationException($"Username '{username}' already exists.");
        }

        var user = new User
        {
            Username = username.Trim(),
            PasswordHash = _passwordHasher.HashPassword(password),
            FullName = fullName,
            Role = role,
            IsActive = true
        };

        await context.Users.AddAsync(user, ct);
        await context.SaveChangesAsync(ct);
        return user;
    }

    public async Task<bool> ChangePasswordAsync(Guid userId, string oldPassword, string newPassword, CancellationToken ct = default)
    {
        await using var scope = await GetContextAsync(ct);
        var context = scope.Context;

        var user = await context.Users.FirstOrDefaultAsync(u => u.Id == userId, ct);
        if (user == null) return false;

        if (!_passwordHasher.VerifyPassword(oldPassword, user.PasswordHash))
        {
            return false;
        }

        user.PasswordHash = _passwordHasher.HashPassword(newPassword);
        await context.SaveChangesAsync(ct);
        return true;
    }

    public async Task<List<User>> GetAllUsersAsync(CancellationToken ct = default)
    {
        await using var scope = await GetContextAsync(ct);
        return await scope.Context.Users.AsNoTracking().OrderBy(u => u.Username).ToListAsync(ct);
    }

    private async Task LogLoginAttemptAsync(JgfDbContext context, Guid? userId, string username, AuditAction action, string? ipAddress, string notes, CancellationToken ct)
    {
        try
        {
            var safeUserName = string.IsNullOrEmpty(username)
                ? null
                : (username.Length > 50 ? username[..50] : username);

            var log = new AuditLog
            {
                RecordId = userId ?? Guid.Empty,
                UserId = userId,
                UserName = safeUserName,
                Action = action,
                TableName = "Users",
                IpAddress = ipAddress,
                NewValues = System.Text.Json.JsonSerializer.Serialize(new { note = notes }),
                Timestamp = DateTime.UtcNow
            };
            await context.AuditLogs.AddAsync(log, ct);
            await context.SaveChangesAsync(ct);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to write audit log for user {Username}", username);
        }
    }
}
