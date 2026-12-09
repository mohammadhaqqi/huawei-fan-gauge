using System;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.IO;
using System.Management;
using System.Runtime.InteropServices;
using System.Threading;
using System.Windows.Forms;

// Reads sensors on Huawei MateBook laptops through the firmware's WMI interface.
// Both commands used here only read; neither changes a setting.
static class HuaweiSensors
{
    // Command 0x0802 (GFNS). Reply: [0] status, [1] RPM low byte, [2] RPM high byte.
    public static int FanRpm(byte fan)
    {
        byte[] reply = Query(0x02, 0x08, fan);
        return reply[1] | (reply[2] << 8);
    }

    // Command 0x0202 (GTMP), sensor 0 = CPU. Reply: [0] status, [1] 1 if negative, [2] degrees Celsius.
    public static int CpuTemperature()
    {
        byte[] reply = Query(0x02, 0x02, 0);
        return reply[1] == 1 ? -reply[2] : reply[2];
    }

    static byte[] Query(byte group, byte command, byte argument)
    {
        using (var searcher = new ManagementObjectSearcher(@"root\wmi", "SELECT * FROM OemWMIMethod"))
        using (var instances = searcher.Get())
        {
            foreach (ManagementObject device in instances)
            {
                using (device)
                {
                    // The firmware only executes every second call; the others return a non-zero status.
                    for (int attempt = 0; attempt < 4; attempt++)
                    {
                        var input = new byte[64];
                        input[0] = group;
                        input[1] = command;
                        input[2] = argument;
                        using (var args = device.GetMethodParameters("OemWMIfun"))
                        {
                            args["u8Input"] = input;
                            using (var result = device.InvokeMethod("OemWMIfun", args, null))
                            {
                                var output = result["u8Output"] as byte[];
                                if (output != null && output.Length >= 3 && output[0] == 0)
                                    return output;
                            }
                        }
                    }
                    throw new InvalidOperationException("no valid reading returned");
                }
            }
        }
        throw new InvalidOperationException("Huawei interface not found");
    }
}

// Top speed of each fan. The firmware does not report it, so we start from measured
// values and raise them if a fan ever runs faster. Saved next to the program.
class FanLimits
{
    // Highest RPM seen on this laptop during four minutes of full CPU load.
    static readonly int[] Measured = { 5158, 5586 };
    static readonly string FilePath = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "fan-max.txt");

    readonly int[] max = (int[])Measured.Clone();
    readonly int[] previous = new int[2];

    public FanLimits()
    {
        try
        {
            string[] lines = File.ReadAllLines(FilePath);
            for (int i = 0; i < max.Length && i < lines.Length; i++)
            {
                int saved;
                if (int.TryParse(lines[i], out saved) && saved > max[i] && saved < 15000)
                    max[i] = saved;
            }
        }
        catch (IOException) { } // no saved values yet
        catch (UnauthorizedAccessException) { }
    }

    public double Percent(int fan, int rpm)
    {
        // Two readings in a row must agree, so one bad reading cannot raise the limit.
        int sustained = Math.Min(previous[fan], rpm);
        previous[fan] = rpm;
        if (sustained > max[fan] && sustained < 15000)
        {
            max[fan] = sustained;
            try { File.WriteAllLines(FilePath, new[] { max[0].ToString(), max[1].ToString() }); }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }
        return Math.Min(100.0, rpm * 100.0 / max[fan]);
    }
}

// One value shown on a dial: its own ring, needle and reading.
class Channel
{
    public readonly string Label, Unit;
    public readonly Color Color;
    public double Shown { get; private set; }
    public bool HasValue { get; private set; }
    double target;

    public Channel(string label, string unit, Color color)
    {
        Label = label;
        Unit = unit;
        Color = color;
    }

    public string Reading { get { return HasValue ? Math.Round(target) + Unit : "--"; } }

    public string ShortReading { get { return Reading.Replace("°C", "°").Replace("%", ""); } }

