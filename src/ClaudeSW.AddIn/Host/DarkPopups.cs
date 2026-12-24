using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using System.Text;
using ClaudeSW.Core.Storage;

namespace ClaudeSW.AddIn.Host
{
    /// <summary>
    /// SOLIDWORKS' dark theme stops at its main window: dialogs such as New Document, Modify and Options stay white.
    /// They are ordinary Windows dialogs on the UI thread, so each one is restyled as it opens: Windows' own dark
    /// control themes where they exist, dark control colours, and remapped pixels for controls that offer neither.
    /// Dialogs that are already dark (Open, Save As) are left alone. Any error turns this off, back to the normal look.
    /// </summary>
    internal sealed class DarkPopups : IDisposable
    {
        private enum Kind { ThemeOnly, Dialog, Print, ReadBack, Combo, RichEdit, Tree, List, Bordered, Group, Link }

        private const int Back = 0x2B2B2B, Field = 0x383838, Text = 0xF0F0F0; // greys, so BGR = RGB
        private readonly Dictionary<IntPtr, Kind> _windows = new Dictionary<IntPtr, Kind>();
        private readonly SubclassProc _proc; // both delegates are kept alive while Windows calls them
        private readonly HookProc _hookProc;
        private readonly IntPtr _backBrush = CreateSolidBrush(Back), _fieldBrush = CreateSolidBrush(Field);
        private IntPtr _hook;
        private bool _failed;
        private bool _styling; // our own colour changes in a number box
        private bool _light; // a control is being drawn off screen in its light look, to be remapped

        public DarkPopups() { _proc = WndProc; _hookProc = OnHook; }

        /// <summary>Call regularly on the UI thread.</summary>
        public void Update(bool dark)
        {
            if (_failed) return;
            if (!dark) { Restore(); return; }
            if (_hook == IntPtr.Zero)
            {
                _hook = SetWindowsHookEx(WH_CBT, _hookProc, IntPtr.Zero, GetCurrentThreadId());
                Log.Info("Dark popups: " + (_hook == IntPtr.Zero ? "hook failed" : "on"));
            }
            DarkenOpen();
        }

        /// <summary>Dialogs that were already open, controls added since, and popups that open without being activated.</summary>
        private void DarkenOpen()
        {
            var open = new List<IntPtr>();
            EnumThreadWindows(GetCurrentThreadId(), (h, l) => { if (IsWindowVisible(h)) open.Add(h); return true; }, IntPtr.Zero);
            foreach (var h in open)
                Guard(() =>
                {
                    var cls = ClassOf(h);
                    if (cls == "#32770" || IsSuggestionList(h, cls)) Darken(h);
                    else if (cls == "tooltips_class32" && !_windows.ContainsKey(h)) Theme(h, "DarkMode_Explorer");
                });
        }

        /// <summary>The list under a number box ("Units", global variables): a popup holding nothing but a list box.</summary>
        private static bool IsSuggestionList(IntPtr h, string cls)
        {
            if (!cls.StartsWith("Afx:", StringComparison.Ordinal) || (GetWindowLong(h, GWL_STYLE) & WS_POPUP) == 0) return false;
            var child = GetWindow(h, GW_CHILD);
            return child != IntPtr.Zero && ClassOf(child) == "ListBox" && GetWindow(child, GW_HWNDNEXT) == IntPtr.Zero;
        }

        private IntPtr OnHook(int code, IntPtr w, IntPtr l)
        {
            // Sent after the dialog has built its controls and before it is first painted.
            if (code == HCBT_ACTIVATE && !_failed) Guard(() => { if (ClassOf(w) == "#32770") Darken(w); });
            return CallNextHookEx(_hook, code, w, l);
        }

        private void Guard(Action a)
        {
            try { a(); }
            catch (Exception e) { _failed = true; Log.Warn("Popups left as they are: " + e.Message); }
        }

        private void Darken(IntPtr dialog)
        {
            var children = new List<IntPtr>();
            var fileDialog = false;
            EnumChildWindows(dialog, (h, l) => { children.Add(h); fileDialog |= ClassOf(h) == "DUIViewWndClassName"; return true; }, IntPtr.Zero);
            if (fileDialog) return; // Windows darkens these itself

            var changed = false;
            if (!_windows.ContainsKey(dialog))
            {
                var on = 1;
                DwmSetWindowAttribute(dialog, DWMWA_USE_IMMERSIVE_DARK_MODE, ref on, 4);
                changed = AddDialog(dialog);
            }
            foreach (var h in children) if (!_windows.ContainsKey(h)) changed |= Style(h);
            if (changed) RedrawWindow(dialog, IntPtr.Zero, IntPtr.Zero, RDW_INVALIDATE | RDW_ERASE | RDW_FRAME | RDW_ALLCHILDREN);
        }

