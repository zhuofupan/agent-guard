using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using System.Web.Script.Serialization;
using System.Windows.Forms;
using Timer = System.Windows.Forms.Timer;

[assembly: System.Reflection.AssemblyTitle("自助喝水&关机管家")]
[assembly: System.Reflection.AssemblyProduct("自助喝水&关机管家")]

public sealed class Rules {
    public string Start = "02:00", End = "10:00";
    public int Interval = 5, Idle = 15, Seconds = 60;
    public int BreakMinutes = 60, BreakDurationMinutes = 5, ItemsPerPage = 20;
    public bool Enabled = false, Simulate;
    public bool BreakEnabled = true, BreakShake, BreakVoice;
    public bool BadgeEnabled = true;

    public static string NormalizeTime(string input) {
        DateTime parsed;
        return DateTime.TryParseExact((input ?? "").Trim(), new[] { "H:mm", "HH:mm" },
            CultureInfo.InvariantCulture, DateTimeStyles.None, out parsed) ? parsed.ToString("HH:mm", CultureInfo.InvariantCulture) : null;
    }

    public bool Valid() {
        TimeSpan start, end;
        return TimeSpan.TryParseExact(Start, @"hh\:mm", CultureInfo.InvariantCulture, out start)
            && TimeSpan.TryParseExact(End, @"hh\:mm", CultureInfo.InvariantCulture, out end)
            && start != end && Interval >= 1 && Interval <= 180 && Idle >= 1 && Idle <= 180
            && Seconds >= 5 && Seconds <= 3600 && BreakMinutes >= 1 && BreakMinutes <= 1440
            && BreakDurationMinutes >= 1 && BreakDurationMinutes <= 120
            && new[] { 10, 20, 30, 50, 100 }.Contains(ItemsPerPage);
    }

    public DateTime? Window(DateTime now) {
        var start = TimeSpan.Parse(Start, CultureInfo.InvariantCulture);
        var end = TimeSpan.Parse(End, CultureInfo.InvariantCulture);
        var time = now.TimeOfDay;
        if (start < end) return time >= start && time < end ? now.Date + start : (DateTime?)null;
        if (time >= start) return now.Date + start;
        return time < end ? now.Date.AddDays(-1) + start : (DateTime?)null;
    }

    public string Gate(Snapshot state, DateTime now) {
        var window = Window(now);
        if (!window.HasValue) return "不在检查时段";
        if (!String.IsNullOrEmpty(state.uncertain)) return state.uncertain;
        if (state.rows.Any(row => row.busy) || state.jobs > 0 || state.magpie > 0) return "仍有 Agent 或后台任务在运行";
        if (state.rows.Any(row => row.unknown && row.key.StartsWith("codex:", StringComparison.Ordinal))) return "有 Codex 会话缺少结束回执，暂不关机";
        if (now < window.Value.AddMinutes(Idle)) return "尚在时段开始后的空闲观察期";
        if (state.last <= 0) return "未观测到 Agent 活动，不自动关机";
        var last = DateTimeOffset.FromUnixTimeMilliseconds(state.last).LocalDateTime;
        if (last < window.Value.AddHours(-6)) return "本检查时段附近没有 Agent 活动";
        if (now < last.AddMinutes(Idle)) return "尚未达到设定的空闲时间";
        return null;
    }
}

public sealed class SessionRow {
    public string key;
    public string title;
    public long last;
    public bool busy;
    public bool unknown;
    public bool hidden;
    public long completed, completionVersion, completionNotBefore;
    public bool completedAfterBusy;
}

public sealed class Snapshot {
    public long last;
    public SessionRow[] rows;
    public int jobs, magpie;
    public bool magpieAvailable;
    public string uncertain;
}

public sealed class MagpieConfig {
    public bool enabled = true;
    public string host = "127.0.0.1";
    public int port = 3425;
}

public sealed class DirectoryMap {
    public string codex = "~/.codex";
    public string claudeCode = "~/.claude";
    public string claudeDesktop = "%LOCALAPPDATA%";
    public string deepseekHarness = "~/.dsh";
    public string[] workBuddy = { "~/.workbuddy", "~/.workbuddy-ai" };
    public string t3 = "~/.t3";
    public string antigravity = "~/.gemini/antigravity";
}

public sealed class DetectConfig {
    public string nodePath = "";
    public string zstdPath = "";
    public string eventsLogPath = "";
    public int idleMinutes = 15;
    public int staleBusyHours = 6;
    public int codexBusyLookbackHours = 2;
    public bool useTranscriptFallback = true;
    public MagpieConfig magpie = new MagpieConfig();
    public DirectoryMap directories = new DirectoryMap();

    public static DetectConfig Normalize(DetectConfig cfg) {
        if (cfg == null) cfg = new DetectConfig();
        if (cfg.magpie == null) cfg.magpie = new MagpieConfig();
        if (cfg.directories == null) cfg.directories = new DirectoryMap();
        if (cfg.directories.workBuddy == null) cfg.directories.workBuddy = new[] { "~/.workbuddy", "~/.workbuddy-ai" };
        if (cfg.idleMinutes <= 0) cfg.idleMinutes = 15;
        if (cfg.staleBusyHours <= 0) cfg.staleBusyHours = 6;
        if (cfg.codexBusyLookbackHours <= 0) cfg.codexBusyLookbackHours = 2;
        if (String.IsNullOrWhiteSpace(cfg.magpie.host)) cfg.magpie.host = "127.0.0.1";
        if (cfg.magpie.port <= 0) cfg.magpie.port = 3425;
        return cfg;
    }
}

sealed class Guard : Form {
    const string AppName = "自助喝水&关机管家";
    static readonly Color Ink = Color.FromArgb(45, 39, 73), Muted = Color.FromArgb(89, 83, 112),
        Wash = Color.FromArgb(232, 240, 247), Blue = Color.FromArgb(97, 66, 167), Green = Color.FromArgb(0, 115, 89),
        Amber = Color.FromArgb(132, 80, 19), AlertRed = Color.FromArgb(171, 28, 46), CheckBlue = Color.FromArgb(33, 86, 151);
    static readonly string BaseDir = AppDomain.CurrentDomain.BaseDirectory;
    static readonly string Settings = Path.Combine(BaseDir, "settings.json");
    static readonly string DetectConfigFile = Path.Combine(BaseDir, "config.json");
    static readonly string BreakSchedule = Path.Combine(BaseDir, "water-reminder.state");
    static readonly JavaScriptSerializer Json = new JavaScriptSerializer();
    static readonly Stopwatch Clock = Stopwatch.StartNew();
    readonly TextBox start = new TextBox(), end = new TextBox();
    readonly NumericUpDown interval = Number(1, 180), idle = Number(1, 180), seconds = Number(5, 3600);
    readonly NumericUpDown breakMinutes = Number(1, 1440), breakDuration = Number(1, 120);
    readonly ComboBox pageSize = new ComboBox { DropDownStyle = ComboBoxStyle.DropDownList, AccessibleName = "每页条目" };
    readonly CheckBox enabled = new CheckBox { Text = "关机监测", AutoSize = true },
        breakEnabled = new CheckBox { Text = "喝水监测", AutoSize = true },
        breakShake = new CheckBox { Text = "提醒震动", AutoSize = true },
        breakVoice = new CheckBox { Text = "提示音", AutoSize = true },
        badgeEnabled = new CheckBox { Text = "左下角浮窗", AutoSize = true };
    readonly Label summary = new Label(), detail = new Label(), shutdownStatus = new Label(), waterStatus = new Label();
    readonly ListView sessions = new ListView();
    readonly ComboBox sourceFilter = new ComboBox { DropDownStyle = ComboBoxStyle.DropDownList, AccessibleName = "会话来源" };
    static readonly string[] SourceKeys = { "", "codex", "desktop", "claude", "dsh", "workbuddy", "t3", "antigravity" };
    static readonly string[] SourceNames = { "所有来源", "Codex", "Claude Desktop", "Claude Code", "DeepSeek Harness", "WorkBuddy", "T3 Code", "Antigravity" };
    static readonly Color[] SourceAccents = { Blue, Color.FromArgb(53, 63, 183), Color.FromArgb(163, 66, 43),
        Color.FromArgb(155, 76, 43), Color.FromArgb(63, 79, 98), Color.FromArgb(0, 115, 92),
        Color.FromArgb(39, 43, 52), Color.FromArgb(26, 115, 232) };
    static readonly Image[] SourceIcons = SourceKeys.Select(key => {
        if (key.Length == 0) return null;
        using (var stream = typeof(Guard).Assembly.GetManifestResourceStream("agent-" + key + ".png"))
        using (var image = Image.FromStream(stream))
            return (Image)new Bitmap(image);
    }).ToArray();
    readonly ImageList sourceListIcons = new ImageList { ColorDepth = ColorDepth.Depth32Bit, ImageSize = new Size(18, 18) };
    SessionRow[] displayedRows;
    int PageSize { get { return (int)pageSize.SelectedItem; } }
    int sessionPage;
    readonly Label pageNumber = new Label();
    Button previousPage, nextPage;
    readonly Timer timer = new Timer { Interval = 250 };
    readonly NotifyIcon tray = new NotifyIcon();
    WaterBadge waterBadge;
    readonly string capture;
    readonly bool docsOnly;
    Rules rules = new Rules();
    Form popup, breakPopup, shutdownPreview;
    const int ReminderMargin = 12, ReminderGap = 8, CompletionCycles = 5;
    readonly List<BreakReminder> completionPopups = new List<BreakReminder>();
    readonly Queue<SessionRow> completionQueue = new Queue<SessionRow>();
    readonly Dictionary<string, SessionRow> observedSessions = new Dictionary<string, SessionRow>();
    readonly long completionStart = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
    bool breakIsPreview;
    TimeSpan BreakInterval { get { return TimeSpan.FromMinutes(rules.BreakMinutes); } }
    DateTimeOffset nextBreak;
    static readonly Guid SessionDisplayStatus = new Guid("2b84c20e-ad23-4ddf-93db-05ffbd7efca5");
    IntPtr displayNotification;
    bool displayOff;
    uint lastInputAtDisplayOff;

    [StructLayout(LayoutKind.Sequential)]
    struct LastInputInfo {
        public uint Size, Tick;
    }

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    static extern bool GetLastInputInfo(ref LastInputInfo info);

    [DllImport("user32.dll")]
    static extern IntPtr RegisterPowerSettingNotification(IntPtr recipient, ref Guid setting, uint flags);

    [DllImport("user32.dll")]
    static extern bool UnregisterPowerSettingNotification(IntPtr registration);
    Snapshot latestSnapshot;
    Label counter;
    static readonly TimeSpan ShutdownCheckInterval = TimeSpan.FromMinutes(1);
    TimeSpan nextCheck, nextRefresh, deadline, manualRecheckAt;
    TimeSpan? previewDeadline;
    long baseline;
    int revision;
    bool scanning, quitting;

    [STAThread]
    static void Main(string[] args) {
        if (args.Length == 1 && args[0] == "--verify") { Verify(); return; }
        Application.EnableVisualStyles();
        Application.SetCompatibleTextRenderingDefault(false);
        var capture = args.Length == 2 && (args[0] == "--capture" || args[0] == "--docs-shots") ? args[1] : null;
        var docsOnly = args.Length == 2 && args[0] == "--docs-shots";
        bool first;
        using (var mutex = new Mutex(true, capture == null ? @"Local\AgentShutdownGuard-20261121" : @"Local\AgentShutdownGuard-VisualTest", out first)) {
            if (!first) { MessageBox.Show("软件已在运行，请从系统托盘打开。", AppName); return; }
            using (var app = new Guard(capture, docsOnly)) Application.Run(app);
        }
    }

