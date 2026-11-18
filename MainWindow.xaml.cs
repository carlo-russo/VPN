using System.ComponentModel;
using System.IO;
using System.Net.Mail;
using System.Security;
using System.Text.Json;
using System.Windows;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using Forms = System.Windows.Forms;
using Color = System.Windows.Media.Color;
using NMUVpn.Models;
using NMUVpn.Services;

namespace NMUVpn;

public partial class MainWindow : Window
{
    private static readonly TimeSpan[] RetryDelays =
    [
        TimeSpan.FromSeconds(4),
        TimeSpan.FromSeconds(10)
    ];

    private readonly bool _startHidden;
    private readonly VpnConnectionService _vpnConnection = new();
    private readonly UserSettingsStore _settingsStore = new();
    private readonly WindowsStartupManager _startupManager = new();
    private readonly DispatcherTimer _connectionMonitor = new()
    {
        Interval = TimeSpan.FromSeconds(25)
    };

    private UserSettings _settings = new();
    private Forms.NotifyIcon? _trayIcon;
    private bool _isConfigured;
    private bool _isEditingCredentials;
    private bool _isBusy;
    private bool _isConnected;
    private bool _hasConnectedOnce;
    private bool _wantsConnection;
    private bool _failureNotified;
    private bool _settingsLoaded;
    private bool _allowClose;
    private CancellationTokenSource? _connectionCancellation;

    public MainWindow(bool startHidden)
    {
        InitializeComponent();
        _startHidden = startHidden;
        _connectionMonitor.Tick += ConnectionMonitor_Tick;
    }

    private async void Window_Loaded(object sender, RoutedEventArgs e)
    {
        InitializeTrayIcon();

        try
        {
            _settings = _settingsStore.Load();
        }
        catch (IOException exception)
        {
            SetStatus("Settings could not be read", exception.Message, StatusTone.Error);
            return;
        }
        catch (UnauthorizedAccessException exception)
        {
            SetStatus("Settings could not be read", exception.Message, StatusTone.Error);
            return;
        }
        catch (JsonException exception)
        {
            SetStatus("Settings file is invalid", exception.Message, StatusTone.Error);
            return;
        }

        _isConfigured = !string.IsNullOrWhiteSpace(_settings.Email);
        _settingsLoaded = true;
        EmailTextBox.Text = _settings.Email;
        RunAtSignInCheckBox.IsChecked = _startupManager.IsEnabled();
        UpdateAccountPanels();

        if (!_isConfigured)
        {
            if (_startHidden)
            {
                Show();
                Activate();
            }

            return;
        }

        _wantsConnection = true;
        _connectionMonitor.Start();
        if (_startHidden)
        {
            Hide();
        }

        await ConnectWithRetriesAsync(false);
    }

    private void InitializeTrayIcon()
    {
        if (_trayIcon is not null)
        {
            return;
        }

        var menu = new Forms.ContextMenuStrip();
        menu.Items.Add("Open NMU VPN", null, (_, _) => Dispatcher.BeginInvoke(new Action(ShowWindow)));
        menu.Items.Add("Connect now", null, async (_, _) => await ConnectFromTrayAsync());
        menu.Items.Add("Disconnect", null, async (_, _) => await DisconnectFromTrayAsync());
        menu.Items.Add(new Forms.ToolStripSeparator());
        menu.Items.Add("Exit NMU VPN", null, async (_, _) => await ExitFromTrayAsync());

        _trayIcon = new Forms.NotifyIcon
        {
            Icon = System.Drawing.SystemIcons.Application,
            Text = "NMU VPN",
            ContextMenuStrip = menu,
            Visible = true
        };
        _trayIcon.DoubleClick += (_, _) => Dispatcher.BeginInvoke(new Action(ShowWindow));
    }

