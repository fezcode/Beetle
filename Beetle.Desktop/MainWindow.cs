using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Controls.Shapes;
using Avalonia.Controls.Templates;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Threading;
using Beetle.Core;
using Ellipse = Avalonia.Controls.Shapes.Ellipse;

namespace Beetle.Desktop;

public sealed class MainWindow : Window
{
    private readonly SettingsStore _store;
    private readonly AppSettings _settings;
    private readonly StripHub _hub = new();
    private readonly StripController _strip;
    private ScreenSampler? _sampler;
    private AmbientController? _ambient;
    private RainbowController? _rainbow;
    private MusicController? _music;
    private FireworksController? _fireworks;
    private LoopbackAudioSource? _audio;

    private RgbColor _color;
    private IReadOnlyList<StripDevice> _devices = [];
    private StripDevice? _selected;
    private bool _scanning;
    private bool _leaving;          // the user asked to disconnect, as opposed to the strip going away
    private bool _showingReported;  // the brightness slider is following the strip, not the user
    private DateTime _lastColorSend, _lastBrightnessSend;

    // Rebuilt by Compose() on every theme change; the model above is the source of truth.
    private Ellipse _statusDot = new();
    private TextBlock _statusText = Ui.MutedText("");
    private TextBlock _stripDetail = Ui.MutedText("");
    private ComboBox _deviceBox = new();
    private Button _scanButton = new();
    private Button _connectButton = new();
    private Button _onButton = new();
    private Button _offButton = new();
    private ColorField _field = new();
    private TextBox _hexBox = new();
    private StackPanel _colorControls = new();
    private Border _previewSwatch = new();
    private Slider _brightness = new();
    private TextBlock _brightnessLabel = Ui.MutedText("");
    private Button _ambientButton = new();
    private Border _ambientSwatch = new();
    private TextBlock _ambientNote = Ui.MutedText("");
    private WrapPanel _regionChips = new();
    private WrapPanel _modeChips = new();
    private Slider _boostSlider = new();
    private Button _rainbowButton = new();
    private Border _rainbowSwatch = new();
    private TextBlock _rainbowNote = Ui.MutedText("");
    private TextBlock _rainbowSpeedLabel = Ui.MutedText("");
    private Slider _rainbowSpeed = new();
    private Button _musicButton = new();
    private Border _musicSwatch = new();
    private TextBlock _musicNote = Ui.MutedText("");
    private TextBlock _musicSensitivityLabel = Ui.MutedText("");
    private Slider _musicSensitivity = new();
    private StackPanel _musicColors = new();
    private Button _fireworksButton = new();
    private Border _fireworksSwatch = new();
    private TextBlock _fireworksNote = Ui.MutedText("");
    private Border _scenesCard = new();
    private StackPanel _scenes = new();
    private TextBlock _boostLabel = Ui.MutedText("");
    private TextBlock _notice = Ui.MutedText("");

    private static readonly RgbColor[] Presets =
    [
        new(255, 60, 60), new(255, 140, 40), new(255, 210, 60), new(120, 230, 70),
        new(50, 220, 170), new(60, 200, 255), new(60, 120, 255), new(150, 90, 255),
        new(230, 80, 220), new(255, 110, 170), new(255, 255, 255), new(255, 180, 110),
    ];

    public MainWindow(SettingsStore store, AppSettings settings)
    {
        _store = store;
        _settings = settings;
        _strip = new StripController(_hub);
        _color = RgbColor.TryParseHex(settings.ColorHex, out var c) ? c : new RgbColor(102, 204, 255);

        Title = "Beetle";
        using (var icon = Avalonia.Platform.AssetLoader.Open(new Uri("avares://Beetle/Assets/beetle.ico"))) Icon = new WindowIcon(icon);
        Width = 420; Height = 780; MinWidth = 380; MinHeight = 560;
        WindowStartupLocation = WindowStartupLocation.CenterScreen;
        Chrome.Extend(this);

        _hub.ConnectionChanged += connected => Dispatcher.UIThread.Post(() =>
        {
            if (!connected) StopEffects();
            UpdateConnectionUi();
            if (connected) Notice($"Connected to {StripName}.");
            else if (_leaving) Notice("Disconnected.");
            else Notice("The strip stopped answering. Check that it has power, then scan again.", true);
        });
        _hub.StateReported += state => Dispatcher.UIThread.Post(() => ShowReported(state));
        _hub.Refused += message => Dispatcher.UIThread.Post(() => { StopEffects(); Notice(message, true); });
        Themes.Changed += Rebuild;

        Rebuild();
        Opened += (_, _) => BringToFront();
        Opened += (_, _) => UpdatePreviewLive();
        PropertyChanged += (_, e) =>
        {
            if (e.Property == IsVisibleProperty || e.Property == WindowStateProperty) UpdatePreviewLive();
        };
        Opened += async (_, _) => await ScanAsync(autoConnect: true);
        // Beetle lives in the tray: closing the window hides it and the strip keeps going (ambient
        // included). Only Quit, or Windows/the app shutting down, really ends it.
        Closing += (_, e) =>
        {
            if (_quitting || e.CloseReason is WindowCloseReason.OSShutdown or WindowCloseReason.ApplicationShutdown)
            {
                Shutdown();
                return;
            }
            e.Cancel = true;
            Save();
            Hide();
        };
    }

    // ---- tray ---------------------------------------------------------------

    private bool _quitting;
    private bool _shutDown;

