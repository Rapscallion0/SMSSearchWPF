using System;
using System.ComponentModel;
using System.Diagnostics;
using System.Reflection;
using System.Text.RegularExpressions;
using System.Threading;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Shell;
using SMS_Search.Utils;

namespace SMS_Search.Views.Windows
{
    public partial class UpdateWindow : Window
    {
        private readonly UpdateInfo _updateInfo;
        private readonly UpdateChecker _updateChecker;
        private CancellationTokenSource? _updateCts;
        private bool _isUpdating;
        private bool _isInstalling;

        public UpdateWindow(UpdateInfo updateInfo, UpdateChecker updateChecker)
        {
            InitializeComponent();
            _updateInfo = updateInfo;
            _updateChecker = updateChecker;

            string currentVersion = Assembly.GetEntryAssembly()?.GetName().Version?.ToString() ?? "Unknown";

            var headerText = new TextBlock { TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 0, 0, 10) };
            headerText.Inlines.Add(new Run("Your Version: ") { FontWeight = FontWeights.Bold });
            headerText.Inlines.Add(new Run($"v{currentVersion}\n"));
            headerText.Inlines.Add(new Run("Available Version: ") { FontWeight = FontWeights.Bold });
            headerText.Inlines.Add(new Run($"{updateInfo.Version}\n\n"));
            headerText.Inlines.Add(new Run("Changelog:") { FontWeight = FontWeights.Bold });
            ChangelogPanel.Children.Add(headerText);

            if (!string.IsNullOrEmpty(updateInfo.Changelog))
            {
                string changelog = updateInfo.Changelog;

                // Remove the "by @user in https://..." string
                changelog = Regex.Replace(changelog, @" by @\S+ in https://\S+", "");

                ParseAndAddMarkdown(changelog, ChangelogPanel);
            }
        }

        private void Window_LocationChanged(object? sender, EventArgs e)
        {
            ToastWindow.UpdateAllToastPositions(false, this);
        }

        private void Window_SizeChanged(object sender, SizeChangedEventArgs e)
        {
            ToastWindow.UpdateAllToastPositions(false, this);
        }

        private void ParseAndAddMarkdown(string markdown, StackPanel panel)
        {
            string[] lines = markdown.Split(new[] { "\r\n", "\r", "\n" }, StringSplitOptions.None);
            TextBlock? currentTextBlock = null;

            foreach (string line in lines)
            {
                string trimmedLine = line.Trim();

                if (string.IsNullOrEmpty(trimmedLine))
                {
                    currentTextBlock = null;
                    continue;
                }

                double fontSize = 12;
                FontWeight fontWeight = FontWeights.Normal;
                Thickness margin = new Thickness(0, 2, 0, 2);

                if (trimmedLine.StartsWith("#"))
                {
                    int headerLevel = 0;
                    while (headerLevel < trimmedLine.Length && trimmedLine[headerLevel] == '#')
                    {
                        headerLevel++;
                    }
                    trimmedLine = trimmedLine.Substring(headerLevel).Trim();
                    fontWeight = FontWeights.Bold;
                    fontSize = Math.Max(12, 24 - (headerLevel * 2));
                    margin = new Thickness(0, 10, 0, 5);
                    currentTextBlock = null; // Headers start a new block
                }
                else if (trimmedLine.StartsWith("- ") || trimmedLine.StartsWith("* "))
                {
                    trimmedLine = "• " + trimmedLine.Substring(2).Trim();
                    margin = new Thickness(15, 2, 0, 2);
                    currentTextBlock = null; // List items start a new block for simplicity
                }

                if (currentTextBlock == null)
                {
                    currentTextBlock = new TextBlock
                    {
                        TextWrapping = TextWrapping.Wrap,
                        FontSize = fontSize,
                        FontWeight = fontWeight,
                        Margin = margin
                    };
                    panel.Children.Add(currentTextBlock);
                }
                else
                {
                    currentTextBlock.Inlines.Add(new Run("\n"));
                }

                ParseInlineMarkdown(trimmedLine, currentTextBlock);

                // Ensure text right after header does not inherit header styles if it's supposed to be normal paragraph
                if (fontSize > 12 || fontWeight == FontWeights.Bold)
                {
                    currentTextBlock = null;
                }
            }
        }

