using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Text;
using System.Xml;
using System.Xml.Linq;
using System.Windows.Media.Imaging;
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

        var conciseJewelDetails = items.Count > 0
            ? string.Join(", ", items.Select(i => $"{GetShortJewelName(i)} ({i.Quantity})"))
            : $"Gold Ornament ({totalQty})";

        var wordsAmountClean = wordsAmount.EndsWith(" Rupees Only", StringComparison.OrdinalIgnoreCase)
            ? wordsAmount[..^" Rupees Only".Length] + " Only"
            : wordsAmount;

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
                        var lineText = $"உறுப்பினர் எண்: {customer.Code}                ஊர்: {fullAddress}";
                        ReplaceRunText(tNodes, pText, lineText);
                        ApplyCompactParagraphFit(p, tNodes, lineText.Length > 72 ? "15" : (lineText.Length > 58 ? "16" : "18"), before: "20", after: "40", line: "250");
                        continue;
                    }

                    // 5. திரு/திருமதி: …………………………………………… மகன்/மகள்/கணவர்/மனைவி: ……………………………………………
                    if (pText.Contains("திரு/திருமதி:") && pText.Contains("மகன்/மகள்/கணவர்/மனைவி:"))
                    {
                        var lineText = $"திரு/திருமதி: {customer.Name}   மகன்/மகள்/கணவர்/மனைவி: {guardian}";
                        ReplaceRunText(tNodes, pText, lineText);
                        ApplyCompactParagraphFit(p, tNodes, lineText.Length > 68 ? "15" : (lineText.Length > 54 ? "16" : "18"), before: "20", after: "40", line: "250");
                        continue;
                    }

                    // 6. நான் மேற்படி நிறுவனத்தில் இருந்து... (preserve bold '6 மாதத்திற்குள்' in subsequent run)
                    if (pText.Contains("நான் மேற்படி நிறுவனத்தில் இருந்து") && pText.Contains("தொகை ரூபாய்"))
                    {
                        foreach (var tn in tNodes)
                        {
                            if (tn.Value.Contains("(Rupees …………………………………………………………)"))
                                tn.Value = tn.Value.Replace("(Rupees …………………………………………………………)", $"(Rupees {wordsAmountClean})");
                            if (tn.Value.Contains("தொகை ரூபாய் ………………………"))
                                tn.Value = tn.Value.Replace("தொகை ரூபாய் ………………………", $"தொகை ரூபாய் ₹ {loan.LoanAmount:N2} /-");
                        }
                        ApplyCompactParagraphFit(p, tNodes, null, before: "20", after: "60", line: "260");
                        continue;
                    }

                    // 7. என்னுடைய பிற்கால அவகாசியான திரு/திருமதி...
                    if (pText.Contains("என்னுடைய பிற்கால அவகாசியான திரு/திருமதி"))
                    {
                        var newText = pText.Replace("திரு/திருமதி …………………………", $"திரு/திருமதி {nominee}");
                        ReplaceRunText(tNodes, pText, newText);
                        ApplyCompactParagraphFit(p, tNodes, nominee.Length > 26 ? "16" : null, before: "20", after: "60", line: "260");
                        continue;
                    }

                    // 8. Nominee Name : (must be checked BEFORE Name :)
                    if (trimmed.StartsWith("Nominee Name :", StringComparison.Ordinal))
                    {
                        var nomineeDisplay = string.IsNullOrWhiteSpace(loan.NomineeRelationship)
                            ? nominee
                            : $"{nominee} ({loan.NomineeRelationship.Trim()})";
                        var lineText = $"Nominee Name : {nomineeDisplay}";
                        ReplaceRunText(tNodes, pText, lineText);
                        ApplyCompactParagraphFit(p, tNodes, lineText.Length > 36 ? "16" : "18", before: "0", after: "0", line: "220");
                        continue;
                    }

                    // 9. Name : (Office copy & Customer slip)
                    if (trimmed.StartsWith("Name :", StringComparison.Ordinal))
                    {
                        var lineText = $"Name : {customer.Name}";
                        ReplaceRunText(tNodes, pText, lineText);
                        ApplyCompactParagraphFit(p, tNodes, lineText.Length > 32 ? "16" : "18", before: "0", after: "0", line: "220");
                        continue;
                    }

                    // 10. Loan No : (Office copy & Customer copy)
                    if (trimmed.StartsWith("Loan No :", StringComparison.Ordinal) && !pText.Contains(loan.LoanNumber))
                    {
                        ReplaceRunText(tNodes, pText, $"Loan No : {loan.LoanNumber}");
                        ApplyCompactParagraphFit(p, tNodes, null, before: "0", after: "0", line: "220");
                        continue;
                    }

                    // 11. Amount : (matches both dotted and spaced placeholders)
                    if (trimmed.StartsWith("Amount :", StringComparison.Ordinal))
                    {
                        ReplaceRunText(tNodes, pText, $"Amount : ₹ {loan.LoanAmount:N2} /-");
                        ApplyCompactParagraphFit(p, tNodes, null, before: "0", after: "0", line: "220");
                        continue;
                    }

                    // 12. Loan Date :
                    if (trimmed.StartsWith("Loan Date :", StringComparison.Ordinal) && !pText.Contains(loan.PledgeDate.ToString("dd-MM-yyyy")))
                    {
                        ReplaceRunText(tNodes, pText, $"Loan Date : {loan.PledgeDate:dd-MM-yyyy}");
                        ApplyCompactParagraphFit(p, tNodes, null, before: "0", after: "0", line: "220");
                        continue;
                    }

                    // 13. Customer ID :
                    if (trimmed.StartsWith("Customer ID :", StringComparison.Ordinal) && !pText.Contains(customer.Code))
                    {
                        ReplaceRunText(tNodes, pText, $"Customer ID : {customer.Code}");
                        ApplyCompactParagraphFit(p, tNodes, null, before: "0", after: "0", line: "220");
                        continue;
                    }

                    // 14. Address : and Scheme :
                    if (pText.Contains("Address :") && pText.Contains("Scheme :"))
                    {
                        var lineText = $"Address : {customer.Name}, {fullAddress}  |  Scheme : {scheme.Name}";
                        ReplaceRunText(tNodes, pText, lineText);
                        ApplyCompactParagraphFit(p, tNodes, lineText.Length > 85 ? "14" : (lineText.Length > 62 ? "16" : "18"), before: "0", after: "0", line: "210");
                        continue;
                    }
                    else if (trimmed.StartsWith("Address :", StringComparison.Ordinal))
                    {
                        var lineText = $"Address : {fullAddress}";
                        ReplaceRunText(tNodes, pText, lineText);
                        ApplyCompactParagraphFit(p, tNodes, lineText.Length > 75 ? "13" : (lineText.Length > 52 ? "15" : (lineText.Length > 38 ? "16" : "18")), before: "0", after: "0", line: "200");
                        continue;
                    }
                    else if (trimmed.StartsWith("Scheme :", StringComparison.Ordinal) && !pText.Contains(scheme.Name))
                    {
                        ReplaceRunText(tNodes, pText, $"Scheme : {scheme.Name}");
                        ApplyCompactParagraphFit(p, tNodes, null, before: "0", after: "0", line: "220");
                        continue;
                    }

                    // 15. Jewel Details :
                    if (trimmed.StartsWith("Jewel Details :", StringComparison.Ordinal))
                    {
                        var lineText = $"Jewel Details : {conciseJewelDetails}";
                        ReplaceRunText(tNodes, pText, lineText);
                        var jSize = lineText.Length > 105 ? "11"
                                  : lineText.Length > 85 ? "12"
                                  : lineText.Length > 58 ? "14"
                                  : lineText.Length > 40 ? "16"
                                  : "17";
                        ApplyCompactParagraphFit(p, tNodes, jSize, before: "0", after: "0", line: "180");
                        continue;
                    }

                    // 16. Ph :
                    if (trimmed.StartsWith("Ph :", StringComparison.Ordinal) && !pText.Contains(customer.Phone))
                    {
                        ReplaceRunText(tNodes, pText, $"Ph : {customer.Phone}");
                        ApplyCompactParagraphFit(p, tNodes, null, before: "0", after: "0", line: "200");
                        continue;
                    }

                    // 17. Total Qty :
                    if (trimmed.StartsWith("Total Qty :", StringComparison.Ordinal))
                    {
                        ReplaceRunText(tNodes, pText, $"Total Qty : {totalQty}");
                        ApplyCompactParagraphFit(p, tNodes, null, before: "0", after: "0", line: "200");
                        continue;
                    }

                    // 18. Gross Weight :
                    if (trimmed.StartsWith("Gross Weight :", StringComparison.Ordinal))
                    {
                        ReplaceRunText(tNodes, pText, $"Gross Weight : {totalGross:F3} g");
                        ApplyCompactParagraphFit(p, tNodes, null, before: "0", after: "0", line: "200");
                        continue;
                    }

                    // 19. Net Weight :
                    if (trimmed.StartsWith("Net Weight :", StringComparison.Ordinal))
                    {
                        ReplaceRunText(tNodes, pText, $"Net Weight : {totalNet:F3} g");
                        ApplyCompactParagraphFit(p, tNodes, null, before: "0", after: "0", line: "200");
                        continue;
                    }

                    // 20. திருப்ப வேண்டிய கடைசி தேதி :
                    if (pText.Contains("திருப்ப வேண்டிய கடைசி தேதி :") && !pText.Contains(loan.MaturityDate.ToString("dd-MM-yyyy")))
                    {
                        ReplaceRunText(tNodes, pText, $"திருப்ப வேண்டிய கடைசி தேதி : {loan.MaturityDate:dd-MM-yyyy}");
                        ApplyCompactParagraphFit(p, tNodes, null, before: "0", after: "0", line: "210");
                        continue;
                    }

                    // 21. Nominee in Office Declaration: திரு/திருமதி ………………… [உண்மையான
                    if (pText.Contains("திரு/திருமதி") && pText.Contains("[உண்மையான உரிமையாளர்"))
                    {
                        var newText = pText.Replace("திரு/திருமதி …………………", $"திரு/திருமதி {nominee}");
                        ReplaceRunText(tNodes, pText, newText);
                        ApplyCompactParagraphFit(p, tNodes, nominee.Length > 24 ? "17" : null, before: "60", after: "40", line: "250");
                        continue;
                    }
                }

                // Lock Page 1 fixed boxes, add missing bottom logo + "(Customer's Copy)" label,
                // keep Customer's Copy anchored near bottom of Page 1, and enforce clean 2-page boundary
                LockPageOneFixedTables(xDoc);
                AddBottomCopyLogoAndLabel(xDoc);
                TightenPageOneSpacerAboveSignatures(xDoc);
                EnsureCleanTwoPageBoundary(xDoc);

                // Populate Table 1 (Jewel items table in Office Copy) strictly within expanded fixed box height
                // so Page 1 bottom never shifts when items increase
                PopulateJewelItemsTable(xDoc, items, totalQty, totalGross, totalNet);

                var hasJewelPhoto = !string.IsNullOrWhiteSpace(loan.JewelPhotoPath) && File.Exists(loan.JewelPhotoPath);
                var hasCustomerPhoto = !string.IsNullOrWhiteSpace(customer.PhotoPath) && File.Exists(customer.PhotoPath);

                // Embed Jewel Scale Photo cleanly in top-right corner beside Page 1 & Page 2 JEBA GOLD FINANCE headings
                long jewelActualWidthEmu = 0;
                if (hasJewelPhoto)
                {
                    jewelActualWidthEmu = EmbedJewelScalePhotoTopRight(zip, xDoc, loan.JewelPhotoPath!, compactWidthForCustomerPhoto: hasCustomerPhoto);
                }

                // Embed Customer Photo on Page 1 top (beside Jewel Photo), Page 1 bottom (Customer's Copy), and Page 2 top
                if (hasCustomerPhoto)
                {
                    EmbedCustomerPhoto(zip, xDoc, customer.PhotoPath!, jewelActualWidthEmu);
                }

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

    private static long EmbedJewelScalePhotoTopRight(ZipArchive zip, XDocument xDoc, string photoPath, bool compactWidthForCustomerPhoto = false)
    {
        try
        {
            var ext = Path.GetExtension(photoPath).ToLowerInvariant();
            if (string.IsNullOrWhiteSpace(ext)) ext = ".jpg";
            var extNoDot = ext.TrimStart('.');
            var mime = extNoDot switch
            {
                "png" => "image/png",
                "bmp" => "image/bmp",
                "gif" => "image/gif",
                _ => "image/jpeg"
            };

            var imgBytes = File.ReadAllBytes(photoPath);
            long maxW = compactWidthForCustomerPhoto ? 1220000 : 1480000; // ~1.33" when side-by-side with customer photo, else ~1.62"
            long maxH = 780000;  // ~0.85 inch (fits cleanly above top table border without touching)
            long cx = maxW;
            long cy = maxH;
            try
            {
                using var ms = new MemoryStream(imgBytes);
                var decoder = BitmapDecoder.Create(ms, BitmapCreateOptions.DelayCreation, BitmapCacheOption.None);
                if (decoder.Frames.Count > 0)
                {
                    var f = decoder.Frames[0];
                    if (f.PixelWidth > 0 && f.PixelHeight > 0)
                    {
                        var scale = Math.Min((double)maxW / f.PixelWidth, (double)maxH / f.PixelHeight);
                        cx = Math.Max(182880, (long)Math.Round(f.PixelWidth * scale));
                        cy = Math.Max(182880, (long)Math.Round(f.PixelHeight * scale));
                    }
                }
            }
            catch { }

            var mediaRelative = $"media/jewel_scale_{Guid.NewGuid():N}{ext}";
            var mediaEntry = zip.CreateEntry($"word/{mediaRelative}", CompressionLevel.Fastest);
            using (var es = mediaEntry.Open())
            {
                es.Write(imgBytes, 0, imgBytes.Length);
            }

            // Ensure [Content_Types].xml registers this image extension
            var ctEntry = zip.GetEntry("[Content_Types].xml");
            if (ctEntry != null)
            {
                XDocument ctDoc;
                using (var s = ctEntry.Open()) { ctDoc = XDocument.Load(s); }
                XNamespace ctNs = "http://schemas.openxmlformats.org/package/2006/content-types";
                var hasExt = ctDoc.Root?.Elements(ctNs + "Default")
                    .Any(e => string.Equals((string?)e.Attribute("Extension"), extNoDot, StringComparison.OrdinalIgnoreCase)) == true;
                if (!hasExt && ctDoc.Root != null)
                {
                    ctDoc.Root.AddFirst(new XElement(ctNs + "Default",
                        new XAttribute("Extension", extNoDot),
                        new XAttribute("ContentType", mime)));
                    ctEntry.Delete();
                    var newCt = zip.CreateEntry("[Content_Types].xml", CompressionLevel.Fastest);
                    using var w = new StreamWriter(newCt.Open(), Encoding.UTF8);
                    ctDoc.Save(w);
                }
            }

            // Add relationship in word/_rels/document.xml.rels
            const string relId = "rIdJewelScalePhoto";
            var relsEntry = zip.GetEntry("word/_rels/document.xml.rels");
            if (relsEntry != null)
            {
                XDocument relsDoc;
                using (var s = relsEntry.Open()) { relsDoc = XDocument.Load(s); }
                XNamespace relNs = "http://schemas.openxmlformats.org/package/2006/relationships";
                relsDoc.Root?.Elements(relNs + "Relationship")
                    .Where(e => (string?)e.Attribute("Id") == relId)
                    .Remove();
                relsDoc.Root?.Add(new XElement(relNs + "Relationship",
                    new XAttribute("Id", relId),
                    new XAttribute("Type", "http://schemas.openxmlformats.org/officeDocument/2006/relationships/image"),
                    new XAttribute("Target", mediaRelative)));
                relsEntry.Delete();
                var newRels = zip.CreateEntry("word/_rels/document.xml.rels", CompressionLevel.Fastest);
                using var w = new StreamWriter(newRels.Open(), Encoding.UTF8);
                relsDoc.Save(w);
            }

            var body = xDoc.Root?.Element(W + "body");
            if (body == null) return 0;

            var pageTopHeaderParagraphs = body.Elements(W + "p")
                .Where(p => string.Concat(p.Descendants(W + "t").Select(t => t.Value)).Contains("JEBA GOLD FINANCE") &&
                            (p == body.Elements(W + "p").FirstOrDefault() ||
                             p.Descendants(W + "pageBreakBefore").Any() ||
                             p.Descendants(W + "lastRenderedPageBreak").Any()))
                .Distinct()
                .ToList();

            int docPrId = 9001;
            foreach (var hp in pageTopHeaderParagraphs)
            {
                var drawingRun = CreateFloatingRightCornerImageRun(relId, docPrId++, cx, cy);
                var pPr = hp.Element(W + "pPr");
                if (pPr != null)
                    pPr.AddAfterSelf(drawingRun);
                else
                    hp.AddFirst(drawingRun);
            }

            // Place ONLY a larger Jewel Photo in Page 1 bottom (Customer's Copy), aligned parallel right under the cutting line
            var bottomSlipHeader = body.Elements(W + "p")
                .FirstOrDefault(p => string.Concat(p.Descendants(W + "t").Select(t => t.Value)).Trim() == "JEBA GOLD FINANCE"
                                  && !pageTopHeaderParagraphs.Contains(p));
            if (bottomSlipHeader != null)
            {
                const long slipMaxW = 1750000; // ~1.91" wider jewel showcase in Customer's Copy
                const long slipMaxH = 880000;  // ~0.96" max height so it stays between cutting line and Cell no.
                long slipCx = slipMaxW;
                long slipCy = slipMaxH;
                try
                {
                    using var msSlip = new MemoryStream(imgBytes);
                    var decSlip = BitmapDecoder.Create(msSlip, BitmapCreateOptions.DelayCreation, BitmapCacheOption.None);
                    if (decSlip.Frames.Count > 0)
                    {
                        var f = decSlip.Frames[0];
                        if (f.PixelWidth > 0 && f.PixelHeight > 0)
                        {
                            var scale = Math.Min((double)slipMaxW / f.PixelWidth, (double)slipMaxH / f.PixelHeight);
                            slipCx = Math.Max(182880, (long)Math.Round(f.PixelWidth * scale));
                            slipCy = Math.Max(182880, (long)Math.Round(f.PixelHeight * scale));
                        }
                    }
                }
                catch { }

                var slipRun = CreateFloatingRightCornerImageRun(
                    relId,
                    docPrId++,
                    slipCx,
                    slipCy,
                    horizontalPosOffsetEmu: null,
                    verticalPosOffsetEmu: -45000,
                    imageLabel: "JewelPhotoCustomerSlip");
                var pPr = bottomSlipHeader.Element(W + "pPr");
                if (pPr != null)
                    pPr.AddAfterSelf(slipRun);
                else
                    bottomSlipHeader.AddFirst(slipRun);
            }

            return cx;
        }
        catch (Exception ex)
        {
            Log.Warning(ex, "Could not embed jewel scale photo into Word document.");
            return 0;
        }
    }

    private static void EmbedCustomerPhoto(ZipArchive zip, XDocument xDoc, string photoPath, long jewelActualWidthEmu)
    {
        try
        {
            var ext = Path.GetExtension(photoPath).ToLowerInvariant();
            if (string.IsNullOrWhiteSpace(ext)) ext = ".jpg";
            var extNoDot = ext.TrimStart('.');
            var mime = extNoDot switch
            {
                "png" => "image/png",
                "bmp" => "image/bmp",
                "gif" => "image/gif",
                _ => "image/jpeg"
            };

            var imgBytes = File.ReadAllBytes(photoPath);
            long maxW = 580000; // ~0.63 inch portrait width
            long maxH = 740000; // ~0.81 inch height
            long cx = maxW;
            long cy = maxH;
            try
            {
                using var ms = new MemoryStream(imgBytes);
                var decoder = BitmapDecoder.Create(ms, BitmapCreateOptions.DelayCreation, BitmapCacheOption.None);
                if (decoder.Frames.Count > 0)
                {
                    var f = decoder.Frames[0];
                    if (f.PixelWidth > 0 && f.PixelHeight > 0)
                    {
                        var scale = Math.Min((double)maxW / f.PixelWidth, (double)maxH / f.PixelHeight);
                        cx = Math.Max(182880, (long)Math.Round(f.PixelWidth * scale));
                        cy = Math.Max(182880, (long)Math.Round(f.PixelHeight * scale));
                    }
                }
            }
            catch { }

            var mediaRelative = $"media/customer_photo_{Guid.NewGuid():N}{ext}";
            var mediaEntry = zip.CreateEntry($"word/{mediaRelative}", CompressionLevel.Fastest);
            using (var es = mediaEntry.Open())
            {
                es.Write(imgBytes, 0, imgBytes.Length);
            }

            // Ensure [Content_Types].xml registers this image extension
            var ctEntry = zip.GetEntry("[Content_Types].xml");
            if (ctEntry != null)
            {
                XDocument ctDoc;
                using (var s = ctEntry.Open()) { ctDoc = XDocument.Load(s); }
                XNamespace ctNs = "http://schemas.openxmlformats.org/package/2006/content-types";
                var hasExt = ctDoc.Root?.Elements(ctNs + "Default")
                    .Any(e => string.Equals((string?)e.Attribute("Extension"), extNoDot, StringComparison.OrdinalIgnoreCase)) == true;
                if (!hasExt && ctDoc.Root != null)
                {
                    ctDoc.Root.AddFirst(new XElement(ctNs + "Default",
                        new XAttribute("Extension", extNoDot),
                        new XAttribute("ContentType", mime)));
                    ctEntry.Delete();
                    var newCt = zip.CreateEntry("[Content_Types].xml", CompressionLevel.Fastest);
                    using var w = new StreamWriter(newCt.Open(), Encoding.UTF8);
                    ctDoc.Save(w);
                }
            }

            const string relId = "rIdCustomerPhoto";
            var relsEntry = zip.GetEntry("word/_rels/document.xml.rels");
            if (relsEntry != null)
            {
                XDocument relsDoc;
                using (var s = relsEntry.Open()) { relsDoc = XDocument.Load(s); }
                XNamespace relNs = "http://schemas.openxmlformats.org/package/2006/relationships";
                relsDoc.Root?.Elements(relNs + "Relationship")
                    .Where(e => (string?)e.Attribute("Id") == relId)
                    .Remove();
                relsDoc.Root?.Add(new XElement(relNs + "Relationship",
                    new XAttribute("Id", relId),
                    new XAttribute("Type", "http://schemas.openxmlformats.org/officeDocument/2006/relationships/image"),
                    new XAttribute("Target", mediaRelative)));
                relsEntry.Delete();
                var newRels = zip.CreateEntry("word/_rels/document.xml.rels", CompressionLevel.Fastest);
                using var w = new StreamWriter(newRels.Open(), Encoding.UTF8);
                relsDoc.Save(w);
            }

            var body = xDoc.Root?.Element(W + "body");
            if (body == null) return;

            // Compute printable width from section properties (default A4 11906 - 720 - 720 = 10466 twips = 6645910 EMU)
            var sectPr = body.Element(W + "sectPr");
            long pgW = long.TryParse((string?)sectPr?.Element(W + "pgSz")?.Attribute(W + "w"), out var pw) ? pw : 11906;
            long marL = long.TryParse((string?)sectPr?.Element(W + "pgMar")?.Attribute(W + "left"), out var ml) ? ml : 720;
            long marR = long.TryParse((string?)sectPr?.Element(W + "pgMar")?.Attribute(W + "right"), out var mr) ? mr : 720;
            long printableWidthEmu = (pgW - marL - marR) * 635L;

            var pageTopHeaders = body.Elements(W + "p")
                .Where(p => string.Concat(p.Descendants(W + "t").Select(t => t.Value)).Contains("JEBA GOLD FINANCE") &&
                            (p == body.Elements(W + "p").FirstOrDefault() ||
                             p.Descendants(W + "pageBreakBefore").Any() ||
                             p.Descendants(W + "lastRenderedPageBreak").Any()))
                .Distinct()
                .ToList();

            int docPrId = 9020;

            // Place customer photo beside Jewel photo on Page 1 & Page 2 top headers (Office / Deed copies only)
            long? topXOffset = jewelActualWidthEmu > 0
                ? Math.Max(4200000L, printableWidthEmu - jewelActualWidthEmu - 55000L - cx)
                : null;

            foreach (var hp in pageTopHeaders)
            {
                var run = CreateFloatingRightCornerImageRun(relId, docPrId++, cx, cy, horizontalPosOffsetEmu: topXOffset, verticalPosOffsetEmu: -20000, imageLabel: "CustomerPhoto");
                var pPr = hp.Element(W + "pPr");
                if (pPr != null) pPr.AddAfterSelf(run);
                else hp.AddFirst(run);
            }
        }
        catch (Exception ex)
        {
            Log.Warning(ex, "Could not embed customer photo into Word document.");
        }
    }

    private static XElement CreateFloatingRightCornerImageRun(
        string relId,
        int docPrId,
        long cx,
        long cy,
        long? horizontalPosOffsetEmu = null,
        long verticalPosOffsetEmu = -20000,
        string imageLabel = "JewelPhoto")
    {
        XNamespace wp = "http://schemas.openxmlformats.org/drawingml/2006/wordprocessingDrawing";
        XNamespace a = "http://schemas.openxmlformats.org/drawingml/2006/main";
        XNamespace pic = "http://schemas.openxmlformats.org/drawingml/2006/picture";
        XNamespace r = "http://schemas.openxmlformats.org/officeDocument/2006/relationships";

        var positionHElem = horizontalPosOffsetEmu.HasValue
            ? new XElement(wp + "positionH", new XAttribute("relativeFrom", "margin"), new XElement(wp + "posOffset", horizontalPosOffsetEmu.Value.ToString()))
            : new XElement(wp + "positionH", new XAttribute("relativeFrom", "margin"), new XElement(wp + "align", "right"));

        return new XElement(W + "r",
            new XElement(W + "rPr", new XElement(W + "noProof")),
            new XElement(W + "drawing",
                new XElement(wp + "anchor",
                    new XAttribute("distT", "0"),
                    new XAttribute("distB", "0"),
                    new XAttribute("distL", "0"),
                    new XAttribute("distR", "0"),
                    new XAttribute("simplePos", "0"),
                    new XAttribute("relativeHeight", (251662336 + docPrId).ToString()),
                    new XAttribute("behindDoc", "0"),
                    new XAttribute("locked", "0"),
                    new XAttribute("layoutInCell", "1"),
                    new XAttribute("allowOverlap", "1"),
                    new XElement(wp + "simplePos", new XAttribute("x", "0"), new XAttribute("y", "0")),
                    positionHElem,
                    new XElement(wp + "positionV", new XAttribute("relativeFrom", "paragraph"), new XElement(wp + "posOffset", verticalPosOffsetEmu.ToString())),
                    new XElement(wp + "extent", new XAttribute("cx", cx.ToString()), new XAttribute("cy", cy.ToString())),
                    new XElement(wp + "effectExtent", new XAttribute("l", "0"), new XAttribute("t", "0"), new XAttribute("r", "0"), new XAttribute("b", "0")),
                    new XElement(wp + "wrapNone"),
                    new XElement(wp + "docPr", new XAttribute("id", docPrId.ToString()), new XAttribute("name", $"{imageLabel}{docPrId}")),
                    new XElement(wp + "cNvGraphicFramePr", new XElement(a + "graphicFrameLocks", new XAttribute("noChangeAspect", "1"))),
                    new XElement(a + "graphic",
                        new XElement(a + "graphicData",
                            new XAttribute("uri", "http://schemas.openxmlformats.org/drawingml/2006/picture"),
                            new XElement(pic + "pic",
                                new XElement(pic + "nvPicPr",
                                    new XElement(pic + "cNvPr", new XAttribute("id", "0"), new XAttribute("name", $"{imageLabel}{docPrId}")),
                                    new XElement(pic + "cNvPicPr", new XElement(a + "picLocks", new XAttribute("noChangeAspect", "1"), new XAttribute("noChangeArrowheads", "1")))),
                                new XElement(pic + "blipFill",
                                    new XElement(a + "blip", new XAttribute(r + "embed", relId), new XAttribute("cstate", "print")),
                                    new XElement(a + "stretch", new XElement(a + "fillRect"))),
                                new XElement(pic + "spPr",
                                    new XAttribute("bwMode", "auto"),
                                    new XElement(a + "xfrm",
                                        new XElement(a + "off", new XAttribute("x", "0"), new XAttribute("y", "0")),
                                        new XElement(a + "ext", new XAttribute("cx", cx.ToString()), new XAttribute("cy", cy.ToString()))),
                                    new XElement(a + "prstGeom", new XAttribute("prst", "rect"), new XElement(a + "avLst")),
                                    new XElement(a + "ln", new XAttribute("w", "9525"), new XElement(a + "solidFill", new XElement(a + "srgbClr", new XAttribute("val", "94A3B8")))))))))));
    }

    private static string GetShortJewelName(LoanItem item)
    {
        var raw = string.IsNullOrWhiteSpace(item.Description)
            ? (item.JewelType?.Name ?? "Gold")
            : item.Description.Trim();

        // Strip redundant " / Tamil" suffix when compacting to keep lines strictly within box height
        var slashIdx = raw.IndexOf(" / ", StringComparison.Ordinal);
        if (slashIdx > 0)
        {
            raw = raw[..slashIdx].Trim();
        }
        return raw;
    }

    private static void ApplyCompactParagraphFit(XElement p, List<XElement> tNodes, string? fontSizeHalfPts, string before, string after, string line)
    {
        var pPr = p.Element(W + "pPr");
        if (pPr == null)
        {
            pPr = new XElement(W + "pPr");
            p.AddFirst(pPr);
        }

        var spacing = pPr.Element(W + "spacing");
        if (spacing == null)
        {
            spacing = new XElement(W + "spacing");
            pPr.Add(spacing);
        }
        spacing.SetAttributeValue(W + "before", before);
        spacing.SetAttributeValue(W + "after", after);
        spacing.SetAttributeValue(W + "line", line);
        spacing.SetAttributeValue(W + "lineRule", "auto");

        if (!string.IsNullOrEmpty(fontSizeHalfPts))
        {
            foreach (var r in p.Elements(W + "r"))
            {
                var rPr = r.Element(W + "rPr");
                if (rPr == null)
                {
                    rPr = new XElement(W + "rPr");
                    r.AddFirst(rPr);
                }
                SetFontSize(rPr, fontSizeHalfPts);
            }
        }
    }

    private static void SetFontSize(XElement rPr, string halfPts)
    {
        var sz = rPr.Element(W + "sz");
        if (sz == null) { sz = new XElement(W + "sz"); rPr.Add(sz); }
        sz.SetAttributeValue(W + "val", halfPts);

        var szCs = rPr.Element(W + "szCs");
        if (szCs == null) { szCs = new XElement(W + "szCs"); rPr.Add(szCs); }
        szCs.SetAttributeValue(W + "val", halfPts);
    }

    private static void SetExactRowHeight(XElement row, int twips)
    {
        var trPr = row.Element(W + "trPr");
        if (trPr == null) { trPr = new XElement(W + "trPr"); row.AddFirst(trPr); }
        var trHeight = trPr.Element(W + "trHeight");
        if (trHeight == null) { trHeight = new XElement(W + "trHeight"); trPr.Add(trHeight); }
        trHeight.SetAttributeValue(W + "val", twips.ToString());
        trHeight.SetAttributeValue(W + "hRule", "exact");
    }

    private static void TightenTableCellMargins(XElement table, int topBottomTwips)
    {
        foreach (var tcMar in table.Descendants(W + "tcMar"))
        {
            tcMar.Element(W + "top")?.SetAttributeValue(W + "w", topBottomTwips.ToString());
            tcMar.Element(W + "bottom")?.SetAttributeValue(W + "w", topBottomTwips.ToString());
        }
    }

    private static void LockPageOneFixedTables(XDocument xDoc)
    {
        try
        {
            var tables = xDoc.Descendants(W + "tbl").ToList();
            // Table 0: Top Office info table (Name / Nominee / Address)
            var t0 = tables.FirstOrDefault(t =>
                t.Descendants(W + "t").Any(n => n.Value.Contains("Nominee Name")) &&
                t.Descendants(W + "t").Any(n => n.Value.Contains("Customer ID")));
            if (t0 != null)
            {
                TightenTableCellMargins(t0, 20);
                var t0Rows = t0.Elements(W + "tr").ToList();
                int[] t0Heights = { 340, 340, 340, 380 };
                for (int i = 0; i < Math.Min(t0Rows.Count, t0Heights.Length); i++)
                    SetExactRowHeight(t0Rows[i], t0Heights[i]);
            }

            // Table 3: Bottom Customer receipt slip (Jewel Details / Address / Maturity)
            var t3 = tables.FirstOrDefault(t =>
                t.Descendants(W + "t").Any(n => n.Value.Contains("Jewel Details")) &&
                t.Descendants(W + "t").Any(n => n.Value.Contains("Net Weight")));
            if (t3 != null)
            {
                TightenTableCellMargins(t3, 20);
                var t3Rows = t3.Elements(W + "tr").ToList();
                int[] t3Heights = { 300, 300, 440, 500, 300 };
                for (int i = 0; i < Math.Min(t3Rows.Count, t3Heights.Length); i++)
                    SetExactRowHeight(t3Rows[i], t3Heights[i]);
            }
        }
        catch (Exception ex)
        {
            Log.Warning(ex, "Non-fatal warning locking Page 1 table heights.");
        }
    }

    private static void TightenPageOneSpacerAboveSignatures(XDocument xDoc)
    {
        try
        {
            var body = xDoc.Root?.Element(W + "body");
            if (body == null) return;

            var elements = body.Elements().ToList();
            for (int i = 1; i < elements.Count - 1; i++)
            {
                if (elements[i].Name == W + "p" &&
                    elements[i + 1].Name == W + "tbl" &&
                    elements[i - 1].Name == W + "p" &&
                    string.IsNullOrWhiteSpace(string.Concat(elements[i].Descendants(W + "t").Select(t => t.Value))) &&
                    string.Concat(elements[i - 1].Descendants(W + "t").Select(t => t.Value)).Contains("மேலே விவரிக்கும்"))
                {
                    ApplyCompactParagraphFit(elements[i], new List<XElement>(), "8", before: "0", after: "0", line: "120");
                    break;
                }
            }
        }
        catch { }
    }

    private static void AddBottomCopyLogoAndLabel(XDocument xDoc)
    {
        try
        {
            var body = xDoc.Root?.Element(W + "body");
            if (body == null) return;

            XNamespace wp = "http://schemas.openxmlformats.org/drawingml/2006/wordprocessingDrawing";
            XNamespace a = "http://schemas.openxmlformats.org/drawingml/2006/main";
            XNamespace r = "http://schemas.openxmlformats.org/officeDocument/2006/relationships";

            // 1. Copy the existing JGF logo rId onto the bottom Customer's Copy header paragraph
            var topLogoParagraph = body.Elements(W + "p")
                .FirstOrDefault(p => p.Descendants(W + "drawing").Any() &&
                                     string.Concat(p.Descendants(W + "t").Select(t => t.Value)).Contains("JEBA GOLD FINANCE"));

            var logoRelId = topLogoParagraph?
                .Descendants(a + "blip")
                .Select(b => (string?)b.Attribute(r + "embed"))
                .FirstOrDefault(id => !string.IsNullOrWhiteSpace(id));

            var bottomHeader = body.Elements(W + "p")
                .FirstOrDefault(p => !p.Descendants(W + "drawing").Any() &&
                                     string.Concat(p.Descendants(W + "t").Select(t => t.Value)).Trim() == "JEBA GOLD FINANCE");

            if (!string.IsNullOrWhiteSpace(logoRelId) && bottomHeader != null)
            {
                const long logoSize = 579120; // Matches Page 2 JGF logo size cleanly
                var picNs = XNamespace.Get("http://schemas.openxmlformats.org/drawingml/2006/picture");
                var logoRun = new XElement(W + "r",
                    new XElement(W + "rPr", new XElement(W + "noProof")),
                    new XElement(W + "drawing",
                        new XElement(wp + "anchor",
                            new XAttribute("distT", "0"),
                            new XAttribute("distB", "0"),
                            new XAttribute("distL", "0"),
                            new XAttribute("distR", "0"),
                            new XAttribute("simplePos", "0"),
                            new XAttribute("relativeHeight", "251660000"),
                            new XAttribute("behindDoc", "0"),
                            new XAttribute("locked", "0"),
                            new XAttribute("layoutInCell", "1"),
                            new XAttribute("allowOverlap", "1"),
                            new XElement(wp + "simplePos", new XAttribute("x", "0"), new XAttribute("y", "0")),
                            new XElement(wp + "positionH", new XAttribute("relativeFrom", "margin"), new XElement(wp + "posOffset", "0")),
                            new XElement(wp + "positionV", new XAttribute("relativeFrom", "paragraph"), new XElement(wp + "posOffset", "0")),
                            new XElement(wp + "extent", new XAttribute("cx", logoSize.ToString()), new XAttribute("cy", logoSize.ToString())),
                            new XElement(wp + "effectExtent", new XAttribute("l", "0"), new XAttribute("t", "0"), new XAttribute("r", "0"), new XAttribute("b", "0")),
                            new XElement(wp + "wrapNone"),
                            new XElement(wp + "docPr", new XAttribute("id", "9010"), new XAttribute("name", "CustomerCopyLogo")),
                            new XElement(wp + "cNvGraphicFramePr", new XElement(a + "graphicFrameLocks", new XAttribute("noChangeAspect", "1"))),
                            new XElement(a + "graphic",
                                new XElement(a + "graphicData",
                                    new XAttribute("uri", "http://schemas.openxmlformats.org/drawingml/2006/picture"),
                                    new XElement(picNs + "pic",
                                        new XElement(picNs + "nvPicPr",
                                            new XElement(picNs + "cNvPr", new XAttribute("id", "0"), new XAttribute("name", "CustomerCopyLogo")),
                                            new XElement(picNs + "cNvPicPr", new XElement(a + "picLocks", new XAttribute("noChangeAspect", "1"), new XAttribute("noChangeArrowheads", "1")))),
                                        new XElement(picNs + "blipFill",
                                            new XElement(a + "blip", new XAttribute(r + "embed", logoRelId), new XAttribute("cstate", "print")),
                                            new XElement(a + "stretch", new XElement(a + "fillRect"))),
                                        new XElement(picNs + "spPr",
                                            new XAttribute("bwMode", "auto"),
                                            new XElement(a + "xfrm",
                                                new XElement(a + "off", new XAttribute("x", "0"), new XAttribute("y", "0")),
                                                new XElement(a + "ext", new XAttribute("cx", logoSize.ToString()), new XAttribute("cy", logoSize.ToString()))),
                                            new XElement(a + "prstGeom", new XAttribute("prst", "rect"), new XElement(a + "avLst")),
                                            new XElement(a + "noFill"),
                                            new XElement(a + "ln", new XElement(a + "noFill")))))))));

                var pPr = bottomHeader.Element(W + "pPr");
                if (pPr != null) pPr.AddAfterSelf(logoRun);
                else bottomHeader.AddFirst(logoRun);
            }

            // 2. Add small "(Customer's Copy)" label directly under "ஈடு வைத்த நகைக்கு ரசீது"
            var bottomTitle = body.Elements(W + "p")
                .FirstOrDefault(p => string.Concat(p.Descendants(W + "t").Select(t => t.Value)).Trim() == "ஈடு வைத்த நகைக்கு ரசீது");

            if (bottomTitle != null && !string.Concat(bottomTitle.Descendants(W + "t").Select(t => t.Value)).Contains("Customer"))
            {
                var pPr = bottomTitle.Element(W + "pPr");
                if (pPr == null) { pPr = new XElement(W + "pPr"); bottomTitle.AddFirst(pPr); }
                var spacing = pPr.Element(W + "spacing");
                if (spacing == null) { spacing = new XElement(W + "spacing"); pPr.Add(spacing); }
                spacing.SetAttributeValue(W + "before", "20");
                spacing.SetAttributeValue(W + "after", "0");
                spacing.SetAttributeValue(W + "line", "215");
                spacing.SetAttributeValue(W + "lineRule", "auto");

                bottomTitle.Add(
                    new XElement(W + "r", new XElement(W + "br")),
                    new XElement(W + "r",
                        new XElement(W + "rPr",
                            new XElement(W + "i"),
                            new XElement(W + "color", new XAttribute(W + "val", "475569")),
                            new XElement(W + "sz", new XAttribute(W + "val", "16")),
                            new XElement(W + "szCs", new XAttribute(W + "val", "16"))),
                        new XElement(W + "t", "(Customer's Copy)")));
            }
        }
        catch (Exception ex)
        {
            Log.Warning(ex, "Non-fatal warning adding bottom copy logo/label to Word document.");
        }
    }

    private static void EnsureCleanTwoPageBoundary(XDocument xDoc)
    {
        try
        {
            // Keep Page 2 JEBA GOLD FINANCE heading cleanly anchored at top of Page 2 (never Page 1 heading!)
            var body = xDoc.Root?.Element(W + "body");
            if (body == null) return;

            var page2Heading = body.Elements(W + "p")
                .FirstOrDefault(p => p.Descendants(W + "lastRenderedPageBreak").Any())
                ?? body.Elements(W + "p")
                    .Where(p => p.Descendants(W + "drawing").Any() &&
                                string.Concat(p.Descendants(W + "t").Select(t => t.Value)).Contains("JEBA GOLD FINANCE"))
                    .Skip(1)
                    .FirstOrDefault();

            if (page2Heading != null)
            {
                page2Heading.Descendants(W + "lastRenderedPageBreak").Remove();
                var pPr = page2Heading.Element(W + "pPr");
                if (pPr == null) { pPr = new XElement(W + "pPr"); page2Heading.AddFirst(pPr); }
                if (pPr.Element(W + "pageBreakBefore") == null)
                    pPr.AddFirst(new XElement(W + "pageBreakBefore"));
            }
        }
        catch { }
    }

    private static void PopulateJewelItemsTable(XDocument xDoc, List<LoanItem> items, int totalQty, decimal totalGross, decimal totalNet)
    {
        try
        {
            var tables = xDoc.Descendants(W + "tbl").ToList();
            // Find the jewel items table (contains headers: Jewel Name, G.Weight, N.Weight)
            var jewelTable = tables.FirstOrDefault(t =>
                t.Descendants(W + "t").Any(tNode => tNode.Value.Contains("Jewel Name")) &&
                t.Descendants(W + "t").Any(tNode => tNode.Value.Contains("G.Weight")));

            if (jewelTable == null) return;

            // Remove JType column (col 1) from tblGrid, header row, and totals row so Jewel Name gets full 5943 dxa width
            var tblGrid = jewelTable.Element(W + "tblGrid");
            var gridCols = tblGrid?.Elements(W + "gridCol").ToList();
            if (gridCols != null && gridCols.Count >= 5)
            {
                gridCols[0].SetAttributeValue(W + "w", "5943");
                gridCols[1].Remove();
            }

            var rows = jewelTable.Elements(W + "tr").ToList();
            if (rows.Count < 2) return;

            var headerRow = rows[0];
            var headerCells = headerRow.Elements(W + "tc").ToList();
            if (headerCells.Count >= 5)
            {
                headerCells[0].Element(W + "tcPr")?.Element(W + "tcW")?.SetAttributeValue(W + "w", "5943");
                headerCells[1].Remove(); // Remove JType header column
            }

            var totalsRow = rows.Last();
            var totalsCells = totalsRow.Elements(W + "tc").ToList();
            if (totalsCells.Count == 4)
            {
                int[] totWidths = { 5943, 800, 1722, 2145 };
                for (int c = 0; c < 4; c++)
                {
                    var tcPr = totalsCells[c].Element(W + "tcPr");
                    tcPr?.Element(W + "gridSpan")?.Remove();
                    tcPr?.Element(W + "tcW")?.SetAttributeValue(W + "w", totWidths[c].ToString());
                }
            }

            // Clear existing middle rows between header and totals
            for (int i = 1; i < rows.Count - 1; i++)
            {
                rows[i].Remove();
            }

            // Strictly reserve exact box height = 3050 twips so Page 1 bottom stays anchored near max bottom
            // and never shifts or misaligns when items increase
            const int BoxHeightTwips = 3050;

            // Build display entries; if > 8 items, pair excess entries so every item fits cleanly inside 2600 twips
            var displayRows = new List<(string Name, string Qty, string GWt, string NWt)>();
            if (items.Count == 0)
            {
                displayRows.Add(("Gold Jewel", totalQty.ToString(), $"{totalGross:F3}", $"{totalNet:F3}"));
            }
            else if (items.Count <= 8)
            {
                foreach (var item in items)
                {
                    var name = GetShortJewelName(item);
                    if (name.Length > 52) name = name[..51] + "…";
                    displayRows.Add((name, item.Quantity.ToString(), $"{item.GrossWeight:F3}", $"{item.NetWeight:F3}"));
                }
            }
            else
            {
                for (int i = 0; i < items.Count; i += 2)
                {
                    var a = items[i];
                    if (i + 1 < items.Count)
                    {
                        var b = items[i + 1];
                        var comboName = $"{GetShortJewelName(a)} ({a.Quantity}) + {GetShortJewelName(b)} ({b.Quantity})";
                        if (comboName.Length > 62) comboName = comboName[..61] + "…";
                        displayRows.Add((comboName, (a.Quantity + b.Quantity).ToString(), $"{(a.GrossWeight + b.GrossWeight):F3}", $"{(a.NetWeight + b.NetWeight):F3}"));
                    }
                    else
                    {
                        displayRows.Add((GetShortJewelName(a), a.Quantity.ToString(), $"{a.GrossWeight:F3}", $"{a.NetWeight:F3}"));
                    }
                }
            }

            int count = displayRows.Count;
            int rowHeight = count <= 4 ? 280 : Math.Min(300, BoxHeightTwips / count);
            string fontSize = count <= 4 ? "18" : (count <= 6 ? "16" : (count <= 7 ? "14" : "13"));
            int padTopBot = count <= 6 ? 12 : 4;
            int usedHeight = 0;

            for (int i = 0; i < count; i++)
            {
                var r = CreateFourColumnDataRow(
                    headerRow,
                    displayRows[i].Name,
                    displayRows[i].Qty,
                    displayRows[i].GWt,
                    displayRows[i].NWt,
                    rowHeight,
                    fontSize,
                    padTopBot,
                    isFirstRow: i == 0);
                totalsRow.AddBeforeSelf(r);
                usedHeight += rowHeight;
            }

            // Fill remaining vertical space inside the fixed 1192-twip box so height stays identical to blank template
            int remaining = BoxHeightTwips - usedHeight;
            if (remaining >= 20)
            {
                var filler = CreateFourColumnDataRow(headerRow, "", "", "", "", remaining, "14", 0, isFirstRow: false);
                totalsRow.AddBeforeSelf(filler);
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

    private static XElement CreateFourColumnDataRow(
        XElement headerRowPrototype,
        string jewelName,
        string qty,
        string gWt,
        string nWt,
        int heightTwips,
        string fontSizeHalfPts,
        int padTopBottomTwips,
        bool isFirstRow)
    {
        var newRow = new XElement(headerRowPrototype);
        newRow.Descendants(W + "b").Remove();
        newRow.Descendants(W + "bCs").Remove();

        SetExactRowHeight(newRow, heightTwips);

        var cells = newRow.Elements(W + "tc").ToList();
        int[] widths = { 5943, 800, 1722, 2145 };
        string[] values = { jewelName, qty, gWt, nWt };

        for (int i = 0; i < Math.Min(cells.Count, 4); i++)
        {
            var cell = cells[i];
            var tcPr = cell.Element(W + "tcPr");
            if (tcPr == null) { tcPr = new XElement(W + "tcPr"); cell.AddFirst(tcPr); }
            tcPr.Element(W + "tcW")?.SetAttributeValue(W + "w", widths[i].ToString());
            tcPr.Element(W + "shd")?.Remove(); // Remove header background shading on data rows

            var tcBorders = tcPr.Element(W + "tcBorders");
            if (tcBorders != null)
            {
                tcBorders.Element(W + "top")?.SetAttributeValue(W + "val", isFirstRow ? "single" : "none");
                tcBorders.Element(W + "bottom")?.SetAttributeValue(W + "val", "none");
            }

            var tcMar = tcPr.Element(W + "tcMar");
            if (tcMar != null)
            {
                tcMar.Element(W + "top")?.SetAttributeValue(W + "w", padTopBottomTwips.ToString());
                tcMar.Element(W + "bottom")?.SetAttributeValue(W + "w", padTopBottomTwips.ToString());
            }

            var p = cell.Element(W + "p");
            if (p != null)
            {
                var tNodes = p.Descendants(W + "t").ToList();
                if (tNodes.Count > 0)
                {
                    tNodes[0].Value = values[i];
                    for (int t = 1; t < tNodes.Count; t++) tNodes[t].Value = string.Empty;
                }
                else
                {
                    p.Add(new XElement(W + "r", new XElement(W + "t", values[i])));
                    tNodes = p.Descendants(W + "t").ToList();
                }

                var lineVal = Math.Max(140, heightTwips - (padTopBottomTwips * 2) - 10).ToString();
                var pPr = p.Element(W + "pPr");
                if (pPr == null) { pPr = new XElement(W + "pPr"); p.AddFirst(pPr); }
                var spacing = pPr.Element(W + "spacing");
                if (spacing == null) { spacing = new XElement(W + "spacing"); pPr.Add(spacing); }
                spacing.SetAttributeValue(W + "before", "0");
                spacing.SetAttributeValue(W + "after", "0");
                spacing.SetAttributeValue(W + "line", lineVal);
                spacing.SetAttributeValue(W + "lineRule", heightTwips < 240 ? "exact" : "auto");

                foreach (var r in p.Elements(W + "r"))
                {
                    var rPr = r.Element(W + "rPr");
                    if (rPr == null) { rPr = new XElement(W + "rPr"); r.AddFirst(rPr); }
                    SetFontSize(rPr, fontSizeHalfPts);
                }
            }
        }

        return newRow;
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