    /// <summary>Raised on the UI thread whenever connection, power or ambient state changes.</summary>
    public event Action? StateChanged;
    public bool IsConnected => _hub.IsConnected;
    public bool IsStripOn => _strip.IsOn;
    public bool IsAmbientRunning => _ambient is { IsRunning: true };
    public bool IsRainbowRunning => _rainbow is { IsRunning: true };
    public bool IsMusicRunning => _music is { IsRunning: true };
    public bool IsFireworksRunning => _fireworks is { IsRunning: true };
    private bool AnyEffectRunning => IsAmbientRunning || IsRainbowRunning || IsMusicRunning || IsFireworksRunning;
    public string? StripName => _hub.IsConnected ? _hub.Connected?.Name : null;

    public void ShowFromTray()
    {
        Show();
        if (WindowState == WindowState.Minimized) WindowState = WindowState.Normal;
        BringToFront();
    }

    public void ToggleAmbientFromTray() => ToggleAmbient();

    public void ToggleRainbowFromTray() => ToggleRainbow();

    public void ToggleMusicFromTray() => ToggleMusic();

    public void ToggleFireworksFromTray() => ToggleFireworks();

    public Task TogglePowerFromTray() => SetPower(!_strip.IsOn);

    /// <summary>Really exits: stops ambient, saves, releases the strip, then closes the window.</summary>
    public void Quit()
    {
        _quitting = true;
        Close();
    }

    // Launched over a fullscreen app (a game, say), the window otherwise opens behind it and looks
    // like nothing happened. Raise it above other windows briefly so it surfaces, then let it fall
    // back to normal stacking so it isn't permanently pinned on top.
    private async void BringToFront()
    {
        Activate();
        Topmost = true;
        await Task.Delay(500);
        Topmost = false;
        Activate();
    }

    // ---- composition -------------------------------------------------------

    private void Rebuild()
    {
        var root = new Grid { RowDefinitions = new RowDefinitions($"{Chrome.Height},*") };
        root.Children.Add(Chrome.TitleBar(this, Brand.Wordmark(), resizable: true));
        var scroll = new ScrollViewer
        {
            Content = Compose(),
            HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
        };
        Grid.SetRow(scroll, 1); root.Children.Add(scroll);
        Content = root;
        Chrome.KeepInsideScreen(this, root);
    }

    private Control Compose()
    {
        var theme = Ui.Button($"Theme: {Themes.Current.Name}", CycleTheme, "link");
        ToolTip.SetTip(theme, "Switch theme");
        _stripDetail = Ui.MutedText("", 12);
        var header = Ui.Between(
            Ui.Stack(4, Ui.Text("Your strip", 22, p => p.TextBright, FontWeight.SemiBold), _stripDetail),
            theme);

        var body = Ui.Stack(15, header, ConnectionCard(), PowerCard(), ColorCard(), BrightnessCard(), ScenesCard(), AmbientCard(), RainbowCard(), MusicCard(), FireworksCard(), Footer());
        body.Margin = new Thickness(22, 18, 22, 24);

        UpdateConnectionUi();
        UpdatePowerUi();
        UpdateAmbientUi();
        ShowColor(_color);
        return body;
    }

    private Control ConnectionCard()
    {
        _statusDot = new Ellipse { Width = 9, Height = 9, VerticalAlignment = VerticalAlignment.Center };
        _statusText = Ui.MutedText("Not connected", 11);
        _deviceBox = new ComboBox
        {
            HorizontalAlignment = HorizontalAlignment.Stretch,
            PlaceholderText = "No strips found yet",
            ItemsSource = _devices,
            SelectedItem = _selected,
            ItemTemplate = new FuncDataTemplate<StripDevice>((d, _) =>
                // No recycling: the text is set at build time, so a recycled block would keep showing
                // whatever it was first built for (the empty "nothing selected" item).
                new TextBlock { Text = d is null ? "" : d.Key is not null ? d.Name : $"{d.Name}  (new)", VerticalAlignment = VerticalAlignment.Center }, false),
        };
        _deviceBox.SelectionChanged += (_, _) => { _selected = _deviceBox.SelectedItem as StripDevice; UpdateConnectionUi(); };
        _scanButton = Ui.AsyncButton("Scan", () => ScanAsync(autoConnect: false));
        _connectButton = Ui.AsyncButton("Connect", ToggleConnect, "primary");

        var row = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto,Auto"), ColumnSpacing = 8 };
        row.Children.Add(_deviceBox);
        Grid.SetColumn(_scanButton, 1); row.Children.Add(_scanButton);
        Grid.SetColumn(_connectButton, 2); row.Children.Add(_connectButton);

        return Ui.Card(Ui.Stack(13,
            Ui.Between(Ui.Text("Connection", 14, weight: FontWeight.SemiBold), Ui.Row(7, _statusDot, _statusText)),
            row));
    }

    private Control PowerCard()
    {
        _onButton = Ui.AsyncButton("Turn on", () => SetPower(true));
        _offButton = Ui.AsyncButton("Turn off", () => SetPower(false));
        _onButton.HorizontalAlignment = _offButton.HorizontalAlignment = HorizontalAlignment.Stretch;
        var grid = new Grid { ColumnDefinitions = new ColumnDefinitions("*,*"), ColumnSpacing = 10 };
        grid.Children.Add(_onButton);
        Grid.SetColumn(_offButton, 1); grid.Children.Add(_offButton);
        return Ui.Card(Ui.Stack(13, Ui.Text("Power", 14, weight: FontWeight.SemiBold), grid));
    }

