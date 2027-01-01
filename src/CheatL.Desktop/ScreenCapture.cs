using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;
using System.Windows;
using System.Windows.Media.Imaging;
using System.Windows.Media;
using CheatL.Assistant;
using Windows.Globalization;
using Windows.Graphics.Imaging;
using Windows.Media.Ocr;
using Windows.Storage.Streams;

namespace CheatL.Desktop;

internal sealed record ScreenTarget(nint Handle,int ProcessId,long StartTicks,string GameKey,string Label)
{
    public override string ToString()=>Label;
}
internal static class ScreenCapture
{
    [StructLayout(LayoutKind.Sequential)] internal struct NativeRect{public int Left,Top,Right,Bottom;}
    [StructLayout(LayoutKind.Sequential)] struct NativePoint{public int X,Y;}
    [StructLayout(LayoutKind.Sequential)] struct BitmapInfo{public uint Size;public int Width,Height;public ushort Planes,Bits;public uint Compression,ImageSize;public int XPels,YPels;public uint Used,Important;}
    delegate bool EnumProc(nint handle,nint state);
    [DllImport("user32.dll")] static extern bool EnumWindows(EnumProc callback,nint state);
    [DllImport("user32.dll")] static extern bool IsWindowVisible(nint handle);
    [DllImport("user32.dll")] static extern bool IsIconic(nint handle);
    [DllImport("user32.dll")] static extern bool IsWindow(nint handle);
    [DllImport("user32.dll")] static extern bool PrintWindow(nint hwnd, nint hdcBlt, uint nFlags);
    [DllImport("user32.dll",CharSet=CharSet.Unicode)] static extern int GetWindowText(nint handle,StringBuilder text,int max);
    [DllImport("user32.dll")] static extern uint GetWindowThreadProcessId(nint handle,out uint pid);
    [DllImport("user32.dll")] internal static extern nint GetForegroundWindow();
    [DllImport("user32.dll")] static extern bool GetClientRect(nint handle,out NativeRect rect);
    [DllImport("user32.dll")] static extern bool ClientToScreen(nint handle,ref NativePoint point);
    [DllImport("user32.dll")] static extern nint GetDC(nint handle);
    [DllImport("user32.dll")] static extern int ReleaseDC(nint handle,nint dc);
    [DllImport("gdi32.dll")] static extern nint CreateCompatibleDC(nint dc);
    [DllImport("gdi32.dll")] static extern bool DeleteDC(nint dc);
    [DllImport("gdi32.dll")] static extern nint CreateDIBSection(nint dc,ref BitmapInfo info,uint usage,out nint bits,nint section,uint offset);
    [DllImport("gdi32.dll")] static extern nint SelectObject(nint dc,nint value);
    [DllImport("gdi32.dll")] static extern bool DeleteObject(nint value);
    [DllImport("gdi32.dll",SetLastError=true)] static extern bool BitBlt(nint dest,int x,int y,int w,int h,nint source,int sx,int sy,uint flags);
    [DllImport("dwmapi.dll")] internal static extern int DwmFlush();
    [DllImport("user32.dll")] internal static extern bool SetWindowDisplayAffinity(nint handle,uint affinity);
    [DllImport("user32.dll")] internal static extern int GetSystemMetrics(int index);
    public static IReadOnlyList<ScreenTarget> Targets()
    {
        var targets=new List<ScreenTarget>();
        EnumWindows((hwnd,_)=>{
            if(targets.Count>=128 || !IsWindowVisible(hwnd))return true;
            GetWindowThreadProcessId(hwnd,out uint pid);if(pid==Environment.ProcessId)return true;
            var title=new StringBuilder(260);GetWindowText(hwnd,title,title.Capacity);if(title.Length==0)return true;
            try
            {
                using var process=Process.GetProcessById((int)pid);
                string path=process.MainModule?.FileName??"";if(path.Length==0)return true;
                targets.Add(new(hwnd,(int)pid,process.StartTime.ToUniversalTime().Ticks,ScreenPreferencesStore.GameKey(path),title+" · "+process.ProcessName));
            }
            catch(Win32Exception){}catch(InvalidOperationException){}catch(ArgumentException){}
            return true;
        },0);
        return targets;
    }
    public static bool Alive(ScreenTarget target)
    {
        if(!IsWindow(target.Handle))return false;
        GetWindowThreadProcessId(target.Handle,out uint pid);if(pid!=target.ProcessId)return false;
        try{using var p=Process.GetProcessById(target.ProcessId);return p.StartTime.ToUniversalTime().Ticks==target.StartTicks;}catch{return false;}
    }
    public static bool Foreground(ScreenTarget target)=>Alive(target) && !IsIconic(target.Handle) && GetForegroundWindow()==target.Handle;
    internal static ScreenTarget? ConnectedForeground(int processId, long startTicks)
    {
        if (processId <= 0 || startTicks <= 0) return null;
        nint handle = GetForegroundWindow();
        if (handle == 0 || !IsWindowVisible(handle)) return null;
        var target = new ScreenTarget(handle, processId, startTicks, "", "");
        return Foreground(target) ? target : null;
    }