    Guard(string capturePath, bool captureDocsOnly = false) {
        capture = capturePath;
        docsOnly = captureDocsOnly;
        Text = AppName;
        Icon = Icon.ExtractAssociatedIcon(Application.ExecutablePath);
        Font = new Font("Microsoft YaHei UI", 11);
        ForeColor = Ink;
        BackColor = Wash;
        StartPosition = FormStartPosition.CenterScreen;
        AutoScaleMode = AutoScaleMode.Dpi;
        ClientSize = new Size(1000, 670);
        MinimumSize = new Size(936, 505);

        var page = new TableLayoutPanel { Dock = DockStyle.Fill, Padding = new Padding(23, 17, 23, 4), RowCount = 5, ColumnCount = 1 };
        foreach (var height in new[] { 108, 159, 72 }) page.RowStyles.Add(new RowStyle(SizeType.Absolute, height));
        page.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
        page.RowStyles.Add(new RowStyle(SizeType.Absolute, 44));
        Controls.Add(page);

        var heading = new Panel { Dock = DockStyle.Fill, Margin = new Padding(0, 0, 0, 10) };
        heading.Paint += (sender, args) => {
            var bounds = heading.ClientRectangle;
            if (bounds.Width <= 0 || bounds.Height <= 0) return;
            using (var gradient = new LinearGradientBrush(bounds, Color.FromArgb(236, 226, 255), Color.FromArgb(216, 247, 233), 0f))
                args.Graphics.FillRectangle(gradient, bounds);
            args.Graphics.SmoothingMode = SmoothingMode.AntiAlias;
            float mascot = bounds.Height * 0.69f;
            using (var halo = new SolidBrush(Color.FromArgb(222, Color.White)))
                args.Graphics.FillEllipse(halo, bounds.Width - mascot - 26, (bounds.Height - mascot) / 2, mascot, mascot);
            var saved = args.Graphics.Save();
            args.Graphics.TranslateTransform(bounds.Width - mascot - 26, (bounds.Height - mascot) / 2);
            args.Graphics.ScaleTransform(mascot / 86f, mascot / 86f);
            BreakReminder.DrawCup(args.Graphics);
            args.Graphics.Restore(saved);
        };
        heading.Controls.Add(At("休息提醒  /  AI 任务监控", 18, 12, 11, Blue, true));
        var brand = At(AppName, 16, 37, 25, Ink, true);
        brand.UseMnemonic = false;
        heading.Controls.Add(brand);
        foreach (Control label in heading.Controls) label.BackColor = Color.Transparent;
        page.Controls.Add(heading, 0, 0);

        var settings = new Panel { Dock = DockStyle.Fill, BackColor = Color.White, Margin = new Padding(0, 0, 0, 10) };
        settings.Controls.Add(At("设置 · 关机与休息", 15, 10, 13, Ink, true));
        AddField(settings, "开始 H:mm", start, 16, 82);
        AddField(settings, "结束 H:mm", end, 110, 82);
        AddField(settings, "复检延时（分）", interval, 213, 115);
        AddField(settings, "会话空闲监测（分）", idle, 344, 115);
        AddField(settings, "关机倒计时（秒）", seconds, 475, 108);
        AddField(settings, "喝水间隔时间（分）", breakMinutes, 598, 115);
        AddField(settings, "喝水休息时长（分）", breakDuration, 729, 115);
        enabled.Location = new Point(16, 110);
        breakEnabled.Location = new Point(113, 110);
        badgeEnabled.Location = new Point(210, 110);
        breakShake.Location = new Point(320, 110);
        breakVoice.Location = new Point(412, 110);
        settings.Controls.AddRange(new Control[] { enabled, breakEnabled, badgeEnabled, breakShake, breakVoice });
        var rest = PutButton(settings, "预览提醒", 484, 102, 112, false, PreviewBreak);
        rest.BackColor = Color.FromArgb(232, 249, 239); rest.ForeColor = Green;
        rest.FlatAppearance.BorderColor = Color.FromArgb(185, 225, 205);
        var warn = PutButton(settings, "预览关机", 610, 102, 112, false, PreviewShutdown);
        warn.BackColor = Color.FromArgb(255, 238, 242); warn.ForeColor = Color.FromArgb(150, 36, 63);
        warn.FlatAppearance.BorderColor = Color.FromArgb(238, 201, 211);
        var save = PutButton(settings, "保存设置", 737, 102, 112, true, Save);
        settings.Resize += (sender, args) => AlignRight(settings, 24, 14, rest, warn, save);
        page.Controls.Add(settings, 0, 1);

        var status = new Panel { Dock = DockStyle.Fill, BackColor = Color.FromArgb(238, 249, 244), Margin = new Padding(0, 0, 0, 9) };
        SetLabel(status, summary, 15, 8, 13, Ink, true);
        SetLabel(status, detail, 16, 35, 10, Muted, false);
        detail.AutoSize = false;
        detail.AutoEllipsis = true;
        var sourceLabel = At("会话来源", 483, 23, 10, Muted, false);
        status.Controls.Add(sourceLabel);
        sourceFilter.Items.AddRange(SourceNames);
        sourceFilter.DrawMode = DrawMode.OwnerDrawFixed;
        sourceFilter.ItemHeight = Font.Height + 4;
        sourceFilter.DrawItem += (sender, args) => {
            if (args.Index < 0) return;
            args.DrawBackground();
            const int iconSize = 17, iconSlot = 23;
            var bounds = args.Bounds;
            var icon = SourceIcons[args.Index];
            if (icon != null) args.Graphics.DrawImage(icon, bounds.Left + 4, bounds.Top + (bounds.Height - iconSize) / 2, iconSize, iconSize);
            bounds.X += iconSlot;
            bounds.Width -= iconSlot;
            TextRenderer.DrawText(args.Graphics, SourceNames[args.Index], args.Font, bounds, args.ForeColor,
                TextFormatFlags.Left | TextFormatFlags.VerticalCenter | TextFormatFlags.SingleLine |
                TextFormatFlags.NoPadding | TextFormatFlags.EndEllipsis);
            args.DrawFocusRectangle();
        };
        sourceFilter.SetBounds(554, 19, 180, 29);
        sourceFilter.DropDownWidth = 184;
        sourceFilter.SelectedIndex = 0;
        sourceFilter.SelectedIndexChanged += (sender, args) => { sessionPage = 0; if (displayedRows != null) RenderSessions(); };
        status.Controls.Add(sourceFilter);
        var dirConfig = PutButton(status, "", 280, 6, 28, false, OpenDirectoryConfig);
        dirConfig.Height = 26;
        dirConfig.Image = CreateFolderEmoji(20);
        dirConfig.ImageAlign = ContentAlignment.MiddleCenter;
        dirConfig.BackColor = Color.Transparent;
        dirConfig.FlatAppearance.BorderSize = 0;
        dirConfig.FlatAppearance.MouseOverBackColor = Color.FromArgb(222, 240, 232);
        dirConfig.FlatAppearance.MouseDownBackColor = Color.FromArgb(206, 231, 220);
        dirConfig.AccessibleName = "目录配置";
        var dirTip = new ToolTip();
        dirTip.SetToolTip(dirConfig, "软件目录配置（config.json）");
        Action placeDirConfig = () => {
            dirConfig.Left = summary.Right + 6;
            dirConfig.Top = summary.Top + (summary.Height - dirConfig.Height) / 2;
        };
        summary.SizeChanged += (sender, args) => placeDirConfig();
        var refresh = PutButton(status, "刷新会话", 737, 14, 112, false, () => nextRefresh = TimeSpan.Zero);
        status.Resize += (sender, args) => {
            AlignRight(status, 24, 14, sourceLabel, sourceFilter, refresh);
            detail.Size = new Size(Math.Max(0, sourceLabel.Left - detail.Left - 12), detail.Font.Height + 2);
            placeDirConfig();
        };
        page.Controls.Add(status, 0, 2);

        sessions.Dock = DockStyle.Fill;
        sessions.Margin = Padding.Empty;
        sessions.View = View.Details;
        sessions.FullRowSelect = true;
        sessions.ShowItemToolTips = true;
        sessions.BorderStyle = BorderStyle.FixedSingle;
        foreach (var icon in SourceIcons.Skip(1)) sourceListIcons.Images.Add(icon);
        sessions.SmallImageList = sourceListIcons;
        sessions.Columns.Add("来源", 172);
        sessions.Columns.Add("序号", 46).DisplayIndex = 0;
        sessions.Columns.Add("状态", 86);
        sessions.Columns.Add("会话名称", 384);
        sessions.Columns.Add("最后活动（本地）", 166);
        sessions.Resize += (sender, args) => {
            var fixedWidth = sessions.Columns.Cast<ColumnHeader>().Where(column => column.Index != 3).Sum(column => column.Width);
            sessions.Columns[3].Width = Math.Max(140, sessions.ClientSize.Width - fixedWidth - SystemInformation.VerticalScrollBarWidth - 2);
        };
        page.Controls.Add(sessions, 0, 3);
        var navigation = new Panel { Dock = DockStyle.Fill, Margin = Padding.Empty };
        var statusLine = new FlowLayoutPanel { Location = new Point(0, 4), Height = 34, WrapContents = false };
        foreach (var label in new[] { waterStatus, shutdownStatus }) {
            label.AutoSize = true;
            label.Margin = new Padding(0, 9, label == waterStatus ? 14 : 6, 0);
            label.Font = new Font(Font.FontFamily, 10, FontStyle.Bold);
            statusLine.Controls.Add(label);
        }
        navigation.Controls.Add(statusLine);
        var perPage = At("每页", 485, 13, 10, Muted, false);
        pageSize.SetBounds(510, 9, 64, 28);
        pageSize.Items.AddRange(new object[] { 10, 20, 30, 50, 100 });
        pageSize.SelectedIndexChanged += (sender, args) => { sessionPage = 0; if (displayedRows != null) RenderSessions(); };
        navigation.Controls.Add(perPage);
        navigation.Controls.Add(pageSize);
        previousPage = PutButton(navigation, "上一页", 615, 4, 72, false, () => { sessionPage--; RenderSessions(); });
        nextPage = PutButton(navigation, "下一页", 797, 4, 72, false, () => { sessionPage++; RenderSessions(); });
        previousPage.Enabled = nextPage.Enabled = false;
        pageNumber.SetBounds(699, 4, 86, 34);
        pageNumber.TextAlign = ContentAlignment.MiddleCenter;
        navigation.Controls.Add(pageNumber);
        navigation.Resize += (sender, args) => {
            AlignRight(navigation, 4, 12, perPage, pageSize, previousPage, pageNumber, nextPage);
            statusLine.Width = Math.Max(0, perPage.Left - 12);
        };
        page.Controls.Add(navigation, 0, 4);

        try {
            if (capture == null && File.Exists(Settings)) {
                var saved = Json.Deserialize<Rules>(File.ReadAllText(Settings));
                if (saved == null || !saved.Valid()) throw new InvalidDataException("设置内容无效");
                rules = saved;
            }
        } catch (Exception error) {
            MessageBox.Show("未能读取设置，定时检查未启用。\n" + error.Message, Text);
        }
        start.Text = rules.Start; end.Text = rules.End;
        interval.Value = rules.Interval; idle.Value = rules.Idle; seconds.Value = rules.Seconds;
        if (rules.Simulate) { rules.Enabled = false; rules.Simulate = false; }
        enabled.Checked = rules.Enabled;
        breakEnabled.Checked = rules.BreakEnabled; breakShake.Checked = rules.BreakShake; breakVoice.Checked = rules.BreakVoice;
        badgeEnabled.Checked = rules.BadgeEnabled;
        badgeEnabled.CheckedChanged += (sender, args) => ToggleBadge();
        breakMinutes.Value = rules.BreakMinutes;
        breakDuration.Value = rules.BreakDurationMinutes;
        pageSize.SelectedItem = rules.ItemsPerPage;
        nextBreak = DateTimeOffset.UtcNow + BreakInterval;
        if (capture == null && rules.BreakEnabled) {
            RestoreBreakSchedule();
            SaveBreakSchedule();
        }
        nextCheck = Clock.Elapsed + ShutdownCheckInterval;
        summary.Text = "正在读取会话状态…";
        detail.Text = "只读检测 · 不显示聊天正文";

        var menu = new ContextMenuStrip();
        menu.Items.Add("打开主窗口", null, (sender, args) => Restore());
        menu.Items.Add("退出界面（继续监测）", null, (sender, args) => Hide());
        menu.Items.Add("退出并停止监测", null, (sender, args) => ExitMonitoring());
        tray.Icon = Icon; tray.Text = Text; tray.ContextMenuStrip = menu;
        tray.DoubleClick += (sender, args) => Restore();
        tray.Visible = capture == null;
        FormClosing += (sender, args) => {
            if (!quitting && args.CloseReason == CloseReason.UserClosing) { args.Cancel = true; Hide(); }
            else {
                quitting = true;
                timer.Stop();
                if (waterBadge != null) waterBadge.Dispose();
                if (popup != null) popup.Close();
                if (breakPopup != null) breakPopup.Close();
                foreach (var completion in completionPopups.ToArray()) completion.Close();
                if (shutdownPreview != null) shutdownPreview.Close();
                sourceListIcons.Dispose();
                tray.Dispose();
            }
        };
        Resize += (sender, args) => { if (WindowState == FormWindowState.Minimized) Hide(); };
        timer.Tick += Tick;
        Shown += (sender, args) => { if (capture == null) timer.Start(); else if (docsOnly) CaptureDocsShots(); else CapturePreview(); };
    }

    protected override void OnHandleCreated(EventArgs args) {
        base.OnHandleCreated(args);
        if (capture != null) return;
        var setting = SessionDisplayStatus;
        displayNotification = RegisterPowerSettingNotification(Handle, ref setting, 0);
    }

    protected override void OnHandleDestroyed(EventArgs args) {
        if (displayNotification != IntPtr.Zero) {
            UnregisterPowerSettingNotification(displayNotification);
            displayNotification = IntPtr.Zero;
        }
        base.OnHandleDestroyed(args);
    }

    protected override void WndProc(ref Message message) {
        const int PowerBroadcast = 0x0218, PowerSettingChange = 0x8013, ResumeByUser = 0x0007;
        if (message.Msg == PowerBroadcast) {
            var reason = message.WParam.ToInt64();
            if (reason == ResumeByUser) SetDisplayOff(false);
            if (reason == PowerSettingChange && message.LParam != IntPtr.Zero &&
                (Guid)Marshal.PtrToStructure(message.LParam, typeof(Guid)) == SessionDisplayStatus && Marshal.ReadInt32(message.LParam, 16) == 4) {
                var state = Marshal.ReadInt32(message.LParam, 20);
                if (state == 0 || state == 1) SetDisplayOff(state == 0);
            }
        }
        base.WndProc(ref message);
    }

    void SetDisplayOff(bool off) {
        if (displayOff == off) return;
        displayOff = off;
        if (!off) return;
        lastInputAtDisplayOff = unchecked((uint)Environment.TickCount);
        if (waterBadge != null) waterBadge.Hide();
        if (breakPopup != null) breakPopup.Close();
    }

    void CheckDisplayInput() {
        var info = new LastInputInfo { Size = (uint)Marshal.SizeOf(typeof(LastInputInfo)) };
        if (GetLastInputInfo(ref info)) RecordDisplayInput(info.Tick);
    }

    bool RecordDisplayInput(uint input) {
        if (!displayOff || unchecked((int)(input - lastInputAtDisplayOff)) <= 0) return false;
        SetDisplayOff(false);
        return true;
    }

    static NumericUpDown Number(int min, int max) { return new NumericUpDown { Minimum = min, Maximum = max, ThousandsSeparator = false }; }
    static Label At(string text, int x, int y, int size, Color color, bool strong) {
        return new Label { Text = text, Location = new Point(x, y), AutoSize = true, ForeColor = color,
            Font = new Font("Microsoft YaHei UI", size, strong ? FontStyle.Bold : FontStyle.Regular) };
    }
    static void SetLabel(Control parent, Label label, int x, int y, int size, Color color, bool strong) {
        label.Location = new Point(x, y); label.AutoSize = true; label.ForeColor = color;
        label.Font = new Font("Microsoft YaHei UI", size, strong ? FontStyle.Bold : FontStyle.Regular);
        parent.Controls.Add(label);
    }
    static void AddField(Control parent, string title, Control input, int x, int width) {
        parent.Controls.Add(At(title, x, 41, 10, Muted, false));
        input.SetBounds(x, 64, width, 29); parent.Controls.Add(input);
    }
    static Bitmap CreateFolderEmoji(int size) {
        var bmp = new Bitmap(size, size);
        using (var g = Graphics.FromImage(bmp)) {
            g.SmoothingMode = SmoothingMode.AntiAlias;
            g.PixelOffsetMode = PixelOffsetMode.HighQuality;
            g.ScaleTransform(size / 24f, size / 24f);
            using (var back = new GraphicsPath()) {
                back.AddArc(2f, 4f, 4f, 4f, 180, 90);
                back.AddLine(4f, 4f, 9.2f, 4f);
                back.AddLine(11.2f, 6.5f, 20f, 6.5f);
                back.AddArc(18f, 6.5f, 4f, 4f, 270, 90);
                back.AddLine(22f, 10f, 22f, 18f);
                back.AddArc(18f, 16f, 4f, 4f, 0, 90);
                back.AddLine(20f, 20f, 4f, 20f);
                back.AddArc(2f, 16f, 4f, 4f, 90, 90);
                back.CloseFigure();
                using (var b = new SolidBrush(Color.FromArgb(226, 163, 27))) g.FillPath(b, back);
            }
            using (var front = new GraphicsPath()) {
                front.AddArc(2f, 8f, 4f, 4f, 180, 90);
                front.AddLine(4f, 8f, 20f, 8f);
                front.AddArc(18f, 8f, 4f, 4f, 270, 90);
                front.AddLine(22f, 10f, 22f, 18f);
                front.AddArc(18f, 16f, 4f, 4f, 0, 90);
                front.AddLine(20f, 20f, 4f, 20f);
                front.AddArc(2f, 16f, 4f, 4f, 90, 90);
                front.CloseFigure();
                using (var grad = new LinearGradientBrush(new RectangleF(2f, 8f, 20f, 12f),
                    Color.FromArgb(255, 217, 94), Color.FromArgb(245, 182, 41), 90f))
                    g.FillPath(grad, front);
                using (var pen = new Pen(Color.FromArgb(198, 134, 16), 0.9f))
                    g.DrawPath(pen, front);
            }
        }
        return bmp;
    }

    static Button PutButton(Control parent, string title, int x, int y, int width, bool primary, Action click) {
        var button = new Button { Text = title, FlatStyle = FlatStyle.Flat, Cursor = Cursors.Hand,
            ForeColor = primary ? Color.White : Blue, BackColor = primary ? Blue : Color.White };
        button.FlatAppearance.BorderColor = primary ? Blue : Color.FromArgb(217, 204, 239);
        button.SetBounds(x, y, width, 34); button.Click += (sender, args) => click();
        parent.Controls.Add(button);
        return button;
    }
    void Restore() { nextRefresh = TimeSpan.Zero; Show(); WindowState = FormWindowState.Normal; Activate(); }
    void ExitMonitoring() { quitting = true; Close(); }

    static void AlignRight(Control parent, int margin, int gap, params Control[] controls) {
        var right = parent.ClientSize.Width - margin;
        foreach (var control in controls.Reverse()) {
            control.Left = right - control.Width;
            right = control.Left - gap;
        }
    }

