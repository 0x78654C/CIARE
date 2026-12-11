using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Xml.Linq;
using System.Windows.Documents;
using MaterialDesignThemes.Wpf;

namespace CIARE.Designer.Wpf;

// Construct catalogued controls from CIARE's dependencies; never load project code or execute project XAML.
[System.Runtime.Versioning.SupportedOSPlatform("windows")]
internal sealed class WpfRenderer
{
    internal WpfPreviewResources Resources { get; set; } = new();
    internal readonly Dictionary<XElement, FrameworkElement> Views = new();
    internal readonly Dictionary<XElement, System.Drawing.Rectangle> Bounds = new();
    internal int Approximations { get; private set; }
    internal FrameworkElement Build(WpfDocument document, XElement selected = null, bool designMode = true)
    {
        Views.Clear(); Bounds.Clear(); Approximations = 0;
        var root = BuildElement(document.Root, true, designMode);
        foreach (var ancestor in selected?.AncestorsAndSelf() ?? Enumerable.Empty<XElement>())
            if (Views.TryGetValue(ancestor, out var item))
            {
                if (designMode) item.Visibility = Visibility.Visible;
                if (item is TabItem tab) tab.IsSelected = true;
                if (designMode && item is Expander expander && ancestor != selected) expander.IsExpanded = true;
            }
        root.Width = Math.Clamp(WpfDocument.Number(document.Root, "Width", 800), 100, 2000);
        root.Height = Math.Clamp(WpfDocument.Number(document.Root, "Height", 450), 100, 1500);
        if (designMode) root.Visibility = Visibility.Visible;
        if (root is Border border && border.Background == null) border.Background = Brushes.White;
        root.Measure(new Size(root.Width, root.Height)); root.Arrange(new Rect(0, 0, root.Width, root.Height)); root.UpdateLayout();
        if (designMode && selected != null) RevealInAnimatedPanel(root, selected);
        foreach (var pair in Views)
        {
            try
            {
                var rect = new Rect(pair.Value.RenderSize);
                if (pair.Value != root) rect = pair.Value.TransformToAncestor(root).TransformBounds(rect);
                Bounds[pair.Key] = new System.Drawing.Rectangle((int)Math.Round(rect.X), (int)Math.Round(rect.Y),
                    Math.Max(1, (int)Math.Round(rect.Width)), Math.Max(1, (int)Math.Round(rect.Height)));
            }
            catch (InvalidOperationException) { } // Unselected tab content is not part of the visual tree.
        }
        return root;
    }