    internal static ScreenTarget? FindProcessWindow(int processId, long startTicks)
    {
        if (processId <= 0 || startTicks <= 0) return null;
        nint bestHwnd = 0;
        long bestArea = 0;
        EnumWindows((hwnd, _) =>
        {
            if (!IsWindowVisible(hwnd) || IsIconic(hwnd)) return true;
            GetWindowThreadProcessId(hwnd, out uint pid);
            if ((int)pid != processId) return true;
            if (!GetClientRect(hwnd, out var rect)) return true;
            long area = (long)Math.Max(0, rect.Right) * Math.Max(0, rect.Bottom);
            if (area >= 64 * 64 && area > bestArea)
            {
                bestArea = area;
                bestHwnd = hwnd;
            }
            return true;
        }, 0);
        if (bestHwnd == 0) return null;
        var target = new ScreenTarget(bestHwnd, processId, startTicks, "", "");
        return Alive(target) ? target : null;
    }

    internal static BitmapSource CaptureWindowForOcr(ScreenTarget target)
    {
        if (!Alive(target) || IsIconic(target.Handle) || !GetClientRect(target.Handle, out var r)
            || r.Right < 64 || r.Bottom < 64 || r.Right > 8192 || r.Bottom > 8192)
            throw new InvalidOperationException("未找到可见的游戏窗口，请先切到窗口化或无边框模式并取消最小化。");

        int w = r.Right, h = r.Bottom;
        BitmapSource image = CopyFromWindowPrintOrDc(target.Handle, w, h);
        // Cap to <= 2560px so Windows offline OCR stays fast (< 200ms) even on 4K displays.
        double limit = Math.Min(2560.0, Math.Max(1024.0, OcrEngine.MaxImageDimension));
        double scale = limit / Math.Max(image.PixelWidth, image.PixelHeight);
        if (scale < 1.0)
        {
            var scaled = new TransformedBitmap(image, new ScaleTransform(scale, scale));
            scaled.Freeze();
            image = scaled;
        }
        return image;
    }

    static BitmapSource CopyFromWindowPrintOrDc(nint hwnd, int w, int h)
    {
        nint screen = GetDC(hwnd), memory = 0, bitmap = 0, old = 0;
        try
        {
            memory = CreateCompatibleDC(screen);
            var info = new BitmapInfo { Size = (uint)Marshal.SizeOf<BitmapInfo>(), Width = w, Height = -h, Planes = 1, Bits = 32 };
            bitmap = CreateDIBSection(screen, ref info, 0, out nint bits, 0, 0);
            if (screen == 0 || memory == 0 || bitmap == 0 || bits == 0)
                throw new InvalidOperationException("系统截图资源不可用。");
            old = SelectObject(memory, bitmap);
            // PW_RENDERFULLCONTENT (0x2) captures DX11/DX12/DWM content even when TTC Window 2 is in front of the game.
            bool ok = PrintWindow(hwnd, memory, 0x00000002) || BitBlt(memory, 0, 0, w, h, screen, 0, 0, 0x00CC0020);
            if (!ok)
                throw new InvalidOperationException("窗口无法截图，请使用窗口化或无边框模式。");
            byte[] pixels = new byte[checked(w * h * 4)];
            Marshal.Copy(bits, pixels, 0, pixels.Length);
            var image = BitmapSource.Create(w, h, 96, 96, PixelFormats.Bgr32, null, pixels, w * 4);
            image.Freeze();
            return image;
        }
        finally
        {
            if (old != 0) SelectObject(memory, old);
            if (bitmap != 0) DeleteObject(bitmap);
            if (memory != 0) DeleteDC(memory);
            if (screen != 0) ReleaseDC(hwnd, screen);
        }
    }

