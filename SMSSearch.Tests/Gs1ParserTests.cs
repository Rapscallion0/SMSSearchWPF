using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using SMS_Search.Models.Gs1;
using SMS_Search.Services.Gs1;
using SMS_Search.ViewModels.Gs1;
using Xunit;

namespace SMSSearch.Tests
{
    public class Gs1ParserTests
    {
        [Fact]
        public void Parse_EmptyBarcode_ReturnsInvalidResult()
        {
            var parser = new Gs1Parser();
            var result = parser.Parse("", new List<Gs1AiDefinition>());

            Assert.False(result.IsValid);
            Assert.Equal("Barcode is empty.", result.ErrorMessage);
        }

        [Fact]
        public void Parse_ValidParenthesizedGtin_ParsesAi01()
        {
            var parser = new Gs1Parser();
            var defs = new List<Gs1AiDefinition>
            {
                new Gs1AiDefinition { Ai = "01", Title = "GTIN", MinLength = 14, MaxLength = 14, IsVariableLength = false }
            };

            var result = parser.Parse("(01)00012345678905", defs);

            Assert.Single(result.ParsedAis);
            Assert.Equal("01", result.ParsedAis[0].Ai);
            Assert.Equal("00012345678905", result.ParsedAis[0].RawValue);
        }

        [Fact]
        public void Gs1ParsedAiViewModel_RootComplexAi_ShowsClearCompositeDisplayValueAndUpdatesOnDraftChange()
        {
            var def8110 = new Gs1AiDefinition { Ai = "8110", Title = "Coupon Code", MinLength = 1, MaxLength = 70 };
            var vm8110 = new Gs1ParsedAiViewModel(new Gs1ParsedAi { Ai = "8110", Definition = def8110, RawValue = "123456" });

            Assert.True(vm8110.IsRootComplexAi);
            Assert.True(vm8110.IsEffectivelyReadOnly);
            Assert.Equal("(Composite — 6 chars, edit fields below)", vm8110.DisplayValue);

            var changedProps = new List<string?>();
            vm8110.PropertyChanged += (_, e) => changedProps.Add(e.PropertyName);

            vm8110.DraftValue = "";
            Assert.Contains(nameof(Gs1ParsedAiViewModel.DisplayValue), changedProps);
            Assert.Equal("(Composite — edit fields below)", vm8110.DisplayValue);

            var def8112 = new Gs1AiDefinition { Ai = "8112", Title = "Paperless Coupon", MinLength = 1, MaxLength = 70 };
            var vm8112 = new Gs1ParsedAiViewModel(new Gs1ParsedAi { Ai = "8112", Definition = def8112, RawValue = "ABCD" });
            Assert.True(vm8112.IsRootComplexAi);
            Assert.Equal("(Composite — 4 chars, edit fields below)", vm8112.DisplayValue);

            var def01 = new Gs1AiDefinition { Ai = "01", Title = "GTIN", MinLength = 14, MaxLength = 14 };
            var vm01 = new Gs1ParsedAiViewModel(new Gs1ParsedAi { Ai = "01", Definition = def01, RawValue = "00012345678905" });
            Assert.False(vm01.IsRootComplexAi);
            Assert.Equal("00012345678905", vm01.DisplayValue);
        }

        [Fact]
        public void Gs1Repository_NormalizeKnownAiTitles_HealsUnknownAndInjectsMissing()
        {
            var existingDefs = new List<Gs1AiDefinition>
            {
                new Gs1AiDefinition { Ai = "8110", Title = "Unknown", Description = "Coupon code identification for use in North America" },
                new Gs1AiDefinition { Ai = "8112", Title = "", Description = "Positive offer file coupon code" }
            };

            Gs1Repository.NormalizeKnownAiTitles(existingDefs);

            Assert.Equal(2, existingDefs.Count);
            Assert.Equal("Coupon Code", existingDefs[0].Title);
            Assert.Equal("Coupon code identification for use in North America", existingDefs[0].Description);
            Assert.Equal("Paperless Coupon", existingDefs[1].Title);
            Assert.Equal("Positive offer file coupon code", existingDefs[1].Description);

            var emptyDefs = new List<Gs1AiDefinition>();
            Gs1Repository.NormalizeKnownAiTitles(emptyDefs);

            Assert.Equal(2, emptyDefs.Count);
            Assert.Equal("8110", emptyDefs[0].Ai);
            Assert.Equal("Coupon Code", emptyDefs[0].Title);
            Assert.Equal("8112", emptyDefs[1].Ai);
            Assert.Equal("Paperless Coupon", emptyDefs[1].Title);
        }

