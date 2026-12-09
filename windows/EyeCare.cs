// EyeCare 護眼 (Windows)
//
// 整個螢幕變成深色底、柔和的單色字（綠色或琥珀色），像早期的單色螢幕。
//   - 用 Windows 內建「色彩濾鏡」同一套機制（Magnification API 的全螢幕色彩效果），幾乎不耗效能
//   - 文字反轉「自動」：看目前使用中的視窗，偏亮（白底文件、網頁）→ 反轉成深底亮字；
//     偏暗或中間（深色程式、影片、照片）→ 不反轉，亮度直接對應到顏色深淺
//   - 亮度可調（預設最亮只到 78%）；判斷有遲滯、切換時慢慢換過去，不會一直閃
//   - Ctrl+Alt+E：快速開關
//
// 編譯：build.bat（用 Windows 內建的 .NET Framework 4 編譯器，C# 5）

using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using System.Windows.Forms;
using Microsoft.Win32;

namespace EyeCare
{
    static class Program
    {
        [STAThread]
        static void Main()
        {
            bool created;
            using (var mutex = new Mutex(true, "EyeCare_SingleInstance_jesselin0420", out created))
            {
                if (!created)
                {
                    MessageBox.Show("護眼已經在執行了（右下角的眼睛圖示）。", "EyeCare 護眼");
                    return;
                }
                if (Environment.Is64BitOperatingSystem && !Environment.Is64BitProcess)
                {
                    MessageBox.Show("請用 64 位元方式編譯（用 build.bat 編譯就會是 64 位元）。", "EyeCare 護眼");
                    return;
                }
                Application.EnableVisualStyles();
                Application.SetCompatibleTextRenderingDefault(false);
                Application.Run(new EyeCareApp());
            }
        }
    }

    // ───────────────────────── 設定（HKCU\Software\EyeCare） ─────────────────────────
    static class Settings
    {
        const string KeyPath = @"Software\EyeCare";
        const string RunKeyPath = @"Software\Microsoft\Windows\CurrentVersion\Run";
        const string RunValueName = "EyeCare";

        public static readonly string[] ModeNames = { "關閉", "綠色", "琥珀色" };
        public static readonly Color[] Fg = { Color.Empty, Color.FromArgb(0x33, 0xDD, 0x66), Color.FromArgb(0xFF, 0xB0, 0x00) };
        public static readonly Color[] Bg = { Color.Empty, Color.FromArgb(0x0A, 0x10, 0x0A), Color.FromArgb(0x12, 0x0C, 0x04) };
        public static readonly string[] InvertNames = { "自動（建議）", "全部反轉", "都不反轉" };

        public static float Brightness = 0.78f;  // 最亮的地方到幾成（預設 78%）
        public static readonly int[] BrightLevels = { 40, 50, 60, 70, 78, 85, 100 };
        public const float InvertOn = 0.58f;      // 平均亮度高於這個 → 反轉
        public const float InvertOff = 0.42f;     // 低於這個才換回不反轉（中間不動＝遲滯）

        public static int Mode = 0;               // 0 關閉、1 綠色、2 琥珀色
        public static int LastMode = 1;           // Ctrl+Alt+E 打開時用的顏色
        public static int InvertMode = 0;         // 0 自動、1 全部反轉、2 都不反轉

        public static void Load()
        {
            try
            {
                using (var k = Registry.CurrentUser.OpenSubKey(KeyPath))
                {
                    if (k == null) return;
                    Mode = Convert.ToInt32(k.GetValue("Mode", 0));
                    LastMode = Convert.ToInt32(k.GetValue("LastMode", 1));
                    InvertMode = Convert.ToInt32(k.GetValue("InvertMode", 0));
                    float b;
                    if (float.TryParse(Convert.ToString(k.GetValue("Brightness", "0.78")), System.Globalization.NumberStyles.Float,
                            System.Globalization.CultureInfo.InvariantCulture, out b))
                        Brightness = b;
                }
            }
            catch { }
            if (Mode < 0 || Mode > 2) Mode = 0;
            if (LastMode < 1 || LastMode > 2) LastMode = 1;
            if (InvertMode < 0 || InvertMode > 2) InvertMode = 0;
            Brightness = Math.Max(0.3f, Math.Min(1f, Brightness));
        }