    internal static async Task<IReadOnlyList<CheatL.Core.OcrWordBox>> RecognizeWordBoxesAsync(BitmapSource image, CancellationToken token)
    {
        var langs = HudVisualAnchorService.RecognitionLanguages(Languages());
        if (langs.Length == 0)
            throw new InvalidOperationException("本机未安装可用的 Windows 离线 OCR 语言包。");
        var lang = langs[0];

        // Extract raw BGRA pixels once so we can run fast 2x adaptive-histogram contrast-stretched OCR on all
        // 4 HUD corner zones (handles dimmed/paused/dark semi-transparent DX12 HUDs reliably in ~100ms, 0 VRAM),
        // then fall back to full-frame OCR if corners yielded < 2 clustered numbers (e.g. centered RPG status modals).
        BitmapSource bgra = image.Format == PixelFormats.Bgr32 || image.Format == PixelFormats.Bgra32
            ? image
            : new FormatConvertedBitmap(image, PixelFormats.Bgra32, null, 0);
        int w = bgra.PixelWidth, h = bgra.PixelHeight;
        byte[] src = new byte[checked(w * h * 4)];
        bgra.CopyPixels(src, w * 4, 0);

        var zones = new (int X, int Y, int W, int H)[]
        {
            (0, h - Math.Max(64, (int)(h * 0.36)), Math.Max(64, (int)(w * 0.28)), Math.Max(64, (int)(h * 0.36))),
            (0, 0, Math.Max(64, (int)(w * 0.36)), Math.Max(64, (int)(h * 0.20))),
            (Math.Max(0, w - Math.Max(64, (int)(w * 0.36))), 0, Math.Max(64, (int)(w * 0.36)), Math.Max(64, (int)(h * 0.20))),
            (Math.Max(0, w - Math.Max(64, (int)(w * 0.28))), h - Math.Max(64, (int)(h * 0.36)), Math.Max(64, (int)(w * 0.28)), Math.Max(64, (int)(h * 0.36))),
        };

        var boxes = new List<CheatL.Core.OcrWordBox>(128);
        var seen = new HashSet<string>(StringComparer.Ordinal);
        void AddUnique(CheatL.Core.OcrWordBox box)
        {
            string key = $"{box.Text}|{(int)Math.Round(box.X / 8.0)}|{(int)Math.Round(box.Y / 8.0)}";
            if (seen.Add(key)) boxes.Add(box);
        }

        async Task ScanZoneAsync((int X, int Y, int W, int H) z, bool invertDarkHud, bool useMaxChannel)
        {
            token.ThrowIfCancellationRequested();
            int zw = Math.Min(z.W, w - z.X), zh = Math.Min(z.H, h - z.Y);
            if (zw < 32 || zh < 32) return;
            var enhanced = BuildAdaptiveContrastUpscaledCrop(src, w, h, z.X, z.Y, zw, zh, invertDarkHud, useMaxChannel);
            if (enhanced.PixelWidth > OcrEngine.MaxImageDimension || enhanced.PixelHeight > OcrEngine.MaxImageDimension)
                return;
            var ocr = await RecognizeWords(enhanced, lang, token).ConfigureAwait(false);
            foreach (var line in ocr.Lines)
            {
                foreach (var word in line.Words)
                {
                    if (string.IsNullOrWhiteSpace(word.Text)) continue;
                    var b = word.BoundingRect;
                    AddUnique(new CheatL.Core.OcrWordBox(word.Text, z.X + b.X / 2.0, z.Y + b.Y / 2.0, b.Width / 2.0, b.Height / 2.0));
                }
            }
        }

        // Pass 1: 4 HUD corners using max-channel HSV-V contrast stretch (preserves vivid red HP / blue MP / gold text on dark HUDs).
        foreach (var z in zones)
            await ScanZoneAsync(z, invertDarkHud: true, useMaxChannel: true).ConfigureAwait(false);

        // Pass 2: If corners did not yield a multi-value cluster, also inspect top-center & bottom-center HUD bars
        // (covers centered RTS/SLG resource strips and centered RPG/ARPG HP/MP/hotbar panels).
        var cornerCheck = CheatL.Core.NativeSmartLocate.ExtractOcrNumberClusters(boxes);
        if (cornerCheck.Values.Count < 2)
        {
            var centerZones = new (int X, int Y, int W, int H)[]
            {
                ((int)(w * 0.24), 0, Math.Max(64, (int)(w * 0.52)), Math.Max(64, (int)(h * 0.18))),
                ((int)(w * 0.24), Math.Max(0, h - Math.Max(64, (int)(h * 0.24))), Math.Max(64, (int)(w * 0.52)), Math.Max(64, (int)(h * 0.24))),
            };
            foreach (var cz in centerZones)
                await ScanZoneAsync(cz, invertDarkHud: true, useMaxChannel: true).ConfigureAwait(false);
            cornerCheck = CheatL.Core.NativeSmartLocate.ExtractOcrNumberClusters(boxes);
        }

        // Pass 3: If dark-HUD corner/center OCR still did not find a strong multi-value cluster, run raw full-frame OCR
        // (covers light-theme RPG status sheets and centered popups).
        if (cornerCheck.Values.Count < 2)
        {
            var fullOcr = await RecognizeWords(bgra, lang, token).ConfigureAwait(false);
            foreach (var line in fullOcr.Lines)
            {
                foreach (var word in line.Words)
                {
                    if (string.IsNullOrWhiteSpace(word.Text)) continue;
                    var b = word.BoundingRect;
                    AddUnique(new CheatL.Core.OcrWordBox(word.Text, b.X, b.Y, b.Width, b.Height));
                }
            }
        }
        return boxes;
    }