        [Fact]
        public void Gs1SubDictionary_OptionTables_MatchOfficialGs1UsNacagCodes()
        {
            string subPath = Path.Combine(AppContext.BaseDirectory, "Resources", "gs1-sub-dictionary.json");
            Assert.True(File.Exists(subPath), $"Expected GS1 sub-dictionary at {subPath}");

            string json = File.ReadAllText(subPath);
            var defs = JsonSerializer.Deserialize<List<Gs1AiDefinition>>(json);
            Assert.NotNull(defs);

            foreach (string reqCodeTitle in new[]
            {
                "Primary Purchase Requirement Code",
                "2nd Purchase Requirement Code",
                "3rd Purchase Requirement Code"
            })
            {
                var def = Assert.Single(defs!, d => d.Title == reqCodeTitle);
                Assert.NotNull(def.Options);
                Assert.Equal(new[] { "0", "1", "2", "3", "4", "9" }, def.Options!.Select(o => o.Value));
                Assert.Equal("Weight in Kilograms (3 implied decimals)", def.Options.Single(o => o.Value == "4").Label);
                Assert.Equal("Cashier Intervention Required", def.Options.Single(o => o.Value == "9").Label);
            }

            var rulesDef = Assert.Single(defs!, d => d.Title == "2nd Additional Purchase Rules Code");
            Assert.Equal(new[] { "0", "1", "2", "3" }, rulesDef.Options!.Select(o => o.Value));

            var saveCodeDef = Assert.Single(defs!, d => d.Title == "Save Value Code");
            Assert.NotNull(saveCodeDef.Options);
            Assert.Equal(new[] { "0", "1", "2", "5", "6" }, saveCodeDef.Options!.Select(o => o.Value));
            Assert.Equal("Multiple Free Items (Quantity Free)", saveCodeDef.Options.Single(o => o.Value == "2").Label);
            Assert.Equal("Percent Off Item (Whole Percent)", saveCodeDef.Options.Single(o => o.Value == "5").Label);
            Assert.Equal("Cents Off Total Transaction (2 implied decimals)", saveCodeDef.Options.Single(o => o.Value == "6").Label);

            var appliesDef = Assert.Single(defs!, d => d.Title == "Applies to Which Item");
            Assert.Equal(new[] { "0", "1", "2" }, appliesDef.Options!.Select(o => o.Value));

            var storeDef = Assert.Single(defs!, d => d.Title == "Store Coupon");
            Assert.Equal(new[] { "0", "1" }, storeDef.Options!.Select(o => o.Value));

            var multiplyDef = Assert.Single(defs!, d => d.Title == "Don't Multiply Flag");
            Assert.Equal(new[] { "0", "1" }, multiplyDef.Options!.Select(o => o.Value));

            var retailerLenDef = Assert.Single(defs!, d => d.Title == "Retailer Company Prefix / GLN Length");
            Assert.True(retailerLenDef.IsReadOnly);

            var retailerDef = Assert.Single(defs!, d => d.Title == "Retailer Company Prefix / GLN");
            Assert.Equal(13, retailerDef.MaxLength);

            var serialDef = Assert.Single(defs!, d => d.Title == "Serial Number");
            Assert.Equal("N", serialDef.DataType);
        }

        [Fact]
        public void Parse_ParenthesizedMultiAiWithVariableLength_SplitsAllAis()
        {
            var parser = new Gs1Parser();
            var defs = new List<Gs1AiDefinition>
            {
                new Gs1AiDefinition { Ai = "01", Title = "GTIN", MinLength = 14, MaxLength = 14, IsVariableLength = false, DataType = "N", Specification = "N14,csum" },
                new Gs1AiDefinition { Ai = "10", Title = "Batch or lot number", MinLength = 1, MaxLength = 20, IsVariableLength = true, DataType = "X", Specification = "X..20" },
                new Gs1AiDefinition { Ai = "21", Title = "Serial number", MinLength = 1, MaxLength = 20, IsVariableLength = true, DataType = "X", Specification = "X..20" }
            };

            var result = parser.Parse("(01)00012345678905(10)LOT123(21)SER999", defs);

            Assert.True(result.IsValid);
            Assert.Equal(3, result.ParsedAis.Count);
            Assert.Equal("01", result.ParsedAis[0].Ai);
            Assert.Equal("00012345678905", result.ParsedAis[0].RawValue);
            Assert.Equal("10", result.ParsedAis[1].Ai);
            Assert.Equal("LOT123", result.ParsedAis[1].RawValue);
            Assert.Equal("21", result.ParsedAis[2].Ai);
            Assert.Equal("SER999", result.ParsedAis[2].RawValue);
        }