    public void SetValue(double? value)
    {
        HasValue = value.HasValue;
        target = value.HasValue ? Math.Max(0, Math.Min(100, value.Value)) : 0;
    }

    // Moves the needle part of the way to its target, so it glides instead of jumping.
    // Returns true if the dial needs repainting.
    public bool Animate()
    {
        double gap = target - Shown;
        if (gap == 0) return false;
        Shown = Math.Abs(gap) < 0.1 ? target : Shown + gap * 0.15;
        return true;
    }

    public void JumpToValue() { Shown = target; }
}

// A car-style dial from 0 to 100 with a red zone. It shows one channel, or two
// channels together: the first on the outer ring with a long needle, the second
// on the inner ring with a shorter needle, so both stay visible when they are close.
class Gauge
{
    const float StartAngle = 135, SweepAngle = 270;
    const int RedFrom = 85;
    const float CompactBelow = 100; // pixels; the scale and labels are unreadable under this size
    static readonly Color Red = Color.FromArgb(255, 82, 82);

    public readonly Channel[] Channels;

    public Gauge(params Channel[] channels) { Channels = channels; }

    static PointF OnCircle(PointF center, float radius, double value)
    {
        double angle = (StartAngle + SweepAngle * value / 100) * Math.PI / 180;
        return new PointF(center.X + radius * (float)Math.Cos(angle), center.Y + radius * (float)Math.Sin(angle));
    }

    static bool IsHot(Channel channel) { return channel.HasValue && channel.Shown >= RedFrom; }

    public void Draw(Graphics g, float left, float size)
    {
        bool dual = Channels.Length > 1;
        var center = new PointF(left + size / 2, size / 2);

        using (var face = new SolidBrush(Color.FromArgb(28, 31, 38)))
            g.FillEllipse(face, left + size * 0.015f, size * 0.015f, size * 0.97f, size * 0.97f);

        if (size < CompactBelow)
        {
            DrawCompact(g, center, size);
            return;
        }

        float radius = 0;
        for (int i = 0; i < Channels.Length; i++)
        {
            radius = size * (0.43f - i * 0.042f);
            Color color = !dual && IsHot(Channels[i]) ? Red : Channels[i].Color;
            DrawRing(g, center, radius, size * 0.03f, color, Channels[i].Shown);
        }
        DrawScale(g, center, radius, size); // inside the innermost ring

        // The shorter needle is drawn last, on top, so it shows even when both point the same way.
        for (int i = 0; i < Channels.Length; i++)
        {
            if (!Channels[i].HasValue) continue;
            Color color = dual ? Channels[i].Color : Color.FromArgb(255, 112, 67);
            using (var needle = new Pen(color, size * (i == 0 ? 0.018f : 0.024f)) { StartCap = LineCap.Round, EndCap = LineCap.Triangle })
                g.DrawLine(needle, center, OnCircle(center, radius * (i == 0 ? 0.82f : 0.56f), Channels[i].Shown));
        }
        float hub = size * 0.045f;
        using (var hubBrush = new SolidBrush(Color.FromArgb(200, 204, 214)))
            g.FillEllipse(hubBrush, center.X - hub, center.Y - hub, hub * 2, hub * 2);

        if (dual)
        {
            for (int i = 0; i < Channels.Length; i++)
                DrawRow(g, Channels[i], center.X, size * (0.795f + i * 0.085f), size);
            return;
        }
        Channel only = Channels[0];
        using (var centered = new StringFormat { Alignment = StringAlignment.Center, LineAlignment = StringAlignment.Center })
        using (var big = new Font("Segoe UI", size * 0.13f, FontStyle.Bold, GraphicsUnit.Pixel))
        using (var title = new Font("Segoe UI", size * 0.075f, FontStyle.Bold, GraphicsUnit.Pixel))
        using (var accent = new SolidBrush(IsHot(only) ? Red : only.Color))
        {
            g.DrawString(only.Reading, big, accent, new PointF(center.X, size * 0.71f), centered);
            g.DrawString(only.Label, title, Brushes.Gainsboro, new PointF(center.X, size * 0.85f), centered);
        }
    }

