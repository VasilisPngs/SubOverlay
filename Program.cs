using System.Collections.Concurrent;
using System.Diagnostics;
using System.Drawing.Imaging;
using System.Net;
using System.Runtime.InteropServices;
using System.Runtime.InteropServices.WindowsRuntime;
using System.Text;
using System.Text.Json;
using Windows.Graphics.Imaging;
using Windows.Media.Ocr;

namespace SubOverlay;

internal static class Program
{
    [STAThread]
    private static void Main()
    {
        Application.SetHighDpiMode(HighDpiMode.PerMonitorV2);
        Application.EnableVisualStyles();
        Application.SetCompatibleTextRenderingDefault(false);
        Application.Run(new TrayAppContext());
    }
}

public sealed class RegionBox
{
    public int X { get; set; }
    public int Y { get; set; }
    public int Width { get; set; }
    public int Height { get; set; }

    public bool IsValid => Width > 10 && Height > 10;

    public Rectangle ToRectangle() => new(X, Y, Width, Height);

    public static RegionBox FromRectangle(Rectangle r) => new()
    {
        X = r.X,
        Y = r.Y,
        Width = r.Width,
        Height = r.Height
    };
}

public sealed class AppConfig
{
    public string Provider { get; set; } = "gemini";
    public string ApiKey { get; set; } = "";
    public string GeminiModel { get; set; } = "gemini-helium";
    public string GeminiFallbackModel { get; set; } = "gemini-3.5-flash-lite";
    public string GeminiThinkingLevel { get; set; } = "minimal";
    public string TargetLanguage { get; set; } = "el";
    public int PollIntervalMs { get; set; } = 300;
    public float FontSize { get; set; } = 18f;
    public RegionBox SubtitleRegion { get; set; } = new();

    public static readonly string FilePath = Path.Combine(AppContext.BaseDirectory, "config.json");
    private static readonly JsonSerializerOptions JsonOptions = new() { WriteIndented = true };

    public static AppConfig Load()
    {
        if (!File.Exists(FilePath))
        {
            var created = new AppConfig();
            created.Save();
            return created;
        }

        try
        {
            var json = File.ReadAllText(FilePath);
            return JsonSerializer.Deserialize<AppConfig>(json) ?? new AppConfig();
        }
        catch
        {
            return new AppConfig();
        }
    }

    public void Save()
    {
        try
        {
            var json = JsonSerializer.Serialize(this, JsonOptions);
            File.WriteAllText(FilePath, json);
        }
        catch
        {
        }
    }
}

public sealed class ScreenOcr
{
    private readonly OcrEngine? _engine;

    public ScreenOcr()
    {
        var enUs = new Windows.Globalization.Language("en-US");
        if (OcrEngine.IsLanguageSupported(enUs))
        {
            _engine = OcrEngine.TryCreateFromLanguage(enUs);
        }

        if (_engine is null)
        {
            var enAny = OcrEngine.AvailableRecognizerLanguages
                .FirstOrDefault(l => l.LanguageTag.StartsWith("en", StringComparison.OrdinalIgnoreCase));
            _engine = enAny is not null
                ? OcrEngine.TryCreateFromLanguage(enAny)
                : OcrEngine.TryCreateFromUserProfileLanguages();
        }
    }

    public bool IsReady => _engine is not null;

    public static ulong CaptureRegion(Rectangle rect, ref byte[] buffer)
    {
        int rowBytes = rect.Width * 4;
        int totalBytes = rowBytes * rect.Height;
        if (buffer.Length != totalBytes)
        {
            buffer = new byte[totalBytes];
        }

        using var bmp = new Bitmap(rect.Width, rect.Height, PixelFormat.Format32bppArgb);
        using (var g = Graphics.FromImage(bmp))
        {
            g.CopyFromScreen(rect.Left, rect.Top, 0, 0, rect.Size, CopyPixelOperation.SourceCopy);
        }

        var data = bmp.LockBits(new Rectangle(0, 0, rect.Width, rect.Height), ImageLockMode.ReadOnly, PixelFormat.Format32bppArgb);
        try
        {
            if (data.Stride == rowBytes)
            {
                Marshal.Copy(data.Scan0, buffer, 0, totalBytes);
            }
            else
            {
                for (int y = 0; y < rect.Height; y++)
                {
                    Marshal.Copy(IntPtr.Add(data.Scan0, y * data.Stride), buffer, y * rowBytes, rowBytes);
                }
            }
        }
        finally
        {
            bmp.UnlockBits(data);
        }

        ulong hash = 14695981039346656037UL;
        for (int i = 0; i < totalBytes; i += 16)
        {
            hash ^= buffer[i];
            hash *= 1099511628211UL;
        }
        return hash;
    }

