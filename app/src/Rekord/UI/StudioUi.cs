using System;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Data;
using System.Windows.Media;
using System.Windows.Shapes;

namespace Rekord.UI;

/// <summary>
/// Shared dark-studio palette, custom WPF control styles (eliminating bright Aero hover/ComboBox glitches),
/// and crisp DPI-independent monochrome vector icons across all Rekord Windows screens.
/// </summary>
internal static class StudioUi
{
    public static readonly Color WindowBg = Color.FromRgb(22, 24, 31);
    public static readonly Color SurfaceBg = Color.FromRgb(28, 30, 38);
    public static readonly Color RecessedBg = Color.FromRgb(17, 19, 24);
    public static readonly Color CaptureBlue = Color.FromRgb(71, 161, 255);
    public static readonly Color RekordCrimson = Color.FromRgb(245, 74, 69);
    public static readonly Color SuccessGreen = Color.FromRgb(74, 222, 128);

    /// <summary>
    /// Creates a crisp rounded dark-studio WPF Button Style without Windows Aero light-blue hover glitches.
    /// </summary>
    public static Style CreateButtonStyle(double cornerRadius = 7, Color? hoverOverlay = null, Color? pressedOverlay = null)
    {
        var hoverBrush = new SolidColorBrush(hoverOverlay ?? Color.FromArgb(26, 255, 255, 255));
        var pressBrush = new SolidColorBrush(pressedOverlay ?? Color.FromArgb(44, 255, 255, 255));

        var style = new Style(typeof(Button));
        var template = new ControlTemplate(typeof(Button));

        var outerBorder = new FrameworkElementFactory(typeof(Border), "OuterBorder");
        outerBorder.SetValue(Border.CornerRadiusProperty, new CornerRadius(cornerRadius));
        outerBorder.SetBinding(Border.BackgroundProperty, new Binding("Background") { RelativeSource = RelativeSource.TemplatedParent });
        outerBorder.SetBinding(Border.BorderBrushProperty, new Binding("BorderBrush") { RelativeSource = RelativeSource.TemplatedParent });
        outerBorder.SetBinding(Border.BorderThicknessProperty, new Binding("BorderThickness") { RelativeSource = RelativeSource.TemplatedParent });

        var grid = new FrameworkElementFactory(typeof(Grid));

        var overlay = new FrameworkElementFactory(typeof(Border), "StateOverlay");
        overlay.SetValue(Border.CornerRadiusProperty, new CornerRadius(Math.Max(0, cornerRadius - 0.5)));
        overlay.SetValue(Border.BackgroundProperty, Brushes.Transparent);
        overlay.SetValue(UIElement.IsHitTestVisibleProperty, false);
        grid.AppendChild(overlay);

        var presenter = new FrameworkElementFactory(typeof(ContentPresenter));
        presenter.SetBinding(FrameworkElement.MarginProperty, new Binding("Padding") { RelativeSource = RelativeSource.TemplatedParent });
        presenter.SetBinding(FrameworkElement.HorizontalAlignmentProperty, new Binding("HorizontalContentAlignment") { RelativeSource = RelativeSource.TemplatedParent });
        presenter.SetBinding(FrameworkElement.VerticalAlignmentProperty, new Binding("VerticalContentAlignment") { RelativeSource = RelativeSource.TemplatedParent });
        grid.AppendChild(presenter);

        outerBorder.AppendChild(grid);
        template.VisualTree = outerBorder;

        var hoverTrigger = new Trigger { Property = UIElement.IsMouseOverProperty, Value = true };
        hoverTrigger.Setters.Add(new Setter(Border.BackgroundProperty, hoverBrush, "StateOverlay"));
        template.Triggers.Add(hoverTrigger);

        var pressTrigger = new Trigger { Property = ButtonBase.IsPressedProperty, Value = true };
        pressTrigger.Setters.Add(new Setter(Border.BackgroundProperty, pressBrush, "StateOverlay"));
        template.Triggers.Add(pressTrigger);

        var disabledTrigger = new Trigger { Property = UIElement.IsEnabledProperty, Value = false };
        disabledTrigger.Setters.Add(new Setter(UIElement.OpacityProperty, 0.42, "OuterBorder"));
        template.Triggers.Add(disabledTrigger);

        style.Setters.Add(new Setter(Control.TemplateProperty, template));
        return style;
    }

