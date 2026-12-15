using System;
using System.Collections.Generic;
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
    public class ImportFieldsCsvTests
    {
        [Theory]
        [InlineData("C", "13", "", "VARCHAR(13)")]
        [InlineData("C", "9000", "", "VARCHAR(MAX)")]
        [InlineData("D", "7", "", "DATETIME")]
        [InlineData("F", "1", "", "BIT")]
        [InlineData("I", "4", "", "INT")]
        [InlineData("I", "10", "", "BIGINT")]
        [InlineData("M", "6", "2", "DECIMAL(6,2)")]
        [InlineData("M", "", "", "MONEY")]
        [InlineData("N", "5", "3", "DECIMAL(5,3)")]
        [InlineData("T", "4", "", "VARCHAR(4)")]
        [InlineData("X", "9000", "", "NVARCHAR(MAX)")]
        [InlineData("dtChar", "20", "", "VARCHAR(20)")]
        public void FieldDictionarySqlTypeMapper_MapsDictionaryTypesToSqlTypes(
            string type, string size, string dec, string expectedSqlType)
        {
            var entry = new FieldDictionaryEntry
            {
                Field = "F01",
                Type = type,
                Size = size,
                Dec = dec
            };

            Assert.Equal(expectedSqlType, FieldDictionarySqlTypeMapper.MapToSqlType(entry));
        }

        [Theory]
        [InlineData("C", "dtChar")]
        [InlineData("D", "dtDate")]
        [InlineData("F", "dtFlag")]
        [InlineData("I", "dtInt")]
        [InlineData("M", "dtMoney")]
        [InlineData("N", "dtNum")]
        [InlineData("T", "dtTime")]
        [InlineData("X", "dtXML")]
        public void FieldDictionarySqlTypeMapper_MapsToRbFieldsType(string csvType, string expectedRbType)
        {
            Assert.Equal(expectedRbType, FieldDictionarySqlTypeMapper.MapToRbFieldsType(csvType));
        }

        [Theory]
        [InlineData("dtChar", InferredColumnType.Unknown, "NVARCHAR(MAX)")]
        [InlineData("C", InferredColumnType.String, "NVARCHAR(MAX)")]
        [InlineData("dtMemo", InferredColumnType.Unknown, "NVARCHAR(MAX)")]
        [InlineData("dtDate", InferredColumnType.Unknown, "DATETIME")]
        [InlineData("D", InferredColumnType.Unknown, "DATETIME")]
        [InlineData("dtFlag", InferredColumnType.Unknown, "BIT")]
        [InlineData("dtInt", InferredColumnType.Int, "INT")]
        [InlineData("dtInt", InferredColumnType.BigInt, "BIGINT")]
        [InlineData("dtLongint", InferredColumnType.Int, "INT")]
        [InlineData("dtMoney", InferredColumnType.Unknown, "MONEY")]
        [InlineData("dtNum", InferredColumnType.Unknown, "FLOAT")]
        [InlineData("dtDouble", InferredColumnType.Unknown, "FLOAT")]
        [InlineData("dtFloat", InferredColumnType.Unknown, "FLOAT")]
        [InlineData("dtSingle", InferredColumnType.Unknown, "FLOAT")]
        [InlineData("dtTime", InferredColumnType.Unknown, "VARCHAR(32)")]
        [InlineData("dtXML", InferredColumnType.Unknown, "NVARCHAR(MAX)")]
        [InlineData("", InferredColumnType.Decimal, "DECIMAL(38, 10)")]
        public void FieldDictionarySqlTypeMapper_MapsRbFieldTypeToSqlType(
            string rbFieldType, InferredColumnType fallback, string expectedSqlType)
        {
            Assert.Equal(expectedSqlType, FieldDictionarySqlTypeMapper.MapRbFieldTypeToSqlType(rbFieldType, fallback));
        }

        [Fact]
        public void ImportViewModel_SchemaSourceTransitionsAndCustomFieldsCsvPath_WorkAsExpected()
        {
            var dictMock = new Mock<IFieldDictionaryService>();
            dictMock.Setup(d => d.GetStatus()).Returns(new DictionaryStatus
            {
                IsCsvAvailable = false,
                ResolvedFieldsCsvPath = null
            });

            var vm = CreateViewModel(dictMock: dictMock.Object);

            Assert.Equal("No Fields.csv configured — click Browse to select one", vm.ActiveFieldsCsvDisplay);

            vm.IsFieldsCsvSource = true;
            Assert.True(vm.IsFieldsCsvSource);
            Assert.False(vm.UseTemplateDatabase);
            Assert.False(vm.IsCustomRbSqlSource);

            vm.CustomFieldsCsvPath = @"C:\Temp\Fields.csv";
            Assert.Equal(@"C:\Temp\Fields.csv", vm.ActiveFieldsCsvDisplay);

            vm.IsCustomRbSqlSource = true;
            Assert.True(vm.IsCustomRbSqlSource);
            Assert.False(vm.IsFieldsCsvSource);
            Assert.False(vm.UseTemplateDatabase);

            vm.IsInferSource = true;
            Assert.True(vm.IsInferSource);
            Assert.False(vm.IsFieldsCsvSource);
            Assert.False(vm.IsCustomRbSqlSource);
        }

        [Theory]
        [InlineData("RB_FIELDS.sql", "rb_tables.sql")]
        [InlineData("rb_fields_Load.sql", "rb_tables_Load.sql")]
        [InlineData("RB_FIELDS_LOAD.SQL", "RB_TABLES_LOAD.SQL")]
        public void ImportViewModel_DropFiles_AutoDetectsRbSqlWithoutDuplicatingSelectedFiles(
            string rbFieldsFileName, string rbTablesFileName)
        {
            var vm = CreateViewModel();

            vm.HandleDroppedFilesCommand.Execute(new[]
            {
                $@"C:\exports\{rbFieldsFileName}",
                $@"C:\exports\{rbTablesFileName}",
                @"C:\exports\CL_T_LOAD.sql",
                @"C:\exports\readme.txt"
            });

            Assert.True(vm.IsCustomRbSqlSource);
            Assert.Equal($@"C:\exports\{rbFieldsFileName}", vm.CustomRbFieldsSqlPath);
            Assert.Equal($@"C:\exports\{rbTablesFileName}", vm.CustomRbTablesSqlPath);
            Assert.Single(vm.SelectedFiles);
            Assert.Equal(@"C:\exports\CL_T_LOAD.sql", vm.SelectedFiles[0]);

            vm.RemoveFileCommand.Execute(@"C:\exports\CL_T_LOAD.sql");
            Assert.Empty(vm.SelectedFiles);
        }

        [Fact]
        public void ImportViewModel_BrowseFiles_AutoDetectsLoadSqlFiles()
        {
            var dialogMock = new Mock<IDialogService>();
            dialogMock.SetupSequence(d => d.OpenFileDialog(It.IsAny<string>()))
                .Returns(@"C:\exports\rb_fields_Load.sql")
                .Returns(@"C:\exports\rb_tables_Load.sql")
                .Returns(@"C:\exports\CL_T_LOAD.sql");

            var vm = CreateViewModel(dialog: dialogMock.Object);

            vm.BrowseFilesCommand.Execute(null);
            vm.BrowseFilesCommand.Execute(null);
            vm.BrowseFilesCommand.Execute(null);

            Assert.True(vm.IsCustomRbSqlSource);
            Assert.Equal(@"C:\exports\rb_fields_Load.sql", vm.CustomRbFieldsSqlPath);
            Assert.Equal(@"C:\exports\rb_tables_Load.sql", vm.CustomRbTablesSqlPath);
            Assert.Single(vm.SelectedFiles);
            Assert.Equal(@"C:\exports\CL_T_LOAD.sql", vm.SelectedFiles[0]);
        }

        [Fact]
        public async Task ImportViewModel_CancelWhileBusy_CancelsOperationAndShowsCancelledToast()
        {
            var repoMock = new Mock<IDataRepository>();
            var dialogMock = new Mock<IDialogService>();
            var connMock = new Mock<IConnectionSettingsService>();
            connMock.Setup(c => c.GetConnectionSettings()).Returns(new ConnectionSettingsInfo("localhost", "master", "", null, true));

            var importStarted = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            var releaseRollback = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            repoMock
                .Setup(r => r.PerformImportProcessAsync(
                    It.IsAny<string>(),
                    It.IsAny<string?>(),
                    It.IsAny<string?>(),
                    It.IsAny<string>(),
                    It.IsAny<string?>(),
                    It.IsAny<List<string>>(),
                    It.IsAny<Action<ImportProgressInfo>>(),
                    It.IsAny<Func<string, Task<ExistingTableAction>>>(),
                    It.IsAny<Func<string, List<MissingColumnInfo>, bool, Task<MissingColumnDialogResult>>>(),
                    It.IsAny<bool>(),
                    It.IsAny<FieldsCsvImportOptions?>(),
                    It.IsAny<CustomRbSqlImportOptions?>(),
                    It.IsAny<CancellationToken>()))
                .Returns<string, string?, string?, string, string?, List<string>, Action<ImportProgressInfo>, Func<string, Task<ExistingTableAction>>, Func<string, List<MissingColumnInfo>, bool, Task<MissingColumnDialogResult>>, bool, FieldsCsvImportOptions?, CustomRbSqlImportOptions?, CancellationToken>(
                    async (_, _, _, _, _, _, _, _, _, _, _, _, ct) =>
                    {
                        importStarted.TrySetResult(true);
                        try
                        {
                            await Task.Delay(Timeout.Infinite, ct);
                        }
                        catch (OperationCanceledException)
                        {
                            await releaseRollback.Task;
                            throw;
                        }
                    });

            var vm = CreateViewModel(repo: repoMock.Object, dialog: dialogMock.Object, conn: connMock.Object);
            bool requestCloseFired = false;
            vm.RequestClose += () => requestCloseFired = true;

            vm.TargetDatabaseSuffix = "TEST";
            vm.IsInferSource = true;
            vm.SelectedFiles.Add(@"C:\exports\CL_T_LOAD.sql");

            var importTask = vm.ImportCommand.ExecuteAsync(null);
            await importStarted.Task;

            Assert.True(vm.IsBusy);
            Assert.True(vm.CanCancel);

            vm.CancelCommand.Execute(null);
            Assert.True(vm.IsCancelling);
            Assert.Equal("Cancelling...", vm.CancelButtonText);
            Assert.False(vm.CanCancel);

            releaseRollback.TrySetResult(true);
            await importTask;

            Assert.False(vm.IsBusy);
            Assert.False(vm.IsCancelling);
            Assert.False(requestCloseFired);
            dialogMock.Verify(d => d.ShowToast(
                It.IsAny<string>(),
                "Import Cancelled",
                ToastType.Warning,
                It.IsAny<string?>(),
                It.IsAny<string?>(),
                It.IsAny<System.Windows.Window?>()), Times.Once);
        }

        private static ImportViewModel CreateViewModel(
            IDataRepository? repo = null,
            IDialogService? dialog = null,
            IConnectionSettingsService? conn = null,
            IFieldDictionaryService? dictMock = null)
        {
            return new ImportViewModel(
                repo ?? new Mock<IDataRepository>().Object,
                new Mock<ILoggerService>().Object,
                dialog ?? new Mock<IDialogService>().Object,
                new Mock<IConfigService>().Object,
                conn ?? new Mock<IConnectionSettingsService>().Object,
                dictMock);
        }

        [Fact]
        public async Task ImportViewModel_MissingColumnsPrompt_EnrichesBlankDescriptionsFromFieldsDictionary()
        {
            var repoMock = new Mock<IDataRepository>();
            var dialogMock = new Mock<IDialogService>();
            var loggerMock = new Mock<ILoggerService>();
            var connMock = new Mock<IConnectionSettingsService>();
            var dictMock = new Mock<IFieldDictionaryService>();

            connMock.Setup(c => c.GetConnectionSettings()).Returns(new ConnectionSettingsInfo("localhost", "master", "", null, true));
            loggerMock.Setup(l => l.GetCurrentLogPath()).Returns(@"C:\logs\SMSSearch_log_20261215.json");
            dictMock.Setup(d => d.GetEntries(It.IsAny<string?>())).Returns(new Dictionary<string, FieldDictionaryEntry>(StringComparer.OrdinalIgnoreCase)
            {
                ["F2807"] = new FieldDictionaryEntry { Field = "F2807", DescriptionEn = "Customer mobile opt-in", Type = "C" }
            });

            List<MissingColumnInfo>? capturedCols = null;
            dialogMock
                .Setup(d => d.ShowMissingColumnsPromptAsync("CLT_TAB", It.IsAny<List<MissingColumnInfo>>(), true))
                .Callback<string, List<MissingColumnInfo>, bool>((_, cols, _) => capturedCols = cols)
                .ReturnsAsync(new MissingColumnDialogResult { Action = MissingColumnAction.Continue });

            repoMock
                .Setup(r => r.PerformImportProcessAsync(
                    It.IsAny<string>(),
                    It.IsAny<string?>(),
                    It.IsAny<string?>(),
                    It.IsAny<string>(),
                    It.IsAny<string?>(),
                    It.IsAny<List<string>>(),
                    It.IsAny<Action<ImportProgressInfo>>(),
                    It.IsAny<Func<string, Task<ExistingTableAction>>>(),
                    It.IsAny<Func<string, List<MissingColumnInfo>, bool, Task<MissingColumnDialogResult>>>(),
                    It.IsAny<bool>(),
                    It.IsAny<FieldsCsvImportOptions?>(),
                    It.IsAny<CustomRbSqlImportOptions?>(),
                    It.IsAny<CancellationToken>()))
                .Returns<string, string?, string?, string, string?, List<string>, Action<ImportProgressInfo>, Func<string, Task<ExistingTableAction>>, Func<string, List<MissingColumnInfo>, bool, Task<MissingColumnDialogResult>>, bool, FieldsCsvImportOptions?, CustomRbSqlImportOptions?, CancellationToken>(
                    async (_, _, _, _, _, _, _, _, promptCols, _, _, _, _) =>
                    {
                        var inputCols = new List<MissingColumnInfo>
                        {
                            new MissingColumnInfo { ColumnName = "F2807", Description = "", IsInSource = true, SuggestedDataType = "NVARCHAR(MAX)" },
                            new MissingColumnInfo { ColumnName = "F9999", Description = "Existing RB desc", IsInSource = true, SuggestedDataType = "INT" }
                        };
                        await promptCols("CLT_TAB", inputCols, true);
                    });

            var vm = new ImportViewModel(
                repoMock.Object,
                loggerMock.Object,
                dialogMock.Object,
                new Mock<IConfigService>().Object,
                connMock.Object,
                dictMock.Object);

            vm.TargetDatabaseSuffix = "TEST";
            vm.IsInferSource = true;
            vm.SelectedFiles.Add(@"C:\exports\CL_T_LOAD.sql");

            await vm.ImportCommand.ExecuteAsync(null);

            Assert.NotNull(capturedCols);
            Assert.Equal("Customer mobile opt-in", capturedCols![0].Description);
            Assert.Equal("Existing RB desc", capturedCols[1].Description);

            dialogMock.Verify(d => d.ShowToast(
                "Import completed successfully.",
                "Import",
                ToastType.Success,
                null,
                @"C:\logs\SMSSearch_log_20261215.json",
                null), Times.Once);
        }

        [Fact]
        public void ImportViewModel_OpenLogCommand_ShowsHelpfulNoticeWhenLogMissing()
        {
            var loggerMock = new Mock<ILoggerService>();
            var dialogMock = new Mock<IDialogService>();
            string missingPath = System.IO.Path.Combine(System.IO.Path.GetTempPath(), $"missing_log_{Guid.NewGuid():N}.json");
            loggerMock.Setup(l => l.GetCurrentLogPath()).Returns(missingPath);

            var vm = new ImportViewModel(
                new Mock<IDataRepository>().Object,
                loggerMock.Object,
                dialogMock.Object,
                new Mock<IConfigService>().Object,
                new Mock<IConnectionSettingsService>().Object,
                null);

            vm.OpenLogCommand.Execute(null);

            dialogMock.Verify(d => d.ShowMessage(
                It.Is<string>(s => s.Contains(missingPath)),
                "Open Log"), Times.Once);
        }
    }
}

