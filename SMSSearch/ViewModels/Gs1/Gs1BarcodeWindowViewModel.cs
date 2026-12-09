using System.Collections.ObjectModel;
using System.Linq;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using SMS_Search.Services.Gs1;
using SMS_Search.Services;

namespace SMS_Search.ViewModels.Gs1
{
    public partial class Gs1BarcodeWindowViewModel : ObservableObject
    {
        private readonly IGs1BarcodeService _barcodeService;
        private readonly IClipboardService _clipboard;
        private readonly IDialogService _dialogService;
        private readonly Utils.ILoggerService _logger;
        private readonly string _barcodeData;

        private readonly System.Collections.Generic.List<Models.Gs1.Gs1ParsedAi> _parsedAis;

        public Gs1BarcodeWindowViewModel(
            string barcodeData,
            IGs1BarcodeService barcodeService,
            IClipboardService clipboard,
            IDialogService dialogService,
            Utils.ILoggerService logger,
            System.Collections.Generic.List<Models.Gs1.Gs1ParsedAi>? parsedAis = null)
        {
            _barcodeData = barcodeData;
            _barcodeService = barcodeService;
            _clipboard = clipboard;
            _dialogService = dialogService;
            _logger = logger;
            _parsedAis = parsedAis ?? new System.Collections.Generic.List<Models.Gs1.Gs1ParsedAi>();

            AvailableSymbologies = new ObservableCollection<Gs1BarcodeType>
            {
                Gs1BarcodeType.Gs1_128,
                Gs1BarcodeType.Gs1DataMatrix
            };

            SelectedSymbology = Gs1BarcodeType.Gs1_128;
            UpdateBarcodeImage();
        }

        public ObservableCollection<Gs1BarcodeType> AvailableSymbologies { get; }

        [ObservableProperty]
        private Gs1BarcodeType _selectedSymbology;

        [ObservableProperty]
        private bool _includeDetails;

        [ObservableProperty]
        private string? _barcodeName;

        [ObservableProperty]
        private string? _barcodeDescription;

        partial void OnSelectedSymbologyChanged(Gs1BarcodeType value)
        {
            UpdateBarcodeImage();
        }

        [ObservableProperty]
        private System.Windows.Media.Imaging.BitmapSource? _barcodeImage;

        private void UpdateBarcodeImage()
        {
            if (string.IsNullOrWhiteSpace(_barcodeData)) return;

            try
            {
                BarcodeImage = _barcodeService.GenerateBitmapSource(_barcodeData, SelectedSymbology, _parsedAis);
                _logger.LogInfo("Barcode image generated successfully. Data length: {DataLength}, Symbology: {Symbology}", _barcodeData.Length, SelectedSymbology);
            }
            catch (System.Exception ex)
            {
                _logger.LogError("Failed to generate barcode image.", ex);
                _dialogService.ShowToast("Failed to generate barcode image.", "Error", SMS_Search.Views.ToastType.Error);
            }
        }

        [RelayCommand]
        private void CopySvg()
        {
            try
            {
                string svg = _barcodeService.GenerateSvg(_barcodeData, SelectedSymbology, _parsedAis);
                _clipboard.SetText(svg);
                _logger.LogInfo("Barcode SVG copied to clipboard. Symbology: {Symbology}", SelectedSymbology);
                _dialogService.ShowToast("Barcode SVG copied to clipboard.", "Copy SVG", SMS_Search.Views.ToastType.Success);
            }
            catch (System.Exception ex)
            {
                _logger.LogError("Failed to copy barcode SVG.", ex);
                _dialogService.ShowToast("Failed to copy barcode SVG.", "Error", SMS_Search.Views.ToastType.Error);
            }
        }

        [RelayCommand]
        private void SavePdf()
        {
            string path = _dialogService.SaveFileDialog("PDF Files (*.pdf)|*.pdf", "barcode.pdf") ?? "";
            if (!string.IsNullOrEmpty(path))
            {
                try
                {
                    _barcodeService.SaveAsPdf(_barcodeData, SelectedSymbology, path, IncludeDetails, _parsedAis, BarcodeName, BarcodeDescription);
                    _logger.LogInfo("Barcode PDF saved successfully to {Path}. Symbology: {Symbology}, IncludeDetails: {IncludeDetails}", path, SelectedSymbology, IncludeDetails);
                    _dialogService.ShowToast($"Barcode PDF saved.", "Save PDF", SMS_Search.Views.ToastType.Success);
                }
                catch (System.Exception ex)
                {
                    _logger.LogError(ex, "Failed to save barcode PDF to {Path}.", path);
                    _dialogService.ShowToast("Failed to save barcode PDF.", "Error", SMS_Search.Views.ToastType.Error);
                }
            }
        }

        [RelayCommand]
        private void Print()
        {
            try
            {
                var options = new Gs1PrintDocumentOptions(
                    BarcodeData: _barcodeData,
                    Symbology: SelectedSymbology,
                    BarcodeImage: BarcodeImage,
                    IncludeDetails: IncludeDetails,
                    ParsedAis: _parsedAis,
                    BarcodeName: BarcodeName,
                    BarcodeDescription: BarcodeDescription);

                var previewWindow = new SMS_Search.Views.Gs1.Gs1PrintPreviewWindow(options, _dialogService, _logger);
                var app = System.Windows.Application.Current;
                if (app != null)
                {
                    var owner = app.Windows.OfType<SMS_Search.Views.Gs1.Gs1BarcodeWindow>().FirstOrDefault(w => w.IsVisible)
                                ?? (app.MainWindow != null && app.MainWindow.IsVisible ? app.MainWindow : null);
                    if (owner != null)
                    {
                        previewWindow.Owner = owner;
                    }
                }

                previewWindow.ShowDialog();
                IncludeDetails = previewWindow.IncludeDetails;
            }
            catch (System.Exception ex)
            {
                _logger.LogError("Failed to open print preview.", ex);
                _dialogService.ShowToast("Failed to open print preview.", "Error", SMS_Search.Views.ToastType.Error);
            }
        }
    }
}