    // Small sizes: only the rings and large numbers, without needles, scale or labels.
    void DrawCompact(Graphics g, PointF center, float size)
    {
        bool dual = Channels.Length > 1;
        float width = size * (dual ? 0.055f : 0.08f);
        using (var centered = new StringFormat(StringFormat.GenericTypographic) { Alignment = StringAlignment.Center, LineAlignment = StringAlignment.Center })
        using (var font = new Font("Segoe UI", size * (dual ? 0.25f : 0.36f), FontStyle.Bold, GraphicsUnit.Pixel))
            for (int i = 0; i < Channels.Length; i++)
            {
                Channel channel = Channels[i];
                Color color = IsHot(channel) ? Red : channel.Color;
                DrawRing(g, center, size * (dual ? 0.44f : 0.425f) - i * size * 0.07f, width, dual ? channel.Color : color, channel.Shown);
                float y = dual ? center.Y + size * (i == 0 ? -0.115f : 0.125f) : center.Y;
                using (var brush = new SolidBrush(color))
                    g.DrawString(channel.ShortReading, font, brush, new PointF(center.X, y), centered);
            }
    }

    static void DrawRing(Graphics g, PointF center, float radius, float width, Color color, double value)
    {
        var ring = new RectangleF(center.X - radius, center.Y - radius, radius * 2, radius * 2);
        float redStart = StartAngle + SweepAngle * RedFrom / 100f;
        using (var track = new Pen(Color.FromArgb(62, 67, 80), width))
            g.DrawArc(track, ring, StartAngle, SweepAngle);
        using (var zone = new Pen(Color.FromArgb(120, 45, 50), width))
            g.DrawArc(zone, ring, redStart, StartAngle + SweepAngle - redStart);
        if (value > 0.2)
            using (var fill = new Pen(color, width))
                g.DrawArc(fill, ring, StartAngle, (float)(SweepAngle * value / 100));
    }

    static void DrawScale(Graphics g, PointF center, float radius, float size)
    {
        using (var centered = new StringFormat { Alignment = StringAlignment.Center, LineAlignment = StringAlignment.Center })
        using (var font = new Font("Segoe UI", size * 0.055f, GraphicsUnit.Pixel))
        using (var major = new Pen(Color.Gainsboro, size * 0.010f))
        using (var minor = new Pen(Color.Gray, size * 0.005f))
        using (var redBrush = new SolidBrush(Red))
            for (int v = 0; v <= 100; v += 5)
            {
                bool isMajor = v % 20 == 0;
                g.DrawLine(isMajor ? major : minor,
                    OnCircle(center, radius * 0.94f, v), OnCircle(center, radius * (isMajor ? 0.84f : 0.89f), v));
                if (isMajor)
                    g.DrawString(v.ToString(), font, v >= RedFrom ? redBrush : Brushes.Gainsboro, OnCircle(center, radius * 0.71f, v), centered);
            }
    }

    // "Fan 1  81%": the label matches its needle; the number turns red when it is high.
    static void DrawRow(Graphics g, Channel channel, float x, float y, float size)
    {
        using (var near = new StringFormat { Alignment = StringAlignment.Near, LineAlignment = StringAlignment.Center })
        using (var far = new StringFormat { Alignment = StringAlignment.Far, LineAlignment = StringAlignment.Center })
        using (var font = new Font("Segoe UI", size * 0.074f, FontStyle.Bold, GraphicsUnit.Pixel))
        using (var label = new SolidBrush(channel.Color))
        using (var number = new SolidBrush(IsHot(channel) ? Red : Color.White))
        {
            g.DrawString(channel.Label, font, label, new PointF(x - size * 0.225f, y), near);
            g.DrawString(channel.Reading, font, number, new PointF(x + size * 0.235f, y), far);
        }
    }
}

// Small window with a slider that resizes the dials while you drag it.
class SizeWindow : Form
{
    readonly TrackBar slider = new TrackBar();
    readonly Label value = new Label();
    readonly float dpiScale;
    bool updating;

