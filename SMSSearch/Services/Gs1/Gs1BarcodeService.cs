using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Text;
using System.Text.RegularExpressions;
using System.Xml.Linq;
using ZXing;
using ZXing.Common;
using ZXing.Datamatrix;
using ZXing.Rendering;
using PdfSharp.Pdf;
using PdfSharp.Drawing;
using SMS_Search.Models.Gs1;

namespace SMS_Search.Services.Gs1
{
    public class Gs1BarcodeService : IGs1BarcodeService
    {
        private const int DataMatrixQuietZoneModules = 2;

        public static string BuildGs1Payload(string barcodeData, IReadOnlyList<Gs1ParsedAi>? parsedAis, Gs1BarcodeType type)
        {
            var sb = new StringBuilder();
            if (parsedAis != null)
            {
                var topLevel = new List<Gs1ParsedAi>();
                foreach (var ai in parsedAis)
                {
                    if (ai.Ai != "└─" && !string.IsNullOrEmpty(ai.Ai))
                    {
                        topLevel.Add(ai);
                    }
                }

                for (int i = 0; i < topLevel.Count; i++)
                {
                    var ai = topLevel[i];
                    sb.Append(ai.Ai);
                    sb.Append(ai.RawValue ?? string.Empty);

                    bool isVariable = ai.Definition?.IsVariableLength == true;
                    if (isVariable && i < topLevel.Count - 1)
                    {
                        sb.Append((char)29);
                    }
                }
            }

            string payload = sb.Length > 0 ? sb.ToString() : StripFormattingForRawGs1(barcodeData);

            if (type == Gs1BarcodeType.Gs1DataMatrix &&
                !string.IsNullOrEmpty(payload) &&
                payload[0] != (char)29)
            {
                return (char)29 + payload;
            }

            return payload;
        }

        private static string StripFormattingForRawGs1(string barcodeData)
        {
            if (string.IsNullOrEmpty(barcodeData)) return string.Empty;

            string cleaned = barcodeData;
            if (cleaned.StartsWith("]C1", StringComparison.Ordinal) ||
                cleaned.StartsWith("]d2", StringComparison.Ordinal) ||
                cleaned.StartsWith("]e0", StringComparison.Ordinal) ||
                cleaned.StartsWith("]Q3", StringComparison.Ordinal))
            {
                cleaned = cleaned.Substring(3);
            }

            return Regex.Replace(cleaned, @"\((\d{2,4})\)", "$1");
        }

        private static string SanitizeHriText(string text)
        {
            if (string.IsNullOrEmpty(text)) return string.Empty;

            var sb = new StringBuilder(text.Length);
            foreach (char ch in text)
            {
                if (ch >= ' ')
                {
                    sb.Append(ch);
                }
            }
            return sb.ToString();
        }

        private static (BitMatrix Matrix, int Left, int Top, int Width, int Height, int Scale, int TotalW, int TotalH) EncodeTightDataMatrix(string barcodeData, int targetSizePx)
        {
            var writer = new DataMatrixWriter();
            var matrix = writer.encode(barcodeData, BarcodeFormat.DATA_MATRIX, 0, 0);
            int[]? bounds = matrix.getEnclosingRectangle();
            int left = bounds != null && bounds.Length >= 4 ? bounds[0] : 0;
            int top = bounds != null && bounds.Length >= 4 ? bounds[1] : 0;
            int width = bounds != null && bounds.Length >= 4 ? bounds[2] : matrix.Width;
            int height = bounds != null && bounds.Length >= 4 ? bounds[3] : matrix.Height;

            int totalModulesW = width + (DataMatrixQuietZoneModules * 2);
            int totalModulesH = height + (DataMatrixQuietZoneModules * 2);
            int scale = Math.Max(1, targetSizePx / Math.Max(totalModulesW, totalModulesH));

            return (matrix, left, top, width, height, scale, totalModulesW * scale, totalModulesH * scale);
        }

