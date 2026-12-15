using System;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Text;
using System.IO;
using System.Text.Json;
using System.Windows.Forms;

namespace WindowsSQM;

internal sealed class MainForm : Form
{
    private static readonly Color BgWindow = Color.FromArgb(15, 23, 42);
    private static readonly Color BgCard = Color.FromArgb(30, 41, 59);
    private static readonly Color BgInput = Color.FromArgb(15, 23, 42);
    private static readonly Color TextPrimary = Color.FromArgb(248, 250, 252);
    private static readonly Color TextMuted = Color.FromArgb(148, 163, 184);
    private static readonly Color AccentGreen = Color.FromArgb(16, 185, 129);
    private static readonly Color AccentBlue = Color.FromArgb(56, 189, 248);
    private static readonly Color AccentAmber = Color.FromArgb(251, 191, 36);
    private static readonly Color AccentRed = Color.FromArgb(244, 63, 94);

    private readonly SqmEngine _engine = new();
    private readonly System.Windows.Forms.Timer _uiTimer;
    private readonly NotifyIcon _trayIcon;
    private readonly string _settingsPath;

    private readonly Label _statusBadge;
    private readonly Button _toggleBtn;

    private readonly Label _lblDlSpeed;
    private readonly Label _lblDlSub;
    private readonly Label _lblUlSpeed;
    private readonly Label _lblUlSub;
    private readonly Label _lblLatency;
    private readonly Label _lblLatencySub;
    private readonly Label _lblCongestion;
    private readonly Label _lblCongestionSub;

    private readonly TelemetryGraphPanel _graph;

    private readonly NumericUpDown _numDlMbps;
    private readonly NumericUpDown _numUlMbps;
    private readonly NumericUpDown _numTargetMs;
    private readonly ComboBox _cmbOverhead;
    private readonly CheckBox _chkEcn;
    private readonly CheckBox _chkBypassLan;
    private readonly CheckBox _chkMinToTray;
    private readonly Button _btnApplyLive;
    private readonly Label _lblFooter;

    private double _peakDlMbps;
    private double _peakUlMbps;
    private bool _reallyExiting;

    public MainForm()
    {
        _settingsPath = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
            "WindowsSQM",
            "settings.json");

        Text = "WindowsSQM — FQ-CoDel + ACK Priority Shaper";
        ClientSize = new Size(860, 620);
        MinimumSize = new Size(860, 620);
        MaximumSize = new Size(860, 620);
        FormBorderStyle = FormBorderStyle.FixedSingle;
        MaximizeBox = false;
        StartPosition = FormStartPosition.CenterScreen;
        BackColor = BgWindow;
        ForeColor = TextPrimary;
        Font = new Font("Segoe UI", 9.5f, FontStyle.Regular);
        DoubleBuffered = true;

        var lblTitle = new Label
        {
            Text = "WindowsSQM",
            Font = new Font("Segoe UI Semibold", 17f, FontStyle.Bold),
            ForeColor = TextPrimary,
            Location = new Point(22, 16),
            AutoSize = true
        };
        var lblSubtitle = new Label
        {
            Text = "Zero-Lag FQ-CoDel + ACK/Control Priority Bufferbloat Control",
            Font = new Font("Segoe UI", 9f),
            ForeColor = TextMuted,
            Location = new Point(24, 48),
            AutoSize = true
        };

        _statusBadge = new Label
        {
            Text = "●  STOPPED",
            Font = new Font("Segoe UI Semibold", 9.5f, FontStyle.Bold),
            ForeColor = TextMuted,
            BackColor = BgCard,
            TextAlign = ContentAlignment.MiddleCenter,
            Size = new Size(118, 34),
            Location = new Point(566, 22)
        };

        _toggleBtn = CreateStyledButton("Start SQM", AccentGreen, new Point(696, 20), new Size(142, 38));
        _toggleBtn.Font = new Font("Segoe UI Semibold", 10f, FontStyle.Bold);
        _toggleBtn.Click += (_, _) => ToggleSqm();

        Controls.AddRange(new Control[] { lblTitle, lblSubtitle, _statusBadge, _toggleBtn });

