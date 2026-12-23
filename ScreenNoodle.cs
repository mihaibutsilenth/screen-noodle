// Screen Noodle - draw on top of anything on your screen.
// Build with build.cmd (uses the C# compiler that ships with Windows).
using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Threading;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Ink;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Shapes;
using Forms = System.Windows.Forms;

[assembly: AssemblyTitle("Screen Noodle")]
[assembly: AssemblyProduct("Screen Noodle")]
[assembly: AssemblyVersion("1.2.0.0")]

namespace ScreenNoodle
{
    enum Tool { Pen, Highlighter, Line, Arrow, Rectangle, Ellipse, Eraser, Text, Move }

    static class Native
    {
        public const int WM_HOTKEY = 0x0312, WM_MOUSEACTIVATE = 0x0021, MA_NOACTIVATE = 3;
        public const uint MOD_CONTROL = 2, MOD_NOREPEAT = 0x4000;
        const int GWL_EXSTYLE = -20;
        const int WS_EX_TRANSPARENT = 0x20, WS_EX_TOOLWINDOW = 0x80, WS_EX_NOACTIVATE = 0x08000000;

        [DllImport("user32.dll")] static extern int GetWindowLong(IntPtr h, int index);
        [DllImport("user32.dll")] static extern int SetWindowLong(IntPtr h, int index, int value);
        [DllImport("user32.dll")] static extern bool SetWindowPos(IntPtr h, IntPtr after, int x, int y, int w, int hgt, uint flags);
        [DllImport("user32.dll", SetLastError = true)] public static extern bool RegisterHotKey(IntPtr h, int id, uint mods, uint vk);
        [DllImport("user32.dll")] public static extern bool UnregisterHotKey(IntPtr h, int id);

        [DllImport("user32.dll", CharSet = CharSet.Unicode)] public static extern IntPtr LoadImage(IntPtr module, IntPtr name, uint type, int width, int height, uint flags);
        [DllImport("user32.dll")] public static extern IntPtr GetForegroundWindow();
        [DllImport("user32.dll")] public static extern bool SetForegroundWindow(IntPtr h);
        [DllImport("user32.dll")] static extern uint GetWindowThreadProcessId(IntPtr h, IntPtr pid);
        [DllImport("user32.dll")] static extern bool AttachThreadInput(uint from, uint to, bool attach);
        [DllImport("kernel32.dll")] static extern uint GetCurrentThreadId();

        // Windows normally refuses focus to a program that didn't get the last click.
        public static void TakeFocus(Window w)
        {
            uint me = GetCurrentThreadId(), other = GetWindowThreadProcessId(GetForegroundWindow(), IntPtr.Zero);
            bool attached = other != 0 && other != me && AttachThreadInput(me, other, true);
            SetForegroundWindow(new WindowInteropHelper(w).Handle);
            w.Activate();
            if (attached) AttachThreadInput(me, other, false);
        }

        // Never take focus, so the video or game underneath keeps it.
        public static void SetStyles(Window w, bool clickThrough)
        {
            IntPtr h = new WindowInteropHelper(w).Handle;
            int style = GetWindowLong(h, GWL_EXSTYLE) | WS_EX_TOOLWINDOW | WS_EX_NOACTIVATE;
            style = clickThrough ? style | WS_EX_TRANSPARENT : style & ~WS_EX_TRANSPARENT;
            SetWindowLong(h, GWL_EXSTYLE, style);
        }

        public static void RaiseTopmost(Window w)
        {
            // HWND_TOPMOST; SWP_NOSIZE | SWP_NOMOVE | SWP_NOACTIVATE
            SetWindowPos(new WindowInteropHelper(w).Handle, new IntPtr(-1), 0, 0, 0, 0, 0x13);
        }

        public static IntPtr NoActivateHook(IntPtr h, int msg, IntPtr wp, IntPtr lp, ref bool handled)
        {
            if (msg == WM_MOUSEACTIVATE) { handled = true; return new IntPtr(MA_NOACTIVATE); }
            return IntPtr.Zero;
        }
    }

    class Change
    {
        public Action Undo, Redo;
    }

    // Watches the mouse while drawing. Only the left button is kept for drawing;
    // everything else (right click, wheel, side buttons, movement) goes to the app underneath.
    class MouseGrabber
    {
        public enum Kind { Down, Move, Up }
        public struct Input { public Kind Kind; public string Device; public double X, Y; }

        delegate IntPtr HookProc(int code, IntPtr wp, IntPtr lp);
        [StructLayout(LayoutKind.Sequential)] struct POINT { public int X, Y; }
        [StructLayout(LayoutKind.Sequential)] struct RECT { public int Left, Top, Right, Bottom; }
        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
        struct MONITORINFOEX
        {
            public int Size; public RECT Monitor, Work; public uint Flags;
            [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)] public string Device;
        }
        [DllImport("user32.dll", SetLastError = true)] static extern IntPtr SetWindowsHookEx(int id, HookProc proc, IntPtr module, uint thread);
        [DllImport("user32.dll")] static extern bool UnhookWindowsHookEx(IntPtr hook);
        [DllImport("user32.dll")] static extern IntPtr CallNextHookEx(IntPtr hook, int code, IntPtr wp, IntPtr lp);
        [DllImport("kernel32.dll", CharSet = CharSet.Unicode)] static extern IntPtr GetModuleHandle(string name);
        [DllImport("user32.dll")] static extern IntPtr SetThreadDpiAwarenessContext(IntPtr context);
        [DllImport("user32.dll")] static extern IntPtr MonitorFromPoint(POINT p, uint flags);
        [DllImport("user32.dll")] static extern IntPtr MonitorFromWindow(IntPtr h, uint flags);
        [DllImport("user32.dll", CharSet = CharSet.Unicode)] static extern bool GetMonitorInfo(IntPtr monitor, ref MONITORINFOEX info);
        [DllImport("user32.dll")] static extern bool GetWindowRect(IntPtr h, out RECT r);
        [DllImport("user32.dll")] static extern short GetAsyncKeyState(int key);

        const int WM_MOUSEMOVE = 0x200, WM_LBUTTONDOWN = 0x201, WM_LBUTTONUP = 0x202, WM_RBUTTONDOWN = 0x204, WM_RBUTTONUP = 0x205;

        readonly IntPtr toolbar;
        readonly Action<List<Input>> deliver;
        readonly System.Windows.Threading.Dispatcher ui;
        readonly System.Windows.Threading.Dispatcher hookThread;
        readonly HookProc proc;
        readonly object gate = new object();
        List<Input> queue = new List<Input>();
        IntPtr hook;
        bool grabbing, rightDown;
        MONITORINFOEX monitor;

        public bool Active { get { return hook != IntPtr.Zero; } }