    void Save() {
        var next = new Rules { Start = Rules.NormalizeTime(start.Text), End = Rules.NormalizeTime(end.Text), Interval = (int)interval.Value,
            Idle = (int)idle.Value, Seconds = (int)seconds.Value, Enabled = enabled.Checked,
            BreakEnabled = breakEnabled.Checked, BreakShake = breakShake.Checked, BreakVoice = breakVoice.Checked,
            BadgeEnabled = rules.BadgeEnabled,
            BreakMinutes = (int)breakMinutes.Value, BreakDurationMinutes = (int)breakDuration.Value, ItemsPerPage = PageSize };
        if (!next.Valid()) { MessageBox.Show(this, "起止时间必须不同，请使用 24 小时制，例如 1:00 或 01:00。", Text); return; }
        try {
            WriteSettings(next);
            if (popup != null) popup.Close();
            start.Text = next.Start; end.Text = next.End;
            var breakScheduleChanged = next.BreakEnabled != rules.BreakEnabled || next.BreakMinutes != rules.BreakMinutes;
            rules = next;
            if (breakScheduleChanged) {
                if (!rules.BreakEnabled) {
                    if (breakPopup != null) breakPopup.Close();
                } else if (breakPopup == null || breakIsPreview) {
                    nextBreak = DateTimeOffset.UtcNow + BreakInterval;
                }
                SaveBreakSchedule();
            }
            latestSnapshot = null; revision++; nextCheck = nextRefresh = TimeSpan.Zero;
            detail.Text = "设置已保存 · 正在刷新状态";
        } catch (Exception error) { MessageBox.Show("保存失败：" + error.Message, Text); }
    }

    string SettingsPath { get { return capture == null ? Settings : Path.Combine(capture, "settings.json"); } }

    void WriteSettings(Rules value) {
        var target = SettingsPath;
        var pending = target + ".tmp";
        File.WriteAllText(pending, Json.Serialize(value));
        if (File.Exists(target)) File.Replace(pending, target, null); else File.Move(pending, target);
    }

    void ToggleBadge() {
        var previous = rules.BadgeEnabled;
        if (badgeEnabled.Checked == previous) return;
        rules.BadgeEnabled = badgeEnabled.Checked;
        try {
            WriteSettings(rules);
        } catch (Exception error) {
            rules.BadgeEnabled = previous;
            badgeEnabled.Checked = previous;
            MessageBox.Show("浮窗设置保存失败：" + error.Message, Text);
            return;
        }
        UpdateStatus(Clock.Elapsed, DateTimeOffset.UtcNow);
    }

    static DetectConfig ReadDetectConfig() {
        try {
            if (File.Exists(DetectConfigFile))
                return DetectConfig.Normalize(Json.Deserialize<DetectConfig>(File.ReadAllText(DetectConfigFile)));
        } catch (Exception error) {
            Trace.TraceWarning(error.Message);
        }
        return new DetectConfig();
    }

    static string PrettyJson(string compact) {
        var sb = new System.Text.StringBuilder();
        var indent = 0;
        var inString = false;
        var escaped = false;
        foreach (var ch in compact) {
            if (escaped) { sb.Append(ch); escaped = false; continue; }
            if (ch == '\\' && inString) { sb.Append(ch); escaped = true; continue; }
            if (ch == '"') { inString = !inString; sb.Append(ch); continue; }
            if (inString) { sb.Append(ch); continue; }
            if (ch == '{' || ch == '[') {
                sb.Append(ch).AppendLine().Append(' ', ++indent * 2);
            } else if (ch == '}' || ch == ']') {
                sb.AppendLine().Append(' ', --indent * 2).Append(ch);
            } else if (ch == ',') {
                sb.Append(ch).AppendLine().Append(' ', indent * 2);
            } else if (ch == ':') {
                sb.Append(": ");
            } else if (!Char.IsWhiteSpace(ch)) {
                sb.Append(ch);
            }
        }
        return sb.AppendLine().ToString();
    }

    static void WriteDetectConfig(DetectConfig value) {
        var pending = DetectConfigFile + ".tmp";
        File.WriteAllText(pending, PrettyJson(Json.Serialize(DetectConfig.Normalize(value))), new System.Text.UTF8Encoding(false));
        if (File.Exists(DetectConfigFile)) File.Replace(pending, DetectConfigFile, null);
        else File.Move(pending, DetectConfigFile);
    }

    void OpenDirectoryConfig() {
        var cfg = ReadDetectConfig();
        using (var dialog = new Form {
            Text = "软件目录与监测配置（config.json）",
            StartPosition = FormStartPosition.CenterParent,
            FormBorderStyle = FormBorderStyle.FixedDialog,
            MaximizeBox = false,
            MinimizeBox = false,
            ClientSize = new Size(720, 500),
            BackColor = Color.White,
            Font = Font,
            Icon = Icon,
            AutoScaleMode = AutoScaleMode.Dpi,
        }) {
            dialog.Controls.Add(At("指定各 AI 客户端数据目录（支持 ~、%USERPROFILE%、%LOCALAPPDATA%），软件会自动定位会话记录：", 18, 14, 10, Muted, false));
            var fields = new[] {
                new { Label = "T3 Code 目录", Value = cfg.directories.t3 ?? "", IsFile = false, Multi = false },
                new { Label = "Antigravity 目录", Value = cfg.directories.antigravity ?? "", IsFile = false, Multi = false },
                new { Label = "Codex 目录", Value = cfg.directories.codex ?? "", IsFile = false, Multi = false },
                new { Label = "Claude Code 目录", Value = cfg.directories.claudeCode ?? "", IsFile = false, Multi = false },
                new { Label = "Claude Desktop 目录", Value = cfg.directories.claudeDesktop ?? "", IsFile = false, Multi = false },
                new { Label = "DeepSeek Harness 目录", Value = cfg.directories.deepseekHarness ?? "", IsFile = false, Multi = false },
                new { Label = "WorkBuddy 目录（分号分隔）", Value = String.Join(";", cfg.directories.workBuddy ?? new string[0]), IsFile = false, Multi = true },
                new { Label = "Node.js 路径（可选）", Value = cfg.nodePath ?? "", IsFile = true, Multi = false },
                new { Label = "zstd 路径（可选）", Value = cfg.zstdPath ?? "", IsFile = true, Multi = false },
                new { Label = "Hook 日志路径（可选）", Value = cfg.eventsLogPath ?? "", IsFile = true, Multi = false },
            };
            var boxes = new TextBox[fields.Length];
            var y = 46;
            for (var i = 0; i < fields.Length; i++) {
                var f = fields[i];
                dialog.Controls.Add(At(f.Label, 18, y + 4, 10, Ink, false));
                var box = new TextBox { Text = f.Value };
                box.SetBounds(210, y, 405, 27);
                dialog.Controls.Add(box);
                boxes[i] = box;
                var idx = i;
                var browse = PutButton(dialog, "浏览…", 625, y - 2, 76, false, () => {
                    if (fields[idx].IsFile) {
                        using (var picker = new OpenFileDialog { Title = "选择 " + fields[idx].Label }) {
                            if (picker.ShowDialog(dialog) == DialogResult.OK) boxes[idx].Text = picker.FileName.Replace('\\', '/');
                        }
                    } else {
                        using (var picker = new FolderBrowserDialog { Description = "选择 " + fields[idx].Label }) {
                            if (picker.ShowDialog(dialog) == DialogResult.OK) {
                                var chosen = picker.SelectedPath.Replace('\\', '/');
                                boxes[idx].Text = fields[idx].Multi && !String.IsNullOrWhiteSpace(boxes[idx].Text)
                                    ? boxes[idx].Text.TrimEnd(';') + ";" + chosen : chosen;
                            }
                        }
                    }
                });
                browse.Height = 29;
                y += 38;
            }
            var reset = PutButton(dialog, "恢复默认", 18, 446, 108, false, () => {
                var def = new DetectConfig();
                boxes[0].Text = def.directories.t3;
                boxes[1].Text = def.directories.antigravity;
                boxes[2].Text = def.directories.codex;
                boxes[3].Text = def.directories.claudeCode;
                boxes[4].Text = def.directories.claudeDesktop;
                boxes[5].Text = def.directories.deepseekHarness;
                boxes[6].Text = String.Join(";", def.directories.workBuddy);
                boxes[7].Text = "";
                boxes[8].Text = "";
                boxes[9].Text = "";
            });
            var cancel = PutButton(dialog, "取消", 476, 446, 100, false, () => dialog.Close());
            var ok = PutButton(dialog, "保存并刷新", 588, 446, 113, true, () => {
                cfg.directories.t3 = boxes[0].Text.Trim();
                cfg.directories.antigravity = boxes[1].Text.Trim();
                cfg.directories.codex = boxes[2].Text.Trim();
                cfg.directories.claudeCode = boxes[3].Text.Trim();
                cfg.directories.claudeDesktop = boxes[4].Text.Trim();
                cfg.directories.deepseekHarness = boxes[5].Text.Trim();
                cfg.directories.workBuddy = boxes[6].Text.Split(new[] { ';', ',' }, StringSplitOptions.RemoveEmptyEntries)
                    .Select(s => s.Trim()).Where(s => s.Length > 0).ToArray();
                cfg.nodePath = boxes[7].Text.Trim();
                cfg.zstdPath = boxes[8].Text.Trim();
                cfg.eventsLogPath = boxes[9].Text.Trim();
                try {
                    WriteDetectConfig(cfg);
                    dialog.DialogResult = DialogResult.OK;
                    dialog.Close();
                    nextRefresh = TimeSpan.Zero;
                    detail.Text = "目录配置已保存 · 正在刷新会话";
                } catch (Exception error) {
                    MessageBox.Show(dialog, "保存 config.json 失败：" + error.Message, AppName);
                }
            });
            dialog.AcceptButton = ok;
            dialog.CancelButton = cancel;
            dialog.ShowDialog(this);
        }
    }

    static Snapshot Scan() {
        var cfg = ReadDetectConfig();
        var node = !String.IsNullOrWhiteSpace(cfg.nodePath) && File.Exists(cfg.nodePath) ? cfg.nodePath : "node.exe";
        var info = new ProcessStartInfo(node, "\"" + Path.Combine(BaseDir, "detect.js") + "\"") {
            UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true,
            StandardOutputEncoding = System.Text.Encoding.UTF8, StandardErrorEncoding = System.Text.Encoding.UTF8,
        };
        using (var process = Process.Start(info)) {
            var output = process.StandardOutput.ReadToEndAsync();
            var errors = process.StandardError.ReadToEndAsync();
            if (!process.WaitForExit(15000)) { process.Kill(); throw new TimeoutException("活动检测超时"); }
            if (process.ExitCode != 0) {
                var message = errors.GetAwaiter().GetResult().Trim();
                if (String.IsNullOrEmpty(message)) message = "检测程序退出，错误码 " + process.ExitCode;
                throw new InvalidOperationException(message);
            }
            var result = Json.Deserialize<Snapshot>(output.GetAwaiter().GetResult());
            if (result == null || result.rows == null) throw new InvalidDataException("活动状态无效");
            return result;
        }
    }

    async void Tick(object sender, EventArgs args) {
        var now = Clock.Elapsed;
        var wallNow = DateTimeOffset.UtcNow;
        if (displayOff) CheckDisplayInput();
        CheckBreak(wallNow);
        ShowNextCompletion();
        var counting = popup != null;
        if (popup != null) {
            var left = Math.Max(0, (int)Math.Ceiling((deadline - now).TotalSeconds));
            counter.Text = left > 0 ? String.Format("{0:00}:{1:00}", left / 60, left % 60) : "正在复查";
            if (counting && !rules.Window(DateTime.Now).HasValue) { popup.Close(); detail.Text = "已离开检查时段 · 取消关机"; return; }
        }
        var localNow = wallNow.LocalDateTime;
        UpdateStatus(now, wallNow);
        var due = rules.Enabled && rules.Window(localNow).HasValue && popup == null && ShutdownCheckDue(now);
        var final = counting && now >= deadline;
        if (scanning || !NeedsScan(due, final, now)) return;
        if (due) manualRecheckAt = TimeSpan.Zero;
        scanning = true;
        var version = revision;
        var dialog = popup;
        var activeRules = rules;
        try {
            var state = await Task.Run(() => Scan());
            if (IsDisposed || quitting || version != revision || dialog != popup) return;
            latestSnapshot = state;
            ShowState(state);
            ObserveCompletions(state.rows);
            ShowNextCompletion();
            var reason = activeRules.Gate(state, DateTime.Now);
            if (counting) {
                if (reason != null || state.last > baseline) {
                    popup.Close(); detail.Text = "已取消：" + (state.last > baseline ? "检测到新的 Agent 活动" : reason);
                } else if (final) {
                    popup.Close();
                    Shutdown();
                }
            } else if (due) {
                nextCheck = Clock.Elapsed + ShutdownCheckInterval;
                if (reason == null) OpenCountdown(rules.Seconds, state.last);
                else detail.Text = reason + "  ·  " + DateTime.Now.ToString("HH:mm:ss");
            }
        } catch (Exception error) {
            if (IsDisposed || quitting || version != revision) return;
            latestSnapshot = null;
            if (counting && dialog == popup) popup.Close();
            if (due) nextCheck = Clock.Elapsed + ShutdownCheckInterval;
            sessions.Items.Clear();
            displayedRows = null;
            previousPage.Enabled = nextPage.Enabled = false;
            pageNumber.Text = "";
            summary.Text = "检测失败 · 本次不关机";
            var message = error.Message.Split('\n')[0].Trim();
            detail.Text = message.Substring(0, Math.Min(70, message.Length));
        } finally {
            scanning = false;
            nextRefresh = Clock.Elapsed.Add(TimeSpan.FromSeconds(popup != null ? 2 : 15));
        }
    }

    bool ShutdownCheckDue(TimeSpan now) {
        return now >= (manualRecheckAt != TimeSpan.Zero ? manualRecheckAt : nextCheck);
    }

    bool NeedsScan(bool due, bool final, TimeSpan now) {
        return due || final || now >= nextRefresh;
    }

    static string Remaining(TimeSpan span) {
        var seconds = Math.Max(0, (int)Math.Ceiling(span.TotalSeconds));
        return seconds >= 3600 ? String.Format("{0:00}:{1:00}:{2:00}", seconds / 3600, seconds / 60 % 60, seconds % 60)
            : String.Format("{0:00}:{1:00}", seconds / 60, seconds % 60);
    }

    string WaterStatusText(DateTimeOffset now) {
        return breakPopup != null ? "休息提醒中" : "距喝水 " + Remaining(nextBreak - now);
    }

    void UpdateWaterBadge(DateTimeOffset now, string shutdownText = null) {
        var waterText = rules.BreakEnabled ? WaterStatusText(now) : null;
        if (!rules.BadgeEnabled || displayOff || (waterText == null && shutdownText == null)) {
            if (waterBadge != null && waterBadge.Visible) waterBadge.Hide();
            return;
        }
        if (waterBadge == null) waterBadge = new WaterBadge(Font, () => badgeEnabled.Checked = false);
        waterBadge.RefreshBadge(waterText, shutdownText);
    }

    sealed class WaterBadge : Form {
        public const int HorizontalEdgeGap = 10, VerticalEdgeGap = 4;
        const int TextGap = 14, RightPadding = 29;
        const TextFormatFlags TextFlags = TextFormatFlags.VerticalCenter | TextFormatFlags.SingleLine | TextFormatFlags.NoPadding;
        string waterText, shutdownText;
        int waterWidth;
        Point? dragAnchor;
        bool moved, hovered, closePressed;
        readonly Action dismiss;
        public bool CloseVisible { get { return hovered; } }
        public Rectangle CloseBounds { get { return new Rectangle(Width - 25, 3, 18, 18); } }
        static readonly IntPtr TopmostWindow = new IntPtr(-1);

        [StructLayout(LayoutKind.Sequential)]
        struct NativeRect { public int Left, Top, Right, Bottom; }

        [DllImport("user32.dll", CharSet = CharSet.Unicode)]
        static extern IntPtr FindWindow(string className, string windowName);