        private static System.Drawing.Bitmap RenderDataMatrixBitmap(string barcodeData, int targetSizePx)
        {
            var (matrix, left, top, width, height, scale, totalW, totalH) = EncodeTightDataMatrix(barcodeData, targetSizePx);
            var bitmap = new System.Drawing.Bitmap(totalW, totalH, System.Drawing.Imaging.PixelFormat.Format32bppArgb);
            using var g = System.Drawing.Graphics.FromImage(bitmap);
            g.Clear(System.Drawing.Color.White);

            for (int y = 0; y < height; y++)
            {
                for (int x = 0; x < width; x++)
                {
                    if (matrix[left + x, top + y])
                    {
                        g.FillRectangle(
                            System.Drawing.Brushes.Black,
                            (x + DataMatrixQuietZoneModules) * scale,
                            (y + DataMatrixQuietZoneModules) * scale,
                            scale,
                            scale);
                    }
                }
            }

            return bitmap;
        }

        private static string RenderDataMatrixSvg(string barcodeData, int targetSizePx)
        {
            var (matrix, left, top, width, height, scale, totalW, totalH) = EncodeTightDataMatrix(barcodeData, targetSizePx);
            var sb = new StringBuilder();
            sb.Append($"<svg xmlns=\"http://www.w3.org/2000/svg\" version=\"1.2\" width=\"{totalW}\" height=\"{totalH}\" viewBox=\"0 0 {totalW} {totalH}\">");
            sb.Append($"<rect x=\"0\" y=\"0\" width=\"{totalW}\" height=\"{totalH}\" fill=\"#FFFFFF\" />");

            for (int y = 0; y < height; y++)
            {
                for (int x = 0; x < width; x++)
                {
                    if (matrix[left + x, top + y])
                    {
                        int px = (x + DataMatrixQuietZoneModules) * scale;
                        int py = (y + DataMatrixQuietZoneModules) * scale;
                        sb.Append($"<rect x=\"{px}\" y=\"{py}\" width=\"{scale}\" height=\"{scale}\" fill=\"#000000\" />");
                    }
                }
            }

            sb.Append("</svg>");
            return sb.ToString();
        }

        private static System.Drawing.Bitmap RenderCode128Bitmap(string machinePayload, string hriText, int requestedWidth, int requestedHeight)
        {
            int hriBandHeight = Math.Max(22, requestedHeight / 6);
            int barHeight = Math.Max(40, requestedHeight - hriBandHeight);

            var writer = new ZXing.Windows.Compatibility.BarcodeWriter
            {
                Format = BarcodeFormat.CODE_128,
                Options = new EncodingOptions
                {
                    Width = requestedWidth,
                    Height = barHeight,
                    Margin = 10,
                    PureBarcode = true,
                    GS1Format = true
                }
            };

            using var barsBitmap = writer.Write(machinePayload);
            int totalWidth = Math.Max(requestedWidth, barsBitmap.Width);
            int totalHeight = barsBitmap.Height + hriBandHeight;

            var bitmap = new System.Drawing.Bitmap(totalWidth, totalHeight, System.Drawing.Imaging.PixelFormat.Format32bppArgb);
            using var g = System.Drawing.Graphics.FromImage(bitmap);
            g.Clear(System.Drawing.Color.White);
            g.TextRenderingHint = System.Drawing.Text.TextRenderingHint.AntiAliasGridFit;

            int barX = (totalWidth - barsBitmap.Width) / 2;
            g.DrawImage(barsBitmap, barX, 0, barsBitmap.Width, barsBitmap.Height);

            if (!string.IsNullOrEmpty(hriText))
            {
                float maxTextWidth = Math.Max(40f, totalWidth - 12f);
                float fontSize = Math.Max(8f, hriBandHeight * 0.55f);
                using var probeFont = new System.Drawing.Font("Segoe UI", fontSize, System.Drawing.FontStyle.Regular, System.Drawing.GraphicsUnit.Pixel);
                float measuredWidth = g.MeasureString(hriText, probeFont).Width;
                if (measuredWidth > maxTextWidth && measuredWidth > 0)
                {
                    fontSize = Math.Max(7f, fontSize * (maxTextWidth / measuredWidth));
                }

                using var drawFont = new System.Drawing.Font("Segoe UI", fontSize, System.Drawing.FontStyle.Regular, System.Drawing.GraphicsUnit.Pixel);
                using var sf = new System.Drawing.StringFormat
                {
                    Alignment = System.Drawing.StringAlignment.Center,
                    LineAlignment = System.Drawing.StringAlignment.Center,
                    FormatFlags = System.Drawing.StringFormatFlags.NoWrap
                };
                var textRect = new System.Drawing.RectangleF(4, barsBitmap.Height, totalWidth - 8, hriBandHeight);
                g.DrawString(hriText, drawFont, System.Drawing.Brushes.Black, textRect, sf);
            }

            return bitmap;
        }

