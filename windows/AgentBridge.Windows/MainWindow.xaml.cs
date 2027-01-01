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
    private enum RelayStatusState
    {
        Unknown,
        Connected,
        Unavailable,
        Error
    }

    private static readonly TimeSpan CommandPollInterval = TimeSpan.FromSeconds(2);
    private static readonly TimeSpan RelayRetryInterval = TimeSpan.FromSeconds(5);
    private static readonly TimeSpan HostStatusPollInterval = TimeSpan.FromSeconds(10);
    private static readonly TimeSpan DesktopQuestionPollInterval = TimeSpan.FromMilliseconds(500);
    private const string PairingQrType = "device-bridge-pairing";
    private const int MaxLogCharacters = 500_000;
    private const int DesktopQuestionTimeoutSeconds = 1800;
    private const int MaxDesktopTurns = 20;
    private const int DesktopSnapshotAttempts = 8;
    private static readonly TimeSpan DesktopSnapshotRetryDelay = TimeSpan.FromMilliseconds(100);

    private readonly CopilotCliRunner _copilotRunner = new();
    private readonly OpenAiDesktopPlanner _openAiDesktopPlanner = new();
    private readonly HostConfigurationStore _configurationStore = new();
    private readonly SemaphoreSlim _copilotGate = new(1, 1);
    private CancellationTokenSource? _runCancellation;
    private CancellationTokenSource? _relayPollingCancellation;
    private CancellationTokenSource? _relayStatusCancellation;
    private RelayHostClient? _relayClient;
    private HostConfiguration? _hostConfiguration;
    private string? _approvedWorkspace;
    private RelayStatusState _relayStatusState;
    private bool? _relaySupportsScreenshotOnly;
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
            UpdateHostStatus();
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
            Text = "In Device Bridge, tap Pair device and scan this QR code to pair automatically.",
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

    private async void OpenCopilotButton_Click(object sender, RoutedEventArgs e)
    {
        if (!TryGetWorkspace(out var workspace))
        {
            return;
        }

        var startInfo = new ProcessStartInfo
        {
            FileName = "pwsh.exe",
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
            var configuration = _hostConfiguration;
            string? mcpToken = null;
            if (configuration is not null)
            {
                var relayClient = _relayClient
                    ?? throw new InvalidOperationException("Relay configuration is unavailable.");
                var capability = await relayClient.CreateMcpCapabilityAsync(
                    null,
                    CancellationToken.None);
                mcpToken = capability.Token;
            }

            mcpConfig = CopilotCliRunner.CreateMcpConfigLease(
                configuration?.RelayUrl,
                mcpToken);
            startInfo.Environment.Remove("OPENAI_API_KEY");
            var command =
                $"copilot --model {CopilotCliRunner.ModelId} --reasoning-effort {CopilotCliRunner.ReasoningEffort} --secret-env-vars=OPENAI_API_KEY";
            if (mcpConfig is not null)
            {
                var configPath = mcpConfig.Path.Replace("'", "''", StringComparison.Ordinal);
                command += $" --additional-mcp-config '@{configPath}'";
            }
            startInfo.ArgumentList.Add(command);

            var process = Process.Start(startInfo);
            if (process is null)
            {
                throw new InvalidOperationException("PowerShell 7 did not start the Copilot console.");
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
            AppendLog($"Could not launch PowerShell 7: {exception.Message}");
        }
        catch (InvalidOperationException exception)
        {
            mcpConfig?.Dispose();
            AppendLog($"Could not launch Copilot: {exception.Message}");
        }
        catch (HttpRequestException exception)
        {
            mcpConfig?.Dispose();
            AppendLog($"Could not create Copilot's mobile communication capability: {exception.Message}");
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

        var copilotPrompt = PrepareCopilotPrompt(prompt);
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
            var configuration = _hostConfiguration;
            HostMcpCapability? capability = null;
            if (configuration is not null)
            {
                var relayClient = _relayClient
                    ?? throw new InvalidOperationException("Relay configuration is unavailable.");
                capability = await relayClient.CreateMcpCapabilityAsync(
                    null,
                    _runCancellation.Token);
            }

            var result = await _copilotRunner.RunPromptAsync(
                workspace,
                copilotPrompt,
                line => Dispatcher.BeginInvoke(() => AppendLog(line)),
                _runCancellation.Token,
                configuration?.RelayUrl,
                capability?.Token);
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
        catch (HttpRequestException exception)
        {
            AppendLog($"Could not connect to the relay for Copilot: {exception.Message}");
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
        _relayStatusCancellation?.Cancel();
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
        StartRelayStatusPolling();
    }

    private void StartRelayStatusPolling()
    {
        if (_relayClient is null || _relayStatusCancellation is not null)
        {
            return;
        }

        _relayStatusCancellation = new CancellationTokenSource();
        _ = PollRelayStatusAsync(_relayClient, _relayStatusCancellation.Token);
    }

    private async Task PollRelayStatusAsync(
        RelayHostClient relayClient,
        CancellationToken cancellationToken)
    {
        while (!cancellationToken.IsCancellationRequested)
        {
            try
            {
                var status = await relayClient.GetHostStatusAsync(cancellationToken);
                await Dispatcher.InvokeAsync(() =>
                {
                    _relayStatusState = RelayStatusState.Connected;
                    _relaySupportsScreenshotOnly = true;
                    UpdatePairedPhoneStatus(status.MobileDevices);
                    UpdateHostStatus();
                    StartPollingIfReady();
                });
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                break;
            }
            catch (OperationCanceledException)
            {
                await Dispatcher.InvokeAsync(() =>
                {
                    _relayStatusState = RelayStatusState.Unavailable;
                    PairedPhoneStatusText.Text = "Phone status could not be refreshed; request timed out.";
                    UpdateHostStatus();
                    AppendLog("Relay status request timed out; the host will retry.");
                });
            }
            catch (Exception exception) when (
                exception is HttpRequestException or
                IOException or
                JsonException or
                InvalidOperationException)
            {
                await Dispatcher.InvokeAsync(() =>
                {
                    if (exception is HttpRequestException httpException &&
                        httpException.StatusCode == System.Net.HttpStatusCode.NotFound)
                    {
                        var statusEndpointWasPreviouslySupported =
                            _relaySupportsScreenshotOnly != false;
                        _relayStatusState = RelayStatusState.Connected;
                        _relaySupportsScreenshotOnly = false;
                        PairedPhoneStatusText.Text =
                            "Phone status is unavailable; update the relay to enable it.";
                        UpdateHostStatus();
                        StartPollingIfReady();
                        if (statusEndpointWasPreviouslySupported)
                        {
                            AppendLog("Relay phone-status endpoint is missing; update the relay.");
                        }

                        return;
                    }

                    _relayStatusState = GetRelayStatusState(exception);
                    PairedPhoneStatusText.Text = "Phone status could not be refreshed.";
                    UpdateHostStatus();
                    AppendLog($"Could not refresh relay status; retrying: {exception.Message}");
                });
            }

            try
            {
                await Task.Delay(HostStatusPollInterval, cancellationToken);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                break;
            }
        }
    }

    private void UpdatePairedPhoneStatus(IReadOnlyList<PairedDeviceStatus> devices)
    {
        if (devices.Count == 0)
        {
            PairedPhoneStatusText.Text = "No phone is paired.";
            return;
        }

        var activePhones = devices
            .Where(device => device.Online)
            .Select(device => device.DeviceName)
            .ToArray();
        var inactiveCount = devices.Count - activePhones.Length;
        var pairedLabel = devices.Count == 1
            ? "paired registration"
            : "paired registrations";
        var inactiveLabel = inactiveCount == 1
            ? "inactive paired registration"
            : "inactive paired registrations";
        if (activePhones.Length > 0)
        {
            var inactiveSummary = inactiveCount == 0
                ? $"; {devices.Count} {pairedLabel}"
                : $"; {inactiveCount} {inactiveLabel}";
            PairedPhoneStatusText.Text =
                $"Phone app active: {string.Join(", ", activePhones)}{inactiveSummary}";
            return;
        }

        var lastSeen = devices
            .Where(device => device.LastSeenAt.HasValue)
            .Select(device => device.LastSeenAt!.Value)
            .DefaultIfEmpty()
            .Max();
        PairedPhoneStatusText.Text = lastSeen == default
            ? $"{devices.Count} {pairedLabel}; none currently active or checked in."
            : $"{devices.Count} {pairedLabel}; none currently active. Last seen {lastSeen.ToLocalTime():g}.";
    }

    private async void ManagePairedPhonesButton_Click(object sender, RoutedEventArgs e)
    {
        var relayClient = _relayClient;
        if (relayClient is null)
        {
            MessageBox.Show(
                this,
                "Connect this Windows host to the relay before managing paired phones.",
                "Device Bridge",
                MessageBoxButton.OK,
                MessageBoxImage.Information);
            return;
        }

        ManagePairedPhonesButton.IsEnabled = false;
        try
        {
            var status = await relayClient.GetHostStatusAsync(CancellationToken.None);
            ShowPairedPhonesDialog(relayClient, status.MobileDevices);
        }
        catch (Exception exception) when (
            exception is HttpRequestException or
            IOException or
            JsonException or
            InvalidOperationException or
            OperationCanceledException)
        {
            AppendLog($"Could not load paired phones: {exception.Message}");
            MessageBox.Show(
                this,
                $"Could not load paired phones. {exception.Message}",
                "Device Bridge",
                MessageBoxButton.OK,
                MessageBoxImage.Error);
        }
        finally
        {
            ManagePairedPhonesButton.IsEnabled =
                _relayClient is not null && _relayStatusState == RelayStatusState.Connected;
        }
    }

    private void ShowPairedPhonesDialog(
        RelayHostClient relayClient,
        IReadOnlyList<PairedDeviceStatus> pairedDevices)
    {
        var dialog = new Window
        {
            Title = "Manage paired phones",
            Width = 600,
            Height = 430,
            Owner = this,
            WindowStartupLocation = WindowStartupLocation.CenterOwner,
            ResizeMode = ResizeMode.CanResize,
            Background = Brushes.White
        };
        var root = new DockPanel { Margin = new Thickness(18) };
        var explanation = new TextBlock
        {
            Text = "Inactive registrations still count toward the three-phone limit. Remove only devices you no longer use.",
            TextWrapping = TextWrapping.Wrap,
            Foreground = new SolidColorBrush(Color.FromRgb(102, 113, 138)),
            Margin = new Thickness(0, 0, 0, 12)
        };
        DockPanel.SetDock(explanation, Dock.Top);
        root.Children.Add(explanation);

        var buttons = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            HorizontalAlignment = HorizontalAlignment.Right,
            Margin = new Thickness(0, 12, 0, 0)
        };
        var disconnectButton = new Button
        {
            Content = "Disconnect selected phone",
            MinWidth = 180,
            Padding = new Thickness(10, 6, 10, 6),
            IsEnabled = false,
            Margin = new Thickness(0, 0, 8, 0)
        };
        var closeButton = new Button
        {
            Content = "Close",
            MinWidth = 80,
            Padding = new Thickness(10, 6, 10, 6),
            IsDefault = true,
            IsCancel = true
        };
        buttons.Children.Add(disconnectButton);
        buttons.Children.Add(closeButton);
        DockPanel.SetDock(buttons, Dock.Bottom);
        root.Children.Add(buttons);

        var deviceList = new ListBox
        {
            BorderBrush = new SolidColorBrush(Color.FromRgb(226, 230, 238)),
            BorderThickness = new Thickness(1),
            HorizontalContentAlignment = HorizontalAlignment.Stretch
        };
        root.Children.Add(deviceList);
        dialog.Content = root;

        var currentDevices = pairedDevices.ToList();
        void RefreshDeviceList()
        {
            deviceList.Items.Clear();
            if (currentDevices.Count == 0)
            {
                deviceList.Items.Add(new ListBoxItem
                {
                    Content = "No paired phones.",
                    IsEnabled = false,
                    Padding = new Thickness(10)
                });
                disconnectButton.IsEnabled = false;
                return;
            }

            foreach (var device in currentDevices)
            {
                var pairedAt = device.CreatedAt.HasValue
                    ? device.CreatedAt.Value.ToLocalTime().ToString("g")
                    : "unknown";
                var lastSeen = device.LastSeenAt.HasValue
                    ? device.LastSeenAt.Value.ToLocalTime().ToString("g")
                    : "never checked in";
                var status = device.Online ? "Active" : "Inactive";
                var idSuffix = device.DeviceId.Length > 8
                    ? device.DeviceId[^8..]
                    : device.DeviceId;
                var item = new ListBoxItem
                {
                    Content = new TextBlock
                    {
                        Text = $"{device.DeviceName} ({device.Platform}) — {status}\nPaired: {pairedAt} · Last seen: {lastSeen} · ID ...{idSuffix}",
                        TextWrapping = TextWrapping.Wrap
                    },
                    Padding = new Thickness(10),
                    Margin = new Thickness(0, 0, 0, 4),
                    Tag = device
                };
                deviceList.Items.Add(item);
            }
            deviceList.SelectedIndex = -1;
            disconnectButton.IsEnabled = false;
        }

        deviceList.SelectionChanged += (_, _) =>
        {
            disconnectButton.IsEnabled =
                deviceList.SelectedItem is ListBoxItem { Tag: PairedDeviceStatus };
        };
        disconnectButton.Click += async (_, _) =>
        {
            if (deviceList.SelectedItem is not ListBoxItem selectedItem ||
                selectedItem.Tag is not PairedDeviceStatus selectedDevice)
            {
                return;
            }

            var confirmation = MessageBox.Show(
                dialog,
                $"Disconnect {selectedDevice.DeviceName} from this host? It will need to scan a new pairing QR code to reconnect.",
                "Confirm disconnection",
                MessageBoxButton.YesNo,
                MessageBoxImage.Warning);
            if (confirmation != MessageBoxResult.Yes)
            {
                return;
            }

            disconnectButton.IsEnabled = false;
            try
            {
                await relayClient.UnpairMobileDeviceAsync(
                    selectedDevice.DeviceId,
                    CancellationToken.None);
                currentDevices.RemoveAll(
                    device => device.DeviceId == selectedDevice.DeviceId);
                UpdatePairedPhoneStatus(currentDevices);
                RefreshDeviceList();
                AppendLog("Disconnected one paired phone from this host.");
            }
            catch (Exception exception) when (
                exception is HttpRequestException or
                IOException or
                JsonException or
                InvalidOperationException or
                OperationCanceledException)
            {
                AppendLog($"Could not disconnect the selected phone: {exception.Message}");
                MessageBox.Show(
                    dialog,
                    $"Could not disconnect the selected phone. {exception.Message}",
                    "Device Bridge",
                    MessageBoxButton.OK,
                    MessageBoxImage.Error);
            }
            finally
            {
                disconnectButton.IsEnabled =
                    deviceList.SelectedItem is ListBoxItem { Tag: PairedDeviceStatus };
            }
        };

        RefreshDeviceList();
        dialog.Loaded += (_, _) =>
        {
            deviceList.SelectedIndex = -1;
            disconnectButton.IsEnabled = false;
        };
        dialog.ShowDialog();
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
            (!HasValidWorkspace() && _relaySupportsScreenshotOnly != true) ||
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
                        command = await relayClient.GetNextCommandAsync(
                            cancellationToken,
                            screenshotsOnly: !HasValidWorkspace());
                        await Dispatcher.InvokeAsync(() =>
                        {
                            _relayStatusState = RelayStatusState.Connected;
                            UpdateHostStatus();
                        });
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
                        _relayStatusState = RelayStatusState.Unavailable;
                        UpdateHostStatus();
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
                        _relayStatusState = GetRelayStatusState(exception);
                        UpdateHostStatus();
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
            case "desktop":
                await RunRemoteDesktopAsync(relayClient, command, cancellationToken);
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
        var progress = new RelayTaskProgressReporter(
            relayClient,
            command.Id,
            runCancellation.Token,
            message => Dispatcher.BeginInvoke(() => AppendLog(message)),
            () =>
            {
                runCancellation.Cancel();
                Dispatcher.BeginInvoke(() => AppendLog("A stop request was received from the phone."));
            });
        progress.SetPhase("planning", "Starting the Copilot CLI session.");
        try
        {
            var copilotPrompt = PrepareCopilotPrompt(command.Instruction ?? string.Empty);
            var stopwatch = Stopwatch.StartNew();
            AppendLog("Remote Copilot output stream:");
            var capability = await relayClient.CreateMcpCapabilityAsync(
                command.Id,
                runCancellation.Token);
            var result = await _copilotRunner.RunPromptAsync(
                workspace,
                copilotPrompt,
                line => Dispatcher.BeginInvoke(() => AppendLog($"Remote {line}")),
                runCancellation.Token,
                configuration.RelayUrl,
                capability.Token,
                command.SessionId,
                onOutputChunk: (streamName, chunk) =>
                {
                    var streamedChunk = streamName == "ERR"
                        ? $"[stderr] {chunk}"
                        : chunk;
                    progress.AppendOutput(streamedChunk);
                    Dispatcher.BeginInvoke(() => AppendLogChunk(streamedChunk));
                });
            AppendLogChunk(Environment.NewLine);
            AppendLog($"Copilot response arrived in {stopwatch.Elapsed.TotalSeconds:F1}s.");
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
            summary = "Copilot task was cancelled from the Windows host or paired phone.";
        }
        catch (Exception exception) when (
            exception is ArgumentException or
            HttpRequestException or
            IOException or
            Win32Exception or
            InvalidOperationException)
        {
            await Dispatcher.InvokeAsync(() =>
                AppendLog($"Remote Copilot task failed: {exception.Message}"));
        }
        finally
        {
            progress.SetPhase(
                status,
                status == "completed" ? "Copilot task completed." : summary);
            await progress.FlushAsync(CancellationToken.None);
            await progress.DisposeAsync();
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

    private async Task RunRemoteDesktopAsync(
        RelayHostClient relayClient,
        HostCommand command,
        CancellationToken hostCancellationToken)
    {
        if (!await IsDesktopControlEnabledAsync())
        {
            await relayClient.SubmitCommandResultAsync(
                command.Id,
                "failed",
                "Enable desktop control in the Windows host before sending remote desktop tasks.",
                CancellationToken.None);
            return;
        }

        using var runCancellation =
            CancellationTokenSource.CreateLinkedTokenSource(hostCancellationToken);
        _runCancellation = runCancellation;
        await Dispatcher.InvokeAsync(() =>
        {
            RunPromptButton.IsEnabled = false;
            CancelRunButton.IsEnabled = true;
            HostStatusText.Text = "Starting a desktop task";
            AppendLog(
                $"Received a phone desktop-control task. Screenshots will be sent to OpenAI using {OpenAiDesktopPlanner.ModelId}.");
        });

        var status = "failed";
        var summary = "Desktop control did not complete. Check the Windows host log.";
        var autoApproveRemaining = false;
        var textActionGuard = new DesktopTextActionGuard();
        var progress = new RelayTaskProgressReporter(
            relayClient,
            command.Id,
            runCancellation.Token,
            message => Dispatcher.BeginInvoke(() => AppendLog(message)),
            () =>
            {
                runCancellation.Cancel();
                Dispatcher.BeginInvoke(() => AppendLog("A stop request was received from the phone."));
            });
        progress.SetPhase("starting", "Starting the desktop-control task.");
        try
        {
            var instruction = command.Instruction;
            if (string.IsNullOrWhiteSpace(instruction))
            {
                throw new ArgumentException("The phone did not provide a desktop instruction.");
            }

            var previousOutcome = string.Empty;
            var finished = false;
            string? completionSummary = null;
            string? stopReason = null;
            for (var turn = 1; turn <= MaxDesktopTurns; turn++)
            {
                runCancellation.Token.ThrowIfCancellationRequested();
                if (!await IsDesktopControlEnabledAsync())
                {
                    stopReason = "Desktop control was disabled in the Windows host.";
                    break;
                }

                progress.SetPhase("capturing", $"Capturing the desktop before step {turn}/{MaxDesktopTurns}.");
                await Dispatcher.InvokeAsync(
                    () => HostStatusText.Text = $"Capturing desktop · step {turn}/{MaxDesktopTurns}");
                var snapshot = await CaptureStableDesktopSnapshotAsync(runCancellation.Token);

                var captureForActions = snapshot.Capture with { Png = [] };
                var screenshotBytes = snapshot.Capture.Png;
                string actionOutput;
                try
                {
                    var prompt = OpenAiDesktopPlanner.BuildPrompt(
                        instruction,
                        previousOutcome,
                        turn,
                        MaxDesktopTurns,
                        snapshot.Capture,
                        snapshot.Target);
                    progress.SetPhase(
                        "planning",
                        $"Luna is analyzing the screenshot for step {turn}/{MaxDesktopTurns}.");
                    await Dispatcher.InvokeAsync(
                        () => HostStatusText.Text = $"Luna is planning · step {turn}/{MaxDesktopTurns}");
                    var stopwatch = Stopwatch.StartNew();
                    AppendLog($"OpenAI {OpenAiDesktopPlanner.ModelId} output stream · step {turn}:");
                    AppendLog($"OpenAI {OpenAiDesktopPlanner.ModelId} raw response · step {turn}:");
                    actionOutput = await _openAiDesktopPlanner.PlanActionAsync(
                        prompt,
                        screenshotBytes,
                        chunk =>
                        {
                            progress.AppendOutput(chunk);
                            Dispatcher.BeginInvoke(() => AppendLogChunk(chunk));
                        },
                        runCancellation.Token,
                        responseLine =>
                            AppendLogChunk(responseLine + Environment.NewLine));
                    AppendLogChunk(Environment.NewLine);
                    AppendLog($"Luna desktop response arrived in {stopwatch.Elapsed.TotalSeconds:F1}s.");
                }
                finally
                {
                    CryptographicOperations.ZeroMemory(screenshotBytes);
                }

                if (!await Dispatcher.InvokeAsync(
                    () => ActiveWindowMetadataProvider.IsSameForegroundWindow(snapshot.Target)))
                {
                    previousOutcome =
                        "The foreground changed while Luna was analyzing the screenshot. " +
                        "No input was sent; inspect the new screen and do not repeat an app-launch action if the requested app is already open.";
                    progress.AppendAction(
                        "Replanning because the foreground changed during analysis; no input was sent.");
                    progress.SetPhase(
                        "capturing",
                        "The foreground changed while Luna was thinking; checking the new screen.");
                    AppendLog(
                        "The foreground changed while Luna was analyzing. No input was sent; " +
                        "the task will be replanned from a fresh screenshot.");
                    continue;
                }

                var action = DesktopActionParser.Parse(actionOutput, captureForActions);
                DesktopInputController.ValidateAction(action, captureForActions, snapshot.Target);
                if (textActionGuard.ShouldSuppress(action, snapshot.Target))
                {
                    previousOutcome =
                        "No input was sent. The immediately preceding type action already entered " +
                        "the same or overlapping text in this window. Inspect the screenshot and " +
                        "continue with the remaining task; do not retype it.";
                    progress.AppendAction(
                        "Suppressed repeated or overlapping text; no keystrokes were sent.");
                    progress.SetPhase(
                        "capturing",
                        "Repeated typing was blocked; checking the current screen.");
                    AppendLog(
                        "Suppressed an adjacent repeated or overlapping text action in the same window.");
                    continue;
                }

                var actionDescription =
                    DescribeDesktopAction(action, snapshot.Target, captureForActions);
                AppendLog($"Desktop step {turn}: {actionDescription}");
                switch (action.Kind)
                {
                    case DesktopActionKind.Done:
                        if (DesktopSaveCompletionGuard.IsUnresolved(
                                instruction,
                                snapshot.Target.Title))
                        {
                            previousOutcome =
                                "The foreground window title still shows unsaved changes. Use " +
                                "CTRL+S, complete Save As if required, and verify the document is " +
                                "saved before reporting done.";
                            progress.AppendAction(
                                "Ignored a completion response while the document still showed unsaved changes.");
                            progress.SetPhase(
                                "capturing",
                                "The document is still marked unsaved; continuing the task.");
                            AppendLog(
                                "Luna reported completion while the foreground title still indicated unsaved changes.");
                            continue;
                        }

                        completionSummary = action.Summary ?? "Desktop task completed.";
                        finished = true;
                        break;

                    case DesktopActionKind.Ask:
                    {
                        progress.SetPhase("waiting_for_approval", "Luna needs a response before continuing.");
                        await Dispatcher.InvokeAsync(
                            () => HostStatusText.Text = "Waiting for a phone response");
                        var answer = await AskMobileQuestionAsync(
                            relayClient,
                            $"Desktop task question ({turn}/{MaxDesktopTurns})",
                            action.Question ?? "Luna needs clarification to continue.",
                            [
                                new HostQuestionChoice("stop", "Stop desktop task")
                            ],
                            allowsFreeText: true,
                            expectedWindow: null,
                            runCancellation.Token);
                        if (answer.Status != "answered")
                        {
                            stopReason = $"The mobile question was {answer.Status}.";
                            break;
                        }
                        if (answer.ChoiceId == "stop")
                        {
                            stopReason = "You stopped the desktop task from Android.";
                            break;
                        }
                        if (string.IsNullOrWhiteSpace(answer.Text))
                        {
                            throw new InvalidDataException(
                                "The phone answered the desktop question without a text response.");
                        }

                        previousOutcome =
                            $"You asked the user: {JsonSerializer.Serialize(action.Question)}. " +
                            $"The user replied: {JsonSerializer.Serialize(answer.Text)}.";
                        continue;
                    }

                    case DesktopActionKind.Click:
                    case DesktopActionKind.Type:
                    case DesktopActionKind.Press:
                    case DesktopActionKind.Scroll:
                    {
                        progress.SetPhase(
                            autoApproveRemaining ? "executing" : "waiting_for_approval",
                            autoApproveRemaining
                                ? $"Executing approved action: {actionDescription}"
                                : $"Waiting for approval: {actionDescription}");
                        progress.AppendAction($"Proposed: {actionDescription}");
                        await Dispatcher.InvokeAsync(
                            () => HostStatusText.Text = autoApproveRemaining
                                ? $"Executing approved action · step {turn}/{MaxDesktopTurns}"
                                : $"Waiting for phone approval · step {turn}/{MaxDesktopTurns}");

                        if (!autoApproveRemaining)
                        {
                            HostQuestionStatus approval;
                            try
                            {
                                approval = await AskMobileQuestionAsync(
                                    relayClient,
                                    $"Approve desktop action ({turn}/{MaxDesktopTurns})",
                                    BuildDesktopApprovalQuestion(
                                        action,
                                        snapshot.Target,
                                        captureForActions),
                                    [
                                        new HostQuestionChoice("approve", "Approve this action"),
                                        new HostQuestionChoice(
                                            "approve_all",
                                            "Approve all remaining actions"),
                                        new HostQuestionChoice("stop", "Stop desktop task")
                                    ],
                                    allowsFreeText: false,
                                    expectedWindow: snapshot.Target,
                                    runCancellation.Token);
                            }
                            catch (DesktopForegroundChangedException exception)
                            {
                                previousOutcome =
                                    $"{exception.Message} No input was sent. Recheck the new screenshot, " +
                                    "and do not repeat an app-launch action if the requested app is already open.";
                                progress.AppendAction("Replanning because the foreground changed; no input was sent.");
                                progress.SetPhase(
                                    "capturing",
                                    "The foreground changed while waiting; checking the new screen.");
                                AppendLog(
                                    "The proposed action became stale while waiting for phone approval. " +
                                    "No input was sent; the task will be replanned from a fresh screenshot.");
                                continue;
                            }

                            if (approval.Status != "answered")
                            {
                                stopReason =
                                    $"The desktop action approval request was {approval.Status}.";
                                break;
                            }
                            if (approval.ChoiceId == "approve_all")
                            {
                                autoApproveRemaining = true;
                                progress.AppendAction(
                                    "Phone approved all remaining actions for this desktop task.");
                                AppendLog(
                                    "The phone approved all remaining actions for this desktop task.");
                            }
                            else if (approval.ChoiceId != "approve")
                            {
                                stopReason = "You declined or stopped the proposed desktop action.";
                                break;
                            }
                        }
                        if (!await IsDesktopControlEnabledAsync())
                        {
                            stopReason = "Desktop control was disabled before the action could run.";
                            break;
                        }
                        runCancellation.Token.ThrowIfCancellationRequested();

                        try
                        {
                            await Dispatcher.InvokeAsync(() =>
                            {
                                runCancellation.Token.ThrowIfCancellationRequested();
                                if (EnableDesktopControlCheckBox.IsChecked != true)
                                {
                                    throw new InvalidOperationException(
                                        "Desktop control was disabled before the action could run.");
                                }

                                DesktopInputController.Execute(
                                    action,
                                    captureForActions,
                                    snapshot.Target);
                            });
                        }
                        catch (DesktopForegroundChangedException exception)
                        {
                            previousOutcome =
                                $"{exception.Message} No input was sent. Recheck the new screenshot, " +
                                "and do not repeat an app-launch action if the requested app is already open.";
                            progress.AppendAction($"Not executed: {actionDescription}");
                            progress.SetPhase(
                                "capturing",
                                "The foreground changed before execution; checking the new screen.");
                            AppendLog(
                                "The foreground changed before the desktop action could run. " +
                                "No input was sent; the task will be replanned from a fresh screenshot.");
                            continue;
                        }
                        textActionGuard.RecordExecuted(action, snapshot.Target);
                        previousOutcome = autoApproveRemaining
                            ? $"The user approved all remaining actions for this desktop task; Windows executed: {actionDescription}"
                            : $"The user approved this single action and Windows executed it: {actionDescription}";
                        progress.AppendAction($"Executed: {actionDescription}");
                        progress.SetPhase(
                            "verifying",
                            "Action executed; capturing a fresh screenshot to verify the result.");
                        AppendLog($"Approved desktop action executed: {actionDescription}");
                        continue;
                    }

                    default:
                        throw new InvalidDataException("Luna proposed an unsupported desktop action.");
                }

                if (finished || stopReason is not null)
                {
                    break;
                }
            }

            if (finished)
            {
                progress.SetPhase("uploading", "Capturing and uploading the final desktop screenshot.");
                await Dispatcher.InvokeAsync(
                    () => HostStatusText.Text = "Uploading final screenshot to the phone");
                var finalScreenshot = await Dispatcher.InvokeAsync(DesktopScreenshot.Capture);
                try
                {
                    await relayClient.UploadScreenshotAsync(
                        null,
                        finalScreenshot,
                        runCancellation.Token);
                }
                finally
                {
                    CryptographicOperations.ZeroMemory(finalScreenshot);
                }

                status = "completed";
                var resultSummary = completionSummary ?? "Desktop task completed.";
                summary = CopilotCliRunner.FormatMobileSummary(
                    $"{resultSummary}\n\nFinal screenshot uploaded to the paired phone.");
                AppendLog("Final desktop screenshot captured and uploaded to the paired phone.");
            }
            else
            {
                summary = stopReason
                    ?? $"Desktop control reached its {MaxDesktopTurns}-step limit before Luna reported completion.";
                AppendLog(summary);
            }
        }
        catch (OperationCanceledException) when (runCancellation.IsCancellationRequested)
        {
            summary = "The desktop task was cancelled from the Windows host or paired phone.";
            AppendLog(summary);
        }
        catch (OperationCanceledException exception)
        {
            summary = "The desktop task stopped because a relay request timed out.";
            AppendLog($"{summary} {exception.Message}");
        }
        catch (Exception exception) when (
            exception is ArgumentException or
            IOException or
            InvalidDataException or
            HttpRequestException or
            JsonException or
            TimeoutException or
            UnauthorizedAccessException or
            Win32Exception or
            InvalidOperationException)
        {
            summary = CopilotCliRunner.FormatMobileSummary(
                $"Desktop control stopped: {exception.Message}");
            AppendLog(summary);
        }
        finally
        {
            progress.SetPhase(
                status,
                status == "completed" ? "Desktop task completed." : summary);
            await progress.FlushAsync(CancellationToken.None);
            await progress.DisposeAsync();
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
            CopilotCliRunner.FormatMobileSummary(summary),
            CancellationToken.None);
    }

    private async Task<HostQuestionStatus> AskMobileQuestionAsync(
        RelayHostClient relayClient,
        string title,
        string question,
        IReadOnlyList<HostQuestionChoice> choices,
        bool allowsFreeText,
        ActiveWindowMetadata? expectedWindow,
        CancellationToken cancellationToken)
    {
        var created = await relayClient.CreateQuestionAsync(
            title,
            question,
            choices,
            allowsFreeText,
            DesktopQuestionTimeoutSeconds,
            cancellationToken);
        if (string.IsNullOrWhiteSpace(created.RequestId))
        {
            throw new InvalidDataException("The relay created a mobile question without an ID.");
        }

        AppendLog($"Waiting for an Android response to: {title}");
        try
        {
            while (true)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (!await IsDesktopControlEnabledAsync())
                {
                    throw new InvalidOperationException(
                        "Desktop control was disabled while waiting for the Android response.");
                }

                if (expectedWindow is not null &&
                    !await Dispatcher.InvokeAsync(
                        () => ActiveWindowMetadataProvider.IsSameForegroundWindow(expectedWindow)))
                {
                    throw new DesktopForegroundChangedException(
                        "The foreground window changed while waiting for approval. No input was sent.");
                }

                var currentStatus = await relayClient.GetQuestionStatusAsync(
                    created.RequestId,
                    cancellationToken);
                if (currentStatus.Status != "pending")
                {
                    return currentStatus;
                }

                await Task.Delay(DesktopQuestionPollInterval, cancellationToken);
            }
        }
        catch (OperationCanceledException)
        {
            await CancelMobileQuestionAsync(relayClient, created.RequestId);
            throw;
        }
        catch (InvalidDataException)
        {
            await CancelMobileQuestionAsync(relayClient, created.RequestId);
            throw;
        }
        catch (Exception exception) when (
            exception is HttpRequestException or
            IOException or
            JsonException or
            Win32Exception or
            InvalidOperationException)
        {
            await CancelMobileQuestionAsync(relayClient, created.RequestId);
            throw;
        }
    }

    private async Task CancelMobileQuestionAsync(
        RelayHostClient relayClient,
        string requestId)
    {
        try
        {
            await relayClient.CancelQuestionAsync(requestId, CancellationToken.None);
            AppendLog("Cancelled a pending mobile question.");
        }
        catch (Exception exception) when (
            exception is HttpRequestException or
            IOException or
            JsonException or
            InvalidOperationException)
        {
            AppendLog($"Could not cancel the pending mobile question: {exception.Message}");
        }
    }

    private async Task<bool> IsDesktopControlEnabledAsync() =>
        await Dispatcher.InvokeAsync(
            () => EnableDesktopControlCheckBox.IsChecked == true);

    private async Task<(ActiveWindowMetadata Target, DesktopCapture Capture)> CaptureStableDesktopSnapshotAsync(
        CancellationToken cancellationToken)
    {
        for (var attempt = 1; attempt <= DesktopSnapshotAttempts; attempt++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            (ActiveWindowMetadata Target, DesktopCapture Capture, bool IsStable) snapshot;
            try
            {
                snapshot = await Dispatcher.InvokeAsync(() =>
                {
                    var target = ActiveWindowMetadataProvider.CaptureForegroundWindow();
                    var capture = DesktopScreenshot.CaptureWithBounds();
                    try
                    {
                        var isStable = ActiveWindowMetadataProvider.IsSameForegroundWindow(target);
                        return (Target: target, Capture: capture, IsStable: isStable);
                    }
                    catch (Exception exception) when (
                        exception is Win32Exception or InvalidOperationException)
                    {
                        CryptographicOperations.ZeroMemory(capture.Png);
                        throw;
                    }
                });
            }
            catch (Exception exception) when (
                attempt < DesktopSnapshotAttempts &&
                (exception is Win32Exception || exception is InvalidOperationException))
            {
                await Task.Delay(DesktopSnapshotRetryDelay, cancellationToken);
                continue;
            }

            if (snapshot.IsStable)
            {
                return (snapshot.Target, snapshot.Capture);
            }

            CryptographicOperations.ZeroMemory(snapshot.Capture.Png);
            if (attempt < DesktopSnapshotAttempts)
            {
                await Task.Delay(DesktopSnapshotRetryDelay, cancellationToken);
            }
        }

        throw new InvalidOperationException(
            "The foreground window kept changing while the screenshot was captured. Wait for the Start menu or target app to finish opening, then retry.");
    }

    private static string BuildDesktopApprovalQuestion(
        DesktopAction action,
        ActiveWindowMetadata target,
        DesktopCapture capture)
    {
        var reason = action.Reason is { Length: > 0 } value
            ? JsonSerializer.Serialize(value)
            : "No explanation was provided.";
        return $"{DescribeDesktopAction(action, target, capture)}\n" +
            $"Luna's stated reason (untrusted): {reason}\n" +
            "This phone request shows text only, not the screenshot. Approve only if the action is safe and you understand the target. " +
            "Approve all applies to remaining actions in this desktop task only; you can stop the task from the live task card.";
    }

    private static string DescribeDesktopAction(
        DesktopAction action,
        ActiveWindowMetadata target,
        DesktopCapture capture)
    {
        var targetDescription = $"{target.ProcessName} — {target.Title}";
        return action.Kind switch
        {
            DesktopActionKind.Click => DescribeDesktopClick(action, target, capture),
            DesktopActionKind.Type =>
                $"Type exactly {JsonSerializer.Serialize(action.Text)} into {targetDescription}.",
            DesktopActionKind.Press =>
                $"Press {action.Key} in {targetDescription}.",
            DesktopActionKind.Scroll =>
                $"Scroll at screenshot pixel ({action.X},{action.Y}) by {action.Delta} in {targetDescription}.",
            DesktopActionKind.Ask =>
                $"Ask the user: {JsonSerializer.Serialize(action.Question)}",
            DesktopActionKind.Done =>
                $"Report completion: {JsonSerializer.Serialize(action.Summary)}",
            _ => throw new InvalidDataException("Unsupported desktop action.")
        };
    }

    private static string DescribeDesktopClick(
        DesktopAction action,
        ActiveWindowMetadata target,
        DesktopCapture capture)
    {
        var x = checked(capture.VirtualScreenLeft + (action.X ?? 0));
        var y = checked(capture.VirtualScreenTop + (action.Y ?? 0));
        var location = target.ProcessId != Environment.ProcessId && target.Bounds.Contains(x, y)
            ? $"in {target.ProcessName} — {target.Title}"
            : "on the Windows taskbar";
        return $"Click {action.Button} at screenshot pixel ({action.X},{action.Y}) {location}.";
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

    private string PrepareCopilotPrompt(string prompt)
    {
        if (string.IsNullOrWhiteSpace(prompt) ||
            IncludeForegroundWindowMetadataCheckBox.IsChecked != true)
        {
            return prompt;
        }

        try
        {
            var metadata = ActiveWindowMetadataProvider.CaptureForegroundWindow();
            var copilotPrompt = ActiveWindowMetadataProvider.AddToPrompt(prompt, metadata);
            if (copilotPrompt.Length > CopilotCliRunner.MaxPromptLength)
            {
                AppendLog(
                    "Foreground-window metadata was not attached because it would exceed Copilot's prompt limit.");
                return prompt;
            }

            AppendLog(
                $"Attached foreground-window metadata: {metadata.ProcessName} - {metadata.Title}");
            return copilotPrompt;
        }
        catch (Win32Exception exception)
        {
            AppendLog($"Could not capture foreground-window metadata: {exception.Message}. Continuing without it.");
            return prompt;
        }
        catch (InvalidOperationException exception)
        {
            AppendLog($"Could not capture foreground-window metadata: {exception.Message}. Continuing without it.");
            return prompt;
        }
    }

    private bool HasValidWorkspace() =>
        !string.IsNullOrWhiteSpace(_approvedWorkspace) &&
        Directory.Exists(_approvedWorkspace);

    private static RelayStatusState GetRelayStatusState(Exception exception) =>
        exception switch
        {
            HttpRequestException { StatusCode: not null } => RelayStatusState.Error,
            JsonException or InvalidDataException or InvalidOperationException =>
                RelayStatusState.Error,
            _ => RelayStatusState.Unavailable
        };

    private void UpdateHostStatus()
    {
        ManagePairedPhonesButton.IsEnabled =
            _relayClient is not null && _relayStatusState == RelayStatusState.Connected;
        if (_hostConfiguration is null)
        {
            HostStatusText.Text = "Relay not configured";
        }
        else if (_relayStatusState == RelayStatusState.Unknown)
        {
            HostStatusText.Text = "Checking relay connection…";
        }
        else if (_relayStatusState == RelayStatusState.Unavailable)
        {
            HostStatusText.Text = "Relay unavailable; retrying";
        }
        else if (_relayStatusState == RelayStatusState.Error)
        {
            HostStatusText.Text = "Relay responded with an error; check host setup";
        }
        else if (!HasValidWorkspace())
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

    private void AppendLogChunk(string text)
    {
        if (!Dispatcher.CheckAccess())
        {
            _ = Dispatcher.BeginInvoke(new Action(() => AppendLogChunk(text)));
            return;
        }

        AppendLogEntry(OutputLog, text);
        if (_liveLogOutput is not null)
        {
            AppendLogEntry(_liveLogOutput, text);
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