        [DllImport("user32.dll")]
        static extern bool GetWindowRect(IntPtr window, out NativeRect bounds);

        [DllImport("user32.dll")]
        static extern bool SetWindowPos(IntPtr window, IntPtr after, int left, int top, int width, int height, uint flags);

        public WaterBadge(Font font, Action dismiss) {
            this.dismiss = dismiss;
            Text = "喝水提示浮层";
            Font = font;
            FormBorderStyle = FormBorderStyle.None;
            StartPosition = FormStartPosition.Manual;
            ShowInTaskbar = false;
            TopMost = true;
            BackColor = TransparencyKey = Color.Fuchsia;
            DoubleBuffered = true;
            Cursor = Cursors.SizeAll;
        }

        protected override bool ShowWithoutActivation { get { return true; } }

        protected override CreateParams CreateParams {
            get {
                const int ToolWindow = 0x80, NoActivate = 0x08000000;
                var options = base.CreateParams;
                options.ExStyle |= ToolWindow | NoActivate;
                return options;
            }
        }

        void UpdateHover(bool inside, Point position) {
            if (hovered != inside) {
                hovered = inside;
                Invalidate();
            }
            Cursor = hovered && CloseBounds.Contains(position) ? Cursors.Hand : Cursors.SizeAll;
        }

        protected override void OnMouseEnter(EventArgs args) {
            base.OnMouseEnter(args);
            UpdateHover(true, PointToClient(MousePosition));
        }

        protected override void OnMouseLeave(EventArgs args) {
            base.OnMouseLeave(args);
            UpdateHover(false, Point.Empty);
        }

        protected override void OnVisibleChanged(EventArgs args) {
            base.OnVisibleChanged(args);
            if (!Visible) UpdateHover(false, Point.Empty);
        }

        protected override void OnMouseDown(MouseEventArgs args) {
            base.OnMouseDown(args);
            if (args.Button != MouseButtons.Left) return;
            closePressed = hovered && CloseBounds.Contains(args.Location);
            if (!closePressed) dragAnchor = args.Location;
            Capture = true;
        }

        protected override void OnMouseMove(MouseEventArgs args) {
            base.OnMouseMove(args);
            UpdateHover(ClientRectangle.Contains(args.Location), args.Location);
            if (!dragAnchor.HasValue || !Capture) return;
            var pointer = PointToScreen(args.Location);
            var screen = Screen.FromPoint(pointer).Bounds;
            var position = KeepInsideScreen(new Point(pointer.X - dragAnchor.Value.X, pointer.Y - dragAnchor.Value.Y), screen);
            if (position == Location) return;
            moved = true;
            Location = position;
        }

        protected override void OnMouseUp(MouseEventArgs args) {
            base.OnMouseUp(args);
            if (args.Button != MouseButtons.Left) return;
            var close = closePressed && CloseBounds.Contains(args.Location);
            dragAnchor = null;
            closePressed = false;
            Capture = false;
            if (close) dismiss();
        }

        protected override void OnMouseCaptureChanged(EventArgs args) {
            base.OnMouseCaptureChanged(args);
            if (!Capture) {
                dragAnchor = null;
                closePressed = false;
            }
        }

        Point KeepInsideScreen(Point position, Rectangle screen) {
            return new Point(
                Math.Max(screen.Left + HorizontalEdgeGap, Math.Min(screen.Right - Width - HorizontalEdgeGap, position.X)),
                Math.Max(screen.Top + VerticalEdgeGap, Math.Min(screen.Bottom - Height - VerticalEdgeGap, position.Y)));
        }

        public void RefreshBadge(string water, string shutdown) {
            var taskbar = FindWindow("Shell_TrayWnd", null);
            NativeRect bar;
            if (taskbar == IntPtr.Zero || !GetWindowRect(taskbar, out bar)) {
                Hide();
                return;
            }
            var screen = Screen.FromHandle(taskbar).Bounds;
            var height = Math.Min(bar.Bottom, screen.Bottom) - Math.Max(bar.Top, screen.Top);
            if (height < 24 || bar.Right - bar.Left <= height) {
                Hide();
                return;
            }

            var badgeHeight = height - 2 * VerticalEdgeGap;
            if (waterText != water || shutdownText != shutdown || Height != badgeHeight || !Visible) {
                waterWidth = water == null ? 0 : TextRenderer.MeasureText(water, Font, Size.Empty, TextFlags).Width;
                var shutdownWidth = shutdown == null ? 0 : TextRenderer.MeasureText(shutdown, Font, Size.Empty, TextFlags).Width;
                var gap = water != null && shutdown != null ? TextGap : 0;
                Size = new Size(badgeHeight + waterWidth + gap + shutdownWidth + RightPadding, badgeHeight);
                waterText = water;
                shutdownText = shutdown;
                Invalidate();
            }
            var position = moved && Screen.AllScreens.Any(display => display.Bounds.IntersectsWith(Bounds))
                ? KeepInsideScreen(Location, Screen.FromRectangle(Bounds).Bounds)
                : KeepInsideScreen(new Point(Math.Max(bar.Left, screen.Left) + HorizontalEdgeGap,
                    Math.Max(bar.Top, screen.Top) + VerticalEdgeGap), screen);
            if (Location != position) Location = position;
            if (!Visible) Show();
            const uint NoSize = 0x0001, NoMove = 0x0002, NoActivate = 0x0010, NoOwnerZOrder = 0x0200;
            SetWindowPos(Handle, TopmostWindow, 0, 0, 0, 0, NoSize | NoMove | NoActivate | NoOwnerZOrder);
        }

        protected override void OnPaint(PaintEventArgs args) {
            base.OnPaint(args);
            var graphics = args.Graphics;
            var diameter = Height - 5;
            using (var shadow = new SolidBrush(Color.FromArgb(145, 169, 162)))
            using (var background = new SolidBrush(Color.FromArgb(239, 250, 245)))
            using (var border = new Pen(Color.FromArgb(117, 161, 149)))
            using (var capsule = new GraphicsPath()) {
                capsule.AddArc(1, 1, diameter, diameter, 90, 180);
                capsule.AddArc(Width - diameter - 3, 1, diameter, diameter, 270, 180);
                capsule.CloseFigure();
                graphics.TranslateTransform(1, 3);
                graphics.FillPath(shadow, capsule);
                graphics.TranslateTransform(-1, -3);
                graphics.FillPath(background, capsule);
                graphics.DrawPath(border, capsule);
            }
            var iconSize = Height - 8;
            var saved = graphics.Save();
            graphics.TranslateTransform(4, 4);
            graphics.ScaleTransform(iconSize / 86f, iconSize / 86f);
            BreakReminder.DrawCup(graphics);
            graphics.Restore(saved);
            var textLeft = iconSize + 8;
            if (waterText != null)
                TextRenderer.DrawText(graphics, waterText, Font, new Rectangle(textLeft, 0, waterWidth, Height), Green, TextFlags);
            if (shutdownText != null) {
                var shutdownLeft = textLeft + waterWidth + (waterText != null ? TextGap : 0);
                TextRenderer.DrawText(graphics, shutdownText, Font, new Rectangle(shutdownLeft, 0, Width - shutdownLeft - RightPadding, Height), AlertRed, TextFlags);
            }
            if (hovered) {
                var close = CloseBounds;
                graphics.SmoothingMode = SmoothingMode.AntiAlias;
                using (var fill = new SolidBrush(Color.FromArgb(255, 233, 237)))
                using (var outline = new Pen(Color.FromArgb(209, 127, 142)))
                using (var cross = new Pen(AlertRed, 1.6f)) {
                    graphics.FillEllipse(fill, close);
                    graphics.DrawEllipse(outline, close);
                    var x = close.Left + close.Width / 2;
                    var y = close.Top + close.Height / 2;
                    graphics.DrawLine(cross, x - 3, y - 3, x + 3, y + 3);
                    graphics.DrawLine(cross, x + 3, y - 3, x - 3, y + 3);
                }
            }
        }
    }

    void UpdateStatus(TimeSpan now, DateTimeOffset wallNow) {
        waterStatus.Visible = rules.BreakEnabled;
        waterStatus.ForeColor = Green;
        if (rules.BreakEnabled) waterStatus.Text = WaterStatusText(wallNow);
        Color shutdownColor;
        var shutdownText = ShutdownStatusText(now, wallNow.LocalDateTime, out shutdownColor);
        shutdownStatus.ForeColor = shutdownColor;
        shutdownStatus.Text = shutdownText ?? "";
        shutdownStatus.Visible = shutdownText != null;
        UpdateWaterBadge(wallNow, shutdownText);
    }

    string ShutdownStatusText(TimeSpan now, DateTime localNow, out Color color) {
        var countdownDeadline = popup != null ? deadline : previewDeadline;
        if (countdownDeadline.HasValue) {
            color = AlertRed;
            return now < countdownDeadline.Value ? "关机倒计时 " + Remaining(countdownDeadline.Value - now) : "关机前复查中";
        }

        color = CheckBlue;
        if (!rules.Enabled) return null;
        var window = rules.Window(localNow);
        if (!window.HasValue) return null;

        var state = latestSnapshot;
        color = Amber;
        if (state != null && state.rows.Any(row => row.busy)) return "会话进行中";
        if (state == null || !String.IsNullOrEmpty(state.uncertain) ||
            state.rows.Any(row => row.unknown && row.key.StartsWith("codex:", StringComparison.Ordinal))) return "关机待确认";
        if (state.jobs > 0 || state.magpie > 0) return "等待任务结束";
        if (state.last <= 0) return "等待 Agent 活动";
        var last = DateTimeOffset.FromUnixTimeMilliseconds(state.last).LocalDateTime;
        if (last < window.Value.AddHours(-6)) return "等待 Agent 活动";

        var idleFrom = last > window.Value ? last : window.Value;
        var idleWait = idleFrom.AddMinutes(rules.Idle) - localNow;
        var scanWait = (manualRecheckAt != TimeSpan.Zero ? manualRecheckAt : nextCheck) - now;
        var wait = idleWait > scanWait ? idleWait : scanWait;
        if (wait <= TimeSpan.Zero) return "关机条件复查中";
        if (!rules.Window(localNow + wait).HasValue) return "本时段内无法关机";
        color = CheckBlue;
        return "距关机 " + Remaining(wait);
    }

    void ShowState(Snapshot state) {
        detail.Text = state.uncertain ??
            String.Format("刷新 {0:HH:mm:ss}  ·  后台任务 {1}  ·  Magpie {2}", DateTime.Now, state.jobs,
                state.magpieAvailable ? state.magpie + " 项活动指标" : "未连接（辅助）");
        displayedRows = state.rows.Where(row => !row.hidden).ToArray();
        RenderSessions();
    }

    void ObserveCompletions(IEnumerable<SessionRow> rows) {
        foreach (var row in rows.Where(row => !row.hidden).OrderBy(row => row.completed > 0 ? row.completed : row.last)) {
            SessionRow previous;
            observedSessions.TryGetValue(row.key, out previous);
            var completed = row.completed >= completionStart && (previous == null || row.completed > previous.completed);
            var advanced = previous != null && row.completionVersion > previous.completionVersion;
            var stopped = previous != null && previous.busy && row.completedAfterBusy;
            var firstSeen = previous == null && row.completionNotBefore >= completionStart &&
                (row.completionVersion > 0 || row.completedAfterBusy);
            if (!row.busy && (completed || advanced || stopped || firstSeen)) completionQueue.Enqueue(row);
            observedSessions[row.key] = new SessionRow {
                busy = row.busy,
                completed = Math.Max(row.busy ? 0 : row.completed, previous == null ? 0 : previous.completed),
                completionVersion = Math.Max(row.busy ? 0 : row.completionVersion, previous == null ? 0 : previous.completionVersion)
            };
        }
    }

    void ShowNextCompletion() {
        if (displayOff || quitting) return;
        var area = Screen.PrimaryScreen.WorkingArea;
        while (completionQueue.Count > 0) {
            if (completionPopups.Count > 0) {
                var height = completionPopups[0].Height;
                // Reserve space for a water reminder that may arrive later.
                var required = 2 * ReminderMargin + (completionPopups.Count + 2) * height +
                    (completionPopups.Count + 1) * ReminderGap;
                if (required > area.Height) break;
            }
            var dialog = new BreakReminder(Font, rules.BreakShake, capture == null && rules.BreakVoice, 0, completionQueue.Dequeue());
            completionPopups.Add(dialog);
            dialog.Load += (sender, args) => LayoutReminders();
            dialog.FormClosed += (sender, args) => {
                completionPopups.Remove(dialog);
                LayoutReminders();
            };
            dialog.Show();
        }
    }

    void LayoutReminders() {
        var area = Screen.PrimaryScreen.WorkingArea;
        var bottom = area.Bottom - ReminderMargin;
        if (breakPopup != null) {
            breakPopup.Location = new Point(area.Right - ReminderMargin - breakPopup.Width, bottom - breakPopup.Height);
            bottom = breakPopup.Top - ReminderGap;
        }
        foreach (var completion in completionPopups) {
            completion.Location = new Point(area.Right - ReminderMargin - completion.Width, bottom - completion.Height);
            bottom = completion.Top - ReminderGap;
        }
    }

    static string CompletionVoice(int sourceIndex) {
        return "completion-" + (sourceIndex > 0 ? SourceKeys[sourceIndex] : "agent") + ".wav";
    }

    void RenderSessions() {
        var selected = sourceFilter.SelectedIndex;
        var rows = selected <= 0 ? displayedRows : displayedRows.Where(row => row.key.StartsWith(SourceKeys[selected] + ":", StringComparison.Ordinal)).ToArray();
        summary.Text = String.Format("{0} 个活跃会话   /   {1} 个可见会话", rows.Count(row => row.busy), rows.Length);
        var pages = Math.Max(1, (rows.Length + PageSize - 1) / PageSize);
        sessionPage = Math.Max(0, Math.Min(sessionPage, pages - 1));
        pageNumber.Text = String.Format("第 {0} / {1} 页", sessionPage + 1, pages);
        previousPage.Enabled = sessionPage > 0;
        nextPage.Enabled = sessionPage + 1 < pages;
        sessions.BeginUpdate();
        sessions.Items.Clear();
        var number = sessionPage * PageSize;
        foreach (var row in rows.Skip(number).Take(PageSize)) {
            var parts = row.key.Split(new[] { ':' }, 2);
            var index = Array.IndexOf(SourceKeys, parts[0]);
            var source = index > 0 ? SourceNames[index] : parts[0];
            var name = String.IsNullOrWhiteSpace(row.title) ? "未命名会话" : row.title;
            var stamp = DateTimeOffset.FromUnixTimeMilliseconds(row.last).LocalDateTime.ToString("MM-dd HH:mm:ss");
            var item = new ListViewItem(new[] { source, (++number).ToString(), row.busy ? "运行中" : row.unknown ? "待确认" : "空闲", name, stamp },
                Math.Max(-1, index - 1)) { ToolTipText = name };
            item.BackColor = sessions.Items.Count % 2 == 0 ? Color.White : Color.FromArgb(249, 246, 253);
            item.UseItemStyleForSubItems = false;
            item.SubItems[2].ForeColor = row.busy ? Green : Muted;
            sessions.Items.Add(item);
        }
        if (rows.Length == 0) sessions.Items.Add(new ListViewItem("暂无会话记录"));
        sessions.EndUpdate();
    }

    sealed class AlertRepeat : IDisposable {
        static readonly TimeSpan Gap = TimeSpan.FromSeconds(5);
        static AlertRepeat playing;
        readonly bool shake;
        readonly System.Media.SoundPlayer sound;
        readonly TimeSpan clipDuration;
        TimeSpan next;
        int cyclesLeft;
        TimeSpan? last;