        private void ParseInlineMarkdown(string text, TextBlock textBlock)
        {
            // Split by regex for bold, italic, underline, and links
            var parts = Regex.Split(text, @"(\*\*[^*]+\*\*|\*[^*]+\*|__[^_]+__|<u>[^<]+</u>|\[[^\]]+\]\([^)]+\)|https?://[^\s]+)");

            foreach (var part in parts)
            {
                if (string.IsNullOrEmpty(part)) continue;

                if (part.StartsWith("**") && part.EndsWith("**") && part.Length > 4)
                {
                    textBlock.Inlines.Add(new Run(part.Substring(2, part.Length - 4)) { FontWeight = FontWeights.Bold });
                }
                else if (part.StartsWith("*") && part.EndsWith("*") && part.Length > 2 && !part.StartsWith("**"))
                {
                    textBlock.Inlines.Add(new Run(part.Substring(1, part.Length - 2)) { FontStyle = FontStyles.Italic });
                }
                else if ((part.StartsWith("__") && part.EndsWith("__") && part.Length > 4))
                {
                    var run = new Run(part.Substring(2, part.Length - 4));
                    run.TextDecorations.Add(TextDecorations.Underline);
                    textBlock.Inlines.Add(run);
                }
                else if ((part.StartsWith("<u>") && part.EndsWith("</u>") && part.Length > 7))
                {
                    var run = new Run(part.Substring(3, part.Length - 7));
                    run.TextDecorations.Add(TextDecorations.Underline);
                    textBlock.Inlines.Add(run);
                }
                else if (Regex.IsMatch(part, @"^\[.+\]\(.+\)$"))
                {
                    var match = Regex.Match(part, @"^\[(.+)\]\((.+)\)$");
                    var link = new Hyperlink(new Run(match.Groups[1].Value)) { NavigateUri = new Uri(match.Groups[2].Value) };
                    link.RequestNavigate += (s, e) =>
                    {
                        if (e.Uri.Scheme == Uri.UriSchemeHttp || e.Uri.Scheme == Uri.UriSchemeHttps)
                        {
                            Process.Start(new ProcessStartInfo(e.Uri.AbsoluteUri) { UseShellExecute = true });
                        }
                    };
                    textBlock.Inlines.Add(link);
                }
                else if (Regex.IsMatch(part, @"^https?://[^\s]+$"))
                {
                    var link = new Hyperlink(new Run(part)) { NavigateUri = new Uri(part) };
                    link.RequestNavigate += (s, e) =>
                    {
                        if (e.Uri.Scheme == Uri.UriSchemeHttp || e.Uri.Scheme == Uri.UriSchemeHttps)
                        {
                            Process.Start(new ProcessStartInfo(e.Uri.AbsoluteUri) { UseShellExecute = true });
                        }
                    };
                    textBlock.Inlines.Add(link);
                }
                else
                {
                    textBlock.Inlines.Add(new Run(part));
                }
            }
        }

        private async void YesButton_Click(object sender, RoutedEventArgs e)
        {
            if (_isUpdating) return;

            _isUpdating = true;
            _isInstalling = false;
            _updateCts?.Dispose();
            _updateCts = new CancellationTokenSource();

            ActionPanel.Visibility = Visibility.Collapsed;
            ErrorPanel.Visibility = Visibility.Collapsed;
            ProgressPanel.Visibility = Visibility.Visible;
            CancelButton.IsEnabled = true;

            StatusTextBlock.Text = "Starting update...";
            PercentTextBlock.Text = string.Empty;
            DetailsTextBlock.Text = string.Empty;
            UpdateProgressBar.IsIndeterminate = true;
            UpdateProgressBar.Value = 0;
            TaskbarInfo.ProgressState = TaskbarItemProgressState.Indeterminate;
            TaskbarInfo.ProgressValue = 0;

            var progressReporter = new Progress<UpdateProgress>(ApplyProgress);

            try
            {
                await _updateChecker.DownloadAndInstallUpdateAsync(_updateInfo, progressReporter, _updateCts.Token);
            }
            finally
            {
                _isUpdating = false;
                _updateCts?.Dispose();
                _updateCts = null;
            }
        }

