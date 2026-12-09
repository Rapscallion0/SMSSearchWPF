using System;
using System.Printing;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Documents;
using SMS_Search.Services;
using SMS_Search.Services.Gs1;
using SMS_Search.Utils;
using PrintDialog = System.Windows.Controls.PrintDialog;

namespace SMS_Search.Views.Gs1
{
    public partial class Gs1PrintPreviewWindow : Window
    {
        private const double PortraitWidth = 816.0;
        private const double PortraitHeight = 1056.0;

        private readonly Gs1PrintDocumentOptions _baseOptions;
        private readonly IDialogService _dialogService;
        private readonly ILoggerService _logger;
        private bool _isInitializing = true;

        public bool IncludeDetails => IncludeDetailsCheckBox.IsChecked == true;

        public Gs1PrintPreviewWindow(
            Gs1PrintDocumentOptions initialOptions,
            IDialogService dialogService,
            ILoggerService logger)
        {
            InitializeComponent();
            _baseOptions = initialOptions;
            _dialogService = dialogService;
            _logger = logger;

            IncludeDetailsCheckBox.IsChecked = initialOptions.IncludeDetails;
            _isInitializing = false;
            RebuildPreviewDocument();
        }

        private bool IsLandscape => OrientationComboBox.SelectedIndex == 1;

        private void RebuildPreviewDocument()
        {
            if (_isInitializing) return;

            double width = IsLandscape ? PortraitHeight : PortraitWidth;
            double height = IsLandscape ? PortraitWidth : PortraitHeight;

            var options = _baseOptions with
            {
                IncludeDetails = IncludeDetails,
                PageWidth = width,
                PageHeight = height
            };

            PreviewViewer.Document = Gs1PrintDocumentBuilder.Build(options);
        }

        private void OrientationComboBox_SelectionChanged(object sender, SelectionChangedEventArgs e)
        {
            RebuildPreviewDocument();
        }

        private void IncludeDetailsCheckBox_Changed(object sender, RoutedEventArgs e)
        {
            RebuildPreviewDocument();
        }

        private void PrintButton_Click(object sender, RoutedEventArgs e)
        {
            var printDialog = new PrintDialog();
            try
            {
                if (printDialog.PrintTicket != null)
                {
                    printDialog.PrintTicket.PageOrientation = IsLandscape
                        ? PageOrientation.Landscape
                        : PageOrientation.Portrait;
                }
            }
            catch
            {
                // Some virtual/network printer drivers disallow pre-setting PrintTicket orientation
            }

            if (printDialog.ShowDialog() == true)
            {
                try
                {
                    var printDoc = Gs1PrintDocumentBuilder.Build(_baseOptions with
                    {
                        IncludeDetails = IncludeDetails,
                        PageWidth = printDialog.PrintableAreaWidth,
                        PageHeight = printDialog.PrintableAreaHeight
                    });

                    printDialog.PrintDocument(((IDocumentPaginatorSource)printDoc).DocumentPaginator, "GS1 Barcode");
                    _logger.LogInfo(
                        "Barcode printed successfully. Symbology: {Symbology}, IncludeDetails: {IncludeDetails}",
                        _baseOptions.Symbology,
                        IncludeDetails);
                    _dialogService.ShowToast("Barcode sent to printer.", "Print", ToastType.Success);
                }
                catch (Exception ex)
                {
                    _logger.LogError("Failed to print barcode.", ex);
                    _dialogService.ShowToast("Failed to print barcode.", "Error", ToastType.Error);
                }
            }
        }

        private void CloseButton_Click(object sender, RoutedEventArgs e)
        {
            Close();
        }
    }
}

