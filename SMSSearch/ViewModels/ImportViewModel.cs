using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using SMS_Search.Data;
using SMS_Search.Services;
using SMS_Search.Utils;

namespace SMS_Search.ViewModels
{
    public partial class ImportViewModel : ObservableObject
    {
        private readonly IDataRepository _repository;
        private readonly ILoggerService _logger;
        private readonly IDialogService _dialogService;
        private readonly IConfigService _config;
        private readonly IConnectionSettingsService _connectionSettingsService;
        private readonly IFieldDictionaryService? _fieldDictionaryService;

        public event Action? RequestClose;
        public event Func<string, bool, Task>? ImportCompleted;
        public event Func<Task>? DatabasesChanged;

        public ImportViewModel(
            IDataRepository repository,
            ILoggerService logger,
            IDialogService dialogService,
            IConfigService config,
            IConnectionSettingsService connectionSettingsService,
            IFieldDictionaryService? fieldDictionaryService = null)
        {
            _repository = repository;
            _logger = logger;
            _dialogService = dialogService;
            _config = config;
            _connectionSettingsService = connectionSettingsService;
            _fieldDictionaryService = fieldDictionaryService;

            SelectedFiles = new ObservableCollection<string>();
            Databases = new ObservableCollection<string>();
            TargetDatabases = new ObservableCollection<string>();

            TargetDatabaseSuffix = "";
            SwitchToDatabaseAfterImport = true;
            CanChangeTemplateDatabase = true;
        }

        [ObservableProperty]
        private string _targetDatabaseSuffix;

        partial void OnTargetDatabaseSuffixChanged(string value)
        {
            _ = UpdateTemplateDatabaseStateAsync();
        }

        [ObservableProperty]
        private string? _templateDatabaseName;

        [ObservableProperty]
        [NotifyPropertyChangedFor(nameof(CanSelectTemplateDatabase))]
        private bool _canChangeTemplateDatabase;

        [ObservableProperty]
        [NotifyPropertyChangedFor(nameof(CanSelectTemplateDatabase))]
        private bool _useTemplateDatabase;

        [ObservableProperty]
        [NotifyPropertyChangedFor(nameof(CanSelectTemplateDatabase))]
        [NotifyPropertyChangedFor(nameof(IsTemplateSource))]
        [NotifyPropertyChangedFor(nameof(IsFieldsCsvSource))]
        [NotifyPropertyChangedFor(nameof(IsCustomRbSqlSource))]
        [NotifyPropertyChangedFor(nameof(IsInferSource))]
        private ImportSchemaSource _schemaSource = ImportSchemaSource.TemplateDatabase;

        public bool IsTemplateSource
        {
            get => SchemaSource == ImportSchemaSource.TemplateDatabase;
            set
            {
                if (value)
                {
                    SchemaSource = ImportSchemaSource.TemplateDatabase;
                    UseTemplateDatabase = true;
                }
            }
        }

        public bool IsFieldsCsvSource
        {
            get => SchemaSource == ImportSchemaSource.FieldsCsv;
            set
            {
                if (value)
                {
                    SchemaSource = ImportSchemaSource.FieldsCsv;
                    UseTemplateDatabase = false;
                }
            }
        }

        public bool IsCustomRbSqlSource
        {
            get => SchemaSource == ImportSchemaSource.CustomRbSql;
            set
            {
                if (value)
                {
                    SchemaSource = ImportSchemaSource.CustomRbSql;
                    UseTemplateDatabase = false;
                }
            }
        }

        public bool IsInferSource
        {
            get => SchemaSource == ImportSchemaSource.InferFromSql;
            set
            {
                if (value)
                {
                    SchemaSource = ImportSchemaSource.InferFromSql;
                    UseTemplateDatabase = false;
                }
            }
        }