        private bool Style(IntPtr h)
        {
            var style = GetWindowLong(h, GWL_STYLE);
            var cls = ClassOf(h);
            switch (cls)
            {
                case "#32770": return AddDialog(h);
                case "Button":
                    var type = style & 0xF;
                    if (type == BS_GROUPBOX) return Add(h, Kind.Group);
                    if (type == BS_OWNERDRAW) return Add(h, IsOwnDrawing(h) ? Kind.ReadBack : Kind.ThemeOnly); // else see WM_DRAWITEM
                    // Check boxes, radio buttons, group boxes and command links have black text in the dark theme,
                    // and buttons in the "Save modified documents" kind of prompt ignore it.
                    if ((type >= 2 && type <= 9) || type >= 0xE || ClassOf(GetParent(h)) == "CtrlNotifySink") return Add(h, Kind.Print);
                    return Theme(h, "DarkMode_Explorer");
                case "Edit":
                    if ((style & (WS_VSCROLL | WS_HSCROLL)) == 0) return Theme(h, "DarkMode_CFD");
                    SetWindowTheme(h, "DarkMode_Explorer", null); // has dark scroll bars, but a white border
                    return Add(h, Kind.Bordered);
                case "Static" when (style & SS_NOTIFY) != 0 && (style & 0x1F) <= 2: return Add(h, Kind.Link);
                case "ListBox":
                    SetWindowTheme(h, "DarkMode_Explorer", null);
                    return Add(h, Kind.Bordered);
                case "ScrollBar": return Theme(h, "DarkMode_Explorer");
                case "ComboBox":
                    SetWindowTheme(h, "DarkMode_CFD", null);
                    var info = new COMBOBOXINFO { Size = Marshal.SizeOf(typeof(COMBOBOXINFO)) };
                    if (GetComboBoxInfo(h, ref info) && info.List != IntPtr.Zero) SetWindowTheme(info.List, "DarkMode_Explorer", null);
                    return Add(h, Kind.Combo);
                case "SysTreeView32":
                    SetWindowTheme(h, "DarkMode_Explorer", null);
                    SendMessage(h, TVM_SETBKCOLOR, IntPtr.Zero, (IntPtr)Field);
                    SendMessage(h, TVM_SETTEXTCOLOR, IntPtr.Zero, (IntPtr)Text);
                    return Add(h, Kind.Tree);
                case "SysListView32":
                    SetWindowTheme(h, "DarkMode_Explorer", null);
                    SendMessage(h, LVM_SETBKCOLOR, IntPtr.Zero, (IntPtr)Field);
                    SendMessage(h, LVM_SETTEXTBKCOLOR, IntPtr.Zero, (IntPtr)Field);
                    SendMessage(h, LVM_SETTEXTCOLOR, IntPtr.Zero, (IntPtr)Text);
                    return Add(h, Kind.List);
                case "SysTabControl32": case "msctls_updown32": case "SysHeader32": return Add(h, Kind.Print);
                case "RICHEDIT50W":
                    if (!Add(h, Kind.RichEdit)) return false;
                    RichColours(h, Field, Text);
                    return true;
                case "NECSPIN": case "CustomNumericCtrl": case "DirectUIHWND": return Add(h, Kind.ReadBack);
                default:
                    if (cls.StartsWith("AfxWnd", StringComparison.Ordinal)) return Add(h, Kind.ReadBack);
                    _windows[h] = Kind.ThemeOnly; // labels take their colours from the dialog; toolbars are already dark
                    return false;
            }
        }

        /// <summary>
        /// The theme is only for a dialog's own scroll bars. Prompts such as "Save modified documents" must not get it:
        /// they would take its dark background but keep black text.
        /// </summary>
        private bool AddDialog(IntPtr h)
        {
            if ((GetWindowLong(h, GWL_STYLE) & (WS_VSCROLL | WS_HSCROLL)) != 0) SetWindowTheme(h, "DarkMode_Explorer", null);
            return Add(h, Kind.Dialog);
        }

        /// <summary>SOLIDWORKS' number box draws its own buttons instead of having the dialog do it.</summary>
        private static bool IsOwnDrawing(IntPtr h) => ClassOf(GetParent(h)) == "CustomNumericCtrl" || ClassOf(GetParent(h)).StartsWith("AfxWnd", StringComparison.Ordinal);

        private bool Theme(IntPtr h, string name) { SetWindowTheme(h, name, null); return Add(h, Kind.ThemeOnly); }

        private bool Add(IntPtr h, Kind kind)
        {
            if (!SetWindowSubclass(h, _proc, SubclassId, IntPtr.Zero)) return false;
            _windows[h] = kind;
            return true;
        }

