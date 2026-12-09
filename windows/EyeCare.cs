// EyeCare 護眼 (Windows)
//
// 整個螢幕變成深色底、柔和的單色字（綠色或琥珀色），像早期的單色螢幕。
//   - 用 Windows 內建「色彩濾鏡」同一套機制（Magnification API 的全螢幕色彩效果），幾乎不耗效能
//   - 文字反轉「自動」：看目前使用中的視窗，偏亮（白底文件、網頁）→ 反轉成深底亮字；
//     偏暗或中間（深色程式、影片、照片）→ 不反轉，亮度直接對應到顏色深淺
//     （Windows 的全螢幕色彩效果只能整個畫面一起換，沒辦法只反轉部分區塊）
//   - 亮度可調（預設最亮只到 78%）；判斷有遲滯、要連續兩次一樣才切換、慢慢換過去，不會一直閃
//   - 顏色：內建綠色、琥珀色，另外可以用調色盤新增自訂顏色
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

        // 顏色清單：0＝關閉、1＝綠色、2＝琥珀色（內建，固定不動），3 以後＝自訂顏色
        public const int FirstCustom = 3;
        public static readonly List<ColorMode> Modes = new List<ColorMode>();
        public static readonly List<ColorMode> Custom = new List<ColorMode>();
        public static readonly string[] InvertNames = { "自動（建議）", "全部反轉", "都不反轉" };

        public static float Brightness = 0.78f;  // 最亮的地方到幾成（預設 78%）
        public static readonly int[] BrightLevels = { 40, 50, 60, 70, 78, 85, 100 };
        public const float InvertOn = 0.58f;      // 平均亮度高於這個 → 反轉
        public const float InvertOff = 0.42f;     // 低於這個才換回不反轉（中間不動＝遲滯）

        public static int Mode = 0;               // 0 關閉、1 綠色、2 琥珀色、3 以後自訂
        public static int LastMode = 1;           // Ctrl+Alt+E 打開時用的顏色
        public static int InvertMode = 0;         // 0 自動、1 全部反轉、2 都不反轉

        public static void Load()
        {
            try
            {
                using (var k = Registry.CurrentUser.OpenSubKey(KeyPath))
                {
                    if (k == null) { RebuildModes(); return; }
                    var custom = k.GetValue("CustomColors") as string[];
                    if (custom != null)
                        foreach (string entry in custom)
                        {
                            ColorMode c = ColorMode.Parse(entry);
                            if (c != null) Custom.Add(c);
                        }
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
            RebuildModes();
            if (Mode < 0 || Mode >= Modes.Count) Mode = 0;
            if (LastMode < 1 || LastMode >= Modes.Count) LastMode = 1;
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
                    var custom = new string[Custom.Count];
                    for (int i = 0; i < Custom.Count; i++) custom[i] = Custom[i].ToEntry();
                    k.SetValue("CustomColors", custom, RegistryValueKind.MultiString);
                }
            }
            catch { }
        }

        public static void RebuildModes()
        {
            Modes.Clear();
            Modes.Add(null);
            Modes.Add(new ColorMode("綠色", Color.FromArgb(0x33, 0xDD, 0x66), Color.FromArgb(0x0A, 0x10, 0x0A)));
            Modes.Add(new ColorMode("琥珀色", Color.FromArgb(0xFF, 0xB0, 0x00), Color.FromArgb(0x12, 0x0C, 0x04)));
            Modes.AddRange(Custom);
            if (Mode >= Modes.Count) Mode = 1;
            if (LastMode >= Modes.Count) LastMode = 1;
        }

        public static string ModeName(int mode)
        {
            return mode == 0 || mode >= Modes.Count ? "關閉" : Modes[mode].Name;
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

    // 一個顏色：名稱、字色、底色。存成「名稱|#RRGGBB|#RRGGBB」
    class ColorMode
    {
        public string Name;
        public Color Fg, Bg;

        public ColorMode(string name, Color fg, Color bg)
        {
            Name = name;
            Fg = fg;
            Bg = bg;
        }

        public static ColorMode Parse(string entry)
        {
            if (entry == null) return null;
            string[] p = entry.Split('|');
            if (p.Length < 3) return null;
            Color fg, bg;
            if (!TryHex(p[1], out fg) || !TryHex(p[2], out bg)) return null;
            if (Math.Max(fg.R, Math.Max(fg.G, fg.B)) == 0) return null;
            return new ColorMode(p[0].Trim().Length > 0 ? p[0].Trim() : "自訂", fg, bg);
        }

        public string ToEntry()
        {
            return Name.Replace("|", " ") + "|" + Hex(Fg) + "|" + Hex(Bg);
        }

        public static string Hex(Color c)
        {
            return "#" + c.R.ToString("X2") + c.G.ToString("X2") + c.B.ToString("X2");
        }

        static bool TryHex(string s, out Color c)
        {
            c = Color.Empty;
            s = (s ?? "").Trim().TrimStart('#');
            int v;
            if (s.Length != 6 || !int.TryParse(s, System.Globalization.NumberStyles.HexNumber, null, out v)) return false;
            c = Color.FromArgb((v >> 16) & 255, (v >> 8) & 255, v & 255);
            return true;
        }

        // 選了字色以後，自動配一個很深的同色系底色
        public static Color DarkVersion(Color fg)
        {
            const float k = 0.07f;
            return Color.FromArgb((int)Math.Round(fg.R * k), (int)Math.Round(fg.G * k), (int)Math.Round(fg.B * k));
        }

        // 選單和清單用的小色塊：底色上寫一個字色的「字」
        public Bitmap Swatch(int w, int h)
        {
            var bmp = new Bitmap(w, h);
            using (var g = Graphics.FromImage(bmp))
            using (var bgBrush = new SolidBrush(Bg))
            using (var fgBrush = new SolidBrush(Fg))
            using (var font = new Font("Microsoft JhengHei UI", h * 0.5f, FontStyle.Bold, GraphicsUnit.Pixel))
            {
                g.SmoothingMode = SmoothingMode.AntiAlias;
                g.TextRenderingHint = System.Drawing.Text.TextRenderingHint.AntiAliasGridFit;
                g.FillRectangle(bgBrush, 0, 0, w, h);
                var fmt = new StringFormat { Alignment = StringAlignment.Center, LineAlignment = StringAlignment.Center };
                g.DrawString("字", font, fgBrush, new RectangleF(0, 0, w, h), fmt);
            }
            return bmp;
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
        // 自動判斷：新的結果要連續兩次一樣才切換
        float pendingTarget = -1f;
        int pendingCount;
        // 上一個量過的「真正在用的」視窗（打開選單時用它，不量選單本身）
        IntPtr lastWindow = IntPtr.Zero;
        readonly List<ToolStripItem> modeItems = new List<ToolStripItem>();
        ContextMenuStrip menu;
        Font bigFont;
        ColorsForm colorsForm;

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
            menu = new ContextMenuStrip();
            bigFont = new Font("Microsoft JhengHei UI", 14f);
            menu.Font = bigFont;
            menu.ImageScalingSize = new Size(32, 24);

            // 顏色清單放最上面，每次打開選單時重新產生（自訂顏色可能改過）
            var colorsItem = new ToolStripMenuItem("自訂顏色…");
            colorsItem.Click += delegate { ShowColorsForm(); };
            menu.Items.Add(colorsItem);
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
                    pendingCount = 0;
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
                RebuildModeItems();
                autoItem.Checked = Settings.AutoStart;
            };
            RebuildModeItems();

            tray.ContextMenuStrip = menu;
            tray.MouseClick += (s, e) => { if (e.Button == MouseButtons.Left) Toggle(); };
            tray.Visible = true;
            UpdateTray();
        }

        void RebuildModeItems()
        {
            foreach (ToolStripItem it in modeItems)
            {
                menu.Items.Remove(it);
                if (it.Image != null) it.Image.Dispose();
                it.Dispose();
            }
            modeItems.Clear();
            for (int i = 0; i < Settings.Modes.Count; i++)
            {
                int idx = i;
                var item = new ToolStripMenuItem(Settings.ModeName(i));
                if (Settings.Modes[i] != null) item.Image = Settings.Modes[i].Swatch(32, 24);
                item.Checked = i == Settings.Mode;
                item.Click += delegate { SetMode(idx); };
                menu.Items.Insert(i, item);
                modeItems.Add(item);
            }
        }

        void ShowColorsForm()
        {
            if (colorsForm == null || colorsForm.IsDisposed)
                colorsForm = new ColorsForm(this);
            colorsForm.Show();
            colorsForm.Activate();
        }

        // 自訂顏色改了（ColorsForm 呼叫）
        public void ColorsChanged(int selectMode)
        {
            Settings.RebuildModes();
            if (selectMode > 0 && selectMode < Settings.Modes.Count) SetMode(selectMode);
            else { Settings.Save(); Apply(); }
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
            pendingCount = 0;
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
            string text = "EyeCare 護眼：" + Settings.ModeName(m) + "（Ctrl+Alt+E 開關）";
            tray.Text = text.Length > 63 ? text.Substring(0, 63) : text;
            var old = currentIcon;
            currentIcon = MakeIcon(m == 0 || m >= Settings.Modes.Count ? Color.Gray : Settings.Modes[m].Fg);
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
            if (immediate)
            {
                // 剛打開或剛切回「自動」：不用遲滯，直接看偏亮還是偏暗
                invertTarget = b > 0.5f ? 1f : 0f;
                return;
            }
            float want = invertTarget;
            if (b > Settings.InvertOn) want = 1f;
            else if (b < Settings.InvertOff) want = 0f;
            if (want == invertTarget) { pendingCount = 0; return; }
            // 要連續兩次都是新的結果才切換（避免捲動、跳出小視窗時閃一下）
            if (want != pendingTarget) { pendingTarget = want; pendingCount = 0; }
            if (++pendingCount < 2) return;
            pendingCount = 0;
            invertTarget = want;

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

        // 不拿來判斷的視窗：桌面、工作列、開始功能表、右鍵選單、提示框、切換視窗畫面等
        static readonly HashSet<string> SkipClasses = new HashSet<string> {
            "Progman", "WorkerW", "Shell_TrayWnd", "Shell_SecondaryTrayWnd", "Windows.UI.Core.CoreWindow",
            "#32768", "tooltips_class32", "NotifyIconOverflowWindow", "TopLevelWindowForOverflowXamlIsland",
            "Xaml_WindowedPopupClass", "ForegroundStaging", "MultitaskingViewFrame", "TaskSwitcherWnd",
            "XamlExplorerHostIslandWindow", "SysShadow", "DropDown",
        };

        // 目前使用中的視窗；如果是選單、EyeCare 自己的視窗等，就用上一個量過的視窗
        IntPtr ActiveWindow()
        {
            IntPtr hwnd = Native.GetForegroundWindow();
            bool usable = hwnd != IntPtr.Zero;
            if (usable)
            {
                uint pid;
                Native.GetWindowThreadProcessId(hwnd, out pid);
                var cls = new StringBuilder(64);
                Native.GetClassName(hwnd, cls, cls.Capacity);
                if (pid == (uint)System.Diagnostics.Process.GetCurrentProcess().Id || SkipClasses.Contains(cls.ToString()))
                    usable = false;
            }
            if (usable)
            {
                lastWindow = hwnd;
                return hwnd;
            }
            if (lastWindow != IntPtr.Zero && Native.IsWindow(lastWindow) && Native.IsWindowVisible(lastWindow))
                return lastWindow;
            return IntPtr.Zero;
        }

        float? ForegroundBrightness()
        {
            IntPtr hwnd = ActiveWindow();
            if (hwnd == IntPtr.Zero || Native.IsIconic(hwnd)) return null;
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
            float step = fadeTimer.Interval / 600f;   // 0.6 秒慢慢換過去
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
                if (mode >= Settings.Modes.Count) mode = 1;
                Color fgC = Settings.Modes[mode].Fg, bgC = Settings.Modes[mode].Bg;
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
            if (colorsForm != null && !colorsForm.IsDisposed) colorsForm.Dispose();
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

    // ───────────────────────── 自訂顏色視窗 ─────────────────────────
    class ColorsForm : Form
    {
        readonly EyeCareApp app;
        readonly ListBox list = new ListBox();
        readonly TextBox nameBox = new TextBox();
        readonly Button fgButton = new Button(), bgButton = new Button(), deleteButton = new Button();
        bool loading;

        public ColorsForm(EyeCareApp app)
        {
            this.app = app;
            Text = "EyeCare 護眼：自訂顏色";
            Font = new Font("Microsoft JhengHei UI", 12f);
            FormBorderStyle = FormBorderStyle.FixedDialog;
            MaximizeBox = false;
            MinimizeBox = false;
            StartPosition = FormStartPosition.CenterScreen;
            ShowInTaskbar = true;
            AutoScaleMode = AutoScaleMode.Dpi;
            ClientSize = new Size(560, 400);

            var note = new Label
            {
                Text = "內建的「綠色」「琥珀色」固定不動。這裡可以新增自己的顏色：\n" +
                       "選字色時會自動配一個同色系的深底色，之後也可以自己改。",
                Location = new Point(16, 12),
                Size = new Size(530, 52),
            };
            Controls.Add(note);

            list.Location = new Point(16, 72);
            list.Size = new Size(260, 300);
            list.DrawMode = DrawMode.OwnerDrawFixed;
            list.ItemHeight = 36;
            list.DrawItem += DrawListItem;
            list.SelectedIndexChanged += delegate { ShowSelected(); };
            Controls.Add(list);

            int x = 292, y = 72;
            var add = MakeButton("＋ 新增顏色…", x, y);
            add.Click += delegate { AddColor(); };
            y += 56;
            Controls.Add(new Label { Text = "名稱", Location = new Point(x, y + 4), AutoSize = true });
            nameBox.Location = new Point(x + 60, y);
            nameBox.Width = 190;
            nameBox.TextChanged += delegate { if (!loading) Change(c => c.Name = nameBox.Text.Trim().Length > 0 ? nameBox.Text.Trim() : "自訂"); };
            Controls.Add(nameBox);
            y += 48;
            fgButton.Location = new Point(x, y);
            fgButton.Size = new Size(250, 40);
            fgButton.Click += delegate { PickFg(); };
            Controls.Add(fgButton);
            y += 48;
            bgButton.Location = new Point(x, y);
            bgButton.Size = new Size(250, 40);
            bgButton.Click += delegate { PickBg(); };
            Controls.Add(bgButton);
            y += 64;
            deleteButton.Text = "刪除這個顏色";
            deleteButton.Location = new Point(x, y);
            deleteButton.Size = new Size(250, 40);
            deleteButton.Click += delegate { DeleteColor(); };
            Controls.Add(deleteButton);
            var close = MakeButton("關閉", x, 332);
            close.Click += delegate { Close(); };

            Reload(0);
        }

        Button MakeButton(string text, int x, int y)
        {
            var b = new Button { Text = text, Location = new Point(x, y), Size = new Size(250, 40) };
            Controls.Add(b);
            return b;
        }

        void DrawListItem(object sender, DrawItemEventArgs e)
        {
            e.DrawBackground();
            if (e.Index < 0 || e.Index >= Settings.Custom.Count) return;
            ColorMode c = Settings.Custom[e.Index];
            using (var sw = c.Swatch(44, 28))
                e.Graphics.DrawImage(sw, e.Bounds.Left + 4, e.Bounds.Top + 4);
            TextRenderer.DrawText(e.Graphics, c.Name, Font, new Point(e.Bounds.Left + 56, e.Bounds.Top + 6), e.ForeColor);
            e.DrawFocusRectangle();
        }

        void Reload(int select)
        {
            loading = true;
            list.Items.Clear();
            foreach (ColorMode c in Settings.Custom) list.Items.Add(c.Name);
            if (select >= 0 && select < list.Items.Count) list.SelectedIndex = select;
            loading = false;
            ShowSelected();
        }

        ColorMode Selected
        {
            get { return list.SelectedIndex >= 0 && list.SelectedIndex < Settings.Custom.Count ? Settings.Custom[list.SelectedIndex] : null; }
        }

        void ShowSelected()
        {
            ColorMode c = Selected;
            bool has = c != null;
            nameBox.Enabled = fgButton.Enabled = bgButton.Enabled = deleteButton.Enabled = has;
            loading = true;
            nameBox.Text = has ? c.Name : "";
            loading = false;
            ShowButtons();
        }

        void ShowButtons()
        {
            ColorMode c = Selected;
            bool has = c != null;
            fgButton.Text = has ? "字色 " + ColorMode.Hex(c.Fg) + "…" : "字色…";
            bgButton.Text = has ? "底色 " + ColorMode.Hex(c.Bg) + "…" : "底色…";
            fgButton.BackColor = has ? c.Fg : SystemColors.Control;
            fgButton.ForeColor = has ? c.Bg : SystemColors.ControlText;
            bgButton.BackColor = has ? c.Bg : SystemColors.Control;
            bgButton.ForeColor = has ? c.Fg : SystemColors.ControlText;
        }

        bool Pick(Color start, out Color result)
        {
            using (var dlg = new ColorDialog { Color = start, FullOpen = true, AnyColor = true })
            {
                bool ok = dlg.ShowDialog(this) == DialogResult.OK;
                result = dlg.Color;
                return ok;
            }
        }

        void AddColor()
        {
            Color fg;
            if (!Pick(Color.FromArgb(0x66, 0xAA, 0xFF), out fg)) return;
            if (Math.Max(fg.R, Math.Max(fg.G, fg.B)) == 0) fg = Color.FromArgb(0x40, 0x40, 0x40);
            Settings.Custom.Add(new ColorMode("自訂 " + (Settings.Custom.Count + 1), fg, ColorMode.DarkVersion(fg)));
            int idx = Settings.Custom.Count - 1;
            Reload(idx);
            app.ColorsChanged(Settings.FirstCustom + idx);   // 新的顏色馬上用上，方便看效果
        }

        void PickFg()
        {
            ColorMode c = Selected;
            Color fg;
            if (c == null || !Pick(c.Fg, out fg)) return;
            if (Math.Max(fg.R, Math.Max(fg.G, fg.B)) == 0) fg = Color.FromArgb(0x40, 0x40, 0x40);
            // 底色還是上一個字色自動配的 → 跟著換
            bool autoBg = c.Bg.ToArgb() == ColorMode.DarkVersion(c.Fg).ToArgb();
            Change(x => { x.Fg = fg; if (autoBg) x.Bg = ColorMode.DarkVersion(fg); });
        }

        void PickBg()
        {
            ColorMode c = Selected;
            Color bg;
            if (c == null || !Pick(c.Bg, out bg)) return;
            Change(x => x.Bg = bg);
        }

        void Change(Action<ColorMode> edit)
        {
            ColorMode c = Selected;
            if (c == null) return;
            edit(c);
            int idx = list.SelectedIndex;
            list.Invalidate();
            ShowButtons();   // 不重設名稱欄，免得打字時游標亂跳
            app.ColorsChanged(Settings.Mode == Settings.FirstCustom + idx ? Settings.Mode : -1);
        }

        void DeleteColor()
        {
            int idx = list.SelectedIndex;
            if (idx < 0) return;
            int removed = Settings.FirstCustom + idx;
            Settings.Custom.RemoveAt(idx);
            // 正在用的顏色往前移，或被刪掉了就改回綠色
            if (Settings.Mode == removed) Settings.Mode = 1;
            else if (Settings.Mode > removed) Settings.Mode--;
            if (Settings.LastMode == removed) Settings.LastMode = 1;
            else if (Settings.LastMode > removed) Settings.LastMode--;
            Reload(Math.Min(idx, Settings.Custom.Count - 1));
            app.ColorsChanged(-1);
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

        [DllImport("user32.dll")]
        public static extern uint GetWindowThreadProcessId(IntPtr hWnd, out uint processId);

        [DllImport("user32.dll")]
        public static extern bool IsWindow(IntPtr hWnd);

        [DllImport("user32.dll")]
        public static extern bool IsWindowVisible(IntPtr hWnd);
    }
}
