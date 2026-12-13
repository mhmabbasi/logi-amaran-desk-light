namespace Loupedeck.DeskLightPlugin
{
    using System;
    using System.Drawing;
    using System.Drawing.Drawing2D;
    using System.Drawing.Text;
    using System.Runtime.InteropServices;
    using System.Threading;
    using System.Windows.Forms;

    internal enum PopupFocus { Brightness, Kelvin, Power }

    // A large on-screen readout next to the mouse cursor, shown while the Desk Light bubble is
    // being clicked or scrolled: brightness % and colour temperature in K, each with a bar.
    // Topmost, click-through, never takes focus. Runs on its own STA thread. Every failure is
    // swallowed and logged: the popup must never affect light control.
    internal static class OverlayPopup
    {
        private static PopupForm _form;
        private static Thread _thread;
        private static readonly ManualResetEventSlim Ready = new(false);
        private static Int32 _minK = 2700, _maxK = 6500;

        public static void Start(Int32 minKelvin, Int32 maxKelvin)
        {
            _minK = minKelvin;
            _maxK = Math.Max(minKelvin + 100, maxKelvin);
            if (_thread != null)
            {
                return;
            }

            _thread = new Thread(() =>
            {
                try
                {
                    _form = new PopupForm();
                    _ = _form.Handle;   // create the window now so BeginInvoke works
                    Ready.Set();
                    Application.Run();  // message loop only; the form is shown/hidden on demand
                }
                catch (Exception ex)
                {
                    PluginLog.Error(ex, "Popup thread failed");
                    Ready.Set();
                }
            })
            { IsBackground = true, Name = "DeskLight popup" };
            _thread.SetApartmentState(ApartmentState.STA);
            _thread.Start();
        }

        public static void Stop()
        {
            try
            {
                _form?.BeginInvoke(new Action(() =>
                {
                    _form.Close();
                    Application.ExitThread();
                }));
            }
            catch
            {
            }
        }

        // Show (or refresh) the popup near the cursor and keep it up for 1.5 s after the last call.
        public static void Show(DeskLightController light, PopupFocus focus)
        {
            if (light == null)
            {
                return;
            }

            try
            {
                if (!Ready.Wait(0) || _form == null || _form.IsDisposed)
                {
                    return;
                }

                var snap = new PopupState
                {
                    On = light.State == LightState.On || light.State == LightState.Unknown,
                    Offline = light.State == LightState.Offline || light.State == LightState.NotSetUp,
                    Brightness = light.BrightnessPercent,
                    Kelvin = light.Kelvin,
                    MinK = _minK,
                    MaxK = _maxK,
                    Focus = focus,
                };
                _form.BeginInvoke(new Action(() => _form.ShowState(snap)));
            }
            catch (Exception ex)
            {
                PluginLog.Warning(ex, "Popup show failed");
            }
        }

        // Refresh the values if the popup is visible (e.g. after the light's status reply).
        public static void Refresh(DeskLightController light)
        {
            try
            {
                if (_form != null && Ready.Wait(0) && _form.IsShowing)
                {
                    Show(light, _form.LastFocus);
                }
            }
            catch
            {
            }
        }

        private sealed class PopupState
        {
            public Boolean On;
            public Boolean Offline;
            public Int32 Brightness;
            public Int32 Kelvin;
            public Int32 MinK;
            public Int32 MaxK;
            public PopupFocus Focus;
        }

        private sealed class PopupForm : Form
        {
            private const Int32 WS_EX_TOPMOST = 0x00000008;
            private const Int32 WS_EX_TRANSPARENT = 0x00000020;
            private const Int32 WS_EX_TOOLWINDOW = 0x00000080;
            private const Int32 WS_EX_LAYERED = 0x00080000;
            private const Int32 WS_EX_NOACTIVATE = 0x08000000;
            private static readonly IntPtr HWND_TOPMOST = new(-1);

            private readonly System.Windows.Forms.Timer _hide = new() { Interval = 1500 };
            private PopupState _s = new();
            private Single _scale = 1f;

            public Boolean IsShowing { get; private set; }
            public PopupFocus LastFocus => this._s.Focus;

            public PopupForm()
            {
                this.FormBorderStyle = FormBorderStyle.None;
                this.ShowInTaskbar = false;
                this.StartPosition = FormStartPosition.Manual;
                this.TopMost = true;
                this.BackColor = Color.FromArgb(24, 24, 27);
                this.Opacity = 0.94;
                this.DoubleBuffered = true;
                this.AutoScaleMode = AutoScaleMode.None;
                this._hide.Tick += (_, _) => this.HidePopup();
            }

            protected override Boolean ShowWithoutActivation => true;

            protected override CreateParams CreateParams
            {
                get
                {
                    var cp = base.CreateParams;
                    cp.ExStyle |= WS_EX_TOPMOST | WS_EX_TRANSPARENT | WS_EX_TOOLWINDOW | WS_EX_LAYERED | WS_EX_NOACTIVATE;
                    return cp;
                }
            }

            public void ShowState(PopupState s)
            {
                try
                {
                    this._s = s;
                    var cursor = Cursor.Position;
                    var screen = Screen.FromPoint(cursor);
                    this._scale = WindowDpi(this.Handle) / 96f;
                    var w = (Int32)(340 * this._scale);
                    var h = (Int32)((s.On ? 196 : 92) * this._scale);

                    // Up and to the right of the cursor, clear of the hovered ring bubble; flipped to stay on screen.
                    var off = (Int32)(70 * this._scale);
                    var x = cursor.X + off;
                    var y = cursor.Y - h - off / 2;
                    var wa = screen.WorkingArea;
                    if (x + w > wa.Right)
                    {
                        x = cursor.X - off - w;
                    }

                    if (y < wa.Top)
                    {
                        y = cursor.Y + off / 2;
                    }

                    x = Math.Clamp(x, wa.Left, Math.Max(wa.Left, wa.Right - w));
                    y = Math.Clamp(y, wa.Top, Math.Max(wa.Top, wa.Bottom - h));

                    if (this.Width != w || this.Height != h)
                    {
                        this.Size = new Size(w, h);
                        using var path = Rounded(new Rectangle(0, 0, w, h), (Int32)(18 * this._scale));
                        this.Region = new Region(path);
                    }

                    // SWP_NOACTIVATE | SWP_SHOWWINDOW: show on top without taking focus.
                    SetWindowPos(this.Handle, HWND_TOPMOST, x, y, w, h, 0x0010 | 0x0040);
                    this.IsShowing = true;
                    this.Invalidate();
                    this._hide.Stop();
                    this._hide.Start();
                }
                catch (Exception ex)
                {
                    PluginLog.Warning(ex, "Popup layout failed");
                }
            }

            private void HidePopup()
            {
                this._hide.Stop();
                this.IsShowing = false;
                ShowWindow(this.Handle, 0 /* SW_HIDE */);
            }

            protected override void OnPaint(PaintEventArgs e)
            {
                try
                {
                    var g = e.Graphics;
                    g.SmoothingMode = SmoothingMode.AntiAlias;
                    g.TextRenderingHint = TextRenderingHint.AntiAliasGridFit;
                    var sc = this._scale;
                    var s = this._s;
                    var pad = 20 * sc;
                    var dim = Color.FromArgb(150, 150, 160);
                    var bright = Color.White;

                    using var labelFont = new Font("Segoe UI", 11f * sc, FontStyle.Regular, GraphicsUnit.Pixel);
                    using var bigFont = new Font("Segoe UI Semibold", 40f * sc, FontStyle.Bold, GraphicsUnit.Pixel);

                    if (!s.On)
                    {
                        using var offBrush = new SolidBrush(bright);
                        var text = s.Offline ? "Light not connected" : "Desk light off";
                        using var f = new Font("Segoe UI Semibold", (s.Offline ? 24f : 32f) * sc, FontStyle.Bold, GraphicsUnit.Pixel);
                        var size = g.MeasureString(text, f);
                        g.DrawString(text, f, offBrush, (this.Width - size.Width) / 2, (this.Height - size.Height) / 2);
                        return;
                    }

                    // Row 1: brightness
                    this.DrawRow(g, pad, pad, "BRIGHTNESS", $"{s.Brightness}%", s.Focus != PopupFocus.Kelvin, labelFont, bigFont, dim, bright);
                    var barY = pad + 64 * sc;
                    this.DrawBar(g, pad, barY, this.Width - 2 * pad, 8 * sc, s.Brightness / 100f,
                        new LinearGradientBrush(new PointF(pad, 0), new PointF(this.Width - pad, 0), Color.FromArgb(70, 70, 70), Color.FromArgb(255, 236, 170)));

                    // Row 2: colour temperature
                    var row2 = pad + 92 * sc;
                    this.DrawRow(g, pad, row2, "COLOUR TEMPERATURE", $"{s.Kelvin} K", s.Focus == PopupFocus.Kelvin, labelFont, bigFont, dim, bright);
                    var kFrac = (s.Kelvin - s.MinK) / (Single)(s.MaxK - s.MinK);
                    this.DrawBar(g, pad, row2 + 64 * sc, this.Width - 2 * pad, 8 * sc, Math.Clamp(kFrac, 0f, 1f),
                        new LinearGradientBrush(new PointF(pad, 0), new PointF(this.Width - pad, 0), Color.FromArgb(255, 160, 60), Color.FromArgb(170, 205, 255)));
                }
                catch (Exception ex)
                {
                    PluginLog.Warning(ex, "Popup paint failed");
                }
            }

            private void DrawRow(Graphics g, Single x, Single y, String label, String value, Boolean active, Font labelFont, Font bigFont, Color dim, Color bright)
            {
                using var lb = new SolidBrush(active ? Color.FromArgb(255, 200, 90) : dim);
                using var vb = new SolidBrush(active ? bright : dim);
                g.DrawString(label, labelFont, lb, x, y);
                g.DrawString(value, bigFont, vb, x - 3 * this._scale, y + 10 * this._scale);
            }

            private void DrawBar(Graphics g, Single x, Single y, Single w, Single h, Single frac, Brush fill)
            {
                using (fill)
                using (var track = new SolidBrush(Color.FromArgb(55, 55, 60)))
                using (var trackPath = Rounded(new RectangleF(x, y, w, h), h / 2))
                {
                    g.FillPath(track, trackPath);
                    g.SetClip(new RectangleF(x, y - h, w * frac, h * 3));
                    g.FillPath(fill, trackPath);
                    g.ResetClip();
                    using var marker = new SolidBrush(Color.White);
                    var mx = x + w * frac;
                    g.FillEllipse(marker, mx - h, y - h / 2, h * 2, h * 2);
                }
            }

            private static GraphicsPath Rounded(RectangleF r, Single radius)
            {
                var p = new GraphicsPath();
                var d = Math.Max(1f, radius * 2);
                p.AddArc(r.X, r.Y, d, d, 180, 90);
                p.AddArc(r.Right - d, r.Y, d, d, 270, 90);
                p.AddArc(r.Right - d, r.Bottom - d, d, d, 0, 90);
                p.AddArc(r.X, r.Bottom - d, d, d, 90, 90);
                p.CloseFigure();
                return p;
            }

            protected override void Dispose(Boolean disposing)
            {
                if (disposing)
                {
                    this._hide.Dispose();
                }

                base.Dispose(disposing);
            }

            // The window's own DPI: 96 if the host process is DPI-unaware (Windows then scales it),
            // otherwise the DPI of the monitor the window is on.
            private static UInt32 WindowDpi(IntPtr hwnd)
            {
                try
                {
                    var d = GetDpiForWindow(hwnd);
                    return d > 0 ? d : 96;
                }
                catch
                {
                    return 96;
                }
            }

            [DllImport("user32.dll")]
            private static extern Boolean SetWindowPos(IntPtr hWnd, IntPtr after, Int32 x, Int32 y, Int32 cx, Int32 cy, UInt32 flags);

            [DllImport("user32.dll")]
            private static extern Boolean ShowWindow(IntPtr hWnd, Int32 cmd);

            [DllImport("user32.dll")]
            private static extern UInt32 GetDpiForWindow(IntPtr hwnd);
        }
    }
}