        private IntPtr WndProc(IntPtr h, uint msg, IntPtr w, IntPtr l, UIntPtr id, IntPtr data)
        {
            if (msg == WM_NCDESTROY)
            {
                RemoveWindowSubclass(h, _proc, SubclassId);
                _windows.Remove(h);
                return DefSubclassProc(h, msg, w, l);
            }
            if (_failed || !_windows.TryGetValue(h, out var kind)) return DefSubclassProc(h, msg, w, l);
            switch (msg)
            {
                case WM_CTLCOLOREDIT: case WM_CTLCOLORLISTBOX: case WM_CTLCOLORBTN: case WM_CTLCOLORDLG: case WM_CTLCOLORSTATIC:
                    return ControlColour(DefSubclassProc(h, msg, w, l), msg, w);
                case WM_ERASEBKGND when kind == Kind.Dialog:
                    if (GetClientRect(h, out var client)) FillRect(w, ref client, _light ? GetStockObject(WHITE_BRUSH) : _backBrush);
                    return (IntPtr)1;
                case WM_DRAWITEM: return DrawItem(h, w, l);
                case WM_PARENTNOTIFY when kind == Kind.Dialog && ((int)(long)w & 0xFFFF) == WM_CREATE:
                    PostMessage(h, RescanMessage, IntPtr.Zero, IntPtr.Zero); // once the new page has its controls
                    break;
                case WM_PAINT when kind == Kind.Print || kind == Kind.Group:
                    if (PaintPrinted(h, kind == Kind.Group)) return IntPtr.Zero;
                    break;
                case WM_PAINT when kind == Kind.ReadBack:
                    InvalidateRect(h, IntPtr.Zero, true); // whole window with its background, so no pixel is remapped twice
                    var painted = DefSubclassProc(h, msg, w, l);
                    Guard(() => PaintReadBack(h, s => s.Remap()));
                    return painted;
                case WM_PAINT when kind == Kind.Dialog && !_light:
                    var drawn = DefSubclassProc(h, msg, w, l);
                    Guard(() => PaintReadBack(h, s => s.RemapLight())); // light areas it painted itself, such as a message box's button row
                    return drawn;
                case WM_PAINT when kind == Kind.Link:
                    var label = DefSubclassProc(h, msg, w, l);
                    Guard(() => PaintReadBack(h, s => s.RemapLinks()));
                    return label;
                case WM_CHAR when kind == Kind.RichEdit:
                case WM_SETTEXT when kind == Kind.RichEdit:
                case EM_REPLACESEL when kind == Kind.RichEdit:
                case EM_SETTEXTEX when kind == Kind.RichEdit:
                case EM_STREAMIN when kind == Kind.RichEdit:
                case EM_SETCHARFORMAT when kind == Kind.RichEdit && !_styling:
                    var edited = DefSubclassProc(h, msg, w, l);
                    // SOLIDWORKS resets the text to black here, and typing can open a list of units.
                    if (IsWindow(h) && _windows.ContainsKey(h)) Guard(() => KeepRichText(h));
                    if (msg == WM_CHAR) PostMessage(h, RescanMessage, IntPtr.Zero, IntPtr.Zero);
                    return edited;
                case WM_NCPAINT when kind == Kind.Bordered:
                    var framed = DefSubclassProc(h, msg, w, l);
                    PaintBorder(h);
                    return framed;
                case BM_SETCHECK: case BM_SETSTATE: case WM_ENABLE: case WM_SETFOCUS: case WM_KILLFOCUS: case WM_SETTEXT:
                    if (kind != Kind.Print && kind != Kind.Group) break;
                    var set = DefSubclassProc(h, msg, w, l);
                    InvalidateRect(h, IntPtr.Zero, false); // these can draw straight to the screen
                    return set;
                case EM_SETBKGNDCOLOR when kind == Kind.RichEdit && !_styling:
                    if (w != IntPtr.Zero || IsGrey((int)(long)l)) { w = IntPtr.Zero; l = (IntPtr)Field; }
                    break;
                case TVM_SETBKCOLOR when kind == Kind.Tree && IsGrey((int)(long)l):
                case LVM_SETBKCOLOR when kind == Kind.List && IsGrey((int)(long)l):
                    l = (IntPtr)Field;
                    break;
            }
            if (msg == RescanMessage)
            {
                DarkenOpen();
                return IntPtr.Zero;
            }
            return DefSubclassProc(h, msg, w, l);
        }

        private IntPtr ControlColour(IntPtr brush, uint msg, IntPtr dc)
        {
            if (_light) { SetBkColor(dc, 0xFFFFFF); return GetStockObject(WHITE_BRUSH); }
            // A coloured background carries meaning (colour swatches, yellow messages): keep it and its text.
            if (!IsGrey(GetBkColor(dc))) return brush;
            var field = msg == WM_CTLCOLOREDIT || msg == WM_CTLCOLORLISTBOX;
            var text = GetTextColor(dc);
            SetTextColor(dc, IsGrey(text) ? Text : Lighten(text));
            SetBkColor(dc, field ? Field : Back);
            return field ? _fieldBrush : _backBrush;
        }

        /// <summary>Owner-drawn controls are drawn by the dialog: let it draw off screen, then remap.</summary>
        private IntPtr DrawItem(IntPtr h, IntPtr w, IntPtr l)
        {
            var item = (DRAWITEMSTRUCT)Marshal.PtrToStructure(l, typeof(DRAWITEMSTRUCT));
            var r = item.Rect;
            if (_light || item.CtlType == ODT_MENU || r.Right <= r.Left || r.Bottom <= r.Top) return DefSubclassProc(h, WM_DRAWITEM, w, l);
            var result = IntPtr.Zero;
            using (var s = new Surface(item.Dc, r.Right - r.Left, r.Bottom - r.Top))
            {
                if (!s.Ok) return DefSubclassProc(h, WM_DRAWITEM, w, l);
                var font = SelectObject(s.Dc, GetCurrentObject(item.Dc, OBJ_FONT));
                SetViewportOrgEx(s.Dc, -r.Left, -r.Top, IntPtr.Zero);
                var dcField = l + (int)Marshal.OffsetOf(typeof(DRAWITEMSTRUCT), "Dc");
                Marshal.WriteIntPtr(dcField, s.Dc);
                _light = true;
                try { result = DefSubclassProc(h, WM_DRAWITEM, w, l); }
                finally { _light = false; Marshal.WriteIntPtr(dcField, item.Dc); }
                SetViewportOrgEx(s.Dc, 0, 0, IntPtr.Zero);
                SelectObject(s.Dc, font);
                var highlighted = (item.State & ODS_SELECTED) != 0 && (item.CtlType == ODT_LISTBOX || item.CtlType == ODT_COMBOBOX) && !IsGrey(GetPixel(s.Dc, 1, 0));
                if (!highlighted && (item.CtlType != ODT_STATIC || !s.RemapLabel())) s.Remap(pictures: true);
                BitBlt(item.Dc, r.Left, r.Top, s.Width, s.Height, s.Dc, 0, 0, SRCCOPY);
            }
            return result;
        }