    /// <summary>
    /// Creates a sleek dark-studio ComboBox style with readable white text and dark popup menu
    /// (replacing WPF's bright Aero white ComboBox).
    /// </summary>
    public static Style CreateDarkComboBoxStyle()
    {
        var style = new Style(typeof(ComboBox));
        style.Setters.Add(new Setter(Control.ForegroundProperty, Brushes.White));
        style.Setters.Add(new Setter(Control.BackgroundProperty, new SolidColorBrush(RecessedBg)));
        style.Setters.Add(new Setter(Control.BorderBrushProperty, new SolidColorBrush(Color.FromArgb(42, 255, 255, 255))));
        style.Setters.Add(new Setter(Control.BorderThicknessProperty, new Thickness(1)));
        style.Setters.Add(new Setter(Control.PaddingProperty, new Thickness(8, 5, 24, 5)));
        style.Setters.Add(new Setter(FrameworkElement.CursorProperty, System.Windows.Input.Cursors.Hand));

        // ItemContainerStyle for dark dropdown items
        var itemStyle = new Style(typeof(ComboBoxItem));
        itemStyle.Setters.Add(new Setter(Control.ForegroundProperty, Brushes.White));
        itemStyle.Setters.Add(new Setter(Control.BackgroundProperty, Brushes.Transparent));
        itemStyle.Setters.Add(new Setter(Control.PaddingProperty, new Thickness(9, 6, 9, 6)));

        var itemTemplate = new ControlTemplate(typeof(ComboBoxItem));
        var itemBorder = new FrameworkElementFactory(typeof(Border), "ItemBd");
        itemBorder.SetValue(Border.CornerRadiusProperty, new CornerRadius(5));
        itemBorder.SetBinding(Border.BackgroundProperty, new Binding("Background") { RelativeSource = RelativeSource.TemplatedParent });
        itemBorder.SetBinding(Border.PaddingProperty, new Binding("Padding") { RelativeSource = RelativeSource.TemplatedParent });
        var itemPresenter = new FrameworkElementFactory(typeof(ContentPresenter));
        itemBorder.AppendChild(itemPresenter);
        itemTemplate.VisualTree = itemBorder;

        var itemHover = new Trigger { Property = UIElement.IsMouseOverProperty, Value = true };
        itemHover.Setters.Add(new Setter(Border.BackgroundProperty, new SolidColorBrush(Color.FromArgb(45, 71, 161, 255)), "ItemBd"));
        itemTemplate.Triggers.Add(itemHover);

        var itemSel = new Trigger { Property = ComboBoxItem.IsSelectedProperty, Value = true };
        itemSel.Setters.Add(new Setter(Border.BackgroundProperty, new SolidColorBrush(Color.FromArgb(72, 71, 161, 255)), "ItemBd"));
        itemTemplate.Triggers.Add(itemSel);

        itemStyle.Setters.Add(new Setter(Control.TemplateProperty, itemTemplate));
        style.Setters.Add(new Setter(ItemsControl.ItemContainerStyleProperty, itemStyle));

        // Main ComboBox ControlTemplate
        var template = new ControlTemplate(typeof(ComboBox));
        var rootGrid = new FrameworkElementFactory(typeof(Grid));

        // ToggleButton covers whole ComboBox
        var toggle = new FrameworkElementFactory(typeof(ToggleButton), "ToggleButton");
        toggle.SetValue(Control.FocusableProperty, false);
        toggle.SetValue(ButtonBase.ClickModeProperty, ClickMode.Press);
        toggle.SetBinding(ToggleButton.IsCheckedProperty, new Binding("IsDropDownOpen")
        {
            Mode = BindingMode.TwoWay,
            RelativeSource = RelativeSource.TemplatedParent
        });

        var toggleTemplate = new ControlTemplate(typeof(ToggleButton));
        var toggleBd = new FrameworkElementFactory(typeof(Border), "ToggleBd");
        toggleBd.SetValue(Border.CornerRadiusProperty, new CornerRadius(6));
        toggleBd.SetValue(Border.BackgroundProperty, new SolidColorBrush(RecessedBg));
        toggleBd.SetValue(Border.BorderBrushProperty, new SolidColorBrush(Color.FromArgb(42, 255, 255, 255)));
        toggleBd.SetValue(Border.BorderThicknessProperty, new Thickness(1));

        var chevron = new FrameworkElementFactory(typeof(System.Windows.Shapes.Path));
        chevron.SetValue(System.Windows.Shapes.Path.DataProperty, Geometry.Parse("M 0 0 L 4 4 L 8 0"));
        chevron.SetValue(Shape.StrokeProperty, new SolidColorBrush(Color.FromArgb(175, 255, 255, 255)));
        chevron.SetValue(Shape.StrokeThicknessProperty, 1.5);
        chevron.SetValue(Shape.StrokeStartLineCapProperty, PenLineCap.Round);
        chevron.SetValue(Shape.StrokeEndLineCapProperty, PenLineCap.Round);
        chevron.SetValue(FrameworkElement.HorizontalAlignmentProperty, HorizontalAlignment.Right);
        chevron.SetValue(FrameworkElement.VerticalAlignmentProperty, VerticalAlignment.Center);
        chevron.SetValue(FrameworkElement.MarginProperty, new Thickness(0, 0, 9, 0));
        toggleBd.AppendChild(chevron);
        toggleTemplate.VisualTree = toggleBd;

        var toggleHover = new Trigger { Property = UIElement.IsMouseOverProperty, Value = true };
        toggleHover.Setters.Add(new Setter(Border.BorderBrushProperty, new SolidColorBrush(Color.FromArgb(90, 255, 255, 255)), "ToggleBd"));
        toggleTemplate.Triggers.Add(toggleHover);

        toggle.SetValue(Control.TemplateProperty, toggleTemplate);
        rootGrid.AppendChild(toggle);

        // Selected item content presenter
        var contentPresenter = new FrameworkElementFactory(typeof(ContentPresenter), "ContentSite");
        contentPresenter.SetValue(UIElement.IsHitTestVisibleProperty, false);
        contentPresenter.SetBinding(ContentPresenter.ContentProperty, new Binding("SelectionBoxItem") { RelativeSource = RelativeSource.TemplatedParent });
        contentPresenter.SetBinding(ContentPresenter.ContentTemplateProperty, new Binding("SelectionBoxItemTemplate") { RelativeSource = RelativeSource.TemplatedParent });
        contentPresenter.SetValue(FrameworkElement.MarginProperty, new Thickness(9, 5, 24, 5));
        contentPresenter.SetValue(FrameworkElement.VerticalAlignmentProperty, VerticalAlignment.Center);
        contentPresenter.SetValue(FrameworkElement.HorizontalAlignmentProperty, HorizontalAlignment.Left);
        rootGrid.AppendChild(contentPresenter);

        // Popup dropdown
        var popup = new FrameworkElementFactory(typeof(Popup), "Popup");
        popup.SetValue(Popup.PlacementProperty, PlacementMode.Bottom);
        popup.SetBinding(Popup.IsOpenProperty, new Binding("IsDropDownOpen") { RelativeSource = RelativeSource.TemplatedParent });
        popup.SetValue(Popup.AllowsTransparencyProperty, true);
        popup.SetValue(UIElement.FocusableProperty, false);
        popup.SetValue(Popup.PopupAnimationProperty, PopupAnimation.Fade);

        var dropBorder = new FrameworkElementFactory(typeof(Border));
        dropBorder.SetValue(Border.CornerRadiusProperty, new CornerRadius(7));
        dropBorder.SetValue(Border.BackgroundProperty, new SolidColorBrush(Color.FromRgb(26, 29, 36)));
        dropBorder.SetValue(Border.BorderBrushProperty, new SolidColorBrush(Color.FromArgb(48, 255, 255, 255)));
        dropBorder.SetValue(Border.BorderThicknessProperty, new Thickness(1));
        dropBorder.SetValue(Border.PaddingProperty, new Thickness(3));
        dropBorder.SetValue(FrameworkElement.MarginProperty, new Thickness(0, 3, 0, 0));
        dropBorder.SetBinding(FrameworkElement.MinWidthProperty, new Binding("ActualWidth") { RelativeSource = RelativeSource.TemplatedParent });
        dropBorder.SetValue(FrameworkElement.MaxHeightProperty, 260.0);

        var scroll = new FrameworkElementFactory(typeof(ScrollViewer));
        scroll.SetValue(ScrollViewer.VerticalScrollBarVisibilityProperty, ScrollBarVisibility.Auto);
        var itemsHost = new FrameworkElementFactory(typeof(StackPanel));
        itemsHost.SetValue(Panel.IsItemsHostProperty, true);
        scroll.AppendChild(itemsHost);
        dropBorder.AppendChild(scroll);
        popup.AppendChild(dropBorder);
        rootGrid.AppendChild(popup);

        template.VisualTree = rootGrid;
        style.Setters.Add(new Setter(Control.TemplateProperty, template));
        return style;
    }