        partial void OnUseTemplateDatabaseChanged(bool value)
        {
            if (value && SchemaSource != ImportSchemaSource.TemplateDatabase)
            {
                SchemaSource = ImportSchemaSource.TemplateDatabase;
            }
            else if (!value && SchemaSource == ImportSchemaSource.TemplateDatabase)
            {
                SchemaSource = ImportSchemaSource.InferFromSql;
            }
        }

        [ObservableProperty]
        [NotifyPropertyChangedFor(nameof(ActiveFieldsCsvDisplay))]
        private string? _customFieldsCsvPath;

        [ObservableProperty]
        private bool _populateDictionaryTables = true;

        public string ActiveFieldsCsvDisplay
        {
            get
            {
                if (!string.IsNullOrWhiteSpace(CustomFieldsCsvPath))
                {
                    return CustomFieldsCsvPath;
                }

                var status = _fieldDictionaryService?.GetStatus();
                if (status != null && status.IsCsvAvailable && !string.IsNullOrWhiteSpace(status.ResolvedFieldsCsvPath))
                {
                    return status.ResolvedFieldsCsvPath;
                }

                return "No Fields.csv configured — click Browse to select one";
            }
        }

        [RelayCommand]
        private void BrowseFieldsCsv()
        {
            string? path = _dialogService.OpenFileDialog("CSV files (*.csv)|*.csv|All files (*.*)|*.*");
            if (!string.IsNullOrWhiteSpace(path))
            {
                CustomFieldsCsvPath = path;
                IsFieldsCsvSource = true;
            }
        }

        [ObservableProperty]
        [NotifyPropertyChangedFor(nameof(CustomRbFieldsDisplay))]
        [NotifyPropertyChangedFor(nameof(HasCustomRbFieldsPath))]
        private string? _customRbFieldsSqlPath;

        [ObservableProperty]
        [NotifyPropertyChangedFor(nameof(CustomRbTablesDisplay))]
        [NotifyPropertyChangedFor(nameof(HasCustomRbTablesPath))]
        private string? _customRbTablesSqlPath;

        public bool HasCustomRbFieldsPath => !string.IsNullOrWhiteSpace(CustomRbFieldsSqlPath);
        public bool HasCustomRbTablesPath => !string.IsNullOrWhiteSpace(CustomRbTablesSqlPath);

        public string CustomRbFieldsDisplay => HasCustomRbFieldsPath
            ? CustomRbFieldsSqlPath!
            : "Select RB_FIELDS.sql / rb_fields_Load.sql (or drop above)...";

        public string CustomRbTablesDisplay => HasCustomRbTablesPath
            ? CustomRbTablesSqlPath!
            : "Optional — select RB_TABLES.sql / rb_tables_Load.sql...";

        [RelayCommand]
        private void BrowseCustomRbFields()
        {
            if (IsBusy) return;
            string? path = _dialogService.OpenFileDialog("RB_FIELDS SQL (RB_FIELDS*.sql;rb_fields*.sql)|RB_FIELDS.sql;rb_fields_Load.sql|SQL Files (*.sql)|*.sql|All files (*.*)|*.*");
            if (!string.IsNullOrWhiteSpace(path))
            {
                CustomRbFieldsSqlPath = path;
                RemoveMatchingSelectedFile(path);
                if (CanChangeTemplateDatabase) IsCustomRbSqlSource = true;
            }
        }

        [RelayCommand]
        private void ClearCustomRbFields()
        {
            if (IsBusy) return;
            CustomRbFieldsSqlPath = null;
        }

        [RelayCommand]
        private void BrowseCustomRbTables()
        {
            if (IsBusy) return;
            string? path = _dialogService.OpenFileDialog("RB_TABLES SQL (RB_TABLES*.sql;rb_tables*.sql)|RB_TABLES.sql;rb_tables_Load.sql|SQL Files (*.sql)|*.sql|All files (*.*)|*.*");
            if (!string.IsNullOrWhiteSpace(path))
            {
                CustomRbTablesSqlPath = path;
                RemoveMatchingSelectedFile(path);
                if (CanChangeTemplateDatabase) IsCustomRbSqlSource = true;
            }
        }