        public AlertRepeat(bool shake, bool speak, string resource, int cycles = Int32.MaxValue) {
            this.shake = shake;
            cyclesLeft = cycles;
            if (!speak) return;
            var stream = typeof(Guard).Assembly.GetManifestResourceStream(resource);
            clipDuration = WaveDuration(stream);
            sound = new System.Media.SoundPlayer(stream);
            sound.Load();
        }

        public static TimeSpan WaveDuration(Stream stream) {
            using (var reader = new BinaryReader(stream, System.Text.Encoding.ASCII, true)) {
                stream.Position = 28;
                var rate = reader.ReadUInt32();
                stream.Position = 12;
                while (stream.Position + 8 <= stream.Length) {
                    var chunk = new string(reader.ReadChars(4));
                    var size = reader.ReadUInt32();
                    if (chunk == "data" && rate > 0) {
                        stream.Position = 0;
                        return TimeSpan.FromSeconds((double)size / rate);
                    }
                    stream.Position += size + (size & 1);
                }
                throw new InvalidDataException("提醒音频缺少 PCM 数据");
            }
        }

        public int Advance(TimeSpan now) {
            if (playing == this && last.HasValue && now >= last.Value + clipDuration) playing = null;
            if (cyclesLeft > 0 && now >= next && (shake || sound != null) && (sound == null || playing == null)) {
                if (sound != null) {
                    sound.Play();
                    playing = this;
                }
                last = now;
                cyclesLeft--;
                next = NextCycle(now, clipDuration);
            }
            var age = last.HasValue ? (now - last.Value).TotalMilliseconds : 500;
            return shake && age < 500 ? (int)Math.Round(5 * (1 - age / 500) * Math.Sin(age * Math.PI / 55)) : 0;
        }

        public static TimeSpan NextCycle(TimeSpan now, TimeSpan duration) {
            return now + duration + Gap;
        }

        public bool Finished(TimeSpan now) {
            return cyclesLeft == 0 && last.HasValue && now >= last.Value +
                TimeSpan.FromMilliseconds(Math.Max(500, clipDuration.TotalMilliseconds));
        }

        public void Dispose() {
            if (sound == null) return;
            if (playing == this) { sound.Stop(); playing = null; }
            sound.Stream.Dispose();
            sound.Dispose();
        }
    }

    sealed class BreakReminder : Form {
        public static readonly TimeSpan Fade = TimeSpan.FromMilliseconds(480);
        public readonly TimeSpan Duration;
        readonly Label countdown;
        readonly ToolTip titleTip;
        readonly bool completion;
        readonly bool repeatCompletion;
        readonly Image completionIcon;
        readonly Color completionBorder;
        PointF[] route;
        float[] distances;
        readonly Panel content = new Panel { Location = new Point(16, 12), Size = new Size(294, 100) };
        readonly Timer animation = new Timer { Interval = 25 };
        readonly Stopwatch elapsed = new Stopwatch();
        AlertRepeat alert;
        TimeSpan? completionEnd;
        Point contentOrigin;
        double progress;
        public double Progress { get { return progress; } }
        public int ContentOffset { get { return content.Left - contentOrigin.X; } }
        protected override bool ShowWithoutActivation { get { return true; } }

        public BreakReminder(Font font, bool shake, bool speak, int minutes, SessionRow session = null) {
            completion = session != null;
            var sourceIndex = completion ? Array.IndexOf(SourceKeys, session.key.Split(':')[0]) : 0;
            completionIcon = sourceIndex > 0 ? SourceIcons[sourceIndex] : null;
            var accent = SourceAccents[Math.Max(sourceIndex, 0)];
            completionBorder = Tint(accent, 0.40);
            Duration = completion ? TimeSpan.FromSeconds(25) : TimeSpan.FromMinutes(minutes);
            repeatCompletion = completion && (shake || speak);
            alert = new AlertRepeat(shake, speak, completion ? CompletionVoice(sourceIndex) : "break-voice.wav",
                completion ? CompletionCycles : Int32.MaxValue);
            Text = completion ? "会话已完成" : "休息提醒";
            Font = font;
            StartPosition = FormStartPosition.Manual;
            ClientSize = new Size(362, 124);
            BackColor = completion ? Tint(accent, 0.07) : Color.FromArgb(239, 251, 245);
            FormBorderStyle = FormBorderStyle.None;
            TopMost = true;
            ShowInTaskbar = false;
            AutoScaleMode = AutoScaleMode.Dpi;
            DoubleBuffered = true;

            var mascot = new Panel { Location = new Point(2, 6), Size = new Size(86, 86) };
            content.Controls.Add(mascot);
            if (completion) {
                mascot.SetBounds(4, 17, 64, 64);
                mascot.Paint += PaintCompletion;
                if (sourceIndex > 0)
                    content.Controls.Add(At(SourceNames[sourceIndex], 80, 6, 10, accent, true));
                var title = String.IsNullOrWhiteSpace(session.title) ? "未命名会话" : session.title;
                var label = At(title, 79, 30, 13, Ink, true);
                label.AutoSize = false;
                label.Size = new Size(203, 51);
                label.AutoEllipsis = true;
                label.UseMnemonic = false;
                content.Controls.Add(label);
                content.Controls.Add(At(Text, 80, 82, 9, Muted, false));
                titleTip = new ToolTip();
                titleTip.SetToolTip(label, title);
            } else {
                mascot.Paint += PaintCup;
                countdown = At("休息倒计时  ·  " + Remaining(Duration), 98, 5, 9, Green, true);
                content.Controls.Add(countdown);
                content.Controls.Add(At("喝杯水，起来走走", 96, 29, 15, Ink, true));
                content.Controls.Add(At("离开座位，活动 " + minutes + " 分钟。", 98, 70, 10, Muted, false));
            }
            Controls.Add(content);

            var close = new ReminderCloseButton {
                Text = "×", Cursor = Cursors.Hand, FlatStyle = FlatStyle.Flat,
                AccessibleName = completion ? "关闭会话完成提醒" : "关闭休息提醒",
                ForeColor = completion ? accent : Color.FromArgb(33, 91, 75),
                BackColor = completion ? Tint(accent, 0.16) : Color.FromArgb(222, 242, 231)
            };
            close.SetBounds(318, 11, 32, 30);
            close.Click += (sender, args) => Close();
            Controls.Add(close);
            CancelButton = close;
            animation.Tick += (sender, args) => Advance(elapsed.Elapsed);
            Shown += (sender, args) => {
                contentOrigin = content.Location;
                elapsed.Start();
                Advance(TimeSpan.Zero);
                animation.Start();
            };
        }

        protected override void Dispose(bool disposing) {
            if (disposing) {
                animation.Dispose();
                if (titleTip != null) titleTip.Dispose();
                if (alert != null) { alert.Dispose(); alert = null; }
            }
            base.Dispose(disposing);
        }

        public void Advance(TimeSpan age) {
            if (repeatCompletion && !completionEnd.HasValue) {
                content.Left = contentOrigin.X + alert.Advance(age);
                if (alert.Finished(age)) completionEnd = age;
                else return;
            }
            var end = completionEnd ?? Duration;
            var ms = age.TotalMilliseconds;
            progress = Math.Min(1, Math.Max(0, ms / Duration.TotalMilliseconds));
            if (countdown != null) countdown.Text = "休息倒计时  ·  " + Remaining(Duration - age);
            if (age >= end + Fade) { Close(); return; }
            if (age >= end) {
                if (alert != null) { alert.Dispose(); alert = null; }
                content.Left = contentOrigin.X;
                Opacity = 1 - (age - end).TotalMilliseconds / Fade.TotalMilliseconds;
            } else if (alert != null) {
                content.Left = contentOrigin.X + alert.Advance(age);
            }
            if (!completion) Invalidate();
        }

        protected override void OnPaint(PaintEventArgs args) {
            base.OnPaint(args);
            var graphics = args.Graphics;
            var scale = ClientSize.Width / 362f;
            graphics.ScaleTransform(scale, scale);
            if (completion) {
                graphics.SmoothingMode = SmoothingMode.AntiAlias;
                using (var border = RoundedOutline(2, 2, 360, ClientSize.Height / scale - 2, 30))
                using (var pen = new Pen(completionBorder, 2))
                    graphics.DrawPath(pen, border);
                return;
            }
            graphics.SmoothingMode = SmoothingMode.None;
            if (route == null) return;
            var length = distances[distances.Length - 1];
            var travelled = progress * length;
            using (var track = new SolidBrush(Color.FromArgb(211, 235, 223)))
            using (var trail = new SolidBrush(Color.FromArgb(179, 150, 219)))
            using (var body = new SolidBrush(Color.FromArgb(53, 164, 118)))
            using (var headBrush = new SolidBrush(Color.FromArgb(17, 112, 81))) {
                for (var step = 0; step < length; step += 7) {
                    var point = Point.Round(TrackPoint(step));
                    graphics.FillRectangle(step < travelled ? trail : track, point.X - 2, point.Y - 2, 4, 4);
                }
                for (var offset = 8; offset > 0; offset--) {
                    if (travelled < offset * 7) continue;
                    var point = Point.Round(TrackPoint(travelled - offset * 7));
                    var size = offset > 6 ? 4 : 6;
                    graphics.FillRectangle(body, point.X - size / 2, point.Y - size / 2, size, size);
                }
                var head = TrackPoint(travelled);
                var forward = TrackPoint(travelled + 3);
                var dx = Math.Sign(forward.X - head.X);
                var dy = Math.Sign(forward.Y - head.Y);
                graphics.FillRectangle(headBrush, head.X - 4, head.Y - 4, 8, 8);
                foreach (var eye in new[] { -2, 2 })
                    graphics.FillRectangle(Brushes.White, head.X + dx - dy * eye - 1, head.Y + dy + dx * eye - 1, 2, 2);
            }
        }

        PointF TrackPoint(double distance) {
            var length = distances[distances.Length - 1];
            var wrapped = (float)((distance % length + length) % length);
            var index = Array.BinarySearch(distances, wrapped);
            if (index >= 0) return route[index];
            index = ~index;
            var fraction = (wrapped - distances[index - 1]) / (distances[index] - distances[index - 1]);
            var from = route[index - 1];
            var to = route[index];
            return new PointF(from.X + (to.X - from.X) * fraction, from.Y + (to.Y - from.Y) * fraction);
        }

        static GraphicsPath RoundedOutline(float left, float top, float right, float bottom, float diameter) {
            var outline = new GraphicsPath();
            outline.AddArc(left, top, diameter, diameter, 180, 90);
            outline.AddArc(right - diameter, top, diameter, diameter, 270, 90);
            outline.AddArc(right - diameter, bottom - diameter, diameter, diameter, 0, 90);
            outline.AddArc(left, bottom - diameter, diameter, diameter, 90, 90);
            outline.CloseFigure();
            return outline;
        }

        static Color Tint(Color accent, double strength) {
            return Color.FromArgb(
                255 - (int)Math.Round((255 - accent.R) * strength),
                255 - (int)Math.Round((255 - accent.G) * strength),
                255 - (int)Math.Round((255 - accent.B) * strength));
        }

        sealed class ReminderCloseButton : Button {
            protected override void OnSizeChanged(EventArgs args) {
                base.OnSizeChanged(args);
                if (Width < 2 || Height < 2) return;
                var old = Region;
                using (var outline = RoundedOutline(0, 0, Width, Height, Height * 0.5f))
                    Region = new Region(outline);
                if (old != null) old.Dispose();
            }

            protected override void OnPaint(PaintEventArgs args) {
                args.Graphics.Clear(Parent.BackColor);
                args.Graphics.SmoothingMode = SmoothingMode.AntiAlias;
                var hover = ClientRectangle.Contains(PointToClient(MousePosition));
                var fill = hover ? ControlPaint.Dark(BackColor, 0.08f) : BackColor;
                using (var outline = RoundedOutline(0.5f, 0.5f, Width - 0.5f, Height - 0.5f, Height * 0.5f))
                using (var brush = new SolidBrush(fill))
                    args.Graphics.FillPath(brush, outline);
                TextRenderer.DrawText(args.Graphics, Text, Font, ClientRectangle, ForeColor,
                    TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter | TextFormatFlags.SingleLine);
                if (Focused && ShowFocusCues)
                    ControlPaint.DrawFocusRectangle(args.Graphics, Rectangle.Inflate(ClientRectangle, -5, -5));
            }
        }

        protected override void OnResize(EventArgs args) {
            base.OnResize(args);
            if (ClientSize.Width < 40 || ClientSize.Height < 40) return;
            var diameter = Math.Max(16, ClientSize.Width * 32 / 362);
            using (var outline = RoundedOutline(0, 0, Width, Height, diameter)) {
                var old = Region;
                Region = new Region(outline);
                if (old != null) old.Dispose();
            }
            if (completion) return;
            const float inset = 6, radius = 10, width = 362;
            var bottom = ClientSize.Height * width / ClientSize.Width - inset;
            var right = width - inset;
            using (var path = new GraphicsPath()) {
                path.AddLine(inset + radius, inset, right - radius, inset);
                path.AddArc(right - 2 * radius, inset, 2 * radius, 2 * radius, 270, 90);
                path.AddArc(right - 2 * radius, bottom - 2 * radius, 2 * radius, 2 * radius, 0, 90);
                path.AddArc(inset, bottom - 2 * radius, 2 * radius, 2 * radius, 90, 90);
                path.AddArc(inset, inset, 2 * radius, 2 * radius, 180, 90);
                path.Flatten(null, 0.25f);
                route = path.PathPoints;
                distances = new float[route.Length];
                for (var index = 1; index < route.Length; index++) {
                    var horizontal = route[index].X - route[index - 1].X;
                    var vertical = route[index].Y - route[index - 1].Y;
                    distances[index] = distances[index - 1] + (float)Math.Sqrt(horizontal * horizontal + vertical * vertical);
                }
            }
        }

        static void PaintCup(object sender, PaintEventArgs args) {
            var canvas = (Control)sender;
            var graphics = args.Graphics;
            graphics.ScaleTransform(canvas.Width / 86f, canvas.Height / 86f);
            DrawCup(graphics);
        }

        void PaintCompletion(object sender, PaintEventArgs args) {
            var canvas = (Control)sender;
            if (completionIcon != null) {
                args.Graphics.InterpolationMode = InterpolationMode.HighQualityBicubic;
                args.Graphics.DrawImage(completionIcon, new Rectangle(3, 3, canvas.Width - 6, canvas.Height - 6));
                return;
            }

            var graphics = args.Graphics;
            graphics.ScaleTransform(canvas.Width / 86f, canvas.Height / 86f);
            graphics.SmoothingMode = SmoothingMode.AntiAlias;
            using (var pen = new Pen(Blue, 5)) {
                pen.StartCap = pen.EndCap = LineCap.Round;
                graphics.DrawLines(pen, new[] { new Point(30, 43), new Point(39, 52), new Point(56, 34) });
            }
        }

