using LibreHardwareMonitor.Hardware;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using System.Windows.Input;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Controls;
using System.Windows.Media.Animation;
using System.Windows.Media;
using System.Windows.Threading;
using PerformanceOverlay.PluginApi;
using Forms = System.Windows.Forms;

namespace PerformanceOverlay;

public partial class MainWindow : Window
{
    private const int GwlExStyle = -20;
    private const int WsExTransparent = 0x20;
    private const int WsExToolWindow = 0x80;
    private const int WsExLayered = 0x80000;

    private const int HotkeyIdReset = 1;
    private const int HotkeyIdExit = 2;
    private const int HotkeyIdReload = 3;
    private const uint ModAlt = 0x0001;
    private const uint ModControl = 0x0002;
    private const uint ModShift = 0x0004;
    private const uint ModWin = 0x0008;
    private const uint ModNoRepeat = 0x4000;
    private const int WmHotkey = 0x0312;
    private const string PluginCatalogUrl = "https://github.com/LeoCvier/Performance-Overlay-Plugins";
    private string LegacyCustomizationPath => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "PerformanceOverlay", "customizable-overlay.json");
    private static readonly string[] CoreMetricOrder = ["FPS AVG", "FPS MAX", "FPS MIN", "CPU", "CPU TEMP", "RAM", "GPU", "GPU TEMP"];
    private static readonly string[] MetricElementNames = ["FpsAvg", "FpsMax", "FpsMin", "CpuLoad", "CpuTemp", "RamLoad", "GpuLoad", "GpuTemp"];
    private static readonly string[] SeparatorElementNames = ["Sep1", "Sep2", "Sep3", "Sep4", "Sep5", "Sep6", "Sep7"];

    private sealed class HotkeyBinding
    {
        public uint Modifiers { get; set; }
        public uint Key { get; set; }
        public string Display { get; set; } = "";
        public HotkeyBinding Clone() => new() { Modifiers = Modifiers, Key = Key, Display = Display };
    }

    private readonly Dictionary<int, HotkeyBinding> _hotkeys = new()
    {
        [HotkeyIdReset] = new() { Modifiers = ModControl | ModShift, Key = 0x52, Display = "Ctrl + Shift + R" },
        [HotkeyIdExit] = new() { Modifiers = ModControl | ModAlt, Key = 0x51, Display = "Ctrl + Alt + Q" },
        [HotkeyIdReload] = new() { Modifiers = ModControl | ModAlt, Key = 0x4C, Display = "Ctrl + Alt + L" }
    };

    private System.Windows.Media.Color _accentColor = System.Windows.Media.Color.FromRgb(53, 221, 240);
    private string SettingsPath => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "PerformanceOverlay", "settings.json");
    private string PluginDirectory => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "PerformanceOverlay", "Plugins");
    private string _overlayPosition = "Top Left";
    private string _uiLanguage = "English";
    private double _overlayScale = 1.0;
    private double _hoverTransparency = 65;
    private double _hoverRadius = 56;
    private string _selectedMonitor = "";
    private readonly List<string> _metricOrder = CoreMetricOrder.ToList();
    private readonly HashSet<string> _enabledMetrics = new(new[] { "FPS AVG", "FPS MAX", "FPS MIN", "CPU", "RAM", "GPU" }, StringComparer.OrdinalIgnoreCase);
    private Forms.ToolStripMenuItem? _pluginMenu;
    private readonly OverlayPluginManager _pluginManager = new();
    private readonly List<LoadedOverlayPlugin> _loadedPlugins = new();
    private readonly Dictionary<LoadedOverlayPlugin, FrameworkElement> _pluginContainers = new();
    private readonly List<string> _pluginLoadErrors = new();

    private readonly Computer _computer = new()
    {
        IsCpuEnabled = true,
        IsGpuEnabled = true,
        IsMemoryEnabled = false,
        IsMotherboardEnabled = false,
        IsControllerEnabled = false,
        IsNetworkEnabled = false,
        IsStorageEnabled = false
    };

    private readonly DispatcherTimer _timer = new()
    {
        Interval = TimeSpan.FromSeconds(1)
    };

    private FpsCaptureService? _fpsCapture;
    private int _loggedDwmFallback;
    private int[] _fpsTargetProcessIds = Array.Empty<int>();
    private string[] _fpsTargetProcessNames = Array.Empty<string>();
    private readonly object _fpsLock = new();
    private DateTime _lastFpsDataUtc = DateTime.UtcNow;
    private DateTime? _fpsDashSinceUtc;
    private static readonly HashSet<string> NonRenderingShellProcesses = new(StringComparer.OrdinalIgnoreCase)
    {
        "ShellExperienceHost",
        "StartMenuExperienceHost",
        "SearchHost",
        "SearchApp",
        "TextInputHost"
    };

    private double _maxFps;
    private double _minFps = double.PositiveInfinity;

    private int _foregroundProcessId;

    private sealed class MetricState
    {
        public required TextBlock Block { get; init; }
        public required string Label { get; init; }
        public DateTime LastSeenUtc { get; set; } = DateTime.MinValue;
        public bool IsRevealed { get; set; }
        public bool IsPending { get; set; }
    }

    private readonly Dictionary<string, MetricState> _metrics = new();
    private static readonly TimeSpan MetricTimeout = TimeSpan.FromMinutes(5);
    private static readonly TimeSpan FpsNoDataTimeout = TimeSpan.FromSeconds(5);
    private static readonly TimeSpan FpsDashGracePeriod = TimeSpan.FromSeconds(5);
    private HwndSource? _source;
    private bool _isStopping;
    private bool _isFullReloading;
    private bool _fpsReceived;
    private bool _resetFlash;
    private Forms.NotifyIcon? _trayIcon;
    private Forms.ContextMenuStrip? _trayMenu;
    private CoreSettingsWindow? _coreSettingsWindow;

    private readonly DispatcherTimer _resetFlashTimer = new()
    {
        Interval = TimeSpan.FromMilliseconds(650)
    };
    private readonly DispatcherTimer _hoverOpacityTimer = new() { Interval = TimeSpan.FromMilliseconds(40) };
    private double _lastHoverOpacity = -1;

    [StructLayout(LayoutKind.Sequential)]
    private struct CursorPoint { public int X; public int Y; }

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool GetCursorPos(out CursorPoint point);

    public MainWindow()
    {
        InitializeComponent();

        InitializeMetricStates();
        LoadSettings();
        SetText(FpsAvg, "FPS AVG", "—");
        SetText(FpsMax, "FPS MAX", "—");
        SetText(FpsMin, "FPS MIN", "—");

        Loaded += OnLoaded;
        SizeChanged += (_, _) => ApplyOverlayPosition();
        Closed += OnClosed;

        _timer.Tick += (_, _) => { UpdateHardware(); RefreshMetricVisibility(); };
        _hoverOpacityTimer.Tick += (_, _) => UpdateHoverTransparency();

        _resetFlashTimer.Tick += (_, _) =>
        {
            _resetFlashTimer.Stop();
            _resetFlash = false;

            SetText(FpsMax, "FPS MAX",
                _maxFps > 0 ? $"{_maxFps:0}" : "—");
            SetText(FpsMin, "FPS MIN",
                double.IsFinite(_minFps) ? $"{_minFps:0}" : "—");
        };
    }

    private void InitializeMetricStates()
    {
        _metrics["FPS AVG"] = new() { Block = FpsAvg, Label = "FPS AVG" };
        _metrics["FPS MAX"] = new() { Block = FpsMax, Label = "FPS MAX" };
        _metrics["FPS MIN"] = new() { Block = FpsMin, Label = "FPS MIN" };
        _metrics["CPU"] = new() { Block = CpuLoad, Label = "CPU" };
        _metrics["CPU TEMP"] = new() { Block = CpuTemp, Label = "CPU TEMP" };
        _metrics["RAM"] = new() { Block = RamLoad, Label = "RAM" };
        _metrics["GPU"] = new() { Block = GpuLoad, Label = "GPU" };
        _metrics["GPU TEMP"] = new() { Block = GpuTemp, Label = "GPU TEMP" };
    }

    private void UpdateMetric(string label, string value, bool revealImmediately = false)
    {
        if (!_metrics.TryGetValue(label, out var metric)) return;
        metric.LastSeenUtc = DateTime.UtcNow;
        if (label == "FPS AVG") _lastFpsDataUtc = metric.LastSeenUtc;
        metric.Block.Tag = value;
        if (revealImmediately)
        {
            metric.IsRevealed = true;
            metric.IsPending = false;
            SetText(metric.Block, label, value);
        }
        else
        {
            if (!metric.IsRevealed) metric.IsPending = true;
            if (metric.IsRevealed) SetText(metric.Block, label, value);
        }
        RefreshMetricVisibility();
    }

    private void RefreshMetricVisibility()
    {
        var now = DateTime.UtcNow;
        var fpsAge = now - _lastFpsDataUtc;

        if (!_fpsReceived)
        {
            _fpsDashSinceUtc ??= _lastFpsDataUtc;
        }
        else if (fpsAge >= FpsNoDataTimeout)
        {
            _fpsDashSinceUtc ??= _lastFpsDataUtc + FpsNoDataTimeout;
        }
        else
        {
            _fpsDashSinceUtc = null;
        }

        var showFpsDashes = _fpsDashSinceUtc is { } dashSince &&
                            now - dashSince < FpsDashGracePeriod;
        var showFpsValues = _fpsDashSinceUtc is null;
        if (showFpsDashes)
        {
            SetText(FpsAvg, "FPS AVG", "—");
            SetText(FpsMax, "FPS MAX", "—");
            SetText(FpsMin, "FPS MIN", "—");
        }

        foreach (var metric in _metrics.Values)
        {
            string metricKey = metric.Label.StartsWith("FPS ", StringComparison.Ordinal)
                ? metric.Label
                : metric.Label switch
                {
                    "CPU LOAD" => "CPU",
                    "RAM LOAD" => "RAM",
                    "GPU LOAD" => "GPU",
                    _ => metric.Label
                };
            bool enabledByPlugins = _loadedPlugins.All(plugin =>
                plugin.Instance is not IOverlayMetricVisibilityFilter filter || filter.IsMetricEnabled(metricKey));
            bool enabledByCore = _enabledMetrics.Contains(metricKey);
            if (metric.Label.StartsWith("FPS ", StringComparison.Ordinal))
            {
                metric.IsRevealed = showFpsValues || showFpsDashes;
                metric.IsPending = false;
                metric.Block.Visibility = metric.IsRevealed && enabledByPlugins && enabledByCore ? Visibility.Visible : Visibility.Collapsed;
                continue;
            }

            if (metric.LastSeenUtc == DateTime.MinValue || now - metric.LastSeenUtc > MetricTimeout)
            {
                metric.IsRevealed = false;
                metric.IsPending = false;
                metric.Block.Visibility = Visibility.Collapsed;
            }
            else
            {
                metric.Block.Visibility = metric.IsRevealed && enabledByPlugins && enabledByCore ? Visibility.Visible : Visibility.Collapsed;
            }
        }

        AvailabilityDot.Visibility = _metrics.Values.Any(m => _enabledMetrics.Contains(m.Label) && m.IsPending &&
            m.LastSeenUtc != DateTime.MinValue && now - m.LastSeenUtc <= MetricTimeout)
            ? Visibility.Visible : Visibility.Collapsed;

        // Separators are shown only between two visible values.
        UpdateOverlaySeparators();
    }

    private void RevealAvailableMetrics()
    {
        var now = DateTime.UtcNow;
        foreach (var metric in _metrics.Values)
        {
            if (metric.Label.StartsWith("FPS ", StringComparison.Ordinal))
                continue;

            if (metric.LastSeenUtc != DateTime.MinValue && now - metric.LastSeenUtc <= MetricTimeout)
            {
                metric.IsRevealed = true;
                metric.IsPending = false;
                SetText(metric.Block, metric.Label, metric.Block.Tag as string ?? "—");
            }
        }
        RefreshMetricVisibility();
    }

    private void SetFpsStatus()
    {
        SetText(FpsAvg, "FPS AVG", "—");
    }

    private void OnLoaded(object sender, RoutedEventArgs e)
    {
        LogFpsDiagnostic($"Overlay started; pid={Environment.ProcessId}; base={AppContext.BaseDirectory}");
        InitializeSystemTray();
        LoadInstalledPlugins();
        SetAccentColor(_accentColor);
        ApplyOverlayScale();
        ApplyMetricOrder();
        _hoverOpacityTimer.Start();

        // Position is configurable from the system tray.
        Topmost = true;
        ApplyOverlayPosition();

        var hwnd = new WindowInteropHelper(this).Handle;

        // Click-through and transparent window
        var style = GetWindowLongPtr(hwnd, GwlExStyle).ToInt64();

        style |= WsExTransparent |
                 WsExToolWindow |
                 WsExLayered;

        SetWindowLongPtr(
            hwnd,
            GwlExStyle,
            new IntPtr(style)
        );

        _source = HwndSource.FromHwnd(hwnd);
        _source?.AddHook(WndProc);

        RegisterConfiguredHotkeys(hwnd, showErrors: true);

        try
        {
            _computer.Open();
        }
        catch { }

        StartFpsCapture();

        _timer.Start();

        foreach (var metric in _metrics.Values)
            if (!metric.Label.StartsWith("FPS ", StringComparison.Ordinal))
                metric.Block.Visibility = Visibility.Collapsed;
        RefreshMetricVisibility();
        if (Environment.GetCommandLineArgs().Any(arg => arg.Equals("--settings", StringComparison.OrdinalIgnoreCase)))
            Dispatcher.BeginInvoke(new Action(() => OpenCoreSettings("overlay")));
    }


    // System tray
    private void InitializeSystemTray()
    {
        try
        {
            string iconPath = Path.Combine(AppContext.BaseDirectory, "app.ico");
            _trayIcon = new Forms.NotifyIcon
            {
                Icon = File.Exists(iconPath)
                    ? new System.Drawing.Icon(iconPath)
                    : System.Drawing.SystemIcons.Application,
                Text = "Performance Overlay",
                Visible = true
            };

            _trayMenu = new Forms.ContextMenuStrip();
            _trayMenu.Items.Add(Ui("Settings…"), null, (_, _) => OpenCoreSettings());
            _trayMenu.Items.Add(Ui("Show overlay"), null, (_, _) => ShowOverlayFromTray());
            _trayMenu.Items.Add(Ui("Hide overlay"), null, (_, _) => HideOverlayToTray());
            _trayMenu.Items.Add(new Forms.ToolStripSeparator());

            _pluginMenu = new Forms.ToolStripMenuItem(Ui("Plugins"));
            _pluginMenu.DropDownOpening += (_, _) => RefreshPluginMenu();
            _trayMenu.Items.Add(_pluginMenu);

            _trayMenu.Items.Add(Ui("Reload everything"), null, async (_, _) => await ReloadAllAsync());
            _trayMenu.Items.Add(Ui("Configure hotkeys…"), null, (_, _) => OpenCoreSettings("shortcuts"));
            _trayMenu.Items.Add(new Forms.ToolStripSeparator());
            _trayMenu.Items.Add(Ui("Help"), null, (_, _) => OpenCoreSettings("help"));
            _trayMenu.Items.Add(new Forms.ToolStripSeparator());
            var version = typeof(MainWindow).Assembly.GetName().Version;
            var versionItem = new Forms.ToolStripMenuItem(string.Format(Ui("Version {0}"), version?.ToString(3) ?? "unknown"))
            {
                Enabled = false
            };
            _trayMenu.Items.Add(versionItem);
            _trayMenu.Items.Add(new Forms.ToolStripSeparator());
            _trayMenu.Items.Add(Ui("Exit"), null, (_, _) => StopOverlayAnimation());
            _trayIcon.ContextMenuStrip = _trayMenu;
            _trayIcon.MouseClick += (_, e) =>
            {
                if (e.Button == Forms.MouseButtons.Left) OpenCoreSettings();
            };
        }
        catch (Exception ex)
        {
            System.Windows.MessageBox.Show($"The system tray icon could not be initialized:\n{ex.Message}",
                "Performance Overlay", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
    }

    private void LoadInstalledPlugins()
    {
        try
        {
            Directory.CreateDirectory(PluginDirectory);
            foreach (var folder in Directory.GetDirectories(PluginDirectory))
            {
                if (Path.GetFileName(folder).Contains("CustomizableOverlay", StringComparison.OrdinalIgnoreCase)) continue;
                var assemblyPath = Path.Combine(folder, Path.GetFileName(folder) + ".dll");
                if (!File.Exists(assemblyPath)) continue;

                try { LoadPluginAssembly(assemblyPath); }
                catch (Exception ex)
                {
                    _pluginLoadErrors.Add($"{Path.GetFileName(folder)}: {ex.Message}");
                }
            }
        }
        catch (Exception ex)
        {
            _pluginLoadErrors.Add(ex.Message);
        }

        RefreshPluginMenu();
    }

    private void RefreshPluginMenu()
    {
        if (_pluginMenu is null) return;
        _pluginMenu.DropDownItems.Clear();
        _pluginMenu.Text = Ui("Plugins");
        _pluginMenu.DropDownItems.Add(Ui("Load plugin…"), null, (_, _) => LoadPluginFromDialog());
        _pluginMenu.DropDownItems.Add(Ui("Discover"), null, (_, _) => OpenPluginCatalog());
        _pluginMenu.DropDownItems.Add(new Forms.ToolStripSeparator());
        _pluginMenu.DropDownItems.Add(Ui("Open plugins folder"), null, (_, _) => OpenPluginFolder());
        _pluginMenu.DropDownItems.Add(new Forms.ToolStripSeparator());

        if (_loadedPlugins.Count == 0 && _pluginLoadErrors.Count == 0)
        {
            _pluginMenu.DropDownItems.Add(Ui("No plugins loaded yet.")).Enabled = false;
            return;
        }

        foreach (var plugin in _loadedPlugins)
        {
            var item = new Forms.ToolStripMenuItem(plugin.Instance.Name)
            {
                CheckOnClick = true,
                Checked = _pluginContainers[plugin].Visibility == Visibility.Visible,
                ToolTipText = plugin.Instance.Description
            };
            item.CheckedChanged += (_, _) =>
                _pluginContainers[plugin].Visibility = item.Checked ? Visibility.Visible : Visibility.Collapsed;
            _pluginMenu.DropDownItems.Add(item);
        }

        if (_pluginLoadErrors.Count > 0)
        {
            _pluginMenu.DropDownItems.Add(new Forms.ToolStripSeparator());
            var errors = new Forms.ToolStripMenuItem(string.Format(Ui("Plugin load errors ({0})"), _pluginLoadErrors.Count))
            {
                ToolTipText = string.Join(Environment.NewLine, _pluginLoadErrors)
            };
            errors.Click += (_, _) => System.Windows.MessageBox.Show(
                string.Join(Environment.NewLine + Environment.NewLine, _pluginLoadErrors),
                Ui("Performance Overlay – Plugin errors"),
                MessageBoxButton.OK,
                MessageBoxImage.Warning);
            _pluginMenu.DropDownItems.Add(errors);
        }
    }

    private void LoadPluginFromDialog()
    {
        var permission = System.Windows.MessageBox.Show(
            Ui("Plugins run inside PerformanceOverlay with the same permissions as the application. Only load plugins from sources you trust."),
            Ui("Load plugin"),
            MessageBoxButton.YesNo,
            MessageBoxImage.Warning);
        if (permission != MessageBoxResult.Yes) return;

        Directory.CreateDirectory(PluginDirectory);
        using var dialog = new Forms.OpenFileDialog
        {
            Title = Ui("Select a PerformanceOverlay plugin"),
            Filter = "PerformanceOverlay plugin assemblies (*.dll)|*.dll",
            CheckFileExists = true,
            InitialDirectory = PluginDirectory
        };
        if (dialog.ShowDialog() != Forms.DialogResult.OK) return;

        var sourcePath = Path.GetFullPath(dialog.FileName);
        var pluginName = Path.GetFileNameWithoutExtension(sourcePath);
        var pluginFolder = Path.Combine(PluginDirectory, pluginName);
        var assemblyPath = Path.Combine(pluginFolder, pluginName + ".dll");

        try
        {
            if (!Path.GetDirectoryName(sourcePath)!.Equals(pluginFolder, StringComparison.OrdinalIgnoreCase))
            {
                if (Directory.Exists(pluginFolder))
                    throw new IOException($"A plugin named '{pluginName}' is already installed.");

                CopyPluginFiles(Path.GetDirectoryName(sourcePath)!, pluginFolder);
            }

            LoadPluginAssembly(assemblyPath);
            _pluginLoadErrors.RemoveAll(error => error.StartsWith(pluginName + ":", StringComparison.OrdinalIgnoreCase));
            RefreshPluginMenu();
        }
        catch (Exception ex)
        {
            _pluginLoadErrors.Add($"{pluginName}: {ex.Message}");
            RefreshPluginMenu();
            System.Windows.MessageBox.Show(ex.Message, Ui("Plugin could not be loaded"), MessageBoxButton.OK, MessageBoxImage.Error);
        }
    }

    private static void CopyPluginFiles(string sourceFolder, string destinationFolder)
    {
        foreach (var sourcePath in Directory.EnumerateFiles(sourceFolder, "*", SearchOption.AllDirectories))
        {
            var extension = Path.GetExtension(sourcePath);
            if (!extension.Equals(".dll", StringComparison.OrdinalIgnoreCase) &&
                !extension.Equals(".json", StringComparison.OrdinalIgnoreCase) &&
                !extension.Equals(".config", StringComparison.OrdinalIgnoreCase))
                continue;

            var relativePath = Path.GetRelativePath(sourceFolder, sourcePath);
            var destinationPath = Path.Combine(destinationFolder, relativePath);
            Directory.CreateDirectory(Path.GetDirectoryName(destinationPath)!);
            File.Copy(sourcePath, destinationPath);
        }
    }

    private void LoadPluginAssembly(string assemblyPath)
    {
        if (_loadedPlugins.Any(plugin => plugin.AssemblyPath.Equals(assemblyPath, StringComparison.OrdinalIgnoreCase)))
            return;

        var plugin = _pluginManager.Load(assemblyPath);
        var container = new StackPanel
        {
            Orientation = System.Windows.Controls.Orientation.Horizontal,
            VerticalAlignment = VerticalAlignment.Center
        };
        container.Children.Add(new TextBlock
        {
            Text = "  │  ",
            Foreground = new SolidColorBrush(System.Windows.Media.Color.FromRgb(170, 176, 184)),
            VerticalAlignment = VerticalAlignment.Center
        });
        plugin.View.Margin = new Thickness(0);
        plugin.View.VerticalAlignment = VerticalAlignment.Center;
        container.Children.Add(plugin.View);
        _loadedPlugins.Add(plugin);
        _pluginContainers.Add(plugin, container);
        OverlayContent.Children.Add(container);
        UpdateLayout();
        ApplyOverlayPosition();
    }

    private void OpenPluginFolder()
    {
        Directory.CreateDirectory(PluginDirectory);
        Process.Start(new ProcessStartInfo(PluginDirectory) { UseShellExecute = true });
    }

    private static void OpenPluginCatalog()
    {
        Process.Start(new ProcessStartInfo(PluginCatalogUrl) { UseShellExecute = true });
    }

    private void SetOverlayPosition(string position)
    {
        _overlayPosition = position;
        ApplyOverlayPosition();
        SaveSettings();
    }

    private void SetOverlayScale(double value) { _overlayScale = Math.Clamp(value, .65, 2.2); ApplyOverlayScale(); SaveSettings(); }
    private void SetHoverTransparency(double value) { _hoverTransparency = Math.Clamp(value, 0, 100); _lastHoverOpacity = -1; SaveSettings(); }
    private void SetHoverRadius(double value) { _hoverRadius = Math.Clamp(value, 0, 500); SaveSettings(); }
    private void SetSelectedMonitor(string device) { _selectedMonitor = device; ApplyOverlayPosition(); SaveSettings(); }
    private void SetMetricEnabled(string metric, bool enabled) { if (enabled) _enabledMetrics.Add(metric); else _enabledMetrics.Remove(metric); RefreshMetricVisibility(); SaveSettings(); }
    private void MoveMetric(string metric, int direction)
    {
        int index = _metricOrder.FindIndex(x => x.Equals(metric, StringComparison.OrdinalIgnoreCase)), next = index + direction;
        if (index < 0 || next < 0 || next >= _metricOrder.Count) return;
        (_metricOrder[index], _metricOrder[next]) = (_metricOrder[next], _metricOrder[index]); ApplyMetricOrder(); RefreshMetricVisibility(); SaveSettings();
    }
    private void ApplyOverlayPosition()
    {
        if (!IsLoaded) return;
        UpdateLayout();
        var screen = GetSelectedMonitor();
        var area = screen is null ? SystemParameters.WorkArea : GetWorkAreaInDips(screen);
        const double margin = 8;
        Left = _overlayPosition switch
        {
            "Top Center" => area.Left + (area.Width - ActualWidth) / 2,
            "Top Right" => area.Right - ActualWidth - margin,
            _ => area.Left + margin
        };
        Top = area.Top + margin;
    }

    private Forms.Screen? GetSelectedMonitor()
    {
        var screens = Forms.Screen.AllScreens;
        if (screens.Length == 0) return null;
        return screens.FirstOrDefault(screen => screen.DeviceName.Equals(_selectedMonitor, StringComparison.OrdinalIgnoreCase))
            ?? Forms.Screen.PrimaryScreen ?? screens[0];
    }

    private Rect GetWorkAreaInDips(Forms.Screen screen)
    {
        var bounds = screen.WorkingArea;
        var matrix = PresentationSource.FromVisual(this)?.CompositionTarget?.TransformFromDevice ?? Matrix.Identity;
        var topLeft = matrix.Transform(new System.Windows.Point(bounds.Left, bounds.Top));
        var bottomRight = matrix.Transform(new System.Windows.Point(bounds.Right, bounds.Bottom));
        return new Rect(topLeft, bottomRight);
    }

    private void ApplyOverlayScale()
    {
        OverlayBackground.LayoutTransform = Math.Abs(_overlayScale - 1.0) < 0.001
            ? Transform.Identity
            : new ScaleTransform(_overlayScale, _overlayScale);
        UpdateLayout();
        ApplyOverlayPosition();
    }

    private void ApplyMetricOrder()
    {
        var byName = new Dictionary<string, UIElement>(StringComparer.OrdinalIgnoreCase)
        {
            ["FPS AVG"] = FpsAvg, ["FPS MAX"] = FpsMax, ["FPS MIN"] = FpsMin, ["CPU"] = CpuLoad,
            ["CPU TEMP"] = CpuTemp, ["RAM"] = RamLoad, ["GPU"] = GpuLoad, ["GPU TEMP"] = GpuTemp
        };
        var separators = new UIElement[] { Sep1, Sep2, Sep3, Sep4, Sep5, Sep6, Sep7 };
        foreach (var element in byName.Values.Concat(separators)) OverlayContent.Children.Remove(element);
        int insertAt = OverlayContent.Children.Contains(AvailabilityDot) ? OverlayContent.Children.IndexOf(AvailabilityDot) + 1 : 0;
        var order = CoreMetricOrder.Where(key => _metricOrder.Contains(key, StringComparer.OrdinalIgnoreCase)).ToList();
        order.AddRange(CoreMetricOrder.Where(key => !order.Contains(key, StringComparer.OrdinalIgnoreCase)));
        _metricOrder.Clear(); _metricOrder.AddRange(order);
        for (int i = 0; i < order.Count; i++)
        {
            OverlayContent.Children.Insert(insertAt++, byName[order[i]]);
            if (i < order.Count - 1) OverlayContent.Children.Insert(insertAt++, separators[i]);
        }
        UpdateOverlaySeparators();
    }

    private void UpdateOverlaySeparators()
    {
        var blocks = new Dictionary<string, TextBlock>(StringComparer.OrdinalIgnoreCase)
        {
            ["FPS AVG"] = FpsAvg, ["FPS MAX"] = FpsMax, ["FPS MIN"] = FpsMin, ["CPU"] = CpuLoad,
            ["CPU TEMP"] = CpuTemp, ["RAM"] = RamLoad, ["GPU"] = GpuLoad, ["GPU TEMP"] = GpuTemp
        };
        var separators = new TextBlock[] { Sep1, Sep2, Sep3, Sep4, Sep5, Sep6, Sep7 };
        for (int i = 0; i < separators.Length; i++)
        {
            bool currentVisible = i < _metricOrder.Count && blocks[_metricOrder[i]].Visibility == Visibility.Visible;
            bool laterVisible = _metricOrder.Skip(i + 1).Any(key => blocks[key].Visibility == Visibility.Visible);
            separators[i].Visibility = currentVisible && laterVisible ? Visibility.Visible : Visibility.Collapsed;
        }
    }

    private void UpdateHoverTransparency()
    {
        if (_hoverTransparency <= 0 || !GetCursorPos(out var cursor))
        {
            _lastHoverOpacity = 1;
            BeginAnimation(OpacityProperty, null);
            Opacity = 1;
            return;
        }
        var topLeft = PointToScreen(new System.Windows.Point(0, 0));
        var bottomRight = PointToScreen(new System.Windows.Point(ActualWidth, ActualHeight));
        double dx = Math.Max(Math.Max(topLeft.X - cursor.X, 0), cursor.X - bottomRight.X);
        double dy = Math.Max(Math.Max(topLeft.Y - cursor.Y, 0), cursor.Y - bottomRight.Y);
        bool near = Math.Sqrt(dx * dx + dy * dy) <= Math.Max(0, _hoverRadius);
        double target = near ? 1 - Math.Clamp(_hoverTransparency, 0, 100) / 100 : 1;
        if (Math.Abs(target - _lastHoverOpacity) < 0.005) return;
        _lastHoverOpacity = target;
        BeginAnimation(OpacityProperty, new DoubleAnimation(target, TimeSpan.FromMilliseconds(110))
        { EasingFunction = new QuadraticEase { EasingMode = EasingMode.EaseOut } }, HandoffBehavior.SnapshotAndReplace);
    }

    private void ShowIndicatorHelp()
        => OpenCoreSettings("help");

    private void ShowOverlayFromTray()
    {
        if (_isStopping) return;
        if (!IsVisible) Show();
        WindowState = WindowState.Normal;
        ShowInTaskbar = false;
        Topmost = true;
        Activate();
        UpdateLayout();
    }

    private void HideOverlayToTray()
    {
        if (!_isStopping) Hide();
    }

    private void SetAccentColor(System.Windows.Media.Color color)
    {
        _accentColor = color;
        Resources[OverlayTheme.AccentBrushKey] = new SolidColorBrush(color);
        foreach (var metric in _metrics.Values)
            if (metric.Block.Tag is string value && !string.IsNullOrEmpty(value))
                SetText(metric.Block, metric.Label, value);
        RefreshMetricVisibility();
        OverlayBackground.BorderBrush = new SolidColorBrush(System.Windows.Media.Color.FromArgb(150, color.R, color.G, color.B));
        SaveSettings();
    }

    private void LoadSettings()
    {
        bool migrateLegacy = false;
        try
        {
            if (!File.Exists(SettingsPath)) { LoadLegacyCustomization(); return; }
            using var doc = JsonDocument.Parse(File.ReadAllText(SettingsPath));
            migrateLegacy = !doc.RootElement.TryGetProperty("OverlayScale", out _);
            if (doc.RootElement.TryGetProperty("Language", out var language) && language.GetString() is string savedLanguage &&
                UiText.IsSupported(savedLanguage))
                _uiLanguage = savedLanguage;
            if (doc.RootElement.TryGetProperty("Position", out var pos) && pos.GetString() is string savedPosition &&
                new[] { "Top Left", "Top Center", "Top Right" }.Contains(savedPosition))
                _overlayPosition = savedPosition;
            if (doc.RootElement.TryGetProperty("Accent", out var a) && a.GetString() is string hex &&
                hex.Length == 6 && byte.TryParse(hex[..2], NumberStyles.HexNumber, null, out var r) &&
                byte.TryParse(hex.Substring(2,2), NumberStyles.HexNumber, null, out var g) &&
                byte.TryParse(hex.Substring(4,2), NumberStyles.HexNumber, null, out var b))
                _accentColor = System.Windows.Media.Color.FromRgb(r,g,b);
            if (doc.RootElement.TryGetProperty("OverlayScale", out var scale)) _overlayScale = Math.Clamp(scale.GetDouble(), .65, 2.2);
            if (doc.RootElement.TryGetProperty("HoverTransparency", out var fade)) _hoverTransparency = Math.Clamp(fade.GetDouble(), 0, 100);
            if (doc.RootElement.TryGetProperty("HoverRadius", out var radius)) _hoverRadius = Math.Clamp(radius.GetDouble(), 0, 500);
            if (doc.RootElement.TryGetProperty("SelectedMonitor", out var monitor)) _selectedMonitor = monitor.GetString() ?? "";
            if (doc.RootElement.TryGetProperty("MetricOrder", out var order) && order.ValueKind == JsonValueKind.Array) { _metricOrder.Clear(); _metricOrder.AddRange(order.EnumerateArray().Select(x => x.GetString() ?? "").Where(x => CoreMetricOrder.Contains(x, StringComparer.OrdinalIgnoreCase))); }
            if (doc.RootElement.TryGetProperty("EnabledMetrics", out var enabled) && enabled.ValueKind == JsonValueKind.Array) { _enabledMetrics.Clear(); foreach (var item in enabled.EnumerateArray()) if (item.GetString() is string key && CoreMetricOrder.Contains(key, StringComparer.OrdinalIgnoreCase)) _enabledMetrics.Add(key); }
            if (doc.RootElement.TryGetProperty("Hotkeys", out var h))
                foreach (var prop in h.EnumerateObject())
                    if (int.TryParse(prop.Name, out int id) && _hotkeys.ContainsKey(id) &&
                        prop.Value.TryGetProperty("Modifiers", out var m) && prop.Value.TryGetProperty("Key", out var k))
                    {
                        _hotkeys[id].Modifiers = m.GetUInt32();
                        _hotkeys[id].Key = k.GetUInt32();
                        _hotkeys[id].Display = prop.Value.TryGetProperty("Display", out var d) ? d.GetString() ?? "" : "";
                    }
        }
        catch { }
        if (migrateLegacy) LoadLegacyCustomization();
    }

    private void LoadLegacyCustomization()
    {
        try
        {
            if (!File.Exists(LegacyCustomizationPath)) return;
            using var doc = JsonDocument.Parse(File.ReadAllText(LegacyCustomizationPath)); var root = doc.RootElement;
            if (root.TryGetProperty("Scale", out var scale)) _overlayScale = Math.Clamp(scale.GetDouble(), .65, 2.2);
            if (root.TryGetProperty("HoverTransparency", out var fade)) _hoverTransparency = Math.Clamp(fade.GetDouble(), 0, 100);
            if (root.TryGetProperty("HoverRadius", out var radius)) _hoverRadius = Math.Clamp(radius.GetDouble(), 0, 500);
            if (root.TryGetProperty("Screen", out var screen) && screen.GetString() is string selected) _selectedMonitor = selected;
            if (root.TryGetProperty("Order", out var order) && order.ValueKind == JsonValueKind.Array) { _metricOrder.Clear(); _metricOrder.AddRange(order.EnumerateArray().Select(x => x.GetString() ?? "").Where(x => CoreMetricOrder.Contains(x, StringComparer.OrdinalIgnoreCase))); }
            if (root.TryGetProperty("Enabled", out var enabled) && enabled.ValueKind == JsonValueKind.Array) { _enabledMetrics.Clear(); foreach (var item in enabled.EnumerateArray()) if (item.GetString() is string key && CoreMetricOrder.Contains(key, StringComparer.OrdinalIgnoreCase)) _enabledMetrics.Add(key); }
            if (root.TryGetProperty("Color", out var color) && color.GetString() is string value && !string.IsNullOrWhiteSpace(value) && System.Windows.Media.ColorConverter.ConvertFromString(value) is System.Windows.Media.Color parsed) _accentColor = parsed;
        }
        catch { }
    }
    private void SaveSettings()
    {
        try
        {
            var dir = Path.GetDirectoryName(SettingsPath)!;
            Directory.CreateDirectory(dir);
            var data = new { Accent = $"{_accentColor.R:X2}{_accentColor.G:X2}{_accentColor.B:X2}", Position = _overlayPosition, Language = _uiLanguage, Hotkeys = _hotkeys, OverlayScale = _overlayScale, HoverTransparency = _hoverTransparency, HoverRadius = _hoverRadius, SelectedMonitor = _selectedMonitor, MetricOrder = _metricOrder, EnabledMetrics = _enabledMetrics };
            File.WriteAllText(SettingsPath, JsonSerializer.Serialize(data, new JsonSerializerOptions { WriteIndented = true }));
        }
        catch { }
    }

    private string Ui(string english) => UiText.Get(_uiLanguage, english);

    private void SetUiLanguage(string language)
    {
        if (!UiText.IsSupported(language)) return;
        _uiLanguage = language;
        SaveSettings();
        if (_trayMenu is null) return;
        if (_trayMenu.Items.Count >= 13)
        {
            ((Forms.ToolStripMenuItem)_trayMenu.Items[0]).Text = Ui("Settings…");
            ((Forms.ToolStripMenuItem)_trayMenu.Items[1]).Text = Ui("Show overlay");
            ((Forms.ToolStripMenuItem)_trayMenu.Items[2]).Text = Ui("Hide overlay");
            ((Forms.ToolStripMenuItem)_trayMenu.Items[5]).Text = Ui("Reload everything");
            ((Forms.ToolStripMenuItem)_trayMenu.Items[6]).Text = Ui("Configure hotkeys…");
            ((Forms.ToolStripMenuItem)_trayMenu.Items[8]).Text = Ui("Help");
            var version = typeof(MainWindow).Assembly.GetName().Version;
            ((Forms.ToolStripMenuItem)_trayMenu.Items[10]).Text = string.Format(Ui("Version {0}"), version?.ToString(3) ?? "unknown");
            ((Forms.ToolStripMenuItem)_trayMenu.Items[12]).Text = Ui("Exit");
        }
        RefreshPluginMenu();
    }

    private bool RegisterConfiguredHotkeys(IntPtr hwnd, bool showErrors)
    {
        foreach (int id in _hotkeys.Keys) UnregisterHotKey(hwnd, id);
        var failed = new List<string>();
        foreach (var pair in _hotkeys)
        {
            var h = pair.Value;
            if (h.Key == 0) continue; // Hotkey bewusst deaktiviert.
            if (!RegisterHotKey(hwnd, pair.Key, h.Modifiers | ModNoRepeat, h.Key))
                failed.Add($"{h.Display} (error {Marshal.GetLastWin32Error()})");
            else
                LocalLog.Write("Hotkeys", $"Registered global shortcut: {h.Display}");
        }
        if (failed.Count == 0) return true;
        var failureMessage = string.Join("; ", failed);
        LocalLog.Write("Hotkeys", $"Global shortcut registration failed: {failureMessage}");
        if (showErrors) System.Windows.MessageBox.Show(Ui("These hotkeys could not be registered:\n") + string.Join("\n", failed), "Performance Overlay", MessageBoxButton.OK, MessageBoxImage.Warning);
        return false;
    }

    private void ShowHotkeySettings()
    {
        var hwnd = new WindowInteropHelper(this).Handle;
        var dialog = new Window { Title = Ui("Configure hotkeys"), Width = 390, Height = 280, WindowStartupLocation = WindowStartupLocation.CenterScreen, ResizeMode = ResizeMode.NoResize, Owner = this, Background = System.Windows.Media.Brushes.White };
        var panel = new StackPanel { Margin = new Thickness(16) };
        panel.Children.Add(new TextBlock { Text = Ui("Select a field and press the desired key combination (at least one modifier key)."), TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0,0,0,12) });
        var boxes = new Dictionary<int, System.Windows.Controls.TextBox>();
        foreach (var pair in _hotkeys)
        {
            string label = Ui(pair.Key == HotkeyIdReset ? "Reset FPS max/min" : pair.Key == HotkeyIdExit ? "Exit overlay" : "Reload everything");
            panel.Children.Add(new TextBlock { Text = label, Margin = new Thickness(0,6,0,3), FontWeight = FontWeights.SemiBold });
            var box = new System.Windows.Controls.TextBox { Text = pair.Value.Display, IsReadOnly = true, Height = 28, Tag = pair.Key };
            box.PreviewKeyDown += (_, e) =>
            {
                e.Handled = true;
                if (e.Key == Key.Escape) { box.Text = Ui("Not set"); box.Tag = new HotkeyBinding { Modifiers = 0, Key = 0, Display = "Not set" }; return; }
                Key key = e.Key == Key.System ? e.SystemKey : e.Key;
                if (key is Key.LeftCtrl or Key.RightCtrl or Key.LeftAlt or Key.RightAlt or Key.LeftShift or Key.RightShift or Key.LWin or Key.RWin) return;
                uint mods = 0; var m = Keyboard.Modifiers;
                if (m.HasFlag(ModifierKeys.Control)) mods |= ModControl;
                if (m.HasFlag(ModifierKeys.Alt)) mods |= ModAlt;
                if (m.HasFlag(ModifierKeys.Shift)) mods |= ModShift;
                if (m.HasFlag(ModifierKeys.Windows)) mods |= ModWin;
                if (mods == 0) { box.Text = Ui("Use Ctrl/Alt/Shift/Win + a key"); return; }
                uint vk = (uint)KeyInterop.VirtualKeyFromKey(key);
                string prefix = string.Join(" + ", new[] { (mods & ModControl) != 0 ? "Ctrl" : null, (mods & ModAlt) != 0 ? "Alt" : null, (mods & ModShift) != 0 ? "Shift" : null, (mods & ModWin) != 0 ? "Win" : null }.Where(x => x is not null));
                var binding = new HotkeyBinding { Modifiers = mods, Key = vk, Display = prefix + " + " + key };
                box.Tag = binding; box.Text = binding.Display;
            };
            boxes[pair.Key] = box; panel.Children.Add(box);
        }
        var buttons = new StackPanel { Orientation = System.Windows.Controls.Orientation.Horizontal, HorizontalAlignment = System.Windows.HorizontalAlignment.Right, Margin = new Thickness(0,16,0,0) };
        var save = new System.Windows.Controls.Button { Content = Ui("Save"), Width = 90, Margin = new Thickness(0,0,8,0), IsDefault = true };
        var cancel = new System.Windows.Controls.Button { Content = Ui("Cancel"), Width = 90, IsCancel = true };
        save.Click += (_, _) =>
        {
            var proposed = _hotkeys.ToDictionary(x => x.Key, x => x.Value.Clone());
            foreach (var pair in boxes) if (pair.Value.Tag is HotkeyBinding b) proposed[pair.Key] = b;
            var previous = _hotkeys.ToDictionary(x => x.Key, x => x.Value.Clone());
            foreach (var pair in proposed) _hotkeys[pair.Key] = pair.Value;
            if (!RegisterConfiguredHotkeys(hwnd, showErrors: true))
            {
                foreach (var pair in previous) _hotkeys[pair.Key] = pair.Value;
                RegisterConfiguredHotkeys(hwnd, showErrors: false);
                return;
            }
            SaveSettings(); dialog.DialogResult = true; dialog.Close();
        };
        buttons.Children.Add(save); buttons.Children.Add(cancel); panel.Children.Add(buttons); dialog.Content = panel; dialog.ShowDialog();
    }

    private async Task ReloadAllAsync()
    {
        if (_isStopping || _isFullReloading) return;

        _isFullReloading = true;
        try
        {
            // A reload from the tray must also bring the actual overlay back on screen.
            ShowOverlayFromTray();
            _timer.Stop();

            try { _computer.Close(); } catch { }

            foreach (var metric in _metrics.Values)
            {
                if (metric.Label.StartsWith("FPS ", StringComparison.Ordinal))
                    continue;

                metric.LastSeenUtc = DateTime.MinValue;
                metric.IsRevealed = true;
                metric.IsPending = false;
                metric.Block.Tag = null;
                metric.Block.Visibility = Visibility.Collapsed;
            }

            lock (_fpsLock)
            {
                _maxFps = 0;
                _minFps = double.PositiveInfinity;
            }

            RefreshMetricVisibility();
            try { _computer.Open(); } catch { }
            StartFpsCapture();
            UpdateHardware();
            RevealAvailableMetrics();
            _timer.Start();
            await Task.Delay(500);
            RevealAvailableMetrics();
            RefreshMetricVisibility();
        }
        finally
        {
            _isFullReloading = false;
        }
    }

    // Text styling
    private void SetText(
        System.Windows.Controls.TextBlock block,
        string label,
        string value)
    {
        block.Inlines.Clear();

        block.Inlines.Add(
            new System.Windows.Documents.Run(label + " ")
            {
                Foreground = new SolidColorBrush(
                    _resetFlash && (label == "FPS MAX" || label == "FPS MIN")
                        ? System.Windows.Media.Color.FromRgb(70, 230, 120)
                        : _accentColor
                ),
                FontWeight = FontWeights.SemiBold
            }
        );

        block.Inlines.Add(
            new System.Windows.Documents.Run(value)
            {
                Foreground = System.Windows.Media.Brushes.White,
                FontWeight = FontWeights.SemiBold
            }
        );
    }

    // Hardware monitoring
    private void UpdateHardware()
    {
        if (_isStopping) return;

        try
        {
            var foreground = GetForegroundWindow();

            GetWindowThreadProcessId(
                foreground,
                out var pid
            );

            // Follow the window that currently has focus. Clear the target on the
            // desktop/shell so FPS from the previously focused app is never shown as
            // if it belonged to the current window.
            // Reloading from the tray can briefly focus this overlay. Keep the
            // previously selected app in that case so reload does not reset FPS.
            if (pid != (uint)Environment.ProcessId)
            {
                var targetPid = pid != 0 && !IsNonRenderingShellProcess(pid)
                    ? unchecked((int)pid)
                    : 0;
                if (targetPid != _foregroundProcessId)
                    ChangeFpsTarget(targetPid);
            }
            if (_foregroundProcessId != 0)
                RefreshFpsTargetProcessIds();

            float? cpuLoad = null;
            float? cpuTemp = null;
            float? gpuLoad = null;
            float? gpuTemp = null;

            foreach (var hw in _computer.Hardware)
            {
                try
                {
                    hw.Update();
                }
                catch
                {
                    continue;
                }

                ReadSensors(
                    hw,
                    ref cpuLoad,
                    ref cpuTemp,
                    ref gpuLoad,
                    ref gpuTemp
                );

                foreach (var sub in hw.SubHardware)
                {
                    try
                    {
                        sub.Update();
                    }
                    catch
                    {
                        continue;
                    }

                    ReadSensors(
                        sub,
                        ref cpuLoad,
                        ref cpuTemp,
                        ref gpuLoad,
                        ref gpuTemp
                    );
                }
            }

            double ram = GetMemoryStatus();

            if (cpuLoad is not null) UpdateMetric("CPU", $"{cpuLoad.Value:0}%");

            if (cpuTemp is not null) UpdateMetric("CPU TEMP", $"{cpuTemp.Value:0}°C");

            if (ram > 0) UpdateMetric("RAM", $"{ram:0}%");

            if (gpuLoad is not null) UpdateMetric("GPU", $"{gpuLoad.Value:0}%");

            if (gpuTemp is not null) UpdateMetric("GPU TEMP", $"{gpuTemp.Value:0}°C");
        }
        catch { }
    }

    private void ChangeFpsTarget(int processId)
    {
        _foregroundProcessId = processId;
        RefreshFpsTargetProcessIds();
        LogFpsDiagnostic($"FPS target changed; pid={processId}; family={string.Join(',', Volatile.Read(ref _fpsTargetProcessIds))}; processNames={string.Join(',', Volatile.Read(ref _fpsTargetProcessNames))}");
        _fpsReceived = false;
        _lastFpsDataUtc = DateTime.UtcNow;
        _fpsDashSinceUtc = _lastFpsDataUtc;
        lock (_fpsLock)
        {
            _maxFps = 0;
            _minFps = double.PositiveInfinity;
        }

        SetText(FpsAvg, "FPS AVG", "—");
        SetText(FpsMax, "FPS MAX", "—");
        SetText(FpsMin, "FPS MIN", "—");
        RefreshMetricVisibility();

        StartFpsCapture();
    }

    private void RefreshFpsTargetProcessIds()
    {
        var rootPid = Volatile.Read(ref _foregroundProcessId);
        if (rootPid == 0)
        {
            Volatile.Write(ref _fpsTargetProcessIds, Array.Empty<int>());
            Volatile.Write(ref _fpsTargetProcessNames, Array.Empty<string>());
            return;
        }

        var parents = new Dictionary<int, int>();
        var processNames = new Dictionary<int, string>();
        var snapshot = CreateToolhelp32Snapshot(Th32csSnapProcess, 0);
        if (snapshot == new IntPtr(-1))
        {
            Volatile.Write(ref _fpsTargetProcessIds, new[] { rootPid });
            var rootName = GetProcessExecutableName(rootPid);
            Volatile.Write(ref _fpsTargetProcessNames,
                rootName.Length > 0 ? new[] { rootName } : Array.Empty<string>());
            return;
        }

        try
        {
            var entry = new ProcessEntry32 { Size = (uint)Marshal.SizeOf<ProcessEntry32>() };
            if (Process32First(snapshot, ref entry))
            {
                do
                {
                    var processId = unchecked((int)entry.ProcessId);
                    parents[processId] = unchecked((int)entry.ParentProcessId);
                    if (!string.IsNullOrWhiteSpace(entry.ExeFile))
                        processNames[processId] = entry.ExeFile;
                    entry.Size = (uint)Marshal.SizeOf<ProcessEntry32>();
                } while (Process32Next(snapshot, ref entry));
            }
        }
        finally
        {
            CloseHandle(snapshot);
        }

        var descendants = new HashSet<int> { rootPid };
        bool changed;
        do
        {
            changed = false;
            foreach (var pair in parents)
                if (descendants.Contains(pair.Value) && descendants.Add(pair.Key))
                    changed = true;
        } while (changed);

        var targetIds = descendants.ToArray();
        Volatile.Write(ref _fpsTargetProcessIds, targetIds);
        var targetNames = targetIds
            .Select(pid => processNames.TryGetValue(pid, out var name) ? name : GetProcessExecutableName(pid))
            .Where(name => !string.IsNullOrWhiteSpace(name))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .OrderBy(name => name, StringComparer.OrdinalIgnoreCase)
            .ToArray();
        Volatile.Write(ref _fpsTargetProcessNames, targetNames);
    }

    private static string GetProcessExecutableName(int processId)
    {
        try
        {
            using var process = Process.GetProcessById(processId);
            return $"{process.ProcessName}.exe";
        }
        catch { return string.Empty; }
    }

    private static bool IsNonRenderingShellProcess(uint processId)
    {
        try
        {
            using var process = Process.GetProcessById(unchecked((int)processId));
            return NonRenderingShellProcesses.Contains(process.ProcessName);
        }
        catch
        {
            return true;
        }
    }

    // Read CPU and GPU sensors
    private static void ReadSensors(
        IHardware hw,
        ref float? cpuLoad,
        ref float? cpuTemp,
        ref float? gpuLoad,
        ref float? gpuTemp)
    {
        foreach (var sensor in hw.Sensors)
        {
            if (sensor.Value is not float value ||
                float.IsNaN(value) ||
                float.IsInfinity(value))
            continue;

            var name = sensor.Name.ToLowerInvariant();

            if (hw.HardwareType == HardwareType.Cpu)
            {
                if (sensor.SensorType == SensorType.Load &&
                    (name.Contains("total") ||
                     name.Contains("cpu")))
                {
                    cpuLoad ??= value;
                }

                if (sensor.SensorType == SensorType.Temperature)
                {
                    if (name.Contains("tdie") ||
                        name.Contains("tctl") ||
                        name.Contains("package"))
                    {
                        cpuTemp = value;
                    }
                    else
                    {
                        cpuTemp ??= value;
                    }
                }
            }

            if (hw.HardwareType is
                HardwareType.GpuNvidia or
                HardwareType.GpuAmd or
                HardwareType.GpuIntel)
            {
                if (sensor.SensorType == SensorType.Load &&
                    (name.Contains("core") ||
                     name.Contains("gpu") ||
                     name.Contains("d3d")))
                {
                    gpuLoad ??= value;
                }

                if (sensor.SensorType == SensorType.Temperature)
                {
                    gpuTemp ??= value;
                }
            }
        }
    }

    // RAM usage
    private static double GetMemoryStatus()
    {
        var m = new MemoryStatusEx
        {
            Length = (uint)Marshal.SizeOf<MemoryStatusEx>()
        };

        return GlobalMemoryStatusEx(ref m) &&
               m.TotalPhys > 0
            ? 100.0 * (m.TotalPhys - m.AvailPhys) /
              m.TotalPhys
            : 0;
    }

    // FPS monitoring
    private void StartFpsCapture()
    {
        if (_fpsCapture is not null || _isStopping)
            return;

        _fpsReceived = false;
        try
        {
            _fpsCapture = new FpsCaptureService(OnNativeFpsSample, LogFpsDiagnostic);
        }
        catch (Exception ex)
        {
            LogFpsDiagnostic($"Native FPS capture could not start; error={ex}");
            SetFpsStatus();
        }
    }

    private void OnNativeFpsSample(int processId, double fps)
    {
        if (fps <= 0 || !double.IsFinite(fps))
            return;

        var targets = Volatile.Read(ref _fpsTargetProcessIds);
        var isDesktopCompositionFallback = processId == FpsCaptureService.DesktopCompositionProcessId;
        if (isDesktopCompositionFallback)
        {
            // Explorer can be idle while DWM continues presenting the desktop
            // at the display cadence. Use that measured cadence for the shell
            // window so its FPS fields remain useful while it has focus.
            var names = Volatile.Read(ref _fpsTargetProcessNames);
            if (!names.Contains("explorer.exe", StringComparer.OrdinalIgnoreCase))
                return;
            if (Interlocked.Exchange(ref _loggedDwmFallback, 1) == 0)
                LogFpsDiagnostic($"Using DWM desktop presentation cadence for focused Explorer; fps={fps:0.##}");
            processId = Volatile.Read(ref _foregroundProcessId);
        }
        else if (processId == Environment.ProcessId || !targets.Contains(processId))
        {
            return;
        }

        Dispatcher.BeginInvoke(() =>
        {
            if (_isStopping || !Volatile.Read(ref _fpsTargetProcessIds).Contains(processId))
                return;

            _fpsReceived = true;
            _fpsDashSinceUtc = null;

            lock (_fpsLock)
            {
                _maxFps = Math.Max(_maxFps, fps);
                _minFps = Math.Min(_minFps, fps);
                UpdateMetric("FPS AVG", $"{fps:0}", revealImmediately: true);
                UpdateMetric("FPS MAX", $"{_maxFps:0}", revealImmediately: true);
                UpdateMetric("FPS MIN", $"{_minFps:0}", revealImmediately: true);
            }
        }, System.Windows.Threading.DispatcherPriority.Background);
    }
    private void LogFpsDiagnostic(string message)
    {
        LocalLog.Write("FPS", message);
    }

    // Keyboard shortcuts
    private IntPtr WndProc(
        IntPtr hwnd,
        int msg,
        IntPtr wParam,
        IntPtr lParam,
        ref bool handled)
    {
        if (msg == WmHotkey)
        {
            LocalLog.Write("Hotkeys", $"Global shortcut received; id={wParam.ToInt32()}");
            if (wParam.ToInt32() == HotkeyIdReset)
            {
                lock (_fpsLock)
                {
                    _maxFps = 0;
                    _minFps = double.PositiveInfinity;
                }

                _resetFlash = true;
                _resetFlashTimer.Stop();
                _resetFlashTimer.Start();

                SetText(FpsMax, "FPS MAX", "—");
                SetText(FpsMin, "FPS MIN", "—");
            }
            else if (wParam.ToInt32() == HotkeyIdReload)
            {
                _ = ReloadAllAsync();
            }
            else if (wParam.ToInt32() == HotkeyIdExit)
            {
                StopOverlayAnimation();
            }

            handled = true;
        }

        return IntPtr.Zero;
    }

    // CTRL + ALT + Q: replace the overlay text, then wipe the gray bar away.
    private async void StopOverlayAnimation()
    {
        if (_isStopping)
            return;

        _isStopping = true;
        _timer.Stop();
        _resetFlashTimer.Stop();

        var hwnd = new WindowInteropHelper(this).Handle;
        foreach (int id in _hotkeys.Keys) UnregisterHotKey(hwnd, id);

        _fpsCapture?.Dispose();
        _fpsCapture = null;

        // Keep the original overlay dimensions while replacing all its text.
        double overlayWidth = Math.Max(1, ActualWidth);
        double overlayHeight = Math.Max(1, ActualHeight);
        double overlayLeft = Left;
        double overlayTop = Top;
        SizeToContent = SizeToContent.Manual;
        Width = overlayWidth;
        Height = overlayHeight;
        OverlayBackground.Width = overlayWidth;
        OverlayBackground.Height = overlayHeight;
        Left = overlayLeft;
        Top = overlayTop;

        OverlayContent.Children.Clear();
        OverlayContent.Orientation = System.Windows.Controls.Orientation.Horizontal;
        OverlayContent.HorizontalAlignment = System.Windows.HorizontalAlignment.Center;
        OverlayContent.VerticalAlignment = VerticalAlignment.Center;
        OverlayContent.Children.Add(new TextBlock
        {
            Text = "Made by LeoCvier",
            Foreground = System.Windows.Media.Brushes.White,
            FontSize = 14,
            FontWeight = FontWeights.SemiBold,
            VerticalAlignment = VerticalAlignment.Center,
            HorizontalAlignment = System.Windows.HorizontalAlignment.Center
        });

        OverlayBackground.RenderTransformOrigin = new System.Windows.Point(1, 0.5);
        var transform = new ScaleTransform(1, 1);
        OverlayBackground.RenderTransform = transform;

        // Keep the creator credit visible for five seconds before the exit wipe.
        await Task.Delay(5000);

        var wipe = new DoubleAnimation
        {
            From = 1,
            To = 0,
            Duration = TimeSpan.FromMilliseconds(700),
            EasingFunction = new CubicEase
            {
                EasingMode = EasingMode.EaseIn
            }
        };

        transform.BeginAnimation(ScaleTransform.ScaleXProperty, wipe);
        await Task.Delay(750);
        Close();
    }

    // Cleanup
    private void OnClosed(object? sender, EventArgs e)
    {
        _timer.Stop();
        _resetFlashTimer.Stop();

        foreach (var plugin in _loadedPlugins)
        {
            try { plugin.Dispose(); }
            catch { }
        }
        _loadedPlugins.Clear();
        _pluginContainers.Clear();

        if (_trayIcon is not null)
        {
            _trayIcon.Visible = false;
            _trayIcon.Dispose();
            _trayIcon = null;
        }
        _trayMenu?.Dispose();
        _trayMenu = null;

        var hwnd = new WindowInteropHelper(this).Handle;

        foreach (int id in _hotkeys.Keys) UnregisterHotKey(hwnd, id);

        _fpsCapture?.Dispose();
        _fpsCapture = null;

        try { _computer.Close(); }
        catch { }

        _source?.RemoveHook(WndProc);
    }

    // Windows memory structure
    [StructLayout(LayoutKind.Sequential)]
    private struct MemoryStatusEx
    {
        public uint Length, MemoryLoad;

        public ulong TotalPhys;
        public ulong AvailPhys;
        public ulong TotalPageFile;
        public ulong AvailPageFile;
        public ulong TotalVirtual;
        public ulong AvailVirtual;
        public ulong AvailExtendedVirtual;
    }

    private const uint Th32csSnapProcess = 0x00000002;

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct ProcessEntry32
    {
        public uint Size;
        public uint Usage;
        public uint ProcessId;
        public UIntPtr DefaultHeapId;
        public uint ModuleId;
        public uint Threads;
        public uint ParentProcessId;
        public int BasePriority;
        public uint Flags;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 260)]
        public string ExeFile;
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern IntPtr CreateToolhelp32Snapshot(uint flags, uint processId);

    [DllImport("kernel32.dll", EntryPoint = "Process32FirstW", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern bool Process32First(IntPtr snapshot, ref ProcessEntry32 entry);

    [DllImport("kernel32.dll", EntryPoint = "Process32NextW", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern bool Process32Next(IntPtr snapshot, ref ProcessEntry32 entry);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool CloseHandle(IntPtr handle);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool GlobalMemoryStatusEx(
        ref MemoryStatusEx lpBuffer
    );

    [DllImport("user32.dll", EntryPoint = "GetWindowLongPtrW")]
    private static extern IntPtr GetWindowLongPtr(
        IntPtr hWnd,
        int nIndex
    );

    [DllImport("user32.dll", EntryPoint = "SetWindowLongPtrW")]
    private static extern IntPtr SetWindowLongPtr(
        IntPtr hWnd,
        int nIndex,
        IntPtr dwNewLong
    );

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool RegisterHotKey(
        IntPtr hWnd,
        int id,
        uint fsModifiers,
        uint vk
    );

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool UnregisterHotKey(
        IntPtr hWnd,
        int id
    );

    [DllImport("user32.dll")]
    private static extern IntPtr GetForegroundWindow();

    [DllImport("user32.dll")]
    private static extern uint GetWindowThreadProcessId(
        IntPtr hWnd,
        out uint processId
    );
}