        private static string RenderCode128Svg(string machinePayload, string hriText, int requestedWidth, int requestedHeight)
        {
            var writer = new BarcodeWriterSvg
            {
                Format = BarcodeFormat.CODE_128,
                Options = new EncodingOptions
                {
                    Width = requestedWidth,
                    Height = requestedHeight,
                    Margin = 10,
                    PureBarcode = true,
                    GS1Format = true
                }
            };
            var svgImage = writer.Write(machinePayload);

            var doc = XDocument.Parse(svgImage.Content);
            var root = doc.Root;
            if (root == null) return svgImage.Content;

            XNamespace ns = root.Name.Namespace;
            double barWidth = ParseSvgLength(root.Attribute("width")?.Value, requestedWidth);
            double barHeight = ParseSvgLength(root.Attribute("height")?.Value, requestedHeight);

            const double hriBand = 22.0;
            double totalHeight = barHeight + hriBand;

            root.SetAttributeValue("width", barWidth.ToString(CultureInfo.InvariantCulture));
            root.SetAttributeValue("height", totalHeight.ToString(CultureInfo.InvariantCulture));

            var viewBoxAttr = root.Attribute("viewBox");
            double vbWidth = barWidth;
            double vbHeight = barHeight;
            if (viewBoxAttr != null)
            {
                var parts = viewBoxAttr.Value.Split(new[] { ' ', ',' }, StringSplitOptions.RemoveEmptyEntries);
                if (parts.Length == 4 &&
                    double.TryParse(parts[2], NumberStyles.Any, CultureInfo.InvariantCulture, out double parsedW) &&
                    double.TryParse(parts[3], NumberStyles.Any, CultureInfo.InvariantCulture, out double parsedH))
                {
                    vbWidth = parsedW;
                    vbHeight = parsedH;
                    viewBoxAttr.Value = $"{parts[0]} {parts[1]} {vbWidth.ToString(CultureInfo.InvariantCulture)} {(vbHeight + hriBand).ToString(CultureInfo.InvariantCulture)}";
                }
            }
            else
            {
                root.SetAttributeValue("viewBox", $"0 0 {vbWidth.ToString(CultureInfo.InvariantCulture)} {(vbHeight + hriBand).ToString(CultureInfo.InvariantCulture)}");
            }

            var bgRect = root.Element(ns + "rect");
            if (bgRect == null)
            {
                root.AddFirst(new XElement(ns + "rect",
                    new XAttribute("x", "0"),
                    new XAttribute("y", "0"),
                    new XAttribute("width", vbWidth.ToString(CultureInfo.InvariantCulture)),
                    new XAttribute("height", (vbHeight + hriBand).ToString(CultureInfo.InvariantCulture)),
                    new XAttribute("fill", "#FFFFFF")));
            }
            else
            {
                bgRect.SetAttributeValue("height", (vbHeight + hriBand).ToString(CultureInfo.InvariantCulture));
            }

            if (!string.IsNullOrEmpty(hriText))
            {
                double maxTextWidth = Math.Max(40.0, vbWidth - 12.0);
                double estimatedCharWidth = 6.6;
                double fontSize = 11.0;
                if (hriText.Length * estimatedCharWidth > maxTextWidth)
                {
                    fontSize = Math.Max(6.5, fontSize * (maxTextWidth / (hriText.Length * estimatedCharWidth)));
                }

                root.Add(new XElement(ns + "text",
                    new XAttribute("x", (vbWidth / 2.0).ToString("F1", CultureInfo.InvariantCulture)),
                    new XAttribute("y", (vbHeight + 15.0).ToString("F1", CultureInfo.InvariantCulture)),
                    new XAttribute("text-anchor", "middle"),
                    new XAttribute("font-family", "Segoe UI, Arial, sans-serif"),
                    new XAttribute("font-size", fontSize.ToString("F1", CultureInfo.InvariantCulture)),
                    new XAttribute("fill", "#000000"),
                    hriText));
            }

            return doc.ToString(SaveOptions.DisableFormatting);
        }