    public async Task<string> RecognizeAsync(byte[] bgra, int width, int height)
    {
        if (_engine is null || bgra.Length == 0)
        {
            return string.Empty;
        }

        using var sb = SoftwareBitmap.CreateCopyFromBuffer(
            bgra.AsBuffer(),
            BitmapPixelFormat.Bgra8,
            width,
            height,
            BitmapAlphaMode.Ignore);

        var result = await _engine.RecognizeAsync(sb);
        if (result.Lines.Count == 0)
        {
            return string.Empty;
        }

        var joined = string.Join(" ", result.Lines.Select(l => l.Text.Trim()).Where(t => t.Length > 0));
        return TextMatch.Normalize(joined);
    }
}

public readonly record struct TranslateResult(string? Text, string? Notice);

public sealed class CloudTranslator : IDisposable
{
    private readonly HttpClient _http = new() { Timeout = TimeSpan.FromSeconds(10) };
    private readonly Queue<string> _recentLines = new();
    private readonly object _historyLock = new();
    private readonly ConcurrentDictionary<string, DateTime> _modelCooldowns = new(StringComparer.OrdinalIgnoreCase);

    private bool IsCoolingDown(string key) =>
        _modelCooldowns.TryGetValue(key, out var until) && DateTime.UtcNow < until;

    private void SetCooldown(string key, int seconds) =>
        _modelCooldowns[key] = DateTime.UtcNow.AddSeconds(seconds);

    public async Task<TranslateResult> TranslateAsync(string text, AppConfig config, bool useContext, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(config.ApiKey))
        {
            return new TranslateResult(null, "Set ApiKey in config.json");
        }

