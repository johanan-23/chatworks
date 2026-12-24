using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using System.Text;
using ClaudeSW.Core.Storage;

namespace ClaudeSW.AddIn.Host
{
    /// <summary>
    /// SOLIDWORKS' dark theme leaves the Task Pane title bar and the strip beside it light grey, with white text.
    /// The colour is fixed in SOLIDWORKS and has no option, so the pixels are remapped right after it paints them.
    /// Everything runs on the UI thread. If the windows can't be found, SOLIDWORKS keeps its own look.
    /// </summary>
    internal sealed class TaskPaneTitleBar : IDisposable
    {
        // SOLIDWORKS' title bar grey (#ABADB0) and what it becomes. Lighter pixels (text, icons) stay light.
        private const int FromR = 0xAB, FromG = 0xAD, FromB = 0xB0, To = 0x3A;
        private const int MaxStrip = 40; // px, allows for high DPI
        private static readonly byte[] MapR = Map(FromR), MapG = Map(FromG), MapB = Map(FromB);

        private readonly Dictionary<IntPtr, bool> _hooked = new Dictionary<IntPtr, bool>(); // window -> left strip only
        private readonly SubclassProc _proc; // kept alive while windows call it
        private bool _dark, _failed, _logged;

        public TaskPaneTitleBar() { _proc = WndProc; }

        /// <summary>Call regularly: SOLIDWORKS can recreate the pane's windows. <paramref name="inPane"/> is any window inside the Task Pane.</summary>
        public void Update(bool dark, IntPtr inPane, IntPtr mainWindow)
        {
            if (_failed) return;
            if (dark)
            {
                var frame = FindFrame(inPane, mainWindow);
                if (frame != IntPtr.Zero)
                {
                    var header = FindWindowEx(frame, IntPtr.Zero, null, "header");
                    if (header != IntPtr.Zero)
                    {
                        Hook(header, false);
                        for (var c = GetWindow(header, GW_CHILD); c != IntPtr.Zero; c = GetWindow(c, GW_HWNDNEXT)) Hook(c, false);
                    }
                    // One per tab; only the current tab's is visible.
                    for (var f = FindWindowEx(frame, IntPtr.Zero, null, "swInnerFrame"); f != IntPtr.Zero; f = FindWindowEx(frame, f, null, "swInnerFrame"))
                        Hook(f, true);
                }
                if (!_logged) { _logged = true; Log.Info($"Task Pane title bar: frame {(frame == IntPtr.Zero ? "not found" : "found")}, {_hooked.Count} windows"); }
            }
            if (dark == _dark) return;
            _dark = dark;
            RepaintAll();
        }

        private void Hook(IntPtr h, bool stripOnly)
        {
            if (_hooked.ContainsKey(h) || !SetWindowSubclass(h, _proc, SubclassId, IntPtr.Zero)) return;
            _hooked[h] = stripOnly;
            Repaint(h);
        }

        private void RepaintAll() { foreach (var h in _hooked.Keys) Repaint(h); }

        /// <summary>Asks for a repaint of the whole window, border included.</summary>
        private static void Repaint(IntPtr h) => RedrawWindow(h, IntPtr.Zero, IntPtr.Zero, RDW_INVALIDATE | RDW_ERASE | RDW_FRAME);

        private IntPtr WndProc(IntPtr h, uint msg, IntPtr w, IntPtr l, UIntPtr id, IntPtr data)
        {
            if (msg == WM_NCDESTROY)
            {
                RemoveWindowSubclass(h, _proc, SubclassId);
                _hooked.Remove(h);
                return DefSubclassProc(h, msg, w, l);
            }
            if (_hooked.TryGetValue(h, out var stripOnly) && stripOnly)
            {
                var r = DefSubclassProc(h, msg, w, l);
                if (_dark && (msg == WM_NCPAINT || msg == WM_PAINT)) FillStrip(h);
                return r;
            }
            var recolour = msg == WM_PAINT && _dark && !_failed;
            // Repaint the whole window so pixels already remapped are never remapped twice.
            if (recolour) InvalidateRect(h, IntPtr.Zero, true);
            var result = DefSubclassProc(h, msg, w, l);
            if (recolour)
            {
                try { Recolour(h); }
                catch (Exception e) { _failed = true; Log.Warn("Task Pane title bar left as is: " + e.Message); }
            }
            return result;
        }