        [RelayCommand]
        private void ClearCustomRbTables()
        {
            if (IsBusy) return;
            CustomRbTablesSqlPath = null;
        }

        [ObservableProperty]
        private bool _confirmInferredTypes;

        public bool CanSelectTemplateDatabase => UseTemplateDatabase && CanChangeTemplateDatabase;

        [ObservableProperty]
        private bool _switchToDatabaseAfterImport;

        [ObservableProperty]
        [NotifyPropertyChangedFor(nameof(IsNotBusy))]
        [NotifyPropertyChangedFor(nameof(CanCancel))]
        [NotifyPropertyChangedFor(nameof(CancelButtonText))]
        private bool _isBusy;

        public bool IsNotBusy => !IsBusy;

        [ObservableProperty]
        [NotifyPropertyChangedFor(nameof(CanCancel))]
        [NotifyPropertyChangedFor(nameof(CancelButtonText))]
        private bool _isCancelling;

        public bool CanCancel => !IsCancelling;
        public string CancelButtonText => IsCancelling ? "Cancelling..." : "Cancel";

        [ObservableProperty]
        [NotifyPropertyChangedFor(nameof(ProgressPercentageText))]
        private bool _isProgressIndeterminate;

        [ObservableProperty]
        [NotifyPropertyChangedFor(nameof(ProgressPercentageText))]
        private double _progressValue;

        public string ProgressPercentageText => IsProgressIndeterminate
            ? ""
            : $"{Math.Clamp(ProgressValue, 0, 100):0}%";

        [ObservableProperty]
        private string _progressStatusText = "";

        [ObservableProperty]
        private string _progressDetailsText = "";

        private CancellationTokenSource? _importCts;

        public ObservableCollection<string> SelectedFiles { get; }
        public ObservableCollection<string> Databases { get; }
        public ObservableCollection<string> TargetDatabases { get; }

        private async Task UpdateTemplateDatabaseStateAsync()
        {
            string fullTargetDbName = "DBUSER_" + (TargetDatabaseSuffix ?? "");

            // If the target database already exists, find its original template database and lock it
            if (Databases.Contains(fullTargetDbName, StringComparer.OrdinalIgnoreCase))
            {
                string actualDbName = Databases.First(d => d.Equals(fullTargetDbName, StringComparison.OrdinalIgnoreCase));

                var conn = _connectionSettingsService.GetConnectionSettings();

                if (!string.IsNullOrEmpty(conn.Server))
                {
                    string? originalTemplate = await _repository.GetDatabaseTemplateAsync(conn.Server, actualDbName, conn.User, conn.Password);
                    if (!string.IsNullOrEmpty(originalTemplate) && Databases.Contains(originalTemplate, StringComparer.OrdinalIgnoreCase))
                    {
                        string actualTemplateName = Databases.First(d => d.Equals(originalTemplate, StringComparison.OrdinalIgnoreCase));
                        TemplateDatabaseName = actualTemplateName;
                        UseTemplateDatabase = true;
                    }
                    else
                    {
                        TemplateDatabaseName = null;
                        UseTemplateDatabase = false;
                    }
                }

                CanChangeTemplateDatabase = false;
            }
            else
            {
                if (!CanChangeTemplateDatabase)
                {
                    UseTemplateDatabase = !string.IsNullOrEmpty(TemplateDatabaseName);
                }
                CanChangeTemplateDatabase = true;
            }
        }