        int cardY = 82;
        int cardW = 194;
        int cardH = 88;
        int gap = 14;

        (_lblDlSpeed, _lblDlSub) = AddMetricCard("DOWNLOAD", "0.0 Mbps", "Peak: 0.0 | Q: 0", AccentGreen, 22, cardY, cardW, cardH);
        (_lblUlSpeed, _lblUlSub) = AddMetricCard("UPLOAD", "0.0 Mbps", "Peak: 0.0 | Q: 0", AccentBlue, 22 + (cardW + gap), cardY, cardW, cardH);
        (_lblLatency, _lblLatencySub) = AddMetricCard("QUEUE SOJOURN", "0.0 ms", "DL 0.0 ms | UL 0.0 ms", AccentAmber, 22 + (cardW + gap) * 2, cardY, cardW, cardH);
        (_lblCongestion, _lblCongestionSub) = AddMetricCard("CONGESTION", "0 drops", "ECN: 0 | Flows: 0", AccentRed, 22 + (cardW + gap) * 3, cardY, cardW, cardH);

        var graphCard = new DarkCardPanel
        {
            Location = new Point(22, 184),
            Size = new Size(816, 178),
            BackColor = BgCard
        };
        _graph = new TelemetryGraphPanel
        {
            Location = new Point(12, 10),
            Size = new Size(792, 158)
        };
        graphCard.Controls.Add(_graph);
        Controls.Add(graphCard);

        var cfgCard = new DarkCardPanel
        {
            Location = new Point(22, 376),
            Size = new Size(816, 200),
            BackColor = BgCard
        };
        Controls.Add(cfgCard);

        var lblCfgHeader = new Label
        {
            Text = "SHAPER CONFIGURATION  (For A+ grade: set Download to ~85–90% and Upload to ~90–95% of real line speed)",
            Font = new Font("Segoe UI Semibold", 8.5f, FontStyle.Bold),
            ForeColor = TextMuted,
            Location = new Point(16, 14),
            AutoSize = true
        };
        cfgCard.Controls.Add(lblCfgHeader);

        _numDlMbps = CreateNumericField(cfgCard, "Download Limit (Mbps)", 115m, 0.5m, 10000m, 1, 16, 42, 172);
        _numUlMbps = CreateNumericField(cfgCard, "Upload Limit (Mbps)", 158m, 0.5m, 10000m, 1, 204, 42, 172);
        _numTargetMs = CreateNumericField(cfgCard, "CoDel Target (ms)", 3.0m, 1.0m, 30.0m, 1, 392, 42, 150);

        var lblOh = new Label
        {
            Text = "Link Overhead",
            Font = new Font("Segoe UI", 8.5f),
            ForeColor = TextMuted,
            Location = new Point(558, 42),
            AutoSize = true
        };
        _cmbOverhead = new ComboBox
        {
            Location = new Point(558, 62),
            Size = new Size(240, 28),
            DropDownStyle = ComboBoxStyle.DropDownList,
            BackColor = BgInput,
            ForeColor = TextPrimary,
            FlatStyle = FlatStyle.Flat
        };
        _cmbOverhead.Items.AddRange(new object[]
        {
            "18 B — Fiber / Ethernet",
            "26 B — PPPoE / VDSL",
            "38 B — DOCSIS Cable",
            "44 B — ATM / ADSL / VPN"
        });
        _cmbOverhead.SelectedIndex = 0;
        cfgCard.Controls.AddRange(new Control[] { lblOh, _cmbOverhead });

        _chkEcn = CreateCheckBox("ECN Marking (RFC 3168)", true, new Point(18, 108));
        _chkBypassLan = CreateCheckBox("Bypass Local LAN Traffic", true, new Point(220, 108));
        _chkMinToTray = CreateCheckBox("Minimize to System Tray", true, new Point(428, 108));
        cfgCard.Controls.AddRange(new Control[] { _chkEcn, _chkBypassLan, _chkMinToTray });

