# Changelog — Jeba Gold Finance (JGF)

## [1.2.0] — Release Hardening & Production Packaging

### Added
- **Thermal 80mm Receipt Preview & Print Support:** `ReceiptActionsDialog` and `ReceiptPrintHelper` now support switching between **Standard (A4 / A5)** and **Thermal Printer (80mm Roll)** formats with live preview and PDF export.
- **Compound & Amount-Slab Interest Calculation:** Wired `InterestMethod.Compound` (monthly interest-on-interest + penal interest) and `Scheme.Slabs` into `StandardInterestCalculator` and `LoanReceiptControl`, with unit tests covering Scenarios 6 & 7.
- **Security Layer:**
  - Windows DPAPI (`LocalMachine`) credential & vault encryption (`SecretProtectionHelper`, `C:\ProgramData\JGF\vault.dat`).
  - Optional machine-bound hardware licensing check (`LicenseVerifier` + `Licensing:Enabled` flag in `appsettings.json`).
- **Automated Backup Lifecycle:**
  - Periodic in-app automatic AES-256 backup every 30 minutes (`Backup:AutoIntervalMinutes`) and automatic backup on window close (`Backup:BackupOnClose`).
  - Local 30-backup rolling vault rotation in `C:\ProgramData\JGF\Backups` alongside permanent Cloud Sync copy (OneDrive/Google Drive).
  - Live database restore action (`Restore to Live DB`) + same-PC vault key option inside `BackupSettingsControl`.
- **Packaging & Documentation:**
  - Self-contained `win-x64` release build producing `JGF_Setup_v1.2.0.exe`, `JGF-Server-Setup-1.2.0.exe`, `JGF-Client-Setup-1.2.0.exe`, and `JGF_Portable_v1.2.0.zip`.
  - Handover docs: `README_INSTALL.md`, `USER_MANUAL.md`, `ADMIN_GUIDE.md`, and `CHANGELOG.md`.

### Changed & Fixed
- **QA & Business Logic Fixes:**
  - Fixed `SafeUpdateTests` mock interface mismatch (`GetBackupSettingsAsync` / `SaveBackupSettingsAsync`).
  - Fixed `LoanService` missing `.ThenInclude(s => s.Slabs)` when loading loan schemes.
  - Added strict validation in `ReceiptService` against negative components, zero/negative receipt totals, future receipt dates, and receipts dated prior to `PledgeDate`.
  - Removed all `F1`–`F9` function-key hints from `DashboardControl` fast operation buttons.
  - Tuned `MainWindow` dimensions (`1340x740`, min `1024x680`) for `1366x768` laptop displays.
  - Fixed `FirstRunWizard` bypass caused by `DbInitializer` seeding default accounts (`admin`/`manager`/`cashier`) and fixed duplicate `Settings.Key` insertion crash in `AuthService.CompleteFirstRunWizardAsync`.
  - Removed hardcoded development DB password from `appsettings.json`, removed default credential hint/autofill from `LoginDialog`, and removed hardcoded `pg_dump` `"postgres"` fallback from `BackupService`.
  - Hardened `BackupService.RestoreBackupAsync` with `--no-owner --no-privileges`, exception handling on wrong passphrases, and real `pg_restore` failure detection.
  - Fixed `tests\drills\test-backup-restore.ps1` and `scripts\backup\run-automated-backup.ps1` for Windows PowerShell 5.1 compatibility.
  - Fixed `win-x64.pubxml` `<PublishDir>` mismatch with `packaging\installer.iss` so Inno Setup always packages the newly compiled binaries without debug `.pdb` files.

---

## Known Limitations
1. **PostgreSQL 18 Installer Not Bundled in Repository:** Because PostgreSQL's installer is a large external redistribution binary (~350 MB), `packaging\prerequisites\postgresql-installer.exe` is not committed to Git. If you place it there before running `build-installer.ps1`, Inno Setup will bundle and silently install it; otherwise PostgreSQL 18 must be installed on PC1 separately. (Client PC2 requires no database install.)
2. **Encryption at Rest Model:** JGF uses PostgreSQL 18 (not embedded SQLite/SQLCipher). Data at rest relies on Windows OS/BitLocker volume encryption + PostgreSQL `scram-sha-256` role isolation + DPAPI-encrypted credentials in `vault.dat` + AES-256 encrypted `.enc` backups.
3. **Clean Bare Windows VM Test Not Executed Here:** Installers were compiled, unit/integration tests and the PostgreSQL backup/restore drill ran locally on Windows, and self-contained binaries were verified, **but execution of `JGF_Setup_v1.2.0.exe` on a separate blank Windows 10/11 VM was not run in this environment**.
4. **Machine-Bound Automatic Backup Key:** Scheduled/on-close automatic backups use a machine-protected DPAPI passphrase stored in `C:\ProgramData\JGF\vault.dat`. For cross-PC disaster recovery, create periodic manual or Owner-passphrase backups so you hold the passphrase directly.
5. **Payment Receipt Word Template Pending Custom Edits:** `JGF_Payment_Receipt_Template.docx` was generated for your custom wording changes and is awaiting your final edited copy if you want automated Word-receipt merging in a future patch.