        private static double ParseSvgLength(string? raw, double fallback)
        {
            if (string.IsNullOrWhiteSpace(raw)) return fallback;
            string numeric = Regex.Replace(raw, @"[^0-9\.\-]", "");
            return double.TryParse(numeric, NumberStyles.Any, CultureInfo.InvariantCulture, out double val) ? val : fallback;
        }

        public string GenerateSvg(string barcodeData, Gs1BarcodeType type, IReadOnlyList<Gs1ParsedAi>? parsedAis = null)
        {
            string machinePayload = BuildGs1Payload(barcodeData, parsedAis, type);
            if (type == Gs1BarcodeType.Gs1DataMatrix)
            {
                return RenderDataMatrixSvg(machinePayload, 300);
            }

            string hriText = SanitizeHriText(barcodeData);
            return RenderCode128Svg(machinePayload, hriText, 300, 100);
        }

        public System.Windows.Media.Imaging.BitmapSource GenerateBitmapSource(string barcodeData, Gs1BarcodeType type, IReadOnlyList<Gs1ParsedAi>? parsedAis = null)
        {
            string machinePayload = BuildGs1Payload(barcodeData, parsedAis, type);
            System.Drawing.Bitmap bitmap;
            if (type == Gs1BarcodeType.Gs1DataMatrix)
            {
                bitmap = RenderDataMatrixBitmap(machinePayload, 400);
            }
            else
            {
                string hriText = SanitizeHriText(barcodeData);
                bitmap = RenderCode128Bitmap(machinePayload, hriText, 600, 200);
            }

            using (bitmap)
            {
                var hbitmap = bitmap.GetHbitmap();
                try
                {
                    var source = System.Windows.Interop.Imaging.CreateBitmapSourceFromHBitmap(
                        hbitmap,
                        System.IntPtr.Zero,
                        System.Windows.Int32Rect.Empty,
                        System.Windows.Media.Imaging.BitmapSizeOptions.FromEmptyOptions());

                    // Freeze it for cross-thread access if needed
                    source.Freeze();
                    return source;
                }
                finally
                {
                    // Clean up GDI handles to avoid memory leaks
                    DeleteObject(hbitmap);
                }
            }
        }

        [System.Runtime.InteropServices.DllImport("gdi32.dll")]
        private static extern bool DeleteObject(System.IntPtr hObject);

