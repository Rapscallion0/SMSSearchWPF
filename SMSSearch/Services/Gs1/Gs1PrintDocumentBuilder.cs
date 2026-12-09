using System;
using System.Collections.Generic;
using System.Text;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using SMS_Search.Models.Gs1;
using Brush = System.Windows.Media.Brush;
using Brushes = System.Windows.Media.Brushes;
using FontFamily = System.Windows.Media.FontFamily;
using HorizontalAlignment = System.Windows.HorizontalAlignment;
using Image = System.Windows.Controls.Image;

namespace SMS_Search.Services.Gs1
{
    public sealed record Gs1PrintDocumentOptions(
        string BarcodeData,
        Gs1BarcodeType Symbology,
        BitmapSource? BarcodeImage,
        bool IncludeDetails,
        IReadOnlyList<Gs1ParsedAi> ParsedAis,
        string? BarcodeName,
        string? BarcodeDescription,
        double PageWidth = 816.0,
        double PageHeight = 1056.0);

    public static class Gs1PrintDocumentBuilder
    {
        public static FlowDocument Build(Gs1PrintDocumentOptions options)
        {
            double contentWidth = Math.Max(200.0, options.PageWidth - 96.0);

            var doc = new FlowDocument
            {
                PageWidth = options.PageWidth,
                PageHeight = options.PageHeight,
                ColumnWidth = contentWidth,
                PagePadding = new Thickness(48),
                Background = Brushes.White,
                Foreground = Brushes.Black,
                FontFamily = new FontFamily("Segoe UI"),
                FontSize = 11
            };

            if (!string.IsNullOrWhiteSpace(options.BarcodeName))
            {
                doc.Blocks.Add(new Paragraph(new Run(options.BarcodeName))
                {
                    FontSize = 18,
                    FontWeight = FontWeights.Bold,
                    Foreground = Brushes.Black,
                    TextAlignment = TextAlignment.Center,
                    Margin = new Thickness(0, 0, 0, 4)
                });
            }

            if (!string.IsNullOrWhiteSpace(options.BarcodeDescription))
            {
                doc.Blocks.Add(new Paragraph(new Run(options.BarcodeDescription))
                {
                    FontSize = 13,
                    Foreground = Brushes.DimGray,
                    TextAlignment = TextAlignment.Center,
                    Margin = new Thickness(0, 0, 0, 14)
                });
            }

            if (options.BarcodeImage != null)
            {
                var image = new Image
                {
                    Source = options.BarcodeImage,
                    Stretch = Stretch.Uniform,
                    MaxHeight = options.Symbology == Gs1BarcodeType.Gs1DataMatrix ? 200 : 120,
                    MaxWidth = Math.Max(100, options.PageWidth - 120),
                    HorizontalAlignment = HorizontalAlignment.Center
                };
                RenderOptions.SetBitmapScalingMode(image, BitmapScalingMode.NearestNeighbor);

                doc.Blocks.Add(new BlockUIContainer(image)
                {
                    Margin = new Thickness(0, 4, 0, 18)
                });
            }

            if (options.IncludeDetails && options.ParsedAis.Count > 0)
            {
                doc.Blocks.Add(new Paragraph(new Run("GS1 Barcode Details"))
                {
                    FontSize = 14,
                    FontWeight = FontWeights.Bold,
                    Foreground = Brushes.Black,
                    Margin = new Thickness(0, 8, 0, 4)
                });

                doc.Blocks.Add(new Paragraph(new Run($"Raw Data: {InsertWrapOpportunities(SanitizeControlChars(options.BarcodeData), 32)}"))
                {
                    FontSize = 10,
                    Foreground = Brushes.Black,
                    Margin = new Thickness(0, 0, 0, 12)
                });

                double aiColWidth = 55.0;
                double valColWidth = Math.Min(180.0, Math.Round(contentWidth * 0.25));
                double titleColWidth = Math.Max(200.0, contentWidth - aiColWidth - valColWidth);

                var table = new Table
                {
                    CellSpacing = 0,
                    Margin = new Thickness(0)
                };
                table.Columns.Add(new TableColumn { Width = new GridLength(aiColWidth) });
                table.Columns.Add(new TableColumn { Width = new GridLength(valColWidth) });
                table.Columns.Add(new TableColumn { Width = new GridLength(titleColWidth) });

                var rowGroup = new TableRowGroup();
                var headerRow = new TableRow();
                headerRow.Cells.Add(CreateHeaderCell("AI"));
                headerRow.Cells.Add(CreateHeaderCell("Value"));
                headerRow.Cells.Add(CreateHeaderCell("Title"));
                rowGroup.Rows.Add(headerRow);

                foreach (var ai in options.ParsedAis)
                {
                    var row = new TableRow();
                    string aiText = ai.Ai == "└─" ? "  └─" : (ai.Ai ?? string.Empty);
                    bool isRootComposite = ai.Ai == "8110" || ai.Ai == "8112";
                    string valueText = ai.RawValue ?? string.Empty;
                    if (!isRootComposite)
                    {
                        var matchedOption = ai.Definition?.Options?.Find(o => o.Value == valueText);
                        if (matchedOption != null)
                        {
                            valueText = matchedOption.DisplayText;
                        }
                    }

                    string displayVal = isRootComposite
                        ? "(See sub-fields below)"
                        : InsertWrapOpportunities(valueText, 18);

                    row.Cells.Add(CreateBodyCell(aiText, Brushes.Black));
                    row.Cells.Add(CreateBodyCell(displayVal, isRootComposite ? Brushes.DimGray : Brushes.Black));

                    var titleCell = CreateBodyCell(ai.Definition?.Title ?? "Unknown", Brushes.Black);
                    if (!string.IsNullOrEmpty(ai.Definition?.Description) &&
                        ai.Definition.Description != ai.Definition.Title)
                    {
                        titleCell.Blocks.Add(new Paragraph(new Run(ai.Definition.Description))
                        {
                            FontSize = 9.5,
                            Foreground = Brushes.DimGray,
                            Margin = new Thickness(0, 2, 0, 0)
                        });
                    }
                    row.Cells.Add(titleCell);
                    rowGroup.Rows.Add(row);
                }

                table.RowGroups.Add(rowGroup);
                doc.Blocks.Add(table);
            }

            return doc;
        }

