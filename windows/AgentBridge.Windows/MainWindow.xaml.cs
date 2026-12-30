using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using AgentBridge.Windows.Services;
using Microsoft.Win32;
using QRCoder;

namespace AgentBridge.Windows;

public partial class MainWindow : Window
{
    private static readonly TimeSpan CommandPollInterval = TimeSpan.FromSeconds(2);
    private static readonly TimeSpan RelayRetryInterval = TimeSpan.FromSeconds(5);
    private const string PairingQrType = "device-bridge-pairing";
    private const int MaxLogCharacters = 500_000;

    private readonly CopilotCliRunner _copilotRunner = new();
    private readonly HostConfigurationStore _configurationStore = new();
    private readonly SemaphoreSlim _copilotGate = new(1, 1);
    private CancellationTokenSource? _runCancellation;
    private CancellationTokenSource? _relayPollingCancellation;
    private RelayHostClient? _relayClient;
    private HostConfiguration? _hostConfiguration;
    private string? _approvedWorkspace;
    private BitmapSource? _pairingQrCode;
    private Window? _liveLogWindow;
    private TextBox? _liveLogOutput;
    private bool _isClosing;

    public MainWindow()
    {
        InitializeComponent();
        LoadHostConfiguration();
    }

    private void ChooseWorkspaceButton_Click(object sender, RoutedEventArgs e)
    {
        var dialog = new OpenFolderDialog
        {
            Title = "Choose the folder Copilot may work in",
            Multiselect = false
        };

        if (dialog.ShowDialog(this) != true)
        {
            return;
        }

        _approvedWorkspace = Path.GetFullPath(dialog.FolderName);
        WorkspacePathInput.Text = _approvedWorkspace;
        if (_hostConfiguration is not null)
        {
            _hostConfiguration = _hostConfiguration with
            {
                WorkspacePath = _approvedWorkspace
            };
            try
            {
                _configurationStore.Save(_hostConfiguration);
            }
            catch (Exception exception) when (
                exception is IOException or
                UnauthorizedAccessException or
                CryptographicException or
                ArgumentException)
            {
                AppendLog($"Could not save the selected workspace: {exception.Message}");
            }
        }

        AppendLog($"Approved workspace: {_approvedWorkspace}");
        UpdateHostStatus();
        StartPollingIfReady();
    }

    private async void RegisterHostButton_Click(object sender, RoutedEventArgs e)
    {
        if (_hostConfiguration is not null)
        {
            AppendLog("This host is already registered. Generate a new pairing code instead.");
            return;
        }

        var relayUrl = RelayUrlInput.Text.Trim();
        RegisterHostButton.IsEnabled = false;
        HostStatusText.Text = "Registering with relay…";
        try
        {
            var normalizedUrl = RelayHostClient.NormalizeRelayUrl(relayUrl);
            var registration = await RelayHostClient.RegisterAsync(
                normalizedUrl,
                CancellationToken.None);
            var configuration = new HostConfiguration(
                normalizedUrl,
                registration.HostToken,
                _approvedWorkspace);
            _configurationStore.Save(configuration);
            ActivateHostConfiguration(configuration);
            ShowPairingCode(registration.PairingCode, registration.PairingExpiresAt);
            AppendLog("Windows host registered. Its token is stored using Windows user encryption.");
            StartPollingIfReady();
        }
        catch (Exception exception) when (
            exception is ArgumentException or
            HttpRequestException or
            IOException or
            UnauthorizedAccessException or
            CryptographicException or
            JsonException or
            InvalidOperationException)
        {
            HostStatusText.Text = "Relay registration failed";
            PairingCodeText.Text = "Check the relay URL and connection, then try again.";
            AppendLog($"Could not register the host: {exception.Message}");
        }
        finally
        {
            RegisterHostButton.IsEnabled = _hostConfiguration is null;
        }
    }

