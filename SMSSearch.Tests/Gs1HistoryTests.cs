using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using System.Threading.Tasks;
using Moq;
using SMS_Search.Models.Gs1;
using SMS_Search.Services;
using SMS_Search.Services.Gs1;
using SMS_Search.Utils;
using SMS_Search.ViewModels.Gs1;
using Xunit;

namespace SMSSearch.Tests
{
    public class Gs1HistoryTests
    {
        private static (Gs1ToolkitViewModel Vm, Mock<IDialogService> Dialog, Dictionary<(string Section, string Key), string> StateStore)
            CreateViewModel(string? initialHistoryJson = null, bool showFavoritesOnly = false)
        {
            var defs = new List<Gs1AiDefinition>
            {
                new Gs1AiDefinition
                {
                    Ai = "01",
                    Title = "GTIN",
                    MinLength = 14,
                    MaxLength = 14,
                    IsVariableLength = false,
                    DataType = "N",
                    Specification = "N14,csum"
                }
            };

            var repo = new Mock<IGs1Repository>();
            repo.Setup(r => r.GetAiDefinitionsAsync()).ReturnsAsync(defs);

            var parser = new Gs1Parser();
            var barcodeService = new Mock<IGs1BarcodeService>();
            var dialog = new Mock<IDialogService>();
            var logger = new Mock<ILoggerService>();
            var clipboard = new Mock<IClipboardService>();

            var stateStore = new Dictionary<(string Section, string Key), string>();
            if (!string.IsNullOrEmpty(initialHistoryJson))
            {
                stateStore[(AppSettings.Sections.Gs1, "HISTORY")] = initialHistoryJson;
            }
            if (showFavoritesOnly)
            {
                stateStore[(AppSettings.Sections.Gs1, "HISTORY_SHOW_FAVORITES_ONLY")] = "True";
            }

            var state = new Mock<IStateService>();
            state.Setup(s => s.GetValue(It.IsAny<string>(), It.IsAny<string>()))
                 .Returns((string sec, string key) => stateStore.TryGetValue((sec, key), out var val) ? val : null);
            state.Setup(s => s.SetValue(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>()))
                 .Callback((string sec, string key, string val) => stateStore[(sec, key)] = val);

            var settings = new Mock<ISettingsRepository>();
            settings.Setup(s => s.GetValue(AppSettings.Sections.Gs1, "SAVE_HISTORY_ON_PARSE")).Returns("True");

            var vm = new Gs1ToolkitViewModel(
                repo.Object,
                parser,
                barcodeService.Object,
                dialog.Object,
                logger.Object,
                clipboard.Object,
                state.Object,
                settings.Object);

            return (vm, dialog, stateStore);
        }

        [Fact]
        public void Gs1HistoryItem_BackwardCompatibleSerialization_AndDisplayTitle()
        {
            const string legacyJson = """
            [
              {
                "RawValue": "(01)00012345678905",
                "FormattedValue": "(01)00012345678905",
                "DetectedType": "GTIN-14",
                "Timestamp": "2026-01-01T12:00:00",
                "OriginalAi": ""
              }
            ]
            """;

            var items = JsonSerializer.Deserialize<List<Gs1HistoryItem>>(legacyJson);
            Assert.NotNull(items);
            var legacy = Assert.Single(items!);
            Assert.Null(legacy.Name);
            Assert.False(legacy.IsFavorite);
            Assert.False(legacy.HasCustomName);
            Assert.Equal("GTIN-14", legacy.DisplayTitle);

            legacy.Name = "  Milk Carton  ";
            legacy.IsFavorite = true;
            legacy.IsEditingName = true;
            legacy.EditNameText = "Unsaved Draft";

            Assert.True(legacy.HasCustomName);
            Assert.Equal("Milk Carton", legacy.DisplayTitle);

            string roundTripJson = JsonSerializer.Serialize(legacy);
            Assert.DoesNotContain(nameof(Gs1HistoryItem.IsEditingName), roundTripJson);
            Assert.DoesNotContain(nameof(Gs1HistoryItem.EditNameText), roundTripJson);
            Assert.Contains("\"IsFavorite\":true", roundTripJson);

            var roundTripped = JsonSerializer.Deserialize<Gs1HistoryItem>(roundTripJson);
            Assert.NotNull(roundTripped);
            Assert.True(roundTripped!.IsFavorite);
            Assert.Equal("  Milk Carton  ", roundTripped.Name);
            Assert.Equal("Milk Carton", roundTripped.DisplayTitle);
        }

