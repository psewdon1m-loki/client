using System.Collections.ObjectModel;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Media.Imaging;
using System.Windows.Media.Media3D;
using System.Windows.Threading;
using Client.App.Win.Services;
using Client.Core;
using Client.Transport.Xray;
using Client.Updater;
using Forms = System.Windows.Forms;

namespace Client.App.Win;

public partial class MainWindow : Window
{
    private const int GwlStyle = -16;
    private const long WsSysMenu = 0x00080000L;
    private const long WsMinimizeBox = 0x00020000L;
    private const long WsMaximizeBox = 0x00010000L;
    private const int WmSysCommand = 0x0112;
    private const int ScRestore = 0xF120;
    private const int DwmwaWindowCornerPreference = 33;
    private const int DwmwcpRound = 2;
    private const string OnboardingFileName = "onboarding.done";
    private readonly ClientController _controller = new();
    private readonly ObservableCollection<ProfileRow> _profileRows = [];
    private readonly Queue<SubscriptionReminder> _subscriptionReminders = [];
    private readonly DispatcherTimer _clockTimer = new();
    private readonly DispatcherTimer _sessionTimer = new();
    private readonly DispatcherTimer _errorResetTimer = new();
    private readonly DispatcherTimer _operationProgressTimer = new();
    private Forms.NotifyIcon? _trayIcon;
    private Forms.ToolStripMenuItem? _trayTurnOnItem;
    private Forms.ToolStripMenuItem? _trayTurnOffItem;
    private System.Drawing.Icon? _trayIconImage;
    private AppSettings _settings = new();
    private ProfileRow? _contextProfile;
    private DateTimeOffset? _connectedAt;
    private bool _connected;
    private bool _busy;
    private bool _exitRequested;
    private bool _skipShutdownOnClose;
    private bool _isRefreshingProfiles;
    private DateTimeOffset _operationProgressStartedAt;
    private double _operationProgress;
    private string _clientDisplayId = string.Empty;
    private HwndSource? _windowSource;

    public MainWindow()
    {
        InitializeComponent();
        _controller.ProfilesChanged += RefreshProfilesSoon;
        _controller.ActiveProfileChanged += ApplyActiveProfileVisualSoon;
        _controller.SubscriptionReminderDue += QueueSubscriptionReminder;
        _controller.ConnectionJournalChanged += AppendConnectionJournalSoon;
        _controller.SnapshotChanged += UpdateSnapshotSoon;
        ApplyInterfaceFont(this, FontBootstrapper.CreateInterfaceFontFamily(), []);
        ProfilesList.ItemsSource = _profileRows;
        InitializeTimers();
        InitializeTray();
    }

    private void Window_SourceInitialized(object? sender, EventArgs e)
    {
        var handle = new WindowInteropHelper(this).Handle;
        var style = GetWindowLongPtr(handle, GwlStyle).ToInt64();
        style |= WsSysMenu | WsMinimizeBox;
        style &= ~WsMaximizeBox;
        _ = SetWindowLongPtr(handle, GwlStyle, new IntPtr(style));
        var cornerPreference = DwmwcpRound;
        _ = DwmSetWindowAttribute(handle, DwmwaWindowCornerPreference, ref cornerPreference, sizeof(int));
        _windowSource = HwndSource.FromHwnd(handle);
        _windowSource?.AddHook(WindowMessageHook);
    }

    private async void Window_Loaded(object sender, RoutedEventArgs e)
    {
        _ = SetCurrentProcessExplicitAppUserModelID("Cake.Proxy.VPN");

        await RunUiAsync(async () =>
        {
            await _controller.InitializeAsync();
            _settings = await _controller.LoadSettingsAsync();
            _clientDisplayId = await _controller.GetClientDisplayIdAsync();
            await RefreshProfilesAsync();
            UpdateSnapshot(_controller.Snapshot);
            ShowScreen(HasCompletedOnboarding() ? MainScreen : EntryScreen);
        });
    }

    private async void Window_Closing(object? sender, System.ComponentModel.CancelEventArgs e)
    {
        if (!_exitRequested)
        {
            e.Cancel = true;
            Hide();
            return;
        }

        _windowSource?.RemoveHook(WindowMessageHook);
        _clockTimer.Stop();
        _sessionTimer.Stop();
        _errorResetTimer.Stop();
        _operationProgressTimer.Stop();
        _trayIcon?.Dispose();
        _trayIconImage?.Dispose();
        if (!_skipShutdownOnClose)
        {
            await _controller.ShutdownAsync();
        }
    }