    private Control ColorCard()
    {
        _previewSwatch = new Border { Height = 44, CornerRadius = new CornerRadius(10), BorderThickness = new Thickness(1), BorderBrush = Ui.Line };
        _field = new ColorField { Color = _color };
        _field.ColorChanged += OnFieldColor;

        _hexBox = new TextBox { Width = 112, Text = _color.ToHex(), VerticalAlignment = VerticalAlignment.Center };
        _hexBox.KeyDown += (_, e) => { if (e.Key == Key.Enter) CommitHex(); };
        _hexBox.LostFocus += (_, _) => CommitHex();

        var presets = new WrapPanel { Orientation = Orientation.Horizontal };
        foreach (var preset in Presets)
        {
            var swatch = Ui.Button("", () => CommitColor(preset), "swatch");
            swatch.Background = new SolidColorBrush(Color.FromRgb(preset.R, preset.G, preset.B));
            swatch.Margin = new Thickness(0, 0, 7, 7);
            ToolTip.SetTip(swatch, preset.ToHex());
            presets.Children.Add(swatch);
        }

        _colorControls = Ui.Stack(13, _field.View, Ui.Row(10, Ui.MutedText("Hex", 11), _hexBox), presets);
        return Ui.Card(Ui.Stack(14, Ui.Text("Color", 14, weight: FontWeight.SemiBold), _previewSwatch, _colorControls));
    }

    private Control BrightnessCard()
    {
        _brightnessLabel = Ui.MutedText($"{_settings.Brightness}%", 12);
        _brightness = new Slider { Minimum = 0, Maximum = 100, Value = _settings.Brightness, SmallChange = 1, LargeChange = 10 };
        _brightness.PropertyChanged += (_, e) => { if (e.Property == RangeBase.ValueProperty) OnBrightness(_brightness.Value); };
        return Ui.Card(Ui.Stack(10,
            Ui.Between(Ui.Text("Brightness", 14, weight: FontWeight.SemiBold), _brightnessLabel),
            _brightness));
    }

    // Shown only for a strip that stores scenes of its own. It plays them by itself, so they carry on
    // after Beetle quits, and they need no swatch: Beetle doesn't know which colours they show.
    private Control ScenesCard()
    {
        _scenes = Ui.Stack(8);
        _scenesCard = Ui.Card(Ui.Stack(13,
            Ui.Text("Scenes", 14, weight: FontWeight.SemiBold),
            Ui.MutedText("Built into the strip, which plays them by itself, even after you quit Beetle.", 11),
            _scenes));
        BuildScenes();
        return _scenesCard;
    }

    private void BuildScenes()
    {
        _scenes.Children.Clear();
        foreach (var (title, white) in new[] { ("M O O D", false), ("W H I T E", true) })
        {
            var chips = new WrapPanel { Orientation = Orientation.Horizontal };
            foreach (var scene in _hub.Scenes.Where(s => s.IsWhite == white))
                chips.Children.Add(RegionChip(scene.Name, _strip.IsOn && !AnyEffectRunning && _strip.Scene == scene, () => _ = PlayScene(scene)));
            _scenes.Children.Add(Ui.MutedText(title, 9));
            _scenes.Children.Add(chips);
        }
        _shownScene = SceneInUse;
    }

    private StripScene? _shownScene;
    private StripScene? SceneInUse => _strip.IsOn && !AnyEffectRunning ? _strip.Scene : null;

    private async Task PlayScene(StripScene scene)
    {
        if (!_hub.IsConnected) return;
        StopEffects();
        try { await _strip.PlaySceneAsync(scene); Notice($"Playing {scene.Name}."); }
        catch (Exception e) { Notice(e.Message, true); }
        UpdatePowerUi();
    }

    private Control FireworksCard()
    {
        _fireworksSwatch = new Border { Width = 26, Height = 26, CornerRadius = new CornerRadius(7), BorderThickness = new Thickness(1), BorderBrush = Ui.Line, Background = Themes.Brush(p => p.Field) };
        _fireworksNote = Ui.MutedText("", 11);
        _fireworksButton = Ui.Button("Start fireworks", ToggleFireworks, "primary");
        _fireworksButton.HorizontalAlignment = HorizontalAlignment.Stretch;
        return Ui.Card(Ui.Stack(13,
            Ui.Between(Ui.Text("Fireworks", 14, weight: FontWeight.SemiBold), _fireworksSwatch),
            _fireworksNote,
            _fireworksButton));
    }

    private Control AmbientCard()
    {
        _ambientSwatch = new Border { Width = 26, Height = 26, CornerRadius = new CornerRadius(7), BorderThickness = new Thickness(1), BorderBrush = Ui.Line, Background = Themes.Brush(p => p.Field) };
        _ambientNote = Ui.MutedText("", 11);
        _ambientButton = Ui.Button("Start ambient", ToggleAmbient, "primary");
        _ambientButton.HorizontalAlignment = HorizontalAlignment.Stretch;
        _regionChips = new WrapPanel { Orientation = Orientation.Horizontal };
        BuildRegionChips();
        _modeChips = new WrapPanel { Orientation = Orientation.Horizontal };
        BuildModeChips();
        _boostLabel = Ui.MutedText(BoostText(_settings.AmbientBoost), 11);
        _boostSlider = new Slider { Minimum = 0, Maximum = 100, Value = _settings.AmbientBoost, SmallChange = 1, LargeChange = 10 };
        _boostSlider.PropertyChanged += (_, e) => { if (e.Property == RangeBase.ValueProperty) OnBoost(_boostSlider.Value); };
        ToolTip.SetTip(_boostSlider, "Brightens and saturates colourful parts of the screen. Dark greys stay dark.");
        return Ui.Card(Ui.Stack(13,
            Ui.Between(Ui.Text("Ambient (screen)", 14, weight: FontWeight.SemiBold), _ambientSwatch),
            _ambientNote,
            Ui.Stack(8, Ui.MutedText("C O L O R   M O D E", 9), _modeChips),
            Ui.Stack(8, Ui.MutedText("S A M P L E   A R E A", 9), _regionChips),
            Ui.Stack(2, Ui.Between(Ui.MutedText("C O L O R   B O O S T", 9), _boostLabel), _boostSlider),
            _ambientButton));
    }