    private void UpdateAccountPanels()
    {
        AccountEmailText.Text = _settings.Email;
        AccountPanel.Visibility = _isConfigured && !_isEditingCredentials
            ? Visibility.Visible
            : Visibility.Collapsed;
        SetupPanel.Visibility = !_isConfigured || _isEditingCredentials
            ? Visibility.Visible
            : Visibility.Collapsed;
        SetupHeading.Text = _isConfigured ? "Update your sign-in" : "Your student sign-in";
        SaveLoginButton.Content = _isConfigured ? "Save sign-in & reconnect" : "Save sign-in & connect";
        CancelEditButton.Visibility = _isConfigured && _isEditingCredentials
            ? Visibility.Visible
            : Visibility.Collapsed;
    }

    private async void SaveLoginButton_Click(object sender, RoutedEventArgs e)
    {
        var email = EmailTextBox.Text.Trim();
        if (!MailAddress.TryCreate(email, out _))
        {
            SetStatus("Check your student email", "Enter a valid student email address.", StatusTone.Error);
            EmailTextBox.Focus();
            return;
        }

        var password = PasswordInput.SecurePassword;
        if (password.Length == 0)
        {
            password.Dispose();
            SetStatus("Password required", "Enter your student password to save the VPN sign-in.", StatusTone.Error);
            PasswordInput.Focus();
            return;
        }

        SetBusy(true);
        SetStatus("Saving your sign-in", "Windows is setting up the NMU VPN profile.", StatusTone.Working);

        try
        {
            await _vpnConnection.EnsureProfileConfiguredAsync();
            _vpnConnection.SaveCredentials(email, password);
        }
        catch (VpnOperationException exception)
        {
            SetStatus("Sign-in could not be saved", exception.Message, StatusTone.Error);
            SetBusy(false);
            return;
        }
        finally
        {
            password.Dispose();
        }

        _settings.Email = email;
        try
        {
            _settingsStore.Save(_settings);
        }
        catch (IOException exception)
        {
            SetStatus("Sign-in saved, but app settings could not be written", exception.Message, StatusTone.Error);
            SetBusy(false);
            return;
        }
        catch (UnauthorizedAccessException exception)
        {
            SetStatus("Sign-in saved, but app settings could not be written", exception.Message, StatusTone.Error);
            SetBusy(false);
            return;
        }
        catch (JsonException exception)
        {
            SetStatus("Sign-in saved, but app settings could not be written", exception.Message, StatusTone.Error);
            SetBusy(false);
            return;
        }

        _isConfigured = true;
        _isEditingCredentials = false;
        _settingsLoaded = true;
        _wantsConnection = true;
        PasswordInput.Clear();
        UpdateAccountPanels();
        _connectionMonitor.Start();

        try
        {
            _startupManager.SetEnabled(RunAtSignInCheckBox.IsChecked == true);
        }
        catch (UnauthorizedAccessException exception)
        {
            SetStatus("Sign-in saved; startup setting could not be applied", exception.Message, StatusTone.Error);
        }
        catch (InvalidOperationException exception)
        {
            SetStatus("Sign-in saved; startup setting could not be applied", exception.Message, StatusTone.Error);
        }

        SetBusy(false);
        await ConnectWithRetriesAsync(false);
    }

    private void ChangeCredentialsButton_Click(object sender, RoutedEventArgs e)
    {
        CancelConnectionAttempt();
        _isEditingCredentials = true;
        EmailTextBox.Text = _settings.Email;
        PasswordInput.Clear();
        UpdateAccountPanels();
        PasswordInput.Focus();
    }

    private void CancelEditButton_Click(object sender, RoutedEventArgs e)
    {
        _isEditingCredentials = false;
        EmailTextBox.Text = _settings.Email;
        PasswordInput.Clear();
        UpdateAccountPanels();
    }

    private async void ConnectButton_Click(object sender, RoutedEventArgs e)
    {
        _wantsConnection = true;
        _connectionMonitor.Start();
        await ConnectWithRetriesAsync(false);
    }

    private async void DisconnectButton_Click(object sender, RoutedEventArgs e)
    {
        _wantsConnection = false;
        _failureNotified = false;
        SetBusy(true);
        try
        {
            await _vpnConnection.DisconnectAsync();
            _isConnected = false;
            SetStatus("Disconnected", "Your saved sign-in is ready whenever you want to connect.", StatusTone.Neutral);
            UpdateConnectionButtons();
        }
        catch (VpnOperationException exception)
        {
            SetStatus("Could not disconnect", exception.Message, StatusTone.Error);
        }
        finally
        {
            SetBusy(false);
        }
    }