        [Theory]
        [InlineData("]C1")]
        [InlineData("]d2")]
        [InlineData("]e0")]
        [InlineData("]Q3")]
        public void Parse_StripsAllStandardAimSymbologyPrefixes(string prefix)
        {
            var parser = new Gs1Parser();
            var defs = new List<Gs1AiDefinition>
            {
                new Gs1AiDefinition { Ai = "01", Title = "GTIN", MinLength = 14, MaxLength = 14, IsVariableLength = false, DataType = "N", Specification = "N14,csum" }
            };

            var result = parser.Parse($"{prefix}0100012345678905", defs);

            Assert.True(result.IsValid);
            var ai = Assert.Single(result.ParsedAis);
            Assert.Equal("01", ai.Ai);
            Assert.Equal("00012345678905", ai.RawValue);
        }

        [Fact]
        public void Parse_CheckDigitValidation_HandlesCompositePrefixInvalidDigitAndNonDigit()
        {
            var parser = new Gs1Parser();
            var defs = new List<Gs1AiDefinition>
            {
                new Gs1AiDefinition { Ai = "01", Title = "GTIN", MinLength = 14, MaxLength = 14, IsVariableLength = false, DataType = "X", Specification = "N14,csum" },
                new Gs1AiDefinition { Ai = "255", Title = "GCN", MinLength = 13, MaxLength = 25, IsVariableLength = true, DataType = "N", Specification = "N13,csum [N..12]" }
            };

            var validGcn = parser.Parse("(255)00012345678959876", defs);
            Assert.True(validGcn.IsValid);

            var badCheckDigit = parser.Parse("(01)00012345678900", defs);
            Assert.False(badCheckDigit.IsValid);
            Assert.False(string.IsNullOrEmpty(badCheckDigit.ErrorMessage));
            Assert.False(badCheckDigit.ParsedAis[0].IsValid);

            var nonDigitEnd = parser.Parse("(01)0001234567890A", defs);
            Assert.False(nonDigitEnd.IsValid);
            Assert.False(nonDigitEnd.ParsedAis[0].IsValid);
        }

        [Fact]
        public void Gs1AiOption_And_ParsedAiViewModel_DisplayCodeAndLabel()
        {
            var option = new Gs1AiOption
            {
                Value = "6",
                Label = "Cents Off Total Transaction (2 implied decimals)"
            };
            Assert.Equal("6 - Cents Off Total Transaction (2 implied decimals)", option.DisplayText);

            var storeDef = new Gs1AiDefinition
            {
                Ai = "└─",
                Title = "Store Coupon",
                ControlType = "CheckBox",
                MinLength = 1,
                MaxLength = 1,
                DataType = "N",
                Options = new List<Gs1AiOption>
                {
                    new Gs1AiOption { Value = "0", Label = "Manufacturer Coupon" },
                    new Gs1AiOption { Value = "1", Label = "Store Coupon" }
                }
            };

            var unsetVm = new Gs1ParsedAiViewModel(new Gs1ParsedAi { Ai = "└─", Definition = storeDef, RawValue = "" });
            Assert.Equal("(Not set)", unsetVm.OptionDisplayText);

            var setVm = new Gs1ParsedAiViewModel(new Gs1ParsedAi { Ai = "└─", Definition = storeDef, RawValue = "1" });
            Assert.Equal("1 - Store Coupon", setVm.OptionDisplayText);
        }

        [Fact]
        public void Gs1ParsedAiViewModel_AllowsNaForSecondaryCompanyPrefix()
        {
            var def2 = new Gs1AiDefinition { Ai = "└─", Title = "2nd Purchase Company Prefix", MinLength = 1, MaxLength = 12, DataType = "N" };
            var vm2 = new Gs1ParsedAiViewModel(new Gs1ParsedAi { Ai = "└─", Definition = def2, RawValue = "N/A" });
            Assert.False(vm2.HasErrors);

            var def3 = new Gs1AiDefinition { Ai = "└─", Title = "3rd Purchase Company Prefix", MinLength = 1, MaxLength = 12, DataType = "N" };
            var vm3 = new Gs1ParsedAiViewModel(new Gs1ParsedAi { Ai = "└─", Definition = def3, RawValue = "N/A" });
            Assert.False(vm3.HasErrors);
        }