    private static string BoostText(int percent) => percent == 0 ? "Off · raw screen colour" : $"{percent}%";

    // Takes effect on the next ambient sample; the strip's manual colour is never boosted.
    private void OnBoost(double value)
    {
        var percent = (int)Math.Round(value);
        _boostLabel.Text = BoostText(percent);
        _settings.AmbientBoost = percent;
        if (_ambient is not null) _ambient.Boost = percent / 100d;
    }

    // One chip per preset plus "Pick area…"; the chip for the area in use is highlighted.
    private void BuildRegionChips()
    {
        _regionChips.Children.Clear();
        var current = _settings.Region.PresetName;
        foreach (var (name, region) in SampleRegion.Presets)
            _regionChips.Children.Add(RegionChip(name, current == name, () => SetRegion(region)));
        var pick = Ui.AsyncButton(current is null ? "Custom area · change…" : "Pick area…", PickRegionAsync, "chip");
        pick.Classes.Set("active", current is null);
        pick.Margin = new Thickness(0, 0, 6, 6);
        ToolTip.SetTip(pick, "Drag a rectangle on your screen");
        _regionChips.Children.Add(pick);
    }

    // Average follows everything on screen; Selective sets black, white and greys aside first; Vivid follows the dominant vivid hue.
    private void BuildModeChips()
    {
        _modeChips.Children.Clear();
        var current = _settings.ColorMode;
        var average = RegionChip("Average", current == AmbientColorMode.Average, () => SetColorMode(AmbientColorMode.Average));
        ToolTip.SetTip(average, "Follow the average of everything in the sample area.");
        var selective = RegionChip("Selective", current == AmbientColorMode.Selective, () => SetColorMode(AmbientColorMode.Selective));
        ToolTip.SetTip(selective, "Ignore black, white and greys; follow only the colours that are left. With no colour on screen, the strip keeps its last colour.");
        var vivid = RegionChip("Vivid", current == AmbientColorMode.Vivid, () => SetColorMode(AmbientColorMode.Vivid));
        ToolTip.SetTip(vivid, "Follow the strongest, most vivid colour on screen. Black, white and greys are ignored, and different colours are never blended together.");
        _modeChips.Children.Add(average);
        _modeChips.Children.Add(selective);
        _modeChips.Children.Add(vivid);
    }

    private void SetColorMode(AmbientColorMode mode)
    {
        _settings.ColorMode = mode;
        Save();
        if (_sampler is not null) _sampler.Mode = mode; // takes effect on the next sample, even mid-run
        BuildModeChips();
        UpdateAmbientUi();
        Notice(mode switch
        {
            AmbientColorMode.Selective => "Selective: following colours only; black, white and greys are ignored.",
            AmbientColorMode.Vivid => "Vivid: following the strongest colour on screen; black, white and greys are ignored.",
            _ => "Average: following everything in the sample area.",
        });
    }

    private static Button RegionChip(string name, bool active, Action select)
    {
        var chip = Ui.Button(name, select, "chip");
        chip.Classes.Set("active", active);
        chip.Margin = new Thickness(0, 0, 6, 6);
        return chip;
    }

    private void SetRegion(SampleRegion region)
    {
        _settings.Region = region;
        Save();
        if (_sampler is not null) _sampler.Region = region; // takes effect on the next sample, even mid-run
        BuildRegionChips();
        UpdateAmbientUi();
        Notice($"Ambient follows: {region.PresetName ?? "your custom area"}.");
    }

    private async Task PickRegionAsync()
    {
        // Get Beetle out of the way so the area behind it can be picked too.
        var previous = WindowState;
        WindowState = WindowState.Minimized;
        try
        {
            var picked = await RegionPicker.PickAsync(_settings.Region);
            if (picked is { } region) SetRegion(region);
        }
        finally
        {
            WindowState = previous == WindowState.Minimized ? WindowState.Normal : previous;
            Activate();
        }
    }

    private Control RainbowCard()
    {
        _rainbowSwatch = new Border { Width = 26, Height = 26, CornerRadius = new CornerRadius(7), BorderThickness = new Thickness(1), BorderBrush = Ui.Line, Background = Themes.Brush(p => p.Field) };
        _rainbowNote = Ui.MutedText("", 11);
        _rainbowSpeedLabel = Ui.MutedText(CycleText(_settings.RainbowCycleSeconds), 11);
        // The slider reads as speed (faster to the right); the stored value is seconds per cycle.
        _rainbowSpeed = new Slider { Minimum = 1, Maximum = 20, Value = SpeedFor(_settings.RainbowCycleSeconds), SmallChange = 1, LargeChange = 2 };
        _rainbowSpeed.PropertyChanged += (_, e) => { if (e.Property == RangeBase.ValueProperty) OnRainbowSpeed(_rainbowSpeed.Value); };
        ToolTip.SetTip(_rainbowSpeed, "How fast the strip travels round the colour wheel. Takes effect while it runs.");
        _rainbowButton = Ui.Button("Start rainbow", ToggleRainbow, "primary");
        _rainbowButton.HorizontalAlignment = HorizontalAlignment.Stretch;
        return Ui.Card(Ui.Stack(13,
            Ui.Between(Ui.Text("Rainbow", 14, weight: FontWeight.SemiBold), _rainbowSwatch),
            _rainbowNote,
            Ui.Stack(2, Ui.Between(Ui.MutedText("S P E E D", 9), _rainbowSpeedLabel), _rainbowSpeed),
            _rainbowButton));
    }