        public void SaveAsPdf(string barcodeData, Gs1BarcodeType type, string filePath, bool includeDetails = false, System.Collections.Generic.List<Gs1ParsedAi>? parsedAis = null, string? barcodeName = null, string? barcodeDescription = null)
        {
            System.Text.Encoding.RegisterProvider(System.Text.CodePagesEncodingProvider.Instance);
            if (PdfSharp.Fonts.GlobalFontSettings.FontResolver == null)
            {
                PdfSharp.Fonts.GlobalFontSettings.FontResolver = new SMS_Search.Utils.SystemFontResolver();
            }

            var document = new PdfDocument();
            var page = document.AddPage();
            var gfx = XGraphics.FromPdfPage(page);

            string tempImage = Path.GetTempFileName() + ".png";
            XImage? image = null;
            try
            {
                string machinePayload = BuildGs1Payload(barcodeData, parsedAis, type);
                string hriText = SanitizeHriText(barcodeData);

                if (type == Gs1BarcodeType.Gs1DataMatrix)
                {
                    using var bmp = RenderDataMatrixBitmap(machinePayload, 300);
                    bmp.Save(tempImage, System.Drawing.Imaging.ImageFormat.Png);
                }
                else
                {
                    using var bmp = RenderCode128Bitmap(machinePayload, hriText, 600, 200);
                    bmp.Save(tempImage, System.Drawing.Imaging.ImageFormat.Png);
                }

                image = XImage.FromFile(tempImage);

                double currentY = 50;

                if (!string.IsNullOrWhiteSpace(barcodeName))
                {
                    var fontName = new XFont("Arial", 20, XFontStyleEx.Bold);
                    gfx.DrawString(barcodeName, fontName, XBrushes.Black, new XRect(50, currentY, page.Width.Point - 100, 25), XStringFormats.TopCenter);
                    currentY += 30;
                }

                if (!string.IsNullOrWhiteSpace(barcodeDescription))
                {
                    var fontDesc = new XFont("Arial", 14, XFontStyleEx.Regular);
                    var formatter = new PdfSharp.Drawing.Layout.XTextFormatter(gfx);
                    var rect = new XRect(50, currentY, page.Width.Point - 100, 50);
                    formatter.DrawString(barcodeDescription, fontDesc, XBrushes.Black, rect, XStringFormats.TopCenter);
                    currentY += 40;
                }

                double imageWidth = type == Gs1BarcodeType.Gs1DataMatrix ? 180 : 300;
                double imageHeight = type == Gs1BarcodeType.Gs1DataMatrix ? 180 : 100;
                double imageX = type == Gs1BarcodeType.Gs1DataMatrix ? (page.Width.Point - imageWidth) / 2 : 50;
                gfx.DrawImage(image, imageX, currentY, imageWidth, imageHeight);

                var fontRegular = new XFont("Arial", 10, XFontStyleEx.Regular);

                currentY += imageHeight + 5;

                if (includeDetails && parsedAis != null && parsedAis.Count > 0)
                {
                    var fontBold = new XFont("Arial", 12, XFontStyleEx.Bold);
                    var fontSmall = new XFont("Arial", 8, XFontStyleEx.Regular);

                    double yPosition = currentY + 15; // Below the image

                    gfx.DrawString("GS1 Barcode Details", fontBold, XBrushes.Black, new XRect(50, yPosition, page.Width.Point - 100, 20), XStringFormats.TopLeft);
                    yPosition += 25;

                    gfx.DrawString($"Raw Data: {SanitizeHriText(barcodeData)}", fontRegular, XBrushes.Black, new XRect(50, yPosition, page.Width.Point - 100, 20), XStringFormats.TopLeft);
                    yPosition += 30;

                    // Draw table header
                    gfx.DrawString("AI", fontBold, XBrushes.Black, new XRect(50, yPosition, 50, 20), XStringFormats.TopLeft);
                    gfx.DrawString("Value", fontBold, XBrushes.Black, new XRect(100, yPosition, 150, 20), XStringFormats.TopLeft);
                    gfx.DrawString("Title", fontBold, XBrushes.Black, new XRect(250, yPosition, page.Width.Point - 300, 20), XStringFormats.TopLeft);
                    yPosition += 20;

                    gfx.DrawLine(new XPen(XColors.Black, 1), 50, yPosition, page.Width.Point - 50, yPosition);
                    yPosition += 5;

                    foreach (var ai in parsedAis)
                    {
                        string aiText = ai.Ai == "└─" ? "  └─" : ai.Ai ?? "";
                        string rawVal;
                        if (ai.Ai == "8110" || ai.Ai == "8112")
                        {
                            rawVal = "(See sub-fields below)";
                        }
                        else
                        {
                            rawVal = ai.RawValue ?? "";
                            var matchedOpt = ai.Definition?.Options?.Find(o => o.Value == rawVal);
                            if (matchedOpt != null)
                            {
                                rawVal = matchedOpt.DisplayText;
                            }
                        }
                        string title = ai.Definition?.Title ?? "Unknown";

                        gfx.DrawString(aiText, fontRegular, XBrushes.Black, new XRect(50, yPosition, 50, 20), XStringFormats.TopLeft);
                        gfx.DrawString(rawVal, fontRegular, XBrushes.Black, new XRect(100, yPosition, 150, 20), XStringFormats.TopLeft);
                        gfx.DrawString(title, fontRegular, XBrushes.Black, new XRect(250, yPosition, page.Width.Point - 300, 20), XStringFormats.TopLeft);

                        yPosition += 15;

                        if (!string.IsNullOrEmpty(ai.Definition?.Description) && ai.Definition.Description != ai.Definition.Title)
                        {
                            gfx.DrawString(ai.Definition.Description, fontSmall, XBrushes.Gray, new XRect(250, yPosition, page.Width.Point - 300, 20), XStringFormats.TopLeft);
                            yPosition += 15;
                        }

                        yPosition += 5;

                        if (yPosition > page.Height.Point - 50)
                        {
                            gfx.Dispose();
                            page = document.AddPage();
                            gfx = XGraphics.FromPdfPage(page);
                            yPosition = 50;
                        }
                    }
                }

                document.Save(filePath);
            }
            finally
            {
                gfx.Dispose();
                image?.Dispose();
                if (File.Exists(tempImage))
                {
                    try { File.Delete(tempImage); } catch { }
                }
            }
        }
    }
}
