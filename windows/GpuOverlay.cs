// EyeCare 護眼：文字反轉「一塊一塊判斷」（用顯示卡，跟 Ubuntu 版一樣的效果）
//
// Windows 內建的全螢幕色彩效果只能整個畫面一起換，所以這個模式另外做：
//   1. 用「桌面複製」（Desktop Duplication）拿到每個螢幕的畫面（只有畫面有變才會拿到新的）
//   2. 在顯示卡上：先縮小 8 倍算亮度 → 在小圖上看周圍一大塊的平均亮度 → 套回原畫面，
//      大片淺色的地方反轉、深色的地方不反轉；輸出灰階
//   3. 畫在每個螢幕最上層的透明視窗上（滑鼠點得穿過去、截圖抓不到它自己）
//   4. 上色（灰階 → 底色～字色）還是交給原本的全螢幕色彩效果，所以開始功能表等系統畫面也有上色
// 有些電腦截到的畫面是已經上色過的：著色器會用目前的顏色倒算回原本的亮度。
// 需要 Windows 10 2004 以後（視窗要能設定「不被截圖」），和支援 Direct3D 10 的顯示晶片（內顯就可以）。
//
// 介面編號、識別碼對照 Wine 的 dxgi.idl / dxgi1_2.idl / d3d11.idl / dcomp.idl。

using System;
using System.Collections.Generic;
using System.Drawing;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using System.Windows.Forms;

namespace EyeCare
{
    // 給著色器的參數（畫面執行緒建立新的一份，各螢幕的執行緒只讀）
    class OverlayParams
    {
        public float[] Fg = { 0.2f, 0.78f, 0.4f }, Bg = { 0.04f, 0.06f, 0.04f };   // 字色、底色（已經算進亮度）
        public float Lo = 0.58f, Hi = 0.68f;   // 周圍平均亮度從 Lo 到 Hi 之間，慢慢從「不反轉」變成「反轉」
        public float Contrast = 1f;
        // 截到的畫面已經被全螢幕色彩效果上色了（剛啟動、還沒換手的時候）：要倒算回原本的亮度
        public bool Decode = true;
        public RegionSpec[] Regions = new RegionSpec[0];   // 框選的區塊（後面的優先）
    }

    // 框選的區塊：記在視窗上（相對視窗左上角，實際像素），跟 Ubuntu 版一樣跟著視窗走
    class RegionSpec
    {
        public IntPtr Target;
        public int Dx, Dy, W, H;
        public bool Color;   // true＝恢復彩色，false＝反轉
        public int Dpi = 96; // 框選當時目標視窗的 DPI：視窗拖到縮放比例不同的螢幕時，框跟著等比例縮放

        public override string ToString()
        {
            return Target + ":" + Dx + "," + Dy + "," + W + "," + H + "@" + Dpi + (Color ? "c" : "i");
        }
    }

    // 算出框選區塊現在在螢幕上「看得到」的部分：目標視窗的位置 + 扣掉蓋在它上面的視窗
    // （在各螢幕的執行緒裡每一格畫面都算一次，視窗拖動時區塊才跟得上）
    static class RegionGeometry
    {
        static readonly uint myPid = (uint)System.Diagnostics.Process.GetCurrentProcess().Id;

        public static void Visible(RegionSpec[] specs, int max, List<Rectangle> rects, List<bool> colors)
        {
            rects.Clear();
            colors.Clear();
            foreach (var r in specs)
            {
                Rectangle area;
                if (!TargetArea(r, out area)) continue;
                var parts = new List<Rectangle> { area };
                for (IntPtr h = Native.GetWindow(r.Target, 3 /* GW_HWNDPREV */); h != IntPtr.Zero && parts.Count > 0;
                     h = Native.GetWindow(h, 3))
                {
                    Rectangle cover;
                    if (Covers(h, out cover)) parts = Subtract(parts, cover);
                }
                foreach (var part in parts)
                {
                    if (rects.Count >= max) return;
                    rects.Add(part);
                    colors.Add(r.Color);
                }
            }
        }

        // 區塊現在在螢幕上的位置（實際像素，呼叫的人要在 DpiScope 裡）
        public static bool TargetArea(RegionSpec r, out Rectangle area)
        {
            area = Rectangle.Empty;
            Native.RECT wr;
            if (!Native.IsWindow(r.Target) || !Native.IsWindowVisible(r.Target) || Native.IsIconic(r.Target) ||
                Cloaked(r.Target) || !Native.GetWindowRect(r.Target, out wr))
                return false;
            int dx = r.Dx, dy = r.Dy, w = r.W, h = r.H;
            int dpi = WindowDpi(r.Target);
            if (dpi != r.Dpi && r.Dpi > 0)
            {
                double k = dpi / (double)r.Dpi;
                dx = (int)Math.Round(dx * k); dy = (int)Math.Round(dy * k);
                w = (int)Math.Round(w * k); h = (int)Math.Round(h * k);
            }
            int x = wr.Left + dx, y = wr.Top + dy;
            area = Rectangle.FromLTRB(x, y, Math.Min(x + w, wr.Right), Math.Min(y + h, wr.Bottom));
            return area.Width > 0 && area.Height > 0;
        }

        // 視窗內容目前用的縮放（96＝100%）。
        // 支援各螢幕 DPI 的程式：看它自己現在的 DPI（換螢幕時它自己重排、改大小，跟這個值同時變）；
        // 其他程式由系統整張放大縮小，看它所在螢幕的 DPI。
        public static int WindowDpi(IntPtr h)
        {
            try
            {
                if (Native.GetAwarenessFromDpiAwarenessContext(Native.GetWindowDpiAwarenessContext(h)) == 2 /* PER_MONITOR */)
                {
                    int d = Native.GetDpiForWindow(h);
                    if (d > 0) return d;
                }
            }
            catch (EntryPointNotFoundException) { }
            try
            {
                uint x, y;
                if (Native.GetDpiForMonitor(Native.MonitorFromWindow(h, 2 /* NEAREST */), 0 /* EFFECTIVE */, out x, out y) == 0 && x > 0)
                    return (int)x;
            }
            catch (DllNotFoundException) { }
            catch (EntryPointNotFoundException) { }
            return 96;
        }

