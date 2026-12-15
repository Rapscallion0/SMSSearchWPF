using System.Collections.Generic;
using System.ComponentModel;
using System.Data;
using System.Threading;
using System.Threading.Tasks;
using Moq;
using SMS_Search.Data;
using SMS_Search.Models;
using SMS_Search.Services;
using SMS_Search.Utils;
using SMS_Search.ViewModels;
using SMS_Search.Views;
using Xunit;

namespace SMSSearch.Tests
{
    public class ResultsViewModelTests
    {
        [Fact]
        public async Task ExecuteSearchAsync_LoadsCountAndSetsStatusText()
        {
            var repoMock = new Mock<IDataRepository>();
            repoMock
                .Setup(r => r.GetQuerySchemaAsync(
                    It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string?>(), It.IsAny<string?>(),
                    It.IsAny<string>(), It.IsAny<object?>(), It.IsAny<CancellationToken>()))
                .ReturnsAsync(new DataTable());
            repoMock
                .Setup(r => r.GetQueryCountAsync(
                    It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string?>(), It.IsAny<string?>(),
                    It.IsAny<string>(), It.IsAny<object?>(), It.IsAny<string?>(), It.IsAny<CancellationToken>()))
                .ReturnsAsync(42);

            var gridContext = new VirtualGridContext(repoMock.Object);
            var logger = new Mock<ILoggerService>();
            var dialog = new Mock<IDialogService>();
            var config = new Mock<IConfigService>();
            var clipboard = new Mock<IClipboardService>();
            var connSettings = new Mock<IConnectionSettingsService>();
            connSettings.Setup(c => c.GetConnectionSettings()).Returns(new ConnectionSettingsInfo("srv", "db", "", null, true));
            var dictMock = new Mock<IFieldDictionaryService>();
            dictMock.Setup(d => d.GetStatus()).Returns(new DictionaryStatus());

            using var vm = new ResultsViewModel(gridContext, logger.Object, dialog.Object, config.Object, clipboard.Object, connSettings.Object, repoMock.Object, dictMock.Object);
            vm.ColumnOrder.AddRange(new[] { "Description", "Field" });

            await vm.ExecuteSearchAsync(new SearchCriteria
            {
                Mode = SearchMode.Field,
                Type = SearchType.Number,
                Value = "1032"
            });

            Assert.Empty(vm.ColumnOrder);

            Assert.Equal(42, vm.TotalRecords);
            Assert.StartsWith("Found 42 records (", vm.StatusText);
            Assert.True(vm.StatusText.EndsWith("ms)") || vm.StatusText.EndsWith("s)"));
        }

        [Fact]
        public void Dispose_CanBeCalledSafelyMultipleTimes()
        {
            var repoMock = new Mock<IDataRepository>();
            var gridContext = new VirtualGridContext(repoMock.Object);
            var dictMock = new Mock<IFieldDictionaryService>();
            dictMock.Setup(d => d.GetStatus()).Returns(new DictionaryStatus());
            var vm = new ResultsViewModel(
                gridContext,
                new Mock<ILoggerService>().Object,
                new Mock<IDialogService>().Object,
                new Mock<IConfigService>().Object,
                new Mock<IClipboardService>().Object,
                new Mock<IConnectionSettingsService>().Object,
                repoMock.Object,
                dictMock.Object);

            vm.Dispose();
            vm.Dispose();
        }

        [Fact]
        public async Task ExecuteSearchAsync_DbOnlyModeWithoutConnection_ShowsWarning()
        {
            var repoMock = new Mock<IDataRepository>();
            var gridContext = new VirtualGridContext(repoMock.Object);
            var dialog = new Mock<IDialogService>();
            var connSettings = new Mock<IConnectionSettingsService>();
            connSettings.Setup(c => c.GetConnectionSettings()).Returns(new ConnectionSettingsInfo("", "", "", null, true));
            var dictMock = new Mock<IFieldDictionaryService>();
            dictMock.Setup(d => d.GetStatus()).Returns(new DictionaryStatus());

            using var vm = new ResultsViewModel(
                gridContext,
                new Mock<ILoggerService>().Object,
                dialog.Object,
                new Mock<IConfigService>().Object,
                new Mock<IClipboardService>().Object,
                connSettings.Object,
                repoMock.Object,
                dictMock.Object);

            await vm.ExecuteSearchAsync(new SearchCriteria
            {
                Mode = SearchMode.Function,
                Value = "100"
            });

            Assert.Equal("Connection required", vm.StatusText);
            dialog.Verify(d => d.ShowWarning(It.IsAny<string>(), "Connection Required"), Times.Once);
        }