        var lblPresets = new Label
        {
            Text = "Presets:",
            Font = new Font("Segoe UI Semibold", 9f),
            ForeColor = TextMuted,
            Location = new Point(18, 152),
            AutoSize = true
        };
        var btnGaming = CreateStyledButton("A+ Gaming (3ms)", Color.FromArgb(51, 65, 85), new Point(78, 144), new Size(134, 34));
        btnGaming.Click += (_, _) => ApplyPreset(3.0m, true);

        var btnBalanced = CreateStyledButton("Balanced (5ms)", Color.FromArgb(51, 65, 85), new Point(220, 144), new Size(126, 34));
        btnBalanced.Click += (_, _) => ApplyPreset(5.0m, true);

        var btnAutoCalc = CreateStyledButton("A+ Calc (85%/92%)", Color.FromArgb(51, 65, 85), new Point(354, 144), new Size(146, 34));
        btnAutoCalc.Click += (_, _) => ShowAPlusCalculator();

        _btnApplyLive = CreateStyledButton("Apply Live", AccentBlue, new Point(658, 144), new Size(140, 34));
        _btnApplyLive.ForeColor = Color.FromArgb(15, 23, 42);
        _btnApplyLive.Font = new Font("Segoe UI Semibold", 9.5f, FontStyle.Bold);
        _btnApplyLive.Click += (_, _) => ApplyLiveSettings();

        cfgCard.Controls.AddRange(new Control[] { lblPresets, btnGaming, btnBalanced, btnAutoCalc, _btnApplyLive });

        _lblFooter = new Label
        {
            Location = new Point(24, 588),
            Size = new Size(812, 22),
            Font = new Font("Segoe UI", 8.5f),
            ForeColor = TextMuted
        };
        Controls.Add(_lblFooter);

        var trayMenu = new ContextMenuStrip();
        trayMenu.Items.Add("Show Window", null, (_, _) => RestoreFromTray());
        trayMenu.Items.Add("Start / Stop SQM", null, (_, _) => ToggleSqm());
        trayMenu.Items.Add(new ToolStripSeparator());
        trayMenu.Items.Add("Exit", null, (_, _) => { _reallyExiting = true; Close(); });

        _trayIcon = new NotifyIcon
        {
            Icon = SystemIcons.Shield,
            Text = "WindowsSQM (Stopped)",
            ContextMenuStrip = trayMenu,
            Visible = true
        };
        _trayIcon.DoubleClick += (_, _) => RestoreFromTray();

        _uiTimer = new System.Windows.Forms.Timer { Interval = 250 };
        _uiTimer.Tick += (_, _) => RefreshTelemetry();
        _uiTimer.Start();

