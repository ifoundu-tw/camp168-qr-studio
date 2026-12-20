using System;
using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Effects;
using System.Windows.Shapes;
using System.Windows.Threading;
using DrawingRectangle = System.Drawing.Rectangle;
using DrawingPoint = System.Drawing.Point;
using Forms = System.Windows.Forms;

internal interface IDesktopOrganizerWindow : IDisposable
{
    bool IsDisposed { get; }
    bool Attached { get; }
    void Show();
    void Apply();
    void EnsureReachable();
}

// WPF's controls render into the same per-pixel surface. The real TextBox keeps
// its IME, selection, undo, caret and clipboard behavior; only background brushes
// receive the user's alpha. No whole-window Opacity/SetLayeredWindowAttributes.
internal sealed class NoteSurface : IDesktopOrganizerWindow
{
    private const int HeaderHeight = 36;
    private const long ChildStyle = 0x40000000L, PopupStyle = 0x80000000L;
    private const uint NoActivate = 0x10, NoOwnerZOrder = 0x200, FrameChanged = 0x20;
    private readonly DesktopOrganizer.Group group;
    private readonly IntPtr desktop;
    private readonly Action changed, clamp, pin, collapse, remove, openMain;
    private Window window;
    private readonly Grid header;
    private readonly Border body, headerBackground;
    private readonly Border outline;
    private readonly TextBlock title;
    private readonly TextBox editor;
    private readonly Button pinButton, collapseButton;
    private readonly Thumb resize;
    private readonly MenuItem pinMenu;
    private IntPtr handle;
    private HwndSource source;
    private bool disposed, closed, applying, moving, resizing, shown, hasPlacement, rehosting, surfacePinned;
    private DrawingRectangle starting, lastKnownBounds;
    private DrawingPoint origin;
    private DateTime nextVisibilityRepair;
    private int visibilityRepairAttempts;

