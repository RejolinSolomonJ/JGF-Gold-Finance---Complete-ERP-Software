using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Text;
using System.Xml;
using System.Xml.Linq;
using JGF.Domain.Entities;
using Microsoft.Win32;
using Serilog;

namespace JGF.Desktop.Common;

/// <summary>
/// Pre-fills the user's authentic Word Document template (JGF_Finance_Jewel_Loan_Forms.docx)
/// with 100% exact alignment, tables, Tamil wording, and formatting preserved.
/// </summary>
public static class LoanWordDocumentHelper
{
    private static readonly XNamespace W = "http://schemas.openxmlformats.org/wordprocessingml/2006/main";

    /// <summary>
    /// Finds the master template docx file on disk.
    /// </summary>
    public static string? FindTemplatePath()
    {
        var candidates = new[]
        {
            Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "Templates", "JGF_Finance_Jewel_Loan_Forms.docx"),
            Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "JGF_Finance_Jewel_Loan_Forms.docx"),
            Path.Combine(Environment.CurrentDirectory, "Templates", "JGF_Finance_Jewel_Loan_Forms.docx"),
            Path.Combine(Environment.CurrentDirectory, "JGF_Finance_Jewel_Loan_Forms.docx"),
            Path.Combine(Path.GetDirectoryName(AppDomain.CurrentDomain.BaseDirectory) ?? "", "JGF_Finance_Jewel_Loan_Forms.docx"),
            @"C:\Users\Rejolin Solomon J\Downloads\JGF Finance Software\JGF_Finance_Jewel_Loan_Forms.docx",
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Downloads", "JGF_Finance_Jewel_Loan_Forms.docx"),
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Downloads", "JGF Finance Software", "JGF_Finance_Jewel_Loan_Forms.docx")
        };

        foreach (var path in candidates)
        {
            if (File.Exists(path)) return path;
        }

        return null;
    }

    /// <summary>
    /// Generates a filled Word (.docx) document for the given loan, customer, and scheme.
    /// </summary>
    public static string GenerateFilledDocument(Loan loan, Customer customer, Scheme scheme, string? targetPath = null)
    {
        var templatePath = FindTemplatePath();
        if (templatePath == null || !File.Exists(templatePath))
        {
            throw new FileNotFoundException("Master Word document template 'JGF_Finance_Jewel_Loan_Forms.docx' was not found.");
        }

        if (string.IsNullOrWhiteSpace(targetPath))
        {
            var tempDir = Path.Combine(Path.GetTempPath(), "JGF_Tickets");
            Directory.CreateDirectory(tempDir);
            var safeLoanNo = loan.LoanNumber.Replace('/', '_').Replace('\\', '_');
            targetPath = Path.Combine(tempDir, $"JGF_PawnTicket_{safeLoanNo}_{DateTime.Now:yyyyMMdd_HHmmss}.docx");
        }

        // Copy template to target
        File.Copy(templatePath, targetPath, overwrite: true);

        var items = loan.Items?.ToList() ?? new List<LoanItem>();
        var totalQty = items.Count > 0 ? items.Sum(i => i.Quantity) : 1;
        var totalGross = items.Count > 0 ? items.Sum(i => i.GrossWeight) : loan.GrossWeight;
        var totalNet = items.Count > 0 ? items.Sum(i => i.NetWeight) : loan.NetWeight;
        var nomineeRaw = !string.IsNullOrWhiteSpace(loan.NomineeName) ? loan.NomineeName : customer.NomineeName;
        var nominee = string.IsNullOrWhiteSpace(nomineeRaw) ? "________________" : nomineeRaw.Trim();
        var guardian = string.IsNullOrWhiteSpace(customer.FatherOrHusbandName) ? "________________" : customer.FatherOrHusbandName.Trim();
        var wordsAmount = AmountToWordsHelper.ToIndianRupees(loan.LoanAmount);

        var addressParts = new List<string>();
        if (!string.IsNullOrWhiteSpace(customer.Address)) addressParts.Add(customer.Address.Trim());
        if (!string.IsNullOrWhiteSpace(customer.City) && (customer.Address == null || !customer.Address.Contains(customer.City.Trim(), StringComparison.OrdinalIgnoreCase)))
            addressParts.Add(customer.City.Trim());
        if (!string.IsNullOrWhiteSpace(customer.Pincode) && (customer.Address == null || !customer.Address.Contains(customer.Pincode.Trim())))
            addressParts.Add(customer.Pincode.Trim());
        var fullAddress = addressParts.Count > 0 ? string.Join(", ", addressParts) : "________________";

        var jewelDetails = items.Count > 0
            ? string.Join(", ", items.Select(i => $"{(string.IsNullOrWhiteSpace(i.Description) ? (i.JewelType?.Name ?? "Gold") : i.Description.Trim())} ({i.Quantity})"))
            : $"Gold Ornament ({totalQty})";

        // Open docx package and update word/document.xml
        using (var zip = ZipFile.Open(targetPath, ZipArchiveMode.Update))
        {
            var entry = zip.GetEntry("word/document.xml");
            if (entry != null)
            {
                XDocument xDoc;
                using (var s = entry.Open())
                {
                    xDoc = XDocument.Load(s);
                }

                // Clean proofErr tags that break runs
                xDoc.Descendants(W + "proofErr").Remove();

                // Process paragraphs and replace placeholders
                var paragraphs = xDoc.Descendants(W + "p").ToList();
                foreach (var p in paragraphs)
                {
                    var tNodes = p.Descendants(W + "t").ToList();
                    if (tNodes.Count == 0) continue;

                    var pText = string.Concat(tNodes.Select(t => t.Value));
                    var trimmed = pText.Trim();

                    // 1. G.L.No :
                    if (trimmed.StartsWith("G.L.No", StringComparison.Ordinal) && !pText.Contains(loan.LoanNumber))
                    {
                        ReplaceRunText(tNodes, pText, $"G.L.No : {loan.LoanNumber}");
                        continue;
                    }

                    // 2. தேதி : (in top deed table)
                    if (trimmed == "தேதி :" || trimmed.StartsWith("தேதி :", StringComparison.Ordinal))
                    {
                        ReplaceRunText(tNodes, pText, $"தேதி : {loan.PledgeDate:dd-MM-yyyy}");
                        continue;
                    }

                    // 3. கடன் தொகை ரூபாய் : / /- (two-line cell in Table 4 or single-line)
                    if (trimmed == "/-")
                    {
                        ReplaceRunText(tNodes, pText, $"₹ {loan.LoanAmount:N2} /-");
                        continue;
                    }
                    if (pText.Contains("கடன் தொகை ரூபாய் :") && pText.Contains("…"))
                    {
                        ReplaceRunText(tNodes, pText, $"கடன் தொகை ரூபாய் : ₹ {loan.LoanAmount:N2} /-");
                        continue;
                    }

                    // 4. உறுப்பினர் எண்: ……………………… ஊர்: ………………………………………………
                    if (pText.Contains("உறுப்பினர் எண்:") && pText.Contains("ஊர்:"))
                    {
                        ReplaceRunText(tNodes, pText, $"உறுப்பினர் எண்: {customer.Code}                ஊர்: {fullAddress}");
                        continue;
                    }

                    // 5. திரு/திருமதி: …………………………………………… மகன்/மகள்/கணவர்/மனைவி: ……………………………………………
                    if (pText.Contains("திரு/திருமதி:") && pText.Contains("மகன்/மகள்/கணவர்/மனைவி:"))
                    {
                        ReplaceRunText(tNodes, pText, $"திரு/திருமதி: {customer.Name}   மகன்/மகள்/கணவர்/மனைவி: {guardian}");
                        continue;
                    }

                    // 6. நான் மேற்படி நிறுவனத்தில் இருந்து... (preserve bold '6 மாதத்திற்குள்' in subsequent run)
                    if (pText.Contains("நான் மேற்படி நிறுவனத்தில் இருந்து") && pText.Contains("தொகை ரூபாய்"))
                    {
                        foreach (var tn in tNodes)
                        {
                            if (tn.Value.Contains("(Rupees …………………………………………………………)"))
                                tn.Value = tn.Value.Replace("(Rupees …………………………………………………………)", $"(Rupees {wordsAmount})");
                            if (tn.Value.Contains("தொகை ரூபாய் ………………………"))
                                tn.Value = tn.Value.Replace("தொகை ரூபாய் ………………………", $"தொகை ரூபாய் ₹ {loan.LoanAmount:N2} /-");
                        }
                        continue;
                    }

                    // 7. என்னுடைய பிற்கால அவகாசியான திரு/திருமதி...
                    if (pText.Contains("என்னுடைய பிற்கால அவகாசியான திரு/திருமதி"))
                    {
                        var newText = pText.Replace("திரு/திருமதி …………………………", $"திரு/திருமதி {nominee}");
                        ReplaceRunText(tNodes, pText, newText);
                        continue;
                    }

                    // 8. Nominee Name : (must be checked BEFORE Name :)
                    if (trimmed.StartsWith("Nominee Name :", StringComparison.Ordinal))
                    {
                        var nomineeDisplay = string.IsNullOrWhiteSpace(loan.NomineeRelationship)
                            ? nominee
                            : $"{nominee} ({loan.NomineeRelationship.Trim()})";
                        ReplaceRunText(tNodes, pText, $"Nominee Name : {nomineeDisplay}");
                        continue;
                    }

                    // 9. Name : (Office copy & Customer slip)
                    if (trimmed.StartsWith("Name :", StringComparison.Ordinal))
                    {
                        ReplaceRunText(tNodes, pText, $"Name : {customer.Name}");
                        continue;
                    }

                    // 10. Loan No : (Office copy & Customer copy)
                    if (trimmed.StartsWith("Loan No :", StringComparison.Ordinal) && !pText.Contains(loan.LoanNumber))
                    {
                        ReplaceRunText(tNodes, pText, $"Loan No : {loan.LoanNumber}");
                        continue;
                    }

                    // 11. Amount : (matches both dotted and spaced placeholders)
                    if (trimmed.StartsWith("Amount :", StringComparison.Ordinal))
                    {
                        ReplaceRunText(tNodes, pText, $"Amount : ₹ {loan.LoanAmount:N2} /-");
                        continue;
                    }

                    // 12. Loan Date :
                    if (trimmed.StartsWith("Loan Date :", StringComparison.Ordinal) && !pText.Contains(loan.PledgeDate.ToString("dd-MM-yyyy")))
                    {
                        ReplaceRunText(tNodes, pText, $"Loan Date : {loan.PledgeDate:dd-MM-yyyy}");
                        continue;
                    }

                    // 13. Customer ID :
                    if (trimmed.StartsWith("Customer ID :", StringComparison.Ordinal) && !pText.Contains(customer.Code))
                    {
                        ReplaceRunText(tNodes, pText, $"Customer ID : {customer.Code}");
                        continue;
                    }

                    // 14. Address : and Scheme :
                    if (pText.Contains("Address :") && pText.Contains("Scheme :"))
                    {
                        ReplaceRunText(tNodes, pText, $"Address : {customer.Name}, {fullAddress}  |  Scheme : {scheme.Name}");
                        continue;
                    }
                    else if (trimmed.StartsWith("Address :", StringComparison.Ordinal))
                    {
                        ReplaceRunText(tNodes, pText, $"Address : {fullAddress}");
                        continue;
                    }
                    else if (trimmed.StartsWith("Scheme :", StringComparison.Ordinal) && !pText.Contains(scheme.Name))
                    {
                        ReplaceRunText(tNodes, pText, $"Scheme : {scheme.Name}");
                        continue;
                    }

                    // 15. Jewel Details :
                    if (trimmed.StartsWith("Jewel Details :", StringComparison.Ordinal))
                    {
                        ReplaceRunText(tNodes, pText, $"Jewel Details : {jewelDetails}");
                        continue;
                    }

                    // 16. Ph :
                    if (trimmed.StartsWith("Ph :", StringComparison.Ordinal) && !pText.Contains(customer.Phone))
                    {
                        ReplaceRunText(tNodes, pText, $"Ph : {customer.Phone}");
                        continue;
                    }

                    // 17. Total Qty :
                    if (trimmed.StartsWith("Total Qty :", StringComparison.Ordinal))
                    {
                        ReplaceRunText(tNodes, pText, $"Total Qty : {totalQty}");
                        continue;
                    }

                    // 18. Gross Weight :
                    if (trimmed.StartsWith("Gross Weight :", StringComparison.Ordinal))
                    {
                        ReplaceRunText(tNodes, pText, $"Gross Weight : {totalGross:F3} g");
                        continue;
                    }

                    // 19. Net Weight :
                    if (trimmed.StartsWith("Net Weight :", StringComparison.Ordinal))
                    {
                        ReplaceRunText(tNodes, pText, $"Net Weight : {totalNet:F3} g");
                        continue;
                    }

                    // 20. திருப்ப வேண்டிய கடைசி தேதி :
                    if (pText.Contains("திருப்ப வேண்டிய கடைசி தேதி :") && !pText.Contains(loan.MaturityDate.ToString("dd-MM-yyyy")))
                    {
                        ReplaceRunText(tNodes, pText, $"திருப்ப வேண்டிய கடைசி தேதி : {loan.MaturityDate:dd-MM-yyyy}");
                        continue;
                    }

                    // 21. Nominee in Office Declaration: திரு/திருமதி ………………… [உண்மையான
                    if (pText.Contains("திரு/திருமதி") && pText.Contains("[உண்மையான உரிமையாளர்"))
                    {
                        var newText = pText.Replace("திரு/திருமதி …………………", $"திரு/திருமதி {nominee}");
                        ReplaceRunText(tNodes, pText, newText);
                        continue;
                    }
                }

                // Populate Table 1 (Jewel items table in Office Copy)
                PopulateJewelItemsTable(xDoc, items, totalQty, totalGross, totalNet);

                // Save modified XML back to docx zip entry
                entry.Delete();
                var newEntry = zip.CreateEntry("word/document.xml", CompressionLevel.Fastest);
                using (var writer = new StreamWriter(newEntry.Open(), Encoding.UTF8))
                {
                    xDoc.Save(writer);
                }
            }
        }

        return targetPath;
    }

    private static void ReplaceRunText(List<XElement> tNodes, string oldPart, string newFull)
    {
        var text = string.Concat(tNodes.Select(t => t.Value));
        var replaced = text.Contains(oldPart) ? text.Replace(oldPart, newFull) : newFull;

        tNodes[0].Value = replaced;
        for (int i = 1; i < tNodes.Count; i++)
        {
            tNodes[i].Value = string.Empty;
        }
    }

    private static void PopulateJewelItemsTable(XDocument xDoc, List<LoanItem> items, int totalQty, decimal totalGross, decimal totalNet)
    {
        try
        {
            var tables = xDoc.Descendants(W + "tbl").ToList();
            // Find the jewel items table (contains headers: Jewel Name, JType, Qty, G.Weight, N.Weight)
            var jewelTable = tables.FirstOrDefault(t =>
                t.Descendants(W + "t").Any(tNode => tNode.Value.Contains("Jewel Name")) &&
                t.Descendants(W + "t").Any(tNode => tNode.Value.Contains("G.Weight")));

            if (jewelTable == null) return;

            var rows = jewelTable.Descendants(W + "tr").ToList();
            if (rows.Count < 2) return;

            // Row 0 is header (5 columns), middle rows may be merged spacer rows, Last row is Totals row
            var headerRow = rows[0];
            var existingDataRow = rows.Count >= 3 && rows[1].Descendants(W + "tc").Count() >= 5 ? rows[1] : null;
            var totalsRow = rows.Last();

            // Build a 5-column data row prototype: use existing unmerged data row if present, else clone header row & unbold
            XElement templateRow;
            if (existingDataRow != null)
            {
                templateRow = new XElement(existingDataRow);
            }
            else
            {
                templateRow = new XElement(headerRow);
                templateRow.Descendants(W + "b").Remove();
                templateRow.Descendants(W + "bCs").Remove();
                var trHeight = templateRow.Descendants(W + "trHeight").FirstOrDefault();
                if (trHeight != null) trHeight.SetAttributeValue(W + "val", "280");
            }

            // Clear existing middle rows between header and totals
            for (int i = 1; i < rows.Count - 1; i++)
            {
                rows[i].Remove();
            }

            if (items.Count == 0)
            {
                // Insert one generic row
                var newRow = new XElement(templateRow);
                SetRowCells(newRow, "Gold Jewel", "Gold", totalQty.ToString(), $"{totalGross:F3}", $"{totalNet:F3}");
                totalsRow.AddBeforeSelf(newRow);
            }
            else
            {
                foreach (var item in items)
                {
                    var newRow = new XElement(templateRow);
                    var jType = item.JewelType?.Name ?? "Gold";
                    var name = string.IsNullOrWhiteSpace(item.Description) ? jType : item.Description;
                    SetRowCells(newRow, name, jType, item.Quantity.ToString(), $"{item.GrossWeight:F3}", $"{item.NetWeight:F3}");
                    totalsRow.AddBeforeSelf(newRow);
                }
            }

            // Ensure totals row values are updated (handling split runs safely)
            foreach (var cell in totalsRow.Descendants(W + "tc"))
            {
                var tNodes = cell.Descendants(W + "t").ToList();
                if (tNodes.Count == 0) continue;
                var cellText = string.Concat(tNodes.Select(t => t.Value));
                if (cellText.Contains("Total Qty") && !cellText.Contains(totalQty.ToString()))
                    ReplaceRunText(tNodes, cellText, $"Total Qty : {totalQty}");
                else if (cellText.Contains("Gross Weight") && !cellText.Contains(totalGross.ToString("F3")))
                    ReplaceRunText(tNodes, cellText, $"Gross Weight : {totalGross:F3} g");
                else if (cellText.Contains("Net Weight") && !cellText.Contains(totalNet.ToString("F3")))
                    ReplaceRunText(tNodes, cellText, $"Net Weight : {totalNet:F3} g");
            }
        }
        catch (Exception ex)
        {
            Log.Warning(ex, "Failed to dynamically populate jewel items table in Word document.");
        }
    }

    private static void SetRowCells(XElement row, string jewelName, string jType, string qty, string gWt, string nWt)
    {
        var cells = row.Descendants(W + "tc").ToList();
        if (cells.Count >= 5)
        {
            SetCellText(cells[0], jewelName);
            SetCellText(cells[1], jType);
            SetCellText(cells[2], qty);
            SetCellText(cells[3], gWt);
            SetCellText(cells[4], nWt);
        }
    }

    private static void SetCellText(XElement cell, string text)
    {
        var tNodes = cell.Descendants(W + "t").ToList();
        if (tNodes.Count > 0)
        {
            tNodes[0].Value = text;
            for (int i = 1; i < tNodes.Count; i++) tNodes[i].Value = string.Empty;
        }
        else
        {
            cell.Add(new XElement(W + "p", new XElement(W + "r", new XElement(W + "t", text))));
        }
    }

    public static string? FindWinWordExe()
    {
        var standardPaths = new[]
        {
            @"C:\Program Files\Microsoft Office\Root\Office16\WINWORD.EXE",
            @"C:\Program Files (x86)\Microsoft Office\Root\Office16\WINWORD.EXE",
            @"C:\Program Files\Microsoft Office\Office16\WINWORD.EXE",
            @"C:\Program Files (x86)\Microsoft Office\Office16\WINWORD.EXE",
            @"C:\Program Files\Microsoft Office\Office15\WINWORD.EXE",
            @"C:\Program Files (x86)\Microsoft Office\Office15\WINWORD.EXE"
        };

        foreach (var path in standardPaths)
        {
            if (File.Exists(path)) return path;
        }

        try
        {
            using var key = Registry.LocalMachine.OpenSubKey(@"SOFTWARE\Microsoft\Windows\CurrentVersion\App Paths\winword.exe");
            var val = key?.GetValue("")?.ToString();
            if (!string.IsNullOrWhiteSpace(val) && File.Exists(val)) return val;
        }
        catch { }

        return null;
    }

    /// <summary>
    /// Generates the filled document and opens it directly in Microsoft Word or default viewer.
    /// </summary>
    public static bool OpenInWord(Loan loan, Customer customer, Scheme scheme)
    {
        try
        {
            var filledPath = GenerateFilledDocument(loan, customer, scheme);

            var winwordPath = FindWinWordExe();
            if (winwordPath != null && File.Exists(winwordPath))
            {
                var psi = new ProcessStartInfo
                {
                    FileName = winwordPath,
                    Arguments = $"\"{filledPath}\"",
                    UseShellExecute = true,
                    WindowStyle = ProcessWindowStyle.Normal
                };
                Process.Start(psi);
                return true;
            }

            Process.Start(new ProcessStartInfo(filledPath)
            {
                UseShellExecute = true,
                WindowStyle = ProcessWindowStyle.Normal
            });
            return true;
        }
        catch (Exception ex)
        {
            Log.Error(ex, "Failed to open filled Word document.");
            System.Windows.MessageBox.Show($"Failed to open Word document: {ex.Message}", "Word Document Error", System.Windows.MessageBoxButton.OK, System.Windows.MessageBoxImage.Error);
            return false;
        }
    }

    /// <summary>
    /// Sends the pre-filled Word document directly to the printer using Microsoft Word automation or shell verb.
    /// </summary>
    public static bool PrintWordDocumentDirectly(Loan loan, Customer customer, Scheme scheme)
    {
        try
        {
            var filledPath = GenerateFilledDocument(loan, customer, scheme);

            // Attempt printing via Word COM
            Type? wordType = Type.GetTypeFromProgID("Word.Application");
            if (wordType != null)
            {
                dynamic? wordApp = Activator.CreateInstance(wordType);
                if (wordApp != null)
                {
                    try
                    {
                        wordApp.Visible = false;
                        dynamic doc = wordApp.Documents.Open(filledPath);
                        doc.PrintOut();
                        doc.Close(false);
                        return true;
                    }
                    finally
                    {
                        wordApp.Quit();
                        System.Runtime.InteropServices.Marshal.ReleaseComObject(wordApp);
                    }
                }
            }

            // Fallback to shell print verb
            var psi = new ProcessStartInfo(filledPath)
            {
                Verb = "print",
                UseShellExecute = true,
                CreateNoWindow = true,
                WindowStyle = ProcessWindowStyle.Hidden
            };
            Process.Start(psi);
            return true;
        }
        catch (Exception ex)
        {
            Log.Error(ex, "Failed to send Word document directly to printer.");
            System.Windows.MessageBox.Show($"Failed to send to printer: {ex.Message}", "Print Error", System.Windows.MessageBoxButton.OK, System.Windows.MessageBoxImage.Error);
            return false;
        }
    }

    /// <summary>
    /// Converts a filled Word document to high-resolution vector PDF using Word's native engine.
    /// </summary>
    public static bool ExportWordToPdf(Loan loan, Customer customer, Scheme scheme, string targetPdfPath)
    {
        try
        {
            var filledPath = GenerateFilledDocument(loan, customer, scheme);

            Type? wordType = Type.GetTypeFromProgID("Word.Application");
            if (wordType != null)
            {
                dynamic? wordApp = Activator.CreateInstance(wordType);
                if (wordApp != null)
                {
                    try
                    {
                        wordApp.Visible = false;
                        dynamic doc = wordApp.Documents.Open(filledPath);
                        doc.SaveAs2(targetPdfPath, 17); // 17 = wdFormatPDF
                        doc.Close(false);
                        return true;
                    }
                    finally
                    {
                        wordApp.Quit();
                        System.Runtime.InteropServices.Marshal.ReleaseComObject(wordApp);
                    }
                }
            }
        }
        catch (Exception ex)
        {
            Log.Warning(ex, "Word COM PDF conversion failed; falling back to internal PDF renderer.");
        }
        return false;
    }

    /// <summary>
    /// Shows SaveFileDialog and saves the pre-filled Word document to user's desired location.
    /// </summary>
    public static bool SaveWordDocument(Loan loan, Customer customer, Scheme scheme, System.Windows.Window? owner = null)
    {
        try
        {
            var safeLoanNo = loan.LoanNumber.Replace('/', '_').Replace('\\', '_');
            var sfd = new SaveFileDialog
            {
                Title = "Save Jewel Loan Word Document (ரசீது & கடன் பத்திரம்)",
                Filter = "Word Document (*.docx)|*.docx|All Files (*.*)|*.*",
                FileName = $"JGF_PawnTicket_{safeLoanNo}_{DateTime.Today:yyyyMMdd}.docx"
            };

            if (sfd.ShowDialog(owner) != true) return false;

            GenerateFilledDocument(loan, customer, scheme, sfd.FileName);

            var res = System.Windows.MessageBox.Show(
                $"Jewel Loan Word document saved successfully!\n\nFile: {sfd.FileName}\n\nWould you like to open it now?",
                "Document Saved",
                System.Windows.MessageBoxButton.YesNo,
                System.Windows.MessageBoxImage.Information);

            if (res == System.Windows.MessageBoxResult.Yes)
            {
                Process.Start(new ProcessStartInfo(sfd.FileName) { UseShellExecute = true });
            }

            return true;
        }
        catch (Exception ex)
        {
            Log.Error(ex, "Failed to save Word document.");
            System.Windows.MessageBox.Show($"Failed to save Word document: {ex.Message}", "Save Error", System.Windows.MessageBoxButton.OK, System.Windows.MessageBoxImage.Error);
            return false;
        }
    }
}