        return config.Provider.Equals("google_cloud", StringComparison.OrdinalIgnoreCase)
            ? await TranslateGoogleCloudAsync(text, config, ct)
            : await TranslateGeminiAsync(text, config, useContext, ct);
    }

    private async Task<TranslateResult> TranslateGoogleCloudAsync(string text, AppConfig config, CancellationToken ct)
    {
        if (IsCoolingDown("google_cloud"))
        {
            return new TranslateResult(null, null);
        }

        var url = $"https://translation.googleapis.com/language/translate/v2?key={Uri.EscapeDataString(config.ApiKey)}";
        var payload = new
        {
            q = text,
            source = "en",
            target = config.TargetLanguage,
            format = "text"
        };

        using var content = new StringContent(JsonSerializer.Serialize(payload), Encoding.UTF8, "application/json");
        using var response = await _http.PostAsync(url, content, ct);
        if (response.StatusCode == HttpStatusCode.TooManyRequests)
        {
            SetCooldown("google_cloud", 4);
            return new TranslateResult(null, "API 429: Rate limit");
        }

        if (!response.IsSuccessStatusCode)
        {
            return new TranslateResult(null, $"Google Cloud API {(int)response.StatusCode}");
        }

        using var stream = await response.Content.ReadAsStreamAsync(ct);
        using var doc = await JsonDocument.ParseAsync(stream, cancellationToken: ct);
        if (doc.RootElement.TryGetProperty("data", out var data) &&
            data.TryGetProperty("translations", out var translations) &&
            translations.GetArrayLength() > 0 &&
            translations[0].TryGetProperty("translatedText", out var translated))
        {
            return new TranslateResult(translated.GetString()?.Trim(), null);
        }

        return new TranslateResult(null, null);
    }

    private async Task<TranslateResult> TranslateGeminiAsync(string text, AppConfig config, bool useContext, CancellationToken ct)
    {
        string primary = string.IsNullOrWhiteSpace(config.GeminiModel)
            ? "gemini-helium"
            : config.GeminiModel.Trim();

        string fallback = config.GeminiFallbackModel?.Trim() ?? string.Empty;
        if (string.IsNullOrWhiteSpace(fallback) || fallback.Equals(primary, StringComparison.OrdinalIgnoreCase))
        {
            fallback = primary.Equals("gemini-3.5-flash-lite", StringComparison.OrdinalIgnoreCase)
                ? "gemini-helium"
                : "gemini-3.5-flash-lite";
        }

        bool primaryCooling = IsCoolingDown(primary);
        bool fallbackCooling = IsCoolingDown(fallback);

        if (primaryCooling && fallbackCooling)
        {
            return new TranslateResult(null, null);
        }

        if (!primaryCooling)
        {
            var (res, shouldFallback) = await SendGeminiRequestAsync(primary, text, config, useContext, true, ct);
            if (!string.IsNullOrWhiteSpace(res.Text) || !shouldFallback || fallbackCooling)
            {
                return res;
            }
        }

        var (fbRes, _) = await SendGeminiRequestAsync(fallback, text, config, useContext, false, ct);
        return fbRes;
    }

    private async Task<(TranslateResult Result, bool ShouldFallback)> SendGeminiRequestAsync(
        string model,
        string text,
        AppConfig config,
        bool useContext,
        bool isPrimary,
        CancellationToken ct)
    {
        var url = $"https://generativelanguage.googleapis.com/v1beta/models/{model}:generateContent";
        string userPrompt = text;
        if (useContext)
        {
            lock (_historyLock)
            {
                if (_recentLines.Count > 0)
                {
                    userPrompt = $"Previous lines:\n{string.Join("\n", _recentLines)}\n\nTranslate only this line:\n{text}";
                }
            }
        }

        var generationConfig = new Dictionary<string, object>
        {
            ["maxOutputTokens"] = 512
        };

        if (!string.IsNullOrWhiteSpace(config.GeminiThinkingLevel))
        {
            generationConfig["thinkingConfig"] = new Dictionary<string, object>
            {
                ["thinkingLevel"] = config.GeminiThinkingLevel.Trim().ToLowerInvariant()
            };
        }

        var payload = new
        {
            system_instruction = new
            {
                parts = new[]
                {
                    new { text = $"Translate English video game subtitles or UI text into natural, concise {config.TargetLanguage}. Output only the translation." }
                }
            },
            contents = new[]
            {
                new
                {
                    parts = new[] { new { text = userPrompt } }
                }
            },
            safetySettings = new[]
            {
                new { category = "HARM_CATEGORY_HARASSMENT", threshold = "BLOCK_NONE" },
                new { category = "HARM_CATEGORY_HATE_SPEECH", threshold = "BLOCK_NONE" },
                new { category = "HARM_CATEGORY_SEXUALLY_EXPLICIT", threshold = "BLOCK_NONE" },
                new { category = "HARM_CATEGORY_DANGEROUS_CONTENT", threshold = "BLOCK_NONE" }
            },
            generationConfig
        };

        using var reqCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        reqCts.CancelAfter(TimeSpan.FromSeconds(5));

        try
        {
            using var req = new HttpRequestMessage(HttpMethod.Post, url);
            req.Headers.Add("x-goog-api-key", config.ApiKey);
            req.Content = new StringContent(JsonSerializer.Serialize(payload), Encoding.UTF8, "application/json");

            using var response = await _http.SendAsync(req, reqCts.Token);
            int code = (int)response.StatusCode;

            if (code == 429)
            {
                SetCooldown(model, isPrimary ? 20 : 4);
                return (new TranslateResult(null, "API 429: Rate limit"), true);
            }

            if (code == 500 || code == 502 || code == 503 || code == 504)
            {
                SetCooldown(model, isPrimary ? 30 : 4);
                return (new TranslateResult(null, $"Gemini API {code}: Server busy"), true);
            }

            if (code == 404)
            {
                SetCooldown(model, isPrimary ? 300 : 10);
                return (new TranslateResult(null, $"API 404: Model '{model}' not found"), true);
            }

            if (!response.IsSuccessStatusCode)
            {
                return (new TranslateResult(null, $"Gemini API {code}: Check ApiKey/Model"), false);
            }

            using var stream = await response.Content.ReadAsStreamAsync(reqCts.Token);
            using var doc = await JsonDocument.ParseAsync(stream, cancellationToken: reqCts.Token);
            if (doc.RootElement.TryGetProperty("candidates", out var candidates) &&
                candidates.GetArrayLength() > 0 &&
                candidates[0].TryGetProperty("content", out var contentEl) &&
                contentEl.TryGetProperty("parts", out var parts) &&
                parts.GetArrayLength() > 0)
            {
                var sb = new StringBuilder();
                foreach (var part in parts.EnumerateArray())
                {
                    if (part.TryGetProperty("thought", out var thoughtEl) &&
                        thoughtEl.ValueKind == JsonValueKind.True)
                    {
                        continue;
                    }

                    if (part.TryGetProperty("text", out var textEl))
                    {
                        var piece = textEl.GetString();
                        if (!string.IsNullOrEmpty(piece))
                        {
                            sb.Append(piece);
                        }
                    }
                }

                var result = sb.ToString().Trim();
                if (!string.IsNullOrWhiteSpace(result))
                {
                    if (useContext)
                    {
                        lock (_historyLock)
                        {
                            _recentLines.Enqueue(text);
                            while (_recentLines.Count > 2)
                            {
                                _recentLines.Dequeue();
                            }
                        }
                    }
                    return (new TranslateResult(result, null), false);
                }
            }

            return (new TranslateResult(null, null), false);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            SetCooldown(model, isPrimary ? 15 : 4);
            return (new TranslateResult(null, "Gemini API timeout"), true);
        }
        catch (HttpRequestException)
        {
            SetCooldown(model, isPrimary ? 15 : 4);
            return (new TranslateResult(null, "Gemini API network error"), true);
        }
    }

    public void Dispose() => _http.Dispose();
}