    private void Window_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (e.ButtonState == MouseButtonState.Pressed)
        {
            DragMove();
        }
    }

    private void Minimize_Click(object sender, RoutedEventArgs e)
    {
        WindowState = WindowState.Minimized;
    }

    private void Close_Click(object sender, RoutedEventArgs e)
    {
        Close();
    }

    private IntPtr WindowMessageHook(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        if (msg == WmSysCommand && (wParam.ToInt32() & 0xFFF0) == ScRestore && WindowState == WindowState.Minimized)
        {
            handled = true;
            WindowState = WindowState.Normal;
            ResetWindowVisualState();
            Activate();
        }

        return IntPtr.Zero;
    }

    private void ResetWindowVisualState(double opacity = 1, double scaleX = 1, double scaleY = 1, double translateX = 0, double translateY = 0)
    {
        BeginAnimation(OpacityProperty, null);
        WindowScale.BeginAnimation(ScaleTransform.ScaleXProperty, null);
        WindowScale.BeginAnimation(ScaleTransform.ScaleYProperty, null);
        WindowTranslate.BeginAnimation(TranslateTransform.XProperty, null);
        WindowTranslate.BeginAnimation(TranslateTransform.YProperty, null);

        Opacity = opacity;
        WindowScale.ScaleX = scaleX;
        WindowScale.ScaleY = scaleY;
        WindowTranslate.X = translateX;
        WindowTranslate.Y = translateY;
    }

    private void InitializeTimers()
    {
        _clockTimer.Interval = TimeSpan.FromSeconds(1);
        _clockTimer.Tick += (_, _) => UpdateClock();
        _clockTimer.Start();
        UpdateClock();

        _sessionTimer.Interval = TimeSpan.FromSeconds(1);
        _sessionTimer.Tick += (_, _) => UpdateSessionTime();

        _errorResetTimer.Interval = TimeSpan.FromSeconds(3);
        _errorResetTimer.Tick += (_, _) =>
        {
            _errorResetTimer.Stop();
            _connected = false;
            _connectedAt = null;
            _sessionTimer.Stop();
            _controller.ResetErrorState();
            UpdateSnapshot(new ConnectionSnapshot
            {
                State = ConnectionStates.Disconnected,
                RoutingMode = _settings.RoutingMode,
                LastError = null,
                UpdatedAt = DateTimeOffset.UtcNow
            });
        };

        _operationProgressTimer.Interval = TimeSpan.FromMilliseconds(50);
        _operationProgressTimer.Tick += (_, _) =>
        {
            var elapsed = DateTimeOffset.Now - _operationProgressStartedAt;
            var eased = 1 - Math.Exp(-elapsed.TotalSeconds / 2.2);
            _operationProgress = Math.Min(0.92, 0.08 + eased * 0.84);
            UpdateMainProgressSegments(_operationProgress);
        };
    }

    private static void ApplyInterfaceFont(DependencyObject root, System.Windows.Media.FontFamily interfaceFont, HashSet<DependencyObject> visited)
    {
        if (!visited.Add(root))
        {
            return;
        }

        switch (root)
        {
            case TextBlock textBlock when ShouldUseInterfaceFont(textBlock.FontFamily):
                textBlock.FontFamily = interfaceFont;
                break;
            case System.Windows.Controls.Control control when ShouldUseInterfaceFont(control.FontFamily):
                control.FontFamily = interfaceFont;
                break;
            case TextElement textElement when ShouldUseInterfaceFont(textElement.FontFamily):
                textElement.FontFamily = interfaceFont;
                break;
        }

        foreach (var logicalChild in LogicalTreeHelper.GetChildren(root))
        {
            if (logicalChild is DependencyObject dependencyChild)
            {
                ApplyInterfaceFont(dependencyChild, interfaceFont, visited);
            }
        }

        if (root is not Visual && root is not Visual3D)
        {
            return;
        }

        for (var i = 0; i < VisualTreeHelper.GetChildrenCount(root); i++)
        {
            ApplyInterfaceFont(VisualTreeHelper.GetChild(root, i), interfaceFont, visited);
        }
    }

    private static bool ShouldUseInterfaceFont(System.Windows.Media.FontFamily fontFamily)
    {
        return !fontFamily.Source.Contains("Segoe UI Symbol", StringComparison.OrdinalIgnoreCase) &&
               !fontFamily.Source.Contains("Space Grotesk", StringComparison.OrdinalIgnoreCase);
    }

    private void UpdateClock()
    {
        ClockText.Text = DateTime.Now.ToString("dd MMM HH:mm:ss").ToLowerInvariant();
    }

    private void UpdateSessionTime()
    {
        if (_connectedAt is null || !_connected)
        {
            return;
        }

        var elapsed = DateTimeOffset.Now - _connectedAt.Value;
        MainLine2Text.Visibility = Visibility.Visible;
        MainLine2Text.Text = $"{(int)elapsed.TotalHours:00}:{elapsed.Minutes:00}:{elapsed.Seconds:00}";
    }

    private async void ConnectButton_Click(object sender, RoutedEventArgs e)
    {
        if (_busy)
        {
            return;
        }

        var showProgress = !_connected;
        if (showProgress)
        {
            BeginOperationProgress();
        }

        try
        {
            await ToggleConnectionAsync();
        }
        finally
        {
            if (showProgress)
            {
                await CompleteOperationProgressAsync();
            }
            else
            {
                _operationProgressTimer.Stop();
                MainProgressRing.Visibility = Visibility.Collapsed;
                UpdateMainProgressSegments(0);
            }

            AnimateMainConnectButtonScale(MainConnectButton.IsMouseOver ? 1.08 : 1, 100);
        }
    }

    private Task ToggleConnectionAsync()
    {
        return _connected ? TurnOffAsync() : TurnOnAsync();
    }

    private void MainConnectButton_MouseEnter(object sender, System.Windows.Input.MouseEventArgs e)
    {
        AnimateMainConnectButtonScale(1.08, 150);
    }

    private void MainConnectButton_MouseLeave(object sender, System.Windows.Input.MouseEventArgs e)
    {
        AnimateMainConnectButtonScale(1, 110);
    }

    private void MainConnectButton_PreviewMouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        AnimateMainConnectButtonScale(0.96, 70);
    }

    private void MainConnectButton_PreviewMouseLeftButtonUp(object sender, MouseButtonEventArgs e)
    {
        AnimateMainConnectButtonScale(MainConnectButton.IsMouseOver ? 1.08 : 1, 90);
    }

    private void AnimateMainConnectButtonScale(double scale, int milliseconds)
    {
        var currentScaleTransform = MainConnectButton.RenderTransform as ScaleTransform;
        var scaleTransform = currentScaleTransform;
        if (scaleTransform is null || scaleTransform.IsFrozen)
        {
            scaleTransform = new ScaleTransform(
                currentScaleTransform?.ScaleX ?? 1,
                currentScaleTransform?.ScaleY ?? 1);
            MainConnectButton.RenderTransform = scaleTransform;
        }

        scaleTransform.BeginAnimation(ScaleTransform.ScaleXProperty, null);
        scaleTransform.BeginAnimation(ScaleTransform.ScaleYProperty, null);

        var duration = TimeSpan.FromMilliseconds(milliseconds);
        var easing = new CubicEase { EasingMode = EasingMode.EaseOut };
        var scaleXAnimation = new DoubleAnimation(scale, duration)
        {
            EasingFunction = easing,
            FillBehavior = FillBehavior.Stop
        };
        var scaleYAnimation = new DoubleAnimation(scale, duration)
        {
            EasingFunction = easing,
            FillBehavior = FillBehavior.Stop
        };

        scaleXAnimation.Completed += (_, _) => scaleTransform.ScaleX = scale;
        scaleYAnimation.Completed += (_, _) => scaleTransform.ScaleY = scale;
        scaleTransform.BeginAnimation(ScaleTransform.ScaleXProperty, scaleXAnimation);
        scaleTransform.BeginAnimation(ScaleTransform.ScaleYProperty, scaleYAnimation);
    }

    private void BeginOperationProgress()
    {
        _operationProgressTimer.Stop();
        _operationProgressStartedAt = DateTimeOffset.Now;
        _operationProgress = 0.02;
        MainProgressRing.Visibility = Visibility.Visible;
        UpdateMainProgressSegments(_operationProgress);
        _operationProgressTimer.Start();
    }

    private async Task CompleteOperationProgressAsync()
    {
        _operationProgressTimer.Stop();
        UpdateMainProgressSegments(1);
        await Task.Delay(180);
        MainProgressRing.Visibility = Visibility.Collapsed;
        UpdateMainProgressSegments(0);
    }

    private void UpdateMainProgressSegments(double progress)
    {
        progress = Math.Clamp(progress, 0, 1);
        const int segmentCount = 36;
        const double center = 140;
        const double radius = 118;
        const double segmentWidth = 5;
        const double segmentHeight = 14;
        var activeSegments = (int)Math.Ceiling(progress * segmentCount);
        if (MainProgressSegments.Children.Count != segmentCount)
        {
            MainProgressSegments.Children.Clear();
            for (var i = 0; i < segmentCount; i++)
            {
                var angle = -90 + i * (360d / segmentCount);
                var segment = new System.Windows.Shapes.Rectangle
                {
                    Width = segmentWidth,
                    Height = segmentHeight,
                    RadiusX = 1,
                    RadiusY = 1,
                    Fill = System.Windows.Media.Brushes.White,
                    Opacity = 0.12,
                    RenderTransformOrigin = new System.Windows.Point(0.5, 0.5),
                    RenderTransform = new RotateTransform(angle + 90)
                };
                var point = PointOnCircle(center, center, radius, angle);
                Canvas.SetLeft(segment, point.X - segmentWidth / 2);
                Canvas.SetTop(segment, point.Y - segmentHeight / 2);
                MainProgressSegments.Children.Add(segment);
            }
        }

        for (var i = 0; i < MainProgressSegments.Children.Count; i++)
        {
            MainProgressSegments.Children[i].Opacity = i < activeSegments ? 1 : 0.12;
        }
    }

    private static System.Windows.Point PointOnCircle(double centerX, double centerY, double radius, double angleDegrees)
    {
        var radians = angleDegrees * Math.PI / 180;
        return new System.Windows.Point(
            centerX + radius * Math.Cos(radians),
            centerY + radius * Math.Sin(radians));
    }

    private Task TurnOnAsync()
    {
        return RunUiAsync(async () =>
        {
            if (_connected)
            {
                return;
            }

            _settings = await _controller.LoadSettingsAsync();
            var result = await _controller.ConnectAsync(_settings.ActiveProfileId);
            _connected = result.Success;
            if (result.Success)
            {
                _connectedAt = DateTimeOffset.Now;
                _sessionTimer.Start();
                UpdateSnapshot(_controller.Snapshot);
                RefreshProfilesSoon();
                return;
            }

            UpdateSnapshot(_controller.Snapshot);
        });
    }

    private Task TurnOffAsync()
    {
        return RunUiAsync(async () =>
        {
            if (!_connected)
            {
                return;
            }

            _connected = false;
            _connectedAt = null;
            _sessionTimer.Stop();
            UpdateSnapshot(new ConnectionSnapshot
            {
                State = ConnectionStates.Disconnected,
                RoutingMode = _settings.RoutingMode,
                UpdatedAt = DateTimeOffset.UtcNow
            });

            await Task.Run(() => _controller.DisconnectAsync());
            UpdateSnapshot(_controller.Snapshot);
        });
    }

    private void RefreshProfilesSoon()
    {
        _ = Dispatcher.BeginInvoke(new Action(async () =>
        {
            try
            {
                _settings = await _controller.LoadSettingsAsync();
                await RefreshProfilesAsync();
            }
            catch (Exception ex)
            {
                ShowSettingsMessage(ex.Message, System.Windows.Media.Brushes.Firebrick);
            }
        }));
    }

    private void ApplyActiveProfileVisualSoon(string profileId)
    {
        _ = Dispatcher.BeginInvoke(new Action(() => ApplyActiveProfileVisual(profileId)));
    }

    private void ApplyActiveProfileVisual(string profileId)
    {
        _settings = _settings with { ActiveProfileId = profileId };
        var activeIndex = -1;
        _isRefreshingProfiles = true;
        try
        {
            for (var index = 0; index < _profileRows.Count; index++)
            {
                var row = _profileRows[index];
                var isActive = string.Equals(row.Profile.Id, profileId, StringComparison.OrdinalIgnoreCase);
                if (row.IsActive != isActive)
                {
                    _profileRows[index] = row with { IsActive = isActive };
                }

                if (isActive)
                {
                    activeIndex = index;
                }
            }

            ProfilesList.SelectedIndex = activeIndex;
            if (activeIndex >= 0)
            {
                ProfilesList.ScrollIntoView(_profileRows[activeIndex]);
            }
        }
        finally
        {
            _isRefreshingProfiles = false;
        }
    }

    private void AppendConnectionJournalSoon(XrayRuntimeEvent runtimeEvent)
    {
        _ = Dispatcher.BeginInvoke(new Action(() =>
        {
            ConnectionJournalTextBox.AppendText(FormatJournalEvent(runtimeEvent) + Environment.NewLine);
            const int maximumCharacters = 160_000;
            if (ConnectionJournalTextBox.Text.Length > maximumCharacters)
            {
                ConnectionJournalTextBox.Text = ConnectionJournalTextBox.Text[^maximumCharacters..];
            }
            if (ConnectionJournalScreen.Visibility == Visibility.Visible)
            {
                ConnectionJournalTextBox.ScrollToEnd();
            }
        }));
    }

    private void UpdateSnapshotSoon(ConnectionSnapshot snapshot)
    {
        _ = Dispatcher.BeginInvoke(new Action(() =>
        {
            var wasConnected = _connected;
            _connected = snapshot.State == ConnectionStates.Connected;
            if (_connected && !wasConnected)
            {
                _connectedAt = DateTimeOffset.Now;
                _sessionTimer.Start();
            }
            else if (!_connected)
            {
                _connectedAt = null;
                _sessionTimer.Stop();
            }

            UpdateSnapshot(snapshot);
        }));
    }

    private static string FormatJournalEvent(XrayRuntimeEvent runtimeEvent)
    {
        var source = runtimeEvent.Source.Equals("monitor", StringComparison.OrdinalIgnoreCase)
            ? "monitor"
            : "xray";
        return $"{runtimeEvent.Timestamp:yyyy/MM/dd HH:mm:ss} [{runtimeEvent.Level}] [{source}] {runtimeEvent.Message}";
    }

    private void EntrySkip_Click(object sender, RoutedEventArgs e)
    {
        ShowScreen(GuideScreen);
        _ = InitializeManagedConnectionInBackgroundAsync();
    }

    private async Task InitializeManagedConnectionInBackgroundAsync()
    {
        try
        {
            var result = await _controller.InitializeManagedConnectionAsync();
            _settings = await _controller.LoadSettingsAsync();
            if (!result.Success)
            {
                ShowSettingsMessage(result.Message, System.Windows.Media.Brushes.Firebrick);
            }
        }
        catch (Exception ex)
        {
            ShowSettingsMessage(ex.Message, System.Windows.Media.Brushes.Firebrick);
        }
    }

    private void LetMeIn_Click(object sender, RoutedEventArgs e)
    {
        File.WriteAllText(GetOnboardingPath(), DateTimeOffset.UtcNow.ToString("O"));
        ShowScreen(MainScreen);
    }

    private void MainMenu_Click(object sender, RoutedEventArgs e)
    {
        ShowScreen(MainScreen);
    }

    private void Connections_Click(object sender, RoutedEventArgs e)
    {
        ConnectionContextPopup.IsOpen = false;
        ShowScreen(ConnectionsScreen);
    }

    private void AddConnection_Click(object sender, RoutedEventArgs e)
    {
        ShowScreen(AddConnectionScreen);
    }

    private void Settings_Click(object sender, RoutedEventArgs e)
    {
        UpdateSettingsView();
        ShowScreen(SettingsScreen);
    }

    private void RoutingSettings_Click(object sender, RoutedEventArgs e)
    {
        UpdateRoutingButtons();
        ShowScreen(RoutingSettingsScreen);
    }

    private void ConnectionJournal_Click(object sender, RoutedEventArgs e)
    {
        ConnectionJournalTextBox.Text = string.Join(
            Environment.NewLine,
            _controller.GetConnectionJournal().Select(FormatJournalEvent));
        ConnectionJournalTextBox.ScrollToEnd();
        ShowScreen(ConnectionJournalScreen);
    }

    private void RuleSettings_Click(object sender, RoutedEventArgs e)
    {
        ShowScreen(RuleSettingsScreen);
    }

    private void RuleDetails_Click(object sender, RoutedEventArgs e)
    {
        ShowScreen(RuleDetailsScreen);
    }

    private async void ImportDirectVless_Click(object sender, RoutedEventArgs e)
    {
        await ImportFromClipboardAsync(_controller.ImportDirectVlessAsync);
    }

    private async void ImportPasarGuard_Click(object sender, RoutedEventArgs e)
    {
        await ImportFromClipboardAsync(_controller.ImportPasarGuardSubscriptionAsync);
    }

    private async void ImportManagedSubscription_Click(object sender, RoutedEventArgs e)
    {
        await ImportFromClipboardAsync(_controller.ImportManagedSubscriptionAsync);
    }

    private async Task ImportFromClipboardAsync(
        Func<string, CancellationToken, Task<OperationResult<IReadOnlyList<ProxyProfile>>>> importer)
    {
        if (!System.Windows.Clipboard.ContainsText())
        {
            AddConnectionMessageText.Text = "буфер обмена пуст";
            AddConnectionMessageText.Foreground = System.Windows.Media.Brushes.Firebrick;
            return;
        }

        await RunUiAsync(async () =>
        {
            try
            {
                AddConnectionMessageText.Text = string.Empty;
                var result = await importer(System.Windows.Clipboard.GetText(), CancellationToken.None);
                _settings = await _controller.LoadSettingsAsync();
                await RefreshProfilesAsync();
                if (result.Success)
                {
                    SettingsMessageText.Text = string.Empty;
                    ShowScreen(ConnectionsScreen);
                }
                else
                {
                    AddConnectionMessageText.Text = result.Message;
                    AddConnectionMessageText.Foreground = System.Windows.Media.Brushes.Firebrick;
                }
            }
            catch (Exception ex)
            {
                AddConnectionMessageText.Text = ex.Message;
                AddConnectionMessageText.Foreground = System.Windows.Media.Brushes.Firebrick;
            }
        });
    }

    private async void ProfilesList_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        _contextProfile = ProfilesList.SelectedItem as ProfileRow;
        var selectedProfile = _contextProfile;
        if (_isRefreshingProfiles || selectedProfile is null)
        {
            return;
        }

        if (_settings.AutomaticConnectionRotation)
        {
            SelectActiveProfileRow();
            return;
        }

        await RunUiAsync(async () =>
        {
            await ApplyActiveProfileAsync(selectedProfile, closeContextPopup: false);
        });
    }

    private void ProfilesList_PreviewMouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (_settings.AutomaticConnectionRotation && FindParent<System.Windows.Controls.Button>((DependencyObject)e.OriginalSource) is null)
        {
            e.Handled = true;
        }
    }

    private void ProfilesList_PreviewMouseRightButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (_settings.AutomaticConnectionRotation)
        {
            e.Handled = true;
            return;
        }

        var item = FindParent<ListBoxItem>((DependencyObject)e.OriginalSource);
        if (item is null)
        {
            return;
        }

        item.IsSelected = true;
        _contextProfile = item.DataContext as ProfileRow;
        ConnectionContextPopup.IsOpen = true;
        e.Handled = true;
    }

    private async void SetActiveProfile_Click(object sender, RoutedEventArgs e)
    {
        if (_contextProfile is null)
        {
            return;
        }

        await RunUiAsync(async () =>
        {
            await ApplyActiveProfileAsync(_contextProfile, closeContextPopup: true);
        });
    }

    private async Task ApplyActiveProfileAsync(ProfileRow profile, bool closeContextPopup)
    {
        if (_settings.AutomaticConnectionRotation)
        {
            return;
        }

        if (_connected)
        {
            await _controller.DisconnectAsync();
            _connected = false;
            _connectedAt = null;
            _sessionTimer.Stop();
            UpdateSnapshot(_controller.Snapshot);
        }

        await _controller.SetActiveProfileAsync(profile.Profile.Id);
        _settings = await _controller.LoadSettingsAsync();

        await RefreshProfilesAsync();
        if (closeContextPopup)
        {
            ConnectionContextPopup.IsOpen = false;
        }
    }

    private async void ClearActiveProfile_Click(object sender, RoutedEventArgs e)
    {
        await RunUiAsync(async () =>
        {
            await _controller.SetActiveProfileAsync(null);
            _settings = await _controller.LoadSettingsAsync();
            await RefreshProfilesAsync();
            ConnectionContextPopup.IsOpen = false;
        });
    }

    private async void DeleteProfile_Click(object sender, RoutedEventArgs e)
    {
        if (_contextProfile is null)
        {
            return;
        }

        await RunUiAsync(async () =>
        {
            await DeleteProfileRowAsync(_contextProfile);
        });
    }

    private async void DeleteActiveProfile_Click(object sender, RoutedEventArgs e)
    {
        if ((sender as System.Windows.Controls.Button)?.CommandParameter is not ProfileRow row)
        {
            return;
        }

        e.Handled = true;
        await RunUiAsync(async () =>
        {
            await DeleteProfileRowAsync(row);
        });
    }

    private async Task DeleteProfileRowAsync(ProfileRow row)
    {
        if (_connected && row.Profile.Id == _settings.ActiveProfileId)
        {
            await _controller.DisconnectAsync();
            _connected = false;
            _connectedAt = null;
            _sessionTimer.Stop();
            UpdateSnapshot(_controller.Snapshot);
        }

        await _controller.DeleteProfileAsync(row.Profile.Id);
        _settings = await _controller.LoadSettingsAsync();
        await RefreshProfilesAsync();
        ConnectionContextPopup.IsOpen = false;
    }

    private async void RussiaMode_Click(object sender, RoutedEventArgs e)
    {
        await SetRoutingModeAsync(RoutingModes.RussiaSmart);
    }

    private async void GlobalMode_Click(object sender, RoutedEventArgs e)
    {
        await SetRoutingModeAsync(RoutingModes.GlobalProxy);
    }

    private async void WhitelistMode_Click(object sender, RoutedEventArgs e)
    {
        await SetRoutingModeAsync(RoutingModes.Whitelist);
    }

    private async void BlacklistMode_Click(object sender, RoutedEventArgs e)
    {
        await SetRoutingModeAsync(RoutingModes.Blacklist);
    }

    private async Task SetRoutingModeAsync(string routingMode)
    {
        await RunUiAsync(async () =>
        {
            _settings = _settings with { RoutingMode = routingMode };
            await _controller.SaveSettingsAsync(_settings);
            SettingsMessageText.Text = string.Empty;
            UpdateRoutingButtons();
        });
    }

    private async void LogsToggle_Click(object sender, RoutedEventArgs e)
    {
        await RunUiAsync(async () =>
        {
            _settings = _settings with { LogsConsent = !_settings.LogsConsent };
            await _controller.SaveSettingsAsync(_settings);
            UpdateSettingsView();
            SettingsMessageText.Text = string.Empty;
        });
    }

    private async void AdvancedAnalyticsToggle_Click(object sender, RoutedEventArgs e)
    {
        await RunUiAsync(async () =>
        {
            _settings = _settings with { AdvancedAnalyticsEnabled = !_settings.AdvancedAnalyticsEnabled };
            await _controller.SaveSettingsAsync(_settings);
            UpdateSettingsView();
            SettingsMessageText.Text = string.Empty;
        });
    }

    private async void AutoRotationToggle_Click(object sender, RoutedEventArgs e)
    {
        await RunUiAsync(async () =>
        {
            _settings = _settings with
            {
                AutomaticConnectionRotation = !_settings.AutomaticConnectionRotation
            };
            await _controller.SaveSettingsAsync(_settings);
            UpdateSettingsView();
            await RefreshProfilesAsync();
            SettingsMessageText.Text = string.Empty;
        });
    }

    private async void AutoUpdateToggle_Click(object sender, RoutedEventArgs e)
    {
        await RunUiAsync(async () =>
        {
            _settings = _settings with { AutoUpdateRules = !_settings.AutoUpdateRules };
            await _controller.SaveSettingsAsync(_settings);
            UpdateSettingsView();
            SettingsMessageText.Text = string.Empty;
        });
    }

    private async void ConnectionUpdatesToggle_Click(object sender, RoutedEventArgs e)
    {
        await RunUiAsync(async () =>
        {
            _settings = _settings with { ConnectionUpdatesEnabled = !_settings.ConnectionUpdatesEnabled };
            await _controller.SaveSettingsAsync(_settings);
            UpdateSettingsView();
            SettingsMessageText.Text = string.Empty;
        });
    }

    private async void CheckConnections_Click(object sender, RoutedEventArgs e)
    {
        await RunUiAsync(async () =>
        {
            var result = await _controller.RefreshSubscriptionsNowAsync();
            _settings = await _controller.LoadSettingsAsync();
            UpdateSettingsView();
            ShowSettingsMessage(
                result.Message,
                result.Success ? System.Windows.Media.Brushes.White : System.Windows.Media.Brushes.Firebrick);
        });
    }

    private async void RequestUpdate_Click(object sender, RoutedEventArgs e)
    {
        await RunUiAsync(async () =>
        {
            SettingsMessageText.Text = string.Empty;
            StartUpdateProgress();
            try
            {
                var result = await _controller.CheckForUpdatesNowAsync();
                if (!result.Success)
                {
                    ShowSettingsMessage(result.Message, System.Windows.Media.Brushes.Firebrick);
                }
                else if (result.ManifestUnavailable)
                {
                    ShowSettingsMessage("Политика обновления ещё не получена от Watcher", System.Windows.Media.Brushes.Goldenrod);
                }
                else if (result.AppInstallerStarted)
                {
                    ShowSettingsMessage(
                        $"Запускаю обновление до версии {result.AvailableVersion}",
                        System.Windows.Media.Brushes.White);
                }
                else
                {
                    ShowSettingsMessage(
                        $"Установлена актуальная версия {result.AvailableVersion ?? UpdateService.GetCurrentApplicationVersion()}",
                        System.Windows.Media.Brushes.White);
                }
            }
            finally
            {
                StopUpdateProgress();
            }
        });
    }

    private void StartUpdateProgress()
    {
        UpdateProgressRing.Visibility = Visibility.Visible;
        UpdateProgressRotate.BeginAnimation(
            RotateTransform.AngleProperty,
            new DoubleAnimation(0, 360, TimeSpan.FromMilliseconds(750))
            {
                RepeatBehavior = RepeatBehavior.Forever
            });
    }

    private void StopUpdateProgress()
    {
        UpdateProgressRotate.BeginAnimation(RotateTransform.AngleProperty, null);
        UpdateProgressRotate.Angle = 0;
        UpdateProgressRing.Visibility = Visibility.Collapsed;
    }

    private void ShowFirstLaunchGuide_Click(object sender, RoutedEventArgs e)
    {
        SettingsMessageText.Text = string.Empty;
        ShowScreen(EntryScreen);
    }

    private void DeleteApp_Click(object sender, RoutedEventArgs e)
    {
        DeleteAppConfirmOverlay.Visibility = Visibility.Visible;
    }

    private void CancelDeleteApp_Click(object sender, RoutedEventArgs e)
    {
        DeleteAppConfirmOverlay.Visibility = Visibility.Collapsed;
    }

    private async void ConfirmDeleteApp_Click(object sender, RoutedEventArgs e)
    {
        DeleteAppConfirmOverlay.Visibility = Visibility.Collapsed;
        await RunUiAsync(async () =>
        {
            ShowScreen(SettingsScreen);
            ShowSettingsMessage("останавливаю прокси перед удалением...", System.Windows.Media.Brushes.White);
            await DisconnectForShutdownAsync();
            await Task.Run(() => _controller.ShutdownAsync());

            var uninstallerPath = FindInstalledUninstaller();
            if (uninstallerPath is null)
            {
                ShowSettingsMessage("не найден деинсталлятор", System.Windows.Media.Brushes.Firebrick);
                return;
            }

            StartDelayedUninstaller(uninstallerPath);
            _skipShutdownOnClose = true;
            _exitRequested = true;
            Close();
        });
    }

    private void UpdateSettingsView()
    {
        AutoRotationToggleText.Text = _settings.AutomaticConnectionRotation
            ? "2. Авторотация включена"
            : "2. Авторотация выключена";
        LogsToggleText.Text = _settings.LogsConsent
            ? "4. Сбор данных включен"
            : "4. Сбор данных выключен";
        AdvancedAnalyticsToggleText.Text = _settings.AdvancedAnalyticsEnabled
            ? "5. Расширенная аналитика включена"
            : "5. Расширенная аналитика выключена";
        AutoUpdateToggleText.Text = _settings.AutoUpdateRules
            ? "6. Автообновления включены"
            : "6. Автообновления выключены";
        ConnectionUpdatesToggleText.Text = _settings.ConnectionUpdatesEnabled
            ? "7. Обновление подключений включено"
            : "7. Обновление подключений выключено";
        AutoRotationWarningText.Visibility = _settings.AutomaticConnectionRotation
            ? Visibility.Visible
            : Visibility.Collapsed;
        ClientIdText.Text = string.IsNullOrWhiteSpace(_clientDisplayId)
            ? "id -"
            : $"id {_clientDisplayId}";
        ClientVersionText.Text = $"version {UpdateService.GetCurrentApplicationVersion()}";
    }

    private async Task RefreshProfilesAsync()
    {
        _isRefreshingProfiles = true;
        try
        {
            AutoRotationWarningText.Visibility = _settings.AutomaticConnectionRotation
                ? Visibility.Visible
                : Visibility.Collapsed;
            _profileRows.Clear();
            var profiles = await _controller.ListProfilesAsync();
            var displayedActiveProfileId = ActiveProfileDisplayResolver.Resolve(
                _controller.RunningProfileId,
                _settings.ActiveProfileId);
            var orderedProfiles = new List<ProxyProfile>();
            var emittedGroups = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var profile in profiles)
            {
                var groupKey = ProfileGroupKey(profile);
                if (groupKey is null)
                {
                    orderedProfiles.Add(profile);
                    continue;
                }

                if (emittedGroups.Add(groupKey))
                {
                    orderedProfiles.AddRange(profiles.Where(candidate =>
                        string.Equals(ProfileGroupKey(candidate), groupKey, StringComparison.OrdinalIgnoreCase)));
                }
            }

            var groupCounts = orderedProfiles
                .Select(ProfileGroupKey)
                .Where(key => key is not null)
                .GroupBy(key => key!, StringComparer.OrdinalIgnoreCase)
                .ToDictionary(group => group.Key, group => group.Count(), StringComparer.OrdinalIgnoreCase);
            var index = 1;
            for (var profileIndex = 0; profileIndex < orderedProfiles.Count; profileIndex++)
            {
                var profile = orderedProfiles[profileIndex];
                var groupKey = ProfileGroupKey(profile);
                var isGrouped = groupKey is not null && groupCounts[groupKey] > 1;
                var previousKey = profileIndex > 0 ? ProfileGroupKey(orderedProfiles[profileIndex - 1]) : null;
                var nextKey = profileIndex + 1 < orderedProfiles.Count
                    ? ProfileGroupKey(orderedProfiles[profileIndex + 1])
                    : null;
                _profileRows.Add(new ProfileRow(
                    index++,
                    profile,
                    string.Equals(profile.Id, displayedActiveProfileId, StringComparison.OrdinalIgnoreCase),
                    isGrouped,
                    isGrouped && !string.Equals(previousKey, groupKey, StringComparison.OrdinalIgnoreCase),
                    isGrouped && !string.Equals(nextKey, groupKey, StringComparison.OrdinalIgnoreCase)));
            }

            var activeIndex = _profileRows
                .Select((row, rowIndex) => new { row, rowIndex })
                .FirstOrDefault(item => item.row.IsActive)?.rowIndex ?? -1;
            if (activeIndex >= 0)
            {
                ProfilesList.SelectedIndex = activeIndex;
                ProfilesList.ScrollIntoView(_profileRows[activeIndex]);
            }
            else if (_profileRows.Count > 0 && ProfilesList.SelectedIndex < 0)
            {
                ProfilesList.SelectedIndex = 0;
            }
        }
        finally
        {
            _isRefreshingProfiles = false;
        }
    }

    private void SelectActiveProfileRow()
    {
        var activeIndex = _profileRows
            .Select((row, index) => new { row, index })
            .FirstOrDefault(item => item.row.Profile.Id == _settings.ActiveProfileId)?.index ?? -1;
        _isRefreshingProfiles = true;
        try
        {
            ProfilesList.SelectedIndex = activeIndex;
        }
        finally
        {
            _isRefreshingProfiles = false;
        }
    }

    private static string? ProfileGroupKey(ProxyProfile profile)
    {
        var isSubscription = string.Equals(
                profile.SourceKind,
                ProfileSourceKinds.PasarGuard,
                StringComparison.OrdinalIgnoreCase)
            || string.Equals(
                profile.SourceKind,
                ProfileSourceKinds.Watcher,
                StringComparison.OrdinalIgnoreCase);
        return isSubscription && !string.IsNullOrWhiteSpace(profile.SubscriptionUrl)
            ? $"{profile.SourceKind}\n{profile.SubscriptionUrl.Trim()}"
            : null;
    }

    private void QueueSubscriptionReminder(SubscriptionReminder reminder)
    {
        if (!Dispatcher.CheckAccess())
        {
            _ = Dispatcher.BeginInvoke(() => QueueSubscriptionReminder(reminder));
            return;
        }

        if (_exitRequested)
        {
            return;
        }

        _subscriptionReminders.Enqueue(reminder);
        if (SubscriptionReminderOverlay.Visibility != Visibility.Visible)
        {
            ShowNextSubscriptionReminder();
        }
    }

    private void ShowNextSubscriptionReminder()
    {
        if (_subscriptionReminders.Count == 0)
        {
            SubscriptionReminderOverlay.Visibility = Visibility.Collapsed;
            return;
        }

        var reminder = _subscriptionReminders.Dequeue();
        SubscriptionReminderText.Text =
            $"Сегодня день обновления подписки для подключения {reminder.ConnectionId}. " +
            "Пожалуйста, обновите подписку в панели управления.";
        SubscriptionReminderOverlay.Visibility = Visibility.Visible;
        if (!IsVisible)
        {
            Show();
        }
        WindowState = WindowState.Normal;
        Activate();
    }

    private void DismissSubscriptionReminder_Click(object sender, RoutedEventArgs e)
    {
        SubscriptionReminderOverlay.Visibility = Visibility.Collapsed;
        ShowNextSubscriptionReminder();
    }

    private void UpdateSnapshot(ConnectionSnapshot snapshot)
    {
        switch (snapshot.State)
        {
            case ConnectionStates.Connected:
                _errorResetTimer.Stop();
                MainStateText.Text = "подключено";
                MainStateText.Foreground = (System.Windows.Media.Brush)FindResource("AccentBrush");
                MainLine1Text.Text = string.Empty;
                MainLine1Text.Visibility = Visibility.Collapsed;
                MainLine2Text.Visibility = Visibility.Visible;
                UpdateSessionTime();
                break;
            case ConnectionStates.Error:
                _errorResetTimer.Stop();
                _errorResetTimer.Start();
                MainStateText.Text = "ошибка!";
                MainStateText.Foreground = (System.Windows.Media.Brush)FindResource("RedBrush");
                MainLine1Text.Text = string.Empty;
                MainLine1Text.Visibility = Visibility.Collapsed;
                MainLine2Text.Visibility = Visibility.Visible;
                MainLine2Text.Text = ToShortError(snapshot.LastError);
                break;
            case ConnectionStates.Connecting:
                _errorResetTimer.Stop();
                MainStateText.Text = "...";
                MainStateText.Foreground = System.Windows.Media.Brushes.White;
                MainLine1Text.Text = string.Empty;
                MainLine1Text.Visibility = Visibility.Collapsed;
                MainLine2Text.Text = string.Empty;
                MainLine2Text.Visibility = Visibility.Collapsed;
                break;
            default:
                _errorResetTimer.Stop();
                MainStateText.Text = "ТЫК!";
                MainStateText.Foreground = System.Windows.Media.Brushes.White;
                MainLine1Text.Text = string.Empty;
                MainLine2Text.Text = string.Empty;
                MainLine1Text.Visibility = Visibility.Collapsed;
                MainLine2Text.Visibility = Visibility.Collapsed;
                break;
        }

        if (_trayIcon is not null)
        {
            _trayIcon.Text = $"Cake Proxy VPN: {MainStateText.Text}";
        }

        UpdateTrayMenuState();
    }

    private void UpdateRoutingButtons()
    {
        var activeBrush = (System.Windows.Media.Brush)FindResource("AccentBrush");
        var inactiveBrush = System.Windows.Media.Brushes.White;
        RussiaModeButton.Foreground = _settings.RoutingMode == RoutingModes.RussiaSmart ? activeBrush : inactiveBrush;
        GlobalModeButton.Foreground = _settings.RoutingMode == RoutingModes.GlobalProxy ? activeBrush : inactiveBrush;
        WhitelistModeButton.Foreground = _settings.RoutingMode == RoutingModes.Whitelist ? activeBrush : inactiveBrush;
        BlacklistModeButton.Foreground = _settings.RoutingMode == RoutingModes.Blacklist ? activeBrush : inactiveBrush;
    }

    private void ShowSettingsMessage(string message, System.Windows.Media.Brush brush)
    {
        SettingsMessageText.Foreground = brush;
        SettingsMessageText.Text = message;
    }

    private async Task DisconnectForShutdownAsync()
    {
        _connected = false;
        _connectedAt = null;
        _sessionTimer.Stop();
        UpdateSnapshot(new ConnectionSnapshot
        {
            State = ConnectionStates.Disconnected,
            RoutingMode = _settings.RoutingMode,
            UpdatedAt = DateTimeOffset.UtcNow
        });

        await Task.Run(() => _controller.DisconnectAsync());
        UpdateSnapshot(_controller.Snapshot);
    }

    private static string? FindInstalledUninstaller()
    {
        return Directory.Exists(AppContext.BaseDirectory)
            ? Directory.EnumerateFiles(AppContext.BaseDirectory, "unins*.exe", SearchOption.TopDirectoryOnly)
                .OrderBy(path => path, StringComparer.OrdinalIgnoreCase)
                .FirstOrDefault()
            : null;
    }

    private static void StartDelayedUninstaller(string uninstallerPath)
    {
        var workingDirectory = Path.GetDirectoryName(uninstallerPath) ?? AppContext.BaseDirectory;
        var command = $"/c timeout /t 2 /nobreak >nul & \"{uninstallerPath}\" /VERYSILENT /SUPPRESSMSGBOXES /NORESTART";
        Process.Start(new ProcessStartInfo
        {
            FileName = "cmd.exe",
            Arguments = command,
            WorkingDirectory = workingDirectory,
            UseShellExecute = false,
            CreateNoWindow = true,
            WindowStyle = ProcessWindowStyle.Hidden
        });
    }

    private async Task RunUiAsync(Func<Task> action)
    {
        if (_busy)
        {
            return;
        }

        try
        {
            _busy = true;
            await action();
        }
        catch (Exception ex)
        {
            ShowSettingsMessage(ex.Message, System.Windows.Media.Brushes.Firebrick);
            UpdateSnapshot(_controller.Snapshot with { State = ConnectionStates.Error, LastError = ex.Message });
        }
        finally
        {
            _busy = false;
            UpdateTrayMenuState();
        }
    }

    private void ShowScreen(UIElement screen)
    {
        ClearTransientMessages();
        EntryScreen.Visibility = Visibility.Collapsed;
        GuideScreen.Visibility = Visibility.Collapsed;
        MainScreen.Visibility = Visibility.Collapsed;
        ConnectionsScreen.Visibility = Visibility.Collapsed;
        AddConnectionScreen.Visibility = Visibility.Collapsed;
        SettingsScreen.Visibility = Visibility.Collapsed;
        RoutingSettingsScreen.Visibility = Visibility.Collapsed;
        RuleSettingsScreen.Visibility = Visibility.Collapsed;
        RuleDetailsScreen.Visibility = Visibility.Collapsed;
        ConnectionJournalScreen.Visibility = Visibility.Collapsed;
        if (ReferenceEquals(screen, SettingsScreen))
        {
            UpdateSettingsView();
        }

        screen.Visibility = Visibility.Visible;
        UpdateTopBar(screen);
    }

    private void ClearTransientMessages()
    {
        AddConnectionMessageText.Text = string.Empty;
        AddConnectionMessageText.Foreground = System.Windows.Media.Brushes.White;
        SettingsMessageText.Text = string.Empty;
        SettingsMessageText.Foreground = System.Windows.Media.Brushes.White;
    }

    private void UpdateTopBar(UIElement screen)
    {
        TopBar.Background = (System.Windows.Media.Brush)FindResource("ShellBrush");
        var backgroundFile = ReferenceEquals(screen, ConnectionsScreen)
            ? "connections-background.png"
            : ReferenceEquals(screen, AddConnectionScreen)
                ? "add-connection-background.png"
                : ReferenceEquals(screen, SettingsScreen) || ReferenceEquals(screen, ConnectionJournalScreen)
                    ? "settings-background.png"
                    : ReferenceEquals(screen, RoutingSettingsScreen) ||
                      ReferenceEquals(screen, RuleSettingsScreen) ||
                      ReferenceEquals(screen, RuleDetailsScreen)
                        ? "routing-background.png"
                        : "client-background.png";
        WindowBackgroundImage.Source = new BitmapImage(
            new Uri($"Assets/Backgrounds/{backgroundFile}", UriKind.Relative));
        TopMinimizeText.Foreground = System.Windows.Media.Brushes.White;
        TopCloseText.Foreground = System.Windows.Media.Brushes.White;
    }

    private bool HasCompletedOnboarding()
    {
        return File.Exists(GetOnboardingPath());
    }

    private string GetOnboardingPath()
    {
        return System.IO.Path.Combine(_controller.Paths.DataDirectory, OnboardingFileName);
    }

    private static string ToShortError(string? error)
    {
        if (string.IsNullOrWhiteSpace(error))
        {
            return "не удалось подключиться";
        }

        var lower = error.ToLowerInvariant();
        if (lower.Contains("no connections") || lower.Contains("no profiles") || lower.Contains("нет проф"))
        {
            return "нет подключений";
        }
        if (lower.Contains("subscription") || lower.Contains("подпис") || lower.Contains("url"))
        {
            return "ошибка подписки";
        }

        if (lower.Contains("server") || lower.Contains("http") || lower.Contains("xray"))
        {
            return "ошибка сервера";
        }

        return "ошибка устройства";
    }

    private static T? FindParent<T>(DependencyObject? source) where T : DependencyObject
    {
        while (source is not null)
        {
            if (source is T match)
            {
                return match;
            }

            source = VisualTreeHelper.GetParent(source);
        }

        return null;
    }

    private void InitializeTray()
    {
        _trayIconImage = LoadTrayIcon();
        _trayTurnOnItem = new Forms.ToolStripMenuItem("Включить");
        _trayTurnOffItem = new Forms.ToolStripMenuItem("Выключить");

        _trayIcon = new Forms.NotifyIcon
        {
            Icon = _trayIconImage,
            Text = "Cake Proxy VPN",
            Visible = true,
            ContextMenuStrip = new Forms.ContextMenuStrip()
        };

        _trayTurnOnItem.Click += (_, _) => QueueUiTask(TurnOnAsync);
        _trayTurnOffItem.Click += (_, _) => QueueUiTask(TurnOffAsync);
        _trayIcon.ContextMenuStrip.Items.AddRange(new Forms.ToolStripItem[]
        {
            _trayTurnOnItem,
            _trayTurnOffItem,
            new Forms.ToolStripSeparator(),
            new Forms.ToolStripMenuItem("Открыть", null, (_, _) => QueueUiAction(OpenFromTray)),
            new Forms.ToolStripMenuItem("Выйти", null, (_, _) => QueueUiAction(ExitFromTray))
        });
        _trayIcon.DoubleClick += (_, _) => QueueUiAction(OpenFromTray);
        UpdateTrayMenuState();
    }

    private void OpenFromTray()
    {
        Show();
        WindowState = WindowState.Normal;
        ResetWindowVisualState();
        Activate();
    }

    public void ActivateFromExternalLaunch()
    {
        OpenFromTray();
    }

    private void ExitFromTray()
    {
        _exitRequested = true;
        Close();
    }

    private void QueueUiAction(Action action)
    {
        _ = Dispatcher.BeginInvoke(action);
    }

    private void QueueUiTask(Func<Task> action)
    {
        _ = Dispatcher.BeginInvoke(new Action(async () => await action()));
    }

    private void UpdateTrayMenuState()
    {
        if (_trayTurnOnItem is null || _trayTurnOffItem is null)
        {
            return;
        }

        _trayTurnOnItem.Enabled = !_busy && !_connected;
        _trayTurnOffItem.Enabled = !_busy && _connected;
    }

    private static System.Drawing.Icon LoadTrayIcon()
    {
        var iconPath = Path.Combine(AppContext.BaseDirectory, "Assets", "Icons", "app.ico");
        if (File.Exists(iconPath))
        {
            return new System.Drawing.Icon(iconPath);
        }

        return (System.Drawing.Icon)System.Drawing.SystemIcons.Application.Clone();
    }

    private sealed record ProfileRow(
        int Index,
        ProxyProfile Profile,
        bool IsActive,
        bool IsGrouped,
        bool IsGroupFirst,
        bool IsGroupLast)
    {
        public string Label => $"{Index}. {Profile.Name}";
    }

    [DllImport("user32.dll", EntryPoint = "GetWindowLongPtr", SetLastError = true)]
    private static extern IntPtr GetWindowLongPtr(IntPtr hWnd, int nIndex);

    [DllImport("user32.dll", EntryPoint = "SetWindowLongPtr", SetLastError = true)]
    private static extern IntPtr SetWindowLongPtr(IntPtr hWnd, int nIndex, IntPtr dwNewLong);

    [DllImport("shell32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern int SetCurrentProcessExplicitAppUserModelID(string appId);

    [DllImport("dwmapi.dll")]
    private static extern int DwmSetWindowAttribute(IntPtr hwnd, int attribute, ref int value, int valueSize);
}