        /// <summary>Has the control draw itself light off screen, remaps that, and shows only the result.</summary>
        private bool PaintPrinted(IntPtr h, bool frameOnly)
        {
            if (!GetClientRect(h, out var r) || r.Right <= 0 || r.Bottom <= 0) return false;
            var dc = BeginPaint(h, out var ps);
            if (dc == IntPtr.Zero) return false;
            try
            {
                using (var s = new Surface(dc, r.Right, r.Bottom))
                {
                    if (!s.Ok) return true;
                    _light = true;
                    try { SendMessage(h, WM_PRINTCLIENT, s.Dc, (IntPtr)(PRF_CLIENT | PRF_ERASEBKGND)); }
                    finally { _light = false; }
                    s.Remap();
                    if (frameOnly) // the controls inside a group box are its siblings: never paint over them
                    {
                        var font = SelectObject(s.Dc, SendMessage(h, WM_GETFONT, IntPtr.Zero, IntPtr.Zero));
                        GetTextExtentPoint32(s.Dc, "X", 1, out var x);
                        SelectObject(s.Dc, font);
                        ExcludeClipRect(dc, 3, x.Height + 1, r.Right - 3, r.Bottom - 3);
                    }
                    BitBlt(dc, 0, 0, s.Width, s.Height, s.Dc, 0, 0, SRCCOPY);
                }
            }
            finally { EndPaint(h, ref ps); }
            return true;
        }

        private static void PaintReadBack(IntPtr h, Func<Surface, bool> remap)
        {
            if (!GetClientRect(h, out var r) || r.Right <= 0 || r.Bottom <= 0) return;
            // Child windows are clipped out: they are styled on their own.
            // Overlapping siblings only count if they do when the control paints: the Options search box lies partly
            // under the tabs, and links under group boxes, and both still paint in full.
            var siblings = (GetWindowLong(h, GWL_STYLE) & WS_CLIPSIBLINGS) != 0 ? DCX_CLIPSIBLINGS : 0;
            var dc = GetDCEx(h, IntPtr.Zero, DCX_CACHE | DCX_CLIPCHILDREN | siblings);
            if (dc == IntPtr.Zero) return;
            try
            {
                using (var s = new Surface(dc, r.Right, r.Bottom))
                {
                    if (!s.Ok || !BitBlt(s.Dc, 0, 0, s.Width, s.Height, dc, 0, 0, SRCCOPY)) return;
                    if (remap(s)) BitBlt(dc, 0, 0, s.Width, s.Height, s.Dc, 0, 0, SRCCOPY);
                }
            }
            finally { ReleaseDC(h, dc); }
        }

        private static void PaintBorder(IntPtr h)
        {
            if ((GetWindowLong(h, GWL_EXSTYLE) & WS_EX_CLIENTEDGE) == 0 || !GetWindowRect(h, out var r)) return;
            var dc = GetWindowDC(h);
            if (dc == IntPtr.Zero) return;
            var outer = new RECT { Right = r.Right - r.Left, Bottom = r.Bottom - r.Top };
            var inner = new RECT { Left = 1, Top = 1, Right = outer.Right - 1, Bottom = outer.Bottom - 1 };
            IntPtr line = CreateSolidBrush(0x6E6E6E), fill = CreateSolidBrush(Field);
            FrameRect(dc, ref outer, line);
            FrameRect(dc, ref inner, fill);
            DeleteObject(line);
            DeleteObject(fill);
            ReleaseDC(h, dc);
        }

        /// <summary>Colours only: change events are off and the "edited" flag is kept, so SOLIDWORKS sees no edit.</summary>
        private void RichColours(IntPtr h, int back, int text)
        {
            _styling = true;
            var mask = SendMessage(h, EM_SETEVENTMASK, IntPtr.Zero, IntPtr.Zero);
            var modified = SendMessage(h, EM_GETMODIFY, IntPtr.Zero, IntPtr.Zero);
            SendMessage(h, EM_SETBKGNDCOLOR, IntPtr.Zero, (IntPtr)back);
            var format = new CHARFORMAT { Size = Marshal.SizeOf(typeof(CHARFORMAT)), Mask = CFM_COLOR, Color = text, Face = "" };
            SendMessage(h, EM_SETCHARFORMAT, (IntPtr)SCF_DEFAULT, ref format);
            SendMessage(h, EM_SETCHARFORMAT, (IntPtr)SCF_ALL, ref format);
            SendMessage(h, EM_SETCHARFORMAT, (IntPtr)SCF_SELECTION, ref format); // what is typed next
            SendMessage(h, EM_SETMODIFY, modified, IntPtr.Zero);
            SendMessage(h, EM_SETEVENTMASK, IntPtr.Zero, mask);
            _styling = false;
        }