        [Fact]
        public async Task SortAsync_AndApplyFilterAsync_KeepSortColumnAndSortDirectionInSync()
        {
            var schema = new DataTable();
            schema.Columns.Add("Field", typeof(string));
            schema.Columns.Add("Description", typeof(string));

            var repoMock = new Mock<IDataRepository>();
            repoMock
                .Setup(r => r.GetQuerySchemaAsync(
                    It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string?>(), It.IsAny<string?>(),
                    It.IsAny<string>(), It.IsAny<object?>(), It.IsAny<CancellationToken>()))
                .ReturnsAsync(schema);
            repoMock
                .Setup(r => r.GetQueryCountAsync(
                    It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string?>(), It.IsAny<string?>(),
                    It.IsAny<string>(), It.IsAny<object?>(), It.IsAny<string?>(), It.IsAny<CancellationToken>()))
                .ReturnsAsync(10);

            var gridContext = new VirtualGridContext(repoMock.Object);
            var connSettings = new Mock<IConnectionSettingsService>();
            connSettings.Setup(c => c.GetConnectionSettings()).Returns(new ConnectionSettingsInfo("srv", "db", "", null, true));
            var dictMock = new Mock<IFieldDictionaryService>();
            dictMock.Setup(d => d.GetStatus()).Returns(new DictionaryStatus());

            using var vm = new ResultsViewModel(
                gridContext,
                new Mock<ILoggerService>().Object,
                new Mock<IDialogService>().Object,
                new Mock<IConfigService>().Object,
                new Mock<IClipboardService>().Object,
                connSettings.Object,
                repoMock.Object,
                dictMock.Object);

            await vm.ExecuteSearchAsync(new SearchCriteria
            {
                Mode = SearchMode.Field,
                Type = SearchType.Number,
                Value = "1032"
            });

            Assert.Null(vm.SortColumn);
            Assert.Null(vm.SortDirection);

            await vm.SortAsync("Field");
            Assert.Equal("Field", vm.SortColumn);
            Assert.Equal(ListSortDirection.Ascending, vm.SortDirection);

            await vm.SortAsync("Field");
            Assert.Equal("Field", vm.SortColumn);
            Assert.Equal(ListSortDirection.Descending, vm.SortDirection);

            await vm.ApplyFilterAsync("test");
            Assert.Equal("Field", vm.SortColumn);
            Assert.Equal(ListSortDirection.Descending, vm.SortDirection);

            await vm.SortAsync("Description");
            Assert.Equal("Description", vm.SortColumn);
            Assert.Equal(ListSortDirection.Ascending, vm.SortDirection);
        }

        [Fact]
        public void CopyInspectorValueCommand_EmptyValue_DoesNotCopyAndShowsInfoToast()
        {
            var repoMock = new Mock<IDataRepository>();
            var gridContext = new VirtualGridContext(repoMock.Object);
            var clipboard = new Mock<IClipboardService>();
            var dialog = new Mock<IDialogService>();
            var dictMock = new Mock<IFieldDictionaryService>();
            dictMock.Setup(d => d.GetStatus()).Returns(new DictionaryStatus());

            using var vm = new ResultsViewModel(
                gridContext,
                new Mock<ILoggerService>().Object,
                dialog.Object,
                new Mock<IConfigService>().Object,
                clipboard.Object,
                new Mock<IConnectionSettingsService>().Object,
                repoMock.Object,
                dictMock.Object);

            var emptyField = new RowInspectorField("1", "F100", "Empty Field", "");
            vm.CopyInspectorValueCommand.Execute(emptyField);

            clipboard.Verify(c => c.SetText(It.IsAny<string>()), Times.Never);
            dialog.Verify(d => d.ShowToast("No value to copy for F100", "Inspector", ToastType.Info), Times.Once);
        }

