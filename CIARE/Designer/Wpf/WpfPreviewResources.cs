using System;
using System.IO;
using System.Linq;
using System.Windows.Media.Imaging;
using System.Xml;
using System.Xml.Linq;
using CIARE.Utils.Projects;

namespace CIARE.Designer.Wpf;

[System.Runtime.Versioning.SupportedOSPlatform("windows")]
internal sealed class WpfPreviewResources
{
    private readonly string _viewDirectory, _projectDirectory;
    private XElement _application;
    private DateTime _applicationStamp;

    internal WpfPreviewResources(string viewPath = null, string projectPath = null)
    {
        _viewDirectory = Path.GetDirectoryName(viewPath);
        _projectDirectory = Path.GetDirectoryName(projectPath) ?? _viewDirectory;
    }

    internal XElement Find(XElement owner, string reference)
    {
        string prefix = reference.StartsWith("{StaticResource ", StringComparison.Ordinal) ? "{StaticResource " : "{DynamicResource ";
        if (!reference.StartsWith(prefix, StringComparison.Ordinal) || !reference.EndsWith('}')) return null;
        string key = reference[prefix.Length..^1].Trim();
        foreach (var scope in owner.AncestorsAndSelf())
            if (FindInScope(scope, key) is { } local) return local;
        return FindInScope(ApplicationResources(), key);
    }

    private static XElement FindInScope(XElement scope, string key)
    {
        var resources = scope?.Element(WpfDocument.Presentation + (scope.Name.LocalName + ".Resources"));
        var dictionary = resources?.Elements(WpfDocument.Presentation + "ResourceDictionary")
            .FirstOrDefault(e => e.Attribute(WpfDocument.Xaml + "Key") == null);
        return (dictionary ?? resources)?.Elements().FirstOrDefault(e => (string)e.Attribute(WpfDocument.Xaml + "Key") == key);
    }

    private XElement ApplicationResources()
    {
        if (string.IsNullOrEmpty(_projectDirectory)) return null;
        string path = Path.Combine(_projectDirectory, "App.xaml");
        try
        {
            if (!File.Exists(path)) return null;
            var stamp = File.GetLastWriteTimeUtc(path);
            if (_applicationStamp != stamp)
            {
                using var reader = XmlReader.Create(path, new XmlReaderSettings { DtdProcessing = DtdProcessing.Prohibit,
                    XmlResolver = null, MaxCharactersInDocument = 2_000_000 });
                var root = XElement.Load(reader);
                _application = root.Name == WpfDocument.Presentation + "Application" ? root : null;
                _applicationStamp = stamp;
            }
            return _application;
        }
        catch (Exception e) when (e is IOException or XmlException or UnauthorizedAccessException) { return null; }
    }

    internal BitmapSource Image(string source)
    {
        if (string.IsNullOrWhiteSpace(source) || source.StartsWith('{') || string.IsNullOrEmpty(_viewDirectory)) return null;
        const string site = "pack://siteoforigin:,,,/", app = "pack://application:,,,/";
        string directory = _viewDirectory;
        if (source.StartsWith(site, StringComparison.OrdinalIgnoreCase) || source.StartsWith(app, StringComparison.OrdinalIgnoreCase))
        {
            directory = _projectDirectory;
            source = source[(source.StartsWith(site, StringComparison.OrdinalIgnoreCase) ? site.Length : app.Length)..];
        }
        else if (source.StartsWith('/') && !source.StartsWith("//", StringComparison.Ordinal))
        {
            source = source[1..]; directory = _projectDirectory;
        }
        try
        {
            source = Uri.UnescapeDataString(source);
            if (Path.IsPathRooted(source) || source.Contains(':') || source.Contains(";component/", StringComparison.OrdinalIgnoreCase)) return null;
            string path = Path.GetFullPath(source, directory);
            if (!ProjectContext.IsPathInsideFolder(path, _projectDirectory) || !File.Exists(path)) return null;
            if (Path.GetExtension(path).ToLowerInvariant() is not (".png" or ".jpg" or ".jpeg" or ".bmp" or ".gif" or ".ico" or ".tif" or ".tiff")) return null;
            using var stream = File.OpenRead(path);
            var bitmap = new BitmapImage();
            bitmap.BeginInit(); bitmap.CacheOption = BitmapCacheOption.OnLoad; bitmap.StreamSource = stream; bitmap.EndInit();
            bitmap.Freeze();
            return bitmap;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException or FormatException or NotSupportedException or InvalidOperationException or System.Runtime.InteropServices.COMException) { return null; }
    }
}
