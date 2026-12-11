// EyeCare 護眼 (Windows)
//
// 整個螢幕變成深色底、柔和的單色字（綠色或琥珀色），像早期的單色螢幕。
//   - 用 Windows 內建「色彩濾鏡」同一套機制（Magnification API 的全螢幕色彩效果），幾乎不耗效能
//   - 文字反轉「自動」：看目前使用中的視窗，淺色面積超過三成（白底文件、網頁）→ 反轉成深底亮字；
//     偏暗或中間（深色程式、影片、照片）→ 不反轉，亮度直接對應到顏色深淺
//     （Windows 的全螢幕色彩效果只能整個畫面一起換；個別區塊要反過來用 Ctrl+Alt+R）
//   - 亮度、對比可調（亮度預設最亮只到 78%，對比預設 100%＝原本）；判斷有遲滯、要連續兩次一樣才切換、慢慢換過去，不會一直閃
//   - 顏色：內建綠色、琥珀色，另外可以用調色盤新增自訂顏色
//   - Ctrl+Alt+E：快速開關
//   - Ctrl+Alt+R：框一個方塊，滑鼠移進方塊時整個螢幕暫時恢復彩色（看照片用；幾乎不耗效能）
//     「一塊一塊判斷」（顯示卡）模式下跟 Ubuntu 一樣：方塊裡直接是彩色，被別的視窗蓋住的部分照樣上色
//     Ctrl+Alt+I：框一個方塊，方塊裡反轉成深底亮字（每秒重抓畫面 30 次，方塊越大越耗 CPU）
//     方塊跟著視窗走，點一下已選的方塊就拿掉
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
        // 文字反轉：0 自動（整個螢幕一起換）、1 全部反轉、2 都不反轉、3 自動（一塊一塊判斷，用顯示卡）
        public static readonly string[] InvertNames = { "自動：整個螢幕一起換（最省資源）", "全部反轉", "都不反轉", "自動：一塊一塊判斷（像 Ubuntu，用顯示卡）" };
        public static readonly int[] InvertMenuOrder = { 3, 0, 1, 2 };

        public static float Brightness = 0.78f;  // 最亮的地方到幾成（預設 78%）
        public static readonly int[] BrightLevels = { 40, 50, 60, 70, 78, 85, 100 };
        public static float Contrast = 1f;       // 對比：1＝原本；大於 1 亮的更亮、暗的更暗
        public static readonly int[] ContrastLevels = { 60, 80, 100, 120, 140, 170, 200 };
        // 自動判斷看的是「前景視窗裡淺色的面積佔幾成」
        // 淺色面積超過幾 % → 整個反轉；低於它的一半才換回不反轉（中間不動＝遲滯）
        public static int LightPercent = 30;
        public static readonly int[] LightLevels = { 10, 20, 30, 40, 50, 60, 70 };
        public static float InvertOn { get { return LightPercent / 100f; } }
        public static float InvertOff { get { return LightPercent / 200f; } }
        // 反應時間：判斷結果要連續幾秒都一樣才切換（太短的話捲動、跳出小視窗時會閃）
        public static int ReactSeconds = 2;
        public static readonly int[] ReactLevels = { 1, 2, 3, 5, 10 };

        public static int Mode = 0;               // 0 關閉、1 綠色、2 琥珀色、3 以後自訂
        public static int LastMode = 1;           // Ctrl+Alt+E 打開時用的顏色
        public static int InvertMode = 0;         // 見 InvertNames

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
                    if (float.TryParse(Convert.ToString(k.GetValue("Contrast", "1")), System.Globalization.NumberStyles.Float,
                            System.Globalization.CultureInfo.InvariantCulture, out b))
                        Contrast = b;
                    LightPercent = Convert.ToInt32(k.GetValue("LightPercent", 30));
                    ReactSeconds = Convert.ToInt32(k.GetValue("ReactSeconds", 2));
                }
            }
            catch { }
            RebuildModes();
            if (Mode < 0 || Mode >= Modes.Count) Mode = 0;
            if (LastMode < 1 || LastMode >= Modes.Count) LastMode = 1;
            if (InvertMode < 0 || InvertMode > 3) InvertMode = 0;
            Brightness = Math.Max(0.3f, Math.Min(1f, Brightness));
            Contrast = Math.Max(0.5f, Math.Min(2f, Contrast));
            LightPercent = Math.Max(5, Math.Min(90, LightPercent));
            ReactSeconds = Math.Max(1, Math.Min(30, ReactSeconds));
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
                    k.SetValue("Contrast", Contrast.ToString(System.Globalization.CultureInfo.InvariantCulture));
                    k.SetValue("LightPercent", LightPercent, RegistryValueKind.DWord);
                    k.SetValue("ReactSeconds", ReactSeconds, RegistryValueKind.DWord);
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
        readonly RegionManager regions = new RegionManager();
        RegionPicker picker;
        bool colorHover;   // 滑鼠在「恢復彩色」的框裡：整個螢幕暫時恢復彩色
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
        // 系統面板（通知中心、行事曆、開始、快速設定）打開中：照 Windows 的淺色／深色模式決定，關掉再換回原本
        bool inShell;
        float beforeShell;
        // 自動判斷現在看到什麼（滑鼠移到眼睛圖示上就看得到，方便確認有沒有在判斷）
        string autoStatus;
        string lastStatus;
        void SetStatus(string st)
        {
            autoStatus = st;
            if (st != lastStatus) { lastStatus = st; UpdateTray(); }
        }
        readonly Native.WinEventProc foregroundProc;
        IntPtr foregroundHook = IntPtr.Zero;
        // 文字反轉「一塊一塊判斷」：用顯示卡（GpuOverlay.cs）
        GpuOverlay gpu;
        bool gpuBroken;                 // 這次執行中失敗過：先改用「整個螢幕一起換」
        volatile bool displayChanged;   // 螢幕排列、解析度變了：顯示卡模式要重來
        string gpuSig;
        bool gpuDraws;                  // 顯示卡模式已經畫出畫面：上色也由它做，全螢幕色彩效果關掉
        int gpuTicks;
        readonly System.Windows.Forms.Timer gpuTimer = new System.Windows.Forms.Timer { Interval = 250 };
        readonly EventHandler displayHandler;

        // 實際用的反轉方式：顯示卡模式失敗過的話當成「整個螢幕一起換」
        int InvMode { get { return Settings.InvertMode == 3 && gpuBroken ? 0 : Settings.InvertMode; } }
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
            gpuTimer.Tick += delegate { GpuTick(); };
            displayHandler = delegate { displayChanged = true; };
            SystemEvents.DisplaySettingsChanged += displayHandler;
            hotkey = new HotkeyWindow(Toggle, PickRegion);
            regions.HoverChanged += delegate(bool h) { colorHover = h; SetMatrix(); };

            checkTimer.Interval = 1000;
            checkTimer.Tick += delegate { CheckShellPanel(); CheckBrightness(false); };
            checkTimer.Start();
            fadeTimer.Interval = 30;
            fadeTimer.Tick += delegate { FadeStep(); };
            // 使用中的視窗一換就馬上看是不是系統面板（不用等每秒一次的檢查）
            foregroundProc = delegate { CheckShellPanel(); };
            foregroundHook = Native.SetWinEventHook(Native.EVENT_SYSTEM_FOREGROUND, Native.EVENT_SYSTEM_FOREGROUND,
                IntPtr.Zero, foregroundProc, 0, 0, Native.WINEVENT_OUTOFCONTEXT);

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
            foreach (int i in Settings.InvertMenuOrder)
            {
                int idx = i;
                var item = new ToolStripMenuItem("　" + Settings.InvertNames[i]);
                item.Tag = idx;
                item.Click += delegate
                {
                    Settings.InvertMode = idx;
                    if (idx == 3) gpuBroken = false;   // 再選一次＝再試一次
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

            var contrastMenu = new ToolStripMenuItem("對比");
            contrastMenu.DropDown.Font = bigFont;
            foreach (int level in Settings.ContrastLevels)
            {
                int lv = level;
                var item = new ToolStripMenuItem("　" + lv + "%" + (lv == 100 ? "（原本）" : ""));
                item.Tag = lv;
                item.Click += delegate
                {
                    Settings.Contrast = lv / 100f;
                    Settings.Save();
                    SetMatrix();
                    contrastMenu.Text = "對比：" + lv + "%";
                };
                contrastMenu.DropDownItems.Add(item);
            }
            contrastMenu.DropDownOpening += delegate
            {
                foreach (ToolStripMenuItem it in contrastMenu.DropDownItems)
                    it.Checked = Math.Abs((int)it.Tag / 100f - Settings.Contrast) < 0.005f;
            };
            contrastMenu.Text = "對比：" + (int)Math.Round(Settings.Contrast * 100) + "%";
            menu.Items.Add(contrastMenu);

            // 自動反轉的判斷：淺色面積多少才反轉、要持續多久才切換
            var lightMenu = new ToolStripMenuItem();
            lightMenu.DropDown.Font = bigFont;
            foreach (int level in Settings.LightLevels)
            {
                int lv = level;
                var item = new ToolStripMenuItem("　" + lv + "% 以上" + (lv == 30 ? "（預設）" : lv <= 20 ? "（比較容易反轉）" : lv >= 50 ? "（白色要很多才反轉）" : ""));
                item.Tag = lv;
                item.Click += delegate
                {
                    Settings.LightPercent = lv;
                    Settings.Save();
                    pendingCount = 0;
                    lightMenu.Text = "自動反轉：淺色面積 " + lv + "% 以上";
                };
                lightMenu.DropDownItems.Add(item);
            }
            lightMenu.DropDownOpening += delegate
            {
                foreach (ToolStripMenuItem it in lightMenu.DropDownItems) it.Checked = (int)it.Tag == Settings.LightPercent;
            };
            lightMenu.Text = "自動反轉：淺色面積 " + Settings.LightPercent + "% 以上";
            menu.Items.Add(lightMenu);

            var reactMenu = new ToolStripMenuItem();
            reactMenu.DropDown.Font = bigFont;
            foreach (int level in Settings.ReactLevels)
            {
                int lv = level;
                var item = new ToolStripMenuItem("　" + lv + " 秒" + (lv == 2 ? "（預設）" : lv == 1 ? "（最快，可能比較常閃）" : ""));
                item.Tag = lv;
                item.Click += delegate
                {
                    Settings.ReactSeconds = lv;
                    Settings.Save();
                    pendingCount = 0;
                    reactMenu.Text = "自動反轉：反應時間 " + lv + " 秒";
                };
                reactMenu.DropDownItems.Add(item);
            }
            reactMenu.DropDownOpening += delegate
            {
                foreach (ToolStripMenuItem it in reactMenu.DropDownItems) it.Checked = (int)it.Tag == Settings.ReactSeconds;
            };
            reactMenu.Text = "自動反轉：反應時間 " + Settings.ReactSeconds + " 秒";
            menu.Items.Add(reactMenu);

            var colorItem = new ToolStripMenuItem("框選恢復彩色…　Ctrl+Alt+R");
            colorItem.Click += delegate { PickRegion(true); };
            menu.Items.Add(colorItem);
            var invertItem = new ToolStripMenuItem("框選反轉…　Ctrl+Alt+I");
            invertItem.Click += delegate { PickRegion(false); };
            menu.Items.Add(invertItem);
            var clearItem = new ToolStripMenuItem("清除所有區塊");
            clearItem.Click += delegate { regions.Clear(); };
            menu.Items.Add(clearItem);
            menu.Items.Add(new ToolStripSeparator());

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
                clearItem.Enabled = regions.Count > 0;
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

        // ── 選取區塊 ──
        void PickRegion(bool colorKind)
        {
            if (picker != null) return;
            if (Settings.Mode == 0 || !magOk)
            {
                tray.ShowBalloonTip(3000, "EyeCare 護眼", "護眼關著的時候不能選區塊，請先按 Ctrl+Alt+E 打開", ToolTipIcon.Info);
                return;
            }
            using (new DpiScope())   // 用實際像素座標建立，縮放 125%、150% 時位置才對
            {
                picker = new RegionPicker(colorKind, gpu != null);
                picker.FormClosed += delegate
                {
                    var p = picker;
                    picker = null;
                    p.Dispose();
                    if (p.Result.HasValue)
                    {
                        if (!regions.Add(p.Result.Value, p.ColorKind))
                            tray.ShowBalloonTip(3000, "EyeCare 護眼", "方塊要拉在程式視窗上（最多 " + RegionManager.Max + " 個區塊）", ToolTipIcon.Info);
                    }
                    else if (p.ClickPoint.HasValue)
                    {
                        regions.RemoveAt(p.ClickPoint.Value);
                    }
                };
                picker.Show();
                picker.Activate();
            }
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
            UpdateGpu();
            if (InvMode == 1) invertTarget = 1f;
            else if (InvMode == 2 || InvMode == 3) invertTarget = 0f;   // 3：反轉由顯示卡一塊一塊做
            else CheckBrightness(true);
            if (modeChanged || InvMode != 0) invert = invertTarget;   // 直接到位
            else if (invert != invertTarget) fadeTimer.Start();                  // 慢慢換過去
            SetMatrix();
            regions.Enabled = Settings.Mode != 0 && magOk;
            UpdateTray();
        }

        void UpdateTray()
        {
            int m = Settings.Mode;
            string text = "EyeCare 護眼：" + Settings.ModeName(m) + "（Ctrl+Alt+E 開關）";
            if (m != 0 && autoStatus != null) text = "EyeCare：" + Settings.ModeName(m) + "\n" + autoStatus;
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
            if (Settings.Mode == 0) return;
            if (InvMode == 3) { SetStatus("一塊一塊判斷中（用顯示卡）"); return; }
            if (InvMode != 0) { SetStatus("文字反轉不是「自動」"); return; }
            if (inShell && !immediate)
            {
                // 系統面板（例如收著眼睛圖示的「^」面板）在前面時，也順便顯示上一個程式視窗量到多少
                float? pb = ForegroundBrightness();
                SetStatus("系統面板中；上一個視窗" + (pb == null ? "量不到（" + measuredClass + "）"
                    : "淺色 " + (int)Math.Round(pb.Value * 100) + "%（" + measuredClass + "）"));
                return;
            }
            if (!immediate && DateTime.Now < lockedUntil) { SetStatus("切換太頻繁，暫停 1 分鐘"); return; }
            float? b = ForegroundBrightness();
            if (b == null) { SetStatus("量不到使用中的視窗（" + measuredClass + "）"); return; }
            SetStatus("淺色面積 " + (int)Math.Round(b.Value * 100) + "%（" + measuredClass + "）" +
                (invertTarget >= 0.5f ? " 反轉" : " 不反轉"));
            if (immediate)
            {
                // 剛打開或剛切回「自動」：不用遲滯，直接看偏亮還是偏暗
                invertTarget = b > (Settings.InvertOn + Settings.InvertOff) / 2 ? 1f : 0f;
                return;
            }
            float want = invertTarget;
            if (b > Settings.InvertOn) want = 1f;
            else if (b < Settings.InvertOff) want = 0f;
            if (want == invertTarget) { pendingCount = 0; return; }
            // 要連續兩次都是新的結果才切換（避免捲動、跳出小視窗時閃一下）
            if (want != pendingTarget) { pendingTarget = want; pendingCount = 0; }
            if (++pendingCount < Settings.ReactSeconds) return;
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

        // 系統面板：通知中心、行事曆、開始功能表、搜尋、快速設定、工作列溢位區
        // 這些的顏色跟著 Windows 的「淺色／深色模式」，而且是半透明的，截圖量亮度不準 → 直接看設定
        static readonly HashSet<string> ShellPanelClasses = new HashSet<string> {
            "Windows.UI.Core.CoreWindow", "ControlCenterWindow", "TopLevelWindowForOverflowXamlIsland",
            "NotifyIconOverflowWindow", "XamlExplorerHostIslandWindow",
        };

        static bool ShellUsesLightTheme()
        {
            try
            {
                using (var k = Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\Themes\Personalize"))
                    return k != null && Convert.ToInt32(k.GetValue("SystemUsesLightTheme", 0)) != 0;
            }
            catch { return false; }
        }

        string shellClass = "";

        // 被系統藏起來（cloaked）的視窗：看起來是前景，其實畫面上看不到
        static bool IsCloaked(IntPtr hwnd)
        {
            int cloaked = 0;
            try { return Native.DwmGetWindowAttribute(hwnd, 14 /* DWMWA_CLOAKED */, out cloaked, 4) == 0 && cloaked != 0; }
            catch { return false; }
        }

        void CheckShellPanel()
        {
            if (Settings.Mode == 0 || InvMode != 0)
            {
                inShell = false;
                return;
            }
            IntPtr hwnd = Native.GetForegroundWindow();
            var cls = new StringBuilder(64);
            if (hwnd != IntPtr.Zero) Native.GetClassName(hwnd, cls, cls.Capacity);
            // 只有系統介面是淺色、而且面板真的看得到時才接手；系統介面是深色的話面板本來就暗，
            // 照常量使用中的視窗就好（不然會一直以為前景是面板，檔案總管等程式就不會被量到）
            bool shell = ShellPanelClasses.Contains(cls.ToString()) && Native.IsWindowVisible(hwnd) &&
                !IsCloaked(hwnd) && ShellUsesLightTheme();
            shellClass = cls.ToString();
            if (shell)
            {
                if (!inShell) { inShell = true; beforeShell = invertTarget; }
                float want = 1f;
                if (want != invertTarget || invert != want)
                {
                    // 面板一跳出來就到位，不要先亮一下
                    invertTarget = want;
                    invert = want;
                    fadeTimer.Stop();
                    SetMatrix();
                }
                pendingCount = 0;
            }
            else if (inShell)
            {
                // 面板關掉：換回原本的狀態，之後照常每秒判斷
                inShell = false;
                pendingCount = 0;
                invertTarget = beforeShell;
                if (invert != invertTarget) fadeTimer.Start();
            }
        }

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

        // 量亮度要用實際像素座標：程式本身沒有宣告支援高 DPI，縮放 125%、150% 時
        // 視窗位置會拿到縮小過的座標、截圖卻是實際像素 → 量到別的地方去
        float? ForegroundBrightness()
        {
            using (new DpiScope())
                return MeasureForeground();
        }

        string measuredClass = "";

        float? MeasureForeground()
        {
            // 前景是桌面、或上一個視窗已經縮小（例如按 Win+D 回到桌面）→ 量滑鼠所在的那個螢幕
            // （有延伸螢幕時不能量全部：另一個螢幕上的深色程式會把淺色面積拉低）
            var fc = new StringBuilder(64);
            IntPtr fg = Native.GetForegroundWindow();
            if (fg != IntPtr.Zero) Native.GetClassName(fg, fc, fc.Capacity);
            bool desktop = fc.ToString() == "Progman" || fc.ToString() == "WorkerW";
            IntPtr hwnd = desktop ? IntPtr.Zero : ActiveWindow();
            Rectangle rect;
            if (hwnd == IntPtr.Zero || Native.IsIconic(hwnd))
            {
                measuredClass = desktop ? "桌面" : "這個螢幕";
                Native.POINT pt;
                rect = Native.GetCursorPos(out pt) ? Screen.FromPoint(new Point(pt.X, pt.Y)).Bounds
                                                   : SystemInformation.VirtualScreen;
            }
            else
            {
                var cn = new StringBuilder(64);
                Native.GetClassName(hwnd, cn, cn.Capacity);
                measuredClass = cn.ToString();
                if (measuredClass.Length > 16) measuredClass = measuredClass.Substring(0, 16);
                Native.RECT r;
                if (!Native.GetWindowRect(hwnd, out r)) return null;
                rect = Rectangle.FromLTRB(r.Left, r.Top, r.Right, r.Bottom);
                rect.Intersect(SystemInformation.VirtualScreen);
            }
            if (rect.Width < 32 || rect.Height < 32) return null;

            // 整個視窗截一張，切成小格（大約 40 像素一格），算「淺色的格子」佔多少面積
            // 白底文件、網頁、檔案總管 → 大部分格子是淺的；深色程式裡就算有一小塊白的也不會算進來
            using (var bmp = new Bitmap(rect.Width, rect.Height, PixelFormat.Format32bppRgb))
            {
                using (var g = Graphics.FromImage(bmp))
                {
                    try { g.CopyFromScreen(rect.Left, rect.Top, 0, 0, rect.Size, CopyPixelOperation.SourceCopy); }
                    catch { return null; }
                }
                return LightFraction(bmp, CurrentTint());
            }
        }

        // 截圖拿到的可能是「已經上色」的畫面（有些電腦會截到 Windows 色彩效果之後的結果）：
        // 這時每個點都落在「底色 → 字色」這條線上，用目前的色彩矩陣倒算回原本的亮度
        class Tint { public float[] Fg, Bg; public float Contrast, Invert; }

        Tint CurrentTint()
        {
            int mode = Settings.Mode;
            if (mode == 0 || colorHover || gpuDraws) return null;   // 現在沒有全螢幕上色：截到什麼就是什麼
            if (mode >= Settings.Modes.Count) mode = 1;
            Color fgC = Settings.Modes[mode].Fg, bgC = Settings.Modes[mode].Bg;
            float k = Settings.Brightness / (Math.Max(fgC.R, Math.Max(fgC.G, fgC.B)) / 255f);
            return new Tint {
                Fg = new[] { fgC.R / 255f * k, fgC.G / 255f * k, fgC.B / 255f * k },
                Bg = new[] { bgC.R / 255f, bgC.G / 255f, bgC.B / 255f },
                Contrast = Settings.Contrast,
                Invert = invert,
            };
        }

        const int CellSize = 40;            // 一格多大（像素）
        const double LightCell = 0.62;      // 一格的平均亮度高於這個 → 算淺色

        static float? LightFraction(Bitmap bmp, Tint tint)
        {
            // 反轉正在慢慢換的途中，倒算不準 → 這次不量
            if (tint != null && tint.Invert > 0.05f && tint.Invert < 0.95f) return null;
            double sx = 0, sy = 0, sz = 0, span2 = 0;
            if (tint != null)
            {
                sx = tint.Fg[0] - tint.Bg[0]; sy = tint.Fg[1] - tint.Bg[1]; sz = tint.Fg[2] - tint.Bg[2];
                span2 = sx * sx + sy * sy + sz * sz;
                if (span2 < 0.01) tint = null;
            }
            int w = bmp.Width, h = bmp.Height;
            int cols = Math.Max(1, w / CellSize), rows = Math.Max(1, h / CellSize);
            var sum = new double[cols * rows];
            var cnt = new int[cols * rows];
            BitmapData data = bmp.LockBits(new Rectangle(0, 0, w, h), ImageLockMode.ReadOnly, PixelFormat.Format32bppRgb);
            try
            {
                int stride = Math.Abs(data.Stride);
                var buf = new byte[stride * h];
                Marshal.Copy(data.Scan0, buf, 0, buf.Length);
                // 每 4 個像素取 1 個就夠準，也省 CPU
                for (int y = 0; y < h; y += 4)
                {
                    int row = Math.Min(rows - 1, y / CellSize);
                    for (int x = 0; x < w; x += 4)
                    {
                        int i = y * stride + x * 4;   // BGRA
                        int k = row * cols + Math.Min(cols - 1, x / CellSize);
                        double b = buf[i] / 255.0, g = buf[i + 1] / 255.0, r = buf[i + 2] / 255.0;
                        double l = 0.299 * r + 0.587 * g + 0.114 * b;
                        if (tint != null)
                        {
                            // 這個點在「底色 → 字色」線上的位置 t，和離線多遠
                            double dr = r - tint.Bg[0], dg = g - tint.Bg[1], db = b - tint.Bg[2];
                            double t = (dr * sx + dg * sy + db * sz) / span2;
                            double ex = dr - t * sx, ey = dg - t * sy, ez = db - t * sz;
                            if (ex * ex + ey * ey + ez * ez < 0.004)   // 在線上 → 是上色後的點，倒算回去
                            {
                                double lp = (Math.Max(0, Math.Min(1, t)) - 0.5) / tint.Contrast + 0.5;   // 拿掉對比
                                l = tint.Invert >= 0.5f ? 1 - lp : lp;                                // 拿掉反轉
                                l = Math.Max(0, Math.Min(1, l));
                            }
                        }
                        sum[k] += l * 255.0;
                        cnt[k]++;
                    }
                }
            }
            finally { bmp.UnlockBits(data); }
            int light = 0, total = 0;
            for (int k = 0; k < sum.Length; k++)
            {
                if (cnt[k] == 0) continue;
                total++;
                if (sum[k] / cnt[k] / 255.0 > LightCell) light++;
            }
            return total > 0 ? (float?)((float)light / total) : null;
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
        // ── 文字反轉「一塊一塊判斷」（顯示卡） ──
        void UpdateGpu()
        {
            bool want = magOk && Settings.Mode != 0 && Settings.InvertMode == 3 && !gpuBroken;
            if (!want) { StopGpu(); return; }
            if (gpu != null) return;
            string err;
            gpuSig = null;
            gpu = GpuOverlay.TryStart(MakeGpuParams(), out err);
            if (gpu == null) { GpuFailed(err, false); return; }
            gpuTimer.Start();
        }

        void StopGpu()
        {
            gpuTimer.Stop();
            if (gpu == null) return;
            gpu.Dispose();
            gpu = null;
        }

        // 顯示卡模式失敗：這次執行先改用「整個螢幕一起換」（再選一次「一塊一塊判斷」會再試）
        void GpuFailed(string why, bool reapply)
        {
            StopGpu();
            gpuBroken = true;
            tray.ShowBalloonTip(6000, "EyeCare 護眼", "「一塊一塊判斷」沒辦法用：" + why + "\n先改用「整個螢幕一起換」", ToolTipIcon.Warning);
            if (reapply) Apply();
        }

        void GpuTick()
        {
            if (gpu == null) return;
            if (displayChanged)
            {
                displayChanged = false;
                StopGpu();
                UpdateGpu();
                SetMatrix();
                return;
            }
            string r = gpu.Check();
            if (r == "restart")
            {
                StopGpu();
                UpdateGpu();
                SetMatrix();
                return;
            }
            if (r != null) { GpuFailed(r, true); return; }
            if (gpu.Ready != gpuDraws) { SetMatrix(); return; }   // 第一格畫好了：換手，由顯示卡上色
            PushGpuParams(false);   // 有視窗關掉時，它的區塊會被拿掉
        }

        void PushGpuParams(bool force)
        {
            if (gpu == null) return;
            var p = MakeGpuParams();
            var sb = new StringBuilder();
            sb.Append(p.Decode).Append(p.Contrast).Append(p.Fg[0]).Append(p.Fg[1]).Append(p.Fg[2]).Append(p.Bg[0]).Append(p.Bg[1]).Append(p.Bg[2]);
            foreach (var r in p.Regions) sb.Append(r);
            string sig = sb.ToString();
            if (!force && sig == gpuSig) return;   // 沒變就不要重畫
            gpuSig = sig;
            gpu.SetParams(p);
        }

        OverlayParams MakeGpuParams()
        {
            var p = new OverlayParams();
            int mode = Settings.Mode;
            if (mode < 1 || mode >= Settings.Modes.Count) mode = 1;
            Color fgC = Settings.Modes[mode].Fg, bgC = Settings.Modes[mode].Bg;
            float k = Settings.Brightness / (Math.Max(fgC.R, Math.Max(fgC.G, fgC.B)) / 255f);
            p.Fg = new[] { fgC.R / 255f * k, fgC.G / 255f * k, fgC.B / 255f * k };
            p.Bg = new[] { bgC.R / 255f, bgC.G / 255f, bgC.B / 255f };
            p.Contrast = Settings.Contrast;
            p.Decode = !gpuDraws;
            p.Regions = regions.Specs();
            return p;
        }

        void SetMatrix()
        {
            if (!magOk) return;
            var t = new float[25];
            int mode = Settings.Mode;
            bool g = gpu != null;
            // 顯示卡模式：反轉、對比、上色、框選的區塊都由顯示卡做（不用 RegionHost）。
            // 顯示卡還沒畫出第一格前，先照舊用全螢幕色彩效果上色，免得閃一下原色
            gpuDraws = g && gpu.Ready;
            float v = g ? 0f : invert;
            regions.OutsideInverted = g || invert >= 0.5f;
            regions.GpuMode = g;
            if (g) PushGpuParams(false);
            if (mode == 0 || gpuDraws || colorHover)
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
                // 亮度 l → 反轉 l' = l(1-2v)+v → 對比 (l'-0.5)·C+0.5 → 底色 + (字色-底色)·結果
                float ct = g ? 1f : Settings.Contrast;
                for (int c = 0; c < 3; c++)
                {
                    float span = fg[c] - bg[c];
                    for (int i = 0; i < 3; i++) t[i * 5 + c] = lum[i] * span * ct * (1f - 2f * v);
                    t[4 * 5 + c] = bg[c] + span * (ct * (v - 0.5f) + 0.5f);
                }
                t[3 * 5 + 3] = 1f;
                t[4 * 5 + 4] = 1f;
            }
            var effect = new Native.MAGCOLOREFFECT { transform = t };
            Native.MagSetFullscreenColorEffect(ref effect);
        }

        protected override void ExitThreadCore()
        {
            SystemEvents.DisplaySettingsChanged -= displayHandler;
            StopGpu();
            checkTimer.Stop();
            fadeTimer.Stop();
            if (foregroundHook != IntPtr.Zero) Native.UnhookWinEvent(foregroundHook);
            hotkey.Dispose();
            if (picker != null) picker.Close();
            regions.Dispose();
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
        readonly Action<bool> onRegion;   // true＝恢復彩色，false＝反轉
        public readonly bool Ok;

        public HotkeyWindow(Action onHotkey, Action<bool> onRegion)
        {
            this.onHotkey = onHotkey;
            this.onRegion = onRegion;
            CreateHandle(new CreateParams());
            Ok = Native.RegisterHotKey(Handle, 1, MOD_CONTROL | MOD_ALT | MOD_NOREPEAT, (uint)Keys.E);
            Native.RegisterHotKey(Handle, 2, MOD_CONTROL | MOD_ALT | MOD_NOREPEAT, (uint)Keys.R);
            Native.RegisterHotKey(Handle, 3, MOD_CONTROL | MOD_ALT | MOD_NOREPEAT, (uint)Keys.I);
        }

        protected override void WndProc(ref Message m)
        {
            if (m.Msg == WM_HOTKEY)
            {
                int id = m.WParam.ToInt32();
                if (id == 2) onRegion(true);
                else if (id == 3) onRegion(false);
                else onHotkey();
            }
            base.WndProc(ref m);
        }

        public void Dispose()
        {
            if (Handle != IntPtr.Zero)
            {
                Native.UnregisterHotKey(Handle, 1);
                Native.UnregisterHotKey(Handle, 2);
                Native.UnregisterHotKey(Handle, 3);
                DestroyHandle();
            }
        }
    }

    // ───────────────────────── 框選區塊（Ctrl+Alt+R 恢復彩色、Ctrl+Alt+I 反轉） ─────────────────────────
    // 顯示卡模式：不用下面這些小視窗，區塊交給 GpuOverlay（RegionSpec）直接畫。
    // 其他模式：每個區塊是一個看不見、點得穿的小視窗，緊貼在目標視窗的正上方，跟著視窗走：
    //   - 反轉：外面沒反轉時，每 1/30 秒把底下的畫面「反相」抓過來顯示，再被全螢幕色彩效果上色
    //           → 深底亮字。外面已經反轉時不用做事，視窗藏起來。
    //           抓畫面（BitBlt，不加 CAPTUREBLT）不會抓到分層視窗，所以不會抓到區塊視窗自己。
    //   - 恢復彩色：Windows 的全螢幕色彩效果會把每個點都變成單色，沒辦法只讓一塊是彩色，
    //           所以只畫一個金色細框；滑鼠移進框裡時，整個螢幕暫時恢復彩色（HoverChanged）。

    // 暫時用實際像素座標（Per-Monitor DPI）；整個程式的視窗不受影響
    class DpiScope : IDisposable
    {
        readonly IntPtr old;

        public DpiScope()
        {
            try { old = Native.SetThreadDpiAwarenessContext(new IntPtr(-4)); }
            catch (EntryPointNotFoundException) { old = IntPtr.Zero; }
        }

        public void Dispose()
        {
            if (old != IntPtr.Zero) Native.SetThreadDpiAwarenessContext(old);
        }
    }

    class RegionHost : NativeWindow, IDisposable
    {
        const int Border = 3;
        public readonly IntPtr Target;
        public readonly bool ColorKind;   // true＝恢復彩色，false＝反轉
        readonly int dx, dy, w, h;        // 相對於目標視窗左上角（框選當時的 DPI）
        readonly int dpi;
        IntPtr memDC, bmp, oldBmp, dibBits;
        int bufW, bufH;
        bool shown, frameDrawn;

        // 要在 DpiScope 裡建立
        public RegionHost(IntPtr target, bool colorKind, int dx, int dy, int w, int h)
        {
            Target = target;
            ColorKind = colorKind;
            this.dx = dx; this.dy = dy; this.w = w; this.h = h;
            dpi = RegionGeometry.WindowDpi(target);
            CreateHandle(new CreateParams
            {
                Caption = "EyeCare 區塊",
                Style = unchecked((int)0x80000000),                       // WS_POPUP
                ExStyle = 0x00080000 | 0x00000020 | 0x00000080 | 0x08000000, // LAYERED | TRANSPARENT | TOOLWINDOW | NOACTIVATE
                Width = 1, Height = 1,
            });
        }

        public RegionSpec Spec()
        {
            return new RegionSpec { Target = Target, Dx = dx, Dy = dy, W = w, H = h, Color = ColorKind, Dpi = dpi };
        }

        // 目標視窗看得到的時候，區塊目前在螢幕上的位置
        public bool GetScreenRect(out Rectangle r)
        {
            return RegionGeometry.TargetArea(Spec(), out r);
        }

        // show：要不要顯示（反轉區塊在外面已經反轉、或螢幕暫時恢復彩色時不顯示）
        public void Update(bool show)
        {
            Rectangle r;
            if (!show || !GetScreenRect(out r))
            {
                Hide();
                return;
            }
            IntPtr screen = Native.GetDC(IntPtr.Zero);
            try
            {
                if (r.Width != bufW || r.Height != bufH) MakeBuffer(screen, r.Width, r.Height);
                var pos = new Native.POINT { X = r.X, Y = r.Y };
                var size = new Native.SIZE { cx = r.Width, cy = r.Height };
                var src = new Native.POINT();
                if (ColorKind)
                {
                    if (!frameDrawn) DrawFrame(r.Width, r.Height);
                    var blend = new Native.BLENDFUNCTION { SourceConstantAlpha = 255, AlphaFormat = 1 /* AC_SRC_ALPHA */ };
                    Native.UpdateLayeredWindowAlpha(Handle, screen, ref pos, ref size, memDC, ref src, 0, ref blend, 2 /* ULW_ALPHA */);
                }
                else
                {
                    Native.BitBlt(memDC, 0, 0, r.Width, r.Height, screen, r.X, r.Y, 0x00330008 /* NOTSRCCOPY：反相 */);
                    Native.UpdateLayeredWindow(Handle, screen, ref pos, ref size, memDC, ref src, 0, IntPtr.Zero, 4 /* ULW_OPAQUE */);
                }
            }
            finally { Native.ReleaseDC(IntPtr.Zero, screen); }

            // 疊在目標視窗正上方：別的視窗蓋住目標視窗時，也會一起蓋住區塊
            IntPtr above = Native.GetWindow(Target, 3 /* GW_HWNDPREV */);
            if (above != Handle || !shown)
            {
                IntPtr after = above == IntPtr.Zero || above == Handle || IsTopmost(above) ? IntPtr.Zero /* HWND_TOP */ : above;
                Native.SetWindowPos(Handle, after, 0, 0, 0, 0, 0x0001 | 0x0002 | 0x0010 | 0x0040);   // NOSIZE | NOMOVE | NOACTIVATE | SHOWWINDOW
                shown = true;
            }
        }

        void Hide()
        {
            if (!shown) return;
            Native.ShowWindow(Handle, 0);
            shown = false;
        }

        void MakeBuffer(IntPtr screen, int bw, int bh)
        {
            FreeBuffer();
            memDC = Native.CreateCompatibleDC(screen);
            if (ColorKind)
            {
                var bi = new Native.BITMAPINFOHEADER { biSize = 40, biWidth = bw, biHeight = -bh, biPlanes = 1, biBitCount = 32 };
                bmp = Native.CreateDIBSection(screen, ref bi, 0, out dibBits, IntPtr.Zero, 0);
            }
            else
            {
                bmp = Native.CreateCompatibleBitmap(screen, bw, bh);
            }
            oldBmp = Native.SelectObject(memDC, bmp);
            bufW = bw; bufH = bh;
            frameDrawn = false;
        }

        // 金色細框，裡面全透明
        void DrawFrame(int fw, int fh)
        {
            var px = new int[fw * fh];
            int gold = unchecked((int)0xFFFFC800);
            for (int y = 0; y < fh; y++)
                for (int x = 0; x < fw; x++)
                    if (x < Border || y < Border || x >= fw - Border || y >= fh - Border) px[y * fw + x] = gold;
            if (dibBits != IntPtr.Zero) Marshal.Copy(px, 0, dibBits, px.Length);
            frameDrawn = true;
        }

        void FreeBuffer()
        {
            if (memDC == IntPtr.Zero) return;
            Native.SelectObject(memDC, oldBmp);
            Native.DeleteObject(bmp);
            Native.DeleteDC(memDC);
            memDC = bmp = oldBmp = dibBits = IntPtr.Zero;
            bufW = bufH = 0;
        }

        static bool IsTopmost(IntPtr hwnd)
        {
            return (Native.GetWindowLong(hwnd, -20 /* GWL_EXSTYLE */) & 0x8 /* WS_EX_TOPMOST */) != 0;
        }

        public void Dispose()
        {
            FreeBuffer();
            DestroyHandle();
        }
    }

    class RegionManager : IDisposable
    {
        public const int Max = 8;
        readonly List<RegionHost> list = new List<RegionHost>();
        readonly System.Windows.Forms.Timer timer = new System.Windows.Forms.Timer { Interval = 33 };
        bool enabled, hover;

        public event Action<bool> HoverChanged;   // 滑鼠進出「恢復彩色」的框

        public RegionManager()
        {
            timer.Tick += delegate { Tick(); };
        }

        public int Count { get { return list.Count; } }

        public bool Enabled
        {
            set { enabled = value; Tick(); }
        }

        // 全螢幕色彩效果目前是不是反轉的（反轉區塊只在外面沒反轉時才需要做事）
        public bool OutsideInverted;

        // 顯示卡模式：區塊由顯示卡直接畫（恢復彩色就是彩色、反轉就是反轉，跟 Ubuntu 一樣），
        // 這裡不用畫框、也不用「滑鼠移進去整個螢幕恢復彩色」
        bool gpuMode;
        public bool GpuMode
        {
            set { if (gpuMode != value) { gpuMode = value; Tick(); } }
        }

        // r：實際像素的螢幕座標；方塊中心底下的視窗就是它跟著走的視窗
        public bool Add(Rectangle r, bool colorKind)
        {
            if (list.Count >= Max) return false;
            using (new DpiScope())
            {
                IntPtr target = WindowAt(new Point(r.X + r.Width / 2, r.Y + r.Height / 2));
                Native.RECT wr;
                if (target == IntPtr.Zero || !Native.GetWindowRect(target, out wr)) return false;
                list.Add(new RegionHost(target, colorKind, r.X - wr.Left, r.Y - wr.Top, r.Width, r.Height));
            }
            Tick();
            return true;
        }

        // 所有區塊（顯示卡模式用：顯示卡那邊每一格畫面自己算位置）
        public RegionSpec[] Specs()
        {
            var res = new RegionSpec[list.Count];
            for (int i = 0; i < list.Count; i++) res[i] = list[i].Spec();
            return res;
        }

        public bool RemoveAt(Point p)
        {
            using (new DpiScope())
            {
                for (int i = list.Count - 1; i >= 0; i--)
                {
                    Rectangle r;
                    if (list[i].GetScreenRect(out r) && r.Contains(p))
                    {
                        list[i].Dispose();
                        list.RemoveAt(i);
                        Tick();
                        return true;
                    }
                }
            }
            return false;
        }

        public void Clear()
        {
            foreach (var r in list) r.Dispose();
            list.Clear();
            Tick();
        }

        void Tick()
        {
            bool newHover = false;
            using (new DpiScope())
            {
                for (int i = list.Count - 1; i >= 0; i--)
                {
                    if (!Native.IsWindow(list[i].Target))   // 視窗關掉了
                    {
                        list[i].Dispose();
                        list.RemoveAt(i);
                    }
                }
                if (enabled && !gpuMode) newHover = MouseInColorRegion();
                foreach (var r in list)
                    r.Update(enabled && !gpuMode && (r.ColorKind || (!OutsideInverted && !newHover)));
            }
            if (newHover != hover)
            {
                hover = newHover;
                if (HoverChanged != null) HoverChanged(hover);
            }
            timer.Enabled = enabled && list.Count > 0;
        }

        // 滑鼠在「恢復彩色」的框裡，而且那裡看得到目標視窗（沒被別的視窗蓋住）
        bool MouseInColorRegion()
        {
            Native.POINT c;
            if (!Native.GetCursorPos(out c)) return false;
            var p = new Point(c.X, c.Y);
            IntPtr under = IntPtr.Zero;
            foreach (var r in list)
            {
                Rectangle rect;
                if (!r.ColorKind || !r.GetScreenRect(out rect) || !rect.Contains(p)) continue;
                if (under == IntPtr.Zero) under = Native.GetAncestor(Native.WindowFromPoint(c), 2 /* GA_ROOT */);
                if (under == r.Target) return true;
            }
            return false;
        }

        static readonly HashSet<string> ShellClasses = new HashSet<string> { "Progman", "WorkerW", "Shell_TrayWnd", "Shell_SecondaryTrayWnd" };

        static IntPtr WindowAt(Point p)
        {
            IntPtr h = Native.GetAncestor(Native.WindowFromPoint(new Native.POINT { X = p.X, Y = p.Y }), 2 /* GA_ROOT */);
            if (h == IntPtr.Zero) return IntPtr.Zero;
            uint pid;
            Native.GetWindowThreadProcessId(h, out pid);
            if (pid == (uint)System.Diagnostics.Process.GetCurrentProcess().Id) return IntPtr.Zero;
            var cls = new StringBuilder(64);
            Native.GetClassName(h, cls, cls.Capacity);
            return ShellClasses.Contains(cls.ToString()) ? IntPtr.Zero : h;
        }

        public void Dispose()
        {
            timer.Stop();
            timer.Dispose();
            enabled = false;
            Clear();
        }
    }

    // 拉方塊用的全螢幕半透明視窗（要在 DpiScope 裡建立）
    class RegionPicker : Form
    {
        static readonly Color Hole = Color.FromArgb(255, 0, 255);
        // 用屬性不用欄位：Form 是 MarshalByRefObject，直接讀欄位的成員編譯器會警告（CS1690）
        public Rectangle? Result { get; private set; }
        public Point? ClickPoint { get; private set; }
        public bool ColorKind { get; private set; }
        Point? start;
        Rectangle sel;
        readonly Font hintFont = new Font("Microsoft JhengHei UI", 16f);

        readonly bool inPlace;   // 顯示卡模式：恢復彩色的區塊直接是彩色（不用滑鼠移進去）

        public RegionPicker(bool colorKind, bool inPlace)
        {
            ColorKind = colorKind;
            this.inPlace = inPlace;
            FormBorderStyle = FormBorderStyle.None;
            ShowInTaskbar = false;
            TopMost = true;
            StartPosition = FormStartPosition.Manual;
            Bounds = SystemInformation.VirtualScreen;
            BackColor = Color.Black;
            Opacity = 0.45;
            TransparencyKey = Hole;      // 選起來的地方挖空，看得清楚
            Cursor = Cursors.Cross;
            DoubleBuffered = true;
            KeyPreview = true;
        }

        protected override void OnKeyDown(KeyEventArgs e)
        {
            if (e.KeyCode == Keys.Escape) Close();
            base.OnKeyDown(e);
        }

        protected override void OnMouseDown(MouseEventArgs e)
        {
            if (e.Button == MouseButtons.Right) { Close(); return; }
            if (e.Button == MouseButtons.Left) { start = e.Location; sel = Rectangle.Empty; }
        }

        protected override void OnMouseMove(MouseEventArgs e)
        {
            if (!start.HasValue) return;
            var s = start.Value;
            var old = sel;
            sel = Rectangle.FromLTRB(Math.Min(s.X, e.X), Math.Min(s.Y, e.Y), Math.Max(s.X, e.X), Math.Max(s.Y, e.Y));
            var dirty = Rectangle.Union(old, sel);
            dirty.Inflate(4, 4);
            Invalidate(dirty);
        }

        protected override void OnMouseUp(MouseEventArgs e)
        {
            if (!start.HasValue || e.Button != MouseButtons.Left) return;
            var b = Bounds;
            if (sel.Width < 6 && sel.Height < 6)
                ClickPoint = new Point(b.X + e.X, b.Y + e.Y);
            else
                Result = new Rectangle(b.X + sel.X, b.Y + sel.Y, sel.Width, sel.Height);
            Close();
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            string hint = (!ColorKind ? "拉一個方塊：裡面反轉成深底亮字"
                           : inPlace ? "拉一個方塊：裡面恢復原本的彩色" : "拉一個方塊：滑鼠移進方塊時恢復彩色") +
                          "　　點一下已選的區塊：拿掉　　Esc：取消";
            var size = e.Graphics.MeasureString(hint, hintFont);
            var scr = Screen.PrimaryScreen.Bounds;
            float hx = scr.X - Bounds.X + (scr.Width - size.Width) / 2, hy = scr.Y - Bounds.Y + 60;
            e.Graphics.FillRectangle(Brushes.DimGray, hx - 16, hy - 10, size.Width + 32, size.Height + 20);
            e.Graphics.DrawString(hint, hintFont, Brushes.White, hx, hy);
            if (sel.Width > 0 && sel.Height > 0)
            {
                using (var b = new SolidBrush(Hole)) e.Graphics.FillRectangle(b, sel);
                using (var p = new Pen(Color.Gold, 3)) e.Graphics.DrawRectangle(p, sel);
            }
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing) hintFont.Dispose();
            base.Dispose(disposing);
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

        [StructLayout(LayoutKind.Sequential)]
        public struct POINT { public int X, Y; }

        [StructLayout(LayoutKind.Sequential)]
        public struct SIZE { public int cx, cy; }

        [DllImport("user32.dll")] public static extern IntPtr SetThreadDpiAwarenessContext(IntPtr ctx);
        [DllImport("user32.dll")] public static extern IntPtr GetWindowDpiAwarenessContext(IntPtr hWnd);
        [DllImport("user32.dll")] public static extern int GetAwarenessFromDpiAwarenessContext(IntPtr ctx);
        [DllImport("user32.dll")] public static extern int GetDpiForWindow(IntPtr hWnd);
        [DllImport("user32.dll")] public static extern IntPtr MonitorFromWindow(IntPtr hWnd, uint flags);
        [DllImport("shcore.dll")] public static extern int GetDpiForMonitor(IntPtr monitor, int type, out uint dpiX, out uint dpiY);
        [DllImport("user32.dll")] public static extern IntPtr GetDC(IntPtr hWnd);
        [DllImport("user32.dll")] public static extern int ReleaseDC(IntPtr hWnd, IntPtr hdc);
        [DllImport("gdi32.dll")] public static extern IntPtr CreateCompatibleDC(IntPtr hdc);
        [DllImport("gdi32.dll")] public static extern IntPtr CreateCompatibleBitmap(IntPtr hdc, int w, int h);
        [DllImport("gdi32.dll")] public static extern IntPtr SelectObject(IntPtr hdc, IntPtr obj);
        [DllImport("gdi32.dll")] public static extern bool DeleteObject(IntPtr obj);
        [DllImport("gdi32.dll")] public static extern bool DeleteDC(IntPtr hdc);
        [DllImport("gdi32.dll")] public static extern bool BitBlt(IntPtr dst, int x, int y, int w, int h, IntPtr src, int sx, int sy, uint rop);
        [DllImport("user32.dll")]
        public static extern bool UpdateLayeredWindow(IntPtr hwnd, IntPtr hdcDst, ref POINT pos, ref SIZE size,
            IntPtr hdcSrc, ref POINT src, int key, IntPtr blend, int flags);
        [DllImport("user32.dll")] public static extern bool SetWindowPos(IntPtr hWnd, IntPtr after, int x, int y, int cx, int cy, uint flags);
        [DllImport("user32.dll")] public static extern IntPtr GetWindow(IntPtr hWnd, uint cmd);
        [DllImport("user32.dll")] public static extern bool ShowWindow(IntPtr hWnd, int cmd);
        [DllImport("user32.dll")] public static extern IntPtr GetAncestor(IntPtr hWnd, uint flags);
        [DllImport("user32.dll")] public static extern IntPtr WindowFromPoint(POINT p);
        [DllImport("user32.dll")] public static extern int GetWindowLong(IntPtr hWnd, int index);
        [DllImport("dwmapi.dll")] public static extern int DwmGetWindowAttribute(IntPtr hwnd, int attr, out int value, int size);
        [DllImport("dwmapi.dll")] public static extern int DwmGetWindowAttribute(IntPtr hwnd, int attr, out RECT value, int size);
        [DllImport("user32.dll")] public static extern bool GetCursorPos(out POINT p);
        [DllImport("user32.dll", EntryPoint = "UpdateLayeredWindow")]
        public static extern bool UpdateLayeredWindowAlpha(IntPtr hwnd, IntPtr hdcDst, ref POINT pos, ref SIZE size,
            IntPtr hdcSrc, ref POINT src, int key, ref BLENDFUNCTION blend, int flags);
        [DllImport("gdi32.dll")]
        public static extern IntPtr CreateDIBSection(IntPtr hdc, ref BITMAPINFOHEADER bi, uint usage, out IntPtr bits, IntPtr section, uint offset);

        [StructLayout(LayoutKind.Sequential)]
        public struct BLENDFUNCTION { public byte BlendOp, BlendFlags, SourceConstantAlpha, AlphaFormat; }

        [StructLayout(LayoutKind.Sequential)]
        public struct BITMAPINFOHEADER
        {
            public int biSize, biWidth, biHeight;
            public short biPlanes, biBitCount;
            public int biCompression, biSizeImage, biXPelsPerMeter, biYPelsPerMeter, biClrUsed, biClrImportant;
        }


        [DllImport("Magnification.dll")]
        public static extern bool MagInitialize();

        [DllImport("Magnification.dll")]
        public static extern bool MagUninitialize();

        [DllImport("Magnification.dll")]
        public static extern bool MagSetFullscreenColorEffect(ref MAGCOLOREFFECT pEffect);

        [DllImport("user32.dll")]
        public static extern IntPtr GetForegroundWindow();

        public const uint EVENT_SYSTEM_FOREGROUND = 0x0003;
        public const uint WINEVENT_OUTOFCONTEXT = 0x0000;
        public delegate void WinEventProc(IntPtr hook, uint ev, IntPtr hwnd, int idObject, int idChild, uint thread, uint time);

        [DllImport("user32.dll")]
        public static extern IntPtr SetWinEventHook(uint evMin, uint evMax, IntPtr hmod, WinEventProc proc, uint pid, uint tid, uint flags);

        [DllImport("user32.dll")]
        public static extern bool UnhookWinEvent(IntPtr hook);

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