        public static void Save()
        {
            try
            {
                using (var k = Registry.CurrentUser.CreateSubKey(KeyPath))
                {
                    k.SetValue("Mode", Mode, RegistryValueKind.DWord);
                    k.SetValue("LastMode", LastMode, RegistryValueKind.DWord);
                    k.SetValue("InvertMode", InvertMode, RegistryValueKind.DWord);
                    k.SetValue("Brightness", Brightness.ToString(System.Globalization.CultureInfo.InvariantCulture));
                }
            }
            catch { }
        }

        public static bool AutoStart
        {
            get
            {
                try
                {
                    using (var k = Registry.CurrentUser.OpenSubKey(RunKeyPath))
                        return k != null && k.GetValue(RunValueName) != null;
                }
                catch { return false; }
            }
            set
            {
                try
                {
                    using (var k = Registry.CurrentUser.CreateSubKey(RunKeyPath))
                    {
                        if (value) k.SetValue(RunValueName, "\"" + Application.ExecutablePath + "\"");
                        else k.DeleteValue(RunValueName, false);
                    }
                }
                catch { }
            }
        }
    }

    // ───────────────────────── 主程式（右下角圖示） ─────────────────────────
    class EyeCareApp : ApplicationContext
    {
        readonly NotifyIcon tray = new NotifyIcon();
        readonly System.Windows.Forms.Timer checkTimer = new System.Windows.Forms.Timer();
        readonly System.Windows.Forms.Timer fadeTimer = new System.Windows.Forms.Timer();
        readonly HotkeyWindow hotkey;
        readonly bool magOk;
        float invert, invertTarget;
        int appliedMode = -1;
        // 防呆：如果短時間內一直來回切換（例如截圖讀到的是上色後的畫面），先停在目前狀態
        readonly Queue<DateTime> flips = new Queue<DateTime>();
        DateTime lockedUntil = DateTime.MinValue;
        Icon currentIcon;

        public EyeCareApp()
        {
            Settings.Load();
            magOk = Native.MagInitialize();
            if (!magOk)
                MessageBox.Show("無法啟動 Windows 的色彩效果功能（需要 Windows 8 以上）。", "EyeCare 護眼");

            BuildTray();
            hotkey = new HotkeyWindow(Toggle);

            checkTimer.Interval = 1000;
            checkTimer.Tick += delegate { CheckBrightness(false); };
            checkTimer.Start();
            fadeTimer.Interval = 30;
            fadeTimer.Tick += delegate { FadeStep(); };

            Apply();
            if (hotkey.Ok)
                tray.ShowBalloonTip(4000, "EyeCare 護眼", "在這個眼睛圖示上按右鍵選顏色\nCtrl+Alt+E 快速開關", ToolTipIcon.Info);
        }