        // 這個視窗會不會蓋住底下的東西；cover 是它看得到的框（不含 Windows 10/11 看不見的拉伸邊）
        static bool Covers(IntPtr h, out Rectangle cover)
        {
            cover = Rectangle.Empty;
            if (!Native.IsWindowVisible(h) || Native.IsIconic(h) || Cloaked(h)) return false;
            int ex = Native.GetWindowLong(h, -20 /* GWL_EXSTYLE */);
            if ((ex & 0x00080020) == 0x00080020) return false;   // LAYERED + TRANSPARENT：滑鼠點得穿的疊加層
            uint pid;
            Native.GetWindowThreadProcessId(h, out pid);
            if (pid == myPid) return false;                       // 自己的視窗（顯示卡模式的疊加層、選單…）
            Native.RECT b;
            bool ok;
            try { ok = Native.DwmGetWindowAttribute(h, 9 /* DWMWA_EXTENDED_FRAME_BOUNDS */, out b, 16) == 0; }
            catch (DllNotFoundException) { ok = false; b = new Native.RECT(); }
            if (!ok && !Native.GetWindowRect(h, out b)) return false;
            cover = Rectangle.FromLTRB(b.Left, b.Top, b.Right, b.Bottom);
            return cover.Width > 0 && cover.Height > 0;
        }

        static bool Cloaked(IntPtr h)
        {
            int c;
            try { return Native.DwmGetWindowAttribute(h, 14 /* DWMWA_CLOAKED */, out c, 4) == 0 && c != 0; }
            catch (DllNotFoundException) { return false; }
        }

        // 每個方塊扣掉 cut，剩下的切成最多 4 塊
        static List<Rectangle> Subtract(List<Rectangle> parts, Rectangle cut)
        {
            var res = new List<Rectangle>();
            foreach (var a in parts)
            {
                var i = Rectangle.Intersect(a, cut);
                if (i.Width <= 0 || i.Height <= 0) { res.Add(a); continue; }
                if (i.Top > a.Top) res.Add(Rectangle.FromLTRB(a.Left, a.Top, a.Right, i.Top));
                if (i.Bottom < a.Bottom) res.Add(Rectangle.FromLTRB(a.Left, i.Bottom, a.Right, a.Bottom));
                if (i.Left > a.Left) res.Add(Rectangle.FromLTRB(a.Left, i.Top, i.Left, i.Bottom));
                if (i.Right < a.Right) res.Add(Rectangle.FromLTRB(i.Right, i.Top, a.Right, i.Bottom));
            }
            return res;
        }
    }

    class GpuOverlay : IDisposable
    {
        readonly List<OutputWorker> workers = new List<OutputWorker>();

        GpuOverlay() { }

        // 失敗回傳 null，error 是原因（給使用者看）
        public static GpuOverlay TryStart(OverlayParams p, out string error)
        {
            error = null;
            var o = new GpuOverlay();
            try
            {
                // 要用實際像素：程式本身沒有宣告支援高 DPI，不這樣做的話縮放 150% 時拿到的螢幕大小只有 2/3
                List<Dx.OutputInfo> outputs;
                using (new DpiScope()) outputs = Dx.ListOutputs();
                if (outputs.Count == 0) { error = "找不到螢幕"; return null; }
                foreach (var info in outputs)
                {
                    if (info.Rotation > 1) { error = "有螢幕是轉向的（直立擺放），這個模式還不支援"; o.Dispose(); return null; }
                    var w = new OutputWorker(info, p);
                    o.workers.Add(w);
                    if (!w.Window.Ok) { error = "這台 Windows 不支援（需要 Windows 10 2004 以後）"; o.Dispose(); return null; }
                }
                foreach (var w in o.workers) w.Start();
                return o;
            }
            catch (Exception e)
            {
                error = e.Message;
                o.Dispose();
                return null;
            }
        }

        public void SetParams(OverlayParams p)
        {
            foreach (var w in workers) w.Params = p;
        }

        // 每個螢幕都已經畫出第一格了：可以把全螢幕色彩效果關掉，改由這裡上色
        public bool Ready
        {
            get
            {
                foreach (var w in workers) if (!w.Presented) return false;
                return workers.Count > 0;
            }
        }

        // 畫面執行緒定時呼叫：保持在最上層；回傳 null＝正常，"restart"＝螢幕排列變了要重來，其他＝失敗原因
        public string Check()
        {
            foreach (var w in workers)
            {
                if (w.NeedRestart) return "restart";
                if (w.FailReason != null) return w.FailReason;
                if (w.Running && Environment.TickCount - w.Heartbeat > 4000) return "顯示卡沒有回應";
            }
            foreach (var w in workers) w.Window.KeepOnTop();
            return null;
        }

        public void Dispose()
        {
            foreach (var w in workers) w.Stop();
            foreach (var w in workers) w.Window.Close();
            workers.Clear();
        }
    }

    // 蓋在一個螢幕最上層的視窗：滑鼠點得穿過去、不搶焦點、不被截圖
    class OverlayWindow : NativeWindow
    {
        public readonly bool Ok;

        public OverlayWindow(Rectangle r)
        {
            using (new DpiScope())   // 用實際像素座標建立
            {
                CreateHandle(new CreateParams
                {
                    Caption = "EyeCare 顯示卡模式",
                    Style = unchecked((int)0x80000000),   // WS_POPUP
                    // TOPMOST | TRANSPARENT | TOOLWINDOW | LAYERED | NOACTIVATE | NOREDIRECTIONBITMAP
                    ExStyle = 0x00000008 | 0x00000020 | 0x00000080 | 0x00080000 | 0x08000000 | 0x00200000,
                    X = r.X, Y = r.Y, Width = r.Width, Height = r.Height,
                });
            }
            Dx.SetLayeredWindowAttributes(Handle, 0, 255, 2 /* LWA_ALPHA */);
            // 不被截圖（也不會被桌面複製抓到，才不會一直把自己的畫面再處理一次）
            Ok = Dx.SetWindowDisplayAffinity(Handle, 0x11 /* WDA_EXCLUDEFROMCAPTURE */);
            if (Ok) Dx.ShowWindow(Handle, 4 /* SW_SHOWNOACTIVATE */);
        }