        private void ApplyProgress(UpdateProgress p)
        {
            switch (p.Stage)
            {
                case UpdateStage.Failed:
                    TaskbarInfo.ProgressState = TaskbarItemProgressState.Error;
                    ProgressPanel.Visibility = Visibility.Collapsed;
                    ErrorTextBlock.Text = p.StatusText;
                    ErrorPanel.Visibility = Visibility.Visible;
                    return;

                case UpdateStage.Cancelled:
                    TaskbarInfo.ProgressState = TaskbarItemProgressState.None;
                    TaskbarInfo.ProgressValue = 0;
                    ProgressPanel.Visibility = Visibility.Collapsed;
                    ActionPanel.Visibility = Visibility.Visible;
                    return;
            }

            StatusTextBlock.Text = p.StatusText;

            if (p.Stage == UpdateStage.Installing)
            {
                _isInstalling = true;
                CancelButton.IsEnabled = false;
            }

            if (p.Percentage.HasValue)
            {
                double clamped = Math.Clamp(p.Percentage.Value, 0.0, 100.0);
                UpdateProgressBar.IsIndeterminate = false;
                UpdateProgressBar.Value = clamped;
                PercentTextBlock.Text = $"{clamped:F0}%";
                TaskbarInfo.ProgressState = TaskbarItemProgressState.Normal;
                TaskbarInfo.ProgressValue = clamped / 100.0;
            }
            else
            {
                UpdateProgressBar.IsIndeterminate = true;
                PercentTextBlock.Text = string.Empty;
                TaskbarInfo.ProgressState = TaskbarItemProgressState.Indeterminate;
            }

            DetailsTextBlock.Text = FormatDetails(p);
        }

        private static string FormatDetails(UpdateProgress p)
        {
            switch (p.Stage)
            {
                case UpdateStage.Connecting:
                    return "Waiting for response...";
                case UpdateStage.Downloading:
                    if (p.BytesDownloaded.HasValue && p.TotalBytes.HasValue && p.TotalBytes.Value > 0)
                    {
                        string baseText = $"{UpdateChecker.FormatBytes(p.BytesDownloaded.Value)} / {UpdateChecker.FormatBytes(p.TotalBytes.Value)}";
                        return p.BytesPerSecond is > 0
                            ? $"{baseText}  •  {UpdateChecker.FormatSpeed(p.BytesPerSecond.Value)}"
                            : baseText;
                    }
                    if (p.BytesDownloaded.HasValue)
                    {
                        string downloaded = UpdateChecker.FormatBytes(p.BytesDownloaded.Value);
                        return p.BytesPerSecond is > 0
                            ? $"{downloaded}  •  {UpdateChecker.FormatSpeed(p.BytesPerSecond.Value)}"
                            : downloaded;
                    }
                    return string.Empty;
                case UpdateStage.Extracting:
                    return "Unpacking update package...";
                case UpdateStage.Installing:
                    return "Closing SMS Search and applying update...";
                default:
                    return string.Empty;
            }
        }

        private void CancelButton_Click(object sender, RoutedEventArgs e)
        {
            CancelButton.IsEnabled = false;
            StatusTextBlock.Text = "Cancelling...";
            _updateCts?.Cancel();
        }

        private void NoButton_Click(object sender, RoutedEventArgs e)
        {
            this.Close();
        }

        protected override void OnClosing(CancelEventArgs e)
        {
            if (_isUpdating && !_isInstalling)
            {
                _updateCts?.Cancel();
            }
            base.OnClosing(e);
        }
    }
}