    private async void NewPairingCodeButton_Click(object sender, RoutedEventArgs e)
    {
        if (_relayClient is null)
        {
            AppendLog("Register this host before generating a phone pairing code.");
            return;
        }

        NewPairingCodeButton.IsEnabled = false;
        ShowPairingQrButton.IsEnabled = false;
        _pairingQrCode = null;
        try
        {
            var pairing = await _relayClient.CreatePairingCodeAsync(CancellationToken.None);
            ShowPairingCode(pairing.PairingCode, pairing.PairingExpiresAt);
        }
        catch (Exception exception) when (
            exception is HttpRequestException or IOException or JsonException)
        {
            HostStatusText.Text = "Could not create a pairing code";
            AppendLog($"Could not create a phone pairing code: {exception.Message}");
        }
        finally
        {
            NewPairingCodeButton.IsEnabled = _relayClient is not null;
        }
    }

    private void ShowPairingQrButton_Click(object sender, RoutedEventArgs e)
    {
        if (_pairingQrCode is null)
        {
            return;
        }

        var content = new StackPanel
        {
            Width = 320,
            Margin = new Thickness(20)
        };
        content.Children.Add(new TextBlock
        {
            Text = "In Device Bridge, tap Pair device and scan this QR code. The relay URL and one-time code will be filled in.",
            TextWrapping = TextWrapping.Wrap,
            Margin = new Thickness(0, 0, 0, 12)
        });
        content.Children.Add(new Image
        {
            Source = _pairingQrCode,
            Width = 260,
            Height = 260,
            Stretch = Stretch.Uniform,
            HorizontalAlignment = HorizontalAlignment.Center
        });
        content.Children.Add(new TextBlock
        {
            Text = PairingCodeText.Text,
            TextWrapping = TextWrapping.Wrap,
            Margin = new Thickness(0, 12, 0, 0)
        });

        var dialog = new Window
        {
            Title = "Pair Device Bridge",
            Owner = this,
            Content = content,
            SizeToContent = SizeToContent.WidthAndHeight,
            ResizeMode = ResizeMode.NoResize,
            WindowStartupLocation = WindowStartupLocation.CenterOwner
        };
        dialog.ShowDialog();
    }

    private void OpenCopilotButton_Click(object sender, RoutedEventArgs e)
    {
        if (!TryGetWorkspace(out var workspace))
        {
            return;
        }

        var startInfo = new ProcessStartInfo
        {
            FileName = "powershell.exe",
            WorkingDirectory = workspace,
            UseShellExecute = false,
            CreateNoWindow = false
        };
        startInfo.ArgumentList.Add("-NoLogo");
        startInfo.ArgumentList.Add("-NoProfile");
        startInfo.ArgumentList.Add("-NoExit");
        startInfo.ArgumentList.Add("-Command");
        CopilotCliRunner.McpConfigLease? mcpConfig = null;
        try
        {
            mcpConfig = CopilotCliRunner.CreateMcpConfigLease(
                _hostConfiguration?.RelayUrl,
                _hostConfiguration?.HostToken);
            var command =
                $"copilot --model {CopilotCliRunner.ModelId} --reasoning-effort {CopilotCliRunner.ReasoningEffort}";
            if (mcpConfig is not null)
            {
                var configPath = mcpConfig.Path.Replace("'", "''", StringComparison.Ordinal);
                command += $" --additional-mcp-config '@{configPath}'";
            }
            startInfo.ArgumentList.Add(command);

            var process = Process.Start(startInfo);
            if (process is null)
            {
                throw new InvalidOperationException("PowerShell did not start the Copilot console.");
            }
            if (mcpConfig is not null)
            {
                _ = ReleaseMcpConfigAfterConsoleExitAsync(process, mcpConfig);
                mcpConfig = null;
            }
            else
            {
                process.Dispose();
            }
            AppendLog("Opened a visible Copilot CLI console in the approved workspace.");
        }
        catch (Win32Exception exception)
        {
            mcpConfig?.Dispose();
            AppendLog($"Could not launch PowerShell: {exception.Message}");
        }
        catch (InvalidOperationException exception)
        {
            mcpConfig?.Dispose();
            AppendLog($"Could not launch Copilot: {exception.Message}");
        }
        catch (IOException exception)
        {
            mcpConfig?.Dispose();
            AppendLog($"Could not prepare Copilot's mobile communication config: {exception.Message}");
        }
        catch (ArgumentException exception)
        {
            mcpConfig?.Dispose();
            AppendLog($"Could not prepare Copilot's mobile communication config: {exception.Message}");
        }
    }