    // Speed 1..20 maps to 60 s..3 s per trip round the wheel.
    private static double CycleFor(double speed) => 60 / Math.Clamp(speed, 1, 20);
    private static double SpeedFor(double cycleSeconds) => Math.Clamp(60 / cycleSeconds, 1, 20);
    private static string CycleText(double cycleSeconds) => $"{cycleSeconds:0.#} s per cycle";

    private void OnRainbowSpeed(double speed)
    {
        var cycle = CycleFor(speed);
        _settings.RainbowCycleSeconds = cycle;
        _rainbowSpeedLabel.Text = CycleText(cycle);
        if (_rainbow is not null) _rainbow.CycleSeconds = cycle;
    }

    private Control MusicCard()
    {
        _musicSwatch = new Border { Width = 26, Height = 26, CornerRadius = new CornerRadius(7), BorderThickness = new Thickness(1), BorderBrush = Ui.Line, Background = Themes.Brush(p => p.Field) };
        _musicNote = Ui.MutedText("", 11);
        _musicSensitivityLabel = Ui.MutedText($"{_settings.MusicSensitivity}%", 11);
        _musicSensitivity = new Slider { Minimum = 0, Maximum = 100, Value = _settings.MusicSensitivity, SmallChange = 1, LargeChange = 10 };
        _musicSensitivity.PropertyChanged += (_, e) => { if (e.Property == RangeBase.ValueProperty) OnMusicSensitivity(_musicSensitivity.Value); };
        ToolTip.SetTip(_musicSensitivity, "How strongly loudness drives brightness. Takes effect while it runs.");
        _musicButton = Ui.Button("Start music", ToggleMusic, "primary");
        _musicButton.HorizontalAlignment = HorizontalAlignment.Stretch;
        _musicColors = Ui.Stack(8);
        BuildMusicColors();
        return Ui.Card(Ui.Stack(13,
            Ui.Between(Ui.Text("Music", 14, weight: FontWeight.SemiBold), _musicSwatch),
            _musicNote,
            _musicColors,
            Ui.Stack(2, Ui.Between(Ui.MutedText("S E N S I T I V I T Y", 9), _musicSensitivityLabel), _musicSensitivity),
            _musicButton));
    }

    // The colours each beat steps through. A swatch toggles in or out; picked ones show their place in
    // the order. Custom colours (added from the Color card) appear after the presets so they can be removed.
    private void BuildMusicColors()
    {
        _musicColors.Children.Clear();
        var picked = _settings.MusicPalette;
        var whole = RegionChip("All colours", picked.Count == 0, () => SetMusicPalette([]));
        ToolTip.SetTip(whole, "Move round the whole colour wheel, drifting between beats.");
        var add = RegionChip("Add picked colour", false, () => ToggleMusicColor(_color.ToHex(), addOnly: true));
        ToolTip.SetTip(add, $"Add the Color card's current colour ({_color.ToHex()}) to the beat colours.");
        _musicColors.Children.Add(Ui.Between(Ui.MutedText("B E A T   C O L O R S", 9), Ui.MutedText(picked.Count == 0 ? "whole wheel" : $"{picked.Count} picked", 11)));
        _musicColors.Children.Add(new WrapPanel { Orientation = Orientation.Horizontal, Children = { whole, add } });

        var swatches = new WrapPanel { Orientation = Orientation.Horizontal };
        var choices = Presets.Select(p => p.ToHex())
            .Concat(picked.Where(hex => Presets.All(p => !p.ToHex().Equals(hex, StringComparison.OrdinalIgnoreCase))));
        foreach (var hex in choices)
        {
            if (!RgbColor.TryParseHex(hex, out var color)) continue;
            var place = picked.FindIndex(h => h.Equals(hex, StringComparison.OrdinalIgnoreCase));
            var swatch = Ui.Button("", () => ToggleMusicColor(hex), "swatch");
            swatch.Background = new SolidColorBrush(Color.FromRgb(color.R, color.G, color.B));
            swatch.Margin = new Thickness(0, 0, 7, 7);
            if (place >= 0)
            {
                swatch.Classes.Add("selected");
                // Dark ink on light colours, light ink on dark ones, so the number always reads.
                var light = (0.299 * color.R + 0.587 * color.G + 0.114 * color.B) / 255 > 0.6;
                swatch.Content = new TextBlock
                {
                    Text = (place + 1).ToString(), FontSize = 11, FontWeight = FontWeight.Bold,
                    Foreground = light ? Brushes.Black : Brushes.White,
                    HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center,
                };
            }
            ToolTip.SetTip(swatch, place >= 0 ? $"{hex}: beat colour {place + 1}. Click to remove." : $"{hex}: click to add.");
            Avalonia.Automation.AutomationProperties.SetName(swatch, $"Beat colour {hex}");
            swatches.Children.Add(swatch);
        }
        _musicColors.Children.Add(swatches);
    }

    private void ToggleMusicColor(string hex, bool addOnly = false)
    {
        var palette = _settings.MusicPalette.ToList();
        var at = palette.FindIndex(h => h.Equals(hex, StringComparison.OrdinalIgnoreCase));
        if (at >= 0) { if (addOnly) return; palette.RemoveAt(at); }
        else palette.Add(hex.ToUpperInvariant());
        SetMusicPalette(palette);
    }

    private void SetMusicPalette(List<string> palette)
    {
        _settings.MusicPalette = palette;
        Save();
        if (_music is not null) _music.Palette = _settings.MusicColors; // takes effect on the next beat
        BuildMusicColors();
        UpdateAmbientUi();
    }

    private void OnMusicSensitivity(double value)
    {
        var percent = (int)Math.Round(value);
        _musicSensitivityLabel.Text = $"{percent}%";
        _settings.MusicSensitivity = percent;
        if (_music is not null) _music.Sensitivity = percent / 100d;
    }