    /// <summary>Builds a horizontal icon + text StackPanel for crisp toolbar/button content.</summary>
    public static StackPanel MakeIconLabel(string pathData, string label, Color iconColor, double iconSize = 13, bool filled = false)
    {
        var stack = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
        var icon = MakeVectorIcon(pathData, iconColor, iconSize, filled);
        icon.Margin = new Thickness(0, 0, 5, 0);
        stack.Children.Add(icon);
        stack.Children.Add(new TextBlock
        {
            Text = label,
            VerticalAlignment = VerticalAlignment.Center
        });
        return stack;
    }

    public static Viewbox MakeVectorIcon(string pathData, Color color, double size = 14, bool filled = false, double strokeThickness = 1.8)
    {
        var brush = new SolidColorBrush(color);
        var path = new System.Windows.Shapes.Path
        {
            Data = Geometry.Parse(pathData),
            Fill = filled ? brush : Brushes.Transparent,
            Stroke = filled ? null : brush,
            StrokeThickness = filled ? 0 : strokeThickness,
            StrokeStartLineCap = PenLineCap.Round,
            StrokeEndLineCap = PenLineCap.Round,
            StrokeLineJoin = PenLineJoin.Round,
            Width = 24,
            Height = 24
        };
        return new Viewbox
        {
            Width = size,
            Height = size,
            Stretch = Stretch.Uniform,
            Child = path
        };
    }