        public void KeepOnTop()
        {
            Dx.SetWindowPos(Handle, new IntPtr(-1) /* HWND_TOPMOST */, 0, 0, 0, 0, 0x0001 | 0x0002 | 0x0010);   // NOSIZE | NOMOVE | NOACTIVATE
        }

        public void Close()
        {
            if (Handle != IntPtr.Zero) DestroyHandle();
        }
    }

    // 一個螢幕：自己的執行緒、自己的顯示卡裝置
    class OutputWorker
    {
        public readonly OverlayWindow Window;
        public volatile OverlayParams Params;
        public volatile string FailReason;
        public volatile bool NeedRestart, Running, Presented;
        public volatile int Heartbeat = Environment.TickCount;
        readonly Dx.OutputInfo info;
        volatile bool stop;
        Thread thread;

        public OutputWorker(Dx.OutputInfo info, OverlayParams p)
        {
            this.info = info;
            Params = p;
            Window = new OverlayWindow(info.Rect);
        }

        public void Start()
        {
            Running = true;
            thread = new Thread(Run) { IsBackground = true, Name = "EyeCare GPU " + info.Rect, Priority = ThreadPriority.AboveNormal };
            thread.Start();
        }

        public void Stop()
        {
            stop = true;
            if (thread != null && !thread.Join(3000)) { /* 卡住的話就不等了（背景執行緒，程式結束時會一起結束） */ }
        }

        void Run()
        {
            var r = new Renderer(info, Window.Handle);
            r.ShouldStop = () => stop;
            r.Beat = () => { Heartbeat = Environment.TickCount; };
            var dpi = new DpiScope();   // 框選區塊的位置要用實際像素算
            try
            {
                r.Init();
                OverlayParams last = null;
                while (!stop)
                {
                    Heartbeat = Environment.TickCount;
                    var p = Params;
                    int got = r.NextFrame(100);
                    if (got < 0) { NeedRestart = true; return; }   // 螢幕排列、解析度變了，整個重來
                    if (got > 0 || (p != last && r.HasImage))
                    {
                        r.Render(p);
                        last = p;
                        Presented = true;
                    }
                }
            }
            catch (OperationCanceledException) { }
            catch (Exception e)
            {
                FailReason = e.Message;
            }
            finally
            {
                Running = false;
                r.Dispose();
                dpi.Dispose();
            }
        }
    }

    // ───────────────────────── 顯示卡的部分 ─────────────────────────
    class Renderer : IDisposable
    {
        const int Down = 8;   // 判斷亮度用的小圖縮小幾倍
        static readonly int[] RingRadius = { 5, 11, 18, 26, 36 };   // 看周圍多大一塊（原畫面像素）：五圈，每圈 12 個點

        readonly Dx.OutputInfo info;
        readonly IntPtr hwnd;
        IntPtr factory, adapter, output, output1, device, context, dxgiDevice, dupl;
        IntPtr dcomp, target, visual, swapChain, backBuffer, rtvBack;
        IntPtr deskTex, srvDesk, small1, srv1, rtv1, small2, srv2, rtv2;
        IntPtr vs, psDown, psBlur, psFinal, cbuf, sampPoint, sampLinear;
        int w, h, sw, sh;
        public bool HasImage;
        public Func<bool> ShouldStop = () => false;   // 等畫面的時候用：要不要放棄
        public Action Beat = () => { };                // 等畫面的時候用：告訴看門狗還活著
        const int MaxRects = 32;   // 著色器裡的區塊陣列大小（框選的區塊被別的視窗切開後的塊數）
        const int CbFloats = 20 + MaxRects * 4 + MaxRects;
        readonly float[] cbData = new float[CbFloats];
        readonly IntPtr cbMem = Marshal.AllocHGlobal(CbFloats * 4);
        readonly List<Rectangle> visRects = new List<Rectangle>();
        readonly List<bool> visColors = new List<bool>();

        // 每次都要呼叫的函式先取出來
        Dx.AcquireFn acquire;
        Dx.HrFn releaseFrame, commit;
        Dx.CopyResourceFn copyResource;
        Dx.UpdateSubresourceFn updateSubresource;
        Dx.OMSetRTFn omSetRT;
        Dx.ViewportsFn rsSetViewports;
        Dx.SetArrayFn psSetSRV, psSetSamplers, psSetCB;
        Dx.SetShaderFn psSetShader, vsSetShader;
        Dx.DrawFn draw;
        Dx.TopologyFn iaSetTopology;
        Dx.PresentFn present;

        public Renderer(Dx.OutputInfo info, IntPtr hwnd)
        {
            this.info = info;
            this.hwnd = hwnd;
        }