        void BuildTray()
        {
            var menu = new ContextMenuStrip();
            var bigFont = new Font("Microsoft JhengHei UI", 14f);
            menu.Font = bigFont;

            for (int i = 0; i < Settings.ModeNames.Length; i++)
            {
                int idx = i;
                var item = new ToolStripMenuItem(Settings.ModeNames[i]);
                item.Tag = idx;
                item.Click += delegate { SetMode(idx); };
                menu.Items.Add(item);
            }
            menu.Items.Add(new ToolStripSeparator());

            var invMenu = new ToolStripMenuItem("文字反轉");
            invMenu.DropDown.Font = bigFont;
            for (int i = 0; i < Settings.InvertNames.Length; i++)
            {
                int idx = i;
                var item = new ToolStripMenuItem("　" + Settings.InvertNames[i]);
                item.Tag = idx;
                item.Click += delegate
                {
                    Settings.InvertMode = idx;
                    Settings.Save();
                    lockedUntil = DateTime.MinValue;
                    flips.Clear();
                    Apply();
                };
                invMenu.DropDownItems.Add(item);
            }
            invMenu.DropDownOpening += delegate
            {
                foreach (ToolStripMenuItem it in invMenu.DropDownItems)
                    it.Checked = (int)it.Tag == Settings.InvertMode;
            };
            menu.Items.Add(invMenu);

            var brightMenu = new ToolStripMenuItem("亮度");
            brightMenu.DropDown.Font = bigFont;
            foreach (int level in Settings.BrightLevels)
            {
                int lv = level;
                var item = new ToolStripMenuItem("　" + lv + "%" + (lv == 78 ? "（預設）" : ""));
                item.Tag = lv;
                item.Click += delegate
                {
                    Settings.Brightness = lv / 100f;
                    Settings.Save();
                    SetMatrix();
                    brightMenu.Text = "亮度：" + lv + "%";
                };
                brightMenu.DropDownItems.Add(item);
            }
            brightMenu.DropDownOpening += delegate
            {
                foreach (ToolStripMenuItem it in brightMenu.DropDownItems)
                    it.Checked = Math.Abs((int)it.Tag / 100f - Settings.Brightness) < 0.005f;
            };
            brightMenu.Text = "亮度：" + (int)Math.Round(Settings.Brightness * 100) + "%";
            menu.Items.Add(brightMenu);

            var autoItem = new ToolStripMenuItem("開機時自動啟動");
            autoItem.Click += delegate { Settings.AutoStart = !Settings.AutoStart; };
            menu.Items.Add(autoItem);
            menu.Items.Add(new ToolStripSeparator());
            var exitItem = new ToolStripMenuItem("結束（恢復原本的顏色）");
            exitItem.Click += delegate { ExitThread(); };
            menu.Items.Add(exitItem);

            menu.Opening += delegate
            {
                foreach (ToolStripItem it in menu.Items)
                {
                    var mi = it as ToolStripMenuItem;
                    if (mi != null && mi.Tag is int && mi.OwnerItem == null)
                        mi.Checked = (int)mi.Tag == Settings.Mode;
                }
                autoItem.Checked = Settings.AutoStart;
            };

            tray.ContextMenuStrip = menu;
            tray.MouseClick += (s, e) => { if (e.Button == MouseButtons.Left) Toggle(); };
            tray.Visible = true;
            UpdateTray();
        }

        void SetMode(int mode)
        {
            Settings.Mode = mode;
            if (mode != 0) Settings.LastMode = mode;
            Settings.Save();
            Apply();
        }

        void Toggle()
        {
            SetMode(Settings.Mode == 0 ? Settings.LastMode : 0);
        }

        void Apply()
        {
            bool modeChanged = appliedMode != Settings.Mode;
            appliedMode = Settings.Mode;
            if (Settings.InvertMode == 1) invertTarget = 1f;
            else if (Settings.InvertMode == 2) invertTarget = 0f;
            else CheckBrightness(true);
            if (modeChanged || Settings.InvertMode != 0) invert = invertTarget;   // 直接到位
            else if (invert != invertTarget) fadeTimer.Start();                  // 慢慢換過去
            SetMatrix();
            UpdateTray();
        }

        void UpdateTray()
        {
            int m = Settings.Mode;
            tray.Text = "EyeCare 護眼：" + Settings.ModeNames[m] + "（Ctrl+Alt+E 開關）";
            var old = currentIcon;
            currentIcon = MakeIcon(m == 0 ? Color.Gray : Settings.Fg[m]);
            tray.Icon = currentIcon;
            if (old != null) old.Dispose();
        }

        static Icon MakeIcon(Color c)
        {
            using (var bmp = new Bitmap(32, 32))
            {
                using (var g = Graphics.FromImage(bmp))
                using (var pen = new Pen(c, 3f))
                using (var brush = new SolidBrush(c))
                {
                    g.SmoothingMode = SmoothingMode.AntiAlias;
                    g.Clear(Color.Transparent);
                    using (var path = new GraphicsPath())
                    {
                        path.AddBezier(2, 16, 9, 5, 23, 5, 30, 16);
                        path.AddBezier(30, 16, 23, 27, 9, 27, 2, 16);
                        g.DrawPath(pen, path);
                    }
                    g.FillEllipse(brush, 11, 11, 10, 10);
                }
                IntPtr h = bmp.GetHicon();
                var icon = (Icon)Icon.FromHandle(h).Clone();
                Native.DestroyIcon(h);
                return icon;
            }
        }