    public static class Icons
    {
        // All coordinates on a clean 24x24 viewbox
        public const string Camera = "M 4 8 L 4 5 A 1 1 0 0 1 5 4 L 8 4 M 16 4 L 19 4 A 1 1 0 0 1 20 5 L 20 8 M 20 16 L 20 19 A 1 1 0 0 1 19 20 L 16 20 M 8 20 L 5 20 A 1 1 0 0 1 4 19 L 4 16 M 12 9 A 3 3 0 1 0 12 15 A 3 3 0 1 0 12 9 Z";
        public const string RecordDot = "M 12 5 A 7 7 0 1 0 12 19 A 7 7 0 1 0 12 5 Z";
        public const string Scroll = "M 7 4 L 7 20 M 4 7 L 7 4 L 10 7 M 4 17 L 7 20 L 10 17 M 13 7 L 20 7 M 13 12 L 20 12 M 13 17 L 18 17";
        public const string Folder = "M 3 7 A 2 2 0 0 1 5 5 L 9.5 5 L 11.5 7.5 L 19 7.5 A 2 2 0 0 1 21 9.5 L 21 17.5 A 2 2 0 0 1 19 19.5 L 5 19.5 A 2 2 0 0 1 3 17.5 Z";
        public const string Copy = "M 9 9 L 19 9 A 1.5 1.5 0 0 1 20.5 10.5 L 20.5 19.5 A 1.5 1.5 0 0 1 19 21 L 9 21 A 1.5 1.5 0 0 1 7.5 19.5 L 7.5 10.5 A 1.5 1.5 0 0 1 9 9 Z M 5.5 15 L 4.5 15 A 1.5 1.5 0 0 1 3 13.5 L 3 4.5 A 1.5 1.5 0 0 1 4.5 3 L 13.5 3 A 1.5 1.5 0 0 1 15 4.5 L 15 6";
        public const string Check = "M 5 12.5 L 10 17.5 L 19 7";
        public const string Gear = "M 12 8.5 A 3.5 3.5 0 1 0 12 15.5 A 3.5 3.5 0 1 0 12 8.5 Z M 12 3 L 12 5.2 M 12 18.8 L 12 21 M 3 12 L 5.2 12 M 18.8 12 L 21 12 M 5.6 5.6 L 7.2 7.2 M 16.8 16.8 L 18.4 18.4 M 18.4 5.6 L 16.8 7.2 M 7.2 16.8 L 5.6 18.4";
        public const string Download = "M 12 4 L 12 15 M 7.5 11 L 12 15.5 L 16.5 11 M 5 19 L 19 19";
        public const string Trash = "M 5 7 L 19 7 M 9 7 L 9 4.5 L 15 4.5 L 15 7 M 7 7 L 8 19.5 L 16 19.5 L 17 7";
        public const string Undo = "M 8 7 L 4 11 L 8 15 M 4 11 L 14.5 11 A 4.5 4.5 0 0 1 14.5 20 L 11 20";
        public const string Redo = "M 16 7 L 20 11 L 16 15 M 20 11 L 9.5 11 A 4.5 4.5 0 0 0 9.5 20 L 13 20";
        public const string Close = "M 6 6 L 18 18 M 18 6 L 6 18";
        public const string Select = "M 5 4 L 10.5 19.5 L 13 13 L 19.5 10.5 Z";
        public const string Crop = "M 7 3 L 7 17 L 21 17 M 3 7 L 17 7 L 17 21";
        public const string Arrow = "M 6 18 L 18 6 M 10 6 L 18 6 L 18 14";
        public const string Rect = "M 4 6 A 1.5 1.5 0 0 1 5.5 4.5 L 18.5 4.5 A 1.5 1.5 0 0 1 20 6 L 20 18 A 1.5 1.5 0 0 1 18.5 19.5 L 5.5 19.5 A 1.5 1.5 0 0 1 4 18 Z";
        public const string Ellipse = "M 12 5 A 8 7 0 1 0 12 19 A 8 7 0 1 0 12 5 Z";
        public const string Pen = "M 4 20 L 8.5 19 L 19.5 8 L 16 4.5 L 5 15.5 Z";
        public const string Highlighter = "M 4 18 L 14 8 L 18 12 L 8 22 L 4 22 Z M 13 19 L 20 19";
        public const string Blur = "M 12 3.5 C 12 3.5 6 10.5 6 14.5 A 6 6 0 0 0 18 14.5 C 18 10.5 12 3.5 12 3.5 Z";
        public const string Pixel = "M 4 4 L 9 4 L 9 9 L 4 9 Z M 14 4 L 19 4 L 19 9 L 14 9 Z M 9 9 L 14 9 L 14 14 L 9 14 Z M 4 14 L 9 14 L 9 19 L 4 19 Z M 14 14 L 19 14 L 19 19 L 14 19 Z";
        public const string Film = "M 4 5 L 20 5 L 20 19 L 4 19 Z M 8 5 L 8 19 M 16 5 L 16 19 M 4 10 L 8 10 M 4 14 L 8 14 M 16 10 L 20 10 M 16 14 L 20 14";
        public const string Image = "M 4 5 L 20 5 L 20 19 L 4 19 Z M 4 16 L 9 11 L 13 15 L 16 12 L 20 16";
    }
}
