using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Windows.Documents;
using System.Windows.Media;
using System.Xml.Linq;
using SMS_Search.Models.Gs1;
using SMS_Search.Services.Gs1;
using Xunit;

namespace SMSSearch.Tests
{
    public class Gs1BarcodeServiceTests
    {
        private const string SampleCouponData = "8110100120000208094165315000013150000100780005999991000517526290000";

        [Fact]
        public void GenerateBitmapSource_DataMatrix_HasTightQuietZoneAndNoExcessWhitespace()
        {
            var service = new Gs1BarcodeService();
            var bitmap = service.GenerateBitmapSource(SampleCouponData, Gs1BarcodeType.Gs1DataMatrix);

            int width = bitmap.PixelWidth;
            int height = bitmap.PixelHeight;
            Assert.True(width > 0 && height > 0);
            Assert.Equal(width, height);

            int stride = width * 4;
            byte[] pixels = new byte[height * stride];
            bitmap.CopyPixels(pixels, stride, 0);

            int minX = width;
            int maxX = -1;
            int minY = height;
            int maxY = -1;

            for (int y = 0; y < height; y++)
            {
                for (int x = 0; x < width; x++)
                {
                    int idx = (y * stride) + (x * 4);
                    byte b = pixels[idx];
                    byte g = pixels[idx + 1];
                    byte r = pixels[idx + 2];
                    if (r < 128 && g < 128 && b < 128)
                    {
                        if (x < minX) minX = x;
                        if (x > maxX) maxX = x;
                        if (y < minY) minY = y;
                        if (y > maxY) maxY = y;
                    }
                }
            }

            Assert.True(minX > 0 && minY > 0, "Expected non-zero quiet zone on top/left.");
            Assert.True(maxX < width - 1 && maxY < height - 1, "Expected non-zero quiet zone on right/bottom.");

            double inkWidthRatio = (double)(maxX - minX + 1) / width;
            double inkHeightRatio = (double)(maxY - minY + 1) / height;
            Assert.True(inkWidthRatio > 0.70, $"Expected tight DataMatrix horizontal fill (>70%), got {inkWidthRatio:P1}");
            Assert.True(inkHeightRatio > 0.70, $"Expected tight DataMatrix vertical fill (>70%), got {inkHeightRatio:P1}");
        }

        [Fact]
        public void GenerateSvg_DataMatrix_ProducesTightViewBoxAndRectangles()
        {
            var service = new Gs1BarcodeService();
            string svg = service.GenerateSvg(SampleCouponData, Gs1BarcodeType.Gs1DataMatrix);

            Assert.Contains("<svg", svg);
            Assert.Contains("viewBox=\"0 0 ", svg);
            Assert.Contains("<rect", svg);
        }

        [Fact]
        public void Gs1PrintDocumentBuilder_Build_PopulatesDocumentForPortraitAndLandscape()
        {
            RunOnStaThread(() =>
            {
                var service = new Gs1BarcodeService();
                var bmp = service.GenerateBitmapSource(SampleCouponData, Gs1BarcodeType.Gs1DataMatrix);
                var parsedAis = new List<Gs1ParsedAi>
                {
                    new Gs1ParsedAi
                    {
                        Ai = "8110",
                        RawValue = SampleCouponData.Substring(4),
                        Definition = new Gs1AiDefinition { Ai = "8110", Title = "Coupon Code", Description = "Coupon code identification" }
                    },
                    new Gs1ParsedAi
                    {
                        Ai = "└─",
                        RawValue = "0012000",
                        Definition = new Gs1AiDefinition { Ai = "└─", Title = "Primary Company Prefix", Description = "Primary GS1 Company Prefix" }
                    }
                };

                var portraitOptions = new Gs1PrintDocumentOptions(
                    BarcodeData: SampleCouponData,
                    Symbology: Gs1BarcodeType.Gs1DataMatrix,
                    BarcodeImage: bmp,
                    IncludeDetails: true,
                    ParsedAis: parsedAis,
                    BarcodeName: "Sample Coupon",
                    BarcodeDescription: "Test Description",
                    PageWidth: 816.0,
                    PageHeight: 1056.0);

                FlowDocument portraitDoc = Gs1PrintDocumentBuilder.Build(portraitOptions);
                Assert.Equal(816.0, portraitDoc.PageWidth);
                Assert.Equal(1056.0, portraitDoc.PageHeight);
                Assert.Equal(816.0 - 96.0, portraitDoc.ColumnWidth);
                Assert.Equal(Brushes.White, portraitDoc.Background);
                Assert.Equal(Brushes.Black, portraitDoc.Foreground);

                var table = portraitDoc.Blocks.OfType<Table>().SingleOrDefault();
                Assert.NotNull(table);
                // Header row + 2 AI rows
                Assert.Equal(3, table!.RowGroups[0].Rows.Count);
                Assert.Equal(3, table.Columns.Count);
                Assert.Equal(816.0 - 96.0, table.Columns.Sum(c => c.Width.Value));

                var landscapeNoDetails = portraitOptions with
                {
                    IncludeDetails = false,
                    PageWidth = 1056.0,
                    PageHeight = 816.0
                };

                FlowDocument landscapeDoc = Gs1PrintDocumentBuilder.Build(landscapeNoDetails);
                Assert.Equal(1056.0, landscapeDoc.PageWidth);
                Assert.Equal(816.0, landscapeDoc.PageHeight);
                Assert.Equal(1056.0 - 96.0, landscapeDoc.ColumnWidth);
                Assert.Empty(landscapeDoc.Blocks.OfType<Table>());
            });
        }