        public void Init()
        {
            // 裝置：建在這個螢幕所在的顯示卡上（筆電有兩張顯示卡時才複製得到）
            Guid iidF2 = Dx.IID_IDXGIFactory2;
            Dx.Check(Dx.CreateDXGIFactory1(ref iidF2, out factory), "CreateDXGIFactory1");
            Dx.Check(Dx.Fn<Dx.EnumFn>(factory, 12)(factory, (uint)info.Adapter, out adapter), "EnumAdapters1");
            Dx.Check(Dx.Fn<Dx.EnumFn>(adapter, 7)(adapter, (uint)info.Output, out output), "EnumOutputs");
            Guid iidO1 = Dx.IID_IDXGIOutput1;
            Dx.Check(Marshal.QueryInterface(output, ref iidO1, out output1), "IDXGIOutput1");
            int level;
            Dx.Check(Dx.D3D11CreateDevice(adapter, 0 /* UNKNOWN：用指定的顯示卡 */, IntPtr.Zero, 0x20 /* BGRA_SUPPORT */,
                IntPtr.Zero, 0, 7, out device, out level, out context), "D3D11CreateDevice");
            if (level < 0xa000) throw new Exception("顯示晶片太舊（需要 Direct3D 10 以上）");
            Guid iidDev = Dx.IID_IDXGIDevice;
            Dx.Check(Marshal.QueryInterface(device, ref iidDev, out dxgiDevice), "IDXGIDevice");
            // 顯示卡預設最多先排 3 格畫面才顯示，拖視窗時會覺得黏黏的；只排 1 格
            Guid iidDev1 = Dx.IID_IDXGIDevice1;
            IntPtr dev1;
            if (Marshal.QueryInterface(device, ref iidDev1, out dev1) >= 0)
            {
                Dx.Fn<Dx.UintFn>(dev1, 12 /* SetMaximumFrameLatency */)(dev1, 1);
                Marshal.Release(dev1);
            }

            OpenDuplication();
            var dd = new Dx.OUTDUPL_DESC();
            Dx.Fn<Dx.DuplDescFn>(dupl, 7)(dupl, out dd);
            w = (int)dd.Width;
            h = (int)dd.Height;
            sw = (w + Down - 1) / Down;
            sh = (h + Down - 1) / Down;

            // 輸出：DirectComposition 的交換鏈接到透明視窗上
            var scd = new Dx.SWAP_CHAIN_DESC1
            {
                Width = (uint)w, Height = (uint)h, Format = 87 /* B8G8R8A8_UNORM */, SampleCount = 1,
                BufferUsage = 0x20 /* RENDER_TARGET_OUTPUT */, BufferCount = 2, Scaling = 0 /* STRETCH */,
                SwapEffect = 3 /* FLIP_SEQUENTIAL */, AlphaMode = 1 /* PREMULTIPLIED */,
            };
            Dx.Check(Dx.Fn<Dx.CreateSCForCompositionFn>(factory, 24)(factory, device, ref scd, IntPtr.Zero, out swapChain),
                "CreateSwapChainForComposition");
            Guid iidDC = Dx.IID_IDCompositionDevice;
            Dx.Check(Dx.DCompositionCreateDevice(dxgiDevice, ref iidDC, out dcomp), "DCompositionCreateDevice");
            Dx.Check(Dx.Fn<Dx.CreateTargetFn>(dcomp, 6)(dcomp, hwnd, 1, out target), "CreateTargetForHwnd");
            Dx.Check(Dx.Fn<Dx.CreateVisualFn>(dcomp, 7)(dcomp, out visual), "CreateVisual");
            Dx.Check(Dx.Fn<Dx.SetPtrFn>(visual, 15)(visual, swapChain), "SetContent");
            Dx.Check(Dx.Fn<Dx.SetPtrFn>(target, 3)(target, visual), "SetRoot");
            commit = Dx.Fn<Dx.HrFn>(dcomp, 3);
            Dx.Check(commit(dcomp), "Commit");
            Guid iidTex = Dx.IID_ID3D11Texture2D;
            Dx.Check(Dx.Fn<Dx.GetBufferFn>(swapChain, 9)(swapChain, 0, ref iidTex, out backBuffer), "GetBuffer");
            var createRTV = Dx.Fn<Dx.CreateViewFn>(device, 9);
            var createSRV = Dx.Fn<Dx.CreateViewFn>(device, 7);
            Dx.Check(createRTV(device, backBuffer, IntPtr.Zero, out rtvBack), "CreateRenderTargetView");

            // 材質：畫面的複本、兩張小圖
            var createTex = Dx.Fn<Dx.CreateTexture2DFn>(device, 5);
            var td = new Dx.TEX2D_DESC { Width = (uint)w, Height = (uint)h, MipLevels = 1, ArraySize = 1, Format = 87, SampleCount = 1, BindFlags = 0x8 };
            Dx.Check(createTex(device, ref td, IntPtr.Zero, out deskTex), "CreateTexture2D");
            Dx.Check(createSRV(device, deskTex, IntPtr.Zero, out srvDesk), "CreateShaderResourceView");
            var sd = new Dx.TEX2D_DESC { Width = (uint)sw, Height = (uint)sh, MipLevels = 1, ArraySize = 1, Format = 28 /* R8G8B8A8_UNORM */, SampleCount = 1, BindFlags = 0x8 | 0x20 };
            Dx.Check(createTex(device, ref sd, IntPtr.Zero, out small1), "CreateTexture2D small");
            Dx.Check(createTex(device, ref sd, IntPtr.Zero, out small2), "CreateTexture2D small");
            Dx.Check(createSRV(device, small1, IntPtr.Zero, out srv1), "SRV small");
            Dx.Check(createSRV(device, small2, IntPtr.Zero, out srv2), "SRV small");
            Dx.Check(createRTV(device, small1, IntPtr.Zero, out rtv1), "RTV small");
            Dx.Check(createRTV(device, small2, IntPtr.Zero, out rtv2), "RTV small");

            // 著色器、取樣、參數
            string src = ShaderSource();
            vs = MakeShader(src, "vs", "vs_4_0", 12);
            psDown = MakeShader(src, "down", "ps_4_0", 15);
            psBlur = MakeShader(src, "blur", "ps_4_0", 15);
            psFinal = MakeShader(src, "fin", "ps_4_0", 15);
            var createSampler = Dx.Fn<Dx.CreateSamplerFn>(device, 23);
            var smp = new Dx.SAMPLER_DESC { Filter = 0 /* POINT */, AddressU = 3, AddressV = 3, AddressW = 3 /* CLAMP */, ComparisonFunc = 1, MaxLOD = float.MaxValue };
            Dx.Check(createSampler(device, ref smp, out sampPoint), "CreateSamplerState");
            smp.Filter = 0x15;   // MIN_MAG_MIP_LINEAR
            Dx.Check(createSampler(device, ref smp, out sampLinear), "CreateSamplerState");
            var bd = new Dx.BUFFER_DESC { ByteWidth = CbFloats * 4, BindFlags = 0x4 /* CONSTANT_BUFFER */ };
            Dx.Check(Dx.Fn<Dx.CreateBufferFn>(device, 3)(device, ref bd, IntPtr.Zero, out cbuf), "CreateBuffer");

            acquire = Dx.Fn<Dx.AcquireFn>(dupl, 8);
            releaseFrame = Dx.Fn<Dx.HrFn>(dupl, 14);
            psSetSRV = Dx.Fn<Dx.SetArrayFn>(context, 8);
            psSetShader = Dx.Fn<Dx.SetShaderFn>(context, 9);
            psSetSamplers = Dx.Fn<Dx.SetArrayFn>(context, 10);
            vsSetShader = Dx.Fn<Dx.SetShaderFn>(context, 11);
            draw = Dx.Fn<Dx.DrawFn>(context, 13);
            psSetCB = Dx.Fn<Dx.SetArrayFn>(context, 16);
            iaSetTopology = Dx.Fn<Dx.TopologyFn>(context, 24);
            omSetRT = Dx.Fn<Dx.OMSetRTFn>(context, 33);
            rsSetViewports = Dx.Fn<Dx.ViewportsFn>(context, 44);
            copyResource = Dx.Fn<Dx.CopyResourceFn>(context, 47);
            updateSubresource = Dx.Fn<Dx.UpdateSubresourceFn>(context, 48);
            present = Dx.Fn<Dx.PresentFn>(swapChain, 8);
        }

