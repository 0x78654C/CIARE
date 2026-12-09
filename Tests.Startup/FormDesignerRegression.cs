using CIARE.Designer;
using CIARE.Roslyn;
using CIARE.Utils;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Drawing;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.Loader;
using System.Windows.Forms;

namespace CIARE;

internal static class FormDesignerRegression
{
    internal static void Run(MainForm main, Action<bool, string> assert)
    {
        assert(main.fIleToolStripMenuItem.DropDownItems.ContainsKey("newWindowsFormMenuItem"), "New form command is discoverable");
        assert(main.viewToolStripMenuItem.DropDownItems.ContainsKey("formDesignerMenuItem"), "Designer command is discoverable");
        using var shell = new Form { ClientSize = new Size(1280, 780), Opacity = 0, ShowInTaskbar = false };
        var window = new FormDesignerControl(main);
        shell.Controls.Add(window); shell.Show(main);
        Application.DoEvents();
        SelectionWithoutDragChecks(window, assert);
        var session = window.Session;
        var root = session.Document.Form;
        session.Change(() => { root.Text = "Customer details"; root.Name = "CustomerForm"; root.Namespace = "DesignerTest"; });
        var title = session.Add("Label", root, new Point(24, 20));
        session.Change(() => { title.Text = "Customer details"; title.Size = new Size(420, 36); title.FontSize = 18; });
        var group = session.Add("GroupBox", root, new Point(24, 72));
        session.Change(() => { group.Text = "Contact information"; group.Size = new Size(568, 240); });
        var label = session.Add("Label", group, new Point(20, 32));
        session.Change(() => { label.Text = "Full name"; });
        var name = session.Add("TextBox", group, new Point(20, 60));
        session.Change(() => { name.Text = "Alex Morgan"; name.Width = 240; });
        var emailLabel = session.Add("Label", group, new Point(288, 32));
        session.Change(() => { emailLabel.Text = "Email address"; emailLabel.Width = 160; });
        var email = session.Add("TextBox", group, new Point(288, 60));
        session.Change(() => { email.Text = "alex@example.com"; email.Width = 240; });
        var check = session.Add("CheckBox", group, new Point(20, 108));
        session.Change(() => { check.Text = "Send email updates"; check.Checked = true; check.Width = 216; });
        var notes = session.Add("TextBox", group, new Point(20, 148));
        session.Change(() => { notes.Text = "Customer notes…"; notes.Multiline = true; notes.Size = new Size(508, 64); });
        var button = session.Add("Button", root, new Point(480, 340));
        session.Change(() => { button.Text = "Save customer"; button.Width = 112; });
        string buttonId = button.Id, groupId = group.Id;
        session.BindEvent("Click", "SaveCustomer_Click");
        assert(window.EventGrid.Rows.Cast<DataGridViewRow>().Any(r => (string)r.Cells[0].Value == "Click" && (string)r.Cells[1].Value == "SaveCustomer_Click"), "Events panel displays assigned handler");
        assert(window.Properties.SelectedObject != null, "Properties are bound to the selection");
        ExpandedInspectorChecks(window, main, assert);
        ((TabControl)window.EventGrid.Parent.Parent).SelectedTab = (TabPage)window.EventGrid.Parent;
        var eventRow = window.EventGrid.Rows.Cast<DataGridViewRow>().Single(r => (string)r.Cells[0].Value == "MouseUp");
        window.EventGrid.CurrentCell = eventRow.Cells[1];
        window.EventGrid.BeginEdit(true);
        ((TextBox)window.EventGrid.EditingControl).Text = "Save_MouseUp";
        window.EventGrid.EndEdit();
        assert(session.Selected.Events["MouseUp"] == "Save_MouseUp", "Editing an event cell commits its binding");
        assert(window.Canvas.NodeBounds(name.Id).Location == new Point(76, 196), "Nested control bounds include their container");

        var before = button.Bounds;
        var visible = window.Canvas.NodeBounds(buttonId);
        Mouse(window.Canvas, "OnMouseDown", new MouseEventArgs(MouseButtons.Left, 1, visible.X + 20, visible.Y + 12, 0));
        Mouse(window.Canvas, "OnMouseMove", new MouseEventArgs(MouseButtons.Left, 0, visible.X + 36, visible.Y + 32, 0));
        Mouse(window.Canvas, "OnMouseUp", new MouseEventArgs(MouseButtons.Left, 1, visible.X + 36, visible.Y + 32, 0));
        assert(session.Selected.X == 496 && session.Selected.Y == 360, "Mouse drag moves controls with grid snapping");
        session.Undo();
        assert(session.Selected.Bounds == before, "Undo restores drag bounds");
        session.Redo();
        assert(session.Selected.X == 496, "Redo reapplies drag");
        session.Undo();
        visible = window.Canvas.NodeBounds(buttonId);
        Mouse(window.Canvas, "OnMouseDown", new MouseEventArgs(MouseButtons.Left, 1, visible.Right, visible.Bottom, 0));
        Mouse(window.Canvas, "OnMouseMove", new MouseEventArgs(MouseButtons.Left, 0, visible.Right + 16, visible.Bottom + 8, 0));
        Mouse(window.Canvas, "OnMouseUp", new MouseEventArgs(MouseButtons.Left, 1, visible.Right + 16, visible.Bottom + 8, 0));
        assert(session.Selected.Size == new Size(128, 40), "Resize handles update dimensions");
        session.Undo();
        session.Copy(); session.Paste();
        assert(session.Selected.Name != session.Document.Find(buttonId).Name && session.Selected.Events.Count == 0, "Paste creates a unique control without accidentally sharing handlers");
        session.Delete();
        session.Select(groupId); session.Copy(); session.Paste();
        assert(session.Selected.Children.Count == 6, "Nested controls copy with their container");
        session.Undo();
        session.Select(buttonId);
        string valid = session.Document.Serialize();
        bool rejected = false;
        try { session.Change(() => session.Selected.Name = "Controls"); } catch (InvalidDataException) { rejected = true; }
        assert(rejected && session.Document.Serialize() == valid, "Invalid property changes roll back atomically");
        rejected = false;
        try { session.BindEvent("MouseDown", "SaveCustomer_Click"); } catch (InvalidDataException) { rejected = true; }
        assert(rejected, "Incompatible event signatures cannot share a handler");

        string directory = Path.Combine(GlobalVariables.userProfileDirectory, "Designer");
        Directory.CreateDirectory(directory);
        string layoutPath = Path.Combine(directory, "CustomerForm.ciareform");
        DesignDocument.WriteAtomic(layoutPath, session.Document.Serialize());
        session.MarkSaved();
        var loaded = DesignDocument.Load(layoutPath);
        assert(loaded.Serialize() == session.Document.Serialize(), "Layout round trip preserves properties, nesting and events");
        assert(!session.IsDirty, "Saving clears dirty state");
        session.Change(() => session.Selected.Text = "Save now");
        assert(session.IsDirty, "Edits mark the layout dirty");
        session.Undo(); assert(!session.IsDirty, "Undo back to the saved layout clears dirty state");
        string codePath = Path.Combine(directory, "CustomerForm.cs");
        var exported = DesignCodeGenerator.Export(session.Document, codePath);
        string originalCode = File.ReadAllText(codePath).Replace("// Add your event-handler code here.", "this.Text = \"Handler executed\"; // Keep this user code.");
        File.WriteAllText(codePath, originalCode);
        session.CreateHandler("MouseDown");
        DesignCodeGenerator.Export(session.Document, codePath);
        string updated = File.ReadAllText(codePath);
        assert(updated.Contains("this.Text = \"Handler executed\"; // Keep this user code."), "Export preserves user handler bodies");
        assert(updated.Split("private void SaveCustomer_Click").Length == 2, "Export does not duplicate existing handlers");
        assert(updated.Contains("MouseEventArgs"), "New handlers use typed event arguments");
        string repeated = DesignCodeGenerator.GenerateCodeBehind(session.Document, updated);
        assert(repeated == updated, "Repeated export is idempotent");
        CompileAndRun(session.Document, File.ReadAllText(exported.DesignerPath), updated, assert, true);

        string unrelatedPath = Path.Combine(directory, "Unrelated.cs");
        string unrelatedDesigner = Path.Combine(directory, "Unrelated.Designer.cs");
        File.WriteAllText(unrelatedDesigner, "// User-owned designer");
        rejected = false;
        try { DesignCodeGenerator.Export(session.Document, unrelatedPath); } catch (InvalidDataException) { rejected = true; }
        assert(rejected && !File.Exists(unrelatedPath) && File.ReadAllText(unrelatedDesigner) == "// User-owned designer", "Unrelated designer files are never overwritten");
        var everyControl = new DesignDocument();
        foreach (var spec in DesignCatalog.Controls)
        {
            var node = DesignCatalog.Create(spec.Kind, everyControl.UniqueName(spec.Kind), new Point(8, 8));
            if (node.Kind == "TabPage") everyControl.Form.Children.First(n => n.Kind == "TabControl").Children.Add(node);
            else everyControl.Form.Children.Add(node);
            if (DesignCatalog.HasItems(node.Kind)) node.Items = new[] { "Quotes \" and slash " + (char)92, "Unicode: café\r\nsecond line" };
            foreach (var evt in DesignCatalog.EventsFor(node.Kind)) node.Events[evt.Name] = "On" + evt.ArgumentType.Split('.').Last();
        }
        foreach (var evt in DesignCatalog.EventsFor("Form")) everyControl.Form.Events[evt.Name] = "On" + evt.ArgumentType.Split('.').Last();
        foreach (var node in everyControl.AllNodes)
            foreach (var property in DesignOptions.Descriptors(node)) property.SetValue(node, property.GetValue(node));
        CompileAndRun(everyControl, DesignCodeGenerator.GenerateDesigner(everyControl), DesignCodeGenerator.GenerateCodeBehind(everyControl), assert, false);
        using (var allPreview = DesignCatalog.CreatePreview(everyControl))
            assert(allPreview.Controls.Count == DesignCatalog.Controls.Length - 1, "Every toolbox control can be previewed");
        ExpandedToolboxChecks(assert);
        SplitLayoutChecks(assert);
        using (var projectDialog = new NewProject())
        {
            T Field<T>(string field) => (T)typeof(NewProject).GetField(field, BindingFlags.NonPublic | BindingFlags.Instance).GetValue(projectDialog);
            Field<TextBox>("_projectNameText").Text = "DesignerProject";
            Field<TextBox>("_locationText").Text = directory;
            Field<CheckBox>("_createSolutionCheckBox").Checked = false;
            var templates = Field<ListBox>("_templateList");
            templates.SelectedItem = templates.Items.Cast<object>().Single(t => t.ToString() == "Windows Forms App");
            Field<ComboBox>("_targetFrameworkCombo").Text = "net10.0-windows";
            var project = (NewProjectResult)typeof(NewProject).GetMethod("CreateProject", BindingFlags.NonPublic | BindingFlags.Instance).Invoke(projectDialog, null);
            string projectDirectory = Path.GetDirectoryName(project.ProjectFilePath);
            var projectLayout = new FormSource(File.ReadAllText(Path.Combine(projectDirectory, "MainForm.Designer.cs"))).Document;
            assert(File.Exists(Path.Combine(projectDirectory, "MainForm.resx")), "New projects include form resources");
            assert(projectLayout.Form.Name == "MainForm" && projectLayout.Form.Namespace == "DesignerProject", "New Windows Forms projects include a matching layout");
            CompileAndRun(projectLayout, File.ReadAllText(Path.Combine(projectDirectory, "MainForm.Designer.cs")),
                File.ReadAllText(Path.Combine(projectDirectory, "MainForm.cs")), assert, false, File.ReadAllText(Path.Combine(projectDirectory, "Program.cs")));
        }
        using (var preview = DesignCatalog.CreatePreview(session.Document))
        {
            preview.ShowInTaskbar = false; preview.Opacity = 0; preview.Show(window); Application.DoEvents();
            assert(preview.Controls.Find("textBox1", true).Single().Text == "Alex Morgan", "Preview uses the designed control properties");
            Capture(preview, "form-designer-preview.png"); preview.Close();
        }
        session.Select(buttonId);
        typeof(FormDesignerControl).GetMethod("CreateEvent", BindingFlags.NonPublic | BindingFlags.Instance).Invoke(window, new object[] { "Click" });
        Application.DoEvents();
        Capture(shell, "form-designer-dark.png");
        shell.Size = new Size(960, 640); Application.DoEvents();
        assert(window.EventGrid.Width >= 200 && window.Properties.Width >= 200, "Inspector remains usable at minimum window size");
        session.MarkSaved(); shell.Close();
        bool wasDark = GlobalVariables.darkColor;
        try
        {
            GlobalVariables.darkColor = false;
            using var lightShell = new Form { ClientSize = new Size(1280, 780), Opacity = 0, ShowInTaskbar = false };
            var light = new FormDesignerControl(main); light.Session.Reset(DesignDocument.Load(layoutPath));
            lightShell.Controls.Add(light); lightShell.Show(main); Application.DoEvents();
            assert(light.EventGrid.DefaultCellStyle.ForeColor.GetBrightness() < 0.3, "Light theme has dark event text");
            Capture(lightShell, "form-designer-light.png"); lightShell.Close();
        }
        finally { GlobalVariables.darkColor = wasDark; }
    }
    private static void ExpandedToolboxChecks(Action<bool, string> assert)
    {
        string[] kinds = { "MaskedTextBox", "CheckedListBox", "DomainUpDown", "MonthCalendar", "DataGridView", "HScrollBar", "VScrollBar", "Splitter" };
        var document = new DesignDocument();
        document.Form.Size = new Size(1000, 660);
        for (int index = 0; index < kinds.Length; index++)
        {
            string kind = kinds[index];
            var node = DesignCatalog.Create(kind, document.UniqueName(kind), new Point(24 + index % 3 * 320, 24 + index / 3 * 210));
            if (DesignCatalog.HasItems(kind)) node.Items = new[] { "First option", "Café \"second\"" };
            if (DesignCatalog.HasRange(kind)) { node.Minimum = 10; node.Maximum = 200; node.Value = 75; }
            if (kind == "MaskedTextBox") node.Options["Mask"] = "000-00-0000";
            if (kind == "CheckedListBox") node.Options["CheckOnClick"] = "True";
            if (kind == "MonthCalendar") node.Options["ShowWeekNumbers"] = "True";
            if (kind == "DataGridView") { node.Options["ReadOnly"] = "True"; node.Options["AllowUserToAddRows"] = "False"; }
            node.Events[DesignCatalog.DefaultEvent(kind)] = node.Name + "_Changed";
            document.Form.Children.Add(node);
            var properties = new DesignPropertyView(node).GetProperties();
            assert(DesignCatalog.EventsFor(kind).Any(e => e.Name == DesignCatalog.DefaultEvent(kind)) && properties.Count > 20,
                kind + " exposes native properties and a valid default event");
        }
        var source = new FormSource(DesignCodeGenerator.GenerateDesigner(document));
        assert(source.Document.Form.Children.Count == kinds.Length && source.Document.AllNodes.All(n => n.SourceType.Length == 0),
            "All eight added controls reopen as native designer controls");
        var edited = DesignDocument.Parse(source.Document.Serialize());
        foreach (var node in edited.Form.Children.Where(n => DesignCatalog.HasItems(n.Kind))) node.Items = new[] { "Updated", "Saved item" };
        var reopened = new FormSource(source.Update(edited)).Document;
        assert(reopened.Form.Children.Where(n => DesignCatalog.HasItems(n.Kind)).All(n => n.Items.SequenceEqual(new[] { "Updated", "Saved item" })),
            "Checked lists and domain-up-down items survive editing and reopening source");
        assert(reopened.Form.Children.Where(n => DesignCatalog.HasRange(n.Kind)).All(n => n.Minimum == 10 && n.Maximum == 200 && n.Value == 75),
            "Scrollbar ranges survive source round trips");
        using var preview = DesignCatalog.CreatePreview(reopened);
        assert(preview.Controls.OfType<MaskedTextBox>().Single().Mask == "000-00-0000", "Masked input configuration is applied in preview");
        assert(preview.Controls.OfType<CheckedListBox>().Single().CheckOnClick && preview.Controls.OfType<DomainUpDown>().Single().Items.Count == 2,
            "List-specific properties and items are applied to native controls");
        assert(preview.Controls.OfType<DataGridView>().Single().ColumnCount == 3 && preview.Controls.OfType<DataGridView>().Single().ReadOnly,
            "The data grid previews configurable columns and behavior");
        assert(preview.Controls.OfType<MonthCalendar>().Single().ShowWeekNumbers, "Calendar options survive source round trips");
        preview.ShowInTaskbar = false; preview.Opacity = 0; preview.Show(); Application.DoEvents();
        Capture(preview, "form-designer-more-controls.png"); preview.Close();
    }