    internal static BitmapSource BuildAdaptiveContrastUpscaledCrop(byte[] src, int sw, int sh, int rx, int ry, int rw, int rh, bool invertDarkHud, bool useMaxChannel = false)
    {
        int total = rw * rh;
        int[] hist = new int[256];
        byte[] lum = new byte[total];
        int idx = 0;
        for (int y = 0; y < rh; y++)
        {
            int rowBase = (ry + y) * sw + rx;
            for (int x = 0; x < rw; x++)
            {
                int si = (rowBase + x) * 4;
                byte l = useMaxChannel
                    ? Math.Max(src[si + 2], Math.Max(src[si + 1], src[si]))
                    : (byte)((src[si + 2] * 77 + src[si + 1] * 150 + src[si] * 29) >> 8);
                lum[idx++] = l;
                hist[l]++;
            }
        }

        int pLo = 0, pHi = 255, acc = 0;
        int medTarget = Math.Max(1, total / 2);
        for (int v = 0; v < 256; v++) { acc += hist[v]; if (acc >= medTarget) { pLo = v; break; } }
        acc = 0;
        int peakTarget = Math.Max(1, (int)(total * 0.004));
        for (int v = 255; v >= 0; v--) { acc += hist[v]; if (acc >= peakTarget) { pHi = v; break; } }
        int span = Math.Max(12, pHi - pLo);

        int ow = rw * 2, oh = rh * 2;
        byte[] dst = new byte[checked(ow * oh * 4)];
        for (int y = 0; y < rh; y++)
        {
            int srcRow = y * rw;
            int dstRow0 = (y * 2) * ow;
            int dstRow1 = (y * 2 + 1) * ow;
            for (int x = 0; x < rw; x++)
            {
                int norm = Math.Clamp((lum[srcRow + x] - pLo) * 255 / span, 0, 255);
                byte v = invertDarkHud ? (byte)(255 - norm) : (byte)norm;
                int d0 = (dstRow0 + x * 2) * 4;
                int d1 = d0 + 4;
                int d2 = (dstRow1 + x * 2) * 4;
                int d3 = d2 + 4;
                dst[d0] = dst[d0 + 1] = dst[d0 + 2] = v; dst[d0 + 3] = 255;
                dst[d1] = dst[d1 + 1] = dst[d1 + 2] = v; dst[d1 + 3] = 255;
                dst[d2] = dst[d2 + 1] = dst[d2 + 2] = v; dst[d2 + 3] = 255;
                dst[d3] = dst[d3 + 1] = dst[d3 + 2] = v; dst[d3 + 3] = 255;
            }
        }
        var img = BitmapSource.Create(ow, oh, 96, 96, PixelFormats.Bgr32, null, dst, ow * 4);
        img.Freeze();
        return img;
    }