        [Fact]
        public async Task ToggleFavorite_And_ShowFavoritesOnly_SortAndFilterCorrectly()
        {
            var initial = new List<Gs1HistoryItem>
            {
                new() { RawValue = "old-fav-candidate", FormattedValue = "old", DetectedType = "GTIN-14", Timestamp = new DateTime(2026, 1, 1) },
                new() { RawValue = "newest-plain", FormattedValue = "new", DetectedType = "GTIN-14", Timestamp = new DateTime(2026, 1, 3) },
                new() { RawValue = "mid-plain", FormattedValue = "mid", DetectedType = "GTIN-14", Timestamp = new DateTime(2026, 1, 2) }
            };

            var (vm, _, _) = CreateViewModel(JsonSerializer.Serialize(initial));
            await Task.Yield();

            Assert.Equal(new[] { "newest-plain", "mid-plain", "old-fav-candidate" }, vm.FilteredHistory.Select(h => h.RawValue));

            var candidate = vm.History.Single(h => h.RawValue == "old-fav-candidate");
            vm.ToggleFavoriteCommand.Execute(candidate);

            Assert.True(candidate.IsFavorite);
            Assert.Equal(new[] { "old-fav-candidate", "newest-plain", "mid-plain" }, vm.History.Select(h => h.RawValue));
            Assert.Equal(new[] { "old-fav-candidate", "newest-plain", "mid-plain" }, vm.FilteredHistory.Select(h => h.RawValue));

            vm.ShowFavoritesOnly = true;
            var favOnly = Assert.Single(vm.FilteredHistory);
            Assert.Equal("old-fav-candidate", favOnly.RawValue);
            Assert.False(vm.IsFilteredHistoryEmpty);

            vm.ToggleFavoriteCommand.Execute(candidate);
            Assert.Empty(vm.FilteredHistory);
            Assert.True(vm.IsFilteredHistoryEmpty);
        }

        [Fact]
        public async Task InlineRename_BeginCommitCancel_AndClearToEmptyBehaveCorrectly()
        {
            var initial = new List<Gs1HistoryItem>
            {
                new() { RawValue = "item-1", FormattedValue = "1", DetectedType = "GTIN-14", Timestamp = new DateTime(2026, 1, 2) },
                new() { RawValue = "item-2", FormattedValue = "2", DetectedType = "SSCC-18", Timestamp = new DateTime(2026, 1, 1) }
            };

            var (vm, _, _) = CreateViewModel(JsonSerializer.Serialize(initial));
            await Task.Yield();

            var first = vm.History[0];
            var second = vm.History[1];

            vm.BeginRenameHistoryItemCommand.Execute(first);
            Assert.True(first.IsEditingName);

            vm.BeginRenameHistoryItemCommand.Execute(second);
            Assert.False(first.IsEditingName);
            Assert.True(second.IsEditingName);

            second.EditNameText = "  Promo Coupon  ";
            vm.CommitRenameHistoryItemCommand.Execute(second);
            Assert.False(second.IsEditingName);
            Assert.Equal("Promo Coupon", second.Name);
            Assert.Equal("Promo Coupon", second.DisplayTitle);

            vm.BeginRenameHistoryItemCommand.Execute(second);
            second.EditNameText = "Should Cancel";
            vm.CancelRenameHistoryItemCommand.Execute(second);
            Assert.False(second.IsEditingName);
            Assert.Equal("Promo Coupon", second.Name);

            vm.BeginRenameHistoryItemCommand.Execute(second);
            second.EditNameText = "   ";
            vm.CommitRenameHistoryItemCommand.Execute(second);
            Assert.Null(second.Name);
            Assert.False(second.HasCustomName);
            Assert.Equal("SSCC-18", second.DisplayTitle);
        }