    private async Task ConnectWithRetriesAsync(bool isReconnect)
    {
        if (!_isConfigured || !_wantsConnection || _isBusy)
        {
            return;
        }

        using var cancellationSource = new CancellationTokenSource();
        _connectionCancellation = cancellationSource;
        var cancellationToken = cancellationSource.Token;
        SetBusy(true, isConnecting: true);
        var lastError = "No additional details were provided.";
        var maxAttempts = isReconnect ? RetryDelays.Length + 1 : 1;

        try
        {
            for (var attempt = 0; attempt < maxAttempts; attempt++)
            {
                var attemptLabel = attempt == 0
                    ? (isReconnect ? "Reconnecting" : "Connecting")
                    : $"Retry {attempt} of {maxAttempts - 1}";

                try
                {
                    SetStatus(
                        attemptLabel,
                        $"Disconnecting other active Windows VPNs, then connecting to {VpnConnectionService.ProfileName}. Windows will time out after 4 seconds.",
                        StatusTone.Working);
                    var disconnectedOtherVpns = await _vpnConnection.ConnectAsync(_settings.Email, cancellationToken);
                    _isConnected = true;
                    _hasConnectedOnce = true;
                    SetStatus(
                        "Connected",
                        disconnectedOtherVpns.Count == 0
                            ? "NMU VPN is active and is the only active Windows VPN connection."
                            : $"NMU VPN is active. Disconnected {string.Join(", ", disconnectedOtherVpns)} to keep it as the only active Windows VPN connection.",
                        StatusTone.Success);
                    _failureNotified = false;
                    UpdateConnectionButtons();
                    UpdateTrayTooltip("Connected to NMU VPN");
                    if (isReconnect)
                    {
                        ShowTrayNotification("NMU VPN reconnected", "Your NMU VPN connection is active again.", Forms.ToolTipIcon.Info);
                    }

                    return;
                }
                catch (VpnOperationException exception)
                {
                    lastError = exception.Message;
                    if (cancellationToken.IsCancellationRequested)
                    {
                        SetStatus("Could not stop connection", lastError, StatusTone.Error);
                        return;
                    }

                    if (lastError.Contains("error 756", StringComparison.OrdinalIgnoreCase))
                    {
                        lastError += " Stop the other connection attempt or wait for it to finish, then try again.";
                        break;
                    }

                    if (lastError.Contains("timed out", StringComparison.OrdinalIgnoreCase))
                    {
                        break;
                    }

                    if (attempt < maxAttempts - 1)
                    {
                        SetStatus(
                            isReconnect ? "Connection lost — retrying" : "Connection failed — retrying",
                            $"Attempt {attempt + 1} failed. {lastError} Retrying in {RetryDelays[attempt].TotalSeconds:0} seconds.",
                            StatusTone.Working);
                        await Task.Delay(RetryDelays[attempt], cancellationToken);
                    }
                }
            }

            _isConnected = false;
            SetStatus("Could not connect to NMU VPN", lastError, StatusTone.Error);
            UpdateConnectionButtons();
            UpdateTrayTooltip("NMU VPN needs attention");
            if (!_failureNotified)
            {
                ShowTrayNotification(
                    "NMU VPN could not connect",
                    "Automatic retries were unsuccessful. Open NMU VPN to check your sign-in or connection.",
                    Forms.ToolTipIcon.Error);
                _failureNotified = true;
            }

            if (!_hasConnectedOnce)
            {
                _connectionMonitor.Stop();
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            SetStatus("Connection stopped", "The connection attempt was canceled.", StatusTone.Neutral);
        }
        finally
        {
            if (ReferenceEquals(_connectionCancellation, cancellationSource))
            {
                _connectionCancellation = null;
            }

            SetBusy(false);
        }
    }

    private async void ConnectionMonitor_Tick(object? sender, EventArgs e)
    {
        if (!_wantsConnection || !_isConfigured || _isBusy)
        {
            return;
        }

        try
        {
            var nmuConnected = await _vpnConnection.IsConnectedAsync();
            if (nmuConnected)
            {
                _hasConnectedOnce = true;
                var otherVpns = await _vpnConnection.GetConnectedOtherVpnNamesAsync();
                if (otherVpns.Count > 0)
                {
                    SetStatus(
                        "Disconnecting other VPNs",
                        $"Disconnecting {string.Join(", ", otherVpns)} to keep NMU VPN as the only active Windows VPN.",
                        StatusTone.Working);
                    var disconnectedOtherVpns = await _vpnConnection.DisconnectOtherVpnConnectionsAsync();
                    _isConnected = true;
                    _failureNotified = false;
                    SetStatus(
                        "Connected",
                        disconnectedOtherVpns.Count == 0
                            ? "NMU VPN is active. Other VPNs disconnected while NMU was connecting."
                            : $"NMU VPN is active. Disconnected {string.Join(", ", disconnectedOtherVpns)} to keep it as the only active Windows VPN connection.",
                        StatusTone.Success);
                    UpdateConnectionButtons();
                    UpdateTrayTooltip("Connected to NMU VPN");
                    return;
                }

                if (!_isConnected)
                {
                    _isConnected = true;
                    _failureNotified = false;
                    SetStatus("Connected", "NMU VPN is active. Your connection is being monitored.", StatusTone.Success);
                    UpdateConnectionButtons();
                    UpdateTrayTooltip("Connected to NMU VPN");
                }

                return;
            }
        }
        catch (VpnOperationException exception)
        {
            SetStatus("VPN connection check failed", exception.Message, StatusTone.Error);
            return;
        }

        _isConnected = false;
        UpdateConnectionButtons();
        if (!_hasConnectedOnce)
        {
            return;
        }

        await ConnectWithRetriesAsync(true);
    }

    private void RunAtSignInCheckBox_Changed(object sender, RoutedEventArgs e)
    {
        if (!_settingsLoaded || !_isConfigured)
        {
            return;
        }

        try
        {
            _startupManager.SetEnabled(RunAtSignInCheckBox.IsChecked == true);
            SetStatus(
                RunAtSignInCheckBox.IsChecked == true ? "Automatic sign-in enabled" : "Automatic sign-in disabled",
                RunAtSignInCheckBox.IsChecked == true
                    ? "NMU VPN will start and connect when you sign in to Windows."
                    : "Open NMU VPN and connect whenever you need campus access.",
                StatusTone.Neutral);
        }
        catch (UnauthorizedAccessException exception)
        {
            SetStatus("Startup setting could not be saved", exception.Message, StatusTone.Error);
        }
        catch (InvalidOperationException exception)
        {
            SetStatus("Startup setting could not be saved", exception.Message, StatusTone.Error);
        }
    }

    private void SetBusy(bool busy, bool isConnecting = false)
    {
        _isBusy = busy;
        SaveLoginButton.IsEnabled = !busy;
        ConnectButton.IsEnabled = !busy;
        ConnectSpinner.Visibility = isConnecting ? Visibility.Visible : Visibility.Collapsed;
        ConnectButtonText.Text = isConnecting ? "Connecting..." : "Connect to NMU VPN";
        DisconnectButton.IsEnabled = !busy;
        ChangeCredentialsButton.IsEnabled = !busy || _connectionCancellation is not null;
        CloseButton.ToolTip = isConnecting ? "Cancel connection and hide to tray" : "Hide to tray";
    }

    private void CancelConnectionAttempt()
    {
        if (_connectionCancellation is null)
        {
            return;
        }

        _wantsConnection = false;
        _connectionMonitor.Stop();
        _connectionCancellation.Cancel();
    }

    private void UpdateConnectionButtons()
    {
        ConnectButton.Visibility = _isConnected ? Visibility.Collapsed : Visibility.Visible;
        DisconnectButton.Visibility = _isConnected ? Visibility.Visible : Visibility.Collapsed;
    }

    private void SetStatus(string title, string detail, StatusTone tone)
    {
        StatusBadge.Text = tone switch
        {
            StatusTone.Success => "CONNECTED",
            StatusTone.Working => "WORKING",
            StatusTone.Error => "ATTENTION",
            _ => "READY"
        };
        StatusTitle.Text = title;
        StatusDetail.Text = detail;

        var color = tone switch
        {
            StatusTone.Success => Color.FromRgb(22, 163, 74),
            StatusTone.Working => Color.FromRgb(91, 76, 226),
            StatusTone.Error => Color.FromRgb(225, 29, 72),
            _ => Color.FromRgb(100, 116, 139)
        };
        StatusDot.Fill = new SolidColorBrush(color);
        StatusBadge.Foreground = new SolidColorBrush(color);
    }

    private void ShowTrayNotification(string title, string message, Forms.ToolTipIcon icon)
    {
        if (_trayIcon is null)
        {
            return;
        }

        _trayIcon.BalloonTipTitle = title;
        _trayIcon.BalloonTipText = message;
        _trayIcon.BalloonTipIcon = icon;
        _trayIcon.ShowBalloonTip(5000);
    }

    private void UpdateTrayTooltip(string text)
    {
        if (_trayIcon is not null)
        {
            _trayIcon.Text = text.Length > 63 ? text[..63] : text;
        }
    }

    private void ShowWindow()
    {
        Show();
        WindowState = WindowState.Normal;
        Activate();
    }

    private Task ConnectFromTrayAsync()
    {
        return Dispatcher.InvokeAsync(() =>
        {
            _wantsConnection = true;
            return ConnectWithRetriesAsync(false);
        }).Task.Unwrap();
    }

    private Task DisconnectFromTrayAsync()
    {
        return Dispatcher.InvokeAsync(DisconnectFromTrayCoreAsync).Task.Unwrap();
    }

    private async Task DisconnectFromTrayCoreAsync()
    {
        _wantsConnection = false;
        _failureNotified = false;
        SetBusy(true);
        try
        {
            await _vpnConnection.DisconnectAsync();
            _isConnected = false;
            SetStatus("Disconnected", "Your saved sign-in is ready whenever you want to connect.", StatusTone.Neutral);
            UpdateConnectionButtons();
        }
        catch (VpnOperationException exception)
        {
            SetStatus("Could not disconnect", exception.Message, StatusTone.Error);
        }
        finally
        {
            SetBusy(false);
        }
    }

    private Task ExitFromTrayAsync()
    {
        return Dispatcher.InvokeAsync(ExitFromTrayCoreAsync).Task.Unwrap();
    }

    private async Task ExitFromTrayCoreAsync()
    {
        _connectionMonitor.Stop();
        _wantsConnection = false;
        if (_isConnected)
        {
            try
            {
                await _vpnConnection.DisconnectAsync();
            }
            catch (VpnOperationException exception)
            {
                ShowTrayNotification("VPN disconnect failed", exception.Message, Forms.ToolTipIcon.Error);
            }
        }

        _allowClose = true;
        if (_trayIcon is not null)
        {
            _trayIcon.Visible = false;
            _trayIcon.Dispose();
            _trayIcon = null;
        }

        Close();
        System.Windows.Application.Current.Shutdown();
    }

    private void Header_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (e.ButtonState == MouseButtonState.Pressed)
        {
            DragMove();
        }
    }

    private void MinimizeButton_Click(object sender, RoutedEventArgs e)
    {
        Hide();
    }

    private void CloseButton_Click(object sender, RoutedEventArgs e)
    {
        CancelConnectionAttempt();
        Hide();
    }

    private void Window_Closing(object? sender, CancelEventArgs e)
    {
        if (_allowClose)
        {
            _connectionMonitor.Stop();
            _trayIcon?.Dispose();
            return;
        }

        CancelConnectionAttempt();
        e.Cancel = true;
        Hide();
    }

    private enum StatusTone
    {
        Neutral,
        Working,
        Success,
        Error
    }
}