    internal NoteSurface(DesktopOrganizer.Group group, IntPtr desktop, Action changed, Action clamp,
        Action pin, Action collapse, Action remove, Action openMain)
    {
        if (group == null || group.kind != "note") throw new ArgumentException("便籤資料不正確。");
        this.group = group; this.desktop = desktop;
        this.changed = changed ?? delegate { }; this.clamp = clamp ?? delegate { };
        this.pin = pin ?? delegate { }; this.collapse = collapse ?? delegate { };
        this.remove = remove ?? delegate { }; this.openMain = openMain ?? delegate { };
        surfacePinned = group.pinned;
        window = CreateWindow();
        var layout = new Grid();
        layout.RowDefinitions.Add(new RowDefinition { Height = new GridLength(HeaderHeight) });
        layout.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
        headerBackground = new Border { CornerRadius = new CornerRadius(5, 5, 0, 0) };
        header = new Grid { Background = Brushes.Transparent };
        header.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        header.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(32) });
        header.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(32) });
        title = new TextBlock {
            Margin = new Thickness(10, 0, 4, 0), VerticalAlignment = VerticalAlignment.Center,
            TextTrimming = TextTrimming.CharacterEllipsis, FontSize = 14, FontWeight = FontWeights.Bold,
            FontFamily = new FontFamily("Microsoft JhengHei UI"), IsHitTestVisible = false
        };
        header.Children.Add(title);
        pinButton = HeaderButton(); Grid.SetColumn(pinButton, 1); header.Children.Add(pinButton);
        collapseButton = HeaderButton(); Grid.SetColumn(collapseButton, 2); header.Children.Add(collapseButton);
        pinButton.Click += delegate { this.pin(); };
        collapseButton.Click += delegate { this.collapse(); };
        headerBackground.Child = header; layout.Children.Add(headerBackground);
        editor = new TextBox {
            Text = group.text ?? "", Background = Brushes.Transparent, BorderThickness = new Thickness(0),
            Padding = new Thickness(8, 6, 8, 12), FontFamily = new FontFamily("Microsoft JhengHei UI"),
            FontSize = 15, AcceptsReturn = true, AcceptsTab = true, MaxLength = 100000,
            TextWrapping = TextWrapping.Wrap, VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
            IsUndoEnabled = true, UndoLimit = 100, Opacity = 1
        };
        body = new Border { Child = editor, CornerRadius = new CornerRadius(0, 0, 5, 5) };
        Grid.SetRow(body, 1); layout.Children.Add(body);
        resize = new Thumb {
            Width = 18, Height = 14, HorizontalAlignment = HorizontalAlignment.Right,
            VerticalAlignment = VerticalAlignment.Bottom, Cursor = Cursors.SizeNWSE,
            Opacity = 1, Template = ResizeTemplate()
        };
        Grid.SetRow(resize, 1); layout.Children.Add(resize);
        outline = new Border { CornerRadius = new CornerRadius(5), BorderThickness = new Thickness(1), Child = layout };
        window.Content = outline;
        var menu = new ContextMenu();
        menu.Items.Add(Menu("開啟小工具", delegate { this.openMain(); }));
        pinMenu = Menu("大頭針置頂", delegate { this.pin(); }); menu.Items.Add(pinMenu);
        menu.Items.Add(Menu("收合／展開", delegate { this.collapse(); }));
        menu.Items.Add(new Separator()); menu.Items.Add(Menu("移除便籤", delegate { this.remove(); }));
        header.ContextMenu = menu;
        // Keep TextBox's built-in editing menu, with an additional pin action.
        editor.ContextMenu = EditingMenu();
        editor.TextChanged += delegate {
            if (applying || disposed) return;
            group.text = editor.Text; this.changed();
        };
        header.MouseLeftButtonDown += HeaderDown;
        header.MouseMove += HeaderMove;
        header.MouseLeftButtonUp += HeaderUp;
        header.LostMouseCapture += delegate { FinishMove(false); };
        resize.DragStarted += delegate { BeginResize(); };
        resize.DragDelta += delegate { ResizeMove(); };
        resize.DragCompleted += delegate(object sender, DragCompletedEventArgs args) { FinishResize(args.Canceled); };
        BindWindow(window);
        Apply();
    }

    private Window CreateWindow()
    {
        return new Window {
            WindowStyle = WindowStyle.None, AllowsTransparency = true, Background = Brushes.Transparent,
            ResizeMode = ResizeMode.NoResize, ShowInTaskbar = false, ShowActivated = false,
            SizeToContent = SizeToContent.Manual, Width = group.width,
            Height = group.collapsed ? HeaderHeight : group.height,
            UseLayoutRounding = true, SnapsToDevicePixels = true,
            Title = group.title, WindowStartupLocation = WindowStartupLocation.Manual
        };
    }
    private void BindWindow(Window target)
    {
        target.PreviewKeyDown += delegate(object sender, KeyEventArgs args) {
            if (!ReferenceEquals(window, target)) return;
            if (args.Key == Key.Escape && (moving || resizing)) {
                FinishMove(true); FinishResize(true); args.Handled = true;
            }
        };
        target.SourceInitialized += delegate {
            if (!ReferenceEquals(window, target)) return;
            handle = new WindowInteropHelper(target).Handle;
            source = HwndSource.FromHwnd(handle);
            if (source != null) source.AddHook(WindowMessage);
            ApplyPlacement();
        };
        target.Closing += delegate(object sender, CancelEventArgs args) {
            if (!disposed && ReferenceEquals(window, target)) args.Cancel = true;
        };
        target.Closed += delegate {
            if (!ReferenceEquals(window, target)) return;
            closed = true; handle = IntPtr.Zero; moving = resizing = false;
        };
    }

    private static Button HeaderButton()
    {
        return new Button { Margin = new Thickness(2, 4, 2, 4), Padding = new Thickness(0),
            Background = Brushes.Transparent, BorderThickness = new Thickness(0), Focusable = false,
            Cursor = Cursors.Hand, Opacity = 1 };
    }
    private static ControlTemplate ResizeTemplate()
    {
        var template = new ControlTemplate(typeof(Thumb));
        var root = new FrameworkElementFactory(typeof(Grid));
        root.SetValue(Panel.BackgroundProperty, Brushes.Transparent);
        var label = new FrameworkElementFactory(typeof(TextBlock));
        label.SetValue(TextBlock.TextProperty, "◢"); label.SetValue(TextBlock.FontSizeProperty, 12.0);
        label.SetValue(TextBlock.ForegroundProperty, Brushes.White);
        label.SetValue(FrameworkElement.HorizontalAlignmentProperty, HorizontalAlignment.Right);
        label.SetValue(FrameworkElement.VerticalAlignmentProperty, VerticalAlignment.Bottom);
        root.AppendChild(label); template.VisualTree = root; return template;
    }
    private static MenuItem Menu(string label, Action action)
    {
        var item = new MenuItem { Header = label }; item.Click += delegate { action(); }; return item;
    }
    private ContextMenu EditingMenu()
    {
        var menu = new ContextMenu();
        menu.Items.Add(new MenuItem { Header = "復原", Command = ApplicationCommands.Undo, CommandTarget = editor });
        menu.Items.Add(new Separator());
        menu.Items.Add(new MenuItem { Header = "剪下", Command = ApplicationCommands.Cut, CommandTarget = editor });
        menu.Items.Add(new MenuItem { Header = "複製", Command = ApplicationCommands.Copy, CommandTarget = editor });
        menu.Items.Add(new MenuItem { Header = "貼上", Command = ApplicationCommands.Paste, CommandTarget = editor });
        menu.Items.Add(new MenuItem { Header = "全選", Command = ApplicationCommands.SelectAll, CommandTarget = editor });
        menu.Items.Add(new Separator());
        var toggle = Menu("大頭針置頂", delegate { pin(); }); menu.Items.Add(toggle);
        menu.Opened += delegate { toggle.Header = group.pinned ? "取消大頭針置頂" : "大頭針置頂"; toggle.IsChecked = group.pinned; };
        return menu;
    }
    private static Brush Foreground(Color background)
    {
        return new SolidColorBrush(background.R * .2126 + background.G * .7152 + background.B * .0722 > 155
            ? Color.FromArgb(255, 16, 27, 44) : Colors.White);
    }
    private static DropShadowEffect TextShadow(Brush foreground)
    {
        var solid = foreground as SolidColorBrush;
        bool dark = solid != null && solid.Color.R < 128;
        return new DropShadowEffect { Color = dark ? Colors.White : Colors.Black, Opacity = .9,
            ShadowDepth = 0, BlurRadius = 2, RenderingBias = RenderingBias.Quality };
    }
    private static Canvas PinGlyph(bool pinned, Brush foreground)
    {
        var canvas = new Canvas { Width = 19, Height = 21, IsHitTestVisible = false };
        var shape = new Path {
            Data = Geometry.Parse("M 5,2 L 14,2 L 12,5 L 12,10 L 16,13 L 10,13 L 10,20 L 8,20 L 8,13 L 2,13 L 6,10 L 6,5 Z"),
            Stroke = foreground, StrokeThickness = 1.2,
            Fill = pinned ? new SolidColorBrush(Color.FromArgb(255, 255, 212, 74)) : Brushes.Transparent
        };
        canvas.Children.Add(shape); return canvas;
    }

    public bool IsDisposed { get { return disposed || closed; } }
    public bool Attached
    {
        get {
            if (disposed || closed || handle == IntPtr.Zero || !IsWindow(handle)) return false;
            if (group.pinned) return (GetLong(handle, -16).ToInt64() & ChildStyle) == 0 && (GetLong(handle, -20).ToInt64() & 8) != 0;
            return desktop != IntPtr.Zero && IsWindow(desktop) && GetParent(handle) == desktop;
        }
    }
    public void Show()
    {
        if (disposed || closed || shown) return;
        System.Windows.Forms.Integration.ElementHost.EnableModelessKeyboardInterop(window);
        shown = true; window.Show(); Apply();
    }
    public void Apply()
    {
        if (disposed || closed) return;
        applying = true;
        try {
            Color color = (Color)ColorConverter.ConvertFromString(group.color);
            byte alpha = (byte)Math.Round(Math.Max(.1, Math.Min(1, group.opacity)) * 255);
            var background = new SolidColorBrush(Color.FromArgb(alpha, color.R, color.G, color.B));
            body.Background = background;
            headerBackground.Background = new SolidColorBrush(Color.FromArgb(alpha,
                (byte)(color.R * .8), (byte)(color.G * .8), (byte)(color.B * .8)));
            Brush foreground = Foreground(color);
            title.Foreground = foreground; title.Effect = TextShadow(foreground); title.Text = group.title;
            editor.Foreground = foreground; editor.CaretBrush = foreground; editor.Effect = TextShadow(foreground);
            editor.Opacity = 1; window.Opacity = 1;
            outline.BorderBrush = foreground;
            if (editor.Text != (group.text ?? "")) {
                int start = editor.SelectionStart, length = editor.SelectionLength;
                editor.Text = group.text ?? "";
                editor.Select(Math.Min(start, editor.Text.Length), Math.Min(length, Math.Max(0, editor.Text.Length - start)));
            }
            body.Visibility = resize.Visibility = group.collapsed ? Visibility.Collapsed : Visibility.Visible;
            pinButton.Content = PinGlyph(group.pinned, foreground);
            pinButton.ToolTip = group.pinned ? "取消大頭針置頂" : "大頭針置頂";
            pinMenu.IsChecked = group.pinned; pinMenu.Header = pinButton.ToolTip;
            collapseButton.Content = new TextBlock { Text = group.collapsed ? "+" : "−", FontSize = 20,
                Foreground = foreground, VerticalAlignment = VerticalAlignment.Center, HorizontalAlignment = HorizontalAlignment.Center };
            collapseButton.ToolTip = group.collapsed ? "展開便籤" : "收合便籤";
            window.Title = group.title;
            ApplyPlacement();
        }
        finally { applying = false; }
    }
    private void ApplyPlacement()
    {
        if (disposed || closed) return;
        if (handle != IntPtr.Zero && shown && !rehosting && surfacePinned != group.pinned) {
            RehostForPinMode(); return;
        }
        if (handle == IntPtr.Zero) {
            window.Width = group.width; window.Height = group.collapsed ? HeaderHeight : group.height; return;
        }
        long style = GetLong(handle, -16).ToInt64();
        long extended = GetLong(handle, -20).ToInt64();
        bool placementPinned = rehosting ? surfacePinned : group.pinned;
        SetLong(handle, -20, new IntPtr((extended | 0x80L) & ~0x40000L));
        if (placementPinned) {
            if ((style & ChildStyle) != 0) SetParentChecked(handle, IntPtr.Zero);
            SetLong(handle, -16, new IntPtr((style & ~ChildStyle) | PopupStyle));
            SetPosition(handle, new IntPtr(-1), group.x, group.y, group.width,
                group.collapsed ? HeaderHeight : group.height, NoActivate | NoOwnerZOrder | FrameChanged);
        } else {
            if (desktop == IntPtr.Zero || !IsWindow(desktop)) throw new MomoError("Windows 桌面尚未就緒，無法附加便籤。");
            SetPosition(handle, new IntPtr(-2), 0, 0, 0, 0, NoActivate | NoOwnerZOrder | 3);
            SetLong(handle, -16, new IntPtr((style & ~PopupStyle) | ChildStyle));
            if (GetParent(handle) != desktop) SetParentChecked(handle, desktop);
            var location = new DrawingPoint(group.x, group.y); ScreenToClient(desktop, ref location);
            SetPosition(handle, IntPtr.Zero, location.X, location.Y, group.width,
                group.collapsed ? HeaderHeight : group.height, NoActivate | NoOwnerZOrder | FrameChanged);
        }
        lastKnownBounds = Bounds(); hasPlacement = true;
    }

    private void RehostForPinMode()
    {
        // A .NET Framework WPF per-pixel target can stop presenting after its
        // HWND changes from top-level back to child, even though Win32 reports
        // a visible window at the correct z-order. Create only a fresh native
        // surface for explicit pin changes. Keep the actual editor/content tree.
        Window previous = window;
        HwndSource previousSource = source;
        IntPtr previousHandle = handle;
        bool previousPinned = surfacePinned;
        DrawingRectangle previousBounds = hasPlacement ? lastKnownBounds : Bounds();
        int selectionStart = editor.SelectionStart, selectionLength = editor.SelectionLength;
        Window replacement = null;
        rehosting = true;
        moving = resizing = false;
        if (header.IsMouseCaptured) header.ReleaseMouseCapture();
        if (resize.IsDragging) resize.CancelDrag();
        try {
            previous.Content = null;
            replacement = CreateWindow();
            window = replacement; handle = IntPtr.Zero; source = null; closed = false; shown = false;
            surfacePinned = group.pinned;
            BindWindow(replacement); replacement.Content = outline;
            Show();
            replacement.UpdateLayout();
            editor.Select(Math.Min(selectionStart, editor.Text.Length),
                Math.Min(selectionLength, Math.Max(0, editor.Text.Length - selectionStart)));
            if (!WaitForNativeSurface(handle)) throw new MomoError("新的便籤畫面尚未就緒，已保留原本的便籤。");
        }
        catch (Exception) {
            // Roll back the host transaction before propagating the original
            // error. Never leave saved text attached to a failed/hidden host.
            if (replacement != null) replacement.Content = null;
            window = previous; source = previousSource; handle = previousHandle;
            surfacePinned = group.pinned = previousPinned; closed = false; shown = true;
            group.x = previousBounds.X; group.y = previousBounds.Y;
            group.width = previousBounds.Width; group.height = previousBounds.Height;
            previous.Content = outline;
            if (replacement != null) replacement.Close();
            previous.Show(); Apply(); changed();
            throw;
        }
        finally { rehosting = false; }
        if (previousSource != null && !previousSource.IsDisposed) previousSource.RemoveHook(WindowMessage);
        previous.Close();
        if (group.pinned != surfacePinned) window.Dispatcher.BeginInvoke(new Action(Apply), DispatcherPriority.Background);
    }

    private static bool WaitForNativeSurface(IntPtr target)
    {
        // Read this note's native output, not RenderTargetBitmap: the latter can
        // succeed while the HWND's per-pixel surface is completely blank.
        bool ready = false;
        var frame = new DispatcherFrame();
        DateTime deadline = DateTime.UtcNow.AddSeconds(1.5);
        var timer = new DispatcherTimer(DispatcherPriority.Background) { Interval = TimeSpan.FromMilliseconds(20) };
        timer.Tick += delegate {
            if (IsWindow(target) && IsWindowVisible(target) && NativeSurfaceHasPixels(target)) {
                ready = true; frame.Continue = false;
            } else if (DateTime.UtcNow >= deadline) frame.Continue = false;
        };
        try { timer.Start(); Dispatcher.PushFrame(frame); }
        finally { timer.Stop(); }
        return ready;
    }
    private static bool NativeSurfaceHasPixels(IntPtr target)
    {
        // The opaque outline/text always contributes non-black pixels, even
        // when the chosen background is black at 10% opacity. A small header
        // crop bounds allocation and avoids copying or retaining note content.
        using (var bitmap = new System.Drawing.Bitmap(192, HeaderHeight, System.Drawing.Imaging.PixelFormat.Format32bppArgb)) {
            using (var graphics = System.Drawing.Graphics.FromImage(bitmap)) {
                graphics.Clear(System.Drawing.Color.Black);
                IntPtr dc = graphics.GetHdc();
                bool painted;
                try { painted = PrintWindow(target, dc, 2); }
                finally { graphics.ReleaseHdc(dc); }
                if (!painted) return false;
            }
            for (int x = 8; x < bitmap.Width - 8; x += 4)
                for (int y = 0; y < bitmap.Height; y += 3) {
                    var pixel = bitmap.GetPixel(x, y);
                    if (pixel.R > 2 || pixel.G > 2 || pixel.B > 2) return true;
                }
        }
        return false;
    }
    private static void SetParentChecked(IntPtr child, IntPtr parent)
    {
        SetLastError(0); IntPtr previous = SetParent(child, parent); int error = Marshal.GetLastWin32Error();
        // GetParent on a popup reports its owner (WPF uses a hidden owner when
        // ShowInTaskbar=false), which is different from being a WS_CHILD.
        if ((previous == IntPtr.Zero && error != 0) || (parent != IntPtr.Zero && GetParent(child) != parent))
            throw new MomoError("無法切換便籤的大頭針置頂狀態。");
    }
    private static void SetPosition(IntPtr window, IntPtr after, int x, int y, int width, int height, uint flags)
    {
        if (!SetWindowPos(window, after, x, y, width, height, flags))
            throw new MomoError("無法更新便籤的位置或大小。");
    }
    public void EnsureReachable()
    {
        if (disposed || closed || rehosting) return;
        var before = Bounds(); clamp();
        if (Bounds() != before) { Apply(); changed(); }
        else if (shown && !Attached) Apply();
        else if (shown && Attached) RepairOwnVisibility();
    }
    private void RepairOwnVisibility()
    {
        // Normal app occlusion and a hidden desktop ancestor are not damage.
        // Repair only this note's own lost WS_VISIBLE, without reparenting or
        // replacing a healthy editor on the manager's periodic recovery tick.
        if ((GetLong(handle, -16).ToInt64() & 0x10000000L) != 0) {
            visibilityRepairAttempts = 0; return;
        }
        if (!surfacePinned && !IsWindowVisible(desktop)) return;
        if (DateTime.UtcNow < nextVisibilityRepair) return;
        try {
            SetPosition(handle, IntPtr.Zero, 0, 0, 0, 0, NoActivate | NoOwnerZOrder | 7 | 0x40);
            window.InvalidateVisual();
            if (IsWindowVisible(handle)) { visibilityRepairAttempts = 0; return; }
        }
        catch (MomoError) { /* A disappearing desktop is retried by the manager. */ }
        visibilityRepairAttempts++;
        nextVisibilityRepair = DateTime.UtcNow.AddSeconds(visibilityRepairAttempts < 2 ? .3 : 30);
    }
    private DrawingRectangle Bounds() { return new DrawingRectangle(group.x, group.y, group.width, group.height); }
    private bool GestureHostAvailable()
    {
        return !disposed && !closed && handle != IntPtr.Zero && IsWindow(handle) &&
            (group.pinned || (desktop != IntPtr.Zero && IsWindow(desktop)));
    }
    private void AbandonGesture()
    {
        // Clear both flags first: releasing WPF capture can synchronously raise
        // LostMouseCapture/DragCompleted and must not recursively place again.
        moving = resizing = false;
        if (header.IsMouseCaptured) header.ReleaseMouseCapture();
        if (resize.IsDragging) resize.CancelDrag();
        if (hasPlacement) {
            group.x = lastKnownBounds.X; group.y = lastKnownBounds.Y;
            group.width = lastKnownBounds.Width; group.height = lastKnownBounds.Height;
        }
        changed(); // Save the last successful geometry; manager recovery rehosts.
    }
    private bool TryPlacement()
    {
        if (!GestureHostAvailable()) { AbandonGesture(); return false; }
        try { ApplyPlacement(); return true; }
        catch (MomoError) { AbandonGesture(); return false; }
    }
    private void HeaderDown(object sender, MouseButtonEventArgs args)
    {
        if (IsButtonSource(args.OriginalSource as DependencyObject)) return;
        if (args.ClickCount == 2) { collapse(); args.Handled = true; return; }
        if (!GestureHostAvailable()) { AbandonGesture(); args.Handled = true; return; }
        moving = true; origin = Forms.Cursor.Position; starting = Bounds();
        header.CaptureMouse(); args.Handled = true;
    }
    private static bool IsButtonSource(DependencyObject source)
    {
        while (source != null) { if (source is ButtonBase) return true; source = VisualTreeHelper.GetParent(source); }
        return false;
    }
    private void HeaderMove(object sender, MouseEventArgs args)
    {
        if (!moving) return;
        if (args.LeftButton != MouseButtonState.Pressed) { FinishMove(false); return; }
        DrawingPoint now = Forms.Cursor.Position;
        group.x = starting.X + now.X - origin.X; group.y = starting.Y + now.Y - origin.Y;
        TryPlacement();
    }
    private void HeaderUp(object sender, MouseButtonEventArgs args) { if (moving) { FinishMove(false); args.Handled = true; } }
    private void FinishMove(bool cancel)
    {
        if (!moving) return;
        moving = false; if (cancel) { group.x = starting.X; group.y = starting.Y; }
        header.ReleaseMouseCapture(); clamp(); if (TryPlacement()) changed();
    }
    private void BeginResize()
    {
        if (!GestureHostAvailable()) { AbandonGesture(); return; }
        resizing = true; origin = Forms.Cursor.Position; starting = Bounds();
    }
    private void ResizeMove()
    {
        if (!resizing) return;
        DrawingPoint now = Forms.Cursor.Position;
        group.width = Math.Max(200, Math.Min(4096, starting.Width + now.X - origin.X));
        group.height = Math.Max(120, Math.Min(4096, starting.Height + now.Y - origin.Y));
        TryPlacement();
    }
    private void FinishResize(bool cancel)
    {
        if (!resizing) return;
        resizing = false;
        if (resize.IsDragging) resize.CancelDrag();
        if (cancel) { group.width = starting.Width; group.height = starting.Height; }
        clamp(); if (TryPlacement()) changed();
    }
    private IntPtr WindowMessage(IntPtr hwnd, int message, IntPtr wp, IntPtr lp, ref bool handled)
    {
        if (message == 0x1F) { FinishMove(true); FinishResize(true); }
        return IntPtr.Zero;
    }
    public void Dispose()
    {
        if (disposed) return;
        disposed = true; moving = resizing = false;
        if (source != null) { if (!source.IsDisposed) source.RemoveHook(WindowMessage); source = null; }
        if (!closed) window.Close(); handle = IntPtr.Zero;
    }

    // Exposed internally only for the owned-window/offscreen contract harness.
    internal Window TestWindow { get { return window; } }
    internal TextBox TestEditor { get { return editor; } }
    internal Border TestBody { get { return body; } }
    internal TextBlock TestTitle { get { return title; } }
    internal IntPtr TestHandle { get { return handle; } }

    [DllImport("user32.dll")] private static extern bool IsWindow(IntPtr window);
    [DllImport("user32.dll")] private static extern bool IsWindowVisible(IntPtr window);
    [DllImport("user32.dll")] private static extern bool PrintWindow(IntPtr window, IntPtr dc, uint flags);
    [DllImport("user32.dll")] private static extern IntPtr GetParent(IntPtr window);
    [DllImport("user32.dll", SetLastError = true)] private static extern IntPtr SetParent(IntPtr child, IntPtr parent);
    [DllImport("user32.dll")] private static extern bool ScreenToClient(IntPtr window, ref DrawingPoint point);
    [DllImport("user32.dll", SetLastError = true)] private static extern bool SetWindowPos(IntPtr window, IntPtr after, int x, int y, int width, int height, uint flags);
    [DllImport("kernel32.dll")] private static extern void SetLastError(uint error);
    [DllImport("user32.dll", EntryPoint = "GetWindowLongPtrW")] private static extern IntPtr GetLong64(IntPtr window, int index);
    [DllImport("user32.dll", EntryPoint = "GetWindowLongW")] private static extern int GetLong32(IntPtr window, int index);
    [DllImport("user32.dll", EntryPoint = "SetWindowLongPtrW")] private static extern IntPtr SetLong64(IntPtr window, int index, IntPtr value);
    [DllImport("user32.dll", EntryPoint = "SetWindowLongW")] private static extern int SetLong32(IntPtr window, int index, int value);
    private static IntPtr GetLong(IntPtr window, int index) { return IntPtr.Size == 8 ? GetLong64(window, index) : new IntPtr(GetLong32(window, index)); }
    private static void SetLong(IntPtr window, int index, IntPtr value)
    {
        if (IntPtr.Size == 8) SetLong64(window, index, value); else SetLong32(window, index, value.ToInt32());
    }
}