    private static void SplitLayoutChecks(Action<bool, string> assert)
    {
        var empty = new FormSource(DesignCodeGenerator.GenerateDesigner(new DesignDocument()));
        var session = new DesignSession();
        session.Reset(DesignDocument.Parse(empty.Document.Serialize()));
        var split = session.Add("SplitContainer", session.Document.Form, new Point(12, 12));
        session.Change(() => split.Name = "workspace");
        split.Options["Orientation"] = "Horizontal";
        split.Options["SplitterDistance"] = "80";
        var host = session.Add("UserControl", split.Children[0], Point.Empty);
        session.Add("Button", host, new Point(4, 4));
        var grid = session.Add("PropertyGrid", split.Children[1], Point.Empty);
        session.Change(() => grid.Options["HelpVisible"] = "False");
        session.Select(split.Id); session.Copy(); session.Select(session.Document.Form.Id); session.Paste();
        assert(session.Selected.Children[1].SourceMember == session.Selected.Name + ".Panel2", "Copying split layouts retargets the two owned panels");
        session.Undo();
        var source = empty.Update(session.Document);
        var reopened = new FormSource(source);
        assert(reopened.Update(DesignDocument.Parse(reopened.Document.Serialize())) == source, "Reopening an edited split form preserves its source");
        CompileAndRun(reopened.Document, source, DesignCodeGenerator.GenerateCodeBehind(reopened.Document), assert, false);
        using var form = DesignCatalog.CreatePreview(reopened.Document);
        var preview = form.Controls.OfType<SplitContainer>().Single();
        assert(preview.Orientation == Orientation.Horizontal && preview.SplitterDistance == 80 &&
            preview.Panel1.Controls.OfType<UserControl>().Single().Controls.OfType<Button>().Any() &&
            !preview.Panel2.Controls.OfType<PropertyGrid>().Single().HelpVisible, "Preview restores nested controls in the correct split panels");
    }