        public static void DrawCup(Graphics graphics) {
            graphics.SmoothingMode = SmoothingMode.AntiAlias;
            using (var mint = new SolidBrush(Color.FromArgb(210, 243, 226)))
            using (var water = new SolidBrush(Color.FromArgb(116, 217, 202)))
            using (var blush = new SolidBrush(Color.FromArgb(248, 166, 175)))
            using (var pen = new Pen(Color.FromArgb(41, 95, 82), 2.7f))
            using (var glass = new System.Drawing.Drawing2D.GraphicsPath()) {
                pen.StartCap = pen.EndCap = System.Drawing.Drawing2D.LineCap.Round;
                pen.LineJoin = System.Drawing.Drawing2D.LineJoin.Round;
                graphics.FillEllipse(mint, 1, 1, 84, 84);
                graphics.DrawArc(pen, 49, 31, 23, 24, -91, 185);
                glass.AddLine(21, 26, 60, 26);
                glass.AddBezier(60, 26, 58, 43, 59, 64, 50, 65);
                glass.AddLine(50, 65, 32, 65);
                glass.AddBezier(32, 65, 25, 65, 24, 51, 21, 26);
                glass.CloseFigure();
                graphics.FillPath(Brushes.White, glass);
                var state = graphics.Save();
                graphics.SetClip(glass);
                graphics.FillEllipse(water, 14, 37, 55, 40);
                graphics.Restore(state);
                graphics.DrawPath(pen, glass);
                graphics.DrawLine(pen, 34, 46, 34, 48);
                graphics.DrawLine(pen, 47, 46, 47, 48);
                graphics.DrawArc(pen, 37, 46, 8, 8, 20, 140);
                graphics.FillEllipse(blush, 27, 50, 6, 4);
                graphics.FillEllipse(blush, 49, 50, 6, 4);
                graphics.DrawLine(pen, 64, 13, 64, 22);
                graphics.DrawLine(pen, 60, 17, 68, 17);
                graphics.FillEllipse(Brushes.White, 14, 16, 5, 5);
            }
        }
    }

    string BreakSchedulePath { get { return capture == null ? BreakSchedule : Path.Combine(capture, "water-reminder.state"); } }

    void RestoreBreakSchedule() {
        var target = BreakSchedulePath;
        try {
            if (!File.Exists(target)) return;
            var saved = File.ReadAllText(target).Split('|');
            int minutes;
            DateTimeOffset due;
            if (saved.Length == 2 && Int32.TryParse(saved[0], out minutes) && minutes == rules.BreakMinutes &&
                DateTimeOffset.TryParseExact(saved[1], "O", CultureInfo.InvariantCulture, DateTimeStyles.None, out due) && due <= nextBreak)
                nextBreak = due;
        } catch (IOException error) { Trace.TraceWarning(error.Message); }
        catch (UnauthorizedAccessException error) { Trace.TraceWarning(error.Message); }
    }

    void SaveBreakSchedule() {
        var target = BreakSchedulePath;
        try {
            if (!rules.BreakEnabled) {
                File.Delete(target);
                return;
            }
            var pending = target + ".tmp";
            File.WriteAllText(pending, rules.BreakMinutes.ToString(CultureInfo.InvariantCulture) + "|" +
                nextBreak.ToString("O", CultureInfo.InvariantCulture));
            if (File.Exists(target)) File.Replace(pending, target, null);
            else File.Move(pending, target);
        } catch (IOException error) { Trace.TraceWarning(error.Message); }
        catch (UnauthorizedAccessException error) { Trace.TraceWarning(error.Message); }
    }

    void CheckBreak(DateTimeOffset now) {
        if (!rules.BreakEnabled || displayOff || now < nextBreak || (breakPopup != null && !breakIsPreview)) return;
        if (breakIsPreview) breakPopup.Close();
        ShowBreak(rules.BreakShake, rules.BreakVoice, rules.BreakDurationMinutes);
    }

    void PreviewBreak() { ShowBreak(breakShake.Checked, breakVoice.Checked, (int)breakDuration.Value, true); }

    void ShowBreak(bool shake, bool speak, int minutes, bool preview = false) {
        if (breakPopup != null) return;

        var dialog = new BreakReminder(Font, shake, capture == null && speak, minutes);
        dialog.Load += (sender, args) => LayoutReminders();
        dialog.FormClosed += (sender, args) => {
            breakPopup = null;
            breakIsPreview = false;
            if (!preview && !quitting && rules.BreakEnabled) {
                nextBreak = DateTimeOffset.UtcNow + BreakInterval;
                SaveBreakSchedule();
            }
            LayoutReminders();
        };
        breakPopup = dialog;
        breakIsPreview = preview;
        dialog.Show();
    }

    void PreviewShutdown() {
        if (shutdownPreview != null) { shutdownPreview.Activate(); return; }
        if (popup != null) { popup.Activate(); return; }
        OpenCountdown((int)seconds.Value, 0, true);
    }

    sealed class ShutdownWarning : Form {
        public Action Block;
        public string BlockMessage;

        public ShutdownWarning() { DoubleBuffered = true; }

        protected override void WndProc(ref Message message) {
            if (message.Msg == 0x0112 && (message.WParam.ToInt64() & 0xfff0) == 0xf060 && Block != null) {
                Block();
                return;
            }
            base.WndProc(ref message);
        }
    }

    void OpenCountdown(int duration, long last, bool isPreview = false) {
        var endTime = Clock.Elapsed.Add(TimeSpan.FromSeconds(duration));
        if (!isPreview) { baseline = last; deadline = endTime; }
        var red = Color.FromArgb(171, 28, 46);
        var dialog = new ShutdownWarning { Text = "强制关机倒计时",
            StartPosition = FormStartPosition.CenterScreen, ClientSize = new Size(488, 249), BackColor = Color.FromArgb(255, 245, 245), AutoScaleMode = AutoScaleMode.Dpi,
            Font = Font, Icon = Icon, FormBorderStyle = FormBorderStyle.FixedDialog, TopMost = true, MaximizeBox = false, MinimizeBox = false };
        var warning = At("⚠️", 22, 17, 17, red, true);
        warning.Font = new Font("Segoe UI Emoji", 19);
        warning.AutoSize = false;
        warning.Size = new Size(41, 38);
        dialog.Controls.Add(warning);
        var title = At(dialog.Text, 76, 17, 17, red, true);
        title.AutoSize = false;
        title.Size = new Size(380, 39);
        title.TextAlign = ContentAlignment.MiddleLeft;
        dialog.Controls.Add(title);
        var digits = At(String.Format("{0:00}:{1:00}", duration / 60, duration % 60), 20, 53, 35, red, true);
        if (!isPreview) counter = digits;
        dialog.Controls.Add(digits);
        var note = At(isPreview ? "仅预览 · 倒计时结束也不会关机。" : "请保存工作。倒计时结束后会复查，再请求关机。", 26, 159, 10, Ink, false);
        dialog.Controls.Add(note);
        foreach (Control label in dialog.Controls) label.BackColor = Color.Transparent;
        var effects = dialog.Controls.OfType<Label>().ToArray();
        var origins = effects.Select(label => label.Left).ToArray();
        var alert = new AlertRepeat(isPreview ? breakShake.Checked : rules.BreakShake,
            capture == null && (isPreview ? breakVoice.Checked : rules.BreakVoice), "shutdown-voice.wav");
        Action<int> moveContent = offset => {
            for (var index = 0; index < effects.Length; index++) effects[index].Left = origins[index] + offset;
        };
        Action silence = () => {
            if (alert != null) { alert.Dispose(); alert = null; }
            moveContent(0);
        };
        TimeSpan? blockedAt = null, fadeAt = null;
        dynamic confirmation = null;
        var speaking = false;
        Action clearCountdown = () => {
            if (!ReferenceEquals(popup, dialog)) return;
            popup = null;
            nextCheck = Clock.Elapsed + ShutdownCheckInterval;
        };
        dialog.Block = () => {
            if (blockedAt.HasValue) return;
            blockedAt = Clock.Elapsed;
            if (isPreview) previewDeadline = null;
            if (ReferenceEquals(popup, dialog)) {
                manualRecheckAt = blockedAt.Value.Add(TimeSpan.FromMinutes(rules.Interval));
                detail.Text = "已手动阻止关机 · 等待复检";
            }
            clearCountdown();
            silence();
            digits.Text = "已阻止";
            note.Font = new Font(Font.FontFamily, 17, FontStyle.Bold);
            note.ForeColor = red;
            note.Location = new Point(digits.Left + 5, digits.Bottom + 8);
            note.Text = "将在 " + rules.Interval + " 分钟后重新提醒";
            dialog.BlockMessage = note.Text;
            if (capture == null && (isPreview ? breakVoice.Checked : rules.BreakVoice)) {
                try {
                    confirmation = Activator.CreateInstance(Type.GetTypeFromProgID("SAPI.SpVoice"));
                    dynamic voice = Activator.CreateInstance(Type.GetTypeFromProgID("SAPI.SpObjectToken"));
                    try {
                        try {
                            voice.SetId(@"HKEY_LOCAL_MACHINE\SOFTWARE\Microsoft\Speech_OneCore\Voices\Tokens\MSTTS_V110_zhCN_HuihuiM");
                            confirmation.Voice = voice;
                        } catch (COMException) {
                            voice.SetId(@"HKEY_LOCAL_MACHINE\SOFTWARE\Microsoft\Speech\Voices\Tokens\TTS_MS_ZH-CN_HUIHUI_11.0");
                            confirmation.Voice = voice;
                        }
                    } finally { Marshal.ReleaseComObject((object)voice); }
                    confirmation.Rate = 0;
                    confirmation.Volume = 88;
                    confirmation.Speak("<pitch middle='3'>" + dialog.BlockMessage + "</pitch>", 9);
                    speaking = true;
                } catch (COMException) { speaking = false; }
                catch (ArgumentException) { speaking = false; }
            }
        };
        var cancel = PutButton(dialog, "阻止关机", 332, 194, 128, true, dialog.Block);
        cancel.BackColor = red;
        cancel.FlatAppearance.BorderColor = red;
        dialog.CancelButton = cancel;

        var pulse = new Timer { Interval = 33 };
        var phase = 0d;
        var pulseTime = Clock.Elapsed;
        pulse.Tick += (sender, args) => {
            var now = Clock.Elapsed;
            if (blockedAt.HasValue) {
                if (speaking && now - blockedAt.Value < TimeSpan.FromSeconds(9)) {
                    try { speaking = !confirmation.WaitUntilDone(0); }
                    catch (COMException) { speaking = false; }
                    if (speaking) return;
                }
                if (now - blockedAt.Value < TimeSpan.FromSeconds(2.65)) return;
                if (!fadeAt.HasValue) fadeAt = now;
                var elapsed = (now - fadeAt.Value).TotalSeconds;
                if (elapsed >= 0.55) dialog.Close();
                else if (elapsed >= 0) dialog.Opacity = 1 - elapsed / 0.55;
                return;
            }
            var remaining = (endTime - now).TotalSeconds;
            if (remaining <= 0) silence();
            else if (alert != null) {
                moveContent(alert.Advance(now));
            }
            if (isPreview) {
                if (remaining <= 0) { dialog.Close(); return; }
                var left = (int)Math.Ceiling(remaining);
                digits.Text = String.Format("{0:00}:{1:00}", left / 60, left % 60);
            }
            phase += (now - pulseTime).TotalSeconds / 12;
            pulseTime = now;
            dialog.Invalidate();
        };
        dialog.Paint += (sender, args) => {
            var strength = (1 + Math.Sin(phase * 2 * Math.PI)) / 2;
            var bounds = dialog.ClientRectangle;
            if (bounds.Width < 8 || bounds.Height < 8) return;
            var scale = bounds.Width / 488f;
            using (var gradient = new LinearGradientBrush(bounds, Color.FromArgb(255, 249, 248), Color.FromArgb(252, 222, 230), 0f))
            using (var stripes = new LinearGradientBrush(bounds, Color.FromArgb(0, red), Color.FromArgb(31, red), 0f))
            using (var border = new Pen(red, (3 + 0.4f * (float)strength) * scale)) {
                args.Graphics.FillRectangle(gradient, bounds);
                for (var stripe = 8 * scale; stripe < bounds.Height - 6 * scale; stripe += 7 * scale)
                    args.Graphics.FillRectangle(stripes, bounds.Width * 0.55f, stripe, bounds.Width * 0.44f, scale);
                args.Graphics.DrawRectangle(border, 4 * scale, 4 * scale, bounds.Width - 8 * scale, bounds.Height - 8 * scale);
                if (!blockedAt.HasValue) {
                    var bar = new RectangleF(26 * scale, 133 * scale, bounds.Width - 52 * scale, 7 * scale);
                    using (var track = new SolidBrush(Color.FromArgb(244, 204, 213)))
                    using (var fill = new LinearGradientBrush(bar, Color.FromArgb(227, 81, 111), red, 0f)) {
                        args.Graphics.FillRectangle(track, bar);
                        var fraction = Math.Max(0, Math.Min(1, (endTime - Clock.Elapsed).TotalSeconds / duration));
                        args.Graphics.FillRectangle(fill, bar.X, bar.Y, bar.Width * (float)fraction, bar.Height);
                    }
                }
            }
        };
        dialog.FormClosed += (sender, args) => {
            pulse.Dispose();
            if (confirmation != null) Marshal.ReleaseComObject((object)confirmation);
            if (alert != null) alert.Dispose();
            if (isPreview) { shutdownPreview = null; previewDeadline = null; return; }
            clearCountdown();
        };
        if (isPreview) { shutdownPreview = dialog; previewDeadline = endTime; }
        else popup = dialog;
        dialog.Show();
        dialog.Activate();
        for (var index = 0; index < effects.Length; index++) origins[index] = effects[index].Left;
        if (alert != null) alert.Advance(Clock.Elapsed);
        pulse.Start();
        if (!isPreview) nextRefresh = Clock.Elapsed.Add(TimeSpan.FromSeconds(2));
    }

    void Shutdown() {
        using (var process = Process.Start(new ProcessStartInfo(Path.Combine(Environment.SystemDirectory, "shutdown.exe"), "/s /t 0") {
            UseShellExecute = false, CreateNoWindow = true })) {
            if (!process.WaitForExit(3000) || process.ExitCode != 0) throw new InvalidOperationException("Windows 未确认关机请求");
        }
        detail.Text = "已请求 Windows 正常关机";
    }

    async void CaptureDocsShots() {
        try {
            Directory.CreateDirectory(capture);
            var now = new DateTimeOffset(2026, 11, 28, 0, 35, 0, TimeSpan.FromHours(8)).ToUnixTimeMilliseconds();
            rules.Enabled = true;
            rules.Start = "00:30";
            rules.End = "07:00";
            start.Text = rules.Start;
            end.Text = rules.End;
            enabled.Checked = true;
            var snap = new Snapshot {
                last = now,
                magpieAvailable = true,
                rows = new[] {
                    new SessionRow { key = "t3:demo-t3-01", title = "重构项目配置并补充单元测试", busy = true, last = now },
                    new SessionRow { key = "antigravity:demo-agy-01", title = "分析构建日志并优化打包脚本", busy = true, last = now - 18000 },
                    new SessionRow { key = "codex:demo-codex-01", title = "实现列表分页与多来源筛选", busy = false, last = now - 320000 },
                    new SessionRow { key = "desktop:demo-desktop-01", title = "梳理接口文档与变更说明", busy = false, last = now - 640000 },
                    new SessionRow { key = "dsh:demo-dsh-01", title = "排查异步任务状态同步问题", busy = false, last = now - 910000 },
                    new SessionRow { key = "workbuddy:demo-wb-01", title = "整理日常自动化巡检脚本", busy = false, last = now - 1420000 },
                }
            };
            latestSnapshot = snap;
            ShowState(snap);
            UpdateStatus(TimeSpan.FromMinutes(23), new DateTime(2026, 11, 28, 0, 35, 0));
            await Task.Delay(250);
            Shot(this, Path.Combine(capture, "main.png"));

            foreach (var sample in new[] {
                new { Key = "t3:sample", Title = "重构项目配置并补充单元测试", File = "completion-t3.png" },
                new { Key = "antigravity:sample", Title = "分析构建日志并优化打包脚本", File = "completion-antigravity.png" },
                new { Key = "codex:sample", Title = "实现列表分页与多来源筛选", File = "completion-codex.png" },
            }) {
                using (var card = new BreakReminder(Font, false, false, 0, new SessionRow { key = sample.Key, title = sample.Title })) {
                    card.Show();
                    await Task.Delay(120);
                    Shot(card, Path.Combine(capture, sample.File));
                }
            }

            using (var water = new BreakReminder(Font, false, false, 5)) {
                water.Show();
                await Task.Delay(120);
                water.Advance(TimeSpan.FromSeconds(60));
                Shot(water, Path.Combine(capture, "break-reminder.png"));
            }

            OpenCountdown(15, now, true);
            await Task.Delay(200);
            Shot(shutdownPreview, Path.Combine(capture, "shutdown-countdown.png"));
            shutdownPreview.Close();
        } catch (Exception error) {
            File.WriteAllText(Path.Combine(capture, "docs-error.txt"), error.ToString());
        } finally {
            ExitMonitoring();
        }
    }