        /// <summary>The strip is the inner frame's left border, outside its client area, so it needs a window DC.</summary>
        private static void FillStrip(IntPtr h)
        {
            var child = GetWindow(h, GW_CHILD);
            if (child == IntPtr.Zero || !GetWindowRect(h, out var frame) || !GetWindowRect(child, out var inside)) return;
            var strip = new RECT { Right = inside.Left - frame.Left, Bottom = frame.Bottom - frame.Top };
            if (strip.Right <= 0 || strip.Right > MaxStrip) return;
            var dc = GetWindowDC(h);
            if (dc == IntPtr.Zero) return;
            var brush = CreateSolidBrush(To << 16 | To << 8 | To);
            FillRect(dc, ref strip, brush);
            DeleteObject(brush);
            ReleaseDC(h, dc);
        }

        private void Recolour(IntPtr h)
        {
            if (!GetClientRect(h, out var r)) return;
            int width = r.Right, height = r.Bottom;
            if (width <= 0 || height <= 0) return;

            // Child windows are clipped out: they remap their own pixels.
            var dc = GetDCEx(h, IntPtr.Zero, DCX_CACHE | DCX_CLIPCHILDREN | DCX_CLIPSIBLINGS);
            if (dc == IntPtr.Zero) return;
            IntPtr mem = IntPtr.Zero, dib = IntPtr.Zero, old = IntPtr.Zero;
            try
            {
                var info = new BITMAPINFOHEADER { Size = Marshal.SizeOf(typeof(BITMAPINFOHEADER)), Width = width, Height = -height, Planes = 1, BitCount = 32 };
                mem = CreateCompatibleDC(dc);
                dib = CreateDIBSection(dc, ref info, 0, out var bits, IntPtr.Zero, 0);
                if (mem == IntPtr.Zero || dib == IntPtr.Zero) return;
                old = SelectObject(mem, dib);
                if (!BitBlt(mem, 0, 0, width, height, dc, 0, 0, SRCCOPY)) return;
                GdiFlush();
                var px = new int[width * height];
                Marshal.Copy(bits, px, 0, px.Length);
                for (var i = 0; i < px.Length; i++)
                {
                    var c = px[i];
                    px[i] = MapR[(c >> 16) & 0xFF] << 16 | MapG[(c >> 8) & 0xFF] << 8 | MapB[c & 0xFF];
                }
                Marshal.Copy(px, 0, bits, px.Length);
                BitBlt(dc, 0, 0, width, height, mem, 0, 0, SRCCOPY);
            }
            finally
            {
                if (old != IntPtr.Zero) SelectObject(mem, old);
                if (dib != IntPtr.Zero) DeleteObject(dib);
                if (mem != IntPtr.Zero) DeleteDC(mem);
                ReleaseDC(h, dc);
            }
        }

        /// <summary>Straight lines through (0, 0), (from, To) and (255, 255), so antialiased text stays smooth.</summary>
        private static byte[] Map(int from)
        {
            var map = new byte[256];
            for (var v = 0; v < 256; v++)
                map[v] = (byte)(v <= from ? v * To / from : To + (v - from) * (255 - To) / (255 - from));
            return map;
        }

        private static IntPtr FindFrame(IntPtr inPane, IntPtr mainWindow)
        {
            for (var h = inPane; h != IntPtr.Zero; h = GetAncestor(h, GA_PARENT))
                if (IsFrame(h)) return h;
            var found = IntPtr.Zero;
            if (mainWindow != IntPtr.Zero)
                EnumChildWindows(mainWindow, (h, _) => { if (!IsFrame(h)) return true; found = h; return false; }, IntPtr.Zero);
            return found;
        }

        private static bool IsFrame(IntPtr h)
        {
            var text = new StringBuilder(16);
            GetWindowText(h, text, text.Capacity);
            return text.ToString() == "EM Frame" && FindWindowEx(h, IntPtr.Zero, null, "header") != IntPtr.Zero;
        }

        /// <summary>Must run before the add-in unloads, or SOLIDWORKS would call into unloaded code.</summary>
        public void Dispose()
        {
            _dark = false;
            foreach (var h in new List<IntPtr>(_hooked.Keys))
            {
                RemoveWindowSubclass(h, _proc, SubclassId);
                Repaint(h);
            }
            _hooked.Clear();
        }

