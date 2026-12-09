<p align="center">
  <img src="https://github.com/0x78654C/CIARE/blob/main/CIARE/logoCiare.png" width=250>
</p>

<h1 align="center">CIARE</h1>
<p align="center">
  A lightweight Windows text editor with C# runtime compilation and code execution powered by Roslyn.<br>
  Write and run C# code on the fly — no project setup required.
</p>

---

![Preview](https://github.com/0x78654C/CIARE/blob/main/Media/ciare_2.0.4.png?raw=true)

> **Version 3.2.4**

---

## ✨ Features

### Updates
- Automatic GitHub release checks with an update prompt and matching x64/x86 package selection
- **Help → Check for updates…** for manual checks
- Built-in graphical installer with verified ZIP downloads, progress, file backup, rollback, and restart
- [Build and publish application ZIPs](AutoUpdater/README.md)

### Editor
- Open / Save files
- Search and replace text
- Go to line number
- Display total lines and caret position (Line, Column)
- Syntax highlighting for various programming languages
- Code folding (curly brackets, regions, and more)
- Code completion (IntelliSense)
- Real-time type checking — wave-line markers for errors and warnings as you type (800 ms debounce)
- Split editor window (vertical & horizontal)
- Drag & Drop support
- Autosave font size on editor zoom
- Load predefined C# code sample templates
- Display current edited file state (`*` indicator in title bar)
- Ask AI directly from the editor right-click context menu
- `Ctrl+Left Click` — Go to Definition: hold `Ctrl` and left-click any identifier to jump to its definition (functions, variables, classes)
- Find Usages — right-click any identifier and select *Find Usages* to locate all references across the workspace; uses Roslyn semantic analysis with a syntax-based fallback; results list file, line, and column
- Double-click any Find Usages result to navigate directly to that location in the code

### Compilation & Execution
- Compile and run C# code in memory using Roslyn
- Compile code to binary files (`.exe` or `.dll`)
- Publish code to binary files (`.exe` or `.dll`)
- Native AOT publish option
- Build options: Debug / Release — AnyCPU / x64
- Target desired framework (.NET 6, .NET 7, .NET 8, .NET 9, .NET 10)
- Smart Build Target Detection — auto-detects the nearest `.sln` or `.csproj` relative to the active file; no manual project configuration needed
- **Build Project** — right-click a `.csproj` or its project folder to build just that project with the selected configuration and platform. Changed files in that project are saved, and results appear in Output. Referenced projects are not rebuilt, so required reference outputs must already exist.
- Set command line parameters
- Show runtime (ms) for compile and execution
- Enable / disable compiler warning messages
- Usage of unsafe code
- Inline error window notifications
- Display output results and errors (ID and message)
- Real-time error and warning counter with highlighted errors tab
- Auto-select the errors tab when compilation errors are found
- Right-click any error line in the output tab to copy it or ask AI for an explanation
- Errors & Warnings tab uses a sortable `ListView` — click any column header to sort; the *Line* column sorts numerically
- C# 14 keyword support

### Windows Forms Designer
- Open a WinForms `.cs` file with its matching `.Designer.cs` to see the designer **inside the editor tab**. **View Code**, **Code**, and `F7` open the form's `.cs` source in a separate editor tab while keeping the designer open. Repeated clicks reuse that code tab; edits and saves stay synchronized. `Ctrl+Shift+D` returns to the designer.
- File Explorer nests `MainForm.Designer.cs` and `MainForm.resx` under `MainForm.cs`, like Visual Studio. The document also has shortcuts to its designer source and resources.
- **File → New Windows Form…** creates the `.cs`, `.Designer.cs`, and `.resx` together. New Windows Forms projects open `MainForm.cs` in Design view.
- Search the Toolbox, then drag a control onto the form, click to place it, or double-click to add it. The 33 controls include common inputs, tab pages, layout panels, DataGridView, PropertyGrid, UserControl, and SplitContainer. To build a split layout, drop controls into Panel1 or Panel2, or select either panel in the Document Outline. Set Orientation and SplitterDistance in Properties.
- Select, move, and resize controls with handles; use the Document Outline to select nested controls. Includes grid snapping, keyboard movement, undo/redo, copy/paste, and front/back ordering.
- **Properties** edits text, fonts, colors, layout, padding, accessibility, and native control settings such as password input, list selection, numeric formatting, and window behavior. Search by property name or category. The adjacent **Events** tab includes native keyboard, mouse, validation, painting, drag-and-drop, form lifecycle, and control-specific events; search by event or handler name. Double-click an event or a control to create a typed handler; **Edit code** switches to its implementation in the same document. Both inspectors follow the active CIARE theme, including imported themes.
- **Save / Ctrl+S** saves the form and updates changed statements in `InitializeComponent`, preserving existing handler bodies, unrelated designer code, and existing resources. Code and layout edits share one save/close prompt. Undo remains available after saving.
- Standard WinForms designer declarations are read directly without running application code. Custom or unsupported controls use placeholder previews; their source is preserved. Rename existing classes and fields in source, then reopen Design view. Legacy `.ciareform` layouts can still be opened and converted to source files.
- **Preview** (`F5` in Design view) opens interactive controls without executing handler code. Forms require a Windows-targeted project with `UseWindowsForms` enabled.

### WPF Designer
- Open a WPF `Window`, `Page`, or `UserControl` `.xaml` file to use Design view inside the editor tab. **View XAML** opens a synchronized source tab; **View Code / F7** opens its separate `.xaml.cs` code-behind. **View → WPF Designer / Ctrl+Alt+D** returns to Design view.
- **File → New WPF Window…** creates XAML and code-behind together. The **WPF App** project template creates a Windows-targeted project with `UseWPF` enabled and opens `MainWindow.xaml` in Design view. File Explorer nests `.xaml.cs` under `.xaml`.
- The searchable toolbox includes 39 native WPF controls and containers. Use UniformGrid for equal cells, Expander for collapsible sections, Viewbox to scale a child, and GridSplitter between grid rows or columns. ToggleButton, RepeatButton, and RichTextBox are available under Common Controls. Drag controls onto containers, click to place, or double-click to add. Select nested controls in the Document Outline; move and resize with handles or arrow keys, with snapping, undo/redo, and copy/paste.
- Windows that declare the Material Design XAML namespace or belong to a project referencing MaterialDesignThemes also show **Material Design** in the toolbox. Add a PackIcon and choose its **Kind** in Properties, or add a PopupBox and open its menu in **F5 Preview**. CIARE uses the bundled MaterialDesignThemes 4.0 controls for these previews.
- Theme-aware **Properties** and **Events** panels edit layout, appearance, behavior, attached Grid/Canvas/Dock properties, and native events. Double-click a control or event to create a typed C# handler while retaining existing implementations. Property elements and advanced markup remain editable in XAML.
- **Ctrl+S** saves XAML and open code-behind edits. Returning to Design view reloads source changes; malformed XAML stays available in source view. Bindings, resources, custom markup, and comments are retained when editing the design.
- **Preview / F5** shows interactive built-in WPF controls without running project code or event handlers. Bindings, resource expressions, styles/templates, images, and custom controls use simplified previews; edit these in XAML and run the project to see their final appearance. Live Share is available from the separate source tabs.

### Workspace & Files
- **File Explorer** — built-in tree-view panel docked alongside the editor; open any folder to browse and open files directly
- File Explorer state (open folder path and panel visibility) is saved to the Windows Registry and restored automatically on next launch
- Show / Hide output window (state persisted across sessions)
- Auto hide / show output window
- Mark files to open on next app start or Windows logon
- Add references to custom managed libraries
- NuGet Manager — download and use packages instantly
- NuGet view for newer package versions and identify packages that appear unused.

### Themes
- 4 built-in themes: Default, C#-Light, C#-Dark, C#-DarkVS
- 8 additional themes bundled as external `.xshd` files: **8bit**, **Gruvbox**, **Lilac**, **Neon**, **NoctisHC**, **Noegi**, **NordWave**, **Sweet**
- All C# themes share modern keyword, common .NET type, nullable directive, and XML documentation highlighting. Syntax text and line numbers use colors with at least 4.5:1 contrast against the editor background.
- Completion popups follow the editor's selection and accent colors; dark menus and output panes use the theme's text color.
- Drop any custom `.xshd` file into the `themes\` folder next to the exe to add it instantly — no restart needed
- UI colors (forms, tabs, controls) adapt automatically to the active theme

### AI Integration
- Generate code / data with AI or work with selected text
- ChatGPT (OpenAI) integration
- OpenRouter multi-model AI integration
- Ollama local LLM integration (auto-detects installed models)
- **GitHub Copilot** integration — authenticates via GitHub OAuth device flow; supports all Copilot models (GPT-4o, Claude Sonnet, Gemini, and more); falls back to the GitHub Models free tier (PAT with `models:read` scope) when no Copilot subscription is active
- **OpenAI Codex** integration — authenticates via Codex CLI (`codex login`); supports Codex models (e.g. `gpt-5.3-codex`) with configurable reasoning levels (low / medium / high / xhigh)

### Collaboration
- Live Share — collaborate on the same file in real time

---

## 📋 Requirements

- **[.NET 10 SDK](https://dotnet.microsoft.com/download)**

**NuGet packages** (install via Package Manager Console in the Commands project):

```powershell
# Roslyn in-memory C# runner
Install-Package Microsoft.CodeAnalysis.CSharp -pre

# Roslyn binary compiler
Install-Package Microsoft.CodeDom.Providers.DotNetCompilerPlatform -Version 4.1.0-preview1

# Mono.Cecil (older version — also available in the Lib directory)
Install-Package Mono.Cecil -Version 0.9.5.4

# Logging
Install-Package log4net -Version 2.0.14
```

**Third-party libraries:**
- **Code highlighter:** [ICSharpCode.TextEditor.Extended](https://github.com/megakraken/ICSharpCode.TextEditor)
- **Code completion:** `ICSharpCode.SharpDevelop.Dom`, `ICSharpCode.Core`, `NRefactory` from [SharpDevelop 3.2](https://sourceforge.net/projects/sharpdevelop/files/SharpDevelop%203.x/3.2/)

---

## 🔴 Live Share

Collaborate on the same project or file in real time with another person.

Live Share reconnects automatically after temporary network loss, rejoining the session and restoring document/presence updates.

The management window checks API availability on opening and every 15 seconds while disconnected, using the hub's SignalR negotiation endpoint. Green means online, red means offline or unavailable, and orange means checking or connecting. Checks run in the background and stop when the window closes. Buttons follow the active editor theme, including disabled and hover states.

Live Share is available only in code tabs. In the Windows Forms designer, use **View Code** first; the designer tab cannot start or join a Live Share session.

**Built on:** [ASP.NET SignalR](https://dotnet.microsoft.com/en-us/apps/aspnet/signalr)

**Requires:** A hosted [CIARE Live Share API](https://github.com/0x78654C/CIARELiveShareAPI)

### Setup

**1.** Save your API link in **Settings → Options → Live Share**

![Live Share Settings](https://github.com/0x78654C/CIARE/blob/main/Media/ls_setting.png?raw=true)

**2.** Go to **Live → Live Share Manage**, enter **Your nickname**, and click **Start Live Share**. Share the generated Session ID and Password with your collaborator.

![Live Share Start](https://github.com/0x78654C/CIARE/blob/main/Media/ls_start.png?raw=true)

When broadcasting, a red notification bubble appears in the top-right corner and the active tab is highlighted red. Tabs cannot be closed during a live share session.

![Live Share Notification](https://github.com/0x78654C/CIARE/blob/main/Media/ls_notify.png?raw=true)
![Live Share Active](https://github.com/0x78654C/CIARE/assets/13780514/fc1a8915-4439-4b5c-88f4-d957ece90f2e)

**3.** To join a session, go to **Live → Live Share Manage**, choose **Your nickname**, enter the Session ID and Password in the **Remote Session Id/Password** fields, then click **Remote Connect**.

Nicknames are remembered and appear when participants join, type, or move their carets, disappearing after three seconds of inactivity. Your nickname is marked **(you)** in green; remote users have separate blue carets and labels. Remote activity preserves your cursor, selection, and scroll position. Both participants need a client with nickname support to see these labels; older clients can still share code.

![Live Share Remote](https://github.com/0x78654C/CIARE/blob/main/Media/ls_remote.png?raw=true)

> **Note:** Maximum 2 connections per session ID. After connecting, the remote user can view the host's data and edit once the host makes the first change.

### 🎥 Live Share Demo

https://user-images.githubusercontent.com/13780514/201774933-e53d3ba2-95e0-434e-aa9a-16489169afd5.mp4

---

## 🤖 AI Integration

### ChatGPT / OpenRouter / GitHub Copilot / Ollama / OpenAI Codex
- **Ollama local LLM integration** - (auto-detects installed models)
- [ChatGPT](https://openai.com) — precise AI answers and code generation
- [OpenRouter](https://openrouter.ai/) — access multiple AI models from different providers
- **GitHub Copilot** — use your active Copilot subscription; supports GPT-4o, Claude Sonnet, Gemini, and more
- **OpenAI Codex** — integrates the [OpenAI Codex CLI](https://github.com/openai/codex) directly into the editor, similar to GitHub Copilot. Authenticates via `codex login` (ChatGPT account) or a direct OpenAI API key. Supports Codex models (e.g. `gpt-5.3-codex`) with configurable reasoning levels.

**Usage:**
1. In **Settings → Options**, select the AI provider and add your API key or authenticate:
   - **GitHub Copilot** — click **Sign in to GitHub** to authenticate via OAuth device flow
   - **OpenAI Codex** — click **Connect Codex** to launch `codex login` in a terminal (ChatGPT account). Then click **Select Model** to choose a model and reasoning level (low / medium / high / xhigh).
2. Go to **Edit → Ask AI** or press `CTRL + Shift + P`
3. Optionally select text in the editor to send it as context — or right-click any line in the editor / any error line in the output tab

The AI response is inserted directly into your editor.

### 🎥 AI Code Generator Demo

https://github.com/user-attachments/assets/65b82bf9-de19-4ca7-8b51-bac53a8ca31c

### Ollama (Local LLMs)

CIARE automatically detects your Ollama installation and available models. Use it the same way as ChatGPT.

---

## 📦 NuGet Manager

Download NuGet packages directly from [nuget.org](https://www.nuget.org/) and use them in CIARE instantly. The latest package version is downloaded automatically.

https://user-images.githubusercontent.com/13780514/223232524-22b1c5a3-795e-4735-b6c0-375e99d9069c.mp4

---

## 🖼️ Screenshots

![IntelliSense](https://github.com/0x78654C/CIARE/blob/main/Media/ciare_inteli.png?raw=true)

![Split View 2](https://github.com/0x78654C/CIARE/blob/main/Media/ciare_split2.png?raw=true)

![Split View](https://github.com/0x78654C/CIARE/blob/main/Media/ciare_split.png?raw=true)

![Menu](https://github.com/0x78654C/CIARE/blob/main/Media/ciare_menu.png?raw=true)

---

## ⌨️ Hotkeys

```
----------- File Management ---------------
CTRL + N         : Empty the current tab file and set it to a new page.
CTRL + Shift + N : Create a new C# project or solution.
CTRL + O         : Open file.
CTRL + Shift + O : Open an existing .sln or .csproj project/solution.
CTRL + S         : Save data to current file if changed.
CTRL + Shift + S : Save data to a new file name or existing one.
CTRL + T         : Load C# Main template.

------------ Editor Management ------------
CTRL + Z         : Undo last modification.
CTRL + Y         : Redo last modification.
CTRL + Delete    : Delete word to the right.
CTRL + Backspace : Delete word to the left.
CTRL + D         : Duplicate current line.
CTRL + Shift + D : Delete from cursor to end of line.
CTRL + X         : Cut selection.
CTRL + C         : Copy selection.
CTRL + V         : Paste selection.
DEL              : Delete selection.
CTRL + F         : Find text in current tab.
CTRL + H         : Replace text in current tab.
CTRL + G         : Go to line number in current tab.
CTRL + A         : Select all text in current tab.
CTRL + Shift + P : Ask AI with your current text or selection.
CTRL + E         : Show / Hide file explorer.
CTRL + Left Click: Go to definition.
Shift + F12      : Find usages.

---------------- Compile ------------------
F5               : Run current code.
CTRL + B         : Compile code from current tab to binary. (.dll/.exe)
CTRL + Shift + B : Publish code from current tab to binary. (.dll/.exe)
CTRL + L         : Add command line arguments.
CTRL + R         : Add external reference or download from NuGet.

------------------ View -------------------
CTRL + W         : Split window vertically.
CTRL + Shift + W : Split window horizontally.
CTRL + U         : Switch between split window areas.
CTRL + K         : Show / Hide output window.
CTRL + E         : Show / Hide file explorer.
F11              : Toggle full screen.

------------- Tabs Management -------------
CTRL + Tab       : Add new tab.
CTRL + Left      : Switch tabs to the left.
CTRL + Right     : Switch tabs to the right.

----------- Live Share Management ---------
CTRL + Q         : Start live share management window.

------------ NuGet Search Window ----------
SHIFT + F10      : Download selected NuGet package.
```
