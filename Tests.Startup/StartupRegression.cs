using CIARE.GUI;
using CIARE.Utils;
using CIARE.Utils.NuGetManage;
using CIARE.Roslyn;
using ICSharpCode.TextEditor;
using ICSharpCode.TextEditor.Document;
using ICSharpCode.TextEditor.Gui.CompletionWindow;
using Microsoft.VisualBasic.ApplicationServices;
using Microsoft.Win32;
using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.Drawing;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Threading;
using System.Windows.Forms;
using System.Xml.Linq;
using Dom = ICSharpCode.SharpDevelop.Dom;

namespace CIARE;

[SupportedOSPlatform("windows")]
internal static class StartupRegression
{
    private const BindingFlags PrivateInstance = BindingFlags.Instance | BindingFlags.NonPublic;
    private static int _checks;

    [STAThread]
    private static int Main(string[] args)
    {
        var output = Console.Out;
        try
        {
            Assert(GlobalVariables.registryPath.StartsWith("SOFTWARE\\CIARE.StartupTests\\"), "Isolated registry");
            Assert(!string.IsNullOrEmpty(Environment.GetEnvironmentVariable("CIARE_STARTUP_TEST_DATA")), "Isolated data");
            Application.EnableVisualStyles();
            Application.SetCompatibleTextRenderingDefault(false);
            Application.SetUnhandledExceptionMode(UnhandledExceptionMode.ThrowException);
            Assert(System.Configuration.ConfigurationManager.AppSettings != null, "Runtime configuration loads");
            Run(args[0]);
            output.WriteLine($"PASS {args[0]}: {_checks} checks");
            return 0;
        }
        catch (Exception error)
        {
            Console.Error.WriteLine(error);
            return 1;
        }
        finally
        {
            Console.SetOut(output);
            if (GlobalVariables.registryPath.StartsWith("SOFTWARE\\CIARE.StartupTests\\"))
                Registry.CurrentUser.DeleteSubKeyTree(GlobalVariables.registryPath, false);
        }
    }