        LoadSettings();
        UpdateStartupDiagnostics();
    }

    private void ShowAPlusCalculator()
    {
        using var dlg = new Form
        {
            Text = "A+ Speed Calculator",
            ClientSize = new Size(340, 195),
            FormBorderStyle = FormBorderStyle.FixedDialog,
            StartPosition = FormStartPosition.CenterParent,
            MaximizeBox = false,
            MinimizeBox = false,
            BackColor = BgWindow,
            ForeColor = TextPrimary,
            Font = new Font("Segoe UI", 9.5f)
        };

        var lblInfo = new Label
        {
            Text = "Enter your unshaped Waveform speed test results:",
            Location = new Point(16, 14),
            AutoSize = true,
            ForeColor = TextMuted
        };
        var numRawDl = CreateNumericField(dlg, "Unshaped Download (Mbps)", 135m, 1m, 10000m, 1, 16, 46, 145);
        var numRawUl = CreateNumericField(dlg, "Unshaped Upload (Mbps)", 175m, 1m, 10000m, 1, 176, 46, 145);

        var btnOk = CreateStyledButton("Set A+ Limits", AccentGreen, new Point(16, 142), new Size(305, 36));
        btnOk.Font = new Font("Segoe UI Semibold", 9.5f, FontStyle.Bold);
        btnOk.Click += (_, _) =>
        {
            _numDlMbps.Value = Math.Round(numRawDl.Value * 0.85m, 1);
            _numUlMbps.Value = Math.Round(numRawUl.Value * 0.92m, 1);
            _numTargetMs.Value = 3.0m;
            _chkEcn.Checked = true;
            _chkBypassLan.Checked = true;
            dlg.DialogResult = DialogResult.OK;
            dlg.Close();
        };

        dlg.Controls.AddRange(new Control[] { lblInfo, btnOk });
        if (dlg.ShowDialog(this) == DialogResult.OK)
        {
            ApplyLiveSettings();
        }
    }

    private (Label primary, Label secondary) AddMetricCard(
        string title, string value, string sub, Color accent, int x, int y, int w, int h)
    {
        var card = new DarkCardPanel { Location = new Point(x, y), Size = new Size(w, h), BackColor = BgCard };
        var bar = new Panel { Location = new Point(0, 0), Size = new Size(w, 3), BackColor = accent };
        var lblT = new Label
        {
            Text = title,
            Font = new Font("Segoe UI Semibold", 8f, FontStyle.Bold),
            ForeColor = TextMuted,
            Location = new Point(14, 12),
            AutoSize = true
        };
        var lblV = new Label
        {
            Text = value,
            Font = new Font("Segoe UI Semibold", 16f, FontStyle.Bold),
            ForeColor = TextPrimary,
            Location = new Point(12, 30),
            Size = new Size(w - 20, 30)
        };
        var lblS = new Label
        {
            Text = sub,
            Font = new Font("Segoe UI", 8f),
            ForeColor = TextMuted,
            Location = new Point(14, 63),
            Size = new Size(w - 20, 18)
        };
        card.Controls.AddRange(new Control[] { bar, lblT, lblV, lblS });
        Controls.Add(card);
        return (lblV, lblS);
    }

    private NumericUpDown CreateNumericField(
        Control parent, string label, decimal def, decimal min, decimal max, int decimals, int x, int y, int width)
    {
        var lbl = new Label
        {
            Text = label,
            Font = new Font("Segoe UI", 8.5f),
            ForeColor = TextMuted,
            Location = new Point(x, y),
            AutoSize = true
        };
        var num = new NumericUpDown
        {
            Location = new Point(x, y + 20),
            Size = new Size(width, 28),
            Minimum = min,
            Maximum = max,
            DecimalPlaces = decimals,
            Value = def,
            Increment = decimals > 0 ? 0.5m : 1m,
            BackColor = BgInput,
            ForeColor = TextPrimary,
            BorderStyle = BorderStyle.FixedSingle
        };
        parent.Controls.AddRange(new Control[] { lbl, num });
        return num;
    }

    private CheckBox CreateCheckBox(string text, bool isChecked, Point location) => new()
    {
        Text = text,
        Checked = isChecked,
        Location = location,
        AutoSize = true,
        ForeColor = TextPrimary,
        Font = new Font("Segoe UI", 9f)
    };

    private Button CreateStyledButton(string text, Color backColor, Point location, Size size)
    {
        var btn = new Button
        {
            Text = text,
            BackColor = backColor,
            ForeColor = TextPrimary,
            FlatStyle = FlatStyle.Flat,
            Location = location,
            Size = size,
            Cursor = Cursors.Hand
        };
        btn.FlatAppearance.BorderSize = 0;
        return btn;
    }

    private SqmConfig BuildConfig()
    {
        int overhead = _cmbOverhead.SelectedIndex switch
        {
            1 => 26,
            2 => 38,
            3 => 44,
            _ => 18
        };

        return new SqmConfig(
            DownloadMbps: (double)_numDlMbps.Value,
            UploadMbps: (double)_numUlMbps.Value,
            TargetMs: (double)_numTargetMs.Value,
            IntervalMs: 100.0,
            OverheadBytes: overhead,
            EcnEnabled: _chkEcn.Checked,
            BypassLanTraffic: _chkBypassLan.Checked);
    }

    private void ToggleSqm()
    {
        SaveSettings();

        if (_engine.IsRunning)
        {
            _engine.Stop();
            SetUiState(false, "SQM stopped. Traffic is flowing directly without shaping.");
        }
        else
        {
            _peakDlMbps = 0;
            _peakUlMbps = 0;
            if (_engine.Start(BuildConfig(), out string error))
            {
                SetUiState(true, $"Active — FQ-CoDel + ACK Priority shaping at {_numDlMbps.Value:F1} Mbps down / {_numUlMbps.Value:F1} Mbps up.");
            }
            else
            {
                SetUiState(false, error);
                MessageBox.Show(error, "Cannot Start WindowsSQM", MessageBoxButtons.OK, MessageBoxIcon.Warning);
            }
        }
    }

    private void ApplyPreset(decimal targetMs, bool ecn)
    {
        _numTargetMs.Value = targetMs;
        _chkEcn.Checked = ecn;
        ApplyLiveSettings();
    }

    private void ApplyLiveSettings()
    {
        SaveSettings();
        if (_engine.IsRunning)
        {
            _engine.UpdateLiveConfig(BuildConfig());
            _lblFooter.ForeColor = AccentGreen;
            _lblFooter.Text = $"Live settings updated — {_numDlMbps.Value:F1} Mbps down / {_numUlMbps.Value:F1} Mbps up (Target: {_numTargetMs.Value:F1} ms).";
        }
        else
        {
            _lblFooter.ForeColor = TextMuted;
            _lblFooter.Text = "Settings saved. Click Start SQM to begin shaping.";
        }
    }

    private void SetUiState(bool running, string footerMsg)
    {
        _statusBadge.Text = running ? "●  ACTIVE" : "●  STOPPED";
        _statusBadge.ForeColor = running ? AccentGreen : TextMuted;
        _toggleBtn.Text = running ? "Stop SQM" : "Start SQM";
        _toggleBtn.BackColor = running ? AccentRed : AccentGreen;
        _trayIcon.Text = running ? "WindowsSQM (Active)" : "WindowsSQM (Stopped)";
        _lblFooter.ForeColor = running ? AccentGreen : TextMuted;
        _lblFooter.Text = footerMsg;
    }

    private void RefreshTelemetry()
    {
        SqmTelemetry t = _engine.SampleTelemetry();

        if (t.DownloadMbps > _peakDlMbps) _peakDlMbps = t.DownloadMbps;
        if (t.UploadMbps > _peakUlMbps) _peakUlMbps = t.UploadMbps;

        _lblDlSpeed.Text = $"{t.DownloadMbps:F1} Mbps";
        _lblDlSub.Text = $"Peak: {_peakDlMbps:F1} | Q: {t.DownloadQueueDepth}";

        _lblUlSpeed.Text = $"{t.UploadMbps:F1} Mbps";
        _lblUlSub.Text = $"Peak: {_peakUlMbps:F1} | Q: {t.UploadQueueDepth}";

        double maxSojourn = Math.Max(t.DownloadSojournMs, t.UploadSojournMs);
        _lblLatency.Text = $"{maxSojourn:F1} ms";
        _lblLatencySub.Text = $"DL {t.DownloadSojournMs:F1} ms  |  UL {t.UploadSojournMs:F1} ms";

        _lblCongestion.Text = $"{t.TotalDropped:N0} drops";
        _lblCongestionSub.Text = $"ECN: {t.TotalEcnMarked:N0}  |  Flows: {t.ActiveFlows}";

        if (t.IsRunning)
        {
            _graph.PushSample(t.DownloadMbps, t.UploadMbps);
            _lblFooter.ForeColor = TextMuted;
            _lblFooter.Text = $"Driver: WinDivert 2.2 (x64)   |   LAN Bypassed: {t.LanBypassedPackets:N0} pkts   |   ACK Priority: ON";
        }
        else
        {
            _graph.PushSample(0, 0);
        }
    }

    private void UpdateStartupDiagnostics()
    {
        if (!SqmEngine.IsAdministrator())
        {
            _lblFooter.ForeColor = AccentAmber;
            _lblFooter.Text = "Warning: Run as Administrator to enable WinDivert packet shaping.";
        }
        else if (!SqmEngine.HasWinDivertFiles(out string missing))
        {
            _lblFooter.ForeColor = AccentRed;
            _lblFooter.Text = missing;
        }
        else
        {
            _lblFooter.ForeColor = TextMuted;
            _lblFooter.Text = "Ready — Set Download to ~85% and Upload to ~92% of your line speed, then click Start SQM.";
        }
    }

    private void RestoreFromTray()
    {
        Show();
        WindowState = FormWindowState.Normal;
        Activate();
    }

    protected override void OnResize(EventArgs e)
    {
        base.OnResize(e);
        if (WindowState == FormWindowState.Minimized && _chkMinToTray.Checked)
        {
            Hide();
        }
    }

    protected override void OnFormClosing(FormClosingEventArgs e)
    {
        if (!_reallyExiting && _chkMinToTray.Checked && _engine.IsRunning && e.CloseReason == CloseReason.UserClosing)
        {
            e.Cancel = true;
            Hide();
            return;
        }

        _uiTimer.Stop();
        _uiTimer.Dispose();
        SaveSettings();
        _engine.Dispose();
        _trayIcon.Visible = false;
        _trayIcon.Dispose();
        base.OnFormClosing(e);
    }

    private void SaveSettings()
    {
        try
        {
            string? dir = Path.GetDirectoryName(_settingsPath);
            if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);

            var data = new SavedSettings(
                _numDlMbps.Value,
                _numUlMbps.Value,
                _numTargetMs.Value,
                _cmbOverhead.SelectedIndex,
                _chkEcn.Checked,
                _chkBypassLan.Checked,
                _chkMinToTray.Checked);

            File.WriteAllText(_settingsPath, JsonSerializer.Serialize(data));
        }
        catch { }
    }

    private void LoadSettings()
    {
        try
        {
            if (!File.Exists(_settingsPath)) return;
            var data = JsonSerializer.Deserialize<SavedSettings>(File.ReadAllText(_settingsPath));
            if (data is null) return;

            _numDlMbps.Value = Math.Clamp(data.DownloadMbps, _numDlMbps.Minimum, _numDlMbps.Maximum);
            _numUlMbps.Value = Math.Clamp(data.UploadMbps, _numUlMbps.Minimum, _numUlMbps.Maximum);
            _numTargetMs.Value = Math.Clamp(data.TargetMs, _numTargetMs.Minimum, _numTargetMs.Maximum);
            if (data.OverheadIndex >= 0 && data.OverheadIndex < _cmbOverhead.Items.Count)
                _cmbOverhead.SelectedIndex = data.OverheadIndex;
            _chkEcn.Checked = data.EcnEnabled;
            _chkBypassLan.Checked = data.BypassLan;
            _chkMinToTray.Checked = data.MinimizeToTray;
        }
        catch { }
    }

    private sealed record SavedSettings(
        decimal DownloadMbps,
        decimal UploadMbps,
        decimal TargetMs,
        int OverheadIndex,
        bool EcnEnabled,
        bool BypassLan,
        bool MinimizeToTray);
}