        [Fact]
        public void CopyInspectorMultiRowCommands_CopyOrderedContentAndHandleEmptyValues()
        {
            var repoMock = new Mock<IDataRepository>();
            var gridContext = new VirtualGridContext(repoMock.Object);
            var clipboard = new Mock<IClipboardService>();
            var dialog = new Mock<IDialogService>();
            var dictMock = new Mock<IFieldDictionaryService>();
            dictMock.Setup(d => d.GetStatus()).Returns(new DictionaryStatus());

            using var vm = new ResultsViewModel(
                gridContext,
                new Mock<ILoggerService>().Object,
                dialog.Object,
                new Mock<IConfigService>().Object,
                clipboard.Object,
                new Mock<IConnectionSettingsService>().Object,
                repoMock.Object,
                dictMock.Object);

            var f1 = new RowInspectorField("1", "F01", "Item Code", "12345");
            var f2 = new RowInspectorField("2", "F02", "Notes", "");
            var f3 = new RowInspectorField("3", "F03", "Price", "9.99");
            vm.InspectorFields.Add(f1);
            vm.InspectorFields.Add(f2);
            vm.InspectorFields.Add(f3);

            // Pass out of order to verify InspectorFields ordering is preserved
            var selected = new List<RowInspectorField> { f3, f1, f2 };

            vm.CopyInspectorValuesCommand.Execute(selected);
            clipboard.Verify(c => c.SetText($"12345{System.Environment.NewLine}9.99"), Times.Once);
            dialog.Verify(d => d.ShowToast("Copied 2 values", "Inspector", ToastType.Success), Times.Once);

            vm.CopyInspectorColumnsCommand.Execute(selected);
            clipboard.Verify(c => c.SetText($"F01{System.Environment.NewLine}F02{System.Environment.NewLine}F03"), Times.Once);

            vm.CopyInspectorDescriptionsCommand.Execute(selected);
            clipboard.Verify(c => c.SetText($"Item Code{System.Environment.NewLine}Notes{System.Environment.NewLine}Price"), Times.Once);

            vm.CopyInspectorRowsCommand.Execute(selected);
            clipboard.Verify(c => c.SetText($"F01\tItem Code\t12345{System.Environment.NewLine}F02\tNotes\t{System.Environment.NewLine}F03\tPrice\t9.99"), Times.Once);
            dialog.Verify(d => d.ShowToast("Copied 3 rows", "Inspector", ToastType.Success), Times.Once);

            // Empty values only
            clipboard.Invocations.Clear();
            vm.CopyInspectorValuesCommand.Execute(new List<RowInspectorField> { f2 });
            clipboard.Verify(c => c.SetText(It.IsAny<string>()), Times.Never);
            dialog.Verify(d => d.ShowToast("No values to copy", "Inspector", ToastType.Info), Times.Once);
        }

        [Fact]
        public void SelectedDictionarySource_SwitchToCsvWhenMissing_CancelRevertsToPreviousMode()
        {
            var repoMock = new Mock<IDataRepository>();
            var gridContext = new VirtualGridContext(repoMock.Object);
            var dialog = new Mock<IDialogService>();
            var config = new Mock<IConfigService>();
            var dictMock = new Mock<IFieldDictionaryService>();

            dictMock.Setup(d => d.GetSourceMode()).Returns(DictionarySourceMode.Auto);
            dictMock.Setup(d => d.GetStatus()).Returns(new DictionaryStatus
            {
                IsCsvActive = false,
                IsCsvAvailable = false
            });

            // Case 1: User declines confirmation prompt
            dialog.Setup(d => d.ShowConfirmation(It.IsAny<string>(), It.IsAny<string>())).Returns(false);

            using var vm = new ResultsViewModel(
                gridContext,
                new Mock<ILoggerService>().Object,
                dialog.Object,
                config.Object,
                new Mock<IClipboardService>().Object,
                new Mock<IConnectionSettingsService>().Object,
                repoMock.Object,
                dictMock.Object);

            Assert.Equal(DictionarySourceMode.Auto, vm.SelectedDictionarySource);

            vm.SelectedDictionarySource = DictionarySourceMode.Csv;

            Assert.Equal(DictionarySourceMode.Auto, vm.SelectedDictionarySource);
            dictMock.Verify(d => d.SetSourceMode(DictionarySourceMode.Csv), Times.Never);
            dialog.Verify(d => d.OpenFileDialog(It.IsAny<string>()), Times.Never);

            // Case 2: User confirms prompt, then cancels file dialog
            dialog.Setup(d => d.ShowConfirmation(It.IsAny<string>(), It.IsAny<string>())).Returns(true);
            dialog.Setup(d => d.OpenFileDialog(It.IsAny<string>())).Returns((string?)null);

            vm.SelectedDictionarySource = DictionarySourceMode.Csv;

            Assert.Equal(DictionarySourceMode.Auto, vm.SelectedDictionarySource);
            dictMock.Verify(d => d.SetSourceMode(DictionarySourceMode.Csv), Times.Never);
        }