    private static void Run(string scenario)
    {
        if (scenario == "completion")
            VerifyLocalResolveResult();

        if (scenario == "dark")
            ThemeRegression.Run(Assert, AppContext.BaseDirectory);

        using var settings = Registry.CurrentUser.CreateSubKey(GlobalVariables.registryPath);
        settings.SetValue("highlight", scenario == "light" || scenario == "live-share-light" ? "C#-Light" : "C#-Dark");
        settings.SetValue("OCodeCompletion", (scenario == "completion" || scenario == "winforms-diagnostics" || scenario == "memory" || scenario.StartsWith("resources") || scenario.StartsWith("retention")).ToString());
        settings.SetValue("OStartUp", "False");
        settings.SetValue("windowSize", scenario == "corrupt" ? "broken|size|value" : "1000|700");
        if (scenario != "corrupt")
            settings.SetValue("windowSizeMax", (scenario == "maximized").ToString());
        settings.SetValue("OutWState", "False");
        settings.SetValue("fileExplorerVisible", (scenario != "light").ToString());
        settings.SetValue("fileExplorerWidth", "260");
        settings.SetValue("fileExplorerNuGetHeight", "180");
        if (scenario == "ollama")
        {
            settings.SetValue(GlobalVariables.aiType, "Ollama(Local)");
            settings.SetValue(GlobalVariables.ollamModel, "test-model");
        }
        var elapsed = Stopwatch.StartNew();
        using var form = new MainForm { ShowInTaskbar = false, Opacity = 0 };
        form.InitializeUpdateMenu();
        var updateMenu = form.helpToolStripMenuItem.DropDownItems["checkForUpdatesToolStripMenuItem"];
        typeof(MainForm).GetField("s_args", PrivateInstance).SetValue(form, string.Empty);

        var files = new List<string>();
        if (scenario == "restored")
        {
            for (int index = 0; index < 12; index++)
            {
                string path = Path.Combine(GlobalVariables.userProfileDirectory, $"sample{index}.txt");
                File.WriteAllText(path, $"Restored document {index}");
                files.Add(path);
            }
            File.WriteAllLines(GlobalVariables.tabsFilePathAll, files.Select((path, index) => $"{path}|{index + 1}"));
            settings.SetValue("lastTabPosition", files[3]);
            settings.SetValue("fileExplorerPath", GlobalVariables.userProfileDirectory);
            settings.SetValue("OStartUp", "True");
        }

        int visibleEvents = 0;
        form.VisibleChanged += (_, _) =>
        {
            if (!form.Visible) return;
            visibleEvents++;
            Assert(form.isLoaded, "Startup completed before first visibility");
            Assert(form.EditorTabControl.SelectedIndex > 0, "Editor selected before first visibility");
            Assert(GlobalVariables.darkColor == (scenario != "light" && scenario != "live-share-light"), "Theme ready before first visibility");
            Assert(updateMenu.BackColor == form.aboutToolStripMenuItem.BackColor
                && updateMenu.ForeColor == form.aboutToolStripMenuItem.ForeColor, "Update command matches Help colors before first visibility");
            Assert(!form.progressBar.Visible, "AI progress indicator is hidden at startup");
            Assert(GetField<TreeView>(form.ExplorerFeature, "_fileExplorerTree").BackColor ==
                (scenario == "light" || scenario == "live-share-light" ? SystemColors.Window : GlobalVariables.controlBgColor),
                "Explorer palette matches the initial theme");
            Assert(GetField<SplitContainer>(form.ExplorerFeature, "_editorExplorerSplitContainer").Panel2Collapsed == (scenario == "light"),
                "Explorer visibility ready before first visibility");
            if (scenario != "light")
            {
                Assert(GetField<SplitContainer>(form.ExplorerFeature, "_editorExplorerSplitContainer").Panel2.Width == 260,
                    "Explorer width ready before first visibility");
                Assert(GetField<SplitContainer>(form.ExplorerFeature, "_fileExplorerContentSplitContainer").Panel2.Height == 180,
                    "NuGet pane height ready before first visibility");
            }
        };
        form.Show();
        elapsed.Stop();
        Assert(visibleEvents == 1, "Main form shown once");
        Assert(form.isLoaded, "Main form loaded");
        if (scenario == "winforms-diagnostics")
        {
            CheckWinFormsBootstrapDiagnostics(form);
            return;
        }
        if (scenario == "wpf-designer") { WpfDesignerRegression.Run(form, Assert); return; }
        if (scenario == "form-designer")
        {
            FormDesignerRegression.Run(form, Assert);
            IntegratedFormDesignerRegression.Run(form, Assert);
            return;
        }
        if (scenario.StartsWith("live-share"))
        {
            LiveShareRegression.Run(form, Assert, scenario);
            return;
        }
        if (scenario == "project-build")
        {
            ProjectBuildRegression.Run(form, Assert);
            return;
        }
        if (scenario.StartsWith("retention"))
        {
            ResourceRegression.RunRetention(form, Assert, !scenario.StartsWith("retention-baseline"));
            return;
        }
        if (scenario.StartsWith("resources"))
        {
            ResourceRegression.Run(form, Assert, validateReuse: scenario != "resources-baseline");
            return;
        }
        if (scenario == "ollama")
            Assert(GlobalVariables.aiTypeVar == "Ollama(Local)" && GlobalVariables.modelOllamaVar == "test-model",
                "Ollama settings restored without requiring a local CLI");
        using (var snapshot = new Bitmap(form.Width, form.Height))
        {
            form.DrawToBitmap(snapshot, new Rectangle(Point.Empty, snapshot.Size));
            snapshot.Save(Path.Combine(AppContext.BaseDirectory, $"startup-{scenario}.png"));
        }
        Assert(!GetField<SplitContainer>(form, "splitContainer1").Panel2Collapsed, "Saved output visibility restored");
        var normalSize = new Size(Math.Min(1000, Screen.FromControl(form).WorkingArea.Width),
            Math.Min(700, Screen.FromControl(form).WorkingArea.Height));
        if (scenario == "maximized")
        {
            Assert(form.WindowState == FormWindowState.Maximized, "Maximized state restored");
            form.WindowState = FormWindowState.Normal;
            Assert(form.Size == normalSize, "Normal size retained while maximized");
        }
        else if (scenario == "corrupt")
        {
            Assert(form.Width > 0 && form.Height > 0, "Corrupt size recovers");
            Assert((string)settings.GetValue("windowSizeMax") == "False", "Missing maximized key initialized");
            Assert((string)settings.GetValue("windowSize") == "1225|786", "Invalid size repaired");
        }
        else
            Assert(form.Size == normalSize, "Saved size restored");

        Assert(MainForm.pcRegistry != null == (scenario == "completion" || scenario == "memory"), "Completion setting honored for first editor");
        if (files.Count > 0)
        {
            Assert(form.EditorTabControl.TabCount == files.Count + 1, "All saved tabs restored");
            Assert(form.EditorTabControl.SelectedTab.ToolTipText == files[3], "Saved active tab restored");
            foreach (var path in files)
            {
                var page = form.EditorTabControl.TabPages.Cast<TabPage>().Single(tab => tab.ToolTipText == path);
                Assert(page.Controls.OfType<TextEditorControl>().Single().Text == File.ReadAllText(path), "Restored document preserved");
            }
        }

        var firstPage = form.EditorTabControl.SelectedTab;
        var firstEditor = SelectedEditor.GetSelectedEditor();
        bool exposedAddPage = false;
        form.EditorTabControl.SelectedIndexChanged += (_, _) =>
            exposedAddPage |= form.EditorTabControl.SelectedIndex == 0;
        bool sawReadyEditor = false;
        form.EditorTabControl.ControlAdded += (_, args) =>
        {
            if (args.Control is not TabPage page) return;
            page.ControlAdded += (_, childArgs) =>
            {
                if (childArgs.Control is not TextEditorControl child) return;
                child.VisibleChanged += (_, _) =>
                {
                    if (!child.Visible) return;
                    Assert(child.BackColor == (GlobalVariables.darkColor ? GlobalVariables.controlBgColor : SystemColors.Window),
                        "A new editor has its final background before first visibility");
                    Assert(!page.UseVisualStyleBackColor && page.BackColor == child.BackColor,
                        "New page and editor backgrounds match before first visibility");
                    Assert(child.Font.Name == "Consolas" && child.Dock == DockStyle.Fill,
                        "A new editor has its font and layout before first visibility");
                    sawReadyEditor = true;
                };
            };
        };
        form.Size = new Size(950, 650);
        int paletteChanges = 0;
        form.outputRBT.BackColorChanged += (_, _) => paletteChanges++;
        TabControllerManage.AddNewTab(form.EditorTabControl);
        var addedPage = form.EditorTabControl.SelectedTab;
        Assert(form.Size == new Size(950, 650), "Adding a tab preserves current size");
        Assert(!GetField<SplitContainer>(form, "splitContainer1").Panel2Collapsed, "Adding a tab preserves output visibility");
        Assert(paletteChanges == 0, "Adding a tab does not repaint form palette");
        Assert(!exposedAddPage, "Opening a tab never displays the empty plus page");
        Assert(sawReadyEditor, "Observed the prepared editor on first display");
        form.EditorTabControl.SelectedTab = firstPage;
        form.EditorTabControl.TabPages.Remove(addedPage);
        addedPage.Dispose();
        TabControllerManage.AddNewTab(form.EditorTabControl);
        form.EditorTabControl.SelectedTab = firstPage;
        Assert(ReferenceEquals(SelectedEditor.GetSelectedEditor(), firstEditor), "Existing editor survives tab removal and insertion");
        Assert(ReferenceEquals(form.selectedEditor, firstEditor), "Save target follows active editor");
        Font originalFont = firstEditor.Font;
        var otherPage = form.EditorTabControl.TabPages.Cast<TabPage>().Last();
        var switching = Stopwatch.StartNew();
        for (int index = 0; index < 20; index++)
        {
            form.EditorTabControl.SelectedTab = otherPage;
            form.EditorTabControl.SelectedTab = firstPage;
        }
        Assert(ReferenceEquals(originalFont, firstEditor.Font), "Switching tabs preserves the existing font and render metrics");
        Assert(!exposedAddPage, "Switching tabs never selects an empty page");
        Console.Error.WriteLine($"Forty tab switches: {switching.ElapsedMilliseconds} ms");
        if (scenario == "dark")
        {
            int beforeAdd = form.EditorTabControl.TabCount;
            form.EditorTabControl.SelectedIndex = 0;
            Assert(form.EditorTabControl.SelectedTab == firstPage, "The plus header keeps the document visible");
            Rectangle plusBounds = form.EditorTabControl.GetTabRect(0);
            TabControllerManage.CloseTab(form.EditorTabControl, new MouseEventArgs(MouseButtons.Left, 1,
                plusBounds.Left + plusBounds.Width / 2, plusBounds.Top + plusBounds.Height / 2, 0));
            Assert(form.EditorTabControl.TabCount == beforeAdd + 1 && !exposedAddPage,
                "Clicking plus opens exactly one prepared editor without a blank page");
            var plusPage = form.EditorTabControl.SelectedTab;
            form.EditorTabControl.SelectedTab = firstPage;
            form.EditorTabControl.TabPages.Remove(plusPage);
            plusPage.Dispose();
        }
        foreach (TabPage page in form.EditorTabControl.TabPages)
        {
            if (form.EditorTabControl.TabPages.IndexOf(page) == 0) continue;
            Assert(page.Controls.OfType<TextEditorControl>().Count() == 1, "One editor per tab");
            var caret = page.Controls.OfType<TextEditorControl>().Single().ActiveTextAreaControl.Caret;
            var subscribers = (Delegate)caret.GetType().GetField("PositionChanged", PrivateInstance).GetValue(caret);
            Assert(subscribers.GetInvocationList().Count(handler => handler.Method.DeclaringType == typeof(LinesManage)) == 1,
                "One caret status subscription per editor");
        }

        string savedBeforeResize = (string)settings.GetValue("windowSize");
        for (int width = 951; width <= 970; width++)
        {
            form.Width = width;
            Assert(firstEditor.Bounds == firstPage.DisplayRectangle, "Editor fills tab during continuous resize");
            var areaControl = firstEditor.ActiveTextAreaControl;
            Assert(areaControl.TextArea.Right == areaControl.ClientSize.Width - areaControl.VScrollBar.Width,
                "Text surface and scrollbar stay aligned during resize");
        }
        Assert((string)settings.GetValue("windowSize") == savedBeforeResize, "Resize persistence is deferred");
        Pump(450);
        Assert((string)settings.GetValue("windowSize") == "970|650", "Final resize persisted");
        Assert(!GetField<bool>(form.ExplorerLayoutFeature, "_pendingFileExplorerLayoutApply"), "Explorer layout settles");
        Assert(GetField<System.Windows.Forms.Timer>(form.ExplorerLayoutFeature, "_fileExplorerLayoutApplyTimer")?.Enabled != true, "Explorer layout timer stops");
        Invoke(form.WindowStateFeature, "ToggleFullScreen");
        Pump(300);
        Assert(!form.linesPositionLbl.Visible && !form.linesCountLbl.Visible, "Fullscreen hides editor status");
        Assert((string)settings.GetValue("windowSize") == "970|650", "Fullscreen preserves normal saved size");
        Invoke(form.WindowStateFeature, "ToggleFullScreen");
        CheckMenuStatusLayout(form);

        if (scenario is "dark" or "light")
            CheckExplorerNuGetTheme(form, firstEditor);

        for (int index = 0; index < 3; index++)
        {
            form.SetHighLighter(firstEditor, "C#-Light");
            Assert(!GlobalVariables.darkColor && form.BackColor == SystemColors.Window, "Light theme applies");
            Assert(updateMenu.BackColor == SystemColors.Window && updateMenu.ForeColor == Color.Black,
                "Update command follows light theme changes");
            form.SetHighLighter(firstEditor, "C#-Dark");
            Assert(GlobalVariables.darkColor && form.BackColor == GlobalVariables.formBgColor, "Dark theme applies");
            Assert(updateMenu.BackColor == form.aboutToolStripMenuItem.BackColor
                && updateMenu.ForeColor == form.aboutToolStripMenuItem.ForeColor, "Update command follows dark theme changes");
        }
        object paintKey = typeof(ToolStripItem).GetFields(BindingFlags.Static | BindingFlags.NonPublic)
            .Single(field => field.Name.Contains("paint", StringComparison.OrdinalIgnoreCase)).GetValue(null);
        var eventListProperty = typeof(Component).GetProperty("Events", PrivateInstance);
        foreach (var separator in ListMenuStripItems.ListToolStripSeparator())
        {
            var events = (EventHandlerList)eventListProperty.GetValue(separator);
            Assert(events[paintKey].GetInvocationList().Length == 1, "Theme changes retain one separator paint handler");
        }
        Program.NewInstanceHandler(null, new StartupNextInstanceEventArgs(Array.AsReadOnly(new[] { "CIARE.exe" }), true));
        Assert(form.EditorTabControl.SelectedTab == firstPage, "Second launch without a file preserves active tab");

        CheckFileTabFirstDisplay(form);
        form.EditorTabControl.SelectedTab = firstPage;

        if (scenario == "dark")
            CheckEditorScrolling(firstEditor);
        if (scenario == "completion")
            CheckCompletionWhileTyping(form, firstEditor);
        if (scenario == "memory")
            MeasureAnalysisMemory(form, firstEditor);
        if (scenario == "dark")
            CheckCancelledUpdateClose(form);

        // Dispose without invoking file-saving prompts; only test fixture files have been opened.
        form.Dispose();
        Invoke(form.CompletionParsingFeature, "ParseStep");
        Assert(form.IsDisposed, "Completion tolerates a disposed form");
        Pump(100);
        Console.Error.WriteLine($"Startup to Show completed: {elapsed.ElapsedMilliseconds} ms ({scenario})");
    }

