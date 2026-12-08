using System.Text.Json;

namespace WindowsSQM;

public sealed class MainForm : Form
{
    private readonly SqmEngine _engine = new();
    private readonly System.Windows.Forms.Timer _statsTimer;

    private readonly NumericUpDown _numDown;
    private readonly NumericUpDown _numUp;
    private readonly NumericUpDown _numOverhead;
    private readonly NumericUpDown _numTarget;
    private readonly NumericUpDown _numInterval;
    private readonly RadioButton _rbFqCodel;
    private readonly RadioButton _rbCake;
    private readonly Button _btnStart;
    private readonly Button _btnStop;
    private readonly Label _lblStatus;
    private readonly TextBox _txtStats;

    private static readonly string ConfigDir = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
        "WindowsSQM");
    private static readonly string ConfigFile = Path.Combine(ConfigDir, "settings.json");

    public MainForm()
    {
        Text = "Windows 11 SQM / AQM (FQ-CoDel & CAKE-style)";
        ClientSize = new Size(520, 560);
        FormBorderStyle = FormBorderStyle.FixedSingle;
        MaximizeBox = false;
        StartPosition = FormStartPosition.CenterScreen;
        BackColor = Color.FromArgb(24, 24, 28);
        ForeColor = Color.WhiteSmoke;
        Font = new Font("Segoe UI", 9.5f);

        var cfg = LoadConfig();

        var lblTitle = new Label
        {
            Text = "Windows 11 SQM / AQM",
            Font = new Font("Segoe UI Semibold", 15f),
            AutoSize = true,
            Location = new Point(18, 14)
        };
        var lblSub = new Label
        {
            Text = "Direct kernel-level WinDivert shaping (No VPN) — DRR Fair Queuing + RFC 8289 CoDel",
            ForeColor = Color.Silver,
            AutoSize = true,
            Location = new Point(20, 44)
        };

        // Bandwidth inputs
        var lblDown = MakeLabel("Download (kbps):", 20, 82);
        _numDown = MakeNumeric(20, 104, 225, 100, 2_000_000, cfg.DownloadKbps);

        var lblUp = MakeLabel("Upload (kbps):", 265, 82);
        _numUp = MakeNumeric(265, 104, 230, 100, 2_000_000, cfg.UploadKbps);

        // Mode selector
        var lblMode = MakeLabel("Queue Discipline Mode:", 20, 146);
        _rbFqCodel = new RadioButton
        {
            Text = "FQ-CoDel (DRR + CoDel AQM) — Recommended",
            Checked = cfg.Mode == ShaperMode.FqCodel,
            AutoSize = true,
            Location = new Point(24, 170)
        };
        _rbCake = new RadioButton
        {
            Text = "CAKE-style (Flow Isolate + Overhead)",
            Checked = cfg.Mode == ShaperMode.CakeStyle,
            AutoSize = true,
            Location = new Point(24, 196)
        };

        // Tuning row
        var lblOh = MakeLabel("Overhead (bytes):", 20, 234);
        _numOverhead = MakeNumeric(20, 256, 145, 0, 256, cfg.OverheadBytes);

        var lblTarget = MakeLabel("Target (ms):", 185, 234);
        _numTarget = MakeNumeric(185, 256, 145, 1, 50, cfg.TargetMs);

        var lblInt = MakeLabel("Interval (ms):", 350, 234);
        _numInterval = MakeNumeric(350, 256, 145, 10, 500, cfg.IntervalMs);

        // Start / Stop buttons
        _btnStart = new Button
        {
            Text = "Start SQM",
            Location = new Point(20, 302),
            Size = new Size(225, 38),
            FlatStyle = FlatStyle.Flat,
            BackColor = Color.FromArgb(30, 136, 229),
            ForeColor = Color.White,
            Font = new Font("Segoe UI Semibold", 10f)
        };
        _btnStart.FlatAppearance.BorderSize = 0;
        _btnStart.Click += OnStartClicked;

        _btnStop = new Button
        {
            Text = "Stop",
            Location = new Point(265, 302),
            Size = new Size(230, 38),
            FlatStyle = FlatStyle.Flat,
            BackColor = Color.FromArgb(55, 55, 65),
            ForeColor = Color.White,
            Enabled = false,
            Font = new Font("Segoe UI Semibold", 10f)
        };
        _btnStop.FlatAppearance.BorderSize = 0;
        _btnStop.Click += OnStopClicked;

        _lblStatus = new Label
        {
            Text = "Status: Stopped",
            ForeColor = Color.LightSkyBlue,
            AutoSize = true,
            Location = new Point(20, 352)
        };

        _txtStats = new TextBox
        {
            Multiline = true,
            ReadOnly = true,
            Location = new Point(20, 380),
            Size = new Size(475, 160),
            BackColor = Color.FromArgb(16, 16, 20),
            ForeColor = Color.FromArgb(180, 240, 190),
            BorderStyle = BorderStyle.FixedSingle,
            Font = new Font("Consolas", 9.5f),
            Text = "Press 'Start SQM' to begin shaping traffic."
        };

        Controls.AddRange(new Control[]
        {
            lblTitle, lblSub,
            lblDown, _numDown, lblUp, _numUp,
            lblMode, _rbFqCodel, _rbCake,
            lblOh, _numOverhead, lblTarget, _numTarget, lblInt, _numInterval,
            _btnStart, _btnStop, _lblStatus, _txtStats
        });

        _statsTimer = new System.Windows.Forms.Timer { Interval = 1000 };
        _statsTimer.Tick += (_, _) => RefreshStats();
    }

    private void OnStartClicked(object? sender, EventArgs e)
    {
        var cfg = new SqmConfig
        {
            DownloadKbps = (int)_numDown.Value,
            UploadKbps = (int)_numUp.Value,
            OverheadBytes = (int)_numOverhead.Value,
            TargetMs = (int)_numTarget.Value,
            IntervalMs = (int)_numInterval.Value,
            Mode = _rbFqCodel.Checked ? ShaperMode.FqCodel : ShaperMode.CakeStyle
        };

        SaveConfig(cfg);

        string res = _engine.Start(cfg);
        if (res != "OK")
        {
            _lblStatus.Text = $"Error: {res}";
            _lblStatus.ForeColor = Color.Salmon;
            MessageBox.Show(res, "Windows SQM Error", MessageBoxButtons.OK, MessageBoxIcon.Error);
            return;
        }

        SetControlsEnabled(false);
        _lblStatus.Text = $"Status: Active ({cfg.DownloadKbps}k down / {cfg.UploadKbps}k up)";
        _lblStatus.ForeColor = Color.LightGreen;
        _statsTimer.Start();
        RefreshStats();
    }

    private void OnStopClicked(object? sender, EventArgs e)
    {
        _statsTimer.Stop();
        _engine.Stop();
        SetControlsEnabled(true);
        _lblStatus.Text = "Status: Stopped";
        _lblStatus.ForeColor = Color.LightSkyBlue;
    }

    private void SetControlsEnabled(bool editable)
    {
        _numDown.Enabled = editable;
        _numUp.Enabled = editable;
        _numOverhead.Enabled = editable;
        _numTarget.Enabled = editable;
        _numInterval.Enabled = editable;
        _rbFqCodel.Enabled = editable;
        _rbCake.Enabled = editable;
        _btnStart.Enabled = editable;
        _btnStop.Enabled = !editable;
    }

    private void RefreshStats()
    {
        if (!_engine.IsRunning) return;
        var (d, u) = _engine.GetStats();
        var nl = Environment.NewLine;
        _txtStats.Text =
            $"DOWNLOAD (Inbound Shaper){nl}" +
            $"  Rate: {d.CurrentKbps} kbps | Active Flows: {d.ActiveFlows}{nl}" +
            $"  Pkts: {d.PacketsForwarded} | CoDel Drops: {d.CodelDrops} | Tail: {d.TailDrops}{nl}" +
            $"  Avg Queue Delay: {d.AvgSojournMs:F2} ms{nl}{nl}" +
            $"UPLOAD (Outbound Shaper){nl}" +
            $"  Rate: {u.CurrentKbps} kbps | Active Flows: {u.ActiveFlows}{nl}" +
            $"  Pkts: {u.PacketsForwarded} | CoDel Drops: {u.CodelDrops} | Tail: {u.TailDrops}{nl}" +
            $"  Avg Queue Delay: {u.AvgSojournMs:F2} ms";
    }

    protected override void OnFormClosing(FormClosingEventArgs e)
    {
        _statsTimer.Stop();
        _engine.Dispose();
        base.OnFormClosing(e);
    }

    private static Label MakeLabel(string text, int x, int y) => new()
    {
        Text = text,
        AutoSize = true,
        Location = new Point(x, y),
        ForeColor = Color.Gainsboro
    };

    private static NumericUpDown MakeNumeric(int x, int y, int width, int min, int max, int value) => new()
    {
        Location = new Point(x, y),
        Width = width,
        Minimum = min,
        Maximum = max,
        Value = Math.Clamp(value, min, max),
        BackColor = Color.FromArgb(36, 36, 44),
        ForeColor = Color.White
    };

    private static SqmConfig LoadConfig()
    {
        try
        {
            if (File.Exists(ConfigFile))
            {
                var json = File.ReadAllText(ConfigFile);
                return JsonSerializer.Deserialize<SqmConfig>(json) ?? new SqmConfig();
            }
        }
        catch { }
        return new SqmConfig();
    }

    private static void SaveConfig(SqmConfig cfg)
    {
        try
        {
            Directory.CreateDirectory(ConfigDir);
            File.WriteAllText(ConfigFile, JsonSerializer.Serialize(cfg, new JsonSerializerOptions { WriteIndented = true }));
        }
        catch { }
    }
}
