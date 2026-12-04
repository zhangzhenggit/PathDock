using System;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using Forms = System.Windows.Forms;

namespace PathDock;

internal static class Ui
{
    public static readonly Brush Ink = SystemColors.ControlTextBrush, Muted = Brush("#62666C"), Accent = Brush("#0067C0"), Line = Brush("#E2E5EA"), Canvas = Brush("#FAFAFA");
    static readonly Brush panelTint = Flat("#FBFBFC"), headerTint = Flat("#F5F6F8");
    static readonly Brush edgeTint = Flat("#202125"), edgeOutline = Flat("#34363B");
    static readonly Brush hoverTint = Flat("#EDF0F4"), pressTint = Flat("#E3E7ED");
    static readonly Brush selectionTint = Flat("#E4EEF9");
    public static Brush PanelBackground => SystemParameters.HighContrast ? SystemColors.WindowBrush : panelTint;
    public static Brush HeaderBackground => SystemParameters.HighContrast ? SystemColors.ControlBrush : headerTint;
    public static Brush EdgeBackground => SystemParameters.HighContrast ? SystemColors.ControlBrush : edgeTint;
    public static Brush EdgeOutline => SystemParameters.HighContrast ? SystemColors.WindowTextBrush : edgeOutline;
    public static Brush HoverBackground => SystemParameters.HighContrast ? SystemColors.HighlightBrush : hoverTint;
    public static Brush PressBackground => SystemParameters.HighContrast ? SystemColors.HighlightBrush : pressTint;
    public static Brush SelectionBackground => SystemParameters.HighContrast ? SystemColors.HighlightBrush : selectionTint;
    static Brush Flat(string color) { var brush = Brush(color); brush.Freeze(); return brush; }
    public static double ExplorerFontSize => SystemFonts.MessageFontSize;
    public static SolidColorBrush Brush(string color) => (SolidColorBrush)new BrushConverter().ConvertFromString(color)!;
    public static void CrispText(FrameworkElement element)
    {
        element.UseLayoutRounding = true; element.SnapsToDevicePixels = true;
        TextOptions.SetTextFormattingMode(element, TextFormattingMode.Display);
        TextOptions.SetTextRenderingMode(element, TextRenderingMode.ClearType);
        TextOptions.SetTextHintingMode(element, TextHintingMode.Fixed);
        RenderOptions.SetClearTypeHint(element, ClearTypeHint.Enabled);
    }
    public static TextBlock Text(string text, double size = 13, Brush? color = null, bool bold = false) => new() { Text = text, FontSize = size, Foreground = color ?? Ink, FontWeight = bold ? FontWeights.SemiBold : FontWeights.Normal, VerticalAlignment = VerticalAlignment.Center, TextTrimming = TextTrimming.CharacterEllipsis };
    public static TextBlock Icon(string glyph, double size = 17, Brush? color = null) => new() { Text = glyph, FontFamily = new FontFamily("Segoe Fluent Icons"), FontSize = size, Foreground = color ?? Muted, VerticalAlignment = VerticalAlignment.Center, HorizontalAlignment = HorizontalAlignment.Center };
    public static Button Button(object content, bool primary = false)
    {
        var button = new Button { Content = content, Background = primary ? Accent : Brushes.Transparent, Foreground = primary ? Brushes.White : Ink, BorderThickness = new Thickness(0), Padding = new Thickness(8, 5, 8, 5), Cursor = Cursors.Arrow, Focusable = false, HorizontalContentAlignment = HorizontalAlignment.Center };
        var template = new ControlTemplate(typeof(Button));
        var border = new FrameworkElementFactory(typeof(Border)); border.Name = "surface"; border.SetValue(Border.CornerRadiusProperty, new CornerRadius(3)); border.SetValue(Border.BackgroundProperty, new TemplateBindingExtension(Control.BackgroundProperty));
        var presenter = new FrameworkElementFactory(typeof(ContentPresenter)); presenter.SetValue(ContentPresenter.MarginProperty, new TemplateBindingExtension(Control.PaddingProperty)); presenter.SetValue(ContentPresenter.HorizontalAlignmentProperty, new TemplateBindingExtension(Control.HorizontalContentAlignmentProperty)); presenter.SetValue(ContentPresenter.VerticalAlignmentProperty, VerticalAlignment.Center); border.AppendChild(presenter); template.VisualTree = border;
        var hover = new Trigger { Property = UIElement.IsMouseOverProperty, Value = true }; hover.Setters.Add(new Setter(Border.BackgroundProperty, primary ? Brush("#005A9E") : HoverBackground, "surface")); template.Triggers.Add(hover);
        var pressed = new Trigger { Property = System.Windows.Controls.Primitives.ButtonBase.IsPressedProperty, Value = true }; pressed.Setters.Add(new Setter(Border.BackgroundProperty, primary ? Brush("#004A86") : PressBackground, "surface")); template.Triggers.Add(pressed);
        if (SystemParameters.HighContrast && !primary)
        {
            hover.Setters.Add(new Setter(Control.ForegroundProperty, SystemColors.HighlightTextBrush));
            pressed.Setters.Add(new Setter(Control.ForegroundProperty, SystemColors.HighlightTextBrush));
        }
        var disabled = new Trigger { Property = UIElement.IsEnabledProperty, Value = false }; disabled.Setters.Add(new Setter(UIElement.OpacityProperty, .4)); template.Triggers.Add(disabled);
        button.Template = template; return button;
    }
    public static Button IconButton(string glyph, string tip) { var b = Button(Icon(glyph, 14, Ink)); b.Width = 28; b.Height = 28; b.Padding = new Thickness(5); b.ToolTip = tip; System.Windows.Automation.AutomationProperties.SetName(b, tip); return b; }
    public static TextBox Input(string text = "") => new() { Text = text, FontSize = 13, Padding = new Thickness(10, 7, 10, 7), Background = Brushes.White, Foreground = Ink, BorderBrush = Line, BorderThickness = new Thickness(1), VerticalContentAlignment = VerticalAlignment.Center };
    public static void Message(Window owner, string text)
    {
        if (owner is DockDialog dockDialog)
        {
            dockDialog.SuppressDeactivateDismiss = true;
            try { MessageBox.Show(owner, text, "PathDock", MessageBoxButton.OK, MessageBoxImage.Information); }
            finally { dockDialog.SuppressDeactivateDismiss = false; }
            return;
        }
        MessageBox.Show(owner, text, "PathDock", MessageBoxButton.OK, MessageBoxImage.Information);
    }
}