    async void CapturePreview() {
        try {
            var now = DateTimeOffset.Now.ToUnixTimeMilliseconds();
            ShowState(new Snapshot { rows = new[] {
                new SessionRow { key = "codex:example-session-01", title = "将 Agent 自动关机插件改为桌面应用", busy = true, last = now },
                new SessionRow { key = "desktop:example-session-02", last = now - 123000, unknown = true },
                new SessionRow { key = "dsh:example-session-03", last = now - 487000 },
                new SessionRow { key = "workbuddy:example-session-04", last = now - 517000 },
            }});
            UpdateStatus(TimeSpan.FromMinutes(23), new DateTime(2026, 11, 21, 15, 0, 0));
            Require(sessions.Items[0].SubItems[3].Text == "将 Agent 自动关机插件改为桌面应用", "show session title instead of id");
            Require(sessions.Columns[1].DisplayIndex == 0 && sessions.Columns[0].DisplayIndex == 1 &&
                sessions.Items.Cast<ListViewItem>().Select(item => item.ImageIndex).SequenceEqual(new[] { 0, 1, 3, 4 }),
                "source icons appear in the source column after the sequence number");
            await Task.Delay(300);
            Require(sourceFilter.Text == "所有来源", "default source label");
            Shot(this, Path.Combine(capture, "main.png"));
            Activate();
            sourceFilter.Focus();
            sourceFilter.DroppedDown = true;
            await Task.Delay(120);
            var menuSize = new Size(sourceFilter.DropDownWidth, sourceFilter.Items.Count * sourceFilter.ItemHeight + 2);
            var menuLocation = sourceFilter.PointToScreen(new Point(0, sourceFilter.Height));
            using (var screenshot = new Bitmap(menuSize.Width, menuSize.Height)) {
                using (var graphics = Graphics.FromImage(screenshot))
                    graphics.CopyFromScreen(menuLocation, Point.Empty, menuSize);
                screenshot.Save(Path.Combine(capture, "source-dropdown.png"));
            }
            sourceFilter.DroppedDown = false;
            sourceFilter.SelectedIndex = 5;
            Require(sessions.Items.Count == 1 && sessions.Items[0].Text == "WorkBuddy", "source filter");
            sourceFilter.SelectedIndex = 3;
            Require(sessions.Items[0].Text == "暂无会话记录", "empty source filter");
            sourceFilter.SelectedIndex = 0;
            Require(sessions.Items.Count == 4, "all sources");
            ShowState(new Snapshot { rows = displayedRows.Concat(Enumerable.Range(0, 41).Select(index =>
                new SessionRow { key = "codex:example-" + index, last = now })).ToArray() });
            pageSize.SelectedItem = 10;
            Require(sessions.Items.Count == 10 && sessionPage == 0, "page size dropdown takes effect");
            pageSize.SelectedItem = 20;
            Require(sessions.Items.Count == PageSize && nextPage.Enabled && !previousPage.Enabled, "first page");
            nextPage.PerformClick();
            var fullHeight = ClientSize.Height;
            nextPage.PerformClick();
            Require(sessions.Items.Count == 5 && !nextPage.Enabled && previousPage.Enabled, "last page");
            Require(ClientSize.Height == fullHeight && sessions.Items[0].SubItems[1].Text == "41", "stable layout with continuous numbering");
            var original = ClientSize;
            var buttonLeft = nextPage.Left;
            var nameWidth = sessions.Columns[3].Width;
            ClientSize = new Size(original.Width - 70, original.Height - 85);
            Require(nextPage.Left < buttonLeft && sessions.Columns[3].Width < nameWidth, "controls follow window resize");
            Require(breakEnabled.Right < badgeEnabled.Left && badgeEnabled.Right < breakShake.Left &&
                breakVoice.Right < breakVoice.Parent.Controls.OfType<Button>().Where(button => button.Bottom > breakVoice.Top).Min(button => button.Left),
                "badge switch and preview buttons stay clear at narrow window widths");
            var checkTime = new DateTime(2026, 11, 21, 4, 0, 0);
            rules.Enabled = true;
            latestSnapshot = new Snapshot { rows = new SessionRow[0], last = new DateTimeOffset(checkTime.AddMinutes(-5)).ToUnixTimeMilliseconds() };
            nextCheck = TimeSpan.FromMinutes(23);
            UpdateStatus(TimeSpan.FromMinutes(23), checkTime);
            Require(shutdownStatus.Visible && shutdownStatus.Text == "距关机 10:00" && ShutdownCheckDue(TimeSpan.FromMinutes(23)), "idle requirement determines the displayed wait before regular checks");
            var visibilityChanges = 0;
            EventHandler countVisibilityChanges = (sender, args) => visibilityChanges++;
            shutdownStatus.VisibleChanged += countVisibilityChanges;
            var shutdownPosition = shutdownStatus.Location;
            for (var elapsedSeconds = 1; elapsedSeconds <= 5; elapsedSeconds++)
                UpdateStatus(TimeSpan.FromMinutes(23).Add(TimeSpan.FromSeconds(elapsedSeconds)), checkTime.AddSeconds(elapsedSeconds));
            shutdownStatus.VisibleChanged -= countVisibilityChanges;
            Require(visibilityChanges == 0 && shutdownStatus.Location == shutdownPosition, "shutdown countdown updates without toggling its label or moving");
            manualRecheckAt = TimeSpan.FromMinutes(24);
            Require(!ShutdownCheckDue(TimeSpan.FromMinutes(23)) && ShutdownCheckDue(manualRecheckAt), "manual delay gates the next shutdown scan");
            UpdateStatus(TimeSpan.FromMinutes(23), checkTime);
            Require(shutdownStatus.Text == "距关机 10:00", "longer idle wait takes precedence over the manual delay");
            UpdateStatus(TimeSpan.FromMinutes(23), checkTime.AddMinutes(10));
            Require(shutdownStatus.Text == "距关机 01:00", "manual delay determines the wait after the idle requirement is met");
            Require(waterStatus.Top == shutdownStatus.Top && shutdownStatus.Right <= shutdownStatus.Parent.ClientSize.Width, "status fits on one line at narrow width");
            Shot(this, Path.Combine(capture, "pagination.png"));
            Shot(waterBadge, Path.Combine(capture, "combined-badge.png"));
            UpdateStatus(manualRecheckAt, checkTime.AddMinutes(10));
            Require(shutdownStatus.Text == "关机条件复查中", "expired waits lead to a recheck instead of a zero countdown");
            latestSnapshot.magpie = 1;
            UpdateStatus(manualRecheckAt, checkTime.AddMinutes(10));
            Require(shutdownStatus.Text == "等待任务结束", "gateway activity blocks any estimate until tasks finish");
            Shot(waterBadge, Path.Combine(capture, "waiting-badge.png"));
            latestSnapshot.rows = new[] {
                new SessionRow { key = "codex:missing-end", unknown = true },
                new SessionRow { key = "codex:active", busy = true }
            };
            UpdateStatus(manualRecheckAt, checkTime.AddMinutes(10));
            Require(shutdownStatus.Text == "会话进行中", "an active session takes precedence over an unknown session and background jobs");
            Shot(waterBadge, Path.Combine(capture, "active-session-badge.png"));
            latestSnapshot.rows[1].busy = false;
            UpdateStatus(manualRecheckAt, checkTime.AddMinutes(10));
            Require(shutdownStatus.Text == "关机待确认", "an unconfirmed session alone does not imply an active session");
            manualRecheckAt = TimeSpan.Zero;
            rules.Enabled = false;
            nextCheck = TimeSpan.Zero;
            ClientSize = original;
            previousPage.PerformClick();
            Require(sessions.Items.Count == PageSize, "previous page");
            sourceFilter.SelectedIndex = 5;
            Require(sessionPage == 0 && sessions.Items.Count == 1 && !nextPage.Enabled, "filter resets page");
            timer.Start();
            ((ToolStripMenuItem)tray.ContextMenuStrip.Items[1]).PerformClick();
            Require(!Visible && timer.Enabled && !quitting, "exit interface keeps monitoring");
            Require(NeedsScan(false, false, TimeSpan.MaxValue) && NeedsScan(true, false, TimeSpan.Zero) &&
                NeedsScan(false, true, TimeSpan.Zero), "tray refreshes completions and preserves shutdown checks");
            timer.Stop();
            var oldCompletion = new SessionRow { key = "codex:old", completed = completionStart - 3000 };
            var desktopCompletion = new SessionRow { key = "desktop:tracked", completionVersion = 2 };
            var activeSession = new SessionRow { key = "workbuddy:active", busy = true };
            ObserveCompletions(new[] { oldCompletion, desktopCompletion, activeSession });
            Require(completionQueue.Count == 0, "startup history is quiet");
            var newCompletion = new SessionRow { key = "codex:new", completed = completionStart + 3000,
                title = "整理项目资料并核对测试结果" };
            var advancedDesktop = new SessionRow { key = desktopCompletion.key, completionVersion = 3, unknown = true };
            var quickSession = new SessionRow { key = "dsh:quick", completionVersion = 1, completionNotBefore = completionStart + 1000 };
            ObserveCompletions(new[] { newCompletion, advancedDesktop, quickSession,
                new SessionRow { key = activeSession.key, completedAfterBusy = true } });
            ObserveCompletions(new[] { newCompletion, advancedDesktop, quickSession });
            Require(completionQueue.Count == 4, "confirmed completions are queued once per session and turn");
            completionQueue.Clear();
            completionQueue.Enqueue(newCompletion);
            ShowNextCompletion();
            var completionArea = Screen.PrimaryScreen.WorkingArea;
            var completionPopup = completionPopups.Single();
            Require(!Visible && completionPopup.Right == completionArea.Right - ReminderMargin &&
                completionPopup.Bottom == completionArea.Bottom - ReminderMargin, "completion anchors to lower right while the app is hidden");
            completionQueue.Enqueue(new SessionRow { key = "dsh:stack", title = "DeepSeek 会话示例" });
            ShowNextCompletion();
            var newer = completionPopups[1];
            Require(newer.Bottom == completionPopup.Top - ReminderGap, "new completions stack above earlier ones");
            var beforeWater = completionPopup.Top;
            PreviewBreak();
            Require(breakPopup.Bottom == completionArea.Bottom - ReminderMargin &&
                completionPopup.Top == beforeWater - breakPopup.Height - ReminderGap &&
                newer.Bottom == completionPopup.Top - ReminderGap, "a late water reminder shifts the whole stack upward");
            await Task.Delay(150);
            var stack = Rectangle.FromLTRB(newer.Left, newer.Top, completionArea.Right,
                Math.Min(Screen.PrimaryScreen.Bounds.Bottom, completionArea.Bottom + 24));
            using (var image = new Bitmap(stack.Width, stack.Height)) {
                using (var graphics = Graphics.FromImage(image)) graphics.CopyFromScreen(stack.Location, Point.Empty, stack.Size);
                image.Save(Path.Combine(capture, "reminder-stack.png"));
            }
            foreach (var reminderCard in new Form[] { completionPopup, breakPopup }) {
                var close = (Button)reminderCard.CancelButton;
                Require(reminderCard.ClientSize.Width - close.Right == 12 && close.Top == 11 &&
                    close.Region != null && !close.Region.IsVisible(0, 0), "close button has rounded corners and an inset from both edges");
            }
            ((Button)completionPopup.CancelButton).PerformClick();
            Require(completionPopups.Single() == newer && newer.Bottom == breakPopup.Top - ReminderGap,
                "closing an earlier completion closes its gap");
            completionQueue.Enqueue(new SessionRow { key = "codex:stack", title = "Codex 会话示例" });
            ShowNextCompletion();
            Require(completionPopups[1].Bottom == newer.Top - ReminderGap && breakPopup.Bottom == completionArea.Bottom - ReminderMargin,
                "new completions also stack above an existing water reminder");
            breakPopup.Close();
            Require(newer.Bottom == completionArea.Bottom - ReminderMargin, "closing water lowers the completion stack");
            foreach (var completion in completionPopups.ToArray()) completion.Close();
            var completionBackgrounds = new HashSet<Color>();
            for (var sourceIndex = 1; sourceIndex < SourceKeys.Length; sourceIndex++) {
                var source = SourceKeys[sourceIndex];
                completionQueue.Enqueue(new SessionRow { key = source + ":sample", title = newCompletion.title });
                ShowNextCompletion();
                completionPopup = completionPopups.Single();
                var header = completionPopup.Controls.OfType<Panel>().SelectMany(panel => panel.Controls.OfType<Label>())
                    .Single(label => label.Text == SourceNames[sourceIndex]);
                Require(header.Right <= header.Parent.Width, "completion source name fits next to its icon");
                var close = (Button)completionPopup.CancelButton;
                Require(header.ForeColor == SourceAccents[sourceIndex] && close.ForeColor == header.ForeColor &&
                    close.BackColor != completionPopup.BackColor && completionBackgrounds.Add(completionPopup.BackColor),
                    "completion card and close button follow the source palette");
                Shot(completionPopup, Path.Combine(capture, "completion-" + source + ".png"));
                completionPopup.Close();
            }
            rules.BreakMinutes = 35;
            rules.BreakDurationMinutes = 3;
            var breakStarted = DateTimeOffset.UtcNow;
            var firstBreak = breakStarted + BreakInterval;
            nextBreak = firstBreak;
            SaveBreakSchedule();
            var pendingBreak = File.ReadAllText(BreakSchedulePath);
            rules.BreakEnabled = false;
            CheckBreak(firstBreak);
            Require(breakPopup == null && nextBreak == firstBreak, "disabled break monitoring does not show or reschedule reminders");
            rules.BreakEnabled = true;
            SetDisplayOff(true);
            CheckBreak(breakStarted.AddMinutes(10));
            SetDisplayOff(false);
            CheckBreak(breakStarted.AddMinutes(20));
            Require(breakPopup == null && nextBreak == firstBreak, "screen on before deadline keeps original reminder time");
            SetDisplayOff(true);
            lastInputAtDisplayOff = UInt32.MaxValue - 5;
            var wake = firstBreak + BreakInterval + TimeSpan.FromSeconds(13);
            Require(!RecordDisplayInput(lastInputAtDisplayOff - 20), "old input does not bypass screen-off state");
            CheckBreak(wake);
            Require(breakPopup == null && nextBreak == firstBreak, "screen off defers the overdue reminder");
            Require(RecordDisplayInput(4), "new input clears screen-off state without a display notification, even after tick rollover");
            CheckBreak(wake);
            var reminder = breakPopup;
            Require(reminder != null && reminder.Visible && nextBreak == firstBreak &&
                File.ReadAllText(BreakSchedulePath) == pendingBreak, "wake shows the overdue reminder without advancing its deadline");
            CheckBreak(wake.AddSeconds(1));
            Require(breakPopup == reminder && reminder.Visible && nextBreak == firstBreak, "subsequent ticks do not duplicate the overdue reminder");
            var area = Screen.PrimaryScreen.WorkingArea;
            Require(reminder.Right == area.Right - ReminderMargin && reminder.Bottom == area.Bottom - ReminderMargin,
                "water reminder anchors to lower right");
            var card = (BreakReminder)reminder;
            await Task.Delay(100);
            card.Advance(TimeSpan.FromSeconds(36));
            Require(card.Duration == TimeSpan.FromMinutes(3) && Math.Abs(card.Progress - 0.2) < 0.00001, "snake and countdown share the configured duration");
            Shot(card, Path.Combine(capture, "break-reminder.png"));
            var manuallyClosedAt = DateTimeOffset.UtcNow;
            ((Button)reminder.CancelButton).PerformClick();
            var manualDeadline = nextBreak;
            Require(breakPopup == null && manualDeadline >= manuallyClosedAt + BreakInterval &&
                manualDeadline <= DateTimeOffset.UtcNow + BreakInterval, "manual dismissal starts a full new interval");
            nextBreak += BreakInterval;
            RestoreBreakSchedule();
            Require(nextBreak == manualDeadline, "manual dismissal deadline is restored from disk");
            CheckBreak(manualDeadline - TimeSpan.FromSeconds(1));
            Require(breakPopup == null, "dismissed reminder stays closed until the next deadline");
            CheckBreak(manualDeadline);
            Require(breakPopup != null, "next scheduled reminder");
            card = (BreakReminder)breakPopup;
            await Task.Delay(100);
            card.Advance(card.Duration - TimeSpan.FromSeconds(1));
            Require(card.Progress < 1 && card.Opacity == 1, "snake does not finish early");
            card.Advance(card.Duration);
            Require(card.Progress == 1, "snake finishes at the countdown deadline");
            card.Advance(card.Duration + TimeSpan.FromMilliseconds(240));
            Require(card.Opacity > 0 && card.Opacity < 1 && card.Visible && nextBreak == manualDeadline,
                "fading keeps the interval paused until the popup closes");
            var autoClosedAt = DateTimeOffset.UtcNow;
            card.Advance(card.Duration + BreakReminder.Fade);
            Require(breakPopup == null && nextBreak >= autoClosedAt + BreakInterval &&
                nextBreak <= DateTimeOffset.UtcNow + BreakInterval, "automatic closure starts a full new interval");
            foreach (var shake in new[] { false, true }) {
                using (var sample = new BreakReminder(Font, shake, false, 5)) {
                    sample.Show();
                    await Task.Delay(100);
                    var bounds = sample.Bounds;
                    sample.Advance(TimeSpan.FromMilliseconds(27));
                    Require((sample.ContentOffset != 0) == shake && sample.Bounds == bounds, "optional content-only shake");
                }
            }
            Restore();
            Require(Visible, "reopen interface");
            var scheduledBreak = nextBreak;
            var scheduledCheck = nextCheck;
            breakDuration.Value = 7;
            PreviewBreak();
            Require(breakPopup != null && popup == null && nextBreak == scheduledBreak && nextCheck == scheduledCheck, "break preview leaves schedules unchanged");
            Require(((BreakReminder)breakPopup).Duration == TimeSpan.FromMinutes(7), "preview uses the duration field");
            ((Button)breakPopup.CancelButton).PerformClick();
            Require(breakPopup == null, "break preview can be cancelled");
            UpdateStatus(TimeSpan.Zero, scheduledBreak - TimeSpan.FromSeconds(23));
            Require(waterStatus.Text == "距喝水 00:23" && nextBreak == scheduledBreak, "closing preview resumes the existing countdown");
            Hide();
            UpdateWaterBadge(scheduledBreak - TimeSpan.FromSeconds(23));
            Require(waterBadge.Visible && !Visible && waterBadge.Left == Screen.PrimaryScreen.Bounds.Left + WaterBadge.HorizontalEdgeGap &&
                waterBadge.Top >= Screen.PrimaryScreen.WorkingArea.Bottom && waterBadge.Bottom <= Screen.PrimaryScreen.Bounds.Bottom,
                "water badge remains on the bottom taskbar with the main window hidden");
            Shot(waterBadge, Path.Combine(capture, "water-badge.png"));
            var badgeOrigin = waterBadge.Location;
            SendMessage(waterBadge.Handle, 0x0201, new IntPtr(1), new IntPtr((15 << 16) | 20));
            SendMessage(waterBadge.Handle, 0x0200, new IntPtr(1), new IntPtr((35 << 16) | 75));
            SendMessage(waterBadge.Handle, 0x0202, IntPtr.Zero, new IntPtr((15 << 16) | 20));
            var draggedLocation = waterBadge.Location;
            UpdateWaterBadge(scheduledBreak - TimeSpan.FromSeconds(22));
            Require(draggedLocation != badgeOrigin && waterBadge.Location == draggedLocation, "left drag position survives countdown refresh");
            SendMessage(waterBadge.Handle, 0x0201, new IntPtr(1), new IntPtr((15 << 16) | 20));
            SendMessage(waterBadge.Handle, 0x0200, new IntPtr(1), new IntPtr((70 << 16) | ((-60) & 0xffff)));
            SendMessage(waterBadge.Handle, 0x0202, IntPtr.Zero, new IntPtr((15 << 16) | 20));
            Require(waterBadge.Location == badgeOrigin && waterBadge.Bottom == Screen.PrimaryScreen.Bounds.Bottom - WaterBadge.VerticalEdgeGap,
                "dragging into the bottom-left corner restores the default edge spacing");
            var closeTarget = waterBadge.CloseBounds;
            var closePoint = new IntPtr(((closeTarget.Top + closeTarget.Height / 2) << 16) | (closeTarget.Left + closeTarget.Width / 2));
            SendMessage(waterBadge.Handle, 0x02A3, IntPtr.Zero, IntPtr.Zero);
            Require(!waterBadge.CloseVisible, "badge hides its close button after the pointer leaves");
            SendMessage(waterBadge.Handle, 0x0200, IntPtr.Zero, closePoint);
            Require(waterBadge.CloseVisible && waterBadge.Location == badgeOrigin, "hover reveals the close button without moving the badge");
            Shot(waterBadge, Path.Combine(capture, "water-badge-hover.png"));
            var unchangedDeadline = nextBreak;
            var savedIdle = rules.Idle;
            var unsavedIdle = idle.Value;
            idle.Value = savedIdle + 1;
            SendMessage(waterBadge.Handle, 0x0201, new IntPtr(1), closePoint);
            SendMessage(waterBadge.Handle, 0x0202, IntPtr.Zero, closePoint);
            var badgeSettings = Json.Deserialize<Rules>(File.ReadAllText(SettingsPath));
            Require(!waterBadge.Visible && !badgeEnabled.Checked && !badgeSettings.BadgeEnabled &&
                badgeSettings.Idle == savedIdle && idle.Value == savedIdle + 1 &&
                nextBreak == unchangedDeadline && rules.BreakEnabled, "dismissal saves only badge visibility and synchronizes the checkbox");
            UpdateWaterBadge(scheduledBreak);
            Require(!waterBadge.Visible, "refresh cannot reopen a dismissed badge");
            badgeEnabled.Checked = true;
            Require(waterBadge.Visible && Json.Deserialize<Rules>(File.ReadAllText(SettingsPath)).BadgeEnabled &&
                nextBreak == unchangedDeadline, "the checkbox immediately restores the badge and saves its state");
            idle.Value = unsavedIdle;
            rules.BreakEnabled = false;
            UpdateWaterBadge(scheduledBreak);
            Require(!waterBadge.Visible, "disabling water monitoring hides the badge");
            rules.BreakEnabled = true;
            Restore();
            PreviewBreak();
            var previewCard = breakPopup;
            CheckBreak(scheduledBreak);
            Require(previewCard.IsDisposed && breakPopup != null && !breakIsPreview && nextBreak == scheduledBreak, "real reminder replaces preview at the original deadline");
            breakPopup.Close();
            PreviewShutdown();
            Require(shutdownPreview != null && popup == null && nextCheck == scheduledCheck, "shutdown preview is detached from real shutdown state");
            UpdateStatus(previewDeadline.Value - TimeSpan.FromSeconds(13), DateTimeOffset.Now);
            Require(shutdownStatus.Visible && shutdownStatus.Text == "关机倒计时 00:13" && shutdownStatus.ForeColor == AlertRed, "preview shows the shutdown countdown even when monitoring is disabled");
            Shot(this, Path.Combine(capture, "shutdown-preview-status.png"));
            await Task.Delay(300);
            Require(shutdownPreview.Text == "强制关机倒计时" && shutdownPreview.Controls.OfType<Label>().All(label => label.Right <= shutdownPreview.ClientSize.Width - 15), "shutdown text fits inside the frame");
            Shot(shutdownPreview, Path.Combine(capture, "shutdown-preview.png"));
            SendMessage(shutdownPreview.Handle, 0x0112, new IntPtr(0xf060), IntPtr.Zero);
            UpdateStatus(Clock.Elapsed, DateTimeOffset.Now);
            Require(!shutdownStatus.Visible, "blocking preview clears the preview countdown from the status bar");
            Require(shutdownPreview != null && nextCheck == scheduledCheck && manualRecheckAt == TimeSpan.Zero, "blocking preview leaves schedule untouched");
            Require(((ShutdownWarning)shutdownPreview).BlockMessage == "将在 " + rules.Interval + " 分钟后重新提醒", "window close produces the confirmation announcement");
            shutdownPreview.Close();
            OpenCountdown(5, now);
            popup.Close();
            Require(popup == null && manualRecheckAt == TimeSpan.Zero && nextCheck <= Clock.Elapsed + ShutdownCheckInterval, "automatic cancellation only schedules the regular check");
            OpenCountdown(5, now);
            await Task.Delay(300);
            Shot(popup, Path.Combine(capture, "countdown.png"));
            var blocked = popup;
            ((Button)popup.CancelButton).PerformClick();
            Require(popup == null && manualRecheckAt > Clock.Elapsed.Add(TimeSpan.FromSeconds(rules.Interval * 60 - 2)), "blocking immediately disarms shutdown and starts the manual delay");
            Require(blocked.Controls.OfType<Label>().Any(label => label.Text == "将在 " + rules.Interval + " 分钟后重新提醒"), "show configured recheck interval");
            Shot(blocked, Path.Combine(capture, "shutdown-blocked.png"));
            await Task.Delay(3450);
            Require(blocked.IsDisposed, "blocked warning fades and closes");
            File.WriteAllText(Path.Combine(capture, "gui-ok.txt"), "Pagination, tray, session completion, water reminder and countdown checks passed. No shutdown call.");
        } catch (Exception error) { File.WriteAllText(Path.Combine(capture, "gui-error.txt"), error.ToString()); }
        finally { ExitMonitoring(); }
    }