    private static void SelectionWithoutDragChecks(FormDesignerControl window, Action<bool, string> assert)
    {
        var document = new DesignDocument();
        var button = DesignCatalog.Create("Button", "selectButton", new Point(13, 21));
        button.Size = new Size(101, 33);
        var combo = DesignCatalog.Create("ComboBox", "selectCombo", new Point(13, 89));
        combo.Height = 55; // The native preview can have a different height than the stored layout.
        document.Form.Children.Add(button); document.Form.Children.Add(combo);
        var session = window.Session;
        session.Reset(document);
        string initial = document.Serialize();
        var visible = window.Canvas.NodeBounds(button.Id);
        var click = new Point(visible.Left + 20, visible.Top + 12);
        void MouseAt(string method, Point point, MouseButtons buttons = MouseButtons.Left) => Mouse(window.Canvas, method, new MouseEventArgs(buttons, 1, point.X, point.Y, 0));
        MouseAt("OnMouseDown", click); MouseAt("OnMouseUp", click);
        assert(session.Selected.Id == button.Id && session.Document.Serialize() == initial && !session.IsDirty && !session.CanUndo,
            "Click selects an off-grid control without changing its bounds, dirty state or undo history");
        MouseAt("OnMouseDown", click); MouseAt("OnMouseMove", click); MouseAt("OnMouseUp", click);
        assert(session.Document.Serialize() == initial && !session.CanUndo, "A stationary mouse-move event cannot snap a clicked control");
        var jitter = new Point(click.X + Math.Max(0, (SystemInformation.DragSize.Width - 1) / 2), click.Y);
        MouseAt("OnMouseDown", click); MouseAt("OnMouseMove", jitter); MouseAt("OnMouseUp", jitter);
        assert(session.Document.Serialize() == initial && !session.IsDirty, "Pointer movement inside the Windows drag threshold remains a selection click");
        var handle = new Point(visible.Right, visible.Bottom);
        MouseAt("OnMouseDown", handle); MouseAt("OnMouseMove", handle); MouseAt("OnMouseUp", handle);
        assert(session.Document.Serialize() == initial && !session.CanUndo, "Clicking a resize handle does not snap or resize the control");
        visible = window.Canvas.NodeBounds(combo.Id);
        var comboClick = new Point(visible.Left + 20, visible.Top + 10);
        MouseAt("OnMouseDown", comboClick); MouseAt("OnMouseUp", comboClick);
        assert(session.Selected.Id == combo.Id && session.Document.Serialize() == initial, "Selection does not replace stored dimensions with native preview dimensions");
        MouseAt("OnMouseDown", click); window.Canvas.Capture = false;
        MouseAt("OnMouseMove", new Point(click.X + 24, click.Y + 24)); MouseAt("OnMouseUp", new Point(click.X + 24, click.Y + 24));
        assert(session.Document.Serialize() == initial && !session.CanUndo, "Losing mouse capture cancels a pending drag");
        MouseAt("OnMouseDown", click); MouseAt("OnMouseMove", new Point(click.X + 24, click.Y + 24));
        window.Canvas.CancelDrag(); MouseAt("OnMouseUp", new Point(click.X + 24, click.Y + 24));
        assert(session.Document.Serialize() == initial && !session.IsDirty, "Cancelling an active drag preserves the original layout");
        session.Reset(new DesignDocument());
    }
    private static void ExpandedInspectorChecks(FormDesignerControl window, MainForm main, Action<bool, string> assert)
    {
        var button = window.Session.Selected;
        var descriptors = new DesignPropertyView(button).GetProperties();
        assert(descriptors["FlatStyle"] != null && descriptors["TextAlign"] != null && descriptors["Padding"] != null && descriptors["AccessibleName"] != null,
            "Button properties include native appearance, layout and accessibility settings");
        window.PropertySearch.Text = "font";
        assert(TypeDescriptor.GetProperties(window.Properties.SelectedObject).Cast<PropertyDescriptor>().Select(p => p.Name).Order().SequenceEqual(new[] { "FontFamily", "FontSize", "FontStyle" }), "Property search filters the inspector");
        window.PropertySearch.Clear(); window.EventSearch.Text = "validat";
        var filteredEvents = window.EventGrid.Rows.Cast<DataGridViewRow>().Select(r => (string)r.Cells[0].Value).ToArray();
        assert(filteredEvents.Contains("Validated") && filteredEvents.Contains("Validating") && filteredEvents.All(n => n.Contains("validat", StringComparison.OrdinalIgnoreCase)), "Event search finds validation events");
        window.EventSearch.Text = "SaveCustomer";
        assert(window.EventGrid.Rows.Count == 1 && (string)window.EventGrid.Rows[0].Cells[0].Value == "Click", "Event search also finds assigned handlers");
        window.EventSearch.Clear();
        assert(DesignCatalog.EventsFor("Button").Any(e => e.Name == "Paint" && e.ArgumentType == typeof(PaintEventArgs).FullName) &&
            DesignCatalog.EventsFor("Button").Any(e => e.Name == "Validating" && e.ArgumentType == typeof(CancelEventArgs).FullName) &&
            DesignCatalog.EventsFor("Button").Any(e => e.Name == "DragDrop") && DesignCatalog.EventsFor("Form").Any(e => e.Name == "Activated") &&
            DesignCatalog.EventsFor("TreeView").Any(e => e.Name == "BeforeExpand"), "Expanded native events have correct argument types");
        var theme = DesignerTheme.For(main);
        var tabs = (DesignerInspectorTabs)window.EventGrid.Parent.Parent;
        assert(tabs.Theme == theme && window.Properties.ViewBackColor == theme.Field && window.Properties.SelectedItemWithFocusBackColor == theme.Selection &&
            window.EventGrid.DefaultCellStyle.BackColor == theme.Field && window.EventGrid.DefaultCellStyle.SelectionForeColor == theme.SelectionText, "Inspector tabs, properties and events share the active theme palette");

        var document = new DesignDocument();
        document.Form.FontFamily = "Consolas"; document.Form.FontStyle = FontStyle.Bold | FontStyle.Italic;
        void Set(DesignNode node, string name, object value) => new DesignPropertyView(node).GetProperties()[name].SetValue(node, value);
        var input = DesignCatalog.Create("TextBox", "entry", new Point(12, 12)); document.Form.Children.Add(input);
        Set(input, "ReadOnly", true); Set(input, "MaxLength", 64); Set(input, "UseSystemPasswordChar", true); Set(input, "BorderStyle", BorderStyle.FixedSingle);
        Set(input, "Margin", new Padding(1, 2, 3, 4)); Set(input, "Cursor", Cursors.Hand); Set(input, "AccessibleName", "Account name");
        var number = DesignCatalog.Create("NumericUpDown", "amount", new Point(12, 60)); document.Form.Children.Add(number);
        Set(number, "DecimalPlaces", 2); Set(number, "Increment", 0.25M); Set(number, "ThousandsSeparator", true);
        Set(document.Form, "KeyPreview", true); Set(document.Form, "FormBorderStyle", FormBorderStyle.FixedDialog);
        document.Validate();
        using (var preview = DesignCatalog.CreatePreview(document))
        {
            var text = (TextBox)preview.Controls["entry"]; var numeric = (NumericUpDown)preview.Controls["amount"];
            assert(text.ReadOnly && text.MaxLength == 64 && text.UseSystemPasswordChar && text.BorderStyle == BorderStyle.FixedSingle && text.Margin == new Padding(1, 2, 3, 4) && text.Cursor == Cursors.Hand,
                "Preview applies advanced input, cursor and layout properties");
            assert(numeric.DecimalPlaces == 2 && numeric.Increment == 0.25M && preview.KeyPreview && preview.FormBorderStyle == FormBorderStyle.FixedDialog && preview.Font.Style == (FontStyle.Bold | FontStyle.Italic),
                "Preview applies numeric, window and font settings");
        }
        string generated = DesignCodeGenerator.GenerateDesigner(document);
        CompileAndRun(document, generated, DesignCodeGenerator.GenerateCodeBehind(document), assert, false);
        var source = new FormSource(generated); var roundTrip = source.Document;
        assert(roundTrip.Form.FontFamily == "Consolas" && roundTrip.Form.FontStyle == document.Form.FontStyle &&
            input.Options.All(p => roundTrip.AllNodes.Single(n => n.Name == "entry").Options.GetValueOrDefault(p.Key) == p.Value), "Advanced properties and fonts survive source import");
        var edited = DesignDocument.Parse(roundTrip.Serialize());
        var editedInput = edited.AllNodes.Single(n => n.Name == "entry");
        new DesignPropertyView(editedInput).GetProperties()["ReadOnly"].ResetValue(editedInput);
        string resetSource = source.Update(edited);
        using (var resetControl = (TextBox)DesignCatalog.CreateControl(new FormSource(resetSource).Document.AllNodes.Single(n => n.Name == "entry"), false))
            assert(!resetControl.ReadOnly, "Resetting an advanced property updates existing source");
        CompileAndRun(edited, resetSource, DesignCodeGenerator.GenerateCodeBehind(edited), assert, false);
        var properties = new DesignPropertyView(number).GetProperties();
        assert(properties["DecimalPlaces"] != null && properties["UseSystemPasswordChar"] == null, "Inspectors show settings appropriate to the selected control type");
    }
    private static void Mouse(Control control, string method, MouseEventArgs args) =>
        control.GetType().GetMethod(method, BindingFlags.NonPublic | BindingFlags.Instance).Invoke(control, new object[] { args });
    private static void Capture(Form form, string name)
    {
        using var bitmap = new Bitmap(form.Width, form.Height);
        form.DrawToBitmap(bitmap, new Rectangle(Point.Empty, form.Size));
        bitmap.Save(Path.Combine(AppContext.BaseDirectory, name));
    }
    private static void CompileAndRun(DesignDocument document, string designer, string code, Action<bool, string> assert, bool click, string extraSource = "")
    {
        var references = ((string)AppContext.GetData("TRUSTED_PLATFORM_ASSEMBLIES")).Split(Path.PathSeparator).Distinct(StringComparer.OrdinalIgnoreCase).Select(SharedMetadataReferences.Get);
        var compilation = CSharpCompilation.Create("DesignedForm" + Guid.NewGuid().ToString("N"),
            new[] { CSharpSyntaxTree.ParseText(designer), CSharpSyntaxTree.ParseText(code), CSharpSyntaxTree.ParseText(extraSource) }, references,
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary));
        using var stream = new MemoryStream();
        var result = compilation.Emit(stream);
        assert(result.Success, "Exported form compiles: " + string.Join("; ", result.Diagnostics.Where(d => d.Severity == DiagnosticSeverity.Error)));
        if (!result.Success) return;
        stream.Position = 0;
        var context = new AssemblyLoadContext("Designer regression", true);
        try
        {
            var assembly = context.LoadFromStream(stream);
            using var instance = (Form)Activator.CreateInstance(assembly.GetType(document.Form.Namespace + "." + document.Form.Name));
            assert(instance.Controls.Count == document.Form.Children.Count, "Exported form creates its controls");
            if (click)
            {
                typeof(Control).GetMethod("OnClick", BindingFlags.Instance | BindingFlags.NonPublic).Invoke(instance.Controls.Find("button1", true).Single(), new object[] { EventArgs.Empty });
                assert(instance.Text == "Handler executed", "Generated event wiring invokes the preserved handler");
            }
        }
        finally { context.Unload(); }
    }
}