public static class TextMatch
{
    public static string Normalize(string input)
    {
        if (string.IsNullOrWhiteSpace(input))
        {
            return string.Empty;
        }

        var sb = new StringBuilder(input.Length);
        bool prevSpace = false;
        foreach (char c in input)
        {
            if (char.IsWhiteSpace(c))
            {
                if (!prevSpace && sb.Length > 0)
                {
                    sb.Append(' ');
                    prevSpace = true;
                }
            }
            else if (!char.IsControl(c))
            {
                sb.Append(c);
                prevSpace = false;
            }
        }

        var cleaned = sb.ToString().Trim();
        int letters = 0;
        foreach (char c in cleaned)
        {
            if (char.IsLetterOrDigit(c))
            {
                letters++;
            }
        }

        return letters >= 2 ? cleaned : string.Empty;
    }

    public static double Similarity(string a, string b)
    {
        if (string.Equals(a, b, StringComparison.OrdinalIgnoreCase))
        {
            return 1.0;
        }

        if (a.Length == 0 || b.Length == 0)
        {
            return 0.0;
        }

        int n = Math.Min(a.Length, 250);
        int m = Math.Min(b.Length, 250);
        int maxLen = Math.Max(n, m);

        var prev = new int[m + 1];
        var curr = new int[m + 1];

        for (int j = 0; j <= m; j++)
        {
            prev[j] = j;
        }

        for (int i = 1; i <= n; i++)
        {
            curr[0] = i;
            char ca = char.ToLowerInvariant(a[i - 1]);
            for (int j = 1; j <= m; j++)
            {
                int cost = ca == char.ToLowerInvariant(b[j - 1]) ? 0 : 1;
                curr[j] = Math.Min(Math.Min(curr[j - 1] + 1, prev[j] + 1), prev[j - 1] + cost);
            }
            (prev, curr) = (curr, prev);
        }

        return 1.0 - (double)prev[m] / maxLen;
    }
}

public sealed class OverlayForm : Form
{
    private const int WS_EX_TOPMOST = 0x00000008;
    private const int WS_EX_TRANSPARENT = 0x00000020;
    private const int WS_EX_TOOLWINDOW = 0x00000080;
    private const int WS_EX_LAYERED = 0x00080000;
    private const int WS_EX_NOACTIVATE = 0x08000000;
    private const uint WDA_EXCLUDEFROMCAPTURE = 0x00000011;
    private const uint SWP_NOACTIVATE = 0x0010;
    private static readonly IntPtr HWND_TOPMOST = new(-1);

    [DllImport("user32.dll")]
    private static extern bool SetWindowDisplayAffinity(IntPtr hWnd, uint dwAffinity);

    [DllImport("user32.dll")]
    private static extern bool SetWindowPos(IntPtr hWnd, IntPtr hWndInsertAfter, int x, int y, int cx, int cy, uint uFlags);

    private readonly Label _label;

    public OverlayForm()
    {
        FormBorderStyle = FormBorderStyle.None;
        StartPosition = FormStartPosition.Manual;
        ShowInTaskbar = false;
        TopMost = true;
        BackColor = Color.FromArgb(18, 18, 22);
        Opacity = 0.88;
        Padding = new Padding(16, 10, 16, 10);

        _label = new Label
        {
            AutoSize = false,
            Dock = DockStyle.Fill,
            ForeColor = Color.White,
            TextAlign = ContentAlignment.MiddleCenter,
            Font = new Font("Segoe UI", 18f, FontStyle.Bold, GraphicsUnit.Point)
        };

        Controls.Add(_label);
    }

    protected override bool ShowWithoutActivation => true;

    protected override CreateParams CreateParams
    {
        get
        {
            var cp = base.CreateParams;
            cp.ExStyle |= WS_EX_TOPMOST | WS_EX_TRANSPARENT | WS_EX_TOOLWINDOW | WS_EX_LAYERED | WS_EX_NOACTIVATE;
            return cp;
        }
    }

    protected override void OnHandleCreated(EventArgs e)
    {
        base.OnHandleCreated(e);
        SetWindowDisplayAffinity(Handle, WDA_EXCLUDEFROMCAPTURE);
    }