        public async Task LoadDatabasesAsync(string? activeDatabase = null)
        {
            try
            {
                var conn = _connectionSettingsService.GetConnectionSettings();

                if (string.IsNullOrEmpty(conn.Server)) return;

                var dbs = await _repository.GetDatabasesAsync(conn.Server, conn.User, conn.Password);
                Databases.Clear();
                TargetDatabases.Clear();
                foreach (var db in dbs)
                {
                    Databases.Add(db);
                    if (db.StartsWith("dbUser_", StringComparison.OrdinalIgnoreCase) && db.Length > 7)
                    {
                        TargetDatabases.Add(db.Substring(7));
                    }
                }

                // Auto-select the currently active database as the template, or first available
                if (!string.IsNullOrEmpty(activeDatabase) && Databases.Contains(activeDatabase))
                {
                    TemplateDatabaseName = activeDatabase;
                }
                else if (Databases.Count > 0)
                {
                    TemplateDatabaseName = Databases[0];
                }
                else
                {
                    TemplateDatabaseName = null;
                }

                UseTemplateDatabase = !string.IsNullOrEmpty(TemplateDatabaseName);

                await UpdateTemplateDatabaseStateAsync();
            }
            catch (Exception ex)
            {
                _logger.LogError("Failed to load databases for import overlay", ex);
            }
        }

        [RelayCommand]
        private void BrowseFiles()
        {
            if (IsBusy) return;
            string? file = _dialogService.OpenFileDialog("SQL Files (*.sql)|*.sql|All Files (*.*)|*.*");
            if (!string.IsNullOrEmpty(file))
            {
                AddSqlFiles(new[] { file });
            }
        }

        [RelayCommand]
        private void HandleDroppedFiles(string[] files)
        {
            AddSqlFiles(files);
        }

        [RelayCommand]
        private void RemoveFile(string? file)
        {
            if (IsBusy || string.IsNullOrEmpty(file)) return;
            SelectedFiles.Remove(file);
        }

        private void AddSqlFiles(IEnumerable<string> files)
        {
            if (IsBusy || files == null) return;

            foreach (var file in files)
            {
                if (string.IsNullOrWhiteSpace(file)) continue;
                if (!Path.GetExtension(file).Equals(".sql", StringComparison.OrdinalIgnoreCase)) continue;

                string fileName = Path.GetFileName(file);
                if (IsRbFieldsSqlFile(fileName))
                {
                    CustomRbFieldsSqlPath = file;
                    RemoveMatchingSelectedFile(file);
                    if (CanChangeTemplateDatabase) IsCustomRbSqlSource = true;
                }
                else if (IsRbTablesSqlFile(fileName))
                {
                    CustomRbTablesSqlPath = file;
                    RemoveMatchingSelectedFile(file);
                    if (CanChangeTemplateDatabase) IsCustomRbSqlSource = true;
                }
                else if (!SelectedFiles.Any(existing => existing.Equals(file, StringComparison.OrdinalIgnoreCase)))
                {
                    SelectedFiles.Add(file);
                }
            }
        }

        private static bool IsRbFieldsSqlFile(string fileName) =>
            fileName.Equals("RB_FIELDS.sql", StringComparison.OrdinalIgnoreCase) ||
            fileName.Equals("rb_fields_Load.sql", StringComparison.OrdinalIgnoreCase);

        private static bool IsRbTablesSqlFile(string fileName) =>
            fileName.Equals("RB_TABLES.sql", StringComparison.OrdinalIgnoreCase) ||
            fileName.Equals("rb_tables_Load.sql", StringComparison.OrdinalIgnoreCase);

        private void RemoveMatchingSelectedFile(string file)
        {
            for (int i = SelectedFiles.Count - 1; i >= 0; i--)
            {
                if (SelectedFiles[i].Equals(file, StringComparison.OrdinalIgnoreCase))
                {
                    SelectedFiles.RemoveAt(i);
                }
            }
        }

        [RelayCommand]
        private void Cancel()
        {
            if (IsBusy)
            {
                if (_importCts != null && !IsCancelling)
                {
                    IsCancelling = true;
                    ProgressStatusText = "Cancelling import and rolling back current table...";
                    ProgressDetailsText = "";
                    _importCts.Cancel();
                }
                return;
            }

            SelectedFiles.Clear();
            RequestClose?.Invoke();
        }

