using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Net.Sockets;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Navigation;
using System.Windows.Threading;
using Microsoft.Data.Sqlite;
using Microsoft.Win32;

namespace LfmhUi;

public partial class MainWindow : Window
{
    private enum GatewayKind { None, Lfmh, Foreign }

    private const string GreenHex = "#4ADE80";
    private const string RedHex = "#F87171";
    private const string AmberHex = "#FBBF24";
    private const string GrayHex = "#A1A1AA";
    private const string StopHex = "#71717A";

    private static readonly Brush GreenBrush = HexBrush(GreenHex);
    private static readonly Brush RedBrush = HexBrush(RedHex);
    private static readonly Brush AmberBrush = HexBrush(AmberHex);
    private static readonly Brush GrayBrush = HexBrush(GrayHex);
    private static readonly Brush AvailableBgBrush = HexBrush("#163B26");
    private static readonly Brush DisabledBgBrush = HexBrush("#23232B");
    private static readonly Brush DisabledFgBrush = HexBrush("#8A8A96");

    private static readonly string[] DefaultFreeCombo =
    {
        "kilo/kilo-auto/free",
        "blockrun/nvidia/nemotron-3.5-lightning",
        "blockrun/stepfun/step-5-preview",
        "ovh/Qwen3.5-397B-A17B",
        "ovh/gpt-oss-120b",
        "llm7/gemma4:31b",
        "pollinations/openai-fast",
        "apifreellm/free-ai",
        "aihorde/any"
    };

    private static readonly HttpClient Http = new() { Timeout = TimeSpan.FromSeconds(120) };
    private static readonly HttpClient ProbeHttp = new() { Timeout = TimeSpan.FromSeconds(2) };
    private static readonly HttpClient ImageHttp = new() { Timeout = TimeSpan.FromMinutes(3) };

    private readonly string _lfmhDir;
    private readonly string _configPath;
    private readonly string _keysPath;
    private readonly string _dbPath;
    private readonly DispatcherTimer _statusTimer = new() { Interval = TimeSpan.FromSeconds(1.2) };
    private readonly Queue<string> _gatewayLog = new();
    private readonly object _gatewayLogLock = new();

    private Process? _gatewayProcess;
    private int? _ownGatewayPort;
    private string? _sessionPlainKey;
    private bool _keyPresent;
    private bool _keyFormatValid;
    private bool _probing;
    private bool _configDirty;
    private bool _suppressDirty;
    private bool _testing;
    private bool _generatingImage;
    private byte[]? _generatedImageBytes;
    private string? _generatedImageContentType;
    private int _port = 18900;
    private string _host = "127.0.0.1";
    private string _defaultRoute = "combo:free";
    private readonly Dictionary<string, List<string>> _combos = new(StringComparer.OrdinalIgnoreCase);
    private GatewayKind _gatewayKind = GatewayKind.None;
    private string? _lastGatewayUiKey;
    private bool _lastFailureShown;
    private string? _lastFailure;

    public ObservableCollection<ModelRow> Models { get; } = new();
    public ObservableCollection<UpstreamRow> Upstreams { get; } = new();
    public ObservableCollection<UsageRow> Usages { get; } = new();
    public ObservableCollection<UsageRow> RecentUsages { get; } = new();

    public MainWindow()
    {
        InitializeComponent();

        _lfmhDir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".lfmh");
        _configPath = Path.Combine(_lfmhDir, "config.yaml");
        _keysPath = Path.Combine(_lfmhDir, "keys.json");
        _dbPath = Path.Combine(_lfmhDir, "usage.db");

        ModelsGrid.ItemsSource = Models;
        UpstreamsGrid.ItemsSource = Upstreams;
        UsageGrid.ItemsSource = Usages;
        OverviewRecentGrid.ItemsSource = RecentUsages;
        ConfigPathText.Text = _configPath;

        LoadConfigAndSeed();
        LoadKeyState();
        RefreshUsageLogs();
        ShowView("overview");