    static void Shot(Form form, string file) {
        using (var image = new Bitmap(form.Width, form.Height)) {
            form.DrawToBitmap(image, new Rectangle(Point.Empty, form.Size));
            image.Save(file);
        }
    }

    [System.Runtime.InteropServices.DllImport("user32.dll")]
    static extern IntPtr SendMessage(IntPtr window, int message, IntPtr wParam, IntPtr lParam);

    static void Require(bool valid, string description) { if (!valid) throw new Exception(description); }
    static void Verify() {
        var previous = Json.Deserialize<Rules>("{\"Enabled\":true}");
        Require(previous.BreakEnabled && previous.BadgeEnabled && previous.BreakMinutes == 60 && previous.ItemsPerPage == 20,
            "existing settings preserve reminder, badge and paging defaults");
        Require(previous.BreakDurationMinutes == 5 && Json.Deserialize<Rules>(Json.Serialize(new Rules { BreakDurationMinutes = 7 })).BreakDurationMinutes == 7, "break duration defaults and persists separately");
        Require(!Json.Deserialize<Rules>(Json.Serialize(new Rules { Enabled = true, BreakEnabled = false })).BreakEnabled, "break switch saves independently");
        var voiceResources = new[] { "break-voice.wav", "shutdown-voice.wav" }.Concat(
            Enumerable.Range(0, SourceKeys.Length).Select(CompletionVoice));
        foreach (var resource in voiceResources) {
            using (var stream = typeof(Guard).Assembly.GetManifestResourceStream(resource))
            using (var audio = new System.Media.SoundPlayer(stream)) {
                var duration = AlertRepeat.WaveDuration(stream);
                Require(duration > TimeSpan.Zero && AlertRepeat.NextCycle(TimeSpan.Zero, duration) - duration == TimeSpan.FromSeconds(5), "wait five seconds after voice playback");
                audio.Load();
            }
        }
        using (var shakeOnly = new AlertRepeat(true, false, null)) {
            shakeOnly.Advance(TimeSpan.Zero);
            Require(shakeOnly.Advance(TimeSpan.FromMilliseconds(4980)) == 0, "shake-only waits five seconds");
            shakeOnly.Advance(TimeSpan.FromSeconds(5));
            Require(shakeOnly.Advance(TimeSpan.FromMilliseconds(5027)) != 0, "shake-only repeats");
        }
        using (var completionShake = new AlertRepeat(true, false, null, CompletionCycles)) {
            foreach (var second in new[] { 0, 5, 10, 15, 20 }) {
                completionShake.Advance(TimeSpan.FromSeconds(second));
                Require(completionShake.Advance(TimeSpan.FromSeconds(second) + TimeSpan.FromMilliseconds(27)) != 0, "each completion cycle shakes");
                Require(!completionShake.Finished(TimeSpan.FromSeconds(second)), "a reminder stays visible at the start of each cycle");
            }
            Require(completionShake.Finished(TimeSpan.FromMilliseconds(20500)), "completion can fade after its fifth cycle");
            Require(completionShake.Advance(TimeSpan.FromMilliseconds(25027)) == 0, "completion stops after five cycles");
        }
        foreach (var shake in new[] { false, true }) foreach (var speak in new[] { false, true }) {
            var stored = Json.Deserialize<Rules>(Json.Serialize(new Rules { BreakShake = shake, BreakVoice = speak }));
            Require(stored.BreakShake == shake && stored.BreakVoice == speak, "independent break preferences survive saving");
        }
        var rules = new Rules { Start = "23:00", End = "02:00" };
        Require(Rules.NormalizeTime("1:00") == "01:00" && Rules.NormalizeTime(" 07:00 ") == "07:00", "time normalization");
        Require(Rules.NormalizeTime("24:00") == null && Rules.NormalizeTime("01:60") == null, "reject invalid time");
        var now = new DateTime(2026, 11, 21, 1, 15, 0);
        var state = new Snapshot { last = new DateTimeOffset(now.AddMinutes(-30)).ToUnixTimeMilliseconds(), rows = new SessionRow[0] };
        Require(rules.Valid() && rules.Window(now) == now.Date.AddHours(-1), "cross-midnight start");
        Require(rules.Window(now.Date.AddHours(2)) == null, "exclusive end");
        Require(rules.Gate(state, now) == null, "idle in window");
        state.rows = new[] { new SessionRow { busy = true } };
        Require(rules.Gate(state, now) != null, "active session blocks");
        state.rows[0].busy = false; state.jobs = 1;
        Require(rules.Gate(state, now) != null, "background job blocks");
        state.jobs = 0;
        state.rows[0].key = "codex:missing-end"; state.rows[0].unknown = true;
        Require(rules.Gate(state, now) != null, "unconfirmed Codex session blocks shutdown");
        state.rows[0].unknown = false;
        state.uncertain = "client cannot be verified";
        Require(rules.Gate(state, now) == state.uncertain, "unknown client blocks shutdown");
        state.uncertain = null; state.magpie = 1;
        Require(rules.Gate(state, now) != null, "active gateway blocks shutdown");
        state.magpie = 0;
        state.last = new DateTimeOffset(now.AddMinutes(-1)).ToUnixTimeMilliseconds();
        Require(rules.Gate(state, now) != null, "recent activity blocks");
        rules.End = rules.Start;
        Require(!rules.Valid(), "equal times rejected");
    }
}