    private void RevealInAnimatedPanel(FrameworkElement root, XElement selected)
    {
        if (!Views.TryGetValue(selected, out var view)) return;
        foreach (var ancestor in selected.Ancestors())
        {
            if (!Views.TryGetValue(ancestor, out var panel) || panel is not Panel || !double.IsFinite(panel.Width) ||
                !panel.IsAncestorOf(view) || WpfDocument.Name(ancestor) is not { Length: > 0 } name) continue;
            var bounds = view.TransformToAncestor(panel).TransformBounds(new Rect(view.RenderSize));
            if (bounds.Right <= panel.ActualWidth + 0.5) continue;
            // A collapsed slide-out panel may clip the selected child. Use the expanded width
            // declared in its storyboard for this design selection only.
            var widths = ancestor.AncestorsAndSelf().SelectMany(scope =>
                WpfDocument.PropertyElement(scope, "Resources")?.Elements(WpfDocument.Presentation + "Storyboard") ?? Enumerable.Empty<XElement>())
                .SelectMany(story => story.Elements(WpfDocument.Presentation + "DoubleAnimationUsingKeyFrames"))
                .Where(a => (string)a.Attribute("Storyboard.TargetName") == name &&
                    (string)a.Attribute("Storyboard.TargetProperty") is "Width" or "(FrameworkElement.Width)")
                .SelectMany(a => a.Elements()).Select(frame => WpfDocument.Number(frame, "Value", 0));
            double width = widths.Where(w => w >= bounds.Right && w <= 4000).DefaultIfEmpty(0).Min();
            if (width > panel.Width) { panel.Width = width; root.UpdateLayout(); }
        }
    }
    internal Vector ToLayoutUnits(XElement element, double dx, double dy)
    {
        var root = element.Document.Root;
        if (element != root && Bounds.ContainsKey(element) && Views[element].TransformToAncestor(Views[root]).Inverse is { } inverse)
            return inverse.Transform(new Point(dx, dy)) - inverse.Transform(new Point());
        return new Vector(dx, dy);
    }
    internal System.Drawing.Bitmap Render(WpfDocument document, XElement selected = null)
    {
        var root = Build(document, selected);
        var bitmap = new RenderTargetBitmap((int)Math.Ceiling(root.Width), (int)Math.Ceiling(root.Height), 96, 96, PixelFormats.Pbgra32);
        bitmap.Render(root);
        var encoder = new PngBitmapEncoder(); encoder.Frames.Add(BitmapFrame.Create(bitmap));
        using var stream = new MemoryStream(); encoder.Save(stream); stream.Position = 0;
        using var decoded = new System.Drawing.Bitmap(stream);
        return new System.Drawing.Bitmap(decoded);
    }
    private FrameworkElement BuildElement(XElement element, bool root, bool designMode)
    {
        var type = WpfCatalog.TypeFor(element);
        FrameworkElement view;
        if (root) view = new Border();
        else if (type == null)
        {
            Approximations++;
            view = new Border { BorderBrush = Brushes.SlateGray, BorderThickness = new Thickness(1), Background = Brushes.Gainsboro,
                Child = new TextBlock { Text = element.Name.LocalName, Foreground = Brushes.DimGray, Margin = new Thickness(8) } };
        }
        else view = (FrameworkElement)Activator.CreateInstance(type);
        Views[element] = view;
        if (view is Control styled && element.Attribute("Style") is { } style)
        {
            if (WpfPreviewStyle.Build(Resources.Find(element, style.Value), styled) is { } resolved) styled.Style = resolved;
            else Approximations++;
        }
        foreach (var spec in WpfCatalog.Properties(element))
        {
            if (element.Attribute(spec.Name) is not { } attribute) continue;
            string value = attribute.Value;
            if (value.StartsWith('{')) { Approximations++; continue; }
            // Tooltips/content must remain text, never executable XAML or a project object.
            try
            {
                var property = view.GetType().GetProperty(spec.Name);
                if (property?.CanWrite == true) property.SetValue(view, WpfCatalog.ConvertValue(property.PropertyType, value));
            }
            catch (Exception error) when (error is ArgumentException or FormatException or InvalidOperationException or NotSupportedException or System.Reflection.TargetInvocationException)
            { Approximations++; }
        }
        // Unknown controls still retain their dimensions and position in the preview.
        if (type == null)
        {
            view.Width = WpfDocument.Number(element, "Width", 160); view.Height = WpfDocument.Number(element, "Height", 80);
            if (element.Attribute("Margin") is { } margin && !margin.Value.StartsWith('{'))
                try { view.Margin = (Thickness)WpfCatalog.ConvertValue(typeof(Thickness), margin.Value); } catch { }
            view.HorizontalAlignment = HorizontalAlignment.Left; view.VerticalAlignment = VerticalAlignment.Top;
        }
        foreach (string property in new[] { "Canvas.Left", "Canvas.Top", "Canvas.Right", "Canvas.Bottom", "Grid.Row", "Grid.Column", "Grid.RowSpan", "Grid.ColumnSpan", "DockPanel.Dock" })
        {
            if (element.Attribute(property) is not { } attr || attr.Value.StartsWith('{')) continue;
            try
            {
                switch (property)
                {
                    case "Canvas.Left": Canvas.SetLeft(view, double.Parse(attr.Value, System.Globalization.CultureInfo.InvariantCulture)); break;
                    case "Canvas.Top": Canvas.SetTop(view, double.Parse(attr.Value, System.Globalization.CultureInfo.InvariantCulture)); break;
                    case "Canvas.Right": Canvas.SetRight(view, double.Parse(attr.Value, System.Globalization.CultureInfo.InvariantCulture)); break;
                    case "Canvas.Bottom": Canvas.SetBottom(view, double.Parse(attr.Value, System.Globalization.CultureInfo.InvariantCulture)); break;
                    case "Grid.Row": Grid.SetRow(view, int.Parse(attr.Value)); break;
                    case "Grid.Column": Grid.SetColumn(view, int.Parse(attr.Value)); break;
                    case "Grid.RowSpan": Grid.SetRowSpan(view, int.Parse(attr.Value)); break;
                    case "Grid.ColumnSpan": Grid.SetColumnSpan(view, int.Parse(attr.Value)); break;
                    case "DockPanel.Dock": DockPanel.SetDock(view, Enum.Parse<Dock>(attr.Value)); break;
                }
            }
            catch (Exception error) when (error is ArgumentException or FormatException or OverflowException) { Approximations++; }
        }
        // Hidden controls can be revealed from the outline without overlaying their visible siblings.
        if (designMode) view.IsEnabled = true;
        if (view is Grid grid)
        {
            foreach (var row in element.Element(WpfDocument.Presentation + "Grid.RowDefinitions")?.Elements() ?? Enumerable.Empty<XElement>())
                grid.RowDefinitions.Add(new RowDefinition { Height = GridLengthValue((string)row.Attribute("Height")) });
            foreach (var col in element.Element(WpfDocument.Presentation + "Grid.ColumnDefinitions")?.Elements() ?? Enumerable.Empty<XElement>())
                grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLengthValue((string)col.Attribute("Width")) });
        }
        if (view is RichTextBox richText)
        {
            var source = element.Element(WpfDocument.Presentation + "FlowDocument") ??
                WpfDocument.PropertyElement(element, "Document")?.Element(WpfDocument.Presentation + "FlowDocument");
            if (source != null)
            {
                richText.Document.Blocks.Clear();
                foreach (var paragraph in source.Descendants(WpfDocument.Presentation + "Paragraph"))
                {
                    var paragraphText = string.Concat(paragraph.DescendantNodes().Select(n => n switch
                    {
                        XElement run when run.Name == WpfDocument.Presentation + "Run" => (string)run.Attribute("Text"),
                        XElement line when line.Name == WpfDocument.Presentation + "LineBreak" => "\n",
                        XText literal when !string.IsNullOrWhiteSpace(literal.Value) => literal.Value,
                        _ => ""
                    }));
                    richText.Document.Blocks.Add(new Paragraph(new Run(paragraphText)));
                }
            }
        }
        else
        {
            // Preserve visible children even when their custom container has no native preview.
            StackPanel fallback = null;
            if (type == null && view is Border placeholder && WpfDocument.Children(element).Any())
            {
                fallback = new StackPanel();
                placeholder.Child = fallback;
            }
            foreach (var child in WpfDocument.Children(element))
            {
                var content = BuildElement(child, false, designMode);
                if (fallback != null) { fallback.Children.Add(content); continue; }
                switch (view)
                {
                    case PopupBox popup: popup.PopupContent = content; break;
                    case Panel panel: panel.Children.Add(content); break;
                    case ItemsControl items: items.Items.Add(content); break;
                    case Decorator decorator when decorator.Child == null: decorator.Child = content; break;
                    case ContentControl single: single.Content = content; break;
                    default: Approximations++; break;
                }
            }
        }
        if (view is TextBlock text && element.Attribute("Text") == null && !element.HasElements) text.Text = element.Value;
        if (view is ContentControl c && c.Content == null && !element.HasElements && !string.IsNullOrWhiteSpace(element.Value)) c.Content = element.Value;
        if (view is Image image && image.Source == null)
        {
            image.Source = Resources.Image((string)element.Attribute("Source"));
            if (image.Source == null)
            {
                var drawing = new GeometryDrawing(Brushes.WhiteSmoke, new Pen(Brushes.SlateGray, 1), new RectangleGeometry(new Rect(0, 0, 150, 100)));
                image.Source = new DrawingImage(drawing); if (element.Attribute("Source") != null) Approximations++;
            }
        }
        if (view is Control control) control.ApplyTemplate();
        return view;
    }
    private static GridLength GridLengthValue(string text)
    {
        try { return (GridLength)new GridLengthConverter().ConvertFromInvariantString(text ?? "*"); }
        catch { return new GridLength(1, GridUnitType.Star); }
    }
}