internal sealed class DockDialog : Window
{
    public StackPanel Body { get; } = new();
    public bool DismissOnDeactivate { get; set; } = true;
    internal bool SuppressDeactivateDismiss { get; set; }

    public DockDialog(Window owner, string title, string subtitle, double width = 460, double height = 400)
    {
        Owner = owner; Title = title + " - PathDock"; Width = width; Height = height;
        ResizeMode = ResizeMode.NoResize; WindowStartupLocation = WindowStartupLocation.Manual;
        ShowInTaskbar = false; Topmost = true;
        Background = Ui.PanelBackground; FontFamily = new FontFamily("Microsoft YaHei UI"); FontSize = Ui.ExplorerFontSize;
        Ui.CrispText(this);
        Icon = AppIcon.Image;
        var grid = new Grid { Margin = new Thickness(16), Background = Ui.PanelBackground };
        grid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        grid.RowDefinitions.Add(new RowDefinition());
        var head = new StackPanel();
        if (!string.IsNullOrWhiteSpace(subtitle))
        {
            var description = Ui.Text(subtitle, 12, Ui.Muted);
            description.TextWrapping = TextWrapping.Wrap;
            description.Margin = new Thickness(0, 0, 0, 12);
            head.Children.Add(description);
        }
        grid.Children.Add(head);
        var scroll = new ScrollViewer { Content = Body, VerticalScrollBarVisibility = ScrollBarVisibility.Auto, HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled };
        Grid.SetRow(scroll, 1); grid.Children.Add(scroll); Content = grid;

        PreviewKeyDown += (_, e) => { if (e.Key == Key.Escape) { Close(); e.Handled = true; } };
        Deactivated += (_, _) =>
        {
            if (DismissOnDeactivate && !SuppressDeactivateDismiss && IsVisible)
                Dispatcher.BeginInvoke(new Action(() => { if (IsVisible && !IsActive && !SuppressDeactivateDismiss) Close(); }));
        };
        Loaded += (_, _) => PositionWithinScreen(owner);
    }

    void PositionWithinScreen(Window owner)
    {
        try
        {
            var ownerHandle = new WindowInteropHelper(owner).Handle;
            var screen = ownerHandle != IntPtr.Zero ? Forms.Screen.FromHandle(ownerHandle) : Forms.Screen.PrimaryScreen;
            if (screen == null) return;
            var dpi = VisualTreeHelper.GetDpi(this);
            var area = screen.WorkingArea;
            var workLeft = area.Left / dpi.DpiScaleX;
            var workTop = area.Top / dpi.DpiScaleY;
            var workWidth = area.Width / dpi.DpiScaleX;
            var workHeight = area.Height / dpi.DpiScaleY;
            var w = ActualWidth > 0 ? ActualWidth : Width;
            var h = ActualHeight > 0 ? ActualHeight : Height;
            Left = Math.Clamp(workLeft + (workWidth - w) / 2, workLeft + 8, Math.Max(workLeft + 8, workLeft + workWidth - w - 8));
            Top = Math.Clamp(workTop + (workHeight - h) / 2, workTop + 8, Math.Max(workTop + 8, workTop + workHeight - h - 8));
        }
        catch { }
    }
}