        [Fact]
        public void Gs1DatabarCouponEncoder_And_Parser_HandleOptionalFieldsPaddingAnd13DigitGln()
        {
            string subPath = Path.Combine(AppContext.BaseDirectory, "Resources", "gs1-sub-dictionary.json");
            var subDefs = JsonSerializer.Deserialize<List<Gs1AiDefinition>>(File.ReadAllText(subPath))!;
            foreach (var d in subDefs) d.Ai = "└─";
            subDefs.Add(new Gs1AiDefinition { Ai = "8110", Title = "Coupon Code", MinLength = 1, MaxLength = 70, IsVariableLength = true, DataType = "X", Specification = "X..70" });

            Gs1ParsedAiViewModel MakeSub(string title, string val) =>
                new(new Gs1ParsedAi { Ai = "└─", RawValue = val, Definition = subDefs.FirstOrDefault(d => d.Title == title) ?? new Gs1AiDefinition { Ai = "└─", Title = title } });

            var vms = new List<Gs1ParsedAiViewModel>
            {
                new(new Gs1ParsedAi { Ai = "8110", RawValue = "", Definition = subDefs.First(d => d.Ai == "8110") }),
                MakeSub("Primary Company Prefix", "0012000"),
                MakeSub("Offer Code", "123"),
                MakeSub("Save Value", "100"),
                MakeSub("Primary Purchase Requirement", "1"),
                MakeSub("Primary Purchase Requirement Code", "0"),
                MakeSub("Primary Purchase Family Code", "5"),
                MakeSub("2nd Purchase Requirement", "2"),
                MakeSub("3rd Purchase Family Code", "12"),
                MakeSub("Retailer Company Prefix / GLN", "0614141000012"),
                MakeSub("Store Coupon", "1")
            };

            string encoded = Gs1DatabarCouponEncoder.Encode(vms);
            // Primary Family Code "5" -> "005", 13-digit GLN VLI 7 -> "670614141000012", Store Coupon alone -> "90010"
            Assert.Contains("0005", encoded);
            Assert.EndsWith("67061414100001290010", encoded);

            var parser = new Gs1Parser();
            var parsed = parser.Parse("8110" + encoded, subDefs);
            Assert.Equal("005", parsed.ParsedAis.First(a => a.Definition?.Title == "Primary Purchase Family Code").RawValue);
            Assert.Equal("7", parsed.ParsedAis.First(a => a.Definition?.Title == "Retailer Company Prefix / GLN Length").RawValue);
            Assert.Equal("0614141000012", parsed.ParsedAis.First(a => a.Definition?.Title == "Retailer Company Prefix / GLN").RawValue);
            Assert.Equal("1", parsed.ParsedAis.First(a => a.Definition?.Title == "Store Coupon").RawValue);
        }

        [Fact]
        public void Gs1ParsedAiViewModel_ComboBoxDraftChange_AutoCommitsValidValueAndIgnoresEmpty()
        {
            var reqCodeDef = new Gs1AiDefinition
            {
                Ai = "└─",
                Title = "Primary Purchase Requirement Code",
                ControlType = "ComboBox",
                MinLength = 1,
                MaxLength = 1,
                DataType = "N",
                Options = new List<Gs1AiOption>
                {
                    new Gs1AiOption { Value = "0", Label = "Units (Threshold Quantity)" },
                    new Gs1AiOption { Value = "1", Label = "Cash Value of Qualifying Items (2 implied decimals)" }
                }
            };

            var vm = new Gs1ParsedAiViewModel(new Gs1ParsedAi { Ai = "└─", Definition = reqCodeDef, RawValue = "0" });
            var changedProps = new List<string?>();
            vm.PropertyChanged += (_, e) => changedProps.Add(e.PropertyName);

            vm.DraftValue = "1";

            Assert.Equal("1", vm.RawValue);
            Assert.False(vm.IsModified);
            Assert.Contains(nameof(Gs1ParsedAiViewModel.RawValue), changedProps);

            vm.DraftValue = "";
            Assert.Equal("1", vm.RawValue);
        }
    }
}