    private Control Footer()
    {
        _notice = Ui.MutedText("Scan to find your strip, then connect.", 11);
        return Ui.Stack(8, Ui.Separator(), Ui.Between(_notice, Ui.MutedText($"v{AppVersion.Current}", 10)));
    }

    // ---- actions -----------------------------------------------------------

    private async Task ScanAsync(bool autoConnect)
    {
        if (_scanning || _hub.IsConnected) return;
        _scanning = true; UpdateConnectionUi(); Notice("Scanning for strips…");
        try
        {
            _devices = await StripHub.ScanAsync(autoConnect ? _settings.LastDeviceId : null);
            _deviceBox.ItemsSource = _devices;
            var lastName = _settings.LastDeviceName?.Trim();
            var remembered = _devices.FirstOrDefault(d => d.Key is not null && d.Key == _settings.LastDeviceId)
                             ?? _devices.FirstOrDefault(d => lastName is not null && d.Name == lastName);
            _selected = remembered ?? _devices.FirstOrDefault();
            _deviceBox.SelectedItem = _selected;
            Notice(_devices.Count == 0
                ? "No strips found. Make sure the strip has power. A WiZ strip must be on the same network as this PC; an ELK-BLEDOM hides while its phone app is connected."
                : $"Found {_devices.Count} strip{(_devices.Count == 1 ? "" : "s")}.");
            // Only reconnect on launch to the strip used last time, never to whichever one is nearby.
            if (autoConnect && remembered is not null)
                await ConnectAsync();
        }
        catch (Exception e) { Notice(e.Message, true); }
        finally { _scanning = false; UpdateConnectionUi(); }
    }

    private async Task ToggleConnect()
    {
        if (!_hub.IsConnected) { await ConnectAsync(); return; }
        _leaving = true;
        StopEffects();
        await _hub.DisconnectAsync();
    }

    private async Task ConnectAsync()
    {
        if (_selected is null) return;
        _leaving = false;
        Notice($"Connecting to {_selected.Name}…");
        _connectButton.IsEnabled = false;
        try
        {
            await _hub.ConnectAsync(_selected);
            _settings.LastDeviceId = _selected.Key;
            _settings.LastDeviceName = _selected.Name;
            Save();
            // ConnectionChanged updates the rest of the UI.
        }
        catch (Exception e) { Notice(e.Message, true); UpdateConnectionUi(); }
    }

    private async Task SetPower(bool on)
    {
        if (!_hub.IsConnected) return;
        if (!on) StopEffects(); // a running effect would turn the strip straight back on
        try { await _strip.PowerAsync(on); UpdatePowerUi(); Notice(on ? "Strip on." : "Strip off."); }
        catch (Exception e) { Notice(e.Message, true); }
    }

    private void OnFieldColor(RgbColor color, bool committed)
    {
        _color = color;
        ShowColor(color);
        if (committed) { _settings.ColorHex = color.ToHex(); Save(); }
        _ = SendColor(color, committed);
    }

    private void CommitColor(RgbColor color)
    {
        _field.Color = color;
        OnFieldColor(color, committed: true);
    }

    private void CommitHex()
    {
        if (RgbColor.TryParseHex(_hexBox.Text, out var color)) CommitColor(color);
        else _hexBox.Text = _color.ToHex();
    }

    private async Task SendColor(RgbColor color, bool committed)
    {
        if (!_hub.IsConnected) return;
        var now = DateTime.UtcNow;
        if (!committed && (now - _lastColorSend).TotalMilliseconds < 90) return;
        _lastColorSend = now;
        try { await _strip.SetColorAsync(color); UpdatePowerUi(); }
        catch (Exception e) { Notice(e.Message, true); }
    }

    private async void OnBrightness(double value)
    {
        var percent = (int)Math.Round(value);
        _brightnessLabel.Text = $"{percent}%";
        _settings.Brightness = percent;
        if (!_hub.IsConnected || _showingReported) return;
        var now = DateTime.UtcNow;
        if ((now - _lastBrightnessSend).TotalMilliseconds < 90) return;
        _lastBrightnessSend = now;
        try { await _strip.SetBrightnessAsync(percent); }
        catch (Exception e) { Notice(e.Message, true); }
    }

    private void ToggleAmbient()
    {
        if (_ambient is { IsRunning: true }) StopAmbient();
        else StartAmbient();
    }

    private void StartAmbient()
    {
        if (!_hub.IsConnected) return;
        StopOtherEffects(keep: "ambient");
        _sampler ??= new ScreenSampler();
        _sampler.Region = _settings.Region;
        _sampler.Mode = _settings.ColorMode;
        _ambient = new AmbientController(_strip, _sampler) { Boost = _settings.AmbientBoost / 100d };
        _ambient.Sampled += color => QueuePreview(() => _ambientSwatch, color);
        _ambient.Faulted += error => Dispatcher.UIThread.Post(() => { StopAmbient(); Notice(error.Message, true); });
        _ambient.Start();
        UpdatePowerUi();
        UpdateAmbientUi();
        Notice("Ambient mode on — matching your screen.");
    }

    private void StopAmbient()
    {
        _ambient?.Stop();
        _ambient = null;
        UpdateAmbientUi();
        Notice("Ambient mode off.");
    }

    private void ToggleRainbow()
    {
        if (_rainbow is { IsRunning: true }) StopRainbow();
        else StartRainbow();
    }