    private static void CheckWinFormsBootstrapDiagnostics(MainForm form)
    {
        string folder = Path.Combine(GlobalVariables.userProfileDirectory, "Bootstrap");
        Directory.CreateDirectory(folder);
        string project = Path.Combine(folder, "Desktop.csproj");
        string file = Path.Combine(folder, "Program.cs");
        const string startup = "namespace Editor.Sample { class Program { static void Main() { ApplicationConfiguration.Initialize(); } } }";
        const string properties = "<Project Sdk=\"Microsoft.NET.Sdk\"><PropertyGroup><UseWindowsForms>true</UseWindowsForms>" +
            "<OutputType>WinExe</OutputType><TargetFramework>net8.0-windows</TargetFramework></PropertyGroup></Project>";
        File.WriteAllText(project, properties);
        File.WriteAllText(file, startup);
        form.ExplorerTreeFeature.LoadFileExplorerFolder(folder);
        FileManage.OpenFileFromArgs("cli|" + file, form.EditorTabControl);
        var editor = SelectedEditor.GetSelectedEditor();

        bool Suggests(string code, string typed, char trigger, string expected)
        {
            int offset = code.IndexOf(typed, StringComparison.Ordinal) + typed.Length;
            editor.Text = code;
            var area = editor.ActiveTextAreaControl.TextArea;
            area.Caret.Position = editor.Document.OffsetToPosition(offset);
            var provider = new CodeCompletionProvider(form, trigger == '.' ? null : typed);
            return provider.GenerateCompletionData(file, area, trigger).Any(item => item.Text == expected);
        }

        string[] Errors(string code) => RealTimeChecker.GetDiagnostics(code, CancellationToken.None, folder, file, true)
            .Where(d => d.Severity == Microsoft.CodeAnalysis.DiagnosticSeverity.Error).Select(d => d.Id).ToArray();

        Assert(Errors(startup).Length == 0, "WinForms bootstrap resolves before any build");
        const string roslynSource = "class Sample { System.Type T => typeof(Microsoft.CodeAnalysis.VisualBasic.VisualBasicCompilation); }";
        string visualBasic = typeof(Microsoft.CodeAnalysis.VisualBasic.VisualBasicCompilation).Assembly.Location;
        bool OffersVisualBasic() => Utils.Completion.CompletionReferences.BuildCompletionReferences(project)
            .Any(reference => string.Equals(reference.Display, visualBasic, StringComparison.OrdinalIgnoreCase));
        Assert(Errors(roslynSource).Contains("CS0234") && !OffersVisualBasic(),
            "Project diagnostics and completion exclude CIARE's private Roslyn assemblies");
        var declared = XDocument.Parse(properties);
        var roslynPaths = new[] { typeof(Microsoft.CodeAnalysis.Compilation).Assembly.Location, visualBasic };
        declared.Root.Add(new XElement("ItemGroup", roslynPaths.Select(path =>
            new XElement("Reference", new XAttribute("Include", path)))));
        declared.Save(project);
        Assert(Errors(roslynSource).Length == 0 && OffersVisualBasic(),
            "Project diagnostics and completion honor explicit Roslyn references");
        File.WriteAllText(project, properties);
        string prefix = startup.Replace("ApplicationConfiguration.Initialize()", "ApplicationCon");
        string receiver = startup.Replace(".Initialize()", "");
        Assert(Suggests(prefix, "ApplicationCon", 'n', "ApplicationConfiguration"), "Typing the first call suggests the generated type");
        Assert(Suggests(receiver, "ApplicationConfiguration", '.', "Initialize"), "Typing the dot suggests Initialize before the call exists");
        Assert(Suggests("namespace Changed; class Program { static void Main() { ApplicationConfiguration; } }",
            "ApplicationConfiguration", '.', "Initialize"), "Completion follows an unsaved file-scoped namespace");
        string edited = "namespace Unsaved; class Program { static void Main() { ApplicationConfiguration.Initialize(); ApplicationConfiguration.Typo(); } }";
        Assert(Errors(edited).SequenceEqual(new[] { "CS0117" }), "The editor buffer resolves Initialize and still flags an unknown member");
        File.WriteAllText(project, properties.Replace("WinExe", "Library"));
        Assert(Errors(startup).Contains("CS0103"), "WinForms libraries do not receive the executable bootstrap");
        Assert(!Suggests(prefix, "ApplicationCon", 'n', "ApplicationConfiguration"), "A library does not offer the generated type");
        File.WriteAllText(project, properties.Replace("true", "false"));
        Assert(Errors(startup).Contains("CS0103"), "Non-WinForms executables still report the unknown name");
    }