internal sealed class DarkCardPanel : Panel
{
    private static readonly Pen BorderPen = new(Color.FromArgb(51, 65, 85), 1f);

    public DarkCardPanel()
    {
        SetStyle(ControlStyles.AllPaintingInWmPaint | ControlStyles.UserPaint | ControlStyles.OptimizedDoubleBuffer, true);
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        base.OnPaint(e);
        e.Graphics.DrawRectangle(BorderPen, 0, 0, Width - 1, Height - 1);
    }
}

internal sealed class TelemetryGraphPanel : Panel
{
    private const int Capacity = 120;
    private readonly double[] _dlHistory = new double[Capacity];
    private readonly double[] _ulHistory = new double[Capacity];
    private int _writeIndex;

    private readonly Pen _gridPen = new(Color.FromArgb(45, 58, 78), 1f);
    private readonly Pen _dlPen = new(Color.FromArgb(16, 185, 129), 2f);
    private readonly Pen _ulPen = new(Color.FromArgb(56, 189, 248), 2f);
    private readonly SolidBrush _dlDotBrush = new(Color.FromArgb(16, 185, 129));
    private readonly SolidBrush _ulDotBrush = new(Color.FromArgb(56, 189, 248));
    private readonly SolidBrush _dlFill = new(Color.FromArgb(35, 16, 185, 129));
    private readonly SolidBrush _ulFill = new(Color.FromArgb(30, 56, 189, 248));
    private readonly SolidBrush _labelBrush = new(Color.FromArgb(148, 163, 184));
    private readonly Font _legendFont = new("Segoe UI", 8f);