        void OpenDuplication()
        {
            // 安全畫面（UAC 確認、Ctrl+Alt+Del、鎖定畫面）出現時會暫時拿不到，一直等到可以為止
            for (;;)
            {
                int hr = Dx.Fn<Dx.DuplicateOutputFn>(output1, 22)(output1, device, out dupl);
                if (hr >= 0) return;
                if (hr == unchecked((int)0x887A0004)) throw new Exception("這個螢幕接在另一張顯示卡上，複製不到畫面");   // DXGI_ERROR_UNSUPPORTED
                if (hr == unchecked((int)0x8007000E) || hr == unchecked((int)0x887A0001)) Dx.Check(hr, "DuplicateOutput");   // 記憶體不足、參數錯
                if (ShouldStop()) throw new OperationCanceledException();
                Beat();
                Thread.Sleep(250);
            }
        }

        IntPtr MakeShader(string src, string entry, string profile, int createSlot)
        {
            byte[] bytes = Encoding.ASCII.GetBytes(src);
            IntPtr code, errors;
            int hr = Dx.D3DCompile(bytes, new UIntPtr((uint)bytes.Length), "eyecare", IntPtr.Zero, IntPtr.Zero, entry, profile,
                                   1 << 15 /* OPTIMIZATION_LEVEL3 */, 0, out code, out errors);
            if (hr < 0)
            {
                string msg = "著色器編譯失敗";
                if (errors != IntPtr.Zero)
                {
                    msg += "：" + Marshal.PtrToStringAnsi(Dx.Fn<Dx.BlobPtrFn>(errors, 3)(errors));
                    Marshal.Release(errors);
                }
                throw new Exception(msg);
            }
            if (errors != IntPtr.Zero) Marshal.Release(errors);
            try
            {
                IntPtr p = Dx.Fn<Dx.BlobPtrFn>(code, 3)(code);
                UIntPtr n = Dx.Fn<Dx.BlobSizeFn>(code, 4)(code);
                IntPtr shader;
                Dx.Check(Dx.Fn<Dx.CreateShaderFn>(device, createSlot)(device, p, n, IntPtr.Zero, out shader), "Create shader " + entry);
                return shader;
            }
            finally { Marshal.Release(code); }
        }

        static string ShaderSource()
        {
            var ring = new StringBuilder();
            for (int ri = 0; ri < RingRadius.Length; ri++)
                for (int i = 0; i < 12; i++)
                {
                    double ang = (i + ri * 0.37) * Math.PI / 6;
                    double r = RingRadius[ri] / (double)Down;   // 在小圖上的距離
                    ring.AppendFormat(System.Globalization.CultureInfo.InvariantCulture,
                        "s += aux.SampleLevel(lin, i.uv + float2({0:0.000}, {1:0.000}) * sz.zw, 0).r;\n",
                        Math.Cos(ang) * r, Math.Sin(ang) * r);
                }
            return @"
cbuffer P : register(b0) { float4 fg; float4 bg; float4 sz; float4 q; float4 rr; float4 rects[" + MaxRects + @"]; float4 kinds[" + (MaxRects / 4) + @"]; };
Texture2D tex : register(t0);
Texture2D aux : register(t1);
SamplerState pt : register(s0);
SamplerState lin : register(s1);
struct VO { float4 pos : SV_Position; float2 uv : TEXCOORD0; };

VO vs(uint id : SV_VertexID)
{
    VO o;
    float2 t = float2((id << 1) & 2, id & 2);
    o.uv = t;
    o.pos = float4(t.x * 2 - 1, 1 - t.y * 2, 0, 1);
    return o;
}

// 亮度：如果這個點是「已經上色過」的（落在 底色→字色 線上），倒算回原本的亮度
// （只有全螢幕色彩效果還開著的時候要倒算：q.w）
float lumOf(float3 c)
{
    if (q.w < 0.5) return dot(c, float3(0.299, 0.587, 0.114));
    float3 span = fg.rgb - bg.rgb;
    float3 d = c - bg.rgb;
    float t = dot(d, span) / max(dot(span, span), 0.0001);
    float3 e = d - t * span;
    if (dot(e, e) < 0.004) return saturate(t);
    return dot(c, float3(0.299, 0.587, 0.114));
}

// 第 1 步：原畫面 → 小圖（8×8 的平均亮度；每個雙線性取樣剛好平均 2×2 個點）
float4 down(VO i) : SV_Target
{
    float s = 0;
    [unroll] for (int y = 0; y < 4; y++)
        [unroll] for (int x = 0; x < 4; x++)
            s += lumOf(tex.SampleLevel(lin, i.uv + (float2(x, y) * 2 - 3) * sz.xy, 0).rgb);
    return float4(s / 16, 0, 0, 1);
}

// 第 2 步：小圖上看周圍一大塊的平均亮度（跟 Ubuntu 版一樣：五圈，每圈 12 個點）
float4 blur(VO i) : SV_Target
{
    float s = aux.SampleLevel(lin, i.uv, 0).r;
" + ring + @"
    return float4(s / 61, 0, 0, 1);
}

// 第 3 步：每個點照周圍亮度決定反轉多少，上色（跟 Ubuntu 版一樣）
// 框選的區塊（後面的優先）：恢復彩色＝原本的顏色，反轉＝一定反轉
float4 fin(VO i) : SV_Target
{
    float3 c = tex.SampleLevel(pt, i.uv, 0).rgb;
    float kind = -1;
    [unroll] for (int k = 0; k < " + MaxRects + @"; k++)
    {
        if (k < rr.x && i.uv.x >= rects[k].x && i.uv.y >= rects[k].y && i.uv.x < rects[k].z && i.uv.y < rects[k].w)
            kind = kinds[k / 4][k % 4];
    }
    if (kind == 0) return float4(c, 1);
    float l = lumOf(c);
    float inv = kind > 0 ? 1 : smoothstep(q.x, q.y, aux.SampleLevel(lin, i.uv, 0).r);
    l = lerp(l, 1 - l, inv);
    l = saturate((l - 0.5) * q.z + 0.5);
    return float4(lerp(bg.rgb, fg.rgb, l), 1);
}
";
        }

