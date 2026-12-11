using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Documents;
using System.Windows.Media;
using System.Xml.Linq;

namespace CIARE.Designer.Wpf;

// Interpret the visual parts of a style with known WPF types. Project markup extensions,
// event handlers and project-defined objects are never instantiated.
[System.Runtime.Versioning.SupportedOSPlatform("windows")]
internal static class WpfPreviewStyle
{
    private static readonly XNamespace Wpf = WpfDocument.Presentation;
    private static readonly Dictionary<string, DependencyProperty> Properties = new(StringComparer.Ordinal)
    {
        ["HorizontalAlignment"] = FrameworkElement.HorizontalAlignmentProperty, ["VerticalAlignment"] = FrameworkElement.VerticalAlignmentProperty,
        ["Margin"] = FrameworkElement.MarginProperty, ["HorizontalContentAlignment"] = Control.HorizontalContentAlignmentProperty,
        ["VerticalContentAlignment"] = Control.VerticalContentAlignmentProperty, ["Padding"] = Control.PaddingProperty,
        ["Background"] = Control.BackgroundProperty, ["Foreground"] = Control.ForegroundProperty, ["FontSize"] = Control.FontSizeProperty,
        ["FontWeight"] = Control.FontWeightProperty, ["TextElement.FontWeight"] = TextElement.FontWeightProperty,
        ["BorderBrush"] = Control.BorderBrushProperty, ["BorderThickness"] = Control.BorderThicknessProperty,
        ["CornerRadius"] = Border.CornerRadiusProperty, ["Opacity"] = UIElement.OpacityProperty
    };

    internal static Style Build(XElement source, Control control)
    {
        if (source?.Name != Wpf + "Style" || source.Attribute("BasedOn") != null || source.Descendants().Take(257).Count() > 256)
            return null;
        try
        {
            Type target = TargetType(source);
            if (target == null || !target.IsInstanceOfType(control)) return null;
            var style = new Style(target);
            foreach (var setter in source.Elements()) style.Setters.Add(ReadSetter(setter, target));
            style.Seal();
            return style;
        }
        catch (Exception e) when (e is ArgumentException or FormatException or InvalidOperationException or NotSupportedException or InvalidDataException or OverflowException)
        { return null; }
    }

    private static Type TargetType(XElement source)
    {
        string name = (string)source.Attribute("TargetType") ?? "";
        if (name.StartsWith("{x:Type ", StringComparison.Ordinal) && name.EndsWith('}')) name = name[8..^1].Trim();
        return WpfCatalog.Controls.FirstOrDefault(c => c.Kind == name)?.Type;
    }

    private static DependencyProperty Property(string name, Type owner)
    {
        if (name == "Background" && typeof(Panel).IsAssignableFrom(owner)) return Panel.BackgroundProperty;
        if (owner == typeof(Border))
        {
            if (name == "Background") return Border.BackgroundProperty;
            if (name == "BorderBrush") return Border.BorderBrushProperty;
            if (name == "BorderThickness") return Border.BorderThicknessProperty;
            if (name == "Padding") return Border.PaddingProperty;
        }
        return name != null && Properties.TryGetValue(name, out var property) ? property : throw new NotSupportedException();
    }

    private static Setter ReadSetter(XElement source, Type target, Dictionary<string, Type> names = null)
    {
        if (source.Name != Wpf + "Setter") throw new NotSupportedException();
        string property = (string)source.Attribute("Property"), name = (string)source.Attribute("TargetName");
        var value = source.Element(Wpf + "Setter.Value")?.Elements().Single();
        if (property == "Template" && name == null) return new Setter(Control.TemplateProperty, Template(value, target));
        if (name != null && (names == null || !names.TryGetValue(name, out target))) throw new NotSupportedException();
        var dp = Property(property, target);
        object parsed = value == null ? Literal(dp.PropertyType, (string)source.Attribute("Value")) : Brush(value);
        return name == null ? new Setter(dp, parsed) : new Setter(dp, parsed, name);
    }