    private void StartRainbow()
    {
        if (!_hub.IsConnected) return;
        StopOtherEffects(keep: "rainbow");
        _rainbow = new RainbowController(_strip) { CycleSeconds = _settings.RainbowCycleSeconds };
        _rainbow.Sampled += color => QueuePreview(() => _rainbowSwatch, color);
        _rainbow.Faulted += error => Dispatcher.UIThread.Post(() => { StopRainbow(); Notice(error.Message, true); });
        _rainbow.Start();
        UpdatePowerUi();
        UpdateAmbientUi();
        Notice("Rainbow on.");
    }

    private void StopRainbow()
    {
        _rainbow?.Stop();
        _rainbow = null;
        UpdateAmbientUi();
        Notice("Rainbow off.");
    }

    private void ToggleMusic()
    {
        if (_music is { IsRunning: true }) StopMusic();
        else StartMusic();
    }

    private void StartMusic()
    {
        if (!_hub.IsConnected) return;
        StopOtherEffects(keep: "music");
        _audio ??= new LoopbackAudioSource();
        var music = new MusicController(_strip, _audio) { Sensitivity = _settings.MusicSensitivity / 100d, Palette = _settings.MusicColors };
        music.Sampled += color => QueuePreview(() => _musicSwatch, color);
        music.Faulted += error => Dispatcher.UIThread.Post(() => { StopMusic(); Notice(error.Message, true); });
        try { music.Start(); }
        catch (Exception error)
        {
            // Usually no output device to listen to (none enabled, or one being reconfigured).
            Notice($"Could not listen to your PC's audio: {error.Message}", true);
            return;
        }
        _music = music;
        UpdatePowerUi();
        UpdateAmbientUi();
        Notice("Music mode on — reacting to what your PC is playing.");
    }

    private void StopMusic()
    {
        _music?.Stop();
        _music = null;
        UpdateAmbientUi();
        Notice("Music mode off.");
    }

    private void ToggleFireworks()
    {
        if (!IsFireworksRunning) { StartFireworks(); return; }
        StopFireworks();
        // It may have stopped in the dark between two shells; go back to the picked colour.
        ShowColor(_color);
        _ = SendColor(_color, committed: true);
    }

    private void StartFireworks()
    {
        if (!_hub.IsConnected) return;
        StopOtherEffects(keep: "fireworks");
        _fireworks = new FireworksController(_strip);
        _fireworks.Sampled += color => QueuePreview(() => _fireworksSwatch, color);
        _fireworks.Faulted += error => Dispatcher.UIThread.Post(() => { StopFireworks(); Notice(error.Message, true); });
        _fireworks.Start();
        UpdatePowerUi();
        UpdateAmbientUi();
        Notice("Fireworks on.");
    }

    private void StopFireworks()
    {
        _fireworks?.Stop();
        _fireworks = null;
        UpdateAmbientUi();
        Notice("Fireworks off.");
    }

    private void StopEffects() => StopOtherEffects(keep: "");

    // Each effect drives the strip on its own; only one runs at a time.
    private void StopOtherEffects(string keep)
    {
        if (keep != "ambient" && IsAmbientRunning) StopAmbient();
        if (keep != "rainbow" && IsRainbowRunning) StopRainbow();
        if (keep != "music" && IsMusicRunning) StopMusic();
        if (keep != "fireworks" && IsFireworksRunning) StopFireworks();
    }

    private void CycleTheme()
    {
        var index = Themes.All.ToList().FindIndex(p => p.Id == Themes.Current.Id);
        var next = Themes.All[(index + 1) % Themes.All.Count];
        _settings.Theme = next.Id; Save();
        Themes.Apply(next.Id); // raises Changed -> Rebuild
    }

    // ---- view state --------------------------------------------------------

    private void ShowColor(RgbColor color)
    {
        Paint(_previewSwatch, color);
        var hex = color.ToHex();
        if (!_hexBox.IsFocused && _hexBox.Text != hex) _hexBox.Text = hex;
    }

    /// <summary>Gives a swatch a colour, leaving it untouched (no new brush, no redraw) when it already has it.
    /// A fresh brush rather than a recoloured one, because a swatch may still hold a shared theme brush.</summary>
    private static void Paint(Border swatch, RgbColor color)
    {
        var target = Color.FromRgb(color.R, color.G, color.B);
        if (swatch.Background is SolidColorBrush { Color: var current } && current == target) return;
        swatch.Background = new SolidColorBrush(target);
    }

    // ---- live preview ---------------------------------------------------------
    // The effect loops report a colour 25-30 times a second from background threads. Only the newest one
    // matters, so at most one update waits on the UI thread at a time, and none are queued at all while
    // the window is hidden in the tray or minimised: the strip keeps going without any UI work.

    private sealed record PreviewUpdate(Func<Border> Swatch, RgbColor Color);

    private volatile bool _previewLive;
    private PreviewUpdate? _pendingPreview;
    private int _previewQueued;

    private void UpdatePreviewLive() => _previewLive = IsVisible && WindowState != WindowState.Minimized;

    private void QueuePreview(Func<Border> swatch, RgbColor color)
    {
        if (!_previewLive) return;
        Volatile.Write(ref _pendingPreview, new PreviewUpdate(swatch, color));
        if (Interlocked.Exchange(ref _previewQueued, 1) == 0)
            Dispatcher.UIThread.Post(FlushPreview, DispatcherPriority.Background);
    }

    private void FlushPreview()
    {
        Volatile.Write(ref _previewQueued, 0);
        if (Interlocked.Exchange(ref _pendingPreview, null) is not { } update || !_previewLive) return;
        Paint(update.Swatch(), update.Color);
        ShowColor(update.Color);
    }