        [Fact]
        public async Task AddToHistory_PreservesNameAndFavorite_AndProtectsFavoritesFromCap()
        {
            var seed = new List<Gs1HistoryItem>
            {
                new()
                {
                    RawValue = "(01)00012345678905",
                    FormattedValue = "(01)00012345678905",
                    DetectedType = "GTIN-14",
                    Timestamp = new DateTime(2026, 1, 1),
                    Name = "Pinned GTIN",
                    IsFavorite = true
                }
            };
            for (int i = 0; i < 50; i++)
            {
                seed.Add(new Gs1HistoryItem
                {
                    RawValue = $"(01){i:D14}",
                    FormattedValue = $"(01){i:D14}",
                    DetectedType = "GTIN-14",
                    Timestamp = new DateTime(2026, 1, 1).AddMinutes(i + 1)
                });
            }

            var (vm, _, _) = CreateViewModel(JsonSerializer.Serialize(seed));
            await Task.Yield();

            // Re-parsing an existing favorited/named barcode preserves metadata
            vm.RawBarcode = "(01)00012345678905";
            var updatedFav = Assert.Single(vm.History, h => h.RawValue == "(01)00012345678905");
            Assert.True(updatedFav.IsFavorite);
            Assert.Equal("Pinned GTIN", updatedFav.Name);

            // Adding another new barcode evicts oldest non-favorite, never the favorite
            vm.RawBarcode = "(01)00012345678912";
            Assert.Equal(51, vm.History.Count);
            Assert.Equal(1, vm.History.Count(h => h.IsFavorite));
            Assert.Equal(50, vm.History.Count(h => !h.IsFavorite));
            Assert.Contains(vm.History, h => h.RawValue == "(01)00012345678905" && h.IsFavorite);
        }

        [Fact]
        public async Task ClearHistory_HandlesNoFavoritesAndYesNoCancelPrompt()
        {
            // 1. No favorites -> clears immediately without prompting
            var noFavItems = new List<Gs1HistoryItem>
            {
                new() { RawValue = "a", DetectedType = "GTIN-14", Timestamp = DateTime.UtcNow }
            };
            var (vmNoFav, dialogNoFav, _) = CreateViewModel(JsonSerializer.Serialize(noFavItems));
            await Task.Yield();

            vmNoFav.ClearHistoryCommand.Execute(null);
            Assert.Empty(vmNoFav.History);
            Assert.Empty(vmNoFav.FilteredHistory);
            dialogNoFav.Verify(d => d.ShowYesNoCancel(It.IsAny<string>(), It.IsAny<string>()), Times.Never);

            // 2. With favorites + Cancel (null) -> keeps everything
            var mixedItems = new List<Gs1HistoryItem>
            {
                new() { RawValue = "fav", DetectedType = "GTIN-14", IsFavorite = true, Timestamp = DateTime.UtcNow },
                new() { RawValue = "plain", DetectedType = "GTIN-14", IsFavorite = false, Timestamp = DateTime.UtcNow }
            };
            var (vmMixed, dialogMixed, _) = CreateViewModel(JsonSerializer.Serialize(mixedItems));
            await Task.Yield();

            dialogMixed.Setup(d => d.ShowYesNoCancel(It.IsAny<string>(), It.IsAny<string>())).Returns((bool?)null);
            vmMixed.ClearHistoryCommand.Execute(null);
            Assert.Equal(2, vmMixed.History.Count);

            // 3. With favorites + Yes (true) -> keeps favorites only
            dialogMixed.Setup(d => d.ShowYesNoCancel(It.IsAny<string>(), It.IsAny<string>())).Returns(true);
            vmMixed.ClearHistoryCommand.Execute(null);
            var remaining = Assert.Single(vmMixed.History);
            Assert.Equal("fav", remaining.RawValue);

            // 4. With favorites + No (false) -> clears all including favorites
            dialogMixed.Setup(d => d.ShowYesNoCancel(It.IsAny<string>(), It.IsAny<string>())).Returns(false);
            vmMixed.ClearHistoryCommand.Execute(null);
            Assert.Empty(vmMixed.History);
            Assert.Empty(vmMixed.FilteredHistory);
        }
    }
}