    public SizeWindow(float dpiScale, int smallest, int largest, int current, Action<int> resize)
    {
        this.dpiScale = dpiScale;
        Text = "Gauge size";
        AutoScaleMode = AutoScaleMode.None;
        FormBorderStyle = FormBorderStyle.FixedToolWindow;
        StartPosition = FormStartPosition.Manual;
        ShowInTaskbar = false;
        ClientSize = new Size(Scaled(320), Scaled(80));
        Font = new Font("Segoe UI", 9);

        slider.AutoSize = false;
        slider.Bounds = new Rectangle(Scaled(10), Scaled(10), Scaled(300), Scaled(36));
        slider.TickStyle = TickStyle.None;
        slider.SmallChange = 2;
        slider.LargeChange = 10;
        slider.Minimum = smallest;
        slider.Maximum = largest;
        value.Bounds = new Rectangle(Scaled(10), Scaled(48), Scaled(300), Scaled(24));
        value.TextAlign = ContentAlignment.MiddleCenter;
        Controls.Add(slider);
        Controls.Add(value);
        SetSize(current);
        slider.ValueChanged += delegate { ShowValue(); if (!updating) resize(slider.Value); };
    }

    int Scaled(int pixels) { return (int)Math.Round(pixels * dpiScale); }

    void ShowValue() { value.Text = slider.Value + " px"; }

    // Follows changes made elsewhere, such as with the mouse wheel.
    public void SetSize(int size)
    {
        updating = true;
        slider.Value = Math.Max(slider.Minimum, Math.Min(slider.Maximum, size));
        updating = false;
        ShowValue();
    }
}