        private void KeepRichText(IntPtr h)
        {
            var now = new CHARFORMAT { Size = Marshal.SizeOf(typeof(CHARFORMAT)), Face = "" };
            SendMessage(h, EM_GETCHARFORMAT, (IntPtr)SCF_SELECTION, ref now);
            // Real colours, such as red for an error, are left alone.
            if ((now.Effects & CFE_AUTOCOLOR) != 0 || (IsGrey(now.Color) && now.Color != Text)) RichColours(h, Field, Text);
        }

        private void Restore()
        {
            if (_hook != IntPtr.Zero) { UnhookWindowsHookEx(_hook); _hook = IntPtr.Zero; }
            if (_windows.Count == 0) return;
            foreach (var w in new List<KeyValuePair<IntPtr, Kind>>(_windows))
            {
                var h = w.Key;
                RemoveWindowSubclass(h, _proc, SubclassId);
                if (!IsWindow(h)) continue;
                if (w.Value == Kind.Dialog) { var off = 0; DwmSetWindowAttribute(h, DWMWA_USE_IMMERSIVE_DARK_MODE, ref off, 4); }
                else if (w.Value == Kind.RichEdit) RichColours(h, GetSysColor(COLOR_WINDOW), GetSysColor(COLOR_WINDOWTEXT));
                else if (w.Value == Kind.Tree) { SendMessage(h, TVM_SETBKCOLOR, IntPtr.Zero, (IntPtr)(-1)); SendMessage(h, TVM_SETTEXTCOLOR, IntPtr.Zero, (IntPtr)(-1)); }
                else if (w.Value == Kind.List)
                {
                    SendMessage(h, LVM_SETBKCOLOR, IntPtr.Zero, (IntPtr)GetSysColor(COLOR_WINDOW));
                    SendMessage(h, LVM_SETTEXTBKCOLOR, IntPtr.Zero, (IntPtr)GetSysColor(COLOR_WINDOW));
                    SendMessage(h, LVM_SETTEXTCOLOR, IntPtr.Zero, (IntPtr)GetSysColor(COLOR_WINDOWTEXT));
                }
                if (w.Value != Kind.RichEdit && w.Value != Kind.ReadBack) SetWindowTheme(h, null, null);
                RedrawWindow(h, IntPtr.Zero, IntPtr.Zero, RDW_INVALIDATE | RDW_ERASE | RDW_FRAME);
            }
            _windows.Clear();
        }

        public void Dispose()
        {
            Restore();
            DeleteObject(_backBrush);
            DeleteObject(_fieldBrush);
        }

        private static bool IsGrey(int c)
        {
            int r = c & 0xFF, g = (c >> 8) & 0xFF, b = (c >> 16) & 0xFF;
            return Math.Max(r, Math.Max(g, b)) - Math.Min(r, Math.Min(g, b)) < 32;
        }

        /// <summary>Halfway to white: links and warnings keep their hue and become readable.</summary>
        private static int Lighten(int c) => ((c & 0xFEFEFE) >> 1) + 0x7F7F7F;

        private static string ClassOf(IntPtr h) { var s = new StringBuilder(64); GetClassName(h, s, s.Capacity); return s.ToString(); }

        /// <summary>An off-screen bitmap, white to start with.</summary>
        private sealed class Surface : IDisposable
        {
            public readonly IntPtr Dc;
            public readonly int Width, Height;
            private readonly IntPtr _bitmap, _old, _bits;

            public Surface(IntPtr like, int width, int height)
            {
                Width = width; Height = height;
                var info = new BITMAPINFOHEADER { Size = Marshal.SizeOf(typeof(BITMAPINFOHEADER)), Width = width, Height = -height, Planes = 1, BitCount = 32 };
                Dc = CreateCompatibleDC(like);
                _bitmap = CreateDIBSection(like, ref info, 0, out _bits, IntPtr.Zero, 0);
                if (!Ok) return;
                _old = SelectObject(Dc, _bitmap);
                PatBlt(Dc, 0, 0, width, height, WHITENESS);
            }

            public bool Ok => Dc != IntPtr.Zero && _bitmap != IntPtr.Zero;