        [Fact]
        public void Gs1PrintDocumentBuilder_FullCouponWithDetails_DoesNotCollapseIntoDozensOfPages()
        {
            RunOnStaThread(() =>
            {
                var service = new Gs1BarcodeService();
                var bmp = service.GenerateBitmapSource(SampleCouponData, Gs1BarcodeType.Gs1DataMatrix);
                var parsedAis = new List<Gs1ParsedAi>
                {
                    new Gs1ParsedAi
                    {
                        Ai = "8110",
                        RawValue = SampleCouponData.Substring(4),
                        Definition = new Gs1AiDefinition
                        {
                            Ai = "8110",
                            Title = "Coupon Code",
                            Description = "Coupon code identification for use in North America"
                        }
                    }
                };

                for (int i = 1; i <= 14; i++)
                {
                    parsedAis.Add(new Gs1ParsedAi
                    {
                        Ai = "└─",
                        RawValue = i == 2 ? "0012000" : i.ToString(),
                        Definition = new Gs1AiDefinition
                        {
                            Ai = "└─",
                            Title = $"Coupon Sub-Field Title {i}",
                            Description = "Detailed explanation of the GS1 Databar Coupon sub-field meaning and validation rules."
                        }
                    });
                }

                var options = new Gs1PrintDocumentOptions(
                    BarcodeData: SampleCouponData,
                    Symbology: Gs1BarcodeType.Gs1DataMatrix,
                    BarcodeImage: bmp,
                    IncludeDetails: true,
                    ParsedAis: parsedAis,
                    BarcodeName: "Full Coupon",
                    BarcodeDescription: "15-row GS1 Databar Coupon pagination regression test",
                    PageWidth: 816.0,
                    PageHeight: 1056.0);

                FlowDocument doc = Gs1PrintDocumentBuilder.Build(options);
                var paginator = ((IDocumentPaginatorSource)doc).DocumentPaginator;
                paginator.ComputePageCount();

                Assert.InRange(paginator.PageCount, 1, 3);
            });
        }

        [Fact]
        public void Gs1PrintDocumentBuilder_InsertWrapOpportunities_WrapsLongTokensAndPreservesSpacedText()
        {
            string longToken = new string('9', 40);
            string wrapped = Gs1PrintDocumentBuilder.InsertWrapOpportunities(longToken, 18);
            Assert.Contains("\u200B", wrapped);
            Assert.Equal(longToken, wrapped.Replace("\u200B", string.Empty));

            string normalText = "Short spaced words here";
            Assert.Equal(normalText, Gs1PrintDocumentBuilder.InsertWrapOpportunities(normalText, 18));
        }