    public TelemetryGraphPanel()
    {
        BackColor = Color.FromArgb(19, 28, 46);
        SetStyle(ControlStyles.AllPaintingInWmPaint | ControlStyles.UserPaint | ControlStyles.OptimizedDoubleBuffer, true);
    }

    public void PushSample(double dlMbps, double ulMbps)
    {
        _dlHistory[_writeIndex] = dlMbps;
        _ulHistory[_writeIndex] = ulMbps;
        _writeIndex = (_writeIndex + 1) % Capacity;
        Invalidate();
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        Graphics g = e.Graphics;
        g.SmoothingMode = SmoothingMode.AntiAlias;
        g.TextRenderingHint = TextRenderingHint.ClearTypeGridFit;
        g.Clear(BackColor);

        int padLeft = 48;
        int padRight = 12;
        int padTop = 24;
        int padBottom = 10;
        int plotW = Math.Max(1, Width - padLeft - padRight);
        int plotH = Math.Max(1, Height - padTop - padBottom);

        double maxVal = 10.0;
        for (int i = 0; i < Capacity; i++)
        {
            if (_dlHistory[i] > maxVal) maxVal = _dlHistory[i];
            if (_ulHistory[i] > maxVal) maxVal = _ulHistory[i];
        }
        double scaleMax = Math.Ceiling(maxVal / 10.0) * 10.0;

        for (int i = 0; i <= 3; i++)
        {
            float y = padTop + (plotH * i / 3f);
            g.DrawLine(_gridPen, padLeft, y, Width - padRight, y);
            double labelVal = scaleMax * (3 - i) / 3.0;
            g.DrawString($"{labelVal:F0}M", _legendFont, _labelBrush, 6, y - 7);
        }

        g.FillRectangle(_dlDotBrush, padLeft, 6, 10, 10);
        g.DrawString("Download (Mbps)", _legendFont, _labelBrush, padLeft + 15, 4);
        g.FillRectangle(_ulDotBrush, padLeft + 128, 6, 10, 10);
        g.DrawString("Upload (Mbps)", _legendFont, _labelBrush, padLeft + 143, 4);
        g.DrawString("30s Rolling Window", _legendFont, _labelBrush, Width - 118, 4);

        DrawSeries(g, _dlHistory, _dlPen, _dlFill, scaleMax, padLeft, padTop, plotW, plotH);
        DrawSeries(g, _ulHistory, _ulPen, _ulFill, scaleMax, padLeft, padTop, plotW, plotH);
    }