        _statusTimer.Tick += OnStatusTimerTick;
        Loaded += OnWindowLoaded;
    }

    protected override void OnSourceInitialized(EventArgs e)
    {
        base.OnSourceInitialized(e);
        try
        {
            var hwnd = new WindowInteropHelper(this).Handle;
            var dark = 1;
            DwmSetWindowAttribute(hwnd, 20, ref dark, sizeof(int));
            DwmSetWindowAttribute(hwnd, 19, ref dark, sizeof(int));
        }
        catch
        {
            // Dark title bar is best-effort only.
        }
    }

    protected override void OnClosed(EventArgs e)
    {
        _statusTimer.Stop();
        var p = _gatewayProcess;
        _gatewayProcess = null;
        _ownGatewayPort = null;
        if (p != null)
        {
            try
            {
                if (!p.HasExited) p.Kill(entireProcessTree: true);
            }
            catch { }
            try { p.Dispose(); } catch { }
        }
        base.OnClosed(e);
    }

    private async void OnWindowLoaded(object sender, RoutedEventArgs e)
    {
        _statusTimer.Start();
        await UpdateGatewayStateAsync();
    }

    // ------------------------------------------------------------------
    // Helpers
    // ------------------------------------------------------------------

    private static Brush HexBrush(string hex)
    {
        var brush = new SolidColorBrush((Color)ColorConverter.ConvertFromString(hex));
        brush.Freeze();
        return brush;
    }

    private void SetFooter(string text, string? colorHex = null)
    {
        if (!IsInitialized) return;
        FooterStatusText.Text = text;
        FooterStatusText.ToolTip = text;
        if (!string.IsNullOrEmpty(colorHex))
            FooterStatusText.Foreground = HexBrush(colorHex);
    }

    private static string Truncate(string? text, int max)
    {
        text ??= "";
        return text.Length <= max ? text : text[..max] + "…";
    }

    private static string TrimForHint(string text)
    {
        var oneLine = text.Replace('\r', ' ').Replace('\n', ' ').Trim();
        if (oneLine.Length <= 150) return oneLine;
        return "…" + oneLine[^149..];
    }

    private static string SafeWorkingDir()
    {
        var dir = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        return Directory.Exists(dir) ? dir : Path.GetTempPath();
    }

    private static string? FindOnPath(string fileName)
    {
        var pathVar = Environment.GetEnvironmentVariable("PATH") ?? "";
        foreach (var dir in pathVar.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries))
        {
            try
            {
                var candidate = Path.Combine(dir.Trim().Trim('"'), fileName);
                if (File.Exists(candidate)) return candidate;
            }
            catch { }
        }
        return null;
    }

    private static bool TryResolveLfmh(out string file, out string argsPrefix, out string error)
    {
        var lfmhExe = FindOnPath("lfmh.exe");
        if (lfmhExe != null)
        {
            file = lfmhExe;
            argsPrefix = "";
            error = "";
            return true;
        }
        var python = FindOnPath("python.exe");
        if (python != null)
        {
            file = python;
            argsPrefix = "-m lfmh ";
            error = "";
            return true;
        }
        var py = FindOnPath("py.exe");
        if (py != null)
        {
            file = py;
            argsPrefix = "-3 -m lfmh ";
            error = "";
            return true;
        }
        file = "";
        argsPrefix = "";
        error = "未找到 lfmh.exe 或 python.exe，请确认已安装 lfmh 并加入 PATH。";
        return false;
    }

    private static string QuoteArg(string arg)
    {
        if (arg.Length > 0 && arg.IndexOfAny(new[] { ' ', '\t', '"' }) < 0) return arg;
        return "\"" + arg.Replace("\\", "\\\\").Replace("\"", "\\\"") + "\"";
    }

    private static void ConfigureProcessEnvironment(ProcessStartInfo psi)
    {
        psi.Environment["PYTHONIOENCODING"] = "utf-8";
        psi.Environment["PYTHONUNBUFFERED"] = "1";
    }

    // ------------------------------------------------------------------
    // Config
    // ------------------------------------------------------------------

    private static List<UpstreamRow> CreateDefaultUpstreams()
    {
        return new List<UpstreamRow>
        {
            new() { Name = "kilo", Enabled = true, BaseUrl = "https://api.kilo.ai/api/gateway" },
            new() { Name = "blockrun", Enabled = true, BaseUrl = "https://blockrun.ai/api/v1" },
            new() { Name = "ovh", Enabled = true, BaseUrl = "https://oai.endpoints.kepler.ai.cloud.ovh.net/v1" },
            new() { Name = "pollinations", Enabled = true, BaseUrl = "https://text.pollinations.ai/openai" },
            new() { Name = "llm7", Enabled = true, BaseUrl = "https://api.llm7.io/v1" },
            new() { Name = "aihorde", Enabled = true, BaseUrl = "https://oai.aihorde.net/v1" },
            new() { Name = "apifreellm", Enabled = true, BaseUrl = "https://api.apillmfree.com/v1" },
            new() { Name = "uncensored", Enabled = false, BaseUrl = "https://uncensored-llm.sbs/v1" },
            new() { Name = "huggingface", Enabled = false, BaseUrl = "https://router.huggingface.co/v1", TokenEnv = "HF_API_TOKEN" }
        };
    }

    private static bool TrySplitKeyValue(string trimmed, out string key, out string value)
    {
        var idx = trimmed.IndexOf(':');
        if (idx <= 0)
        {
            key = "";
            value = "";
            return false;
        }
        key = trimmed[..idx].Trim();
        value = trimmed[(idx + 1)..].Trim();
        return true;
    }

    private static string Unquote(string value)
    {
        value = value.Trim();
        if (value.Length >= 2 &&
            ((value[0] == '"' && value[^1] == '"') || (value[0] == '\'' && value[^1] == '\'')))
        {
            value = value[1..^1];
        }
        return value;
    }

    private void ResetToDefaults()
    {
        _host = "127.0.0.1";
        _port = FindFreePort(18900) ?? 18900;
        _defaultRoute = "combo:free";
        _combos.Clear();
        _combos["free"] = DefaultFreeCombo.ToList();

        _suppressDirty = true;
        foreach (var u in Upstreams) u.PropertyChanged -= OnUpstreamRowChanged;
        Upstreams.Clear();
        foreach (var u in CreateDefaultUpstreams()) Upstreams.Add(u);
        _suppressDirty = false;
    }

    private void ParseConfigFile(List<UpstreamRow> rows)
    {
        _combos.Clear();
        _defaultRoute = "combo:free";

        string? section = null;
        string? currentUpstream = null;
        string? currentCombo = null;
        var inCombos = false;

        foreach (var raw in File.ReadAllLines(_configPath, Encoding.UTF8))
        {
            var line = raw.TrimEnd();
            if (line.Length == 0) continue;
            var trimmedStart = line.TrimStart();
            if (trimmedStart.StartsWith('#')) continue;

            var indent = line.Length - trimmedStart.Length;
            var trimmed = trimmedStart.TrimEnd();

            if (indent == 0)
            {
                section = trimmed.EndsWith(':') ? trimmed[..^1].Trim() : null;
                currentUpstream = null;
                currentCombo = null;
                inCombos = false;
                continue;
            }

            switch (section)
            {
                case "server":
                    if (TrySplitKeyValue(trimmed, out var sk, out var sv))
                    {
                        if (sk == "port" && int.TryParse(Unquote(sv), NumberStyles.Integer, CultureInfo.InvariantCulture, out var p) && p is > 0 and <= 65535)
                            _port = p;
                        else if (sk == "host" && !string.IsNullOrWhiteSpace(Unquote(sv)))
                            _host = Unquote(sv);
                    }
                    break;

                case "upstreams":
                    if (indent <= 2 && trimmed.EndsWith(':'))
                    {
                        currentUpstream = Unquote(trimmed[..^1].Trim());
                        if (!rows.Any(x => string.Equals(x.Name, currentUpstream, StringComparison.OrdinalIgnoreCase)))
                            rows.Add(new UpstreamRow { Name = currentUpstream, Enabled = false, BaseUrl = "" });
                    }
                    else if (currentUpstream != null && TrySplitKeyValue(trimmed, out var uk, out var uv))
                    {
                        var row = rows.FirstOrDefault(x => string.Equals(x.Name, currentUpstream, StringComparison.OrdinalIgnoreCase));
                        if (row == null) break;
                        var val = Unquote(uv);
                        switch (uk)
                        {
                            case "enabled":
                                if (bool.TryParse(val, out var enabled)) row.Enabled = enabled;
                                break;
                            case "base_url":
                                row.BaseUrl = val;
                                break;
                            case "token_env":
                                row.TokenEnv = val;
                                break;
                            case "timeout":
                                if (double.TryParse(val, NumberStyles.Float, CultureInfo.InvariantCulture, out var timeout) && timeout > 0)
                                    row.Timeout = timeout;
                                break;
                        }
                    }
                    break;

                case "routes":
                    if (indent == 2 && trimmed == "combos:")
                    {
                        inCombos = true;
                        currentCombo = null;
                    }
                    else if (indent == 2 && TrySplitKeyValue(trimmed, out var rk, out var rv))
                    {
                        if (rk == "default") _defaultRoute = Unquote(rv);
                        inCombos = false;
                    }
                    else if (inCombos)
                    {
                        if (trimmed.StartsWith("- ", StringComparison.Ordinal))
                        {
                            if (currentCombo != null)
                            {
                                if (!_combos.TryGetValue(currentCombo, out var list))
                                {
                                    list = new List<string>();
                                    _combos[currentCombo] = list;
                                }
                                list.Add(Unquote(trimmed[2..].Trim()));
                            }
                        }
                        else if (indent >= 4 && trimmed.EndsWith(':'))
                        {
                            currentCombo = Unquote(trimmed[..^1].Trim());
                            if (!_combos.ContainsKey(currentCombo))
                                _combos[currentCombo] = new List<string>();
                        }
                    }
                    break;
            }
        }
    }

    private static bool IsPlainYamlScalar(string s)
    {
        foreach (var ch in s)
        {
            if (!(char.IsLetterOrDigit(ch) || ch is '_' or '.' or '/' or ':' or '@' or '+' or '-'))
                return false;
        }
        return s.Length > 0 && "-?:".IndexOf(s[0]) < 0;
    }

    private static string FormatYamlScalar(string? value)
    {
        var s = (value ?? "").Trim();
        if (IsPlainYamlScalar(s)) return s;
        return "\"" + s.Replace("\\", "\\\\").Replace("\"", "\\\"") + "\"";
    }

    private void WriteConfigFile()
    {
        Directory.CreateDirectory(_lfmhDir);
        var sb = new StringBuilder();
        sb.AppendLine("server:");
        sb.AppendLine($"  host: {FormatYamlScalar(_host)}");
        sb.AppendLine($"  port: {_port}");
        sb.AppendLine("upstreams:");
        foreach (var u in Upstreams)
        {
            sb.AppendLine($"  {FormatYamlScalar(u.Name)}:");
            sb.AppendLine($"    enabled: {(u.Enabled ? "true" : "false")}");
            sb.AppendLine($"    base_url: {FormatYamlScalar(u.BaseUrl)}");
            if (u.Timeout is > 0)
                sb.AppendLine($"    timeout: {u.Timeout.Value.ToString("0.0###", CultureInfo.InvariantCulture)}");
            if (!string.IsNullOrWhiteSpace(u.TokenEnv))
                sb.AppendLine($"    token_env: {FormatYamlScalar(u.TokenEnv)}");
        }
        sb.AppendLine("routes:");
        sb.AppendLine($"  default: {FormatYamlScalar(_defaultRoute)}");
        sb.AppendLine("  combos:");
        foreach (var (name, models) in _combos)
        {
            sb.AppendLine($"    {FormatYamlScalar(name)}:");
            foreach (var m in models)
                sb.AppendLine($"    - {FormatYamlScalar(m)}");
        }
        var tempPath = _configPath + ".tmp";
        File.WriteAllText(tempPath, sb.ToString(), new UTF8Encoding(false));
        try
        {
            if (File.Exists(_configPath))
                File.Replace(tempPath, _configPath, null);
            else
                File.Move(tempPath, _configPath);
        }
        finally
        {
            if (File.Exists(tempPath))
            {
                try { File.Delete(tempPath); } catch { /* best effort */ }
            }
        }
    }

    private void LoadConfigAndSeed()
    {
        _suppressDirty = true;
        foreach (var u in Upstreams) u.PropertyChanged -= OnUpstreamRowChanged;
        Upstreams.Clear();
        Models.Clear();

        _host = "127.0.0.1";
        _port = 18900;
        _defaultRoute = "combo:free";
        _combos.Clear();
        _combos["free"] = DefaultFreeCombo.ToList();

        var rows = CreateDefaultUpstreams();
        if (File.Exists(_configPath))
        {
            try
            {
                ParseConfigFile(rows);
            }
            catch (Exception ex)
            {
                SetFooter("读取配置失败: " + ex.Message, RedHex);
            }
        }

        foreach (var r in rows)
        {
            Upstreams.Add(r);
            r.PropertyChanged += OnUpstreamRowChanged;
        }

        _suppressDirty = false;
        _configDirty = false;

        if (IsInitialized)
        {
            PortBox.Text = _port.ToString(CultureInfo.InvariantCulture);
            EndpointBoxText.Text = BuildEndpointUrl();
            SidebarPortText.Text = $"端口 {_port} · 仅回环监听";
            SaveStatusText.Text = "未修改";
            SaveStatusText.Foreground = GrayBrush;
        }

        PopulateLocalModelsFromConfig();
        BuildChannelsPanel();
        UpdateRouteHint();
    }

    private void OnUpstreamRowChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (_suppressDirty || !IsInitialized) return;
        _configDirty = true;
        SaveStatusText.Text = "有未保存的更改";
        SaveStatusText.Foreground = AmberBrush;

        if (e.PropertyName == nameof(UpstreamRow.Enabled))
        {
            BuildChannelsPanel();
            PopulateLocalModelsFromConfig();
        }
    }

    private void OnSaveConfigClick(object sender, RoutedEventArgs e)
    {
        foreach (var u in Upstreams)
        {
            var url = (u.BaseUrl ?? "").Trim();
            if (!Uri.TryCreate(url, UriKind.Absolute, out var uri) ||
                (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps))
            {
                MessageBox.Show(this, $"渠道“{u.Name}”的 Base URL 无效：{u.BaseUrl}", "配置错误",
                    MessageBoxButton.OK, MessageBoxImage.Warning);
                return;
            }
            if (url != u.BaseUrl) u.BaseUrl = url;
        }

        try
        {
            WriteConfigFile();
            _configDirty = false;
            LoadConfigAndSeed();
            SaveStatusText.Text = "已保存 " + DateTime.Now.ToString("HH:mm:ss");
            SaveStatusText.Foreground = GreenBrush;
            SetFooter("配置已保存", GreenHex);
        }
        catch (Exception ex)
        {
            SetFooter("保存配置失败: " + ex.Message, RedHex);
            MessageBox.Show(this, "保存配置失败: " + ex.Message, "保存失败",
                MessageBoxButton.OK, MessageBoxImage.Error);
        }
    }

    private async void OnApplyPortClick(object sender, RoutedEventArgs e)
    {
        if (!int.TryParse(PortBox.Text.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var newPort) ||
            newPort is < 1 or > 65535)
        {
            MessageBox.Show(this, "端口必须是 1–65535 之间的整数。", "端口无效",
                MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }

        await ApplyPortAsync(newPort, warnIfOccupied: true);
    }

    private async void OnAutoPortClick(object sender, RoutedEventArgs e)
    {
        var free = FindFreePort(_port);
        if (free == null)
        {
            SetFooter("未找到可用端口，请手动输入其他端口", RedHex);
            return;
        }
        await ApplyPortAsync(free.Value, warnIfOccupied: false);
    }

    private async Task<bool> ApplyPortAsync(int newPort, bool warnIfOccupied)
    {
        if (newPort is < 1 or > 65535)
        {
            SetFooter("端口必须是 1–65535 之间的整数", RedHex);
            return false;
        }
        if (!File.Exists(_configPath))
        {
            SetFooter("尚未初始化配置，请先点击“初始化 / 生成 Key”", AmberHex);
            return false;
        }
        if (newPort != _port && await IsPortListeningAsync(newPort))
        {
            if (warnIfOccupied)
            {
                MessageBox.Show(this, $"端口 {newPort} 已被占用，请换一个端口，或点击“选空闲”自动选择。", "端口占用",
                    MessageBoxButton.OK, MessageBoxImage.Warning);
            }
            else
            {
                SetFooter($"端口 {newPort} 已被占用", RedHex);
            }
            return false;
        }

        var oldPort = _port;
        var ownRunning = _gatewayProcess is { HasExited: false };
        try
        {
            _port = newPort;
            WriteConfigFile();
            _configDirty = false;
            LoadConfigAndSeed();
            SaveStatusText.Text = "已保存";
            SaveStatusText.Foreground = GreenBrush;

            if (ownRunning)
            {
                SetFooter($"端口已保存为 {newPort}，重启网关后生效（当前仍在 127.0.0.1:{oldPort} 运行）", AmberHex);
            }
            else
            {
                _lastFailure = null;
                await UpdateGatewayStateAsync();
                SetFooter($"端口已保存为 {newPort}", GreenHex);
            }
            return true;
        }
        catch (Exception ex)
        {
            _port = oldPort;
            if (IsInitialized)
            {
                PortBox.Text = oldPort.ToString(CultureInfo.InvariantCulture);
                SidebarPortText.Text = $"端口 {oldPort} · 仅回环监听";
                EndpointBoxText.Text = BuildEndpointUrl();
            }
            SetFooter("保存端口失败: " + ex.Message, RedHex);
            return false;
        }
    }

    private static int? FindFreePort(int preferred)
    {
        const int firstDynamicPort = 49152;
        const int lastPort = 65535;
        const int candidateCount = lastPort - firstDynamicPort + 1;
        var start = Random.Shared.Next(firstDynamicPort, lastPort + 1);

        for (var offset = 0; offset < candidateCount; offset++)
        {
            var port = firstDynamicPort + (start - firstDynamicPort + offset) % candidateCount;
            if (port == preferred) continue;

            try
            {
                var listener = new TcpListener(IPAddress.Loopback, port);
                listener.Start();
                listener.Stop();
                return port;
            }
            catch (SocketException)
            {
                // Try the next dynamic port.
            }
        }
        return null;
    }

    private string DisplayHost
    {
        get
        {
            var h = string.IsNullOrWhiteSpace(_host) ? "127.0.0.1" : _host.Trim();
            if (h is "0.0.0.0" or "::" or "*") return "127.0.0.1";
            return h;
        }
    }

    private string BuildEndpointUrl() => $"http://{DisplayHost}:{_port}/v1";

    private string GetDefaultComboName()
    {
        if (_defaultRoute.StartsWith("combo:", StringComparison.OrdinalIgnoreCase))
        {
            var name = _defaultRoute[6..];
            if (_combos.ContainsKey(name)) return name;
        }
        return _combos.Keys.FirstOrDefault() ?? "free";
    }

    private void UpdateRouteHint()
    {
        if (_combos.Count == 0)
        {
            RouteHintText.Text = $"默认路由：{_defaultRoute}";
            return;
        }

        var comboName = GetDefaultComboName();
        if (_combos.TryGetValue(comboName, out var chain) && chain.Count > 0)
        {
            RouteHintText.Text = $"默认路由：{_defaultRoute}\n回退链路（{chain.Count} 个模型）：" + string.Join(" → ", chain);
        }
        else
        {
            RouteHintText.Text = $"默认路由：{_defaultRoute}\n可用组合：{string.Join("、", _combos.Keys.Select(k => $"combo:{k}"))}";
        }
    }

    // ------------------------------------------------------------------
    // Models / channels
    // ------------------------------------------------------------------

    private static ModelRow MakeModelRow(string id, string provider, string status, bool available, bool isCombo = false)
    {
        return new ModelRow
        {
            Id = id,
            Provider = provider,
            Status = status,
            Available = available,
            IsCombo = isCombo,
            StatusBackground = available ? AvailableBgBrush : DisabledBgBrush,
            StatusForeground = available ? GreenBrush : DisabledFgBrush
        };
    }

    private void UpdateModelCount()
    {
        ModelCountText.Text = Models.Count(m => m.Available && !m.IsCombo).ToString(CultureInfo.InvariantCulture);
    }

    private void PopulateLocalModelsFromConfig()
    {
        Models.Clear();
        var enabledSet = new HashSet<string>(
            Upstreams.Where(u => u.Enabled).Select(u => u.Name), StringComparer.OrdinalIgnoreCase);

        foreach (var name in _combos.Keys)
            Models.Add(MakeModelRow($"combo:{name}", "lfmh", "组合", available: true, isCombo: true));

        var comboName = GetDefaultComboName();
        var ids = new List<string>();
        if (_combos.TryGetValue(comboName, out var primary)) ids.AddRange(primary);
        foreach (var list in _combos.Values) ids.AddRange(list);
        if (ids.Count == 0) ids.AddRange(DefaultFreeCombo);

        foreach (var id in ids.Distinct(StringComparer.OrdinalIgnoreCase))
        {
            var slash = id.IndexOf('/');
            var provider = slash > 0 ? id[..slash] : "";
            var available = enabledSet.Contains(provider);
            Models.Add(MakeModelRow(id, provider, available ? "可用" : "已停用", available));
        }

        UpdateModelCount();
        if (IsInitialized)
        {
            ModelsSummaryText.Text = $"本地配置视图 · 默认路由 {_defaultRoute} · 共 {Models.Count} 项";
            ModelsEmptyText.Visibility = Models.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        }
    }

    private void BuildChannelsPanel()
    {
        if (!IsInitialized) return;
        ChannelsPanel.Children.Clear();
        foreach (var u in Upstreams)
        {
            var chip = new Border
            {
                CornerRadius = new CornerRadius(7),
                BorderThickness = new Thickness(1),
                Padding = new Thickness(10, 5, 10, 5),
                Margin = new Thickness(0, 0, 8, 8),
                Cursor = Cursors.Hand,
                Background = HexBrush(u.Enabled ? "#16241D" : "#121216"),
                BorderBrush = HexBrush(u.Enabled ? "#245236" : "#24242C"),
                ToolTip = string.IsNullOrWhiteSpace(u.BaseUrl) ? u.Name : $"{u.BaseUrl}\n{(u.Enabled ? "已启用" : "已停用")}"
            };
            var sp = new StackPanel { Orientation = Orientation.Horizontal };
            sp.Children.Add(new System.Windows.Shapes.Ellipse
            {
                Width = 6,
                Height = 6,
                Fill = HexBrush(u.Enabled ? "#22C55E" : "#52525B"),
                VerticalAlignment = VerticalAlignment.Center
            });
            sp.Children.Add(new TextBlock
            {
                Text = u.Name,
                FontSize = 11,
                Foreground = HexBrush(u.Enabled ? "#86EFAC" : "#71717A"),
                Margin = new Thickness(6, 0, 0, 0),
                VerticalAlignment = VerticalAlignment.Center
            });
            chip.Child = sp;
            chip.MouseLeftButtonUp += (_, _) => { NavUpstreams.IsChecked = true; };
            ChannelsPanel.Children.Add(chip);
        }
    }

    private async void OnRefreshModelsClick(object sender, RoutedEventArgs e)
    {
        var btn = sender as Button;
        if (btn != null)
        {
            btn.IsEnabled = false;
            btn.Content = "刷新中…";
        }
        try
        {
            PopulateLocalModelsFromConfig();
            await UpdateGatewayStateAsync();

            if (_gatewayKind != GatewayKind.Lfmh)
            {
                ModelsSummaryText.Text = "本地配置视图（网关未运行）";
                SetFooter($"网关未运行，当前显示 {Models.Count} 个本地模型", AmberHex);
                return;
            }

            if (string.IsNullOrEmpty(_sessionPlainKey))
            {
                ModelsSummaryText.Text = "本地配置视图（本次会话未生成 Key，无法请求 /v1/models）";
                SetFooter("本次会话未生成明文 Key，已显示本地配置视图；重新生成 Key 后可刷新实时清单", AmberHex);
                return;
            }

            await FetchModelsFromGatewayAsync();
        }
        finally
        {
            if (btn != null)
            {
                btn.IsEnabled = true;
                btn.Content = "刷新模型清单";
            }
        }
    }

    private async Task FetchModelsFromGatewayAsync()
    {
        try
        {
            var port = ActiveGatewayPort;
            using var req = new HttpRequestMessage(HttpMethod.Get, $"http://127.0.0.1:{port}/v1/models");
            req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", _sessionPlainKey);
            using var resp = await Http.SendAsync(req);
            var json = await resp.Content.ReadAsStringAsync();

            if ((int)resp.StatusCode == 401)
            {
                PopulateLocalModelsFromConfig();
                ModelsSummaryText.Text = "本地配置视图（网关拒绝鉴权，Key 可能已失效）";
                SetFooter("刷新模型清单失败：网关拒绝鉴权，请重新生成 Key", RedHex);
                return;
            }
            if (!resp.IsSuccessStatusCode)
            {
                PopulateLocalModelsFromConfig();
                ModelsSummaryText.Text = $"本地配置视图（网关返回 HTTP {(int)resp.StatusCode}）";
                SetFooter($"刷新模型清单失败：HTTP {(int)resp.StatusCode}", RedHex);
                return;
            }

            using var doc = JsonDocument.Parse(json);
            if (doc.RootElement.TryGetProperty("data", out var arr) && arr.ValueKind == JsonValueKind.Array)
            {
                var rows = new List<ModelRow>();
                foreach (var item in arr.EnumerateArray())
                {
                    var id = item.TryGetProperty("id", out var idProp) && idProp.ValueKind == JsonValueKind.String
                        ? idProp.GetString() ?? "" : "";
                    if (string.IsNullOrEmpty(id)) continue;
                    var owner = item.TryGetProperty("owned_by", out var ownProp) && ownProp.ValueKind == JsonValueKind.String
                        ? ownProp.GetString() ?? "" : "";
                    var isCombo = id.StartsWith("combo:", StringComparison.OrdinalIgnoreCase) ||
                                  string.Equals(owner, "lfmh", StringComparison.OrdinalIgnoreCase);
                    rows.Add(MakeModelRow(id, string.IsNullOrEmpty(owner) ? "lfmh" : owner,
                        isCombo ? "组合" : "在线", true, isCombo));
                }

                if (rows.Count > 0)
                {
                    Models.Clear();
                    foreach (var row in rows) Models.Add(row);
                    UpdateModelCount();
                    ModelsEmptyText.Visibility = Visibility.Collapsed;
                    ModelsSummaryText.Text = $"网关实时清单 · 共 {Models.Count} 项";
                    SetFooter($"模型清单已刷新，共 {Models.Count} 项", GreenHex);
                    return;
                }
            }

            PopulateLocalModelsFromConfig();
            ModelsSummaryText.Text = "本地配置视图（网关返回空清单）";
            SetFooter("网关返回空模型清单，已显示本地配置视图", AmberHex);
        }
        catch (Exception ex)
        {
            PopulateLocalModelsFromConfig();
            ModelsSummaryText.Text = "本地配置视图（网关未响应）";
            SetFooter("刷新模型清单失败: " + ex.Message, RedHex);
        }
    }

    private void OnModelsGridDoubleClick(object sender, MouseButtonEventArgs e)
    {
        if (ModelsGrid.SelectedItem is not ModelRow row) return;
        try
        {
            Clipboard.SetText(row.Id);
            SetFooter($"已复制模型 ID：{row.Id}", GreenHex);
        }
        catch
        {
            SetFooter("复制失败：剪贴板不可用", RedHex);
        }
    }

    // ------------------------------------------------------------------
    // Keys
    // ------------------------------------------------------------------

    private void LoadKeyState()
    {
        _keyPresent = false;
        _keyFormatValid = false;
        if (File.Exists(_keysPath))
        {
            try
            {
                using var doc = JsonDocument.Parse(File.ReadAllText(_keysPath, Encoding.UTF8));
                if (doc.RootElement.ValueKind == JsonValueKind.Object &&
                    doc.RootElement.TryGetProperty("hash", out var hashProp) &&
                    hashProp.ValueKind == JsonValueKind.String &&
                    !string.IsNullOrWhiteSpace(hashProp.GetString()))
                {
                    _keyPresent = true;
                    _keyFormatValid = true;
                }
            }
            catch
            {
                // Handled in UpdateKeyUi as invalid.
            }
        }
        UpdateKeyUi();
    }

    private void UpdateKeyUi()
    {
        var keyFileExists = File.Exists(_keysPath);
        InitKeyBtn.IsEnabled = !keyFileExists;
        InitKeyBtn.Content = keyFileExists ? "Key 已存在（不会覆盖）" : "初始化 / 生成 Key";

        if (!string.IsNullOrEmpty(_sessionPlainKey))
        {
            KeyInfoText.Text = _sessionPlainKey;
            KeyInfoText.Foreground = GreenBrush;
            CopyKeyBtn.IsEnabled = true;
        }
        else if (_keyPresent && _keyFormatValid)
        {
            KeyInfoText.Text = "已保存 Key 哈希 · 本次会话未生成明文\n为保护现有凭据，程序不会覆盖此 Key";
            KeyInfoText.Foreground = GrayBrush;
            CopyKeyBtn.IsEnabled = false;
        }
        else if (keyFileExists)
        {
            KeyInfoText.Text = "keys.json 格式异常；原文件已保留，不会自动覆盖";
            KeyInfoText.Foreground = AmberBrush;
            CopyKeyBtn.IsEnabled = false;
        }
        else
        {
            KeyInfoText.Text = "尚未生成 Key，请点击左侧“初始化 / 生成 Key”";
            KeyInfoText.Foreground = GrayBrush;
            CopyKeyBtn.IsEnabled = false;
        }
    }

    private void OnInitClick(object sender, RoutedEventArgs e)
    {
        try
        {
            if (File.Exists(_keysPath))
            {
                SetFooter("已存在 keys.json；为保护现有凭据，本次未做修改", AmberHex);
                MessageBox.Show(this,
                    "已存在 keys.json。初始化操作不会覆盖或重置现有凭据；原文件保持不变。",
                    "保留现有 Key", MessageBoxButton.OK, MessageBoxImage.Information);
                return;
            }

            Directory.CreateDirectory(_lfmhDir);

            var createdConfig = !File.Exists(_configPath);
            if (createdConfig)
            {
                ResetToDefaults();
                WriteConfigFile();
            }

            var rawKey = "lfmh-" + Convert.ToBase64String(RandomNumberGenerator.GetBytes(24))
                .Replace('+', '-').Replace('/', '_').TrimEnd('=');
            var hashHex = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(rawKey))).ToLowerInvariant();
            var keyDoc = new Dictionary<string, object?>
            {
                ["hash"] = hashHex,
                ["created_at"] = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() / 1000.0
            };
            var tempKeyPath = Path.Combine(_lfmhDir, $".keys.{Guid.NewGuid():N}.tmp");
            try
            {
                File.WriteAllText(tempKeyPath,
                    JsonSerializer.Serialize(keyDoc, new JsonSerializerOptions { WriteIndented = true }) + Environment.NewLine,
                    new UTF8Encoding(false));
                File.Move(tempKeyPath, _keysPath);
            }
            finally
            {
                if (File.Exists(tempKeyPath))
                {
                    try { File.Delete(tempKeyPath); } catch { }
                }
            }

            _sessionPlainKey = rawKey;
            _keyPresent = true;
            _keyFormatValid = true;

            if (createdConfig)
            {
                _configDirty = false;
                LoadConfigAndSeed();
            }

            UpdateKeyUi();

            var copied = false;
            try
            {
                Clipboard.SetText(rawKey);
                copied = true;
            }
            catch { }

            if (copied)
            {
                SetFooter(createdConfig
                    ? "已初始化配置、生成新 Key 并复制到剪贴板"
                    : "已生成新 Key 并复制到剪贴板（旧 Key 已失效）", GreenHex);
            }
            else
            {
                SetFooter("已生成新 Key（剪贴板不可用，请在“概览”中手动复制）", AmberHex);
            }
        }
        catch (UnauthorizedAccessException ex)
        {
            var message = "当前进程无法写入 LFMH 配置目录。若程序由低完整性工作区启动，请完全退出后运行项目目录中的 start.cmd；脚本会通过 Windows Explorer Shell 启动编译后的程序，避免直接继承低完整性令牌。"
                + Environment.NewLine + Environment.NewLine
                + $"详细信息：{ex.Message}"
                + Environment.NewLine + Environment.NewLine
                + "若仍失败，请确认当前 Windows 账户对自己的 .lfmh 目录具有原有访问权限；不要放宽该目录的权限。";
            SetFooter("初始化失败：当前进程无法写入用户配置目录", RedHex);
            MessageBox.Show(this, message, "初始化失败", MessageBoxButton.OK, MessageBoxImage.Error);
        }
        catch (Exception ex)
        {
            SetFooter("初始化失败: " + ex.Message, RedHex);
            MessageBox.Show(this, "初始化失败: " + ex.Message, "初始化失败",
                MessageBoxButton.OK, MessageBoxImage.Error);
        }
    }

    private void OnCopyKeyClick(object sender, RoutedEventArgs e)
    {
        if (string.IsNullOrEmpty(_sessionPlainKey))
        {
            SetFooter("本次会话没有明文 Key；明文只在生成时显示一次", AmberHex);
            return;
        }
        try
        {
            Clipboard.SetText(_sessionPlainKey);
            SetFooter("已复制 Key 到剪贴板", GreenHex);
        }
        catch
        {
            SetFooter("复制失败：剪贴板不可用", RedHex);
        }
    }

    private void OnCopyEndpointClick(object sender, RoutedEventArgs e)
    {
        try
        {
            Clipboard.SetText(EndpointBoxText.Text);
            SetFooter("已复制接入地址：" + EndpointBoxText.Text, GreenHex);
        }
        catch
        {
            SetFooter("复制失败：剪贴板不可用", RedHex);
        }
    }

    // ------------------------------------------------------------------
    // Gateway process
    // ------------------------------------------------------------------

    private int ActiveGatewayPort =>
        _gatewayProcess != null && _ownGatewayPort.HasValue ? _ownGatewayPort.Value : _port;

    private async void OnToggleServerClick(object sender, RoutedEventArgs e)
    {
        if (_gatewayProcess != null)
        {
            await StopGatewayAsync();
            return;
        }

        await UpdateGatewayStateAsync();

        if (_gatewayKind == GatewayKind.Lfmh)
        {
            SetFooter($"检测到已有 lfmh 网关在运行（端口 {_port}，非本界面启动），无法从界面停止", AmberHex);
            return;
        }
        var occupiedPort = _port;
        if (_gatewayKind == GatewayKind.Foreign || await IsPortListeningAsync(_port))
        {
            var free = FindFreePort(_port);
            if (free == null)
            {
                SetFooter($"端口 {_port} 被其他程序占用，且未找到其他可用端口", RedHex);
                return;
            }
            if (!await ApplyPortAsync(free.Value, warnIfOccupied: false))
                return;
            if (_gatewayKind != GatewayKind.None)
            {
                SetFooter($"已切换到端口 {free.Value}，但该端口状态异常，请稍后重试", RedHex);
                return;
            }
            SetFooter($"端口 {occupiedPort} 被占用，已自动切换到 {free.Value}，正在启动网关…", AmberHex);
        }
        if (!File.Exists(_configPath))
        {
            SetFooter("未找到配置，请先点击“初始化 / 生成 Key”", AmberHex);
            return;
        }
        if (!TryResolveLfmh(out var file, out var argsPrefix, out var error))
        {
            SetFooter(error, RedHex);
            return;
        }

        try
        {
            var psi = new ProcessStartInfo
            {
                FileName = file,
                Arguments = argsPrefix + "serve",
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                WorkingDirectory = SafeWorkingDir(),
                StandardOutputEncoding = Encoding.UTF8,
                StandardErrorEncoding = Encoding.UTF8
            };
            ConfigureProcessEnvironment(psi);

            lock (_gatewayLogLock) _gatewayLog.Clear();
            var p = new Process { StartInfo = psi };
            p.OutputDataReceived += (_, args) => EnqueueGatewayLog(args.Data);
            p.ErrorDataReceived += (_, args) => EnqueueGatewayLog(args.Data);

            _lastFailure = null;
            _ownGatewayPort = _port;
            p.Start();
            p.BeginOutputReadLine();
            p.BeginErrorReadLine();
            _gatewayProcess = p;

            SetFooter("正在启动本地网关…", AmberHex);
            await UpdateGatewayStateAsync();
        }
        catch (Exception ex)
        {
            _gatewayProcess = null;
            _ownGatewayPort = null;
            SetFooter("启动失败: " + ex.Message, RedHex);
        }
    }

    private void EnqueueGatewayLog(string? line)
    {
        if (string.IsNullOrWhiteSpace(line)) return;
        lock (_gatewayLogLock)
        {
            _gatewayLog.Enqueue(line.Trim());
            while (_gatewayLog.Count > 80) _gatewayLog.Dequeue();
        }
    }

    private string? GetLastGatewayLogLine()
    {
        lock (_gatewayLogLock)
        {
            if (_gatewayLog.Count == 0) return null;
            string? fallback = null;
            foreach (var line in _gatewayLog.Reverse())
            {
                fallback ??= line;
                if (line.Contains("error", StringComparison.OrdinalIgnoreCase) ||
                    line.Contains("traceback", StringComparison.OrdinalIgnoreCase) ||
                    line.Contains("exception", StringComparison.OrdinalIgnoreCase) ||
                    line.Contains("address already in use", StringComparison.OrdinalIgnoreCase))
                {
                    return TrimForHint(line);
                }
            }
            return fallback == null ? null : TrimForHint(fallback);
        }
    }

    private async Task StopGatewayAsync()
    {
        var p = _gatewayProcess;
        _gatewayProcess = null;
        _ownGatewayPort = null;
        if (p != null)
        {
            try
            {
                if (!p.HasExited)
                {
                    p.Kill(entireProcessTree: true);
                    p.WaitForExit(3000);
                }
            }
            catch { }
            try { p.Dispose(); } catch { }
        }
        _gatewayKind = GatewayKind.None;
        _lastFailure = null;
        SetFooter("本地网关已停止", StopHex);
        await UpdateGatewayStateAsync();
    }

    private async void OnStatusTimerTick(object? sender, EventArgs e)
    {
        if (_probing) return;
        await UpdateGatewayStateAsync();
    }

    private async Task UpdateGatewayStateAsync()
    {
        if (_probing) return;
        _probing = true;
        try
        {
            if (_gatewayProcess != null && _gatewayProcess.HasExited)
            {
                try { _gatewayProcess.WaitForExit(1000); } catch { }
                var log = GetLastGatewayLogLine();
                var code = -1;
                try { code = _gatewayProcess.ExitCode; } catch { }
                _gatewayProcess.Dispose();
                _gatewayProcess = null;
                _ownGatewayPort = null;
                _lastFailure = string.IsNullOrWhiteSpace(log)
                    ? $"网关进程已退出（退出码 {code}）"
                    : log;
            }

            var port = ActiveGatewayPort;
            var kind = await ProbeGatewayAsync(port);
            if (kind == GatewayKind.Lfmh) _lastFailure = null;
            _gatewayKind = kind;
            ApplyGatewayUi(kind, _gatewayProcess != null, port);
        }
        finally
        {
            _probing = false;
        }
    }

    private static bool HasLfmhIdentity(HttpResponseMessage resp, string body)
    {
        if (resp.Headers.TryGetValues("X-LFMH-Server", out var values) &&
            values.Any(v => string.Equals(v.Trim(), "lfmh", StringComparison.OrdinalIgnoreCase)))
            return true;

        // Older lfmh servers predate the identity header: unauthenticated /v1/models
        // answers 401 with this exact message.
        if (body.Contains("invalid forwardKey", StringComparison.OrdinalIgnoreCase))
            return true;

        try
        {
            using var doc = JsonDocument.Parse(body);
            if (doc.RootElement.ValueKind == JsonValueKind.Object &&
                doc.RootElement.TryGetProperty("service", out var svc) &&
                svc.ValueKind == JsonValueKind.String &&
                string.Equals(svc.GetString(), "lfmh", StringComparison.OrdinalIgnoreCase))
                return true;
        }
        catch
        {
            // Not JSON; fall through.
        }
        return false;
    }

    private static async Task<GatewayKind> ProbeGatewayAsync(int port)
    {
        var anyResponse = false;
        foreach (var path in new[] { "/health", "/v1/models" })
        {
            try
            {
                using var req = new HttpRequestMessage(HttpMethod.Get, $"http://127.0.0.1:{port}{path}");
                using var cts = new CancellationTokenSource(1500);
                using var resp = await ProbeHttp.SendAsync(req, HttpCompletionOption.ResponseContentRead, cts.Token);
                anyResponse = true;
                var body = await resp.Content.ReadAsStringAsync(cts.Token);
                if (HasLfmhIdentity(resp, body)) return GatewayKind.Lfmh;
            }
            catch
            {
                // Keep the fallback probe; no response at all means the port is free.
            }
        }
        return anyResponse ? GatewayKind.Foreign : GatewayKind.None;
    }

    private void ApplyGatewayUi(GatewayKind kind, bool own, int port)
    {
        if (!IsInitialized) return;

        var failed = !own && kind == GatewayKind.None && _lastFailure != null;
        var key = $"{(int)kind}|{own}|{port}|{failed}|{_lastFailure}";
        var changed = key != _lastGatewayUiKey;
        _lastGatewayUiKey = key;

        string status, sub, top, color;
        if (own)
        {
            if (kind == GatewayKind.Lfmh)
            {
                status = "运行中";
                sub = $"监听 127.0.0.1:{port}";
                top = "本地服务 · 运行中";
                color = GreenHex;
            }
            else if (kind == GatewayKind.Foreign)
            {
                status = "端口被占用";
                sub = $"端口 {port} 被其他程序占用";
                top = "本地服务 · 端口被占用";
                color = RedHex;
            }
            else
            {
                status = "启动中…";
                sub = "正在启动本地网关，请稍候…";
                top = "本地服务 · 启动中";
                color = AmberHex;
            }
            SetToggleButton("停止本地网关", true, "DangerBtn");
        }
        else if (kind == GatewayKind.Lfmh)
        {
            status = "运行中";
            sub = $"检测到已有 lfmh 网关监听 #{port}（外部进程）";
            top = "本地服务 · 运行中";
            color = GreenHex;
            SetToggleButton("网关由外部启动", false, "DarkBtn");
        }
        else if (kind == GatewayKind.Foreign)
        {
            status = "端口被占用";
            sub = $"端口 {port} 被其他程序占用，点击左侧自动换用空闲端口启动";
            top = "本地服务 · 端口被占用";
            color = RedHex;
            SetToggleButton("换用空闲端口启动", true, "PrimaryBtn");
        }
        else if (failed)
        {
            status = "启动失败";
            sub = _lastFailure ?? "未知错误";
            top = "本地服务 · 启动失败";
            color = RedHex;
            SetToggleButton("重新启动本地网关", true, "PrimaryBtn");
        }
        else
        {
            status = "已停止";
            sub = "点击左侧启动本地网关";
            top = "本地服务 · 已停止";
            color = StopHex;
            SetToggleButton("启动本地网关", true, "PrimaryBtn");
        }

        GatewayStatusText.Text = status;
        GatewayStatusText.Foreground = HexBrush(color);
        GatewayHintText.Text = sub;
        GatewayHintText.ToolTip = sub;
        TopStatusText.Text = top;
        TopStatusText.Foreground = HexBrush(color);
        TopStatusDot.Fill = HexBrush(color);
        FooterDot.Fill = HexBrush(color);

        var tintHex = color == GreenHex ? "#10241A"
            : color == RedHex ? "#2A1619"
            : color == AmberHex ? "#2A2313"
            : "#16161C";
        TopStatusPill.Background = HexBrush(tintHex);
        TopStatusPill.BorderBrush = HexBrush(tintHex);
        SidebarStateDot.Fill = HexBrush(color);
        SidebarGatewayStateText.Text = status;
        SidebarGatewayStateText.Foreground = HexBrush(color);
        SidebarPortText.Text = $"端口 {port} · 仅回环监听";

        if (changed)
        {
            if (own && kind == GatewayKind.Lfmh)
                SetFooter($"网关已启动，监听 127.0.0.1:{port}", GreenHex);
            else if (!own && kind == GatewayKind.Lfmh)
                SetFooter($"检测到外部 lfmh 网关正在运行（127.0.0.1:{port}）", GreenHex);
            else if (!own && kind == GatewayKind.Foreign)
                SetFooter($"端口 {port} 被其他程序占用，点击左侧“换用空闲端口启动”或手动更换端口", RedHex);
            else if (failed)
                SetFooter($"网关启动失败：{_lastFailure}", RedHex);
            else if (_lastFailureShown)
                SetFooter("本地网关已停止", StopHex);
        }
        _lastFailureShown = failed;
    }

    private void SetToggleButton(string content, bool enabled, string styleKey)
    {
        ToggleServerBtn.Content = content;
        ToggleServerBtn.IsEnabled = enabled;
        if (TryFindResource(styleKey) is Style style && !ReferenceEquals(ToggleServerBtn.Style, style))
            ToggleServerBtn.Style = style;
    }

    private static async Task<bool> IsPortListeningAsync(int port)
    {
        try
        {
            using var tcp = new TcpClient();
            using var cts = new CancellationTokenSource(500);
            await tcp.ConnectAsync(IPAddress.Loopback, port, cts.Token);
            return true;
        }
        catch
        {
            return false;
        }
    }

    // ------------------------------------------------------------------
    // Route testing
    // ------------------------------------------------------------------

    private async void OnTestModelClick(object sender, RoutedEventArgs e)
    {
        if (_testing) return;
        var model = string.IsNullOrWhiteSpace(TestModelBox.Text) ? "combo:free" : TestModelBox.Text.Trim();

        _testing = true;
        TestButton.IsEnabled = false;
        TestButton.Content = "测试中…";
        TestOutputText.Text = "正在测试，请稍候…";
        try
        {
            await UpdateGatewayStateAsync();

            if (_gatewayKind == GatewayKind.Lfmh && !string.IsNullOrEmpty(_sessionPlainKey))
                await TestViaGatewayAsync(model);
            else
                await TestViaCliAsync(model);
        }
        catch (Exception ex)
        {
            TestOutputText.Text = "测试失败: " + ex.Message;
        }
        finally
        {
            _testing = false;
            TestButton.IsEnabled = true;
            TestButton.Content = "测试路由";
        }
    }

    private void OnTestModelKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key != Key.Enter) return;
        e.Handled = true;
        OnTestModelClick(sender, e);
    }

    private async Task TestViaGatewayAsync(string model)
    {
        var sw = Stopwatch.StartNew();
        var payload = JsonSerializer.Serialize(new
        {
            model,
            messages = new[] { new { role = "user", content = "hi" } },
            max_tokens = 16,
            stream = false
        });

        using var req = new HttpRequestMessage(HttpMethod.Post,
            $"http://127.0.0.1:{ActiveGatewayPort}/v1/chat/completions")
        {
            Content = new StringContent(payload, Encoding.UTF8, "application/json")
        };
        req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", _sessionPlainKey);

        using var resp = await Http.SendAsync(req);
        sw.Stop();
        var body = await resp.Content.ReadAsStringAsync();
        var provider = resp.Headers.TryGetValues("X-LFMH-Provider", out var vals)
            ? string.Join(",", vals) : "";
        var sb = new StringBuilder();
        sb.AppendLine("模式：本地网关 HTTP");
        sb.Append($"模型：{model}    状态：HTTP {(int)resp.StatusCode}    耗时：{sw.ElapsedMilliseconds} ms");
        if (!string.IsNullOrEmpty(provider)) sb.Append($"    命中上游：{provider}");
        sb.AppendLine();
        sb.AppendLine();

        if (resp.IsSuccessStatusCode)
        {
            string? content = null;
            try
            {
                using var doc = JsonDocument.Parse(body);
                if (doc.RootElement.TryGetProperty("choices", out var choices) &&
                    choices.ValueKind == JsonValueKind.Array && choices.GetArrayLength() > 0 &&
                    choices[0].TryGetProperty("message", out var msg) &&
                    msg.TryGetProperty("content", out var c) && c.ValueKind == JsonValueKind.String)
                {
                    content = c.GetString();
                }
            }
            catch { }

            sb.AppendLine("响应内容：");
            if (content != null)
            {
                sb.AppendLine(Truncate(content, 4000));
            }
            else
            {
                sb.AppendLine(Truncate(body, 4000));
            }
            SetFooter($"路由测试成功（HTTP {(int)resp.StatusCode}，{sw.ElapsedMilliseconds} ms）", GreenHex);
        }
        else
        {
            sb.AppendLine("错误响应：");
            sb.AppendLine(Truncate(body, 4000));
            SetFooter($"路由测试失败：HTTP {(int)resp.StatusCode}", RedHex);
        }

        TestOutputText.Text = sb.ToString();

        if (!string.IsNullOrEmpty(provider))
        {
            LastProviderText.Text = $"最近命中: {provider} · {model}";
            LastProviderText.ToolTip = LastProviderText.Text;
        }

        RefreshUsageLogs();
    }

    private async Task TestViaCliAsync(string model)
    {
        if (!TryResolveLfmh(out var file, out var argsPrefix, out var error))
        {
            TestOutputText.Text = error;
            SetFooter(error, RedHex);
            return;
        }

        TestOutputText.Text = "未在本次会话生成 Key 或网关未运行，改用命令行直连测试…";

        var psi = new ProcessStartInfo
        {
            FileName = file,
            Arguments = argsPrefix + "test " + QuoteArg(model),
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            WorkingDirectory = SafeWorkingDir(),
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8
        };
        ConfigureProcessEnvironment(psi);

        using var p = new Process { StartInfo = psi };
        var stdout = new StringBuilder();
        var stderr = new StringBuilder();
        p.OutputDataReceived += (_, e) => { if (e.Data != null) stdout.AppendLine(e.Data); };
        p.ErrorDataReceived += (_, e) => { if (e.Data != null) stderr.AppendLine(e.Data); };

        var sw = Stopwatch.StartNew();
        if (!p.Start())
        {
            TestOutputText.Text = "无法启动 lfmh 进程。";
            return;
        }
        p.BeginOutputReadLine();
        p.BeginErrorReadLine();

        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(180));
        try
        {
            await p.WaitForExitAsync(cts.Token);
            try { p.WaitForExit(); } catch { }
        }
        catch (OperationCanceledException)
        {
            try { p.Kill(entireProcessTree: true); } catch { }
            TestOutputText.Text = "命令行测试超时（180 秒），已终止。";
            SetFooter("命令行测试超时", RedHex);
            return;
        }
        sw.Stop();

        var output = (stdout.ToString() + stderr.ToString()).Trim();
        TestOutputText.Text =
            $"模式：命令行直连（不经本地网关，无需 Key）\n" +
            $"模型：{model}    退出码：{p.ExitCode}    耗时：{sw.ElapsedMilliseconds} ms\n\n" +
            (string.IsNullOrEmpty(output) ? "(无输出)" : output);

        var provider = output
            .Split('\n', StringSplitOptions.RemoveEmptyEntries)
            .Select(l => l.Trim())
            .FirstOrDefault(l => l.StartsWith("OK via ", StringComparison.OrdinalIgnoreCase));
        if (provider != null)
        {
            var name = provider["OK via ".Length..].Trim();
            LastProviderText.Text = $"最近命中: {name}（CLI）";
            LastProviderText.ToolTip = LastProviderText.Text;
        }

        if (p.ExitCode == 0)
            SetFooter($"路由测试成功（CLI，{sw.ElapsedMilliseconds} ms）", GreenHex);
        else
            SetFooter($"路由测试失败（CLI 退出码 {p.ExitCode}）", RedHex);
    }

    // ------------------------------------------------------------------
    // Usage
    // ------------------------------------------------------------------

    private void UpdateOverviewRecentVisibility()
    {
        if (!IsInitialized) return;
        var hasRows = RecentUsages.Count > 0;
        OverviewRecentGrid.Visibility = hasRows ? Visibility.Visible : Visibility.Collapsed;
        OverviewRecentEmptyText.Visibility = hasRows ? Visibility.Collapsed : Visibility.Visible;
    }

    private void RefreshUsageLogs()
    {
        Usages.Clear();
        RecentUsages.Clear();
        UpdateOverviewRecentVisibility();

        if (!File.Exists(_dbPath))
        {
            SetUsageTotals(0, 0, 0, null, null, "暂无 usage.db，产生请求后会自动生成");
            UsageEmptyText.Visibility = Visibility.Visible;
            return;
        }

        try
        {
            using var conn = new SqliteConnection(
                new SqliteConnectionStringBuilder { DataSource = _dbPath, Mode = SqliteOpenMode.ReadOnly }.ToString());
            conn.Open();

            var cols = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            using (var cmd = conn.CreateCommand())
            {
                cmd.CommandText = "PRAGMA table_info(requests)";
                using var r = cmd.ExecuteReader();
                while (r.Read()) cols.Add(r.GetString(1));
            }

            if (cols.Count == 0)
            {
                SetUsageTotals(0, 0, 0, null, null, "usage.db 中尚无 requests 表");
                UsageEmptyText.Visibility = Visibility.Visible;
                return;
            }

            var legacy = cols.Contains("timestamp") && cols.Contains("requested_model") && cols.Contains("provider");
            var modern = cols.Contains("ts") && cols.Contains("model") && cols.Contains("upstream");
            if (!legacy && !modern)
            {
                SetUsageTotals(0, 0, 0, null, null, "usage.db 结构无法识别");
                UsageEmptyText.Visibility = Visibility.Visible;
                return;
            }

            long totalCount = 0, sumPrompt = 0, sumCompletion = 0;
            using (var cmd = conn.CreateCommand())
            {
                cmd.CommandText = "SELECT COUNT(*), COALESCE(SUM(prompt_tokens),0), COALESCE(SUM(completion_tokens),0) FROM requests";
                using var r = cmd.ExecuteReader();
                if (r.Read())
                {
                    totalCount = Convert.ToInt64(r.GetValue(0));
                    sumPrompt = Convert.ToInt64(r.GetValue(1));
                    sumCompletion = Convert.ToInt64(r.GetValue(2));
                }
            }

            string sql = legacy
                ? "SELECT timestamp, requested_model, provider, COALESCE(response_model,''), prompt_tokens, completion_tokens, ttfb_ms, total_ms, is_fallback FROM requests ORDER BY id DESC LIMIT 100"
                : "SELECT ts, model, upstream, '', prompt_tokens, completion_tokens, ttfb_ms, total_ms, 0 FROM requests ORDER BY id DESC LIMIT 100";

            string? lastProvider = null;
            string? lastModel = null;

            using (var cmd = conn.CreateCommand())
            {
                cmd.CommandText = sql;
                using var r = cmd.ExecuteReader();
                while (r.Read())
                {
                    var tsVal = r.IsDBNull(0) ? null : r.GetValue(0);
                    var tsText = tsVal switch
                    {
                        string s => FormatTimestampString(s),
                        long l => FormatUnixTimestamp(l),
                        double d => FormatUnixTimestamp((long)Math.Round(d)),
                        _ => tsVal?.ToString() ?? ""
                    };

                    var requested = r.IsDBNull(1) ? "" : r.GetValue(1)?.ToString() ?? "";
                    var provider = r.IsDBNull(2) ? "" : r.GetValue(2)?.ToString() ?? "";
                    var responseModel = r.IsDBNull(3) ? "" : r.GetValue(3)?.ToString() ?? "";
                    var pt = r.IsDBNull(4) ? 0 : Convert.ToInt64(r.GetValue(4));
                    var ct = r.IsDBNull(5) ? 0 : Convert.ToInt64(r.GetValue(5));
                    var ttfb = r.IsDBNull(6) ? 0.0 : Convert.ToDouble(r.GetValue(6));
                    var total = r.IsDBNull(7) ? 0.0 : Convert.ToDouble(r.GetValue(7));
                    var fallback = !r.IsDBNull(8) && Convert.ToInt64(r.GetValue(8)) != 0;

                    if (lastProvider == null)
                    {
                        lastProvider = provider;
                        lastModel = requested;
                    }

                    var row = new UsageRow
                    {
                        Timestamp = tsText,
                        RequestedModel = requested,
                        Provider = provider,
                        ResponseModel = responseModel,
                        PromptTokens = pt,
                        CompletionTokens = ct,
                        TtfbMs = ttfb,
                        TotalMs = total,
                        IsFallback = fallback
                    };
                    Usages.Add(row);
                    if (RecentUsages.Count < 5) RecentUsages.Add(row);
                }
            }

            var summary = totalCount == 0
                ? "暂无调用记录"
                : $"共 {totalCount:N0} 次请求 · 显示最近 {Usages.Count} 条（输入 {sumPrompt:N0} / 输出 {sumCompletion:N0}）";
            SetUsageTotals(totalCount, sumPrompt, sumCompletion, lastProvider, lastModel, summary);
            UsageEmptyText.Visibility = Usages.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
            UpdateOverviewRecentVisibility();
        }
        catch (Exception ex)
        {
            RecentUsages.Clear();
            UpdateOverviewRecentVisibility();
            SetUsageTotals(0, 0, 0, null, null, "读取用量失败");
            UsageEmptyText.Visibility = Visibility.Visible;
            SetFooter("读取用量失败: " + ex.Message, RedHex);
        }
    }

    private void SetUsageTotals(long count, long prompt, long completion, string? lastProvider, string? lastModel, string summary)
    {
        TotalTokensText.Text = (prompt + completion).ToString("N0", CultureInfo.InvariantCulture);
        TokenSplitText.Text = $"输入 {prompt:N0} · 输出 {completion:N0}";
        RequestCountText.Text = count.ToString("N0", CultureInfo.InvariantCulture);
        if (!string.IsNullOrEmpty(lastProvider))
        {
            LastProviderText.Text = "最近命中: " + lastProvider +
                                    (string.IsNullOrEmpty(lastModel) ? "" : $" · {lastModel}");
        }
        else
        {
            LastProviderText.Text = "最近命中: 无";
        }
        LastProviderText.ToolTip = LastProviderText.Text;
        UsageSummaryText.Text = summary;
    }

    private static string FormatTimestampString(string value)
    {
        if (DateTimeOffset.TryParse(value, CultureInfo.InvariantCulture,
                DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out var dto))
        {
            return dto.ToLocalTime().ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture);
        }
        return value;
    }

    private static string FormatUnixTimestamp(long value)
    {
        if (value <= 0) return "—";
        try
        {
            var ms = value > 100_000_000_000 ? value : value * 1000;
            return DateTimeOffset.FromUnixTimeMilliseconds(ms).ToLocalTime()
                .ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture);
        }
        catch
        {
            return value.ToString(CultureInfo.InvariantCulture);
        }
    }

    private void OnRefreshUsageClick(object sender, RoutedEventArgs e)
    {
        RefreshUsageLogs();
        SetFooter("用量数据已刷新", GreenHex);
    }

    // ------------------------------------------------------------------
    // Free image generation
    // ------------------------------------------------------------------

    private async void OnGenerateImageClick(object sender, RoutedEventArgs e)
    {
        var prompt = ImagePromptBox.Text.Trim();
        if (prompt.Length == 0)
        {
            ImageGenerationStatusText.Text = "请先输入图片描述。";
            ImageGenerationStatusText.Foreground = AmberBrush;
            ImagePromptBox.Focus();
            return;
        }

        if (_generatingImage) return;

        _generatingImage = true;
        GenerateImageButton.IsEnabled = false;
        SaveImageButton.IsEnabled = false;
        ImageGenerationStatusText.Text = "正在生成。提示词将发送给 Pollinations，免费服务可能需要等待……";
        ImageGenerationStatusText.Foreground = GrayBrush;

        try
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(3));
            var uri = new Uri(
                "https://image.pollinations.ai/prompt/" + Uri.EscapeDataString(prompt) +
                "?width=768&height=768");
            using var request = new HttpRequestMessage(HttpMethod.Get, uri);
            request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("image/*"));
            using var response = await ImageHttp.SendAsync(
                request, HttpCompletionOption.ResponseHeadersRead, timeout.Token);

            if (response.StatusCode == HttpStatusCode.TooManyRequests)
            {
                ImageGenerationStatusText.Text =
                    "已达到免费服务的频率限制：每个 IP 约 45 秒可生成一张，请稍后再试。";
                ImageGenerationStatusText.Foreground = AmberBrush;
                return;
            }

            if (!response.IsSuccessStatusCode)
            {
                ImageGenerationStatusText.Text =
                    $"图片服务返回错误（HTTP {(int)response.StatusCode} {response.ReasonPhrase}）。请稍后重试。";
                ImageGenerationStatusText.Foreground = RedBrush;
                return;
            }

            var mediaType = response.Content.Headers.ContentType?.MediaType;
            if (mediaType == null || !mediaType.StartsWith("image/", StringComparison.OrdinalIgnoreCase))
            {
                ImageGenerationStatusText.Text =
                    "图片服务未返回有效图片。免费服务可能暂时不可用，请稍后重试。";
                ImageGenerationStatusText.Foreground = RedBrush;
                return;
            }

            const int maximumImageSize = 25 * 1024 * 1024;
            if (response.Content.Headers.ContentLength is > maximumImageSize)
            {
                ImageGenerationStatusText.Text = "返回图片文件过大，已停止加载。";
                ImageGenerationStatusText.Foreground = RedBrush;
                return;
            }

            await using var responseStream = await response.Content.ReadAsStreamAsync(timeout.Token);
            using var imageBuffer = new MemoryStream();
            var buffer = new byte[81920];
            int bytesRead;
            while ((bytesRead = await responseStream.ReadAsync(buffer.AsMemory(), timeout.Token)) > 0)
            {
                if (imageBuffer.Length + bytesRead > maximumImageSize)
                {
                    ImageGenerationStatusText.Text = "返回图片文件超过 25 MB，已停止加载。";
                    ImageGenerationStatusText.Foreground = RedBrush;
                    return;
                }
                await imageBuffer.WriteAsync(buffer.AsMemory(0, bytesRead), timeout.Token);
            }

            var imageBytes = imageBuffer.ToArray();
            if (imageBytes.Length == 0)
            {
                ImageGenerationStatusText.Text = "图片服务返回了空文件，请稍后重试。";
                ImageGenerationStatusText.Foreground = RedBrush;
                return;
            }

            var bitmap = new BitmapImage();
            using (var stream = new MemoryStream(imageBytes, writable: false))
            {
                bitmap.BeginInit();
                bitmap.CacheOption = BitmapCacheOption.OnLoad;
                bitmap.StreamSource = stream;
                bitmap.EndInit();
                bitmap.Freeze();
            }

            _generatedImageBytes = imageBytes;
            _generatedImageContentType = mediaType;
            GeneratedImage.Source = bitmap;
            ImagePlaceholderText.Visibility = Visibility.Collapsed;
            SaveImageButton.IsEnabled = true;
            ImageGenerationStatusText.Text =
                $"生成完成 · {bitmap.PixelWidth} × {bitmap.PixelHeight} · 选择“另存为图片”保存到本机";
            ImageGenerationStatusText.Foreground = GreenBrush;
            SetFooter("免费图片已生成；图片仅保留在当前会话中", GreenHex);
        }
        catch (TaskCanceledException)
        {
            ImageGenerationStatusText.Text = "图片请求超时或已取消，请检查网络后稍后重试。";
            ImageGenerationStatusText.Foreground = RedBrush;
        }
        catch (HttpRequestException ex)
        {
            ImageGenerationStatusText.Text = "无法连接 Pollinations 图片服务：" + TrimForHint(ex.Message);
            ImageGenerationStatusText.Foreground = RedBrush;
        }
        catch (NotSupportedException ex)
        {
            ImageGenerationStatusText.Text = "收到的图片格式无法显示：" + TrimForHint(ex.Message);
            ImageGenerationStatusText.Foreground = RedBrush;
        }
        catch (IOException ex)
        {
            ImageGenerationStatusText.Text = "读取图片响应失败：" + TrimForHint(ex.Message);
            ImageGenerationStatusText.Foreground = RedBrush;
        }
        catch (FormatException ex)
        {
            ImageGenerationStatusText.Text = "图片响应格式无效：" + TrimForHint(ex.Message);
            ImageGenerationStatusText.Foreground = RedBrush;
        }
        finally
        {
            _generatingImage = false;
            GenerateImageButton.IsEnabled = true;
            SaveImageButton.IsEnabled = _generatedImageBytes is { Length: > 0 };
        }
    }

    private void OnSaveImageClick(object sender, RoutedEventArgs e)
    {
        if (_generatedImageBytes is not { Length: > 0 } imageBytes) return;

        var extension = _generatedImageContentType?.ToLowerInvariant() switch
        {
            "image/png" => ".png",
            "image/webp" => ".webp",
            "image/jpeg" => ".jpg",
            _ => ".img"
        };
        var filter = extension switch
        {
            ".png" => "PNG 图片 (*.png)|*.png",
            ".webp" => "WebP 图片 (*.webp)|*.webp",
            ".jpg" => "JPEG 图片 (*.jpg)|*.jpg",
            _ => "图片文件 (*.*)|*.*"
        };

        var dialog = new SaveFileDialog
        {
            Title = "保存生成的图片",
            FileName = "lfmh-image-" + DateTime.Now.ToString("yyyyMMdd-HHmmss", CultureInfo.InvariantCulture) + extension,
            DefaultExt = extension,
            Filter = filter,
            AddExtension = true
        };
        if (dialog.ShowDialog(this) != true) return;

        try
        {
            File.WriteAllBytes(dialog.FileName, imageBytes);
            ImageGenerationStatusText.Text = "图片已保存到：" + dialog.FileName;
            ImageGenerationStatusText.Foreground = GreenBrush;
            SetFooter("图片已保存到本机", GreenHex);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            ImageGenerationStatusText.Text = "保存图片失败：" + TrimForHint(ex.Message);
            ImageGenerationStatusText.Foreground = RedBrush;
        }
    }

    private void OnImageProviderLinkClick(object sender, RequestNavigateEventArgs e)
    {
        try
        {
            Process.Start(new ProcessStartInfo(e.Uri.AbsoluteUri) { UseShellExecute = true });
        }
        catch (InvalidOperationException ex)
        {
            SetFooter("无法打开 Pollinations 官网：" + ex.Message, RedHex);
        }
        catch (System.ComponentModel.Win32Exception ex)
        {
            SetFooter("无法打开 Pollinations 官网：" + ex.Message, RedHex);
        }
        e.Handled = true;
    }

    // ------------------------------------------------------------------
    // Navigation
    // ------------------------------------------------------------------

    private void OnNavChecked(object sender, RoutedEventArgs e)
    {
        if (!IsInitialized) return;
        if (sender is RadioButton { Tag: string tag })
            ShowView(tag);
    }

    private void ShowView(string view)
    {
        OverviewScroll.Visibility = view == "overview" ? Visibility.Visible : Visibility.Collapsed;
        ModelsPanel.Visibility = view == "models" ? Visibility.Visible : Visibility.Collapsed;
        TestPanel.Visibility = view == "test" ? Visibility.Visible : Visibility.Collapsed;
        ImagePanel.Visibility = view == "image" ? Visibility.Visible : Visibility.Collapsed;
        UpstreamsPanel.Visibility = view == "upstreams" ? Visibility.Visible : Visibility.Collapsed;
        UsagePanel.Visibility = view == "usage" ? Visibility.Visible : Visibility.Collapsed;

        switch (view)
        {
            case "models":
                BreadcrumbText.Text = "工作空间 › 模型清单";
                ViewTitleText.Text = "模型清单";
                ViewSubtitleText.Text = "本地配置与网关实时模型的统一视图。";
                break;
            case "test":
                BreadcrumbText.Text = "工作空间 › 路由测试";
                ViewTitleText.Text = "路由测试";
                ViewSubtitleText.Text = "发送一次最小请求，验证本地网关或上游路由链路。";
                break;
            case "image":
                BreadcrumbText.Text = "工作空间 › 图片生成";
                ViewTitleText.Text = "图片生成";
                ViewSubtitleText.Text = "使用 Pollinations 免费 Sana 模型生成图片；无需 API Key。";
                break;
            case "upstreams":
                BreadcrumbText.Text = "工作空间 › 上游开关";
                ViewTitleText.Text = "上游开关";
                ViewSubtitleText.Text = "启用或停用聚合渠道，并配置上游地址。";
                break;
            case "usage":
                BreadcrumbText.Text = "工作空间 › 用量统计";
                ViewTitleText.Text = "用量统计";
                ViewSubtitleText.Text = "来自本地 usage.db 的调用记录与 Token 消耗。";
                break;
            default:
                BreadcrumbText.Text = "工作空间 › 概览";
                ViewTitleText.Text = "工作空间概览";
                ViewSubtitleText.Text = "查看模型连接、网关状态与调用情况。";
                break;
        }

        if (view is "overview" or "usage")
            RefreshUsageLogs();
    }

    private void OnGotoUpstreamsClick(object sender, RoutedEventArgs e)
    {
        NavUpstreams.IsChecked = true;
    }

    private void OnGotoUsageClick(object sender, RoutedEventArgs e)
    {
        NavUsage.IsChecked = true;
    }

    private void OnCopyTestOutputClick(object sender, RoutedEventArgs e)
    {
        var text = TestOutputText.Text;
        if (string.IsNullOrWhiteSpace(text))
        {
            SetFooter("暂无可复制的测试输出", AmberHex);
            return;
        }
        try
        {
            Clipboard.SetText(text);
            SetFooter("已复制测试输出到剪贴板", GreenHex);
        }
        catch
        {
            SetFooter("复制失败：剪贴板不可用", RedHex);
        }
    }

    private async void OnRefreshAllClick(object sender, RoutedEventArgs e)
    {
        if (_configDirty)
        {
            var result = MessageBox.Show(this,
                "有未保存的上游配置更改，刷新将丢弃这些更改，是否继续？",
                "刷新状态", MessageBoxButton.YesNo, MessageBoxImage.Question);
            if (result != MessageBoxResult.Yes) return;
        }

        var btn = sender as Button;
        if (btn != null) btn.IsEnabled = false;
        try
        {
            LoadConfigAndSeed();
            RefreshUsageLogs();
            await UpdateGatewayStateAsync();

            if (_gatewayKind == GatewayKind.Lfmh && !string.IsNullOrEmpty(_sessionPlainKey))
                await FetchModelsFromGatewayAsync();

            SetFooter("状态已更新", GreenHex);
        }
        finally
        {
            if (btn != null) btn.IsEnabled = true;
        }
    }

    [DllImport("dwmapi.dll", PreserveSig = true)]
    private static extern int DwmSetWindowAttribute(IntPtr hwnd, int attr, ref int attrValue, int attrSize);
}