    /// <summary>Follows what the strip says about itself: its state on connecting, and changes made in its phone app.</summary>
    private void ShowReported(StripState state)
    {
        if (!_hub.IsConnected || AnyEffectRunning) return;
        _strip.Adopt(state);
        if (state.Brightness is { } percent && !_brightness.IsPointerOver && (int)Math.Round(_brightness.Value) != percent)
        {
            _showingReported = true;
            try { _brightness.Value = percent; } finally { _showingReported = false; }
        }
        UpdatePowerUi();
    }

    private void UpdateConnectionUi()
    {
        var connected = _hub.IsConnected;
        _stripDetail.Text = connected ? _hub.Connected?.Description : "Philips WiZ or ELK-BLEDOM";
        _scenesCard.IsVisible = connected && _hub.Scenes.Count > 0;
        BuildScenes();
        _statusDot.Fill = Themes.Brush(connected ? p => p.Accent : p => p.AccentIdle);
        _statusText.Text = connected ? $"Connected · {StripName}" : _scanning ? "Scanning…" : "Not connected";
        _connectButton.Content = connected ? "Disconnect" : "Connect";
        _connectButton.Classes.Set("primary", !connected);
        _connectButton.Classes.Set("danger", connected);
        _connectButton.IsEnabled = connected || (_selected is not null && !_scanning);
        _scanButton.IsEnabled = !_scanning && !connected;
        _deviceBox.IsEnabled = !_scanning && !connected;
        _onButton.IsEnabled = _offButton.IsEnabled = connected;
        _brightness.IsEnabled = connected;
        _ambientButton.IsEnabled = connected;
        _rainbowButton.IsEnabled = connected;
        _musicButton.IsEnabled = connected;
        _fireworksButton.IsEnabled = connected;
        _colorControls.IsEnabled = connected && !AnyEffectRunning;
        StateChanged?.Invoke();
    }

    private void UpdatePowerUi()
    {
        var on = _strip.IsOn;
        _onButton.Classes.Set("primary", on);
        _offButton.Classes.Set("primary", !on);
        if (_shownScene != SceneInUse) BuildScenes();
        StateChanged?.Invoke();
    }

    private void UpdateAmbientUi()
    {
        var running = _ambient is { IsRunning: true };
        _ambientButton.Content = running ? "Stop ambient" : "Start ambient";
        _ambientButton.Classes.Set("primary", !running);
        _ambientButton.Classes.Set("danger", running);
        var area = _settings.Region.PresetName switch
        {
            null => "your custom area",
            "Full screen" => "the whole screen",
            var preset => $"the {preset.ToLowerInvariant()} of the screen",
        };
        _ambientNote.Text = (running, _settings.ColorMode) switch
        {
            (true, AmbientColorMode.Selective) => $"Matching the colours in {area}, ignoring black, white and greys. The colour picker is paused while this runs.",
            (true, AmbientColorMode.Vivid) => $"Matching the most vivid colour in {area}. The colour picker is paused while this runs.",
            (true, _) => $"Matching {area}. The colour picker is paused while this runs.",
            (false, AmbientColorMode.Selective) => $"Continuously matches the strip to the colours in {area}, ignoring black, white and greys.",
            (false, AmbientColorMode.Vivid) => $"Continuously matches the strip to the most vivid colour in {area}, ignoring black, white and greys.",
            (false, _) => $"Continuously matches the strip to the average colour of {area}.",
        };
        // The other effects share this refresh: every effect pauses the colour picker and they exclude each other.
        var rainbow = IsRainbowRunning;
        _rainbowButton.Content = rainbow ? "Stop rainbow" : "Start rainbow";
        _rainbowButton.Classes.Set("primary", !rainbow);
        _rainbowButton.Classes.Set("danger", rainbow);
        _rainbowNote.Text = rainbow
            ? "Cycling through every colour. The colour picker is paused while this runs."
            : "Cycles the strip smoothly through every colour of the rainbow.";
        var music = IsMusicRunning;
        _musicButton.Content = music ? "Stop music" : "Start music";
        _musicButton.Classes.Set("primary", !music);
        _musicButton.Classes.Set("danger", music);
        var beatColours = _settings.MusicPalette.Count;
        var onBeat = beatColours switch
        {
            0 => "beats move round the colour wheel",
            1 => "the colour is the one you picked",
            _ => $"each beat jumps to the next of your {beatColours} colours",
        };
        _musicNote.Text = music
            ? $"Reacting to what your PC is playing: loudness sets the brightness, {onBeat}."
            : $"Reacts to whatever your PC is playing, music, video or games. Brightness follows loudness; {onBeat}.";
        var fireworks = IsFireworksRunning;
        _fireworksButton.Content = fireworks ? "Stop fireworks" : "Start fireworks";
        _fireworksButton.Classes.Set("primary", !fireworks);
        _fireworksButton.Classes.Set("danger", fireworks);
        _fireworksNote.Text = fireworks
            ? "Bursting one colour at a time. The colour picker is paused while this runs."
            : "A bright burst, a crackling fade, then the next colour.";
        _colorControls.IsEnabled = _hub.IsConnected && !AnyEffectRunning;
        if (_shownScene != SceneInUse) BuildScenes();
        StateChanged?.Invoke();
    }

    private void Notice(string message, bool problem = false)
    {
        _notice.Text = message;
        _notice.Foreground = Themes.Brush(problem ? p => p.DangerText : p => p.Muted);
    }

    private void Save() => _store.Save(_settings);

    private void Shutdown()
    {
        if (_shutDown) return;
        _shutDown = true;
        _ambient?.Stop();
        _rainbow?.Stop();
        _music?.Stop();
        _fireworks?.Stop();
        _audio?.Dispose();
        _sampler?.Dispose();
        Themes.Changed -= Rebuild;
        _settings.ColorHex = _color.ToHex();
        Save();
        _hub.Dispose();
    }
}