    private static void CheckExplorerNuGetTheme(MainForm form, TextEditorControl editor)
    {
        var list = form.ExplorerFeature._fileExplorerNuGetList;
        var originalItems = list.Items.Cast<ListViewItem>().ToArray();
        var packages = new List<ProjectNuGetPackageReference>
        {
            new() { Name = "Used.Package", Version = "1.0", UnusedCheckCompleted = true },
            new() { Name = "Unused.Package", Version = "2.0", UnusedCheckCompleted = true, IsUnused = true },
            new() { Name = "Pending.Package", Version = "3.0" }
        };
        var applyMetadata = form.NuGetMetadataFeature.GetType().GetMethod("ApplyExplorerNuGetPackageMetadata", PrivateInstance);
        void CompleteMetadata() => applyMetadata.Invoke(form.NuGetMetadataFeature, new object[]
        {
            form.ProjectContextFeature.GetActivePackageProjectPath(), packages,
            form.NuGetFeature._fileExplorerNuGetListRefreshVersion
        });

        try
        {
            list.Items.Clear();
            foreach (var package in packages)
            {
                list.Items.Add(new ListViewItem(new[] { package.Name, package.Version, "Checking...", "Checking..." })
                {
                    Tag = package
                });
            }
            form.NuGetFeature.GetType().GetMethod("AddFileExplorerNuGetPlaceholder", PrivateInstance)
                .Invoke(form.NuGetFeature, new object[] { "No project selected" });
            var rows = list.Items.Cast<ListViewItem>().ToArray();
            rows[0].Selected = true;
            CompleteMetadata();
            Assert(rows[0].SubItems[3].Text == "Used" && rows[1].SubItems[3].Text == "Unused",
                "Package usage metadata populates the explorer rows");
            var names = new[] { "C#-Light", "C#-Dark", "C#-DarkVS" }
                .Concat(ThemeManager.ExternalThemeNames).Concat(new[] { "C#-Light", "C#-Dark" });
            foreach (string name in names)
            {
                form.SetHighLighter(editor, name);
                void CheckColors()
                {
                    Assert(rows[0].ForeColor == list.ForeColor && rows[2].ForeColor == list.ForeColor,
                        name + " used and pending packages follow the explorer text color");
                    Assert(rows[1].ForeColor == (GlobalVariables.darkColor ? Color.FromArgb(245, 174, 96) : Color.DarkOrange),
                        name + " unused packages follow the warning color");
                    Assert(rows[3].ForeColor == (GlobalVariables.darkColor ? Color.FromArgb(150, 170, 165) : SystemColors.GrayText),
                        name + " empty package list follows the placeholder color");
                }
                CheckColors();
                // Usage results arriving after the switch must also use the current palette.
                CompleteMetadata();
                CheckColors();
                Assert(list.Items.Cast<ListViewItem>().SequenceEqual(rows) && rows[0].Selected,
                    name + " theme changes preserve package rows and selection");
            }

            packages[1].IsUnused = false;
            CompleteMetadata();
            Assert(rows[1].ForeColor == list.ForeColor && rows[1].SubItems[3].Text == "Used",
                "A package becoming used clears its warning color");
        }
        finally
        {
            list.Items.Clear();
            list.Items.AddRange(originalItems);
            form.ExplorerFeature.ApplyFileExplorerTheme();
        }
    }