        private static string SanitizeControlChars(string text)
        {
            if (string.IsNullOrEmpty(text)) return string.Empty;
            var sb = new StringBuilder(text.Length);
            foreach (char ch in text)
            {
                if (ch >= ' ') sb.Append(ch);
            }
            return sb.ToString();
        }

        public static string InsertWrapOpportunities(string text, int maxUnbrokenLength = 18)
        {
            if (string.IsNullOrEmpty(text) || maxUnbrokenLength <= 0 || text.Length <= maxUnbrokenLength)
            {
                return text;
            }

            var sb = new StringBuilder(text.Length + (text.Length / maxUnbrokenLength));
            int run = 0;
            foreach (char ch in text)
            {
                if (char.IsWhiteSpace(ch))
                {
                    run = 0;
                }
                else
                {
                    if (run >= maxUnbrokenLength)
                    {
                        sb.Append('\u200B');
                        run = 0;
                    }
                    run++;
                }

                sb.Append(ch);
            }

            return sb.ToString();
        }

        private static TableCell CreateHeaderCell(string text)
        {
            return new TableCell(new Paragraph(new Run(text))
            {
                FontWeight = FontWeights.Bold,
                Foreground = Brushes.Black,
                Margin = new Thickness(0)
            })
            {
                BorderBrush = Brushes.Black,
                BorderThickness = new Thickness(0, 0, 0, 1),
                Padding = new Thickness(3, 4, 6, 4)
            };
        }

        private static TableCell CreateBodyCell(string text, Brush foreground)
        {
            return new TableCell(new Paragraph(new Run(text))
            {
                Foreground = foreground,
                Margin = new Thickness(0)
            })
            {
                BorderBrush = Brushes.LightGray,
                BorderThickness = new Thickness(0, 0, 0, 0.5),
                Padding = new Thickness(3, 4, 6, 4)
            };
        }
    }
}