            /// <summary>
            /// Light greys become dark and dark ones light. Colours keep their hue, with dark blue text turning light
            /// blue; in pictures they stay as they are. False if it was already dark.
            /// </summary>
            public bool Remap(bool pictures = false)
            {
                GdiFlush();
                var px = new int[Width * Height];
                Marshal.Copy(_bits, px, 0, px.Length);
                long sum = 0;
                foreach (var c in px) sum += (c >> 8) & 0xFF;
                if (sum < px.Length * 110L) return false;
                var result = new int[px.Length];
                for (var y = 0; y < Height; y++)
                    for (var x = 0; x < Width; x++)
                    {
                        // Judge colour over a few pixels: the colour fringes of smoothed text average out to grey.
                        int red = 0, green = 0, blue = 0, row = y * Width, n = 0;
                        for (var k = Math.Max(0, x - 2); k <= Math.Min(Width - 1, x + 2); k++, n++)
                        {
                            var p = px[row + k];
                            red += (p >> 16) & 0xFF; green += (p >> 8) & 0xFF; blue += p & 0xFF;
                        }
                        var spread = (Math.Max(red, Math.Max(green, blue)) - Math.Min(red, Math.Min(green, blue))) / n;
                        var keep = Math.Max(0, Math.Min(64, spread - 24)); // 64 = a real colour
                        var c = px[row + x];
                        int r = (c >> 16) & 0xFF, g = (c >> 8) & 0xFF, b = c & 0xFF;
                        var shift = pictures ? 0 : 255 - Math.Max(r, Math.Max(g, b)) - Math.Min(r, Math.Min(g, b)); // flips lightness only
                        result[row + x] = Mix(r, shift, keep) << 16 | Mix(g, shift, keep) << 8 | Mix(b, shift, keep);
                    }
                px = result;
                Marshal.Copy(px, 0, _bits, px.Length);
                return true;
            }

            /// <summary>Only light grey areas become dark. Safe to repeat on the same pixels.</summary>
            public bool RemapLight()
            {
                GdiFlush();
                var px = new int[Width * Height];
                Marshal.Copy(_bits, px, 0, px.Length);
                var found = 0;
                for (var i = 0; i < px.Length; i++)
                {
                    var c = px[i] & 0xFFFFFF;
                    if ((c & 0xFF) < 0xEE || ((c >> 8) & 0xFF) < 0xEE || ((c >> 16) & 0xFF) < 0xEE) continue;
                    px[i] = Back;
                    found++;
                }
                if (found == 0) return false;
                Marshal.Copy(px, 0, _bits, px.Length);
                return true;
            }

            /// <summary>Dark blue link text becomes light blue. Safe to repeat.</summary>
            public bool RemapLinks()
            {
                GdiFlush();
                var px = new int[Width * Height];
                Marshal.Copy(_bits, px, 0, px.Length);
                var found = false;
                for (var i = 0; i < px.Length; i++)
                {
                    int r = (px[i] >> 16) & 0xFF, g = (px[i] >> 8) & 0xFF, b = px[i] & 0xFF;
                    if (b - Math.Max(r, g) < 50 || Math.Max(r, g) > 0x50) continue;
                    var strength = b - Math.Max(r, g); // smoothed edges are weaker
                    px[i] = Math.Min(255, r + strength * 90 / 255) << 16 | Math.Min(255, g + strength * 150 / 255) << 8 | b;
                    found = true;
                }
                if (found) Marshal.Copy(px, 0, _bits, px.Length);
                return found;
            }

            /// <summary>A label its owner draws, in whatever colours: light text on the dialog's background. False for lines and pictures.</summary>
            public bool RemapLabel()
            {
                if (Width < 8 || Height < 8) return false;
                GdiFlush();
                var px = new int[Width * Height];
                Marshal.Copy(_bits, px, 0, px.Length);
                int back = px[0] & 0xFF, most = 0;
                foreach (var c in px)
                {
                    int r = (c >> 16) & 0xFF, g = (c >> 8) & 0xFF, b = c & 0xFF;
                    if (Math.Max(r, Math.Max(g, b)) - Math.Min(r, Math.Min(g, b)) > 90) return false;
                    most = Math.Max(most, Math.Abs(g - back));
                }
                if (most < 8) return false;
                for (var i = 0; i < px.Length; i++)
                {
                    var v = Scale(Math.Min(255, Math.Abs(((px[i] >> 8) & 0xFF) - back) * 255 / most));
                    px[i] = v << 16 | v << 8 | v;
                }
                Marshal.Copy(px, 0, _bits, px.Length);
                return true;
            }

            private static int Mix(int v, int shift, int keep) => (Scale(255 - v) * (64 - keep) + (shift == 0 ? v : Scale(v + shift)) * keep) / 64;

            private static int Scale(int v) => (Back & 0xFF) + v * ((Text & 0xFF) - (Back & 0xFF)) / 255;

            public void Dispose()
            {
                if (_old != IntPtr.Zero) SelectObject(Dc, _old);
                if (_bitmap != IntPtr.Zero) DeleteObject(_bitmap);
                if (Dc != IntPtr.Zero) DeleteDC(Dc);
            }
        }

