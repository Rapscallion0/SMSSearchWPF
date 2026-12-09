using System.Text.Json.Serialization;
using CommunityToolkit.Mvvm.ComponentModel;

namespace SMS_Search.Models.Gs1
{
    public class Gs1AiDefinition
    {
        public string Ai { get; set; } = "";
        public string Flags { get; set; } = "";
        public string Specification { get; set; } = "";
        public string Attributes { get; set; } = "";
        public string Title { get; set; } = "";
        public string Description { get; set; } = "";
        public bool IsVariableLength { get; set; }
        public int MinLength { get; set; }
        public int MaxLength { get; set; }
        public string DataType { get; set; } = ""; // e.g. "N", "X"
        public string ControlType { get; set; } = "Text"; // e.g. "Text", "CheckBox", "ComboBox"
        public bool IsReadOnly { get; set; }
        public System.Collections.Generic.List<Gs1AiOption>? Options { get; set; }
    }

    public class Gs1AiOption
    {
        public string Value { get; set; } = "";
        public string Label { get; set; } = "";
        public string DisplayText => string.IsNullOrEmpty(Value) ? Label : $"{Value} - {Label}";
    }

    public class Gs1ParseResult
    {
        public System.Collections.Generic.List<Gs1ParsedAi> ParsedAis { get; set; } = new System.Collections.Generic.List<Gs1ParsedAi>();
        public bool IsValid { get; set; }
        public string ErrorMessage { get; set; } = "";
        public string UnparsedData { get; set; } = "";
    }

    public class Gs1ParsedAi
    {
        public string Ai { get; set; } = "";
        public string RawValue { get; set; } = "";
        public Gs1AiDefinition? Definition { get; set; }
        public bool IsValid { get; set; }
        public string ErrorMessage { get; set; } = "";
    }

    public partial class Gs1HistoryItem : ObservableObject
    {
        public string RawValue { get; set; } = "";
        public string FormattedValue { get; set; } = "";
        public string DetectedType { get; set; } = "";
        public System.DateTime Timestamp { get; set; }
        public string OriginalAi { get; set; } = "";

        [ObservableProperty]
        [NotifyPropertyChangedFor(nameof(HasCustomName))]
        [NotifyPropertyChangedFor(nameof(DisplayTitle))]
        private string? _name;

        [ObservableProperty]
        private bool _isFavorite;

        [JsonIgnore]
        public bool HasCustomName => !string.IsNullOrWhiteSpace(Name);

        [JsonIgnore]
        public string DisplayTitle => HasCustomName ? Name!.Trim() : DetectedType;

        [ObservableProperty]
        [property: JsonIgnore]
        private bool _isEditingName;

        [ObservableProperty]
        [property: JsonIgnore]
        private string _editNameText = "";
    }
}