    private void DrawSeries(
        Graphics g, double[] data, Pen linePen, Brush fillBrush, double scaleMax,
        int padLeft, int padTop, int plotW, int plotH)
    {
        var pts = new PointF[Capacity];
        float stepX = plotW / (float)(Capacity - 1);
        float baseY = padTop + plotH;

        for (int i = 0; i < Capacity; i++)
        {
            int idx = (_writeIndex + i) % Capacity;
            double v = Math.Clamp(data[idx] / scaleMax, 0.0, 1.0);
            pts[i] = new PointF(padLeft + i * stepX, baseY - (float)(v * plotH));
        }

        using var path = new GraphicsPath();
        path.AddLine(pts[0].X, baseY, pts[0].X, pts[0].Y);
        path.AddLines(pts);
        path.AddLine(pts[^1].X, pts[^1].Y, pts[^1].X, baseY);
        path.CloseFigure();

        g.FillPath(fillBrush, path);
        g.DrawLines(linePen, pts);
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            _gridPen.Dispose();
            _dlPen.Dispose();
            _ulPen.Dispose();
            _dlDotBrush.Dispose();
            _ulDotBrush.Dispose();
            _dlFill.Dispose();
            _ulFill.Dispose();
            _labelBrush.Dispose();
            _legendFont.Dispose();
        }
        base.Dispose(disposing);
    }
}