    private static void VerifyLocalResolveResult()
    {
        var project = new Dom.DefaultProjectContent();
        var owner = new Dom.DefaultClass(new Dom.DefaultCompilationUnit(project), "Example");
        var method = new Dom.DefaultMethod(owner, "Run");
        var local = new Dom.DefaultField.LocalVariableField(owner.DefaultReturnType, "item", Dom.DomRegion.Empty, owner);
        var result = new Dom.LocalResolveResult(method, local);
        Assert(ReferenceEquals(result.Field, local), "Local resolution returns its stored field under C# 14");
        Assert(ReferenceEquals(((Dom.LocalResolveResult)result.Clone()).Field, local), "Cloning preserves the resolved local field");
    }

    private static T GetField<T>(object owner, string name) =>
        (T)owner.GetType().GetField(name, PrivateInstance).GetValue(owner);

    private static void CheckMenuStatusLayout(MainForm form)
    {
        Size originalSize = form.Size;
        var labels = new[] { form.linesPositionLbl, form.linesCountLbl, form.typeCheckLbl, form.warningsCheckLbl };
        var originalTexts = labels.Select(label => label.Text).ToArray();
        Font originalFont = form.linesPositionLbl.Font;
        using var largerFont = new Font(originalFont.FontFamily, originalFont.Size + 4);
        try
        {
            form.linesPositionLbl.Text = "[Line 100000, Col 100000]";
            form.linesCountLbl.Text = "Lines: 100000";
            form.typeCheckLbl.Text = "Errors: 100000";
            form.warningsCheckLbl.Text = "Warnings: 100000";
            foreach (Font font in new[] { originalFont, largerFont })
            {
                form.linesPositionLbl.Font = font;
                foreach (int width in new[] { 1500, 1000, 680, 520, 1000, 1500 })
                {
                    form.Width = width;
                    Rectangle OnForm(Control control) => form.RectangleToClient(control.Parent.RectangleToScreen(control.Bounds));
                    var blockers = form.menuStrip1.Items.Cast<ToolStripItem>().Where(item => item.Available)
                        .Select(item => form.RectangleToClient(form.menuStrip1.RectangleToScreen(item.Bounds)))
                        .Append(OnForm(form.runCodePb)).ToArray();
                    for (int index = 0; index < labels.Length; index++)
                    {
                        Rectangle bounds = OnForm(labels[index]);
                        Assert(labels[index].Visible && form.ClientRectangle.Contains(bounds), "Status stays visible inside the resized window");
                        Assert(blockers.All(blocker => !blocker.IntersectsWith(bounds)), "Status does not cover menu commands or Run");
                        Assert(!OnForm(form.splitContainer1).IntersectsWith(bounds),
                            $"Wrapped status does not cover the editor: width={width}, font={font.Size}, status={bounds}, editor={OnForm(form.splitContainer1)}");
                        for (int other = index + 1; other < labels.Length; other++)
                            Assert(!bounds.IntersectsWith(OnForm(labels[other])), "Status labels do not overlap each other");
                    }
                    if (font == originalFont && (width == 680 || width == 1500))
                    {
                        using var snapshot = new Bitmap(form.Width, form.Height);
                        form.DrawToBitmap(snapshot, new Rectangle(Point.Empty, snapshot.Size));
                        snapshot.Save(Path.Combine(AppContext.BaseDirectory, $"status-{GlobalVariables.darkColor}-{width}.png"));
                    }
                }
            }
        }
        finally
        {
            form.linesPositionLbl.Font = originalFont;
            for (int index = 0; index < labels.Length; index++) labels[index].Text = originalTexts[index];
            form.Size = originalSize;
        }
    }