    public void ShowText(string text, Rectangle anchor, float fontSize)
    {
        if (Math.Abs(_label.Font.Size - fontSize) > 0.1f)
        {
            var oldFont = _label.Font;
            _label.Font = new Font("Segoe UI", fontSize, FontStyle.Bold, GraphicsUnit.Point);
            oldFont.Dispose();
        }

        _label.Text = text;

        var screen = Screen.FromRectangle(anchor).Bounds;
        int maxWidth = Math.Min(Math.Max(anchor.Width, 520), (int)(screen.Width * 0.85));
        var measured = TextRenderer.MeasureText(
            text,
            _label.Font,
            new Size(maxWidth - Padding.Horizontal, int.MaxValue),
            TextFormatFlags.WordBreak | TextFormatFlags.TextBoxControl);

        int w = Math.Max(anchor.Width, Math.Min(measured.Width + Padding.Horizontal + 12, maxWidth));
        int h = Math.Max(anchor.Height, Math.Min(measured.Height + Padding.Vertical + 12, (int)(screen.Height * 0.7)));
        int x = anchor.Left + (anchor.Width - w) / 2;
        int y = anchor.Top + (anchor.Height - h) / 2;

        x = Math.Clamp(x, screen.Left + 8, Math.Max(screen.Left + 8, screen.Right - w - 8));
        y = Math.Clamp(y, screen.Top + 8, Math.Max(screen.Top + 8, screen.Bottom - h - 8));

        if (!Visible)
        {
            Show();
        }

        SetWindowPos(Handle, HWND_TOPMOST, x, y, w, h, SWP_NOACTIVATE);
    }

    public void Clear()
    {
        if (Visible)
        {
            Hide();
        }
    }
}

public sealed class RegionSelectorForm : Form
{
    private const uint WDA_EXCLUDEFROMCAPTURE = 0x00000011;

    [DllImport("user32.dll")]
    private static extern bool SetWindowDisplayAffinity(IntPtr hWnd, uint dwAffinity);

    private Point _start;
    private Point _current;
    private bool _dragging;

    public Rectangle SelectedRegion { get; private set; }

    public RegionSelectorForm()
    {
        FormBorderStyle = FormBorderStyle.None;
        StartPosition = FormStartPosition.Manual;
        Bounds = SystemInformation.VirtualScreen;
        TopMost = true;
        ShowInTaskbar = false;
        DoubleBuffered = true;
        BackColor = Color.Black;
        Opacity = 0.28;
        Cursor = Cursors.Cross;
        KeyPreview = true;
    }

    protected override void OnHandleCreated(EventArgs e)
    {
        base.OnHandleCreated(e);
        SetWindowDisplayAffinity(Handle, WDA_EXCLUDEFROMCAPTURE);
    }

    protected override void OnKeyDown(KeyEventArgs e)
    {
        if (e.KeyCode == Keys.Escape)
        {
            DialogResult = DialogResult.Cancel;
            Close();
        }
        base.OnKeyDown(e);
    }

    protected override void OnMouseDown(MouseEventArgs e)
    {
        if (e.Button == MouseButtons.Right)
        {
            DialogResult = DialogResult.Cancel;
            Close();
            return;
        }

        if (e.Button == MouseButtons.Left)
        {
            _start = e.Location;
            _current = e.Location;
            _dragging = true;
            Invalidate();
        }
    }

    protected override void OnMouseMove(MouseEventArgs e)
    {
        if (_dragging)
        {
            _current = e.Location;
            Invalidate();
        }
    }

    protected override void OnMouseUp(MouseEventArgs e)
    {
        if (!_dragging || e.Button != MouseButtons.Left)
        {
            return;
        }

        _dragging = false;
        var local = GetSelectionRect();
        if (local.Width > 10 && local.Height > 10)
        {
            SelectedRegion = new Rectangle(local.X + Left, local.Y + Top, local.Width, local.Height);
            DialogResult = DialogResult.OK;
        }
        else
        {
            DialogResult = DialogResult.Cancel;
        }
        Close();
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        if (!_dragging)
        {
            return;
        }

        var rect = GetSelectionRect();
        using var fill = new SolidBrush(Color.FromArgb(40, 0, 220, 255));
        using var pen = new Pen(Color.Cyan, 2);
        e.Graphics.FillRectangle(fill, rect);
        e.Graphics.DrawRectangle(pen, rect);
    }