        // 回傳：1＝有新畫面，0＝沒有變化，-1＝要整個重來（螢幕排列、解析度變了）
        public int NextFrame(int timeoutMs)
        {
            var fi = new Dx.FRAME_INFO();
            IntPtr res;
            int hr = acquire(dupl, (uint)timeoutMs, out fi, out res);
            if (hr == unchecked((int)0x887A0027)) return 0;    // WAIT_TIMEOUT：畫面沒變
            if (hr == unchecked((int)0x887A0026)) return -1;   // ACCESS_LOST
            Dx.Check(hr, "AcquireNextFrame");
            int result = 0;
            try
            {
                if (fi.LastPresentTime != 0 || !HasImage)   // 只有滑鼠動的話不用重畫
                {
                    Guid iidTex = Dx.IID_ID3D11Texture2D;
                    IntPtr tex;
                    if (Marshal.QueryInterface(res, ref iidTex, out tex) >= 0)
                    {
                        copyResource(context, deskTex, tex);
                        Marshal.Release(tex);
                        HasImage = true;
                        result = 1;
                    }
                }
            }
            finally
            {
                Marshal.Release(res);
                releaseFrame(dupl);
            }
            return result;
        }

        public void Render(OverlayParams p)
        {
            // 參數
            var d = cbData;
            for (int i = 0; i < 3; i++) { d[i] = p.Fg[i]; d[4 + i] = p.Bg[i]; }
            d[8] = 1f / w; d[9] = 1f / h; d[10] = 1f / sw; d[11] = 1f / sh;
            d[12] = p.Lo; d[13] = p.Hi; d[14] = p.Contrast; d[15] = p.Decode ? 1 : 0;
            int n = 0;
            RegionGeometry.Visible(p.Regions, int.MaxValue, visRects, visColors);
            for (int k = 0; k < visRects.Count && n < MaxRects; k++)
            {
                var rr = Rectangle.Intersect(visRects[k], info.Rect);
                if (rr.Width <= 0 || rr.Height <= 0) continue;
                d[20 + n * 4] = (rr.Left - info.Rect.Left) / (float)w;
                d[21 + n * 4] = (rr.Top - info.Rect.Top) / (float)h;
                d[22 + n * 4] = (rr.Right - info.Rect.Left) / (float)w;
                d[23 + n * 4] = (rr.Bottom - info.Rect.Top) / (float)h;
                d[20 + MaxRects * 4 + n] = visColors[k] ? 0 : 1;
                n++;
            }
            d[16] = n;
            Marshal.Copy(d, 0, cbMem, d.Length);
            updateSubresource(context, cbuf, 0, IntPtr.Zero, cbMem, 0, 0);

            var none = new IntPtr[2];
            psSetSRV(context, 0, 2, none);
            iaSetTopology(context, 4 /* TRIANGLELIST */);
            vsSetShader(context, vs, IntPtr.Zero, 0);
            psSetSamplers(context, 0, 2, new[] { sampPoint, sampLinear });
            psSetCB(context, 0, 1, new[] { cbuf });

            // 1. 原畫面 → 小圖 1
            Viewport(sw, sh);
            omSetRT(context, 1, new[] { rtv1 }, IntPtr.Zero);
            psSetShader(context, psDown, IntPtr.Zero, 0);
            psSetSRV(context, 0, 1, new[] { srvDesk });
            draw(context, 3, 0);
            // 2. 小圖 1 → 小圖 2（周圍平均）
            omSetRT(context, 1, new[] { rtv2 }, IntPtr.Zero);
            psSetShader(context, psBlur, IntPtr.Zero, 0);
            psSetSRV(context, 0, 2, new[] { srvDesk, srv1 });
            draw(context, 3, 0);
            // 3. 輸出
            Viewport(w, h);
            omSetRT(context, 1, new[] { rtvBack }, IntPtr.Zero);
            psSetShader(context, psFinal, IntPtr.Zero, 0);
            psSetSRV(context, 0, 2, new[] { srvDesk, srv2 });
            draw(context, 3, 0);
            psSetSRV(context, 0, 2, none);
            int hr = present(swapChain, 0, 0);   // 不等垂直同步：畫好就交給系統，下一次合成就用上（合成畫面不會有撕裂）
            if (hr < 0) Dx.Check(hr, "Present");
        }

        void Viewport(int vw, int vh)
        {
            var vp = new Dx.VIEWPORT { Width = vw, Height = vh, MaxDepth = 1 };
            rsSetViewports(context, 1, ref vp);
        }

        public void Dispose()
        {
            if (context != IntPtr.Zero) Dx.Fn<Dx.VoidFn>(context, 110)(context);   // ClearState
            foreach (var p in new[] { sampLinear, sampPoint, cbuf, psFinal, psBlur, psDown, vs, rtv2, rtv1, srv2, srv1, small2, small1,
                                      srvDesk, deskTex, rtvBack, backBuffer, visual, target, dcomp, swapChain, dupl, dxgiDevice,
                                      context, device, output1, output, adapter, factory })
                if (p != IntPtr.Zero) Marshal.Release(p);
            sampLinear = sampPoint = cbuf = psFinal = psBlur = psDown = vs = rtv2 = rtv1 = srv2 = srv1 = small2 = small1 = IntPtr.Zero;
            srvDesk = deskTex = rtvBack = backBuffer = visual = target = dcomp = swapChain = dupl = dxgiDevice = IntPtr.Zero;
            context = device = output1 = output = adapter = factory = IntPtr.Zero;
            Marshal.FreeHGlobal(cbMem);
        }
    }