        public MouseGrabber(IntPtr toolbar, Action<List<Input>> deliver)
        {
            this.toolbar = toolbar;
            this.deliver = deliver;
            ui = System.Windows.Threading.Dispatcher.CurrentDispatcher;
            proc = OnMouse;
            // Own thread, so slow drawing never makes the mouse lag.
            System.Windows.Threading.Dispatcher started = null;
            using (ManualResetEvent ready = new ManualResetEvent(false))
            {
                Thread thread = new Thread(delegate()
                {
                    SetThreadDpiAwarenessContext(new IntPtr(-3)); // real pixels on every monitor
                    started = System.Windows.Threading.Dispatcher.CurrentDispatcher;
                    ready.Set();
                    System.Windows.Threading.Dispatcher.Run();
                });
                thread.IsBackground = true;
                thread.Priority = ThreadPriority.Highest;
                thread.Start();
                ready.WaitOne();
            }
            hookThread = started;
        }

        public bool Start()
        {
            hookThread.Invoke(new Action(delegate
            {
                grabbing = false;
                rightDown = GetAsyncKeyState(2) < 0;
                if (hook == IntPtr.Zero) hook = SetWindowsHookEx(14, proc, GetModuleHandle(null), 0);
            }));
            return Active;
        }

        public void Stop()
        {
            hookThread.Invoke(new Action(delegate
            {
                if (hook != IntPtr.Zero) UnhookWindowsHookEx(hook);
                hook = IntPtr.Zero;
                grabbing = false;
            }));
        }

        IntPtr OnMouse(int code, IntPtr wp, IntPtr lp)
        {
            if (code >= 0)
            {
                POINT p = (POINT)Marshal.PtrToStructure(lp, typeof(POINT));
                if (Handle(wp.ToInt32(), p.X, p.Y)) return new IntPtr(1);
            }
            return CallNextHookEx(hook, code, wp, lp);
        }

        // Returns true when the event is ours and must not reach other programs.
        bool Handle(int msg, int x, int y)
        {
            switch (msg)
            {
                case WM_RBUTTONDOWN: rightDown = true; return false;
                case WM_RBUTTONUP: rightDown = false; return false;
                case WM_LBUTTONDOWN:
                    // Left while right is held is a game move (run forward), not drawing.
                    if (rightDown || OverToolbar(x, y)) return false;
                    POINT p; p.X = x; p.Y = y;
                    monitor.Size = Marshal.SizeOf(typeof(MONITORINFOEX));
                    // Only the screen that has the toolbar is drawn on.
                    IntPtr screen = MonitorFromPoint(p, 2);
                    if (screen != MonitorFromWindow(toolbar, 2) || !GetMonitorInfo(screen, ref monitor)) return false;
                    grabbing = true;
                    Send(Kind.Down, x, y);
                    return true;
                case WM_MOUSEMOVE:
                    if (grabbing) Send(Kind.Move, x, y);
                    return false;
                case WM_LBUTTONUP:
                    if (!grabbing) return false;
                    grabbing = false;
                    Send(Kind.Up, x, y);
                    return true;
            }
            return false;
        }

        bool OverToolbar(int x, int y)
        {
            RECT r;
            return GetWindowRect(toolbar, out r) && x >= r.Left && x < r.Right && y >= r.Top && y < r.Bottom;
        }

        // Position is sent as a fraction of the monitor, so display scaling doesn't matter.
        void Send(Kind kind, int x, int y)
        {
            RECT m = monitor.Monitor;
            Input input = new Input
            {
                Kind = kind, Device = monitor.Device,
                X = (x - m.Left) / (double)(m.Right - m.Left), Y = (y - m.Top) / (double)(m.Bottom - m.Top)
            };
            bool first;
            lock (gate) { first = queue.Count == 0; queue.Add(input); }
            if (first) ui.BeginInvoke(System.Windows.Threading.DispatcherPriority.Input, new Action(Drain));
        }

        // Full-resolution picture of the screen that contains the window.
        public static System.Drawing.Bitmap Capture(IntPtr window)
        {
            IntPtr old = SetThreadDpiAwarenessContext(new IntPtr(-3));
            try
            {
                MONITORINFOEX info = new MONITORINFOEX();
                info.Size = Marshal.SizeOf(typeof(MONITORINFOEX));
                GetMonitorInfo(MonitorFromWindow(window, 2), ref info);
                RECT m = info.Monitor;
                System.Drawing.Bitmap bitmap = new System.Drawing.Bitmap(m.Right - m.Left, m.Bottom - m.Top);
                using (System.Drawing.Graphics g = System.Drawing.Graphics.FromImage(bitmap))
                    g.CopyFromScreen(m.Left, m.Top, 0, 0, bitmap.Size);
                return bitmap;
            }
            finally { SetThreadDpiAwarenessContext(old); }
        }

