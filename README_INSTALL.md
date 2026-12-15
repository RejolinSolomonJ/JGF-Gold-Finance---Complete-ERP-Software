# Jeba Gold Finance (JGF) — Installation Guide (v1.2.0)

This 1-page guide walks you through installing **Jeba Gold Finance (JGF)** on a standalone Windows PC or a 2-PC shop counter LAN setup (PC1 Server + optional PC2 Client).

---

## System Requirements
- **OS:** Windows 10 or Windows 11 (64-bit)
- **Screen Resolution:** `1366x768` minimum (`1920x1080` recommended)
- **Runtime:** **.NET Desktop Runtime is already bundled** (self-contained `win-x64` package — no separate .NET install needed)
- **Database Engine (PC1 only):** PostgreSQL 18 (uses `scram-sha-256` on port `5432`)

---

## Option A — Standard Windows Installer (Recommended)

### 1. Primary Shop PC (PC1 — Server + Counter 1)
1. Install **PostgreSQL 18** first if it is not already installed on PC1 (unless `packaging\prerequisites\postgresql-installer.exe` was bundled into your setup).
2. Double-click **`Releases\JGF_Setup_v1.2.0.exe`** (or `Releases\JGF-Server-Setup-1.2.0.exe`).
3. Click **Yes** if Windows UAC asks for Administrator permission (needed to install under Program Files, register the Tamil font `Noto Sans Tamil`, configure `C:\ProgramData\JGF`, set Firewall rules, and register PostgreSQL roles).
4. Follow **Next > Next > Install**:
   - **Installation Folder:** Default `C:\Program Files\JGF` (your data is stored outside the install folder in PostgreSQL and `C:\ProgramData\JGF` so upgrades never erase shop records).
   - **JGF Server (PC1) Configuration page:**
     - Enter PostgreSQL `postgres` superuser password.
     - Enter PC2 LAN IP (if using a second counter PC; otherwise keep default).
     - Set a strong password for the application database user `jgf_app`.
   - Keep **Create a desktop shortcut** checked and click **Install > Finish**.

### 2. First-Run Setup Wizard (PC1 First Launch)
When you open **Jeba Gold Finance** for the first time on a fresh database:
1. The **First-Run Shop Setup Wizard** appears automatically.
2. Fill in:
   - **Business / Shop Name** (`Jeba Gold Finance`)
   - **Address & Licence No.** (`TN–2020261208108`) & **Phone** (`8220557680`)
   - **Owner Account:** Full Name, Login Username, and Password (minimum 6 characters)
   - **Default Scheme Monthly Interest %** and **Cloud / Local Backup Folder**
3. Click **Save & Start Using JGF**, then sign in with the Owner account you just created.

---

## Option B — Optional Counter 2 PC (PC2 Client over LAN)
1. Double-click **`Releases\JGF-Client-Setup-1.2.0.exe`** on PC2 (no PostgreSQL install needed on PC2).
2. On **JGF Client (PC2) Connection Settings**, enter **PC1's LAN IP** and the `jgf_app` password set during PC1 installation.
3. Launch JGF and sign in using a Manager or Cashier account created from PC1.

---

## Option C — Portable ZIP Fallback (Zero-Install)
1. Extract **`Releases\JGF_Portable_v1.2.0.zip`** to any folder (for example `C:\JGF_Portable\`).
2. Edit `appsettings.json` inside that folder to point `DefaultConnection` to your PostgreSQL host and credentials.
3. Double-click **`JGF.Desktop.exe`** (ensure PostgreSQL 18 is running on the host).