    private static ControlTemplate Template(XElement source, Type target)
    {
        if (source?.Name != Wpf + "ControlTemplate" || source.Attribute("TargetType") != null && TargetType(source) != target)
            throw new NotSupportedException();
        var names = new Dictionary<string, Type>(StringComparer.Ordinal);
        var triggers = source.Element(Wpf + "ControlTemplate.Triggers");
        var visual = source.Elements().Single(e => e != triggers);
        var template = new ControlTemplate(target) { VisualTree = Visual(visual, names) };
        foreach (var item in triggers?.Elements() ?? Enumerable.Empty<XElement>())
        {
            if (item.Name != Wpf + "Trigger") throw new NotSupportedException();
            var dp = (string)item.Attribute("Property") switch
            {
                "IsEnabled" => UIElement.IsEnabledProperty, "IsMouseOver" => UIElement.IsMouseOverProperty,
                "IsPressed" when typeof(ButtonBase).IsAssignableFrom(target) => ButtonBase.IsPressedProperty,
                _ => throw new NotSupportedException()
            };
            var trigger = new Trigger { Property = dp, Value = Literal(typeof(bool), (string)item.Attribute("Value")) };
            foreach (var setter in item.Elements()) trigger.Setters.Add(ReadSetter(setter, target, names));
            template.Triggers.Add(trigger);
        }
        return template;
    }

    private static FrameworkElementFactory Visual(XElement source, Dictionary<string, Type> names)
    {
        if (source.Name.Namespace != Wpf) throw new NotSupportedException();
        Type type = source.Name.LocalName switch
        {
            "Grid" => typeof(Grid), "Border" => typeof(Border), "ContentPresenter" => typeof(ContentPresenter),
            _ => throw new NotSupportedException()
        };
        var factory = new FrameworkElementFactory(type);
        foreach (var a in source.Attributes().Where(a => !a.IsNamespaceDeclaration))
        {
            if (a.Name == WpfDocument.Xaml + "Name" || a.Name == "Name") { factory.Name = a.Value; names.Add(a.Value, type); continue; }
            if (a.Name.Namespace != XNamespace.None) throw new NotSupportedException();
            var dp = Property(a.Name.LocalName, type);
            factory.SetValue(dp, Literal(dp.PropertyType, a.Value));
        }
        foreach (var child in source.Elements())
        {
            if (child.Name == Wpf + (source.Name.LocalName + ".Background"))
                factory.SetValue(Property("Background", type), Brush(child.Elements().Single()));
            else factory.AppendChild(Visual(child, names));
        }
        return factory;
    }

    private static object Literal(Type type, string text)
    {
        if (string.IsNullOrEmpty(text) || text.StartsWith('{')) throw new NotSupportedException();
        if (type == typeof(Brush)) return new SolidColorBrush(ColorValue(text));
        return WpfCatalog.ConvertValue(type, text);
    }

    private static Color ColorValue(string text)
    {
        if (string.IsNullOrEmpty(text) || !(text.StartsWith('#') || text.All(char.IsLetter))) throw new NotSupportedException();
        return (Color)ColorConverter.ConvertFromString(text);
    }

    private static Brush Brush(XElement value)
    {
        if (value.Name == Wpf + "SolidColorBrush") return new SolidColorBrush(ColorValue((string)value.Attribute("Color")));
        if (value.Name != Wpf + "RadialGradientBrush") throw new NotSupportedException();
        var brush = new RadialGradientBrush();
        if (value.Attribute("GradientOrigin") is { } origin) brush.GradientOrigin = Point.Parse(origin.Value);
        foreach (var stop in value.Elements(Wpf + "GradientStop"))
            brush.GradientStops.Add(new GradientStop(ColorValue((string)stop.Attribute("Color")), (double?)stop.Attribute("Offset") ?? 0));
        if (value.Element(Wpf + "RadialGradientBrush.RelativeTransform") is { } relative)
        {
            var group = new TransformGroup();
            foreach (var t in relative.Element(Wpf + "TransformGroup")?.Elements() ?? throw new NotSupportedException())
            {
                if (t.Name == Wpf + "ScaleTransform") group.Children.Add(new ScaleTransform(
                    (double?)t.Attribute("ScaleX") ?? 1, (double?)t.Attribute("ScaleY") ?? 1,
                    (double?)t.Attribute("CenterX") ?? 0, (double?)t.Attribute("CenterY") ?? 0));
                else if (t.Name == Wpf + "TranslateTransform") group.Children.Add(new TranslateTransform(
                    (double?)t.Attribute("X") ?? 0, (double?)t.Attribute("Y") ?? 0));
                else throw new NotSupportedException();
            }
            brush.RelativeTransform = group;
        }
        return brush;
    }
}