    // ───────────────────────── DirectX 介面（只宣告用得到的） ─────────────────────────
    static class Dx
    {
        public static readonly Guid IID_IDXGIFactory1 = new Guid("770aae78-f26f-4dba-a829-253c83d1b387");
        public static readonly Guid IID_IDXGIFactory2 = new Guid("50c83a1c-e072-4c48-87b0-3630fa36a6d0");
        public static readonly Guid IID_IDXGIOutput1 = new Guid("00cddea8-939b-4b83-a340-a685226666cc");
        public static readonly Guid IID_IDXGIDevice = new Guid("54ec77fa-1377-44e6-8c32-88fd5f44c84c");
        public static readonly Guid IID_IDXGIDevice1 = new Guid("77db970f-6276-48ba-ba28-070143b4392c");
        public static readonly Guid IID_ID3D11Texture2D = new Guid("6f15aaf2-d208-4e89-9ab4-489535d34f9c");
        public static readonly Guid IID_IDCompositionDevice = new Guid("c37ea93a-e7aa-450d-b16f-9746cb0407f3");

        public class OutputInfo
        {
            public int Adapter, Output, Rotation;
            public Rectangle Rect;   // 螢幕實際像素座標
        }

        // 所有接在桌面上的螢幕
        public static List<OutputInfo> ListOutputs()
        {
            var list = new List<OutputInfo>();
            Guid iid = IID_IDXGIFactory1;
            IntPtr f;
            Check(CreateDXGIFactory1(ref iid, out f), "CreateDXGIFactory1");
            try
            {
                var enumAdapters = Fn<EnumFn>(f, 12);
                for (uint a = 0; ; a++)
                {
                    IntPtr ad;
                    if (enumAdapters(f, a, out ad) < 0) break;
                    try
                    {
                        var enumOutputs = Fn<EnumFn>(ad, 7);
                        for (uint o = 0; ; o++)
                        {
                            IntPtr op;
                            if (enumOutputs(ad, o, out op) < 0) break;
                            try
                            {
                                OUTPUT_DESC d;
                                if (Fn<OutputDescFn>(op, 7)(op, out d) >= 0 && d.Attached != 0)
                                {
                                    var rect = Rectangle.FromLTRB(d.Left, d.Top, d.Right, d.Bottom);
                                    // 再跟系統確認一次這個螢幕的實際像素位置（呼叫的人要在 DpiScope 裡）
                                    var mi = new MONITORINFO { cbSize = Marshal.SizeOf(typeof(MONITORINFO)) };
                                    if (d.Monitor != IntPtr.Zero && GetMonitorInfo(d.Monitor, ref mi))
                                        rect = Rectangle.FromLTRB(mi.Left, mi.Top, mi.Right, mi.Bottom);
                                    list.Add(new OutputInfo { Adapter = (int)a, Output = (int)o, Rotation = d.Rotation, Rect = rect });
                                }
                            }
                            finally { Marshal.Release(op); }
                        }
                    }
                    finally { Marshal.Release(ad); }
                }
            }
            finally { Marshal.Release(f); }
            return list;
        }

        public static void Check(int hr, string what)
        {
            if (hr < 0) throw new Exception(what + " 失敗（0x" + hr.ToString("X8") + "）");
        }

        // 從 COM 物件的函式表拿第 slot 個函式
        public static T Fn<T>(IntPtr obj, int slot) where T : class
        {
            IntPtr vtbl = Marshal.ReadIntPtr(obj);
            IntPtr fp = Marshal.ReadIntPtr(vtbl, slot * IntPtr.Size);
            return (T)(object)Marshal.GetDelegateForFunctionPointer(fp, typeof(T));
        }

        [DllImport("dxgi.dll")] public static extern int CreateDXGIFactory1(ref Guid iid, out IntPtr factory);
        [DllImport("d3d11.dll")]
        public static extern int D3D11CreateDevice(IntPtr adapter, int driverType, IntPtr software, uint flags, IntPtr levels,
            uint numLevels, uint sdkVersion, out IntPtr device, out int level, out IntPtr context);
        [DllImport("dcomp.dll")] public static extern int DCompositionCreateDevice(IntPtr dxgiDevice, ref Guid iid, out IntPtr device);
        [DllImport("d3dcompiler_47.dll", CharSet = CharSet.Ansi)]
        public static extern int D3DCompile(byte[] src, UIntPtr size, string name, IntPtr defines, IntPtr include,
            string entry, string target, uint flags1, uint flags2, out IntPtr code, out IntPtr errors);
        [DllImport("user32.dll")] public static extern bool SetWindowDisplayAffinity(IntPtr hwnd, uint affinity);
        [DllImport("user32.dll")] public static extern bool GetMonitorInfo(IntPtr monitor, ref MONITORINFO info);

        [StructLayout(LayoutKind.Sequential)]
        public struct MONITORINFO
        {
            public int cbSize;
            public int Left, Top, Right, Bottom;
            public int WorkLeft, WorkTop, WorkRight, WorkBottom;
            public uint Flags;
        }
        [DllImport("user32.dll")] public static extern bool SetLayeredWindowAttributes(IntPtr hwnd, uint key, byte alpha, uint flags);
        [DllImport("user32.dll")] public static extern bool ShowWindow(IntPtr hwnd, int cmd);
        [DllImport("user32.dll")] public static extern bool SetWindowPos(IntPtr hwnd, IntPtr after, int x, int y, int cx, int cy, uint flags);

        // ── 結構 ──
        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
        public struct OUTPUT_DESC
        {
            [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)] public string DeviceName;
            public int Left, Top, Right, Bottom;
            public int Attached, Rotation;
            public IntPtr Monitor;
        }

        [StructLayout(LayoutKind.Sequential)]
        public struct OUTDUPL_DESC
        {
            public uint Width, Height, RefreshNum, RefreshDen;
            public int Format, ScanlineOrdering, Scaling, Rotation, DesktopImageInSystemMemory;
        }

        [StructLayout(LayoutKind.Sequential)]
        public struct FRAME_INFO
        {
            public long LastPresentTime, LastMouseUpdateTime;
            public uint AccumulatedFrames;
            public int RectsCoalesced, ProtectedContentMaskedOut, PointerX, PointerY, PointerVisible;
            public uint TotalMetadataBufferSize, PointerShapeBufferSize;
        }

        [StructLayout(LayoutKind.Sequential)]
        public struct SWAP_CHAIN_DESC1
        {
            public uint Width, Height;
            public int Format, Stereo;
            public uint SampleCount, SampleQuality, BufferUsage, BufferCount;
            public int Scaling, SwapEffect, AlphaMode;
            public uint Flags;
        }