        [Fact]
        public void SelectedDictionarySource_SwitchToCsvWhenMissing_ConfirmAndPickFileSavesPathAndLoadsCsv()
        {
            var repoMock = new Mock<IDataRepository>();
            var gridContext = new VirtualGridContext(repoMock.Object);
            var dialog = new Mock<IDialogService>();
            var config = new Mock<IConfigService>();
            var dictMock = new Mock<IFieldDictionaryService>();

            var currentMode = DictionarySourceMode.Auto;
            bool csvLoaded = false;

            dictMock.Setup(d => d.GetSourceMode()).Returns(() => currentMode);
            dictMock.Setup(d => d.SetSourceMode(It.IsAny<DictionarySourceMode>()))
                .Callback<DictionarySourceMode>(m => currentMode = m);
            dictMock.Setup(d => d.GetStatus()).Returns(() => csvLoaded
                ? new DictionaryStatus
                {
                    IsCsvActive = true,
                    IsCsvAvailable = true,
                    ResolvedFieldsCsvPath = @"C:\Dict\Fields.csv",
                    FieldCount = 123
                }
                : new DictionaryStatus
                {
                    IsCsvActive = currentMode == DictionarySourceMode.Csv,
                    IsCsvAvailable = false,
                    ErrorMessage = currentMode == DictionarySourceMode.Csv ? "Fields.csv not found." : null
                });
            dictMock.Setup(d => d.InvalidateCache()).Callback(() => csvLoaded = true);

            dialog.Setup(d => d.ShowConfirmation(It.IsAny<string>(), It.IsAny<string>())).Returns(true);
            dialog.Setup(d => d.OpenFileDialog(It.IsAny<string>())).Returns(@"C:\Dict\Fields.csv");

            using var vm = new ResultsViewModel(
                gridContext,
                new Mock<ILoggerService>().Object,
                dialog.Object,
                config.Object,
                new Mock<IClipboardService>().Object,
                new Mock<IConnectionSettingsService>().Object,
                repoMock.Object,
                dictMock.Object);

            vm.SelectedDictionarySource = DictionarySourceMode.Csv;

            Assert.Equal(DictionarySourceMode.Csv, vm.SelectedDictionarySource);
            Assert.True(vm.IsDictionaryCsvActive);
            Assert.False(vm.HasDictionaryError);
            config.Verify(c => c.SetValue(AppSettings.Sections.Connection, AppSettings.Keys.DictionaryPath, @"C:\Dict\Fields.csv"), Times.Once);
            config.Verify(c => c.Save(), Times.Once);
            dictMock.Verify(d => d.SetSourceMode(DictionarySourceMode.Csv), Times.Once);
            dictMock.Verify(d => d.InvalidateCache(), Times.Once);
            dialog.Verify(d => d.ShowToast("Loaded Fields.csv (123 fields)", "Field Dictionary", ToastType.Success), Times.Once);
        }