        // ── 自動判斷：看使用中的視窗亮不亮 ──
        void CheckBrightness(bool immediate)
        {
            if (Settings.Mode == 0 || Settings.InvertMode != 0) return;
            if (!immediate && DateTime.Now < lockedUntil) return;
            float? b = ForegroundBrightness();
            if (b == null) return;
            float before = invertTarget;
            if (b > Settings.InvertOn) invertTarget = 1f;
            else if (b < Settings.InvertOff) invertTarget = 0f;
            if (immediate || invertTarget == before) return;

            // 20 秒內來回切換 4 次以上 → 先停在目前狀態 1 分鐘
            var now = DateTime.Now;
            flips.Enqueue(now);
            while (flips.Count > 0 && (now - flips.Peek()).TotalSeconds > 20) flips.Dequeue();
            if (flips.Count >= 4)
            {
                lockedUntil = now.AddMinutes(1);
                flips.Clear();
            }
            fadeTimer.Start();
        }

        static float? ForegroundBrightness()
        {
            IntPtr hwnd = Native.GetForegroundWindow();
            if (hwnd == IntPtr.Zero || Native.IsIconic(hwnd)) return null;
            var cls = new StringBuilder(64);
            Native.GetClassName(hwnd, cls, cls.Capacity);
            string name = cls.ToString();
            // 桌面、工作列、開始功能表等：維持目前狀態
            if (name == "Progman" || name == "WorkerW" || name == "Shell_TrayWnd" ||
                name == "Shell_SecondaryTrayWnd" || name == "Windows.UI.Core.CoreWindow")
                return null;
            Native.RECT r;
            if (!Native.GetWindowRect(hwnd, out r)) return null;
            Rectangle rect = Rectangle.FromLTRB(r.Left, r.Top, r.Right, r.Bottom);
            rect.Intersect(SystemInformation.VirtualScreen);
            if (rect.Width < 32 || rect.Height < 32) return null;

            // 視窗裡 3×3 個小方塊的平均亮度
            const int box = 48;
            double sum = 0;
            int n = 0;
            using (var bmp = new Bitmap(box, box, PixelFormat.Format32bppRgb))
            using (var g = Graphics.FromImage(bmp))
            {
                for (int i = 0; i < 3; i++)
                    for (int j = 0; j < 3; j++)
                    {
                        int bw = Math.Min(box, rect.Width), bh = Math.Min(box, rect.Height);
                        int x = rect.Left + (int)((rect.Width - bw) * (i + 0.5) / 3);
                        int y = rect.Top + (int)((rect.Height - bh) * (j + 0.5) / 3);
                        try { g.CopyFromScreen(x, y, 0, 0, new Size(bw, bh), CopyPixelOperation.SourceCopy); }
                        catch { continue; }
                        double s; int c;
                        Average(bmp, bw, bh, out s, out c);
                        sum += s;
                        n += c;
                    }
            }
            return n > 0 ? (float?)(sum / n / 255.0) : null;
        }

        static void Average(Bitmap bmp, int w, int h, out double sum, out int count)
        {
            sum = 0;
            count = 0;
            BitmapData data = bmp.LockBits(new Rectangle(0, 0, bmp.Width, bmp.Height), ImageLockMode.ReadOnly, PixelFormat.Format32bppRgb);
            try
            {
                int stride = Math.Abs(data.Stride);
                var buf = new byte[stride * bmp.Height];
                Marshal.Copy(data.Scan0, buf, 0, buf.Length);
                for (int y = 0; y < h; y += 2)
                    for (int x = 0; x < w; x += 2)
                    {
                        int i = y * stride + x * 4;   // BGRA
                        sum += 0.114 * buf[i] + 0.587 * buf[i + 1] + 0.299 * buf[i + 2];
                        count++;
                    }
            }
            finally { bmp.UnlockBits(data); }
        }

        void FadeStep()
        {
            float step = fadeTimer.Interval / 250f;
            if (invert < invertTarget) invert = Math.Min(invertTarget, invert + step);
            else if (invert > invertTarget) invert = Math.Max(invertTarget, invert - step);
            SetMatrix();
            if (invert == invertTarget) fadeTimer.Stop();
        }