        private static readonly UIntPtr SubclassId = (UIntPtr)0x43575031;
        private const int WH_CBT = 5, HCBT_ACTIVATE = 5, GWL_STYLE = -16, GWL_EXSTYLE = -20, WS_POPUP = unchecked((int)0x80000000), SS_NOTIFY = 0x100, BS_GROUPBOX = 7, ODT_STATIC = 5, ODT_LISTBOX = 2, ODT_COMBOBOX = 3, ODS_SELECTED = 1, WS_CLIPSIBLINGS = 0x04000000, SCF_SELECTION = 1, CFE_AUTOCOLOR = 0x40000000, WS_EX_CLIENTEDGE = 0x200, BS_OWNERDRAW = 0xB, WS_VSCROLL = 0x200000, WS_HSCROLL = 0x100000,
            DWMWA_USE_IMMERSIVE_DARK_MODE = 20, OBJ_FONT = 6, WHITE_BRUSH = 0, ODT_MENU = 1, PRF_CLIENT = 4, PRF_ERASEBKGND = 8,
            SCF_DEFAULT = 0, SCF_ALL = 4, CFM_COLOR = 0x40000000, COLOR_WINDOW = 5, COLOR_WINDOWTEXT = 8;
        private const uint WM_CREATE = 0x0001, WM_SETFOCUS = 0x0007, WM_KILLFOCUS = 0x0008, WM_ENABLE = 0x000A, WM_SETTEXT = 0x000C, WM_PAINT = 0x000F,
            WM_ERASEBKGND = 0x0014, WM_DRAWITEM = 0x002B, WM_NCDESTROY = 0x0082, WM_NCPAINT = 0x0085, WM_CTLCOLOREDIT = 0x0133, WM_CTLCOLORLISTBOX = 0x0134,
            WM_CTLCOLORBTN = 0x0135, WM_CTLCOLORDLG = 0x0136, WM_CTLCOLORSTATIC = 0x0138, WM_PARENTNOTIFY = 0x0210, WM_PRINTCLIENT = 0x0318,
            BM_SETCHECK = 0x00F1, BM_SETSTATE = 0x00F3, EM_GETMODIFY = 0x00B8, EM_SETMODIFY = 0x00B9, EM_SETBKGNDCOLOR = 0x0443, EM_SETCHARFORMAT = 0x0444,
            EM_SETEVENTMASK = 0x0445, TVM_SETBKCOLOR = 0x111D, TVM_SETTEXTCOLOR = 0x111E, LVM_SETBKCOLOR = 0x1001, LVM_SETTEXTCOLOR = 0x1024,
            LVM_SETTEXTBKCOLOR = 0x1026, GW_CHILD = 5, GW_HWNDNEXT = 2, WM_CHAR = 0x0102, WM_GETFONT = 0x0031, EM_REPLACESEL = 0x00C2, EM_SETTEXTEX = 0x0461, EM_STREAMIN = 0x0449, EM_GETCHARFORMAT = 0x043A, RDW_INVALIDATE = 0x1, RDW_ERASE = 0x4, RDW_ALLCHILDREN = 0x80, RDW_FRAME = 0x400,
            DCX_CACHE = 0x2, DCX_CLIPCHILDREN = 0x8, DCX_CLIPSIBLINGS = 0x10, SRCCOPY = 0x00CC0020, WHITENESS = 0x00FF0062;
        private static readonly uint RescanMessage = RegisterWindowMessage("ChatWorks.DarkPopups.Rescan");

        private delegate IntPtr SubclassProc(IntPtr h, uint msg, IntPtr w, IntPtr l, UIntPtr id, IntPtr data);
        private delegate IntPtr HookProc(int code, IntPtr w, IntPtr l);
        private delegate bool EnumProc(IntPtr h, IntPtr l);