    private async void RunPromptButton_Click(object sender, RoutedEventArgs e)
    {
        if (_runCancellation is not null || _isClosing)
        {
            return;
        }
        if (!TryGetWorkspace(out var workspace))
        {
            return;
        }

        var prompt = PromptInput.Text.Trim();
        if (prompt.Length == 0)
        {
            AppendLog("Enter an instruction for Copilot first.");
            return;
        }

        await _copilotGate.WaitAsync();
        if (_isClosing || _runCancellation is not null)
        {
            _copilotGate.Release();
            return;
        }

        _runCancellation = new CancellationTokenSource();
        RunPromptButton.IsEnabled = false;
        CancelRunButton.IsEnabled = true;
        UpdateHostStatus();
        AppendLog($"Starting Copilot with model {CopilotCliRunner.ModelId} and effort {CopilotCliRunner.ReasoningEffort}.");

        try
        {
            var result = await _copilotRunner.RunPromptAsync(
                workspace,
                prompt,
                line => Dispatcher.BeginInvoke(() => AppendLog(line)),
                _runCancellation.Token,
                _hostConfiguration?.RelayUrl,
                _hostConfiguration?.HostToken);
            var completed = result.ExitCode == 0;
            AppendLog(completed
                ? "Copilot task completed."
                : $"Copilot exited with code {result.ExitCode}.");
            await PublishLocalTaskEventAsync(
                completed ? "completed" : "stuck",
                completed ? "Copilot task completed" : "Copilot task stopped",
                completed
                    ? CopilotCliRunner.FormatMobileSummary(result.StandardOutput)
                    : $"Copilot exited with code {result.ExitCode}.");
        }
        catch (OperationCanceledException)
        {
            AppendLog("Copilot task cancelled.");
            await PublishLocalTaskEventAsync(
                "stuck",
                "Copilot task cancelled",
                "The Windows host task was cancelled.");
        }
        catch (IOException exception)
        {
            AppendLog($"Could not run Copilot: {exception.Message}");
            await PublishLocalTaskEventAsync(
                "stuck",
                "Copilot task failed",
                "Copilot could not start or complete the task.");
        }
        catch (Win32Exception exception)
        {
            AppendLog($"Could not start the Copilot process: {exception.Message}");
            await PublishLocalTaskEventAsync(
                "stuck",
                "Copilot task failed",
                "Copilot could not start or complete the task.");
        }
        catch (InvalidOperationException exception)
        {
            AppendLog($"Copilot process failed: {exception.Message}");
            await PublishLocalTaskEventAsync(
                "stuck",
                "Copilot task failed",
                "Copilot could not start or complete the task.");
        }
        catch (ArgumentException exception)
        {
            AppendLog($"Copilot task input was rejected: {exception.Message}");
            await PublishLocalTaskEventAsync(
                "stuck",
                "Copilot task failed",
                "Copilot could not start or complete the task.");
        }
        finally
        {
            _runCancellation.Dispose();
            _runCancellation = null;
            RunPromptButton.IsEnabled = true;
            CancelRunButton.IsEnabled = false;
            UpdateHostStatus();
            _copilotGate.Release();
        }
    }

    private void CancelRunButton_Click(object sender, RoutedEventArgs e)
    {
        _runCancellation?.Cancel();
    }