        // 色彩矩陣：亮度 l（反轉時用 1-l）→ 背景色和文字色之間的顏色
        void SetMatrix()
        {
            if (!magOk) return;
            var t = new float[25];
            int mode = Settings.Mode;
            if (mode == 0)
            {
                for (int i = 0; i < 5; i++) t[i * 5 + i] = 1f;   // 原色
            }
            else
            {
                Color fgC = Settings.Fg[mode], bgC = Settings.Bg[mode];
                float k = Settings.Brightness / (Math.Max(fgC.R, Math.Max(fgC.G, fgC.B)) / 255f);
                float[] fg = { fgC.R / 255f * k, fgC.G / 255f * k, fgC.B / 255f * k };
                float[] bg = { bgC.R / 255f, bgC.G / 255f, bgC.B / 255f };
                float[] lum = { 0.299f, 0.587f, 0.114f };
                for (int c = 0; c < 3; c++)
                {
                    float span = fg[c] - bg[c];
                    for (int i = 0; i < 3; i++) t[i * 5 + c] = lum[i] * span * (1f - 2f * invert);
                    t[4 * 5 + c] = bg[c] + span * invert;
                }
                t[3 * 5 + 3] = 1f;
                t[4 * 5 + 4] = 1f;
            }
            var effect = new Native.MAGCOLOREFFECT { transform = t };
            Native.MagSetFullscreenColorEffect(ref effect);
        }

        protected override void ExitThreadCore()
        {
            checkTimer.Stop();
            fadeTimer.Stop();
            hotkey.Dispose();
            if (magOk)
            {
                var id = new float[25];
                for (int i = 0; i < 5; i++) id[i * 5 + i] = 1f;
                var effect = new Native.MAGCOLOREFFECT { transform = id };
                Native.MagSetFullscreenColorEffect(ref effect);
                Native.MagUninitialize();
            }
            tray.Visible = false;
            tray.Dispose();
            base.ExitThreadCore();
        }
    }

    // ───────────────────────── Ctrl+Alt+E 快捷鍵 ─────────────────────────
    class HotkeyWindow : NativeWindow, IDisposable
    {
        const int WM_HOTKEY = 0x0312;
        const uint MOD_ALT = 0x1, MOD_CONTROL = 0x2, MOD_NOREPEAT = 0x4000;
        readonly Action onHotkey;
        public readonly bool Ok;

        public HotkeyWindow(Action onHotkey)
        {
            this.onHotkey = onHotkey;
            CreateHandle(new CreateParams());
            Ok = Native.RegisterHotKey(Handle, 1, MOD_CONTROL | MOD_ALT | MOD_NOREPEAT, (uint)Keys.E);
        }

        protected override void WndProc(ref Message m)
        {
            if (m.Msg == WM_HOTKEY) onHotkey();
            base.WndProc(ref m);
        }

        public void Dispose()
        {
            if (Handle != IntPtr.Zero)
            {
                Native.UnregisterHotKey(Handle, 1);
                DestroyHandle();
            }
        }
    }

    static class Native
    {
        [StructLayout(LayoutKind.Sequential)]
        public struct MAGCOLOREFFECT
        {
            [MarshalAs(UnmanagedType.ByValArray, SizeConst = 25)]
            public float[] transform;
        }

        [StructLayout(LayoutKind.Sequential)]
        public struct RECT { public int Left, Top, Right, Bottom; }

        [DllImport("Magnification.dll")]
        public static extern bool MagInitialize();

        [DllImport("Magnification.dll")]
        public static extern bool MagUninitialize();

        [DllImport("Magnification.dll")]
        public static extern bool MagSetFullscreenColorEffect(ref MAGCOLOREFFECT pEffect);

        [DllImport("user32.dll")]
        public static extern IntPtr GetForegroundWindow();

        [DllImport("user32.dll")]
        public static extern bool IsIconic(IntPtr hWnd);

        [DllImport("user32.dll")]
        public static extern bool GetWindowRect(IntPtr hWnd, out RECT rect);

        [DllImport("user32.dll", CharSet = CharSet.Unicode)]
        public static extern int GetClassName(IntPtr hWnd, StringBuilder name, int max);

        [DllImport("user32.dll")]
        public static extern bool RegisterHotKey(IntPtr hWnd, int id, uint modifiers, uint vk);

        [DllImport("user32.dll")]
        public static extern bool UnregisterHotKey(IntPtr hWnd, int id);

        [DllImport("user32.dll")]
        public static extern bool DestroyIcon(IntPtr hIcon);
    }
}