    private Rectangle GetSelectionRect()
    {
        int x = Math.Min(_start.X, _current.X);
        int y = Math.Min(_start.Y, _current.Y);
        int w = Math.Abs(_current.X - _start.X);
        int h = Math.Abs(_current.Y - _start.Y);
        return new Rectangle(x, y, w, h);
    }
}

internal sealed class HotkeyWindow : NativeWindow, IDisposable
{
    private const int WM_HOTKEY = 0x0312;

    [DllImport("user32.dll")]
    private static extern bool RegisterHotKey(IntPtr hWnd, int id, uint fsModifiers, uint vk);

    [DllImport("user32.dll")]
    private static extern bool UnregisterHotKey(IntPtr hWnd, int id);

    private readonly Action<int> _onPressed;
    private readonly List<int> _ids = new();

    public HotkeyWindow(Action<int> onPressed)
    {
        _onPressed = onPressed;
        CreateHandle(new CreateParams());
    }

    public void Register(int id, uint modifiers, uint vk)
    {
        if (RegisterHotKey(Handle, id, modifiers, vk))
        {
            _ids.Add(id);
        }
    }

    protected override void WndProc(ref Message m)
    {
        if (m.Msg == WM_HOTKEY)
        {
            _onPressed(m.WParam.ToInt32());
        }
        base.WndProc(ref m);
    }

    public void Dispose()
    {
        foreach (int id in _ids)
        {
            UnregisterHotKey(Handle, id);
        }
        _ids.Clear();
        if (Handle != IntPtr.Zero)
        {
            DestroyHandle();
        }
    }
}

internal sealed class TrayAppContext : ApplicationContext
{
    private const int HK_TOGGLE_LIVE = 1;
    private const int HK_SELECT_REGION = 2;
    private const int HK_ONE_SHOT = 3;
    private const uint MOD_SHIFT = 0x0004;
    private const uint MOD_NOREPEAT = 0x4000;
    private const uint VK_F8 = 0x77;
    private const uint VK_F9 = 0x78;

    private volatile AppConfig _config;
    private readonly ScreenOcr _ocr = new();
    private readonly CloudTranslator _translator = new();
    private readonly OverlayForm _overlay = new();
    private readonly HotkeyWindow _hotkeys;
    private readonly NotifyIcon _tray;
    private readonly ToolStripMenuItem _toggleItem;
    private readonly ConcurrentDictionary<string, string> _cache = new(StringComparer.OrdinalIgnoreCase);

    private CancellationTokenSource? _liveCts;
    private bool _liveEnabled;
    private bool _oneShotVisible;
    private bool _busyUi;

    public TrayAppContext()
    {
        _config = AppConfig.Load();
        _ = _overlay.Handle;

        _toggleItem = new ToolStripMenuItem("Live Subtitles: OFF (F8)", null, (_, _) => ToggleLive());
        var menu = new ContextMenuStrip();
        menu.Items.Add(_toggleItem);
        menu.Items.Add(new ToolStripMenuItem("Select Subtitle Area (Shift+F8)", null, (_, _) => SelectSubtitleRegion()));
        menu.Items.Add(new ToolStripMenuItem("Translate Area (F9)", null, async (_, _) => await RunOneShotAsync()));
        menu.Items.Add(new ToolStripMenuItem("Open config.json", null, (_, _) => OpenConfig()));
        menu.Items.Add(new ToolStripSeparator());
        menu.Items.Add(new ToolStripMenuItem("Exit", null, (_, _) => ExitThread()));

        _tray = new NotifyIcon
        {
            Icon = SystemIcons.Application,
            Text = "SubOverlay - OFF",
            ContextMenuStrip = menu,
            Visible = true
        };

        _hotkeys = new HotkeyWindow(OnHotkey);
        _hotkeys.Register(HK_TOGGLE_LIVE, MOD_NOREPEAT, VK_F8);
        _hotkeys.Register(HK_SELECT_REGION, MOD_NOREPEAT | MOD_SHIFT, VK_F8);
        _hotkeys.Register(HK_ONE_SHOT, MOD_NOREPEAT, VK_F9);
    }

    private void OpenConfig()
    {
        try
        {
            if (!File.Exists(AppConfig.FilePath))
            {
                _config.Save();
            }
            Process.Start(new ProcessStartInfo(AppConfig.FilePath) { UseShellExecute = true });
        }
        catch
        {
        }
    }

    private void ShowNotice(string text)
    {
        var primary = Screen.PrimaryScreen?.Bounds ?? new Rectangle(0, 0, 1920, 1080);
        var box = new Rectangle(primary.Width / 4, primary.Height - 180, primary.Width / 2, 70);
        _overlay.ShowText(text, box, _config.FontSize);
    }