        [StructLayout(LayoutKind.Sequential)]
        public struct TEX2D_DESC
        {
            public uint Width, Height, MipLevels, ArraySize;
            public int Format;
            public uint SampleCount, SampleQuality;
            public int Usage;
            public uint BindFlags, CPUAccessFlags, MiscFlags;
        }

        [StructLayout(LayoutKind.Sequential)]
        public struct BUFFER_DESC
        {
            public uint ByteWidth;
            public int Usage;
            public uint BindFlags, CPUAccessFlags, MiscFlags, StructureByteStride;
        }

        [StructLayout(LayoutKind.Sequential)]
        public struct SAMPLER_DESC
        {
            public int Filter, AddressU, AddressV, AddressW;
            public float MipLODBias;
            public uint MaxAnisotropy;
            public int ComparisonFunc;
            public float Border0, Border1, Border2, Border3, MinLOD, MaxLOD;
        }

        [StructLayout(LayoutKind.Sequential)]
        public struct VIEWPORT { public float X, Y, Width, Height, MinDepth, MaxDepth; }

        // ── 函式型別（第一個參數是物件自己） ──
        [UnmanagedFunctionPointer(CallingConvention.StdCall)] public delegate int EnumFn(IntPtr self, uint index, out IntPtr result);
        [UnmanagedFunctionPointer(CallingConvention.StdCall)] public delegate int OutputDescFn(IntPtr self, out OUTPUT_DESC desc);
        [UnmanagedFunctionPointer(CallingConvention.StdCall)] public delegate int DuplicateOutputFn(IntPtr self, IntPtr device, out IntPtr dupl);
        [UnmanagedFunctionPointer(CallingConvention.StdCall)] public delegate void DuplDescFn(IntPtr self, out OUTDUPL_DESC desc);
        [UnmanagedFunctionPointer(CallingConvention.StdCall)] public delegate int AcquireFn(IntPtr self, uint timeoutMs, out FRAME_INFO info, out IntPtr resource);
        [UnmanagedFunctionPointer(CallingConvention.StdCall)] public delegate int HrFn(IntPtr self);
        [UnmanagedFunctionPointer(CallingConvention.StdCall)] public delegate int UintFn(IntPtr self, uint value);
        [UnmanagedFunctionPointer(CallingConvention.StdCall)] public delegate void VoidFn(IntPtr self);
        [UnmanagedFunctionPointer(CallingConvention.StdCall)] public delegate int CreateSCForCompositionFn(IntPtr self, IntPtr device, ref SWAP_CHAIN_DESC1 desc, IntPtr restrictTo, out IntPtr swapChain);
        [UnmanagedFunctionPointer(CallingConvention.StdCall)] public delegate int PresentFn(IntPtr self, uint syncInterval, uint flags);
        [UnmanagedFunctionPointer(CallingConvention.StdCall)] public delegate int GetBufferFn(IntPtr self, uint index, ref Guid iid, out IntPtr surface);
        [UnmanagedFunctionPointer(CallingConvention.StdCall)] public delegate int CreateTargetFn(IntPtr self, IntPtr hwnd, int topmost, out IntPtr target);
        [UnmanagedFunctionPointer(CallingConvention.StdCall)] public delegate int CreateVisualFn(IntPtr self, out IntPtr visual);
        [UnmanagedFunctionPointer(CallingConvention.StdCall)] public delegate int SetPtrFn(IntPtr self, IntPtr p);
        [UnmanagedFunctionPointer(CallingConvention.StdCall)] public delegate int CreateBufferFn(IntPtr self, ref BUFFER_DESC desc, IntPtr init, out IntPtr buffer);
        [UnmanagedFunctionPointer(CallingConvention.StdCall)] public delegate int CreateTexture2DFn(IntPtr self, ref TEX2D_DESC desc, IntPtr init, out IntPtr tex);
        [UnmanagedFunctionPointer(CallingConvention.StdCall)] public delegate int CreateViewFn(IntPtr self, IntPtr resource, IntPtr desc, out IntPtr view);
        [UnmanagedFunctionPointer(CallingConvention.StdCall)] public delegate int CreateShaderFn(IntPtr self, IntPtr code, UIntPtr length, IntPtr linkage, out IntPtr shader);
        [UnmanagedFunctionPointer(CallingConvention.StdCall)] public delegate int CreateSamplerFn(IntPtr self, ref SAMPLER_DESC desc, out IntPtr sampler);
        [UnmanagedFunctionPointer(CallingConvention.StdCall)] public delegate void SetArrayFn(IntPtr self, uint start, uint count, [In] IntPtr[] items);
        [UnmanagedFunctionPointer(CallingConvention.StdCall)] public delegate void SetShaderFn(IntPtr self, IntPtr shader, IntPtr classInstances, uint count);
        [UnmanagedFunctionPointer(CallingConvention.StdCall)] public delegate void DrawFn(IntPtr self, uint vertexCount, uint start);
        [UnmanagedFunctionPointer(CallingConvention.StdCall)] public delegate void TopologyFn(IntPtr self, int topology);
        [UnmanagedFunctionPointer(CallingConvention.StdCall)] public delegate void OMSetRTFn(IntPtr self, uint count, [In] IntPtr[] rtvs, IntPtr dsv);
        [UnmanagedFunctionPointer(CallingConvention.StdCall)] public delegate void ViewportsFn(IntPtr self, uint count, ref VIEWPORT vp);
        [UnmanagedFunctionPointer(CallingConvention.StdCall)] public delegate void CopyResourceFn(IntPtr self, IntPtr dst, IntPtr src);
        [UnmanagedFunctionPointer(CallingConvention.StdCall)] public delegate void UpdateSubresourceFn(IntPtr self, IntPtr resource, uint sub, IntPtr box, IntPtr data, uint rowPitch, uint depthPitch);
        [UnmanagedFunctionPointer(CallingConvention.StdCall)] public delegate IntPtr BlobPtrFn(IntPtr self);
        [UnmanagedFunctionPointer(CallingConvention.StdCall)] public delegate UIntPtr BlobSizeFn(IntPtr self);
    }
}