        // ------------------------------------------------------------------ Win32

        private static readonly UIntPtr SubclassId = new UIntPtr(0x4357);
        private const uint WM_PAINT = 0x000F, WM_NCDESTROY = 0x0082, WM_NCPAINT = 0x0085, RDW_INVALIDATE = 0x1, RDW_ERASE = 0x4, RDW_FRAME = 0x400, GW_HWNDNEXT = 2, GW_CHILD = 5, GA_PARENT = 1;
        private const uint DCX_CACHE = 0x2, DCX_CLIPCHILDREN = 0x8, DCX_CLIPSIBLINGS = 0x10, SRCCOPY = 0x00CC0020;

        private delegate IntPtr SubclassProc(IntPtr h, uint msg, IntPtr w, IntPtr l, UIntPtr id, IntPtr data);
        private delegate bool EnumProc(IntPtr h, IntPtr l);
        [StructLayout(LayoutKind.Sequential)] private struct RECT { public int Left, Top, Right, Bottom; }
        [StructLayout(LayoutKind.Sequential)] private struct BITMAPINFOHEADER
        {
            public int Size, Width, Height; public short Planes, BitCount;
            public int Compression, SizeImage, XPelsPerMeter, YPelsPerMeter, ClrUsed, ClrImportant;
        }

        [DllImport("comctl32.dll")] private static extern bool SetWindowSubclass(IntPtr h, SubclassProc proc, UIntPtr id, IntPtr data);
        [DllImport("comctl32.dll")] private static extern bool RemoveWindowSubclass(IntPtr h, SubclassProc proc, UIntPtr id);
        [DllImport("comctl32.dll")] private static extern IntPtr DefSubclassProc(IntPtr h, uint msg, IntPtr w, IntPtr l);
        [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern IntPtr FindWindowEx(IntPtr parent, IntPtr after, string cls, string text);
        [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern int GetWindowText(IntPtr h, StringBuilder s, int max);
        [DllImport("user32.dll")] private static extern bool EnumChildWindows(IntPtr h, EnumProc proc, IntPtr l);
        [DllImport("user32.dll")] private static extern IntPtr GetAncestor(IntPtr h, uint flags);
        [DllImport("user32.dll")] private static extern IntPtr GetWindow(IntPtr h, uint cmd);
        [DllImport("user32.dll")] private static extern bool GetClientRect(IntPtr h, out RECT r);
        [DllImport("user32.dll")] private static extern bool GetWindowRect(IntPtr h, out RECT r);
        [DllImport("user32.dll")] private static extern bool RedrawWindow(IntPtr h, IntPtr rect, IntPtr region, uint flags);
        [DllImport("user32.dll")] private static extern IntPtr GetWindowDC(IntPtr h);
        [DllImport("user32.dll")] private static extern int FillRect(IntPtr dc, ref RECT r, IntPtr brush);
        [DllImport("gdi32.dll")] private static extern IntPtr CreateSolidBrush(int color);
        [DllImport("user32.dll")] private static extern bool InvalidateRect(IntPtr h, IntPtr rect, bool erase);
        [DllImport("user32.dll")] private static extern IntPtr GetDCEx(IntPtr h, IntPtr clip, uint flags);
        [DllImport("user32.dll")] private static extern int ReleaseDC(IntPtr h, IntPtr dc);
        [DllImport("gdi32.dll")] private static extern IntPtr CreateCompatibleDC(IntPtr dc);
        [DllImport("gdi32.dll")] private static extern bool DeleteDC(IntPtr dc);
        [DllImport("gdi32.dll")] private static extern IntPtr CreateDIBSection(IntPtr dc, ref BITMAPINFOHEADER info, uint usage, out IntPtr bits, IntPtr section, uint offset);
        [DllImport("gdi32.dll")] private static extern IntPtr SelectObject(IntPtr dc, IntPtr obj);
        [DllImport("gdi32.dll")] private static extern bool DeleteObject(IntPtr obj);
        [DllImport("gdi32.dll")] private static extern bool GdiFlush();
        [DllImport("gdi32.dll")] private static extern bool BitBlt(IntPtr dst, int x, int y, int w, int h, IntPtr src, int sx, int sy, uint rop);
    }
}