        [Fact]
        public void BrowseDictionaryCsvCommand_WhenCsvMissing_RecoversAndClearsError()
        {
            var repoMock = new Mock<IDataRepository>();
            var gridContext = new VirtualGridContext(repoMock.Object);
            var dialog = new Mock<IDialogService>();
            var config = new Mock<IConfigService>();
            var dictMock = new Mock<IFieldDictionaryService>();

            bool csvLoaded = false;
            dictMock.Setup(d => d.GetSourceMode()).Returns(DictionarySourceMode.Csv);
            dictMock.Setup(d => d.GetStatus()).Returns(() => csvLoaded
                ? new DictionaryStatus
                {
                    IsCsvActive = true,
                    IsCsvAvailable = true,
                    ResolvedFieldsCsvPath = @"C:\Dict\Fields.csv",
                    FieldCount = 50
                }
                : new DictionaryStatus
                {
                    IsCsvActive = true,
                    IsCsvAvailable = false,
                    ErrorMessage = "Fields.csv not found."
                });
            dictMock.Setup(d => d.InvalidateCache()).Callback(() => csvLoaded = true);

            dialog.Setup(d => d.OpenFileDialog(It.IsAny<string>())).Returns(@"C:\Dict\Fields.csv");

            using var vm = new ResultsViewModel(
                gridContext,
                new Mock<ILoggerService>().Object,
                dialog.Object,
                config.Object,
                new Mock<IClipboardService>().Object,
                new Mock<IConnectionSettingsService>().Object,
                repoMock.Object,
                dictMock.Object);

            Assert.True(vm.HasDictionaryError);
            Assert.False(vm.IsDictionaryCsvActive);

            vm.BrowseDictionaryCsvCommand.Execute(null);

            Assert.False(vm.HasDictionaryError);
            Assert.True(vm.IsDictionaryCsvActive);
            config.Verify(c => c.SetValue(AppSettings.Sections.Connection, AppSettings.Keys.DictionaryPath, @"C:\Dict\Fields.csv"), Times.Once);
            config.Verify(c => c.Save(), Times.Once);
        }

        [Fact]
        public void ReloadDictionaryCommand_InvalidatesCacheAndSyncsStatus()
        {
            var repoMock = new Mock<IDataRepository>();
            var gridContext = new VirtualGridContext(repoMock.Object);
            var dialog = new Mock<IDialogService>();
            var dictMock = new Mock<IFieldDictionaryService>();
            dictMock.Setup(d => d.GetSourceMode()).Returns(DictionarySourceMode.Auto);
            dictMock.Setup(d => d.GetStatus()).Returns(new DictionaryStatus
            {
                IsCsvActive = true,
                IsCsvAvailable = true,
                ResolvedFieldsCsvPath = @"C:\App\Fields.csv",
                IsAutoDetected = true,
                FieldCount = 10
            });

            using var vm = new ResultsViewModel(
                gridContext,
                new Mock<ILoggerService>().Object,
                dialog.Object,
                new Mock<IConfigService>().Object,
                new Mock<IClipboardService>().Object,
                new Mock<IConnectionSettingsService>().Object,
                repoMock.Object,
                dictMock.Object);

            vm.ReloadDictionaryCommand.Execute(null);

            dictMock.Verify(d => d.InvalidateCache(), Times.Once);
            Assert.StartsWith("Auto → ", vm.DictionaryStatusTooltip);
            dialog.Verify(d => d.ShowToast("Field dictionary reloaded.", "Field Dictionary", ToastType.Info), Times.Once);
        }