    internal static string WindowTitle(ScreenTarget target)
    {
        if (!Foreground(target)) return "";
        var title = new StringBuilder(260);
        GetWindowText(target.Handle, title, title.Capacity);
        return title.ToString();
    }

    internal static BitmapSource CaptureHudBand(ScreenTarget target, bool bottom)
    {
        if (!Foreground(target) || !GetClientRect(target.Handle, out var client))
            throw new InvalidOperationException("目标窗口当前不可采样。");
        var band = HudBandBounds(client.Right, client.Bottom, bottom);
        // A client DC and SRCCOPY omit the desktop-wide translation capture and CAPTUREBLT layered windows.
        var image = CopyFromDc(target.Handle, band.X, band.Y, band.Width, band.Height, 0x00CC0020);
        if (!Foreground(target) || !GetClientRect(target.Handle, out var after)
            || after.Right != client.Right || after.Bottom != client.Bottom)
            throw new InvalidOperationException("采样期间目标窗口发生变化。");
        return image;
    }

    internal static BitmapSource CaptureHudPanel(ScreenTarget target)
    {
        if (!Foreground(target) || !GetClientRect(target.Handle, out var before)
            || before.Right < 12 || before.Bottom < 12 || before.Right > 4096 || before.Bottom > 4096
            || (long)before.Right * before.Bottom > 8_388_608)
            throw new InvalidOperationException("前台客户区不在状态面板采样尺寸内。");
        var image = CopyFromDc(target.Handle, 0, 0, before.Right, before.Bottom, 0x00CC0020);
        if (!Foreground(target) || !GetClientRect(target.Handle, out var after)
            || after.Right != before.Right || after.Bottom != before.Bottom)
            throw new InvalidOperationException("采样期间目标客户区已变更。");
        return image;
    }

    internal static Int32Rect HudBandBounds(int width, int clientHeight, bool bottom)
    {
        int height = (int)Math.Floor(clientHeight * .15);
        if (width < 12 || height < 12 || width > 8192 || height > 1080 || (long)width * height > 4194304)
            throw new InvalidOperationException("目标客户区条带超出采样尺寸。");
        return new(0, bottom ? clientHeight - height : 0, width, height);
    }
    // Coordinates are physical screen pixels. WPF overlays explicitly convert at their own HWND's DPI.
    public static Rect ClientBounds(ScreenTarget target)
    {
        if(!Alive(target) || IsIconic(target.Handle) || !GetClientRect(target.Handle,out var r))throw new InvalidOperationException("目标窗口已关闭或最小化，请重新选择。");
        var point=new NativePoint();if(!ClientToScreen(target.Handle,ref point))throw new InvalidOperationException("无法取得目标窗口位置。");
        if(r.Right<20 || r.Bottom<20)throw new InvalidOperationException("目标窗口过小。");
        return new(point.X,point.Y,r.Right,r.Bottom);
    }
    public static Rect RegionBounds(ScreenTarget target,ScreenRegion region)
    {
        if(!region.Valid)throw new ArgumentException("区域无效，请重新框选。");
        var b=ClientBounds(target);
        return new(Math.Round(b.X+b.Width*region.X),Math.Round(b.Y+b.Height*region.Y),Math.Max(1,Math.Round(b.Width*region.Width)),Math.Max(1,Math.Round(b.Height*region.Height)));
    }
    public static BitmapSource Capture(ScreenTarget target,ScreenRegion region)
    {
        if(!Foreground(target))throw new InvalidOperationException("请切回选定游戏窗口，再按翻译快捷键；切走时不截图。");
        Rect r=RegionBounds(target,region);
        var desktop=new Rect(GetSystemMetrics(76),GetSystemMetrics(77),GetSystemMetrics(78),GetSystemMetrics(79));
        if(!desktop.Contains(r))throw new InvalidOperationException("识别区域部分移出屏幕，请移动游戏窗口或重新框选。");
        int w=(int)r.Width,h=(int)r.Height;
        if(w<12 || h<12 || w>1920 || h>1080 || (long)w*h>2073600)throw new InvalidOperationException("区域需介于12×12和1920×1080像素；请只框选文字。");
        return CopyFromDc(0, (int)r.X, (int)r.Y, w, h, 0x40CC0020);
    }