        void Drain()
        {
            List<Input> batch;
            lock (gate) { batch = queue; queue = new List<Input>(); }
            deliver(batch);
        }
    }

    // One transparent, full-monitor window per screen. Always click-through.
    class Overlay : Window
    {
        const double HandleSize = 14, MinItem = 24;

        public readonly InkCanvas Canvas = new InkCanvas { EditingMode = InkCanvasEditingMode.None };
        public readonly string Device;
        readonly Controller app;
        readonly Canvas selectionLayer = new Canvas();
        readonly Rectangle selectionBox = new Rectangle { Stroke = Brushes.White, StrokeThickness = 1.5, StrokeDashArray = new DoubleCollection(new double[] { 4, 3 }) };
        readonly Rectangle selectionHandle = new Rectangle { Width = HandleSize, Height = HandleSize, Fill = Brushes.White, Stroke = Brushes.Black, StrokeThickness = 1 };
        bool suspendHistory, active, resizing;
        Tool tool;
        Point start, last;
        Stroke current;
        FrameworkElement selected;
        Rect original;

        public Overlay(Controller app, Forms.Screen screen, double scale)
        {
            this.app = app;
            Device = screen.DeviceName;
            Title = "Screen Noodle overlay";
            WindowStyle = WindowStyle.None;
            ResizeMode = ResizeMode.NoResize;
            AllowsTransparency = true;
            Background = Brushes.Transparent;
            ShowInTaskbar = false;
            ShowActivated = false;
            Topmost = true;
            WindowStartupLocation = WindowStartupLocation.Manual;
            SetBounds(screen, scale);
            Canvas.Background = Brushes.Transparent;
            selectionLayer.Children.Add(selectionBox);
            selectionLayer.Children.Add(selectionHandle);
            selectionLayer.Visibility = Visibility.Hidden;
            Grid root = new Grid();
            root.Children.Add(Canvas);
            root.Children.Add(selectionLayer);
            Content = root;

            SourceInitialized += delegate { Native.SetStyles(this, true); };
            Canvas.Strokes.StrokesChanged += delegate(object s, StrokeCollectionChangedEventArgs e)
            {
                if (!suspendHistory) RecordStrokes(e.Added, e.Removed);
            };
        }

        public void SetBounds(Forms.Screen screen, double scale)
        {
            Left = screen.Bounds.Left / scale;
            Top = screen.Bounds.Top / scale;
            Width = screen.Bounds.Width / scale;
            Height = screen.Bounds.Height / scale;
        }

        void Mutate(Action action)
        {
            suspendHistory = true;
            try { action(); }
            finally { suspendHistory = false; }
        }

        void RecordStrokes(StrokeCollection added, StrokeCollection removed)
        {
            app.Record(delegate { Swap(added, removed); }, delegate { Swap(removed, added); });
        }

        void Swap(StrokeCollection remove, StrokeCollection add)
        {
            Mutate(delegate
            {
                foreach (Stroke s in remove) Canvas.Strokes.Remove(s);
                foreach (Stroke s in add) if (!Canvas.Strokes.Contains(s)) Canvas.Strokes.Add(s);
            });
        }

        // ---- Pictures and text ----

        public void AddItem(FrameworkElement item, Rect place)
        {
            SetPlace(item, place);
            Canvas.Children.Add(item);
            app.Record(delegate { RemoveItem(item); }, delegate { Canvas.Children.Add(item); });
        }

        void RemoveItem(FrameworkElement item)
        {
            if (selected == item) Select(null);
            Canvas.Children.Remove(item);
        }

        static Rect GetPlace(FrameworkElement item)
        {
            return new Rect(InkCanvas.GetLeft(item), InkCanvas.GetTop(item), item.Width, item.Height);
        }

        void SetPlace(FrameworkElement item, Rect r)
        {
            InkCanvas.SetLeft(item, r.Left);
            InkCanvas.SetTop(item, r.Top);
            item.Width = r.Width;
            item.Height = r.Height;
            if (item == selected) ShowSelection();
        }

        FrameworkElement ItemAt(Point p)
        {
            return Canvas.Children.OfType<FrameworkElement>().LastOrDefault(i => GetPlace(i).Contains(p));
        }

        public void Select(FrameworkElement item)
        {
            selected = item;
            ShowSelection();
        }

        void ShowSelection()
        {
            selectionLayer.Visibility = selected == null ? Visibility.Hidden : Visibility.Visible;
            if (selected == null) return;
            Rect r = GetPlace(selected);
            System.Windows.Controls.Canvas.SetLeft(selectionBox, r.Left - 2);
            System.Windows.Controls.Canvas.SetTop(selectionBox, r.Top - 2);
            selectionBox.Width = r.Width + 4;
            selectionBox.Height = r.Height + 4;
            System.Windows.Controls.Canvas.SetLeft(selectionHandle, r.Right - HandleSize / 2);
            System.Windows.Controls.Canvas.SetTop(selectionHandle, r.Bottom - HandleSize / 2);
        }

        bool OnHandle(Point p)
        {
            return selected != null && (p - GetPlace(selected).BottomRight).Length <= HandleSize;
        }

        void DragItem(Point p)
        {
            if (selected == null) return;
            Rect r = original;
            if (resizing)
            {
                double factor = ((p.X - r.Left) * r.Width + (p.Y - r.Top) * r.Height) / (r.Width * r.Width + r.Height * r.Height);
                factor = Math.Max(factor, MinItem / Math.Min(r.Width, r.Height));
                r.Width *= factor;
                r.Height *= factor;
            }
            else r.Offset(p - start);
            SetPlace(selected, r);
        }

        void RecordPlace()
        {
            if (selected == null) return;
            FrameworkElement item = selected;
            Rect before = original, after = GetPlace(item);
            if (before != after) app.Record(delegate { SetPlace(item, before); }, delegate { SetPlace(item, after); });
        }

        public void Clear()
        {
            StrokeCollection strokes = new StrokeCollection(Canvas.Strokes);
            List<FrameworkElement> items = Canvas.Children.OfType<FrameworkElement>().ToList();
            if (strokes.Count == 0 && items.Count == 0) return;
            StrokeCollection none = new StrokeCollection();
            Action clear = delegate
            {
                Swap(strokes, none);
                foreach (FrameworkElement i in items) RemoveItem(i);
            };
            clear();
            app.Record(delegate
            {
                Swap(none, strokes);
                foreach (FrameworkElement i in items) Canvas.Children.Add(i);
            }, clear);
        }

        // ---- Mouse ----

        public void Begin(Point p)
        {
            Finish();
            active = true;
            tool = app.Tool;
            start = last = p;
            if (tool == Tool.Eraser) Erase(p, p);
            else if (tool == Tool.Move)
            {
                resizing = OnHandle(p);
                if (!resizing) Select(ItemAt(p));
                if (selected != null) original = GetPlace(selected);
            }
            else if (tool == Tool.Pen || tool == Tool.Highlighter)
            {
                DrawingAttributes attributes = app.MakeAttributes();
                attributes.FitToCurve = false; // smoothed when finished
                current = new Stroke(new StylusPointCollection(new[] { p }), attributes);
                Mutate(delegate { Canvas.Strokes.Add(current); });
            }
        }

        public void Extend(List<Point> points)
        {
            if (!active || points.Count == 0 || tool == Tool.Text) return;
            Point end = points[points.Count - 1];
            if (tool == Tool.Move) DragItem(end);
            else if (tool == Tool.Eraser)
            {
                foreach (Point p in points) { Erase(last, p); last = p; }
            }
            else if (tool == Tool.Pen || tool == Tool.Highlighter)
            {
                StylusPointCollection add = new StylusPointCollection();
                foreach (Point p in points)
                {
                    if ((p - last).Length < 1.5) continue;
                    add.Add(new StylusPoint(p.X, p.Y));
                    last = p;
                }
                if (add.Count > 0) current.StylusPoints.Add(add);
            }
            else if ((end - start).Length >= 3)
            {
                Stroke next = MakeShape(tool, start, end, app.MakeAttributes());
                Mutate(delegate
                {
                    if (current != null) Canvas.Strokes.Remove(current);
                    Canvas.Strokes.Add(next);
                });
                current = next;
            }
        }

        public void Finish()
        {
            Stroke done = current;
            bool moved = active && tool == Tool.Move;
            current = null;
            active = false;
            if (moved) RecordPlace();
            if (done == null) return;
            if (tool == Tool.Pen || tool == Tool.Highlighter) done.DrawingAttributes.FitToCurve = true;
            RecordStrokes(new StrokeCollection(new[] { done }), new StrokeCollection());
        }

        void Erase(Point from, Point to)
        {
            StrokeCollection hit = Canvas.Strokes.HitTest(new[] { from, to }, new EllipseStylusShape(20, 20));
            if (hit.Count > 0) Canvas.Strokes.Remove(hit);
            FrameworkElement item = ItemAt(to);
            if (item == null) return;
            RemoveItem(item);
            app.Record(delegate { Canvas.Children.Add(item); }, delegate { RemoveItem(item); });
        }
        public static Stroke MakeShape(Tool tool, Point a, Point b, DrawingAttributes attributes)
        {
            List<Point> points = new List<Point>();
            if (tool == Tool.Rectangle)
            {
                points.Add(a); points.Add(new Point(b.X, a.Y)); points.Add(b);
                points.Add(new Point(a.X, b.Y)); points.Add(a);
            }
            else if (tool == Tool.Ellipse)
            {
                for (int i = 0; i <= 72; i++)
                {
                    double t = i * Math.PI / 36;
                    points.Add(new Point((a.X + b.X) / 2 + (b.X - a.X) / 2 * Math.Cos(t),
                                         (a.Y + b.Y) / 2 + (b.Y - a.Y) / 2 * Math.Sin(t)));
                }
            }
            else
            {
                points.Add(a); points.Add(b);
                if (tool == Tool.Arrow)
                {
                    double angle = Math.Atan2(b.Y - a.Y, b.X - a.X);
                    double size = Math.Min(14 + attributes.Width * 2.5, (b - a).Length * 0.6);
                    foreach (double side in new[] { -0.5, 0.5 })
                    {
                        points.Add(new Point(b.X - size * Math.Cos(angle + side), b.Y - size * Math.Sin(angle + side)));
                        points.Add(b);
                    }
                }
            }
            attributes.FitToCurve = false;
            return new Stroke(new StylusPointCollection(points), attributes);
        }
    }

    class Toolbar : Window
    {
        static readonly Brush Ink = Freeze(Color.FromRgb(0xE8, 0xE8, 0xEA));
        static readonly Brush Selected = Freeze(Color.FromRgb(0x4A, 0x4D, 0x55));
        static readonly Brush Hover = Freeze(Color.FromRgb(0x35, 0x37, 0x3D));
        static readonly Brush Active = Freeze(Color.FromRgb(0xD6, 0x1F, 0x69));

        readonly Controller app;
        readonly Dictionary<Tool, Border> tools = new Dictionary<Tool, Border>();
        readonly Dictionary<Color, Border> colors = new Dictionary<Color, Border>();
        readonly Dictionary<double, Border> sizes = new Dictionary<double, Border>();
        readonly TextBlock drawText = new TextBlock { FontSize = 13, FontWeight = FontWeights.SemiBold, Foreground = Brushes.White };
        readonly StackPanel extras = new StackPanel { Orientation = Orientation.Horizontal };
        readonly Border drawButton;
        readonly TextBlock message = new TextBlock { FontSize = 13, Foreground = Ink, Margin = new Thickness(8, 5, 8, 5), Visibility = Visibility.Collapsed };
        readonly System.Windows.Threading.DispatcherTimer messageTimer = new System.Windows.Threading.DispatcherTimer { Interval = TimeSpan.FromSeconds(5) };
        Action messageClick;

        public Toolbar(Controller app)
        {
            this.app = app;
            Title = "Screen Noodle";
            WindowStyle = WindowStyle.None;
            ResizeMode = ResizeMode.NoResize;
            AllowsTransparency = true;
            Background = Brushes.Transparent;
            ShowInTaskbar = false;
            ShowActivated = false;
            Topmost = true;
            SizeToContent = SizeToContent.WidthAndHeight;
            FontFamily = new FontFamily("Segoe UI");
            Left = SystemParameters.WorkArea.Left + 24;
            Top = SystemParameters.WorkArea.Top + 24;

            StackPanel row = new StackPanel { Orientation = Orientation.Horizontal };

            Border grip = new Border { Width = 18, Background = Brushes.Transparent, Cursor = Cursors.SizeAll, ToolTip = "Drag to move" };
            grip.Child = MakeIcon("M6,9 V9.1 M11,9 V9.1 M6,14 V14.1 M11,14 V14.1 M6,19 V19.1 M11,19 V19.1", 2.4, 18);
            grip.MouseLeftButtonDown += delegate { DragMove(); app.ToolbarMoved(); };
            row.Children.Add(grip);

            drawButton = Button(drawText, "Start or stop drawing (Ctrl+F9)", app.ToggleDrawing);
            drawButton.Width = 82;
            row.Children.Add(drawButton);

            AddTool(Tool.Pen, "Pen", "M6,22 L7,17 L18,6 L22,10 L11,21 Z");
            AddTool(Tool.Highlighter, "Highlighter", "M9,15 L18,6 L22,10 L13,19 Z M9,15 L7,21 L13,19 M5,24 H23");
            AddTool(Tool.Line, "Line", "M6,22 L22,6");
            AddTool(Tool.Arrow, "Arrow", "M6,22 L22,6 M13,6 H22 V15");
            AddTool(Tool.Rectangle, "Rectangle", "M5,8 H23 V20 H5 Z");
            AddTool(Tool.Ellipse, "Circle", "M5,14 A9,7 0 1 1 23,14 A9,7 0 1 1 5,14");
            AddTool(Tool.Eraser, "Eraser (removes whole strokes, pictures and text)", "M6,17 L16,7 L22,13 L13,22 H10 Z M11,12 L17,18 M13,22 H23");
            AddTool(Tool.Text, "Text: click where you want to type", "M7,10 V7 H21 V10 M14,7 V22 M11,22 H17");
            AddTool(Tool.Move, "Move and resize pictures and text", "M14,5 V23 M5,14 H23 M11,8 L14,5 L17,8 M11,20 L14,23 L17,20 M8,11 L5,14 L8,17 M20,11 L23,14 L20,17");
            extras.Children.Add(Button(MakeIcon("M5,7 H23 V21 H5 Z M5,18 L11,12 L16,17 L19,14 L23,18 M17.5,10.5 V10.6", 2, 28), "Add pictures", app.ImportPictures));
            Separator();

            foreach (Color c in Controller.Palette)
            {
                Color color = c;
                Ellipse dot = new Ellipse { Width = 16, Height = 16, Fill = Freeze(color), Stroke = Freeze(Color.FromArgb(90, 255, 255, 255)), StrokeThickness = 1 };
                Border b = Button(dot, "Color", delegate { app.SetColor(color); });
                b.Width = 26;
                colors[color] = b;
                extras.Children.Add(b);
            }
            Separator();

            string[] names = { "Thin", "Medium", "Thick" };
            for (int i = 0; i < Controller.Sizes.Length; i++)
            {
                double size = Controller.Sizes[i];
                Ellipse dot = new Ellipse { Width = size + 1, Height = size + 1, Fill = Ink };
                Border b = Button(dot, names[i], delegate { app.SetSize(size); });
                b.Width = 26;
                sizes[size] = b;
                extras.Children.Add(b);
            }
            Separator();

            extras.Children.Add(Button(MakeIcon("M10,6 L5,11 L10,16 M5,11 H17 A5,5 0 0 1 17,21 H11", 2, 28), "Undo (Ctrl+Z)", app.Undo));
            extras.Children.Add(Button(MakeIcon("M18,6 L23,11 L18,16 M23,11 H11 A5,5 0 0 0 11,21 H17", 2, 28), "Redo (Ctrl+Y)", app.Redo));
            row.Children.Add(extras);
            row.Children.Add(Button(MakeIcon("M6,6 H19 L22,9 V22 H6 Z M10,6 V11 H17 V6 M9,22 V15 H19 V22", 2, 28), "Save a picture of this screen", app.SaveScreen));
            row.Children.Add(Button(MakeIcon("M6,9 H22 M11,9 V6 H17 V9 M8,9 L9,23 H19 L20,9 M12,13 V19 M16,13 V19", 2, 28), "Clear this screen (Ctrl+F10)", app.Clear));
            row.Children.Add(Button(MakeIcon("M8,8 L20,20 M20,8 L8,20", 2, 28), "Turn off (F8). To quit, use the icon near the clock.", app.TurnOff));

            StackPanel stack = new StackPanel();
            stack.Children.Add(row);
            message.MouseLeftButtonUp += delegate { if (messageClick != null) messageClick(); };
            stack.Children.Add(message);
            messageTimer.Tick += delegate { messageTimer.Stop(); message.Visibility = Visibility.Collapsed; };

            Content = new Border
            {
                Background = Freeze(Color.FromRgb(0x22, 0x23, 0x27)),
                BorderBrush = Freeze(Color.FromRgb(0x4A, 0x4D, 0x55)),
                BorderThickness = new Thickness(1),
                CornerRadius = new CornerRadius(8),
                Padding = new Thickness(4),
                Child = stack
            };
            SourceInitialized += delegate
            {
                HwndSource source = HwndSource.FromHwnd(new WindowInteropHelper(this).Handle);
                source.AddHook(Native.NoActivateHook);
                source.AddHook(app.HotkeyHook);
                Native.SetStyles(this, false);
            };
        }

        public void Refresh()
        {
            drawText.Text = app.Drawing ? "Stop" : "Draw";
            drawButton.Tag = app.Drawing ? Active : Selected;
            drawButton.Background = (Brush)drawButton.Tag;
            extras.Visibility = app.Drawing ? Visibility.Visible : Visibility.Collapsed;
            foreach (KeyValuePair<Tool, Border> p in tools) Mark(p.Value, p.Key == app.Tool);
            foreach (KeyValuePair<Color, Border> p in colors) Mark(p.Value, p.Key == app.Color);
            foreach (KeyValuePair<double, Border> p in sizes) Mark(p.Value, p.Key == app.Size);
        }

        public void ShowMessage(string text, Action click)
        {
            message.Text = text;
            messageClick = click;
            message.Cursor = click == null ? null : Cursors.Hand;
            message.Visibility = Visibility.Visible;
            messageTimer.Stop();
            messageTimer.Start();
        }

        static void Mark(Border b, bool on)
        {
            b.Tag = on ? Selected : Brushes.Transparent;
            b.Background = (Brush)b.Tag;
        }

        void AddTool(Tool tool, string name, string path)
        {
            Border b = Button(MakeIcon(path, 2, 28), name, delegate { app.SetTool(tool); });
            tools[tool] = b;
            extras.Children.Add(b);
        }

        void Separator()
        {
            extras.Children.Add(new Border { Width = 1, Height = 22, Margin = new Thickness(5, 0, 5, 0), Background = Selected });
        }

        static Border Button(UIElement content, string tip, Action click)
        {
            FrameworkElement fe = (FrameworkElement)content;
            fe.HorizontalAlignment = HorizontalAlignment.Center;
            fe.VerticalAlignment = VerticalAlignment.Center;
            Border b = new Border
            {
                Width = 34, Height = 34, CornerRadius = new CornerRadius(5), Margin = new Thickness(1, 0, 1, 0),
                Background = Brushes.Transparent, Tag = Brushes.Transparent, Child = content, ToolTip = tip, Cursor = Cursors.Hand
            };
            b.MouseEnter += delegate { if (b.Tag == Brushes.Transparent) b.Background = Hover; };
            b.MouseLeave += delegate { b.Background = (Brush)b.Tag; };
            b.MouseLeftButtonUp += delegate { click(); };
            return b;
        }

        static Path MakeIcon(string data, double thickness, double width)
        {
            return new Path
            {
                Data = Geometry.Parse(data), Stroke = Ink, StrokeThickness = thickness, Width = width, Height = 28,
                StrokeStartLineCap = PenLineCap.Round, StrokeEndLineCap = PenLineCap.Round, StrokeLineJoin = PenLineJoin.Round
            };
        }

        static Brush Freeze(Color c)
        {
            SolidColorBrush b = new SolidColorBrush(c);
            b.Freeze();
            return b;
        }
    }

    // Small box that takes the keyboard while text is typed.
    class TextEditor : Window
    {
        readonly TextBox box;
        readonly Action<string, bool> done;
        bool closed;

        public TextEditor(Point at, Brush brush, double fontSize, Action<string, bool> done)
        {
            this.done = done;
            Title = "Screen Noodle text";
            WindowStyle = WindowStyle.None;
            ResizeMode = ResizeMode.NoResize;
            AllowsTransparency = true;
            Background = Brushes.Transparent;
            ShowInTaskbar = false;
            Topmost = true;
            SizeToContent = SizeToContent.WidthAndHeight;
            WindowStartupLocation = WindowStartupLocation.Manual;
            Left = at.X - 9; // so the text starts where the user clicked
            Top = at.Y - 7;
            box = new TextBox
            {
                AcceptsReturn = true, MinWidth = 120, FontSize = fontSize, FontFamily = Controller.TextFont, FontWeight = FontWeights.Bold,
                Foreground = brush, CaretBrush = Brushes.White, Background = Brushes.Transparent, BorderThickness = new Thickness(0)
            };
            Content = new Border
            {
                Background = new SolidColorBrush(Color.FromArgb(0xB0, 0x40, 0x42, 0x48)), BorderBrush = Brushes.White,
                BorderThickness = new Thickness(1), CornerRadius = new CornerRadius(4), Padding = new Thickness(6), Child = box
            };
            box.PreviewKeyDown += delegate(object s, KeyEventArgs e)
            {
                if (e.Key == Key.Escape) { e.Handled = true; End(false, true); }
                else if (e.Key == Key.Enter && (Keyboard.Modifiers & ModifierKeys.Shift) == 0) { e.Handled = true; End(true, true); }
            };
            Loaded += delegate { Native.TakeFocus(this); box.Focus(); };
            Activated += delegate { box.Focus(); };
            Deactivated += delegate { End(true, false); };
        }

        public void End(bool keep, bool restoreFocus)
        {
            if (closed) return;
            closed = true;
            string text = keep ? box.Text.TrimEnd() : "";
            Close();
            done(text, restoreFocus);
        }
    }

    static class Startup
    {
        const string KeyPath = @"Software\Microsoft\Windows\CurrentVersion\Run", Name = "ScreenNoodle";
        static string Command { get { return "\"" + Assembly.GetExecutingAssembly().Location + "\" --background"; } }

        public static bool Enabled
        {
            get
            {
                using (Microsoft.Win32.RegistryKey key = Microsoft.Win32.Registry.CurrentUser.OpenSubKey(KeyPath))
                    return key != null && string.Equals(key.GetValue(Name) as string, Command, StringComparison.OrdinalIgnoreCase);
            }
            set
            {
                using (Microsoft.Win32.RegistryKey key = Microsoft.Win32.Registry.CurrentUser.CreateSubKey(KeyPath))
                {
                    if (value) key.SetValue(Name, Command);
                    else key.DeleteValue(Name, false);
                }
            }
        }
    }

    class Controller
    {
        public static readonly Color[] Palette =
        {
            Color.FromRgb(0xFF, 0x14, 0x93), Color.FromRgb(0xFF, 0x3B, 0x30), Color.FromRgb(0xFF, 0xD6, 0x0A),
            Color.FromRgb(0x32, 0xD7, 0x4B), Color.FromRgb(0x32, 0xAD, 0xFF), Colors.White, Colors.Black
        };
        public static readonly double[] Sizes = { 3, 6, 12 };
        static readonly double[] FontSizes = { 20, 32, 56 };
        public static readonly FontFamily TextFont = new FontFamily("Segoe UI");

        const int HkToggle = 1, HkClear = 2, HkEscape = 3, HkUndo = 4, HkRedo = 5, HkApp = 6;

        public bool On { get; private set; }
        public bool Drawing { get; private set; }
        public Tool Tool { get; private set; }
        public Color Color { get; private set; }
        public double Size { get; private set; }

        readonly List<Overlay> overlays = new List<Overlay>();
        // Old steps are dropped so erased drawings and pictures leave memory.
        const int MaxUndo = 50;
        // Pictures are loaded at most this big; plenty for a sticker, far less memory than a full photo.
        const int MaxPicture = 1600;
        readonly List<Change> undo = new List<Change>();
        readonly Stack<Change> redo = new Stack<Change>();
        Toolbar toolbar;
        MouseGrabber mouse;
        TextEditor editor;
        Forms.NotifyIcon tray;
        IntPtr handle;
        double scale;
        bool dialogOpen;

        public void Start()
        {
            Color = Palette[0];
            Size = Sizes[1];
            using (System.Drawing.Graphics g = System.Drawing.Graphics.FromHwnd(IntPtr.Zero)) scale = g.DpiX / 96.0;
            SyncScreens();
            toolbar = new Toolbar(this);
            toolbar.Refresh();
            handle = new WindowInteropHelper(toolbar).EnsureHandle();
            mouse = new MouseGrabber(handle, OnMouse);
        }

        public void RegisterShortcuts()
        {
            if (!Native.RegisterHotKey(handle, HkApp, Native.MOD_NOREPEAT, 0x77))
                MessageBox.Show("Another program already uses F8. Click the Screen Noodle icon near the clock instead.", "Screen Noodle");
        }

        public void AddTrayIcon()
        {
            Forms.ContextMenuStrip menu = new Forms.ContextMenuStrip();
            menu.Items.Add("Turn on or off (F8)", null, delegate { ToggleApp(); });
            Forms.ToolStripMenuItem startup = new Forms.ToolStripMenuItem("Start with Windows");
            startup.Click += delegate { Startup.Enabled = !Startup.Enabled; };
            menu.Opening += delegate { startup.Checked = Startup.Enabled; };
            menu.Items.Add(startup);
            menu.Items.Add("Open saved pictures", null, delegate { OpenFolder(); });
            menu.Items.Add(new Forms.ToolStripSeparator());
            menu.Items.Add("Quit", null, delegate { Quit(); });
            tray = new Forms.NotifyIcon { Icon = TrayIcon(), Text = "Screen Noodle (F8)", ContextMenuStrip = menu, Visible = true };
            tray.MouseClick += delegate(object s, Forms.MouseEventArgs e) { if (e.Button == Forms.MouseButtons.Left) ToggleApp(); };
        }

        // The logo built into the exe, in the exact size the taskbar wants.
        static System.Drawing.Icon TrayIcon()
        {
            System.Drawing.Size size = Forms.SystemInformation.SmallIconSize;
            IntPtr icon = Native.LoadImage(Marshal.GetHINSTANCE(typeof(Controller).Module), new IntPtr(32512), 1, size.Width, size.Height, 0);
            return icon == IntPtr.Zero ? System.Drawing.SystemIcons.Application : System.Drawing.Icon.FromHandle(icon);
        }

        // ---- Screens ----

        // Monitors can be plugged in or changed while the app waits in the background.
        void SyncScreens()
        {
            Forms.Screen[] screens = Forms.Screen.AllScreens;
            foreach (Overlay gone in overlays.Where(o => screens.All(s => s.DeviceName != o.Device)).ToList())
            {
                overlays.Remove(gone);
                gone.Close();
            }
            foreach (Forms.Screen screen in screens)
            {
                Overlay existing = overlays.FirstOrDefault(o => o.Device == screen.DeviceName);
                if (existing != null) existing.SetBounds(screen, scale);
                else overlays.Add(new Overlay(this, screen, scale));
            }
        }

        // The screen the toolbar is on. Everything works on this one only.
        Overlay Current
        {
            get
            {
                string device = Forms.Screen.FromHandle(handle).DeviceName;
                return overlays.FirstOrDefault(o => o.Device == device) ?? overlays[0];
            }
        }

        void MoveToolbarTo(Forms.Screen target)
        {
            Forms.Screen from = Forms.Screen.FromHandle(handle);
            if (from.DeviceName == target.DeviceName) return;
            double x = toolbar.Left - from.Bounds.Left / scale, y = toolbar.Top - from.Bounds.Top / scale;
            double maxX = (target.Bounds.Width - 200) / scale, maxY = (target.Bounds.Height - 80) / scale;
            toolbar.Left = target.Bounds.Left / scale + Math.Max(0, Math.Min(x, maxX));
            toolbar.Top = target.Bounds.Top / scale + Math.Max(0, Math.Min(y, maxY));
        }

        public void ToolbarMoved()
        {
            FinishStrokes();
            foreach (Overlay o in overlays) o.Select(null);
            ShowCurrent();
        }

        void ShowCurrent()
        {
            Overlay o = Current;
            if (!o.IsVisible) o.Show();
            Native.RaiseTopmost(o);
            Native.RaiseTopmost(toolbar);
        }

        // ---- On and off ----

        public void ToggleApp()
        {
            if (dialogOpen) return;
            if (On) TurnOff();
            else TurnOn(true);
        }

        public void TurnOn(bool draw)
        {
            if (!On)
            {
                On = true;
                SyncScreens();
                MoveToolbarTo(Forms.Screen.FromPoint(Forms.Cursor.Position));
                toolbar.Show();
                Native.RegisterHotKey(handle, HkToggle, Native.MOD_CONTROL | Native.MOD_NOREPEAT, 0x78);
                Native.RegisterHotKey(handle, HkClear, Native.MOD_CONTROL | Native.MOD_NOREPEAT, 0x79);
            }
            ShowCurrent();
            if (draw) SetDrawing(true);
        }

        public void TurnOff()
        {
            if (!On || dialogOpen) return;
            SetDrawing(false);
            On = false;
            Native.UnregisterHotKey(handle, HkToggle);
            Native.UnregisterHotKey(handle, HkClear);
            foreach (Overlay o in overlays) o.Hide();
            toolbar.Hide();
            GC.Collect(); // give back memory from removed pictures while idle
        }

        public void ToggleDrawing() { SetDrawing(!Drawing); }

        void SetDrawing(bool on)
        {
            if (Drawing == on) return;
            FinishStrokes();
            if (on && !CaptureInput(true))
            {
                MessageBox.Show("Windows did not let Screen Noodle read the mouse, so drawing can't start.", "Screen Noodle");
                return;
            }
            if (!on)
            {
                CaptureInput(false);
                foreach (Overlay o in overlays) o.Select(null);
            }
            Drawing = on;
            ShowCurrent();
            toolbar.Refresh();
        }

        // Left click and the drawing keys. Released while typing text or picking files.
        bool CaptureInput(bool on)
        {
            if (!on)
            {
                mouse.Stop();
                foreach (int id in new[] { HkEscape, HkUndo, HkRedo }) Native.UnregisterHotKey(handle, id);
                return true;
            }
            if (!mouse.Start()) return false;
            Native.RegisterHotKey(handle, HkEscape, Native.MOD_NOREPEAT, 0x1B);
            Native.RegisterHotKey(handle, HkUndo, Native.MOD_CONTROL, 0x5A);
            Native.RegisterHotKey(handle, HkRedo, Native.MOD_CONTROL, 0x59);
            return true;
        }

        void OnMouse(List<MouseGrabber.Input> batch)
        {
            Overlay target = null;
            List<Point> moves = new List<Point>();
            foreach (MouseGrabber.Input input in batch)
            {
                if (!Drawing || editor != null || dialogOpen) return;
                target = overlays.FirstOrDefault(o => o.Device == input.Device);
                if (target == null) continue;
                Point p = new Point(input.X * target.ActualWidth, input.Y * target.ActualHeight);
                if (input.Kind == MouseGrabber.Kind.Down) { target.Begin(p); continue; }
                moves.Add(p);
                if (input.Kind == MouseGrabber.Kind.Up)
                {
                    target.Extend(moves);
                    target.Finish();
                    moves.Clear();
                    if (Tool == Tool.Text) StartText(target, p);
                }
            }
            if (target != null) target.Extend(moves);
        }

        void FinishStrokes()
        {
            if (editor != null) editor.End(true, false);
            foreach (Overlay o in overlays) o.Finish();
        }

        public IntPtr HotkeyHook(IntPtr h, int msg, IntPtr wp, IntPtr lp, ref bool handled)
        {
            if (msg != Native.WM_HOTKEY) return IntPtr.Zero;
            handled = true;
            switch (wp.ToInt32())
            {
                case HkApp: ToggleApp(); break;
                case HkToggle: if (!dialogOpen) ToggleDrawing(); break;
                case HkClear: if (!dialogOpen) Clear(); break;
                case HkEscape: SetDrawing(false); break;
                case HkUndo: Undo(); break;
                case HkRedo: Redo(); break;
            }
            return IntPtr.Zero;
        }

        // ---- Text ----

        void StartText(Overlay target, Point p)
        {
            CaptureInput(false);
            IntPtr previous = Native.GetForegroundWindow();
            SolidColorBrush brush = new SolidColorBrush(Color);
            double fontSize = FontSizes[Array.IndexOf(Sizes, Size)];
            editor = new TextEditor(new Point(target.Left + p.X, target.Top + p.Y), brush, fontSize, delegate(string text, bool restoreFocus)
            {
                editor = null;
                if (text.Length > 0)
                {
                    TextBlock block = new TextBlock { Text = text, Foreground = brush, FontSize = fontSize, FontFamily = TextFont, FontWeight = FontWeights.Bold };
                    block.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
                    target.AddItem(new Viewbox { Child = block }, new Rect(p, block.DesiredSize));
                }
                if (restoreFocus) Native.SetForegroundWindow(previous);
                if (Drawing) CaptureInput(true);
            });
            editor.Show();
        }

        // ---- Pictures ----

        public void ImportPictures()
        {
            FinishStrokes();
            if (Drawing) CaptureInput(false);
            IntPtr previous = Native.GetForegroundWindow();
            Microsoft.Win32.OpenFileDialog dialog = new Microsoft.Win32.OpenFileDialog
            {
                Title = "Add pictures", Multiselect = true,
                Filter = "Pictures|*.png;*.jpg;*.jpeg;*.bmp;*.gif;*.webp;*.tif;*.tiff|All files|*.*"
            };
            bool picked;
            dialogOpen = true;
            try { picked = dialog.ShowDialog(toolbar) == true; }
            finally { dialogOpen = false; }
            Native.SetForegroundWindow(previous);
            if (picked) AddPictures(dialog.FileNames);
            if (Drawing) CaptureInput(true);
        }

        static BitmapImage LoadPicture(string file)
        {
            using (System.IO.FileStream stream = System.IO.File.OpenRead(file))
            {
                BitmapFrame header = BitmapDecoder.Create(stream, BitmapCreateOptions.DelayCreation, BitmapCacheOption.None).Frames[0];
                int width = header.PixelWidth, height = header.PixelHeight;
                stream.Position = 0;
                BitmapImage bitmap = new BitmapImage();
                bitmap.BeginInit();
                bitmap.CacheOption = BitmapCacheOption.OnLoad; // the file can be closed right away
                bitmap.StreamSource = stream;
                if (Math.Max(width, height) > MaxPicture)
                {
                    if (width >= height) bitmap.DecodePixelWidth = MaxPicture;
                    else bitmap.DecodePixelHeight = MaxPicture;
                }
                bitmap.EndInit();
                bitmap.Freeze();
                return bitmap;
            }
        }

        void AddPictures(string[] files)
        {
            Overlay target = Current;
            Image added = null;
            int count = 0;
            List<string> failed = new List<string>();
            foreach (string file in files)
            {
                try
                {
                    BitmapImage bitmap = LoadPicture(file);
                    double shrink = Math.Min(1, 320.0 / Math.Max(bitmap.PixelWidth, bitmap.PixelHeight));
                    double w = bitmap.PixelWidth * shrink, h = bitmap.PixelHeight * shrink;
                    double offset = 30 * (count++ % 10);
                    added = new Image { Source = bitmap, Stretch = Stretch.Fill };
                    RenderOptions.SetBitmapScalingMode(added, BitmapScalingMode.HighQuality);
                    target.AddItem(added, new Rect((target.ActualWidth - w) / 2 + offset, (target.ActualHeight - h) / 2 + offset, w, h));
                }
                catch (Exception)
                {
                    failed.Add(System.IO.Path.GetFileName(file));
                }
            }
            if (added != null)
            {
                SetTool(Tool.Move);
                target.Select(added);
            }
            if (failed.Count > 0) toolbar.ShowMessage("Couldn't open: " + string.Join(", ", failed), null);
        }

        // ---- Save ----

        static string SaveFolder
        {
            get { return System.IO.Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.MyPictures), "Screen Noodle"); }
        }

        static void OpenFolder()
        {
            System.IO.Directory.CreateDirectory(SaveFolder);
            System.Diagnostics.Process.Start(SaveFolder);
        }

        public void SaveScreen()
        {
            FinishStrokes();
            foreach (Overlay o in overlays) o.Select(null);
            toolbar.Hide();
            // Give Windows a moment to take the toolbar off the screen.
            System.Windows.Threading.DispatcherTimer timer = new System.Windows.Threading.DispatcherTimer { Interval = TimeSpan.FromMilliseconds(250) };
            timer.Tick += delegate
            {
                timer.Stop();
                string text;
                Action click = null;
                try
                {
                    System.IO.Directory.CreateDirectory(SaveFolder);
                    string file = System.IO.Path.Combine(SaveFolder, "Screen Noodle " + DateTime.Now.ToString("yyyy-MM-dd HH-mm-ss-fff") + ".png");
                    using (System.Drawing.Bitmap bitmap = MouseGrabber.Capture(handle))
                        bitmap.Save(file, System.Drawing.Imaging.ImageFormat.Png);
                    text = "Saved to Pictures\\Screen Noodle. Click here to open the folder.";
                    click = OpenFolder;
                }
                catch (Exception e)
                {
                    text = "Couldn't save: " + e.Message;
                }
                if (!On) return;
                toolbar.Show();
                Native.RaiseTopmost(toolbar);
                toolbar.ShowMessage(text, click);
            };
            timer.Start();
        }

        // ---- Tools and history ----

        public void SetTool(Tool t) { Tool = t; Apply(); }

        public void SetColor(Color c)
        {
            Color = c;
            if (Tool == Tool.Eraser || Tool == Tool.Move) Tool = Tool.Pen;
            Apply();
        }

        public void SetSize(double s) { Size = s; Apply(); }

        void Apply()
        {
            FinishStrokes();
            foreach (Overlay o in overlays) o.Select(null);
            toolbar.Refresh();
        }

        public DrawingAttributes MakeAttributes()
        {
            bool marker = Tool == Tool.Highlighter;
            double width = marker ? Size * 3 + 6 : Size;
            return new DrawingAttributes
            {
                Color = Color, Width = width, Height = width, IsHighlighter = marker,
                FitToCurve = true, IgnorePressure = true
            };
        }

        public void Record(Action undoAction, Action redoAction)
        {
            AddUndo(new Change { Undo = undoAction, Redo = redoAction });
            redo.Clear();
        }

        void AddUndo(Change change)
        {
            undo.Add(change);
            if (undo.Count > MaxUndo) undo.RemoveAt(0);
        }

        public void Undo()
        {
            FinishStrokes();
            if (undo.Count == 0) return;
            Change c = undo[undo.Count - 1];
            undo.RemoveAt(undo.Count - 1);
            c.Undo();
            redo.Push(c);
        }

        public void Redo()
        {
            FinishStrokes();
            if (redo.Count == 0) return;
            Change c = redo.Pop();
            c.Redo();
            AddUndo(c);
        }

        public void Clear()
        {
            FinishStrokes();
            Current.Clear();
        }

        public void Quit()
        {
            mouse.Stop();
            if (tray != null) tray.Dispose();
            Application.Current.Shutdown();
        }
    }

    static class Program
    {
        [STAThread]
        static void Main(string[] args)
        {
            bool first;
            using (new Mutex(true, "ScreenNoodle.SingleInstance", out first))
            using (EventWaitHandle show = new EventWaitHandle(false, EventResetMode.AutoReset, "ScreenNoodle.Show"))
            using (EventWaitHandle quit = new EventWaitHandle(false, EventResetMode.AutoReset, "ScreenNoodle.Quit"))
            {
                if (!first)
                {
                    show.Set(); // already running: bring that one up
                    return;
                }
                Application app = new Application { ShutdownMode = ShutdownMode.OnExplicitShutdown };
                Controller controller = new Controller();
                app.Startup += delegate
                {
                    controller.Start();
                    controller.AddTrayIcon();
                    controller.RegisterShortcuts();
                    if (!args.Contains("--background")) controller.TurnOn(false);
                    ThreadPool.RegisterWaitForSingleObject(show, delegate
                    {
                        app.Dispatcher.BeginInvoke(new Action(delegate { controller.TurnOn(false); }));
                    }, null, -1, false);
                    // The installer asks a running copy to close.
                    ThreadPool.RegisterWaitForSingleObject(quit, delegate
                    {
                        app.Dispatcher.BeginInvoke(new Action(controller.Quit));
                    }, null, -1, true);
                };
                app.Run();
            }
        }
    }
}
