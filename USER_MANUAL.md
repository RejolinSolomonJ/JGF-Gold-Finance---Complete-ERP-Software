# Jeba Gold Finance (JGF) — Shop Owner User Manual

Welcome to **Jeba Gold Finance (`JGF`)**. This guide explains daily shop operations without technical jargon.

---

## 1. Signing In & Screen Lock
- Open **Jeba Gold Finance** from the Desktop icon and sign in with your **Username** and **Password**.
- After **5 failed login attempts**, the account temporarily locks for **15 minutes** to protect against unauthorized access.
- If a workstation sits idle for **10 minutes**, JGF locks the screen automatically (`ScreenLockDialog`); enter your password to unlock or log out.

---

## 2. Daily Opening Routine (Gold Rate)
1. Go to **Masters > Daily Gold Rate**.
2. Confirm today's 22K / 916 per-gram rate before creating new loans.

---

## 3. Adding a Customer (**Customers > Customer Profile & KYC**)
1. Click **Customers > Customer Profile & KYC**.
2. Enter the **10-digit Mobile Number**, **Full Name (English)**, optional **Tamil Name**, **Address**, and mandatory KYC fields:
   - **Aadhaar Number** (12 digits, mandatory)
   - **Nominee Name** and **Relationship** (mandatory — automatically carries over into new loans)
3. Capture or attach the customer's photo if required and save.

---

## 4. Issuing a New Jewel Loan (**Loans > New Loan Entry**)
1. Open **Loans > New Loan Entry**.
2. Click **Select Customer** and choose the borrower — **Nominee Name** and **Relationship** import automatically.
3. Choose the **Loan Scheme** and **Pledge Date** (`dd-MM-yyyy`).
4. Under **Collateral Jewels Breakdown**, select each ornament, quantity, gross weight (`g`), stone/dust deduction (`g`), purity `%`, and click **+ Add to List**. Net weight and Max LTV amount calculate automatically.
5. Enter **Loan Amount Disbursed** (supports typing a custom amount, including above Max LTV with Owner Override Reason when authorized).
6. Click **Disburse Loan & Print Ticket**.

### Printing Forms, Pledge Tickets & PDFs
- **Standard Word Pledge Form (`JGF_Finance_Jewel_Loan_Forms.docx`)**: Automatically fills borrower details, Aadhaar, Nominee, jewel items, weights, loan number, date, and shop Licence No. (`TN–2020261208108`) & Phone (`8220557680`).
- **Standard vs Thermal Print Preview**: Use the format selector (**Standard A4/A5** or **Thermal Printer 80mm Roll**) to preview before printing or exporting to PDF.

---

## 5. Collecting Interest, Part-Payments & Redemptions (**Receipts > Loan Receipts & Redemption**)
1. Search and select the active Loan Number or Customer.
2. JGF automatically calculates accrued **Simple, Compound, or Amount-Slab Interest**, rebates, and penal charges up to the receipt date (`dd-MM-yyyy`).
3. Choose:
   - **Interest Payment** (collect due interest),
   - **Partial Principal + Interest** (reduces remaining principal),
   - **Part-Release of Items** (release selected ornaments upon proportional payment), or
   - **Full Redemption & Close Loan** (closes loan once full principal, interest, and charges are settled).
4. Save and open the Receipt Actions window to preview/print on A4/A5 or an 80mm thermal receipt printer.

---

## 6. Overdue Loans, Auction Notices & Re-Pledge
- **Notices & Auction > Overdue Loans, Notices & Auctions:** View maturing/overdue accounts and generate notices.
- **Re-Pledge > Bank Re-Pledge Dashboard & Payments:** Track pledged packets transferred to banks/NBFCs and reconcile closures.

---

## 7. Reports & Daily Reconciliation
- **Reports > Gold Loan Operational Reports:** Active pledges, overdue summary, interest register, and redemptions.
- **Accounts > Day Book & Cash Vouchers / Financial Reports / Accounts Integrity Audit:** Verify opening cash + receipts − disbursements = closing cash balance.
- **Accounts > Day-End Close:** Lock the day's cash tally cleanly at closing time.

---

## 8. Daily Backups & Recovery (**Settings > Database Backup & Test Restore**)
- JGF saves encrypted backups **automatically every 30 minutes** and **when you close the app** (keeping the latest **30 local encrypted backups** in `C:\ProgramData\JGF\Backups` plus copying every backup to your configured **Cloud Sync folder** such as OneDrive or Google Drive).
- To take a manual backup immediately:
  1. Go to **Settings > Database Backup & Test Restore**.
  2. Enter your **Encryption Master Passphrase** (or check **Use This PC's Automatic Vault Key** if on the same PC).
  3. Click **Run Encrypted Backup Now**.