        [RelayCommand]
        private async Task DeleteDatabaseAsync()
        {
            if (string.IsNullOrWhiteSpace(TargetDatabaseSuffix)) return;
            string fullTargetDbName = "DBUSER_" + TargetDatabaseSuffix;

            if (!Databases.Contains(fullTargetDbName, StringComparer.OrdinalIgnoreCase))
            {
                _dialogService.ShowError($"Database '{fullTargetDbName}' does not exist.", "Delete Failed");
                return;
            }

            if (!_dialogService.ShowConfirmation($"Are you sure you want to permanently delete the database '{fullTargetDbName}'?", "Confirm Delete"))
            {
                return;
            }

            IsBusy = true;
            IsProgressIndeterminate = true;
            ProgressStatusText = $"Deleting database {fullTargetDbName}...";

            try
            {
                var conn = _connectionSettingsService.GetConnectionSettings();

                await _repository.DropDatabaseAsync(conn.Server, fullTargetDbName, conn.User, conn.Password);

                _dialogService.ShowToast($"Database '{fullTargetDbName}' deleted.", "Delete Success", Views.ToastType.Success);

                TargetDatabaseSuffix = "";
                await LoadDatabasesAsync();
                if (DatabasesChanged != null)
                {
                    await DatabasesChanged.Invoke();
                }
            }
            catch (Exception ex)
            {
                _logger.LogError("Delete database failed", ex);
                _dialogService.ShowError($"Delete failed: {ex.Message}", "Delete Error");
            }
            finally
            {
                IsBusy = false;
                ProgressStatusText = "";
            }
        }

        [RelayCommand]
        private void OpenLog()
        {
            try
            {
                string logPath = _logger.GetCurrentLogPath();
                if (string.IsNullOrWhiteSpace(logPath) || !File.Exists(logPath))
                {
                    _dialogService.ShowMessage(
                        $"No log file has been created yet at:\n{logPath}",
                        "Open Log");
                    return;
                }

                System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo
                {
                    FileName = logPath,
                    UseShellExecute = true
                });
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Failed to open log file from Import overlay");
                _dialogService.ShowError($"Unable to open log file: {ex.Message}", "Open Log Error");
            }
        }

