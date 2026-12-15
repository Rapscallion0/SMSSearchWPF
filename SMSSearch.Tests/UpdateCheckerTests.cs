using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Moq;
using SMS_Search.Services;
using SMS_Search.Utils;
using Xunit;

namespace SMSSearch.Tests
{
    public class UpdateCheckerTests
    {
        private sealed class SynchronousProgress<T> : IProgress<T>
        {
            public List<T> Reports { get; } = new();
            public void Report(T value) => Reports.Add(value);
        }

        private sealed class DelegateHttpMessageHandler : HttpMessageHandler
        {
            private readonly Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> _handler;

            public DelegateHttpMessageHandler(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> handler)
            {
                _handler = handler;
            }

            protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
                => _handler(request, cancellationToken);
        }

        private sealed class ChunkedStream : Stream
        {
            private readonly byte[] _data;
            private readonly int _chunkSize;
            private readonly int _delayMs;
            private int _offset;

            public ChunkedStream(byte[] data, int chunkSize, int delayMs = 0)
            {
                _data = data;
                _chunkSize = chunkSize;
                _delayMs = delayMs;
            }

            public override bool CanRead => true;
            public override bool CanSeek => false;
            public override bool CanWrite => false;
            public override long Length => throw new NotSupportedException();
            public override long Position { get => _offset; set => throw new NotSupportedException(); }
            public override void Flush() { }
            public override int Read(byte[] buffer, int offset, int count) => ReadAsync(buffer.AsMemory(offset, count)).AsTask().GetAwaiter().GetResult();
            public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken)
                => ReadAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();
            public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
            public override void SetLength(long value) => throw new NotSupportedException();
            public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

            public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (_offset >= _data.Length) return 0;

                if (_delayMs > 0)
                {
                    await Task.Delay(_delayMs, cancellationToken);
                }