    private static void CheckFileTabFirstDisplay(MainForm form)
    {
        foreach (bool cli in new[] { true, false })
        {
            string path = Path.Combine(GlobalVariables.userProfileDirectory, cli ? "first-display-cli.txt" : "first-display-file.txt");
            const string content = "File content must be present on the first visible frame.\r\nSecond line.";
            File.WriteAllText(path, content);
            bool sawEditor = false;
            bool readyOnFirstDisplay = false;
            ControlEventHandler added = (_, args) =>
            {
                if (args.Control is not TabPage page) return;
                page.ControlAdded += (_, childArgs) =>
                {
                    if (childArgs.Control is not TextEditorControl editor) return;
                    editor.VisibleChanged += (_, _) =>
                    {
                        if (!editor.Visible || sawEditor) return;
                        sawEditor = true;
                        readyOnFirstDisplay = editor.Text == content && page.Text.Trim() == Path.GetFileName(path)
                            && editor.Bounds == page.DisplayRectangle;
                    };
                };
            };
            form.EditorTabControl.ControlAdded += added;
            try
            {
                FileManage.OpenFileFromArgs(cli ? "cli|" + path : path, form.EditorTabControl);
                Assert(sawEditor && readyOnFirstDisplay, "File text, caption and layout are ready before its first display: " + cli);
                Assert(form.EditorTabControl.SelectedTab.ToolTipText == path, "Opened file retains its path");
                Assert(((EditorTabPage)form.EditorTabControl.SelectedTab).InitialText == null, "Initial file text is released after editor preparation");
            }
            finally { form.EditorTabControl.ControlAdded -= added; }
        }
    }

    private static void CheckCancelledUpdateClose(MainForm form)
    {
        var pages = form.EditorTabControl.TabPages.Cast<TabPage>().Skip(1).Take(2).ToArray();
        Assert(pages.Length == 2, "Two documents available for update close test");
        foreach (var page in pages)
        {
            page.Text = "*unsaved-update.cs";
            page.Controls.OfType<TextEditorControl>().Single().Text = "// keep my changes";
        }
        int prompts = 0;
        bool cancelSaveAs = false;
        uint thread = GetCurrentThreadId();
        using var answer = new System.Windows.Forms.Timer { Interval = 50 };
        answer.Tick += (_, _) => EnumThreadWindows(thread, (handle, _) =>
        {
            var className = new System.Text.StringBuilder(128);
            GetClassName(handle, className, className.Capacity);
            if (className.ToString() == "#32770")
            {
                prompts++;
                // Cancel the first document; a buggy loop would continue and discard the second.
                int command = cancelSaveAs ? (prompts == 1 ? 6 : 2) : (prompts == 1 ? 2 : 7);
                SendDialogCommand(handle, 0x0111, new IntPtr(command), IntPtr.Zero);
            }
            return true;
        }, IntPtr.Zero);
        answer.Start();
        form.Close();
        answer.Stop();
        Assert(prompts == 1, "Cancel stops the close sequence before later unsaved documents");
        Assert(!form.IsDisposed && form.Visible, "Cancelling an update close keeps CIARE open");
        Assert(pages.All(page => page.Controls.OfType<TextEditorControl>().Single().Text == "// keep my changes"),
            "Cancelling an update close preserves all unsaved text");
        cancelSaveAs = true;
        prompts = 0;
        pages[0].Text = "New Page 99";
        form.EditorTabControl.SelectedTab = pages[0];
        GlobalVariables.openedFilePath = string.Empty;
        GlobalVariables.savedFile = true; // A previous save must not make a cancelled save look successful.
        answer.Start();
        form.Close();
        answer.Stop();
        Assert(prompts == 2, "Save followed by Cancel in Save As stops the close sequence");
        Assert(!form.IsDisposed && !GlobalVariables.savedFile, "A cancelled Save As keeps CIARE open");
    }

    private delegate bool ThreadWindowCallback(IntPtr handle, IntPtr parameter);
    [DllImport("kernel32.dll")]
    private static extern uint GetCurrentThreadId();
    [DllImport("user32.dll")]
    private static extern bool EnumThreadWindows(uint thread, ThreadWindowCallback callback, IntPtr parameter);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern int GetClassName(IntPtr handle, System.Text.StringBuilder name, int length);
    [DllImport("user32.dll", EntryPoint = "SendMessageW")]
    private static extern IntPtr SendDialogCommand(IntPtr handle, uint message, IntPtr wParam, IntPtr lParam);