        [Fact]
        public async Task ExecuteSearchAsync_CustomSqlWithinCap_MaterializesLocallyWithoutCountOrPagingCalls()
        {
            var data = new DataTable();
            var col = new DataColumn("CustomerID", typeof(string));
            col.ExtendedProperties["SqlType"] = "varchar";
            data.Columns.Add(col);
            data.Rows.Add("020000");
            data.Rows.Add("020016");

            var schema = data.Clone();

            var repoMock = new Mock<IDataRepository>();
            repoMock
                .Setup(r => r.ExecuteQueryBoundedAsync(
                    It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string?>(), It.IsAny<string?>(),
                    It.IsAny<string>(), It.IsAny<object?>(), 100_000, It.IsAny<CancellationToken>()))
                .ReturnsAsync(new BoundedQueryResult(data, schema, ExceededRowCap: false));

            var gridContext = new VirtualGridContext(repoMock.Object);
            var connSettings = new Mock<IConnectionSettingsService>();
            connSettings.Setup(c => c.GetConnectionSettings()).Returns(new ConnectionSettingsInfo("srv", "db", "", null, true));
            var dictMock = new Mock<IFieldDictionaryService>();
            dictMock.Setup(d => d.GetStatus()).Returns(new DictionaryStatus());

            using var vm = new ResultsViewModel(
                gridContext,
                new Mock<ILoggerService>().Object,
                new Mock<IDialogService>().Object,
                new Mock<IConfigService>().Object,
                new Mock<IClipboardService>().Object,
                connSettings.Object,
                repoMock.Object,
                dictMock.Object);

            await vm.ExecuteSearchAsync(new SearchCriteria
            {
                Mode = SearchMode.Field,
                Type = SearchType.CustomSql,
                Value = "SELECT F1148 AS CustomerID FROM CLT_TAB ORDER BY F1148"
            });

            Assert.Equal(2, vm.TotalRecords);
            Assert.Equal("020000", gridContext.GetValue(0, 0));
            Assert.Equal("020016", gridContext.GetValue(1, 0));

            repoMock.Verify(r => r.GetQueryCountAsync(
                It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string?>(), It.IsAny<string?>(),
                It.IsAny<string>(), It.IsAny<object?>(), It.IsAny<string?>(), It.IsAny<CancellationToken>()),
                Times.Never);
            repoMock.Verify(r => r.GetQuerySchemaAsync(
                It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string?>(), It.IsAny<string?>(),
                It.IsAny<string>(), It.IsAny<object?>(), It.IsAny<CancellationToken>()),
                Times.Never);
        }

        [Fact]
        public async Task ExecuteSearchAsync_CustomSqlExceedingCap_FallsBackToServerSidePaging()
        {
            var schema = new DataTable();
            var col = new DataColumn("CustomerID", typeof(string));
            col.ExtendedProperties["SqlType"] = "varchar";
            schema.Columns.Add(col);

            var repoMock = new Mock<IDataRepository>();
            repoMock
                .Setup(r => r.ExecuteQueryBoundedAsync(
                    It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string?>(), It.IsAny<string?>(),
                    It.IsAny<string>(), It.IsAny<object?>(), 100_000, It.IsAny<CancellationToken>()))
                .ReturnsAsync(new BoundedQueryResult(new DataTable(), schema, ExceededRowCap: true));
            repoMock
                .Setup(r => r.GetQueryCountAsync(
                    It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string?>(), It.IsAny<string?>(),
                    It.IsAny<string>(), It.IsAny<object?>(), It.IsAny<string?>(), It.IsAny<CancellationToken>()))
                .ReturnsAsync(150_000);

            var gridContext = new VirtualGridContext(repoMock.Object);
            var connSettings = new Mock<IConnectionSettingsService>();
            connSettings.Setup(c => c.GetConnectionSettings()).Returns(new ConnectionSettingsInfo("srv", "db", "", null, true));
            var dictMock = new Mock<IFieldDictionaryService>();
            dictMock.Setup(d => d.GetStatus()).Returns(new DictionaryStatus());

            using var vm = new ResultsViewModel(
                gridContext,
                new Mock<ILoggerService>().Object,
                new Mock<IDialogService>().Object,
                new Mock<IConfigService>().Object,
                new Mock<IClipboardService>().Object,
                connSettings.Object,
                repoMock.Object,
                dictMock.Object);

            await vm.ExecuteSearchAsync(new SearchCriteria
            {
                Mode = SearchMode.Field,
                Type = SearchType.CustomSql,
                Value = "SELECT F1148 AS CustomerID FROM CLT_TAB"
            });

            Assert.Equal(150_000, vm.TotalRecords);
            repoMock.Verify(r => r.GetQueryCountAsync(
                It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string?>(), It.IsAny<string?>(),
                It.IsAny<string>(), It.IsAny<object?>(), It.IsAny<string?>(), It.IsAny<CancellationToken>()),
                Times.Once);
            repoMock.Verify(r => r.GetQuerySchemaAsync(
                It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string?>(), It.IsAny<string?>(),
                It.IsAny<string>(), It.IsAny<object?>(), It.IsAny<CancellationToken>()),
                Times.Never);
        }
    }
}