    static BitmapSource CopyFromDc(nint window, int x, int y, int w, int h, uint flags)
    {
        nint screen=GetDC(window),memory=0,bitmap=0,old=0;
        try
        {
            memory=CreateCompatibleDC(screen);var info=new BitmapInfo{Size=(uint)Marshal.SizeOf<BitmapInfo>(),Width=w,Height=-h,Planes=1,Bits=32};
            bitmap=CreateDIBSection(screen,ref info,0,out nint bits,0,0);
            if(screen==0 || memory==0 || bitmap==0 || bits==0)throw new InvalidOperationException("系统截图资源不可用。");
            old=SelectObject(memory,bitmap);
            if(!BitBlt(memory,0,0,w,h,screen,x,y,flags))throw new InvalidOperationException("窗口无法截图，请使用窗口化或无边框模式。");
            byte[] pixels=new byte[checked(w*h*4)];Marshal.Copy(bits,pixels,0,pixels.Length);
            var image=BitmapSource.Create(w,h,96,96,PixelFormats.Bgr32,null,pixels,w*4);image.Freeze();return image;
        }
        finally{if(old!=0)SelectObject(memory,old);if(bitmap!=0)DeleteObject(bitmap);if(memory!=0)DeleteDC(memory);if(screen!=0)ReleaseDC(window,screen);}
    }
    public static string[] Languages()=>OcrEngine.AvailableRecognizerLanguages.Select(l=>l.LanguageTag).ToArray();
    public static async Task<string> Recognize(BitmapSource image,string language,CancellationToken token)
    {
        var result=await RecognizeWords(image,language,token);
        string text=string.Join("\n",result.Lines.Select(l=>l.Text));
        ScreenTranslation.Normalize(text);return text;
    }

    internal static async Task<OcrResult> RecognizeWords(BitmapSource image,string language,CancellationToken token)
    {
        token.ThrowIfCancellationRequested();var engine=OcrEngine.TryCreateFromLanguage(new Language(language));
        if(engine==null)throw new InvalidOperationException("未安装该OCR语言。请在Windows语言设置添加相应语言的OCR功能；本工具不自动下载安装。");
        if(image.PixelWidth>OcrEngine.MaxImageDimension || image.PixelHeight>OcrEngine.MaxImageDimension)throw new InvalidOperationException("识别区域超过系统OCR上限。");
        byte[] pixels=new byte[checked(image.PixelWidth*image.PixelHeight*4)];image.CopyPixels(pixels,image.PixelWidth*4,0);
        using var writer=new DataWriter();writer.WriteBytes(pixels);var buffer=writer.DetachBuffer();
        using var software=SoftwareBitmap.CreateCopyFromBuffer(buffer,BitmapPixelFormat.Bgra8,image.PixelWidth,image.PixelHeight,BitmapAlphaMode.Ignore);
        var result=await engine.RecognizeAsync(software).AsTask(token);token.ThrowIfCancellationRequested();return result;
    }
}