    private void Window_Closing(object? sender, CancelEventArgs e)
    {
        _isClosing = true;
        _runCancellation?.Cancel();
        _relayPollingCancellation?.Cancel();
    }

    private void CaptureScreenshotButton_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            var png = DesktopScreenshot.Capture();
            ScreenshotStatusText.Text =
                $"Captured {png.Length:N0} bytes in memory. Remote requests are uploaded to the relay.";
            AppendLog("Captured the entire virtual desktop on request; no local image was saved.");
        }
        catch (InvalidOperationException exception)
        {
            ScreenshotStatusText.Text = exception.Message;
            AppendLog($"Screenshot capture failed: {exception.Message}");
        }
        catch (Win32Exception exception)
        {
            ScreenshotStatusText.Text = "Windows could not capture the desktop.";
            AppendLog($"Screenshot capture failed: {exception.Message}");
        }
    }

    private void ViewLiveLogButton_Click(object sender, RoutedEventArgs e)
    {
        if (_liveLogWindow is { IsVisible: true })
        {
            _liveLogWindow.Activate();
            return;
        }

        var logOutput = new TextBox
        {
            Text = OutputLog.Text,
            IsReadOnly = true,
            AcceptsReturn = true,
            TextWrapping = TextWrapping.NoWrap,
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            HorizontalScrollBarVisibility = ScrollBarVisibility.Auto,
            Background = new SolidColorBrush(Color.FromRgb(10, 12, 16)),
            Foreground = new SolidColorBrush(Color.FromRgb(226, 232, 240)),
            CaretBrush = new SolidColorBrush(Color.FromRgb(226, 232, 240)),
            FontFamily = new FontFamily("Consolas"),
            FontSize = 13,
            Padding = new Thickness(12),
            BorderThickness = new Thickness(0)
        };
        var window = new Window
        {
            Title = "Device Bridge - Live Copilot log",
            Owner = this,
            Content = logOutput,
            Width = 900,
            Height = 580,
            MinWidth = 560,
            MinHeight = 360,
            Background = new SolidColorBrush(Color.FromRgb(10, 12, 16)),
            WindowStartupLocation = WindowStartupLocation.CenterOwner
        };
        _liveLogWindow = window;
        _liveLogOutput = logOutput;
        window.Closed += (_, _) =>
        {
            if (ReferenceEquals(_liveLogWindow, window))
            {
                _liveLogWindow = null;
                _liveLogOutput = null;
            }
        };
        window.Show();
        logOutput.CaretIndex = logOutput.Text.Length;
        logOutput.ScrollToEnd();
        AppendLog("Opened the live Copilot activity log.");
    }

    private void LoadHostConfiguration()
    {
        try
        {
            var configuration = _configurationStore.Load();
            if (configuration is null)
            {
                return;
            }

            ActivateHostConfiguration(configuration);
            if (!string.IsNullOrWhiteSpace(configuration.WorkspacePath))
            {
                WorkspacePathInput.Text = configuration.WorkspacePath;
                if (Directory.Exists(configuration.WorkspacePath))
                {
                    _approvedWorkspace = Path.GetFullPath(configuration.WorkspacePath);
                }
            }

            PairingCodeText.Text =
                "Host is registered. Generate a new one-time code to pair another phone.";
            UpdateHostStatus();
            AppendLog("Loaded protected relay configuration.");
            StartPollingIfReady();
        }
        catch (Exception exception) when (
            exception is IOException or
            UnauthorizedAccessException or
            CryptographicException or
            JsonException or
            ArgumentException)
        {
            HostStatusText.Text = "Saved relay setup could not be loaded";
            AppendLog($"Could not load saved relay configuration: {exception.Message}");
        }
    }

    private void ActivateHostConfiguration(HostConfiguration configuration)
    {
        _relayClient?.Dispose();
        _hostConfiguration = configuration;
        _relayClient = new RelayHostClient(configuration.RelayUrl, configuration.HostToken);
        RelayUrlInput.Text = configuration.RelayUrl;
        RelayUrlInput.IsReadOnly = true;
        RegisterHostButton.IsEnabled = false;
        NewPairingCodeButton.IsEnabled = true;
    }

    private void ShowPairingCode(string pairingCode, DateTimeOffset expiresAt)
    {
        PairingCodeText.Text =
            $"Phone pairing code: {pairingCode} · expires {expiresAt.ToLocalTime():g}";
        ShowPairingQrButton.IsEnabled = false;
        _pairingQrCode = null;

        var relayUrl = _hostConfiguration?.RelayUrl;
        if (string.IsNullOrWhiteSpace(relayUrl))
        {
            AppendLog("Could not create a pairing QR code because the relay URL is unavailable.");
            return;
        }

        var payload = JsonSerializer.Serialize(new
        {
            type = PairingQrType,
            version = 1,
            relayUrl,
            pairingCode
        });

        try
        {
            using var generator = new QRCodeGenerator();
            using var qrData = generator.CreateQrCode(payload, QRCodeGenerator.ECCLevel.Q);
            using var qrCode = new PngByteQRCode(qrData);
            var png = qrCode.GetGraphic(8);
            using var stream = new MemoryStream(png);
            var image = new BitmapImage();
            image.BeginInit();
            image.CacheOption = BitmapCacheOption.OnLoad;
            image.StreamSource = stream;
            image.EndInit();
            image.Freeze();

            _pairingQrCode = image;
            ShowPairingQrButton.IsEnabled = true;
        }
        catch (Exception exception) when (
            exception is ArgumentException or InvalidOperationException or NotSupportedException)
        {
            PairingCodeText.Text += " · QR unavailable; enter the URL and code manually.";
            AppendLog($"Could not create the pairing QR code: {exception.Message}");
        }
    }

    private void StartPollingIfReady()
    {
        if (_relayClient is null ||
            _hostConfiguration is null ||
            string.IsNullOrWhiteSpace(_approvedWorkspace) ||
            !Directory.Exists(_approvedWorkspace) ||
            _relayPollingCancellation is not null)
        {
            return;
        }

        _relayPollingCancellation = new CancellationTokenSource();
        _ = PollRelayCommandsAsync(
            _relayClient,
            _relayPollingCancellation.Token);
        UpdateHostStatus();
        AppendLog("Relay command polling is active.");
    }

    private async Task PollRelayCommandsAsync(
        RelayHostClient relayClient,
        CancellationToken cancellationToken)
    {
        try
        {
            while (!cancellationToken.IsCancellationRequested)
            {
                try
                {
                    HostCommand? command;
                    await _copilotGate.WaitAsync(cancellationToken);
                    try
                    {
                        command = await relayClient.GetNextCommandAsync(cancellationToken);
                        if (command is not null)
                        {
                            await ProcessRemoteCommandAsync(
                                relayClient,
                                command,
                                cancellationToken);
                        }
                    }
                    finally
                    {
                        _copilotGate.Release();
                    }

                    if (command is null)
                    {
                        await Task.Delay(CommandPollInterval, cancellationToken);
                    }
                }
                catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
                {
                    await Dispatcher.InvokeAsync(() =>
                    {
                        HostStatusText.Text = "Relay request timed out; retrying";
                        AppendLog("Relay polling timed out; the host will retry.");
                    });
                    await Task.Delay(RelayRetryInterval, cancellationToken);
                }
                catch (Exception exception) when (
                    exception is HttpRequestException or
                    IOException or
                    JsonException or
                    InvalidOperationException)
                {
                    await Dispatcher.InvokeAsync(() =>
                    {
                        HostStatusText.Text = "Relay temporarily unavailable";
                        AppendLog($"Relay polling failed; retrying: {exception.Message}");
                    });
                    await Task.Delay(RelayRetryInterval, cancellationToken);
                }
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
        }
    }

    private async Task ProcessRemoteCommandAsync(
        RelayHostClient relayClient,
        HostCommand command,
        CancellationToken cancellationToken)
    {
        switch (command.Kind)
        {
            case "copilot":
                await RunRemoteCopilotAsync(relayClient, command, cancellationToken);
                break;
            case "screenshot":
                await CaptureAndUploadScreenshotAsync(relayClient, command, cancellationToken);
                break;
            default:
                await relayClient.SubmitCommandResultAsync(
                    command.Id,
                    "failed",
                    "The Windows host does not support this command type.",
                    CancellationToken.None);
                break;
        }
    }

    private async Task RunRemoteCopilotAsync(
        RelayHostClient relayClient,
        HostCommand command,
        CancellationToken hostCancellationToken)
    {
        var workspace = _approvedWorkspace;
        if (string.IsNullOrWhiteSpace(workspace) || !Directory.Exists(workspace))
        {
            await relayClient.SubmitCommandResultAsync(
                command.Id,
                "failed",
                "Choose a valid Windows workspace before sending remote tasks.",
                CancellationToken.None);
            return;
        }

        var configuration = _hostConfiguration
            ?? throw new InvalidOperationException("Relay configuration disappeared.");
        var sessionLabel = command.SessionId is { Length: >= 8 } sessionId
            ? sessionId[..8]
            : "new";
        using var runCancellation =
            CancellationTokenSource.CreateLinkedTokenSource(hostCancellationToken);
        _runCancellation = runCancellation;
        await Dispatcher.InvokeAsync(() =>
        {
            RunPromptButton.IsEnabled = false;
            CancelRunButton.IsEnabled = true;
            HostStatusText.Text = "Running a Copilot task from the phone";
            AppendLog(
                $"Received a phone task for the approved workspace: {workspace} (session {sessionLabel}).");
            AppendLog($"Starting or resuming Copilot session {sessionLabel}.");
        });

        var status = "failed";
        var summary = "Copilot could not complete the task. Check the Windows host log.";
        try
        {
            var result = await _copilotRunner.RunPromptAsync(
                workspace,
                command.Instruction ?? string.Empty,
                line => Dispatcher.BeginInvoke(() => AppendLog($"Remote {line}")),
                runCancellation.Token,
                configuration.RelayUrl,
                configuration.HostToken,
                command.SessionId);
            status = result.ExitCode == 0 ? "completed" : "failed";
            summary = result.ExitCode == 0
                ? CopilotCliRunner.FormatMobileSummary(result.StandardOutput)
                : $"Copilot exited with code {result.ExitCode}. Check the Windows host log.";
            AppendLog(result.ExitCode == 0
                ? $"Phone task completed in Copilot session {sessionLabel}."
                : $"Phone task failed with exit code {result.ExitCode}.");
        }
        catch (OperationCanceledException) when (runCancellation.IsCancellationRequested)
        {
            summary = "Copilot task was cancelled on the Windows host.";
        }
        catch (Exception exception) when (
            exception is ArgumentException or
            IOException or
            Win32Exception or
            InvalidOperationException)
        {
            await Dispatcher.InvokeAsync(() =>
                AppendLog($"Remote Copilot task failed: {exception.Message}"));
        }
        finally
        {
            _runCancellation = null;
            await Dispatcher.InvokeAsync(() =>
            {
                RunPromptButton.IsEnabled = true;
                CancelRunButton.IsEnabled = false;
                UpdateHostStatus();
            });
        }

        await relayClient.SubmitCommandResultAsync(
            command.Id,
            status,
            summary,
            CancellationToken.None);
    }

    private async Task CaptureAndUploadScreenshotAsync(
        RelayHostClient relayClient,
        HostCommand command,
        CancellationToken cancellationToken)
    {
        try
        {
            var png = await Dispatcher.InvokeAsync(DesktopScreenshot.Capture);
            await relayClient.UploadScreenshotAsync(
                command.Id,
                png,
                cancellationToken);
            await Dispatcher.InvokeAsync(() =>
            {
                HostStatusText.Text = "Screenshot uploaded to the paired phone";
                ScreenshotStatusText.Text = $"Uploaded {png.Length:N0} bytes to the relay.";
                AppendLog("Captured and uploaded a requested full-desktop screenshot.");
            });
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            await relayClient.SubmitCommandResultAsync(
                command.Id,
                "failed",
                "Screenshot request was cancelled on the Windows host.",
                CancellationToken.None);
        }
        catch (Exception exception) when (
            exception is HttpRequestException or
            IOException or
            Win32Exception or
            InvalidOperationException)
        {
            await Dispatcher.InvokeAsync(() =>
            {
                ScreenshotStatusText.Text = "Windows could not capture or upload the screenshot.";
                AppendLog($"Screenshot request failed: {exception.Message}");
            });
            await relayClient.SubmitCommandResultAsync(
                command.Id,
                "failed",
                "Screenshot could not be captured or uploaded. Check the Windows host log.",
                CancellationToken.None);
        }
    }

    private async Task PublishLocalTaskEventAsync(
        string kind,
        string title,
        string summary)
    {
        if (_relayClient is null)
        {
            return;
        }

        try
        {
            await _relayClient.SendEventAsync(
                kind,
                title,
                summary,
                CancellationToken.None);
        }
        catch (Exception exception) when (
            exception is HttpRequestException or IOException or JsonException)
        {
            AppendLog($"Could not send the mobile task update: {exception.Message}");
        }
    }

    private static async Task ReleaseMcpConfigAfterConsoleExitAsync(
        Process process,
        CopilotCliRunner.McpConfigLease mcpConfig)
    {
        using (process)
        {
            try
            {
                await process.WaitForExitAsync();
            }
            finally
            {
                mcpConfig.Dispose();
            }
        }
    }

    private bool TryGetWorkspace(out string workspace)
    {
        workspace = _approvedWorkspace ?? string.Empty;
        if (workspace.Length == 0 || !Directory.Exists(workspace))
        {
            AppendLog("Choose an existing workspace before starting Copilot.");
            return false;
        }

        return true;
    }

    private void UpdateHostStatus()
    {
        if (_hostConfiguration is null)
        {
            HostStatusText.Text = "Relay not configured";
        }
        else if (string.IsNullOrWhiteSpace(_approvedWorkspace) ||
                 !Directory.Exists(_approvedWorkspace))
        {
            HostStatusText.Text = "Relay connected; choose a workspace";
        }
        else if (_runCancellation is not null)
        {
            HostStatusText.Text = "Copilot task is running";
        }
        else
        {
            HostStatusText.Text = "Relay connected; waiting for phone tasks";
        }
    }

    private void AppendLog(string message)
    {
        if (!Dispatcher.CheckAccess())
        {
            _ = Dispatcher.BeginInvoke(new Action(() => AppendLog(message)));
            return;
        }

        var line = $"[{DateTime.Now:HH:mm:ss}] {message}{Environment.NewLine}";
        AppendLogEntry(OutputLog, line);
        if (_liveLogOutput is not null)
        {
            AppendLogEntry(_liveLogOutput, line);
        }
    }

    private static void AppendLogEntry(TextBox output, string line)
    {
        output.AppendText(line);
        if (output.Text.Length > MaxLogCharacters)
        {
            var startIndex = output.Text.Length - MaxLogCharacters;
            var nextLine = output.Text.IndexOf(
                Environment.NewLine,
                startIndex,
                StringComparison.Ordinal);
            output.Text = nextLine >= 0
                ? output.Text[(nextLine + Environment.NewLine.Length)..]
                : output.Text[startIndex..];
        }

        output.CaretIndex = output.Text.Length;
        output.ScrollToEnd();
    }
}
