# Jeba Gold Finance (JGF) — Administrator & Maintenance Guide

Technical operations guide covering storage paths, security configuration, backup recovery on a fresh PC, troubleshooting, and building new releases.

---

## 1. Key File & Folder Locations

| Asset | Path | Notes |
| --- | --- | --- |
| Installed Program Binaries | `C:\Program Files\JGF\` | Replaced during upgrades; holds **zero** customer data |
| Persistent Data Directory | `C:\ProgramData\JGF\` | Preserved across uninstalls and upgrades |
| Encrypted DB Secret & Auto-Backup Vault | `C:\ProgramData\JGF\vault.dat` | Protected via Windows DPAPI (`DataProtectionScope.LocalMachine`) |
| Rolling Local Backups (30 files kept) | `C:\ProgramData\JGF\Backups\` | AES-256 `.enc` snapshots of `pg_dump` |
| Application Logs | `C:\ProgramData\JGF\Logs\jgf-log-*.txt` | Rolling daily Serilog logs (14 days retained) |
| Production App Config | `C:\ProgramData\JGF\appsettings.json` | Fallback to `{app}\appsettings.json` |
| Word & PDF Templates | `{app}\Templates\` | `JGF_Finance_Jewel_Loan_Forms.docx` and `.pdf` |

---

## 2. Security Architecture

1. **Application Authentication (`Users`, `AuthService`)**
   - Passwords hashed with BCrypt.
   - Roles: `Owner`, `Manager`, `Cashier` with RBAC permissions enforced by `IPermissionService`.
   - Automatic lockout after repeated failed attempts (`MaxFailedAttempts` = 5, 15-minute lockout) + 10-minute idle screen lock.
   - All critical edits, overrides, deletes, and logons recorded in `AuditLogs` (**Settings > Audit Trail**).
2. **Database & Secret Protection**
   - PostgreSQL authentication configured via `scram-sha-256` in `pg_hba.conf`.
   - Connection credentials and automatic backup passphrases are protected on Windows via **DPAPI (`LocalMachine`)** inside `C:\ProgramData\JGF\vault.dat` instead of storing plain passwords after setup.
   - Backups exported to disk and Cloud Sync folders are encrypted using **AES-256** (`AesEncryptionService`).
   - Windows BitLocker (OS volume encryption) is recommended for full physical disk protection on PC1.
3. **Optional Machine-Bound Licensing (`LicenseVerifier`)**
   - Disabled by default (`"Licensing": { "Enabled": false }` in `appsettings.json`).
   - To enable hardware locking:
     1. Set `"Licensing": { "Enabled": true }` in `appsettings.json`.
     2. Read the target PC's fingerprint (`LicenseVerifier.ComputeMachineFingerprint(Environment.MachineName, MachineGuid)` — also shown in the license prompt on failure).
     3. Generate the key with `LicenseVerifier.ComputeExpectedKey(fingerprint)` and store it in `C:\ProgramData\JGF\license.key`.

---

## 3. Automated Backups & Fresh-PC Disaster Recovery

### Automatic Backup Cadence
- **In-App Timer:** Every **30 minutes** (`Backup:AutoIntervalMinutes` in `appsettings.json`), encrypted with the machine vault passphrase (`vault.dat`), synced to `CloudSyncPath` + `LanSharePath`.
- **On App Close:** Automatically runs an encrypted backup before closing (`Backup:BackupOnClose`: `true`).
- **Windows Task Scheduler (PC1 Server Install):** Daily 9:00 PM scheduled task `JGF-Daily-Automated-Backup` calling `scripts\backup\run-automated-backup.ps1`.
- **Retention:** Local `C:\ProgramData\JGF\Backups` retains the latest **30** encrypted `.enc` files; Cloud Sync folder copies are never purged by JGF.

> **Important Owner Note:** If you create backups with a manual passphrase and need to restore on a brand-new PC, keep that passphrase written down safely in a locked safe. Backups encrypted only with a machine's DPAPI `AutoBackupPassphrase` cannot be decrypted on a *different* PC because Windows DPAPI keys are machine-bound. Use a manual **Owner Passphrase** on **Settings > Database Backup & Test Restore** for portable cloud backups before migrating PCs.

### Restoring Onto a Fresh PC
1. Install **PostgreSQL 18** and run **`JGF_Setup_v1.2.0.exe`**.
2. Complete the First-Run Wizard (temporary setup) and sign in as Owner.
3. Open **Settings > Database Backup & Test Restore**:
   - Browse to your latest `.enc` file from OneDrive/Google Drive/USB.
   - Enter the **Encryption Master Passphrase** used to create that backup.
   - Click **Test Restore ('jgf_test_db')** first (create `jgf_test_db` in PostgreSQL if not present) to verify integrity.
   - Click **Restore to Live DB**, confirm the warning prompt, and restart JGF.
4. Alternatively, run the command-line audit drill to verify dump + restore parity on PostgreSQL:
   ```powershell
   $env:PGPASSWORD = '<postgres_password>'
   powershell -NoProfile -ExecutionPolicy Bypass -File "tests\drills\test-backup-restore.ps1"
   ```

---

## 4. Troubleshooting

| Symptom | Likely Cause | Resolution |
| --- | --- | --- |
| *PostgreSQL Not Reachable (`127.0.0.1:5432`)* | PostgreSQL Windows service stopped | Run `services.msc`, start `postgresql-x64-18`, click **Retry Connection** |
| *PC2 cannot connect to PC1 (`<PC1_IP>:5432`)* | Firewall blocking TCP 5432 or stale IP | On PC1 run elevated `scripts\security\configure-windows-firewall.ps1 -Pc2IpAddress <PC2_IP>` and `harden-postgresql.ps1`; verify PC1's network profile is **Private** |
| *Password authentication failed for user `jgf_app`* | Password mismatch or `pg_hba.conf` order | Run `scripts\security\harden-postgresql.ps1` with the matching password and re-save in **Settings > Database Connection Settings** |
| *Backup succeeded only as schema or `pg_dump` not found* | PostgreSQL `bin\` missing or non-standard path | Install PostgreSQL 18 on PC1 under `C:\Program Files\PostgreSQL\18\bin\` |
| *Unexpected app crash / UI error* | Unhandled exception | Check `C:\ProgramData\JGF\Logs\jgf-log-*.txt` and share the latest file with support |

---

## 5. Rebuilding & Releasing an Update

### Build Commands (Developer PC)
Prerequisites: **.NET SDK (8+)**, **Inno Setup 6 (`ISCC.exe`)**.
1. Bump `<Version>` and `<AssemblyVersion>` in `Directory.Build.props`.
2. (Optional) Place PostgreSQL offline setup at `packaging\prerequisites\postgresql-installer.exe` if you want it embedded inside the Server setup.
3. Run the release build script from the repository root:
   ```powershell
   powershell -NoProfile -ExecutionPolicy Bypass -File ".\build-installer.ps1"
   ```
4. Artifacts produced in `Releases\`:
   - `JGF_Setup_v<Version>.exe`
   - `JGF-Server-Setup-<Version>.exe`
   - `JGF-Client-Setup-<Version>.exe`
   - `JGF_Portable_v<Version>.zip`

### Deploying Updates to Client PC
- Always back up first (automatic via installer pre-backup and **Settings > Safe Update Wizard**).
- Run the new `JGF_Setup_v<Version>.exe` over the existing installation.
- On launch, `DbInitializer` applies additive idempotent schema migrations automatically and updates `AppMetadata`.