        [StructLayout(LayoutKind.Sequential)] private struct SIZE { public int Width, Height; }
        [StructLayout(LayoutKind.Sequential)] private struct RECT { public int Left, Top, Right, Bottom; }
        [StructLayout(LayoutKind.Sequential)] private struct DRAWITEMSTRUCT { public int CtlType, CtlId, ItemId, Action, State; public IntPtr Item, Dc; public RECT Rect; public IntPtr Data; }
        [StructLayout(LayoutKind.Sequential)] private struct COMBOBOXINFO { public int Size; public RECT Item, Button; public int State; public IntPtr Combo, Edit, List; }
        [StructLayout(LayoutKind.Sequential)] private struct BITMAPINFOHEADER { public int Size, Width, Height; public short Planes, BitCount; public int Compression, SizeImage, XPels, YPels, ClrUsed, ClrImportant; }
        [StructLayout(LayoutKind.Sequential)] private struct PAINTSTRUCT { public IntPtr Dc; public int Erase; public RECT Paint; public int Restore, IncUpdate; [MarshalAs(UnmanagedType.ByValArray, SizeConst = 32)] public byte[] Reserved; }
        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)] private struct CHARFORMAT { public int Size, Mask, Effects, Height, Offset, Color; public byte Script, Pitch; [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)] public string Face; }

        [DllImport("comctl32.dll")] private static extern bool SetWindowSubclass(IntPtr h, SubclassProc proc, UIntPtr id, IntPtr data);
        [DllImport("comctl32.dll")] private static extern bool RemoveWindowSubclass(IntPtr h, SubclassProc proc, UIntPtr id);
        [DllImport("comctl32.dll")] private static extern IntPtr DefSubclassProc(IntPtr h, uint msg, IntPtr w, IntPtr l);
        [DllImport("uxtheme.dll", CharSet = CharSet.Unicode)] private static extern int SetWindowTheme(IntPtr h, string app, string ids);
        [DllImport("dwmapi.dll")] private static extern int DwmSetWindowAttribute(IntPtr h, int attribute, ref int value, int size);
        [DllImport("kernel32.dll")] private static extern uint GetCurrentThreadId();
        [DllImport("user32.dll")] private static extern IntPtr SetWindowsHookEx(int id, HookProc proc, IntPtr module, uint thread);
        [DllImport("user32.dll")] private static extern bool UnhookWindowsHookEx(IntPtr hook);
        [DllImport("user32.dll")] private static extern IntPtr CallNextHookEx(IntPtr hook, int code, IntPtr w, IntPtr l);
        [DllImport("user32.dll")] private static extern bool EnumThreadWindows(uint thread, EnumProc proc, IntPtr l);
        [DllImport("user32.dll")] private static extern bool EnumChildWindows(IntPtr h, EnumProc proc, IntPtr l);
        [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern int GetClassName(IntPtr h, StringBuilder s, int n);
        [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern uint RegisterWindowMessage(string name);
        [DllImport("user32.dll")] private static extern bool IsWindow(IntPtr h);
        [DllImport("user32.dll")] private static extern bool IsWindowVisible(IntPtr h);
        [DllImport("user32.dll")] private static extern IntPtr GetParent(IntPtr h);
        [DllImport("user32.dll")] private static extern IntPtr GetWindow(IntPtr h, uint which);
        [DllImport("user32.dll")] private static extern int GetWindowLong(IntPtr h, int index);
        [DllImport("user32.dll")] private static extern int GetSysColor(int index);
        [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern IntPtr SendMessage(IntPtr h, uint msg, IntPtr w, IntPtr l);
        [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern IntPtr SendMessage(IntPtr h, uint msg, IntPtr w, ref CHARFORMAT l);
        [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern bool PostMessage(IntPtr h, uint msg, IntPtr w, IntPtr l);
        [DllImport("user32.dll")] private static extern bool GetComboBoxInfo(IntPtr h, ref COMBOBOXINFO info);
        [DllImport("user32.dll")] private static extern bool GetClientRect(IntPtr h, out RECT r);
        [DllImport("user32.dll")] private static extern bool InvalidateRect(IntPtr h, IntPtr r, bool erase);
        [DllImport("user32.dll")] private static extern bool RedrawWindow(IntPtr h, IntPtr rect, IntPtr region, uint flags);
        [DllImport("user32.dll")] private static extern IntPtr BeginPaint(IntPtr h, out PAINTSTRUCT ps);
        [DllImport("user32.dll")] private static extern bool EndPaint(IntPtr h, ref PAINTSTRUCT ps);
        [DllImport("user32.dll")] private static extern IntPtr GetDCEx(IntPtr h, IntPtr region, uint flags);
        [DllImport("user32.dll")] private static extern IntPtr GetWindowDC(IntPtr h);
        [DllImport("user32.dll")] private static extern bool GetWindowRect(IntPtr h, out RECT r);
        [DllImport("user32.dll")] private static extern int FrameRect(IntPtr dc, ref RECT r, IntPtr brush);
        [DllImport("user32.dll")] private static extern int ReleaseDC(IntPtr h, IntPtr dc);
        [DllImport("user32.dll")] private static extern int FillRect(IntPtr dc, ref RECT r, IntPtr brush);
        [DllImport("gdi32.dll")] private static extern IntPtr CreateSolidBrush(int color);
        [DllImport("gdi32.dll")] private static extern IntPtr GetStockObject(int index);
        [DllImport("gdi32.dll")] private static extern IntPtr GetCurrentObject(IntPtr dc, int type);
        [DllImport("gdi32.dll")] private static extern int SetTextColor(IntPtr dc, int color);
        [DllImport("gdi32.dll")] private static extern int GetTextColor(IntPtr dc);
        [DllImport("gdi32.dll")] private static extern int SetBkColor(IntPtr dc, int color);
        [DllImport("gdi32.dll")] private static extern int GetBkColor(IntPtr dc);
        [DllImport("gdi32.dll")] private static extern bool SetViewportOrgEx(IntPtr dc, int x, int y, IntPtr old);
        [DllImport("gdi32.dll")] private static extern IntPtr CreateCompatibleDC(IntPtr dc);
        [DllImport("gdi32.dll")] private static extern IntPtr CreateDIBSection(IntPtr dc, ref BITMAPINFOHEADER info, uint usage, out IntPtr bits, IntPtr section, uint offset);
        [DllImport("gdi32.dll")] private static extern IntPtr SelectObject(IntPtr dc, IntPtr o);
        [DllImport("gdi32.dll")] private static extern bool DeleteObject(IntPtr o);
        [DllImport("gdi32.dll")] private static extern bool DeleteDC(IntPtr dc);
        [DllImport("gdi32.dll")] private static extern bool GdiFlush();
        [DllImport("gdi32.dll")] private static extern int GetPixel(IntPtr dc, int x, int y);
        [DllImport("gdi32.dll")] private static extern int ExcludeClipRect(IntPtr dc, int l, int t, int r, int b);
        [DllImport("gdi32.dll", CharSet = CharSet.Unicode)] private static extern bool GetTextExtentPoint32(IntPtr dc, string s, int n, out SIZE size);
        [DllImport("gdi32.dll")] private static extern bool PatBlt(IntPtr dc, int x, int y, int w, int h, uint op);
        [DllImport("gdi32.dll")] private static extern bool BitBlt(IntPtr dst, int x, int y, int w, int h, IntPtr src, int sx, int sy, uint op);
    }
}