        [Fact]
        public void BuildGs1Payload_HandlesFnc1AndGroupSeparatorsCorrectly()
        {
            var parsedAis = new List<Gs1ParsedAi>
            {
                new Gs1ParsedAi
                {
                    Ai = "01",
                    RawValue = "00012345678905",
                    Definition = new Gs1AiDefinition { Ai = "01", IsVariableLength = false }
                },
                new Gs1ParsedAi
                {
                    Ai = "10",
                    RawValue = "LOT123",
                    Definition = new Gs1AiDefinition { Ai = "10", IsVariableLength = true }
                },
                new Gs1ParsedAi
                {
                    Ai = "21",
                    RawValue = "SER999",
                    Definition = new Gs1AiDefinition { Ai = "21", IsVariableLength = true }
                }
            };

            string payload128 = Gs1BarcodeService.BuildGs1Payload("(01)00012345678905(10)LOT123(21)SER999", parsedAis, Gs1BarcodeType.Gs1_128);
            Assert.Equal("010001234567890510LOT123\u001D21SER999", payload128);

            string payloadDm = Gs1BarcodeService.BuildGs1Payload("(01)00012345678905(10)LOT123(21)SER999", parsedAis, Gs1BarcodeType.Gs1DataMatrix);
            Assert.Equal("\u001D010001234567890510LOT123\u001D21SER999", payloadDm);
        }

        [Fact]
        public void GenerateSvg_And_GenerateBitmapSource_Gs1128_WithVariableLengthMultiAi_RenderCleanly()
        {
            var service = new Gs1BarcodeService();
            var parsedAis = new List<Gs1ParsedAi>
            {
                new Gs1ParsedAi { Ai = "01", RawValue = "00012345678905", Definition = new Gs1AiDefinition { Ai = "01", IsVariableLength = false } },
                new Gs1ParsedAi { Ai = "10", RawValue = "LOT123", Definition = new Gs1AiDefinition { Ai = "10", IsVariableLength = true } },
                new Gs1ParsedAi { Ai = "21", RawValue = "SER999", Definition = new Gs1AiDefinition { Ai = "21", IsVariableLength = true } }
            };
            const string hri = "(01)00012345678905(10)LOT123(21)SER999";

            string svg = service.GenerateSvg(hri, Gs1BarcodeType.Gs1_128, parsedAis);
            var doc = XDocument.Parse(svg);
            Assert.NotNull(doc.Root);
            Assert.Contains(hri, doc.Descendants().Where(e => e.Name.LocalName == "text").Select(e => e.Value));

            var bmp = service.GenerateBitmapSource(hri, Gs1BarcodeType.Gs1_128, parsedAis);
            Assert.True(bmp.PixelWidth > 0 && bmp.PixelHeight > 0);
        }

        [Fact]
        public void Gs1PrintDocumentBuilder_Build_DisplaysOptionCodeAndLabelInValueColumn()
        {
            RunOnStaThread(() =>
            {
                var service = new Gs1BarcodeService();
                var bmp = service.GenerateBitmapSource(SampleCouponData, Gs1BarcodeType.Gs1DataMatrix);
                var parsedAis = new List<Gs1ParsedAi>
                {
                    new Gs1ParsedAi
                    {
                        Ai = "└─",
                        RawValue = "6",
                        Definition = new Gs1AiDefinition
                        {
                            Ai = "└─",
                            Title = "Save Value Code",
                            Description = "Determines how Save Value is interpreted",
                            Options = new List<Gs1AiOption>
                            {
                                new Gs1AiOption { Value = "6", Label = "Cents Off Total Transaction (2 implied decimals)" }
                            }
                        }
                    }
                };

                var options = new Gs1PrintDocumentOptions(
                    BarcodeData: SampleCouponData,
                    Symbology: Gs1BarcodeType.Gs1DataMatrix,
                    BarcodeImage: bmp,
                    IncludeDetails: true,
                    ParsedAis: parsedAis,
                    BarcodeName: null,
                    BarcodeDescription: null);

                FlowDocument doc = Gs1PrintDocumentBuilder.Build(options);
                string docText = new TextRange(doc.ContentStart, doc.ContentEnd).Text;
                Assert.Contains("6 - Cents Off Total Transaction", docText);
            });
        }

        private static void RunOnStaThread(Action action)
        {
            Exception? captured = null;
            var thread = new Thread(() =>
            {
                try
                {
                    action();
                }
                catch (Exception ex)
                {
                    captured = ex;
                }
            });
            thread.SetApartmentState(ApartmentState.STA);
            thread.Start();
            thread.Join();

            if (captured != null)
            {
                System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(captured).Throw();
            }
        }
    }
}