    private static void MeasureAnalysisMemory(MainForm form, TextEditorControl editor)
    {
        // Full collections are confined to this measurement harness to distinguish
        // retained analysis data from allocations waiting for a normal collection.
        void Report(string phase)
        {
            GC.Collect();
            GC.WaitForPendingFinalizers();
            GC.Collect();
            using var process = Process.GetCurrentProcess();
            Console.Error.WriteLine($"MEMORY {phase}: managed={GC.GetTotalMemory(false) / 1048576d:F1} MiB; private={process.PrivateMemorySize64 / 1048576d:F1} MiB; assemblies={AppDomain.CurrentDomain.GetAssemblies().Length}");
        }

        Pump(4000);
        Report("loaded");
        CheckCompletionWhileTyping(form, editor);
        foreach (var popup in form.OwnedForms.OfType<CodeCompletionWindow>().ToArray()) popup.Close();
        Report("completion");

        var rows = new ListView();
        using var status = new Label();
        using var warnings = new Label();
        using (rows)
        {
            string code = "using System; class Example {\n" + string.Join("\n", Enumerable.Range(0, 600)
                .Select(index => $"void M{index}() {{ int unused; Missing{index}(); }}")) + "\n}";
            editor.Text = code;
            Pump(250); // Let the form's text-change debounce run before scheduling our check.
            for (int iteration = 0; iteration < 3; iteration++)
            {
                rows.Items.Clear();
                var elapsed = Stopwatch.StartNew();
                RealTimeChecker.ScheduleCheck(code, editor, status, rows, null, warnings);
                while (rows.Items.Count == 0 && elapsed.ElapsedMilliseconds < 15000) Pump(10);
                Assert(rows.Items.Count >= 600, $"Diagnostics complete for the memory workload: rows={rows.Items.Count}, status={status.Text}");
                Console.Error.WriteLine($"Diagnostics run {iteration}: {elapsed.ElapsedMilliseconds} ms; rows={rows.Items.Count}");
            }
            Report("diagnostics");
            Assert(rows.Items.Cast<ListViewItem>().All(item => item.Tag is not Microsoft.CodeAnalysis.Diagnostic),
                "Diagnostic rows do not retain compiler objects");
            Assert(typeof(RealTimeChecker).GetField("_pendingCheck", BindingFlags.Static | BindingFlags.NonPublic).GetValue(null) == null,
                "Completed diagnostics release the queued source snapshot");
            Assert(typeof(RealTimeChecker).GetField("_cts", BindingFlags.Static | BindingFlags.NonPublic).GetValue(null) == null,
                "Completed diagnostics release the cancellation source");
            var snapshot = GetField<object>(form.CompletionProjectFeature, "_roslynCompletionProjectSnapshot");
            var compilation = (Microsoft.CodeAnalysis.CSharp.CSharpCompilation)snapshot.GetType()
                .GetField("compilation", PrivateInstance).GetValue(snapshot);
            var platformRefs = (IEnumerable<Microsoft.CodeAnalysis.MetadataReference>)typeof(RealTimeChecker)
                .GetField("_platformRefs", BindingFlags.Static | BindingFlags.NonPublic).GetValue(null);
            var byPath = platformRefs.ToDictionary(reference => reference.Display, StringComparer.OrdinalIgnoreCase);
            Assert(compilation.References.Where(reference => byPath.ContainsKey(reference.Display))
                .All(reference => ReferenceEquals(reference, byPath[reference.Display])),
                "Completion and diagnostics share the same metadata images");

            int previousRows = rows.Items.Count;
            string previousStatus = status.Text;
            RealTimeChecker.ScheduleCheck(code, editor, status, rows, null, warnings);
            editor.Document.Insert(editor.Document.TextLength, "\n");
            Assert(typeof(RealTimeChecker).GetField("_pendingCheck", BindingFlags.Static | BindingFlags.NonPublic).GetValue(null) == null,
                "Typing immediately discards queued diagnostics before the editor refresh debounce");
            Assert(rows.Items.Count == previousRows && status.Text == previousStatus,
                "Cancelling stale analysis preserves displayed diagnostics until the replacement is ready");
            Pump(250);
            RealTimeChecker.Cancel();

            var gate = (SemaphoreSlim)typeof(RealTimeChecker).GetField("CheckGate", BindingFlags.Static | BindingFlags.NonPublic).GetValue(null);
            Assert(gate.Wait(1000), "Diagnostics worker is idle after applying results");
            try
            {
                RealTimeChecker.ScheduleCheck(code, editor, status, rows, null, warnings);
                Pump(900);
                status.Text = "pending";
                RealTimeChecker.ScheduleCheck(string.Empty, editor, status, rows, null, warnings);
                Pump(900);
            }
            finally { gate.Release(); }
            var clearWait = Stopwatch.StartNew();
            while (status.Text == "pending" && clearWait.ElapsedMilliseconds < 3000) Pump(10);
            Assert(status.Text.Length == 0 && warnings.Text.Length == 0 && rows.Items.Count == 0,
                "The latest empty document supersedes old diagnostics and clears their UI");
        }
        RealTimeChecker.Cancel();
        Invoke(form.CompletionParsingFeature, "ParseStep");
        object parsedUnit = GetField<object>(form.CompletionParsingFeature, "lastCompilationUnit");
        Invoke(form.CompletionParsingFeature, "ParseStep");
        Assert(ReferenceEquals(parsedUnit, GetField<object>(form.CompletionParsingFeature, "lastCompilationUnit")),
            "Idle standalone editors reuse the previous completion parse");
        Report("released");
    }

    [DllImport("user32.dll")]
    private static extern uint GetGuiResources(IntPtr process, uint flags);

    private static void CheckEditorScrolling(TextEditorControl editor)
    {
        editor.Text = string.Join(Environment.NewLine,
            Enumerable.Range(0, 1000).Select(index => $"\tConsole.WriteLine(\"Line {index}\");"));
        var area = editor.ActiveTextAreaControl;
        area.Caret.Position = new TextLocation(10, 0);
        area.TextArea.Refresh();
        var view = area.TextArea.TextView;
        int expectedX = view.GetDrawingXPos(0, 10);
        using var process = Process.GetCurrentProcess();
        uint resourcesBefore = GetGuiResources(process.Handle, 0);
        var elapsed = Stopwatch.StartNew();
        for (int index = 0; index < 1000; index++)
            Assert(view.GetDrawingXPos(0, 10) == expectedX, "Repeated position measurement stays stable");
        uint resourcesAfter = GetGuiResources(process.Handle, 0);
        Assert(resourcesAfter <= resourcesBefore + 8, "Position measurement releases GDI resources immediately");
        for (int index = 1; index <= 100; index++)
        {
            area.VScrollBar.Value = index * view.FontHeight;
            area.TextArea.Update();
            Assert(view.FirstVisibleLine == index, "Scroll viewport follows the scrollbar");
        }
        area.HScrollBar.Value = 3;
        Assert(view.GetDrawingXPos(0, 10) == expectedX - 3 * view.WideSpaceWidth,
            "Horizontal scrolling keeps text coordinates aligned");
        editor.EnableFolding = true;
        editor.Document.FoldingManager.UpdateFoldings(new List<FoldMarker>
        {
            new FoldMarker(editor.Document, 10, 0, 20, 0, FoldType.Unspecified, "...", true)
        });
        area.VScrollBar.Value = 11 * view.FontHeight + 2;
        area.TextArea.Refresh();
        Assert(view.FirstVisibleLine == 21 && view.VisibleLineDrawingRemainder == 2,
            "Scrolling past a collapsed block preserves logical lines and pixel offset");
        Console.Error.WriteLine($"Scroll/measurement regression: {elapsed.ElapsedMilliseconds} ms; GDI {resourcesBefore} -> {resourcesAfter}");
    }