    private async void OnHotkey(int id)
    {
        if (_busyUi)
        {
            return;
        }

        switch (id)
        {
            case HK_TOGGLE_LIVE:
                ToggleLive();
                break;
            case HK_SELECT_REGION:
                SelectSubtitleRegion();
                break;
            case HK_ONE_SHOT:
                await RunOneShotAsync();
                break;
        }
    }

    private void ToggleLive()
    {
        if (_oneShotVisible)
        {
            _oneShotVisible = false;
            _overlay.Clear();
        }

        if (_liveEnabled)
        {
            StopLive();
            return;
        }

        _config = AppConfig.Load();
        if (!_ocr.IsReady)
        {
            ShowNotice("Windows English OCR missing");
            return;
        }

        if (string.IsNullOrWhiteSpace(_config.ApiKey))
        {
            ShowNotice("Set ApiKey in config.json");
            return;
        }

        if (!_config.SubtitleRegion.IsValid && !SelectSubtitleRegion())
        {
            return;
        }

        StartLive();
    }

    private bool SelectSubtitleRegion()
    {
        bool wasLive = _liveEnabled;
        StopLive();
        _oneShotVisible = false;
        _overlay.Clear();

        _busyUi = true;
        try
        {
            using var selector = new RegionSelectorForm();
            if (selector.ShowDialog() == DialogResult.OK)
            {
                _config.SubtitleRegion = RegionBox.FromRectangle(selector.SelectedRegion);
                _config.Save();
                if (wasLive)
                {
                    StartLive();
                }
                return true;
            }
        }
        finally
        {
            _busyUi = false;
        }

        if (wasLive && _config.SubtitleRegion.IsValid)
        {
            StartLive();
        }
        return false;
    }

    private async Task RunOneShotAsync()
    {
        if (_oneShotVisible)
        {
            _oneShotVisible = false;
            _overlay.Clear();
            return;
        }

        var cfg = AppConfig.Load();
        _config = cfg;
        if (!_ocr.IsReady)
        {
            _oneShotVisible = true;
            ShowNotice("Windows English OCR missing");
            return;
        }

        if (string.IsNullOrWhiteSpace(cfg.ApiKey))
        {
            _oneShotVisible = true;
            ShowNotice("Set ApiKey in config.json");
            return;
        }

        _busyUi = true;
        Rectangle area;
        try
        {
            _overlay.Clear();
            using var selector = new RegionSelectorForm();
            if (selector.ShowDialog() != DialogResult.OK)
            {
                return;
            }
            area = selector.SelectedRegion;
        }
        finally
        {
            _busyUi = false;
        }

        await Task.Delay(80);
        var buffer = Array.Empty<byte>();
        ScreenOcr.CaptureRegion(area, ref buffer);
        var text = await _ocr.RecognizeAsync(buffer, area.Width, area.Height);
        if (string.IsNullOrEmpty(text))
        {
            _oneShotVisible = true;
            _overlay.ShowText("OCR: no text detected", area, cfg.FontSize);
            return;
        }

        if (!_cache.TryGetValue(text, out var translated))
        {
            try
            {
                var res = await _translator.TranslateAsync(text, cfg, false, CancellationToken.None);
                if (!string.IsNullOrWhiteSpace(res.Text))
                {
                    translated = res.Text;
                    CachePut(text, translated);
                }
                else if (!string.IsNullOrWhiteSpace(res.Notice))
                {
                    _oneShotVisible = true;
                    _overlay.ShowText(res.Notice, area, cfg.FontSize);
                    return;
                }
            }
            catch
            {
                return;
            }
        }

        if (!string.IsNullOrWhiteSpace(translated))
        {
            _oneShotVisible = true;
            _overlay.ShowText(translated, area, cfg.FontSize);
        }
    }

    private void StartLive()
    {
        if (_liveEnabled || !_ocr.IsReady)
        {
            return;
        }

        _liveEnabled = true;
        _toggleItem.Text = "Live Subtitles: ON (F8)";
        _tray.Text = "SubOverlay - ON";
        _liveCts = new CancellationTokenSource();
        var token = _liveCts.Token;
        _ = Task.Run(() => LiveLoopAsync(token), token);
    }

    private void StopLive()
    {
        _liveEnabled = false;
        _toggleItem.Text = "Live Subtitles: OFF (F8)";
        _tray.Text = "SubOverlay - OFF";
        _liveCts?.Cancel();
        _liveCts?.Dispose();
        _liveCts = null;
        _overlay.Clear();
    }