                int toCopy = Math.Min(_chunkSize, Math.Min(buffer.Length, _data.Length - _offset));
                _data.AsSpan(_offset, toCopy).CopyTo(buffer.Span);
                _offset += toCopy;
                return toCopy;
            }
        }

        private static byte[] BuildTestZipBytes(string exeName = "SMS Search.exe", int payloadSize = 200_000)
        {
            using var ms = new MemoryStream();
            using (var archive = new ZipArchive(ms, ZipArchiveMode.Create, leaveOpen: true))
            {
                var entry = archive.CreateEntry(exeName, CompressionLevel.NoCompression);
                using var entryStream = entry.Open();
                var payload = new byte[payloadSize];
                Array.Fill(payload, (byte)'A');
                entryStream.Write(payload, 0, payload.Length);
            }
            return ms.ToArray();
        }

        [Fact]
        public async Task CheckForUpdatesAsync_ParsesAssetSizeAndDownloadUrl()
        {
            string json = """
            {
              "tag_name": "v9.1.0.26343",
              "html_url": "https://github.com/Rapscallion0/SMSSearchWPF/releases/tag/v9.1.0.26343",
              "body": "Release notes",
              "assets": [
                {
                  "name": "SMS_Search.zip",
                  "size": 64123456,
                  "browser_download_url": "https://example.test/SMS_Search.zip"
                }
              ]
            }
            """;

            using var client = new HttpClient(new DelegateHttpMessageHandler((_, _) =>
                Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent(json, Encoding.UTF8, "application/json")
                })));

            var checker = new UpdateChecker(new Mock<IDialogService>().Object, new Mock<ILoggerService>().Object, client);
            var info = await checker.CheckForUpdatesAsync(new Version(1, 0, 0, 0));

            Assert.True(info.IsNewer);
            Assert.Equal("v9.1.0.26343", info.Version);
            Assert.Equal("https://example.test/SMS_Search.zip", info.DownloadUrl);
            Assert.Equal(64123456L, info.AssetSize);
        }

        [Fact]
        public async Task DownloadAndExtractAsync_ReportsConnectingDownloadingAndExtractingProgress()
        {
            byte[] zipBytes = BuildTestZipBytes();
            string workDir = Path.Combine(Path.GetTempPath(), "SMSSearch_Test_" + Guid.NewGuid().ToString("N"));

            try
            {
                using var client = new HttpClient(new DelegateHttpMessageHandler((_, _) =>
                {
                    var resp = new HttpResponseMessage(HttpStatusCode.OK)
                    {
                        Content = new StreamContent(new ChunkedStream(zipBytes, chunkSize: 32768))
                    };
                    resp.Content.Headers.ContentLength = zipBytes.Length;
                    return Task.FromResult(resp);
                }));

                var checker = new UpdateChecker(new Mock<IDialogService>().Object, new Mock<ILoggerService>().Object, client);
                var progress = new SynchronousProgress<UpdateProgress>();
                var info = new UpdateInfo
                {
                    Version = "v4.3.0.26343",
                    DownloadUrl = "https://example.test/SMS_Search.zip"
                };

                string stageDir = await checker.DownloadAndExtractAsync(info, workDir, progress);

                Assert.True(Directory.Exists(stageDir));
                Assert.True(File.Exists(Path.Combine(stageDir, "SMS Search.exe")));
                Assert.Empty(Directory.GetFiles(workDir, "*.zip"));

                Assert.Contains(progress.Reports, r => r.Stage == UpdateStage.Connecting && r.Percentage == null);
                Assert.Contains(progress.Reports, r => r.Stage == UpdateStage.Downloading && r.Percentage == 100.0 && r.TotalBytes == zipBytes.Length);
                Assert.Contains(progress.Reports, r => r.Stage == UpdateStage.Extracting && r.Percentage == 100.0);
            }
            finally
            {
                if (Directory.Exists(workDir)) Directory.Delete(workDir, true);
            }
        }

        [Fact]
        public async Task DownloadAndExtractAsync_FallsBackToAssetSizeOrIndeterminateWhenContentLengthMissing()
        {
            byte[] zipBytes = BuildTestZipBytes(payloadSize: 4096);
            string workDir = Path.Combine(Path.GetTempPath(), "SMSSearch_Test_" + Guid.NewGuid().ToString("N"));

            try
            {
                using var client = new HttpClient(new DelegateHttpMessageHandler((_, _) =>
                {
                    var resp = new HttpResponseMessage(HttpStatusCode.OK)
                    {
                        Content = new StreamContent(new ChunkedStream(zipBytes, chunkSize: 2048))
                    };
                    // Content-Length intentionally omitted
                    return Task.FromResult(resp);
                }));

                var checker = new UpdateChecker(new Mock<IDialogService>().Object, new Mock<ILoggerService>().Object, client);

                // Case 1: AssetSize fallback provides determinate percentage
                var withAssetSize = new SynchronousProgress<UpdateProgress>();
                await checker.DownloadAndExtractAsync(new UpdateInfo
                {
                    Version = "v4.3.0",
                    DownloadUrl = "https://example.test/SMS_Search.zip",
                    AssetSize = zipBytes.Length
                }, workDir, withAssetSize);

                Assert.Contains(withAssetSize.Reports, r => r.Stage == UpdateStage.Downloading && r.Percentage == 100.0 && r.TotalBytes == zipBytes.Length);

                // Case 2: Both ContentLength and AssetSize missing -> indeterminate download (Percentage == null)
                var withoutSize = new SynchronousProgress<UpdateProgress>();
                await checker.DownloadAndExtractAsync(new UpdateInfo
                {
                    Version = "v4.3.0",
                    DownloadUrl = "https://example.test/SMS_Search.zip",
                    AssetSize = null
                }, workDir, withoutSize);

                var downloadReports = withoutSize.Reports.Where(r => r.Stage == UpdateStage.Downloading).ToList();
                Assert.NotEmpty(downloadReports);
                Assert.All(downloadReports, r => Assert.Null(r.Percentage));
            }
            finally
            {
                if (Directory.Exists(workDir)) Directory.Delete(workDir, true);
            }
        }

        [Fact]
        public async Task DownloadAndExtractAsync_CancelsCleanlyAndDeletesTempArtifacts()
        {
            byte[] zipBytes = BuildTestZipBytes(payloadSize: 512_000);
            string workDir = Path.Combine(Path.GetTempPath(), "SMSSearch_Test_" + Guid.NewGuid().ToString("N"));

            try
            {
                using var cts = new CancellationTokenSource();
                using var client = new HttpClient(new DelegateHttpMessageHandler((_, _) =>
                {
                    var resp = new HttpResponseMessage(HttpStatusCode.OK)
                    {
                        Content = new StreamContent(new ChunkedStream(zipBytes, chunkSize: 16384, delayMs: 40))
                    };
                    resp.Content.Headers.ContentLength = zipBytes.Length;
                    return Task.FromResult(resp);
                }));

                var checker = new UpdateChecker(new Mock<IDialogService>().Object, new Mock<ILoggerService>().Object, client);
                var progress = new SynchronousProgress<UpdateProgress>();
                var info = new UpdateInfo
                {
                    Version = "v4.3.0",
                    DownloadUrl = "https://example.test/SMS_Search.zip"
                };

                cts.CancelAfter(60);
                await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
                    checker.DownloadAndExtractAsync(info, workDir, progress, cts.Token));

                Assert.Empty(Directory.GetFiles(workDir));
                Assert.Empty(Directory.GetDirectories(workDir));
            }
            finally
            {
                if (Directory.Exists(workDir)) Directory.Delete(workDir, true);
            }
        }

        [Fact]
        public void FormatBytes_And_FormatSpeed_FormatExpectedUnits()
        {
            Assert.Equal("512 B", UpdateChecker.FormatBytes(512));
            Assert.Equal("1.5 KB", UpdateChecker.FormatBytes(1536));
            Assert.Equal("24.6 MB", UpdateChecker.FormatBytes((long)(24.6 * 1024 * 1024)));
            Assert.Equal("1.25 GB", UpdateChecker.FormatBytes((long)(1.25 * 1024 * 1024 * 1024)));
            Assert.Equal("12.4 MB/s", UpdateChecker.FormatSpeed(12.4 * 1024 * 1024));
        }

        [Fact]
        public void BuildUpdaterScript_IncludesThemeColorsRetryLoopAndMainWindowWait()
        {
            var theme = new UpdaterThemeColors("#1E1E1E", "#2D2D30", "#3F3F46", "#F1F1F1", "#B0B0B0", "#007ACC");
            string script = UpdateChecker.BuildUpdaterScript(
                pid: "4242",
                appDir: @"C:\Program Files\SMS Search",
                stageDir: @"C:\Temp\Stage'Dir",
                exePath: @"C:\Program Files\SMS Search\SMS Search.exe",
                scriptPath: @"C:\Temp\sms_update.ps1",
                versionLabel: "v4.3.0.26343",
                theme: theme);

            Assert.Contains("#1E1E1E", script);
            Assert.Contains("#007ACC", script);
            Assert.Contains("C:\\Temp\\Stage''Dir", script);
            Assert.Contains("System.Windows.Forms.Timer", script);
            Assert.Contains("Copy-Item", script);
            Assert.Contains("MainWindowHandle", script);
            Assert.Contains("v4.3.0.26343", script);
        }
    }
}