        [RelayCommand]
        private async Task ImportAsync()
        {
            bool hasCustomRbFiles = IsCustomRbSqlSource && (HasCustomRbFieldsPath || HasCustomRbTablesPath);
            if (SelectedFiles.Count == 0 && !hasCustomRbFiles)
            {
                _dialogService.ShowMessage("Please select at least one .sql file to import.", "Import");
                return;
            }

            if (string.IsNullOrWhiteSpace(TargetDatabaseSuffix))
            {
                _dialogService.ShowMessage("Please enter a target database suffix.", "Import");
                return;
            }

            string fullTargetDbName = "DBUSER_" + TargetDatabaseSuffix;

            if (UseTemplateDatabase && string.IsNullOrWhiteSpace(TemplateDatabaseName))
            {
                _dialogService.ShowMessage("Please select a template database or uncheck 'Use template database'.", "Import");
                return;
            }

            string? effectiveTemplateDb = IsTemplateSource ? TemplateDatabaseName : null;

            FieldsCsvImportOptions? fieldsCsvOptions = null;
            if (IsFieldsCsvSource)
            {
                if (_fieldDictionaryService == null)
                {
                    _dialogService.ShowError("Field dictionary service is unavailable.", "Import");
                    return;
                }

                var entries = _fieldDictionaryService.GetEntries(CustomFieldsCsvPath);
                if (entries.Count == 0)
                {
                    _dialogService.ShowMessage("No valid Fields.csv dictionary was found. Please click Browse to select a Fields.csv file.", "Import");
                    return;
                }

                fieldsCsvOptions = new FieldsCsvImportOptions(entries, PopulateDictionaryTables);
            }

            CustomRbSqlImportOptions? customRbSqlOptions = null;
            if (IsCustomRbSqlSource)
            {
                if (!HasCustomRbFieldsPath && !HasCustomRbTablesPath)
                {
                    _dialogService.ShowMessage("Please select an RB_FIELDS.sql or RB_TABLES.sql file to use as the schema source.", "Import");
                    return;
                }

                if (HasCustomRbFieldsPath && !File.Exists(CustomRbFieldsSqlPath))
                {
                    _dialogService.ShowMessage($"The selected RB_FIELDS.sql file could not be found:\n{CustomRbFieldsSqlPath}", "Import");
                    return;
                }

                if (HasCustomRbTablesPath && !File.Exists(CustomRbTablesSqlPath))
                {
                    _dialogService.ShowMessage($"The selected RB_TABLES.sql file could not be found:\n{CustomRbTablesSqlPath}", "Import");
                    return;
                }

                customRbSqlOptions = new CustomRbSqlImportOptions(
                    HasCustomRbFieldsPath ? CustomRbFieldsSqlPath : null,
                    HasCustomRbTablesPath ? CustomRbTablesSqlPath : null);
            }

            _importCts?.Dispose();
            _importCts = new CancellationTokenSource();
            var cancellationToken = _importCts.Token;

            IsCancelling = false;
            IsBusy = true;
            IsProgressIndeterminate = true;
            ProgressValue = 0;
            ProgressStatusText = "Starting import process...";
            ProgressDetailsText = "";

            var uiDispatcher = System.Windows.Application.Current?.Dispatcher;

            void RunOnUi(Action action)
            {
                if (uiDispatcher != null && !uiDispatcher.CheckAccess())
                {
                    uiDispatcher.BeginInvoke(action);
                }
                else
                {
                    action();
                }
            }

            Task<T> InvokeOnUiAsync<T>(Func<Task<T>> asyncFunc)
            {
                if (uiDispatcher != null && !uiDispatcher.CheckAccess())
                {
                    return uiDispatcher.InvokeAsync(asyncFunc).Task.Unwrap();
                }
                return asyncFunc();
            }

            try
            {
                var conn = _connectionSettingsService.GetConnectionSettings();

                string schemaSourceName = IsTemplateSource
                    ? "TemplateDatabase"
                    : (IsFieldsCsvSource ? "FieldsCsv" : (IsCustomRbSqlSource ? "CustomRbSql" : "InferFromSql"));

                _logger.LogInfo(
                    "Starting import process: TargetDb={TargetDb}, SchemaSource={SchemaSource}, TemplateDb={TemplateDb}, CustomRbFields={CustomRbFields}, CustomRbTables={CustomRbTables}, FileCount={FileCount}",
                    fullTargetDbName,
                    schemaSourceName,
                    effectiveTemplateDb ?? "(None)",
                    customRbSqlOptions?.RbFieldsSqlPath ?? "(None)",
                    customRbSqlOptions?.RbTablesSqlPath ?? "(None)",
                    SelectedFiles.Count);
                await _repository.PerformImportProcessAsync(
                    conn.Server,
                    conn.User,
                    conn.Password,
                    fullTargetDbName,
                    effectiveTemplateDb,
                    SelectedFiles.ToList(),
                    progress =>
                    {
                        try
                        {
                            RunOnUi(() =>
                            {
                                if (IsCancelling) return;

                                if (progress.IsIndeterminate)
                                {
                                    IsProgressIndeterminate = true;
                                }
                                else
                                {
                                    IsProgressIndeterminate = false;
                                    ProgressValue = progress.Percentage;
                                }
                                ProgressStatusText = progress.Message;
                                ProgressDetailsText = progress.Details ?? "";
                            });
                        }
                        catch (Exception ex)
                        {
                            _logger.LogError("Error updating UI progress during import", ex);
                        }
                    },
                    tableName => InvokeOnUiAsync(async () =>
                    {
                        try
                        {
                            _logger.LogInfo("Prompting user for existing table action: {TableName}", tableName);
                            var result = await _dialogService.ShowTableExistsPromptAsync(tableName);
                            _logger.LogInfo("User selected action for existing table {TableName}: {Action}", tableName, result);
                            return result;
                        }
                        catch (Exception ex)
                        {
                            _logger.LogError(ex, "Error displaying TableExistsPrompt for table {TableName}", tableName);
                            throw;
                        }
                    }),
                    (tableName, missingColumns, isTypeConfirmation) => InvokeOnUiAsync(async () =>
                    {
                        try
                        {
                            var colsToShow = missingColumns ?? new List<Models.MissingColumnInfo>();
                            if (_fieldDictionaryService != null && colsToShow.Any(c => string.IsNullOrWhiteSpace(c.Description)))
                            {
                                var localDict = _fieldDictionaryService.GetEntries(CustomFieldsCsvPath);
                                if (localDict.Count > 0)
                                {
                                    foreach (var col in colsToShow)
                                    {
                                        if (string.IsNullOrWhiteSpace(col.Description) &&
                                            localDict.TryGetValue(col.ColumnName, out var entry) &&
                                            !string.IsNullOrWhiteSpace(entry.DescriptionEn))
                                        {
                                            col.Description = entry.DescriptionEn.Trim();
                                        }
                                    }
                                }
                            }

                            _logger.LogInfo("Prompting user for columns on table: {TableName}. Count: {MissingCount}, IsTypeConfirmation: {IsTypeConfirmation}", tableName, colsToShow.Count, isTypeConfirmation);
                            var result = await _dialogService.ShowMissingColumnsPromptAsync(tableName, colsToShow, isTypeConfirmation);
                            _logger.LogInfo("User completed columns prompt for table {TableName}. Action selected: {Action}", tableName, result.Action);
                            return result;
                        }
                        catch (Exception ex)
                        {
                            _logger.LogError(ex, "Error displaying MissingColumnsPrompt for table {TableName}", tableName);
                            throw;
                        }
                    }),
                    confirmInferredTypes: IsInferSource && ConfirmInferredTypes,
                    fieldsCsvOptions: fieldsCsvOptions,
                    customRbSqlOptions: customRbSqlOptions,
                    cancellationToken: cancellationToken);

                _logger.LogInfo("Import process completed successfully from view model perspective.");

                _dialogService.ShowToast(
                    "Import completed successfully.",
                    "Import",
                    Views.ToastType.Success,
                    filePath: _logger.GetCurrentLogPath());

                SelectedFiles.Clear();
                RequestClose?.Invoke();

                if (ImportCompleted != null)
                {
                    await ImportCompleted.Invoke(fullTargetDbName, SwitchToDatabaseAfterImport);
                }
            }
            catch (OperationCanceledException)
            {
                _logger.LogInfo("Import process cancelled by user for target DB: {TargetDb}", fullTargetDbName);
                _dialogService.ShowToast(
                    "Import cancelled. Any previously completed tables were kept and the in-progress table was rolled back.",
                    "Import Cancelled",
                    Views.ToastType.Warning,
                    filePath: _logger.GetCurrentLogPath());

                if (DatabasesChanged != null)
                {
                    await DatabasesChanged.Invoke();
                }
            }
            catch (Exception ex)
            {
                _logger.LogError("Import process failed", ex);
                _dialogService.ShowError($"Import failed: {ex.Message}", "Import Error");
            }
            finally
            {
                _importCts?.Dispose();
                _importCts = null;
                IsCancelling = false;
                IsBusy = false;
                ProgressStatusText = "";
                ProgressDetailsText = "";
            }
        }
    }

    public class ImportProgressInfo
    {
        public bool IsIndeterminate { get; set; }
        public double Percentage { get; set; }
        public string Message { get; set; } = "";
        public string? Details { get; set; }
    }
}