// Borderless window with per-pixel transparency: only the dials are visible,
// and clicks between them go to whatever is behind.
class FanForm : Form
{
    static readonly string SettingsPath = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "settings.txt");

    readonly Channel temperature = new Channel("CPU Temp", "°C", Color.FromArgb(64, 196, 255));
    readonly Channel fan1 = new Channel("Fan 1", "%", Color.FromArgb(64, 196, 255));
    readonly Channel fan2 = new Channel("Fan 2", "%", Color.FromArgb(105, 240, 130));
    readonly Gauge[] gauges;
    readonly float dpiScale;
    readonly NotifyIcon tray = new NotifyIcon();
    readonly ContextMenuStrip menu = new ContextMenuStrip();
    readonly EventWaitHandle showRequest;
    SizeWindow sizeWindow;
    int gaugeSize;
    Point dragOffset;
    bool dragging;
    volatile bool closing;

    public FanForm(EventWaitHandle showRequest)
    {
        this.showRequest = showRequest;
        gauges = new[] { new Gauge(temperature), new Gauge(fan1, fan2) };
        using (var g = Graphics.FromHwnd(IntPtr.Zero)) dpiScale = g.DpiX / 96f;

        Text = "Fan Speed";
        AutoScaleMode = AutoScaleMode.None;
        FormBorderStyle = FormBorderStyle.None;
        StartPosition = FormStartPosition.Manual;
        ShowInTaskbar = false;

        Rectangle area = Screen.PrimaryScreen.WorkingArea;
        gaugeSize = ClampSize(Scaled(180));
        Size = WindowSize(gaugeSize);
        Location = new Point(area.Right - Width - 20, area.Bottom - Height - 20);
        TopMost = true;
        LoadSettings();
        BuildMenu();

        tray.ContextMenuStrip = menu;
        tray.MouseClick += delegate(object s, MouseEventArgs e) { if (e.Button == MouseButtons.Left) ToggleWindow(); };
        UpdateTray("Starting...");
        tray.Visible = true;

        var animation = new System.Windows.Forms.Timer { Interval = 33 };
        animation.Tick += delegate
        {
            bool changed = false;
            foreach (Gauge gauge in gauges)
                foreach (Channel channel in gauge.Channels) changed |= channel.Animate();
            if (changed) Repaint();
        };
        animation.Start();

        Shown += delegate
        {
            Repaint();
            new Thread(Poll) { IsBackground = true }.Start();
            new Thread(WaitForShowRequest) { IsBackground = true }.Start();
        };
        FormClosing += delegate { closing = true; animation.Stop(); SaveSettings(); tray.Visible = false; };
    }

    int Scaled(int pixels) { return (int)Math.Round(pixels * dpiScale); }

    static Size WindowSize(int gauge) { return new Size(gauge * 2 + gauge / 20, gauge); }

    int SmallestSize { get { return Scaled(32); } }

    int LargestSize
    {
        get
        {
            Rectangle area = Screen.FromControl(this).WorkingArea;
            return Math.Min((int)(area.Width / 2.1), area.Height);
        }
    }

    int ClampSize(int size)
    {
        return Math.Max(SmallestSize, Math.Min(LargestSize, size));
    }

    void BuildMenu()
    {
        var toggle = new ToolStripMenuItem("Minimize to tray", null, delegate { ToggleWindow(); });
        var size = new ToolStripMenuItem("Size");
        string[] names = { "Tiny", "Mini", "Small", "Medium", "Large", "Extra large" };
        int[] sizes = { 40, 70, 110, 180, 260, 360 };
        for (int i = 0; i < names.Length; i++)
        {
            int pixels = sizes[i];
            size.DropDownItems.Add(names[i], null, delegate { ResizeGauges(Scaled(pixels)); SaveSettings(); });
        }
        size.DropDownItems.Add(new ToolStripSeparator());
        size.DropDownItems.Add("Custom (slider)...", null, delegate { OpenSizeWindow(); });
        var top = new ToolStripMenuItem("Always on top");
        top.Click += delegate { TopMost = !TopMost; SaveSettings(); };
        menu.Items.AddRange(new ToolStripItem[] { toggle, size, top, new ToolStripSeparator(),
            new ToolStripMenuItem("Exit", null, delegate { Close(); }) });
        menu.Opening += delegate
        {
            toggle.Text = Visible ? "Minimize to tray" : "Show";
            top.Checked = TopMost;
        };
    }

    void ToggleWindow()
    {
        if (Visible) { Hide(); return; }
        Show();
        Activate();
        Repaint();
    }

    public void OpenSizeWindow()
    {
        if (!Visible) ToggleWindow();
        if (sizeWindow != null) { sizeWindow.Activate(); return; }
        sizeWindow = new SizeWindow(dpiScale, SmallestSize, LargestSize, gaugeSize, ResizeGauges);
        sizeWindow.TopMost = TopMost;

        // Above the dials, or below them when there is no room above.
        Rectangle area = Screen.FromControl(this).WorkingArea;
        int x = Left + (Width - sizeWindow.Width) / 2;
        int y = Top - sizeWindow.Height - Scaled(10);
        if (y < area.Top) y = Bottom + Scaled(10);
        sizeWindow.Location = new Point(
            Math.Max(area.Left, Math.Min(area.Right - sizeWindow.Width, x)),
            Math.Max(area.Top, Math.Min(area.Bottom - sizeWindow.Height, y)));
        sizeWindow.FormClosed += delegate { sizeWindow = null; SaveSettings(); };
        sizeWindow.Show(this);
    }

    void ResizeGauges(int size)
    {
        size = ClampSize(size);
        if (size == gaugeSize) return;
        var center = new Point(Left + Width / 2, Top + Height / 2);
        gaugeSize = size;
        Size window = WindowSize(size);
        Bounds = new Rectangle(center.X - window.Width / 2, center.Y - window.Height / 2, window.Width, window.Height);
        Repaint();
        if (sizeWindow != null) sizeWindow.SetSize(size);
    }

    protected override void OnMouseWheel(MouseEventArgs e)
    {
        ResizeGauges((int)Math.Round(gaugeSize * (e.Delta > 0 ? 1.08 : 1 / 1.08)));
    }

    protected override void OnMouseDown(MouseEventArgs e)
    {
        if (e.Button == MouseButtons.Left) { dragging = true; dragOffset = e.Location; }
    }

    protected override void OnMouseMove(MouseEventArgs e)
    {
        if (dragging) Location = new Point(Left + e.X - dragOffset.X, Top + e.Y - dragOffset.Y);
    }

    protected override void OnMouseUp(MouseEventArgs e)
    {
        dragging = false;
        if (e.Button == MouseButtons.Right) menu.Show(Cursor.Position);
        else SaveSettings();
    }

    protected override void OnMouseDoubleClick(MouseEventArgs e)
    {
        if (e.Button == MouseButtons.Left) { dragging = false; Hide(); }
    }

    void LoadSettings()
    {
        try
        {
            string[] parts = File.ReadAllText(SettingsPath).Split(' ');
            int x = int.Parse(parts[0]), y = int.Parse(parts[1]), size = int.Parse(parts[2]);
            bool top = parts[3].Trim() == "1";
            gaugeSize = ClampSize(size);
            Size = WindowSize(gaugeSize);
            var bounds = new Rectangle(x, y, Width, Height);
            foreach (Screen screen in Screen.AllScreens)
                if (screen.WorkingArea.Contains(x + Width / 2, y + Height / 2)) Location = bounds.Location;
            TopMost = top;
        }
        catch (Exception) { } // missing or damaged file: keep the defaults
    }

    void SaveSettings()
    {
        try { File.WriteAllText(SettingsPath, Left + " " + Top + " " + gaugeSize + " " + (TopMost ? 1 : 0)); }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }

    public void Display(double? cpu, double? first, double? second, string error)
    {
        temperature.SetValue(cpu);
        fan1.SetValue(first);
        fan2.SetValue(second);
        UpdateTray(error ?? "CPU " + temperature.Reading + " | Fan 1 " + fan1.Reading + " | Fan 2 " + fan2.Reading);
        Repaint();
    }

    void UpdateTray(string text)
    {
        tray.Text = text.Length > 63 ? text.Substring(0, 63) : text;
        Icon old = tray.Icon;
        using (Bitmap bitmap = DrawTrayIcon())
            tray.Icon = Icon.FromHandle(bitmap.GetHicon());
        if (old != null) { DestroyIcon(old.Handle); old.Dispose(); }
    }

    // The tray icon shows the CPU temperature as a number.
    public Bitmap DrawTrayIcon()
    {
        int size = SystemInformation.SmallIconSize.Width;
        string number = temperature.Reading.Replace("°C", "");
        int value;
        bool hot = int.TryParse(number, out value) && value >= 85;
        var bitmap = new Bitmap(size, size);
        using (Graphics g = Graphics.FromImage(bitmap))
        using (var back = new SolidBrush(hot ? Color.FromArgb(211, 47, 47) : Color.FromArgb(21, 101, 192)))
        using (var font = new Font("Segoe UI", size * (number.Length > 2 ? 0.5f : 0.72f), FontStyle.Bold, GraphicsUnit.Pixel))
        using (var centered = new StringFormat(StringFormat.GenericTypographic) { Alignment = StringAlignment.Center, LineAlignment = StringAlignment.Center })
        {
            g.TextRenderingHint = System.Drawing.Text.TextRenderingHint.AntiAliasGridFit;
            g.FillRectangle(back, 0, 0, size, size);
            g.DrawString(number, font, Brushes.White, new RectangleF(0, 0, size, size), centered);
        }
        return bitmap;
    }

    public void SkipAnimation() { temperature.JumpToValue(); fan1.JumpToValue(); fan2.JumpToValue(); }

    public Bitmap DrawGauges(int size)
    {
        Size window = WindowSize(size);
        var bitmap = new Bitmap(window.Width, window.Height, PixelFormat.Format32bppArgb);
        using (Graphics g = Graphics.FromImage(bitmap))
        {
            g.SmoothingMode = SmoothingMode.AntiAlias;
            g.TextRenderingHint = System.Drawing.Text.TextRenderingHint.AntiAlias;
            for (int i = 0; i < gauges.Length; i++)
                gauges[i].Draw(g, i * size * 1.05f, size);
        }
        return bitmap;
    }

    void Poll()
    {
        var limits = new FanLimits();
        while (!closing)
        {
            double? cpu = null, first = null, second = null;
            string error = null;
            try
            {
                cpu = HuaweiSensors.CpuTemperature();
                first = limits.Percent(0, HuaweiSensors.FanRpm(0));
                second = limits.Percent(1, HuaweiSensors.FanRpm(1));
            }
            catch (Exception ex) { error = "Sensor error: " + ex.Message; }

            try { BeginInvoke((Action)delegate { Display(cpu, first, second, error); }); }
            catch (InvalidOperationException) { return; } // window already closed
            Thread.Sleep(1000);
        }
    }

    // Opening the program again brings back the copy that is already running.
    void WaitForShowRequest()
    {
        while (!closing)
        {
            showRequest.WaitOne();
            try { BeginInvoke((Action)delegate { if (!Visible) ToggleWindow(); else Activate(); }); }
            catch (InvalidOperationException) { return; }
        }
    }

    protected override CreateParams CreateParams
    {
        get
        {
            CreateParams p = base.CreateParams;
            p.ExStyle |= 0x80000; // WS_EX_LAYERED
            return p;
        }
    }

    // Hands Windows the finished picture, including how transparent each pixel is.
    void Repaint()
    {
        if (!Visible || !IsHandleCreated) return;
        IntPtr screen = GetDC(IntPtr.Zero), memory = CreateCompatibleDC(screen), picture = IntPtr.Zero, previous = IntPtr.Zero;
        try
        {
            using (Bitmap bitmap = DrawGauges(gaugeSize))
            {
                picture = bitmap.GetHbitmap(Color.FromArgb(0));
                previous = SelectObject(memory, picture);
                var size = new SIZE { cx = bitmap.Width, cy = bitmap.Height };
                var source = new POINT();
                var blend = new BLENDFUNCTION { SourceConstantAlpha = 255, AlphaFormat = 1 };
                UpdateLayeredWindow(Handle, screen, IntPtr.Zero, ref size, memory, ref source, 0, ref blend, 2);
            }
        }
        finally
        {
            if (picture != IntPtr.Zero) { SelectObject(memory, previous); DeleteObject(picture); }
            DeleteDC(memory);
            ReleaseDC(IntPtr.Zero, screen);
        }
    }

    [StructLayout(LayoutKind.Sequential)] struct POINT { public int x, y; }
    [StructLayout(LayoutKind.Sequential)] struct SIZE { public int cx, cy; }
    [StructLayout(LayoutKind.Sequential, Pack = 1)] struct BLENDFUNCTION { public byte BlendOp, BlendFlags, SourceConstantAlpha, AlphaFormat; }
    [DllImport("user32.dll")] static extern IntPtr GetDC(IntPtr window);
    [DllImport("user32.dll")] static extern int ReleaseDC(IntPtr window, IntPtr dc);
    [DllImport("user32.dll")] static extern bool DestroyIcon(IntPtr icon);
    [DllImport("user32.dll")] static extern bool UpdateLayeredWindow(IntPtr window, IntPtr screen, IntPtr position, ref SIZE size, IntPtr source, ref POINT sourcePoint, int colorKey, ref BLENDFUNCTION blend, int flags);
    [DllImport("gdi32.dll")] static extern IntPtr CreateCompatibleDC(IntPtr dc);
    [DllImport("gdi32.dll")] static extern bool DeleteDC(IntPtr dc);
    [DllImport("gdi32.dll")] static extern IntPtr SelectObject(IntPtr dc, IntPtr item);
    [DllImport("gdi32.dll")] static extern bool DeleteObject(IntPtr item);

    [STAThread]
    static void Main()
    {
        bool first;
        using (var showRequest = new EventWaitHandle(false, EventResetMode.AutoReset, "FanSpeedGauges.Show", out first))
        {
            if (!first) { showRequest.Set(); return; }
            Application.EnableVisualStyles();
            Application.Run(new FanForm(showRequest));
        }
    }
}