    private static void CheckCompletionWhileTyping(MainForm form, TextEditorControl editor)
    {
        var gate = (SemaphoreSlim)typeof(CodeCompletionKeyHandler)
            .GetField("CompletionGenerationLock", BindingFlags.Static | BindingFlags.NonPublic).GetValue(null);
        var area = editor.ActiveTextAreaControl.TextArea;

        void Prepare(string code)
        {
            foreach (var popup in form.OwnedForms.OfType<CodeCompletionWindow>().ToArray())
                popup.Close();
            editor.Text = code;
            area.Caret.Position = editor.Document.OffsetToPosition(editor.Document.TextLength);
            form.Activate();
            area.Focus();
            Assert(area.Focused, "Completion editor has focus");
        }

        void CheckPopup(string expected, string expectedCode)
        {
            var elapsed = Stopwatch.StartNew();
            CodeCompletionWindow popup;
            while ((popup = form.OwnedForms.OfType<CodeCompletionWindow>().FirstOrDefault()) == null &&
                elapsed.ElapsedMilliseconds < 15000)
                Pump(10);
            Assert(popup != null, $"Suggestions appear while the prefix continues to grow; focused={area.Focused}, code={editor.Text}, caret={area.Caret.Offset}");
            var list = popup.Controls.OfType<CodeCompletionListView>().Single();
            if (list.SelectedCompletionData?.Text != expected)
            {
                var items = (ICompletionData[])typeof(CodeCompletionListView).GetField("completionData", PrivateInstance).GetValue(list);
                Console.Error.WriteLine("Completion items: " + string.Join(", ", items.Take(40).Select(item => item.Text)));
            }
            Assert(list.SelectedCompletionData?.Text == expected,
                $"Suggestions select the latest typed prefix: expected {expected}, got {list.SelectedCompletionData?.Text ?? "<none>"}; code={editor.Text}; caret={area.Caret.Offset}");
            popup.ProcessKeyEvent('\t');
            Assert(editor.Text == expectedCode, "Completion replaces the entire current prefix once");
            Console.Error.WriteLine($"Completion {expected}: {elapsed.ElapsedMilliseconds} ms after releasing worker");
        }

        Prepare("System.Console");
        Assert(gate.Wait(1000), "Completion worker can be delayed for member typing test");
        try
        {
            area.SimulateKeyPress('.');
            foreach (char ch in "WriteL") area.SimulateKeyPress(ch);
            Pump(30);
        }
        finally { gate.Release(); }
        CheckPopup("WriteLine", "System.Console.WriteLine");

        Prepare("using System;\n\n");
        Assert(gate.Wait(1000), "Completion worker can be delayed for automatic typing test");
        try
        {
            area.SimulateKeyPress('C');
            Pump(30);
            foreach (char ch in "onso") area.SimulateKeyPress(ch);
            Pump(30);
        }
        finally { gate.Release(); }
        CheckPopup("Console", "using System;\n\nConsole");

        Prepare("System.Console");
        Assert(gate.Wait(1000), "Completion worker can be delayed for cancellation test");
        try
        {
            area.SimulateKeyPress('.');
            editor.Document.Insert(0, "// changed context ");
            Pump(30);
        }
        finally { gate.Release(); }
        Pump(200);
        Assert(!form.OwnedForms.OfType<CodeCompletionWindow>().Any(), "Stale suggestions are discarded after surrounding edits");

        Prepare("System.Console");
        Assert(gate.Wait(1000), "Completion worker can be delayed for Escape test");
        try
        {
            area.SimulateKeyPress('.');
            area.ExecuteDialogKey(Keys.Escape);
        }
        finally { gate.Release(); }
        Pump(200);
        Assert(!form.OwnedForms.OfType<CodeCompletionWindow>().Any(), "Escape dismisses pending suggestions");

        Prepare("System.Console.");
        var disposablePopup = CodeCompletionWindow.ShowCompletionWindow(form, editor,
            new CodeCompletionProvider(form),
            new ICompletionData[] { new DefaultCompletionData("WriteLine", "Writes a line.", 1) },
            area.Caret.Offset, area.Caret.Offset, true, true);
        disposablePopup.Dispose();
        area.Caret.Column--;
        editor.Width++;
        Assert(!form.OwnedForms.OfType<CodeCompletionWindow>().Any(), "Disposed popup detaches from caret and resize events");

        // Leave a popup and its declaration visible for the owner's disposal test.
        CodeCompletionWindow.ShowCompletionWindow(form, editor, new CodeCompletionProvider(form),
            new ICompletionData[] { new DefaultCompletionData("WriteLine", "Writes a line.", 1) },
            area.Caret.Offset, area.Caret.Offset, true, true);
    }

    private static void Invoke(object owner, string name) =>
        owner.GetType().GetMethod(name, PrivateInstance).Invoke(owner, null);

    private static void Pump(int milliseconds)
    {
        var elapsed = Stopwatch.StartNew();
        while (elapsed.ElapsedMilliseconds < milliseconds)
        {
            Application.DoEvents();
            Thread.Sleep(10);
        }
    }

    private static void Assert(bool condition, string description)
    {
        if (!condition) throw new InvalidOperationException(description);
        _checks++;
    }
}