    private async Task LiveLoopAsync(CancellationToken ct)
    {
        var buffer = Array.Empty<byte>();
        ulong lastHash = 0;
        string pendingText = string.Empty;
        int stableTicks = 0;
        int emptyTicks = 0;
        string lastShownSource = string.Empty;
        var cfg = _config;
        int delayMs = Math.Clamp(cfg.PollIntervalMs, 150, 1000);

        while (!ct.IsCancellationRequested)
        {
            try
            {
                if (_oneShotVisible || _busyUi)
                {
                    await Task.Delay(delayMs, ct);
                    continue;
                }

                cfg = _config;
                var rect = cfg.SubtitleRegion.ToRectangle();
                ulong hash = ScreenOcr.CaptureRegion(rect, ref buffer);
                string textToTranslate = string.Empty;

                if (hash == lastHash)
                {
                    if (pendingText.Length > 0)
                    {
                        stableTicks++;
                        if (stableTicks >= 2)
                        {
                            textToTranslate = pendingText;
                        }
                    }
                    else
                    {
                        await Task.Delay(delayMs, ct);
                        continue;
                    }
                }
                else
                {
                    lastHash = hash;
                    var recognized = await _ocr.RecognizeAsync(buffer, rect.Width, rect.Height);
                    if (string.IsNullOrEmpty(recognized))
                    {
                        pendingText = string.Empty;
                        stableTicks = 0;
                        emptyTicks++;
                        if (emptyTicks >= 2 && lastShownSource.Length > 0)
                        {
                            lastShownSource = string.Empty;
                            RunOnUi(() => _overlay.Clear());
                        }
                        await Task.Delay(delayMs, ct);
                        continue;
                    }

                    emptyTicks = 0;

                    if (lastShownSource.Length > 0 && TextMatch.Similarity(recognized, lastShownSource) >= 0.90)
                    {
                        pendingText = string.Empty;
                        stableTicks = 0;
                        await Task.Delay(delayMs, ct);
                        continue;
                    }

                    if (_cache.TryGetValue(recognized, out var cached))
                    {
                        lastShownSource = recognized;
                        pendingText = string.Empty;
                        stableTicks = 0;
                        RunOnUi(() => _overlay.ShowText(cached, rect, cfg.FontSize));
                        await Task.Delay(delayMs, ct);
                        continue;
                    }

                    if (pendingText.Length > 0 && TextMatch.Similarity(recognized, pendingText) >= 0.92)
                    {
                        stableTicks++;
                        if (stableTicks >= 2)
                        {
                            textToTranslate = recognized;
                        }
                    }
                    else
                    {
                        pendingText = recognized;
                        stableTicks = 1;
                    }
                }

                if (textToTranslate.Length == 0)
                {
                    await Task.Delay(delayMs, ct);
                    continue;
                }

                if (_cache.TryGetValue(textToTranslate, out var cachedPending))
                {
                    lastShownSource = textToTranslate;
                    pendingText = string.Empty;
                    stableTicks = 0;
                    RunOnUi(() => _overlay.ShowText(cachedPending, rect, cfg.FontSize));
                    await Task.Delay(delayMs, ct);
                    continue;
                }

                var result = await _translator.TranslateAsync(textToTranslate, cfg, true, ct);
                if (!ct.IsCancellationRequested && !_oneShotVisible)
                {
                    if (!string.IsNullOrWhiteSpace(result.Text))
                    {
                        CachePut(textToTranslate, result.Text);
                        lastShownSource = textToTranslate;
                        pendingText = string.Empty;
                        stableTicks = 0;
                        RunOnUi(() => _overlay.ShowText(result.Text, rect, cfg.FontSize));
                    }
                    else if (!string.IsNullOrWhiteSpace(result.Notice))
                    {
                        pendingText = string.Empty;
                        stableTicks = 0;
                        RunOnUi(() => _overlay.ShowText(result.Notice, rect, cfg.FontSize));
                    }
                }
            }
            catch (OperationCanceledException)
            {
                break;
            }
            catch
            {
            }

            try
            {
                await Task.Delay(delayMs, ct);
            }
            catch (OperationCanceledException)
            {
                break;
            }
        }
    }

    private void CachePut(string source, string translated)
    {
        if (_cache.Count >= 2000)
        {
            _cache.Clear();
        }
        _cache[source] = translated;
    }

    private void RunOnUi(Action action)
    {
        if (!_overlay.IsDisposed && _overlay.IsHandleCreated)
        {
            _overlay.BeginInvoke(action);
        }
    }

    protected override void ExitThreadCore()
    {
        StopLive();
        _hotkeys.Dispose();
        _translator.Dispose();
        _tray.Visible = false;
        _tray.Dispose();
        _overlay.Dispose();
        base.ExitThreadCore();
    }
}