public sealed class UpstreamRow : INotifyPropertyChanged
{
    private bool _enabled;
    private string _baseUrl = "";
    private string _tokenEnv = "";
    private double? _timeout;

    public string Name { get; set; } = "";

    public bool Enabled
    {
        get => _enabled;
        set
        {
            if (_enabled == value) return;
            _enabled = value;
            OnPropertyChanged();
        }
    }

    public string BaseUrl
    {
        get => _baseUrl;
        set
        {
            if (_baseUrl == value) return;
            _baseUrl = value;
            OnPropertyChanged();
        }
    }

    public string TokenEnv
    {
        get => _tokenEnv;
        set
        {
            if (_tokenEnv == value) return;
            _tokenEnv = value;
            OnPropertyChanged();
            OnPropertyChanged(nameof(CredentialDisplay));
        }
    }

    public double? Timeout
    {
        get => _timeout;
        set
        {
            if (_timeout == value) return;
            _timeout = value;
            OnPropertyChanged();
        }
    }

    public string CredentialDisplay => string.IsNullOrWhiteSpace(_tokenEnv) ? "—" : _tokenEnv;

    public event PropertyChangedEventHandler? PropertyChanged;

    private void OnPropertyChanged([CallerMemberName] string? name = null) =>
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
}

public sealed class ModelRow
{
    public string Id { get; set; } = "";
    public string Provider { get; set; } = "";
    public string Status { get; set; } = "";
    public bool Available { get; set; }
    public bool IsCombo { get; set; }
    public Brush StatusBackground { get; set; } = Brushes.Transparent;
    public Brush StatusForeground { get; set; } = Brushes.White;
}

public sealed class UsageRow
{
    public string Timestamp { get; set; } = "";
    public string RequestedModel { get; set; } = "";
    public string Provider { get; set; } = "";
    public string ResponseModel { get; set; } = "";
    public long PromptTokens { get; set; }
    public long CompletionTokens { get; set; }
    public double TtfbMs { get; set; }
    public double TotalMs { get; set; }
    public bool IsFallback { get; set; }

    public string PromptTokensText => PromptTokens.ToString("N0", CultureInfo.InvariantCulture);
    public string CompletionTokensText => CompletionTokens.ToString("N0", CultureInfo.InvariantCulture);
    public string TtfbText => TtfbMs > 0 ? $"{TtfbMs:F0} ms" : "—";
    public string TotalText => TotalMs > 0 ? $"{TotalMs:F0} ms" : "—";
    public string FallbackText => IsFallback ? "是" : "否";
}
