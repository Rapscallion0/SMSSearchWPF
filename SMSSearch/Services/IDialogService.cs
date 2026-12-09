using System.Threading.Tasks;
using SMS_Search.Views;

namespace SMS_Search.Services
{
    public enum ExistingTableAction
    {
        Prompt,
        Recreate,
        RecreateAll,
        Skip,
        SkipAll
    }

    public interface IDialogService
    {
        void ShowMessage(string message, string title);
        void ShowError(string message, string title);
        void ShowWarning(string message, string title);
        bool ShowConfirmation(string message, string title);
        bool? ShowYesNoCancel(string message, string title);
        string? OpenFileDialog(string filter);
        string? SaveFileDialog(string filter, string defaultName = "");
        string? PickColor(string? defaultColor = null);
        void ShowToast(string message, string title, ToastType type = ToastType.Info, string? details = null, string? filePath = null, System.Windows.Window? owner = null);
        Task<ExistingTableAction> ShowTableExistsPromptAsync(string tableName);
        Task<SMS_Search.Models.MissingColumnDialogResult> ShowMissingColumnsPromptAsync(string tableName, System.Collections.Generic.List<SMS_Search.Models.MissingColumnInfo> missingColumns, bool isTypeConfirmation = false);
        bool? ShowColumnPicker(SMS_Search.ViewModels.Settings.ColumnPickerViewModel viewModel);
        bool TryPromptSaveQuery(string suggestedName, System.Collections.Generic.IEnumerable<string> categories, out string name, out string category, string title = "Save Query");
    }
}
