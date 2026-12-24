using System.Diagnostics;
using System.Drawing;
using System.IO;
using System.IO.Pipes;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json.Nodes;
using System.Windows.Forms;
using System.Xml.Linq;
using Anode.Core.Bridge;
using Anode.Core.Launch;
using Anode.Core.Session;
using Anode.Core.Util;

namespace Anode.Seat;

/// <summary>
/// A session-local application shell. It is deliberately a normal-user process:
/// elevation is brokered by the parent daemon, which shows consent and Windows UAC.
/// </summary>
internal static class SeatShell
{
    private const uint LoadLibraryAsDataFile = 0x00000002;
    private const uint LoadLibraryAsImageResource = 0x00000020;
    private static readonly IntPtr ResourceManifest = new(24);

    public static int Run()
    {
        Log.SetRole("seat-shell");
        try
        {
            SeatHost.VerifyCurrentSession();
        }
        catch (Exception ex)
        {
            Log.Error("Anode Shell refused to run outside its verified child session", ex);
            try
            {
                MessageBox.Show("Anode Shell could not verify that it is running inside the child session.\n\n" + ex.Message,
                    "Anode Shell", MessageBoxButtons.OK, MessageBoxIcon.Error);
            }
            catch { }
            return 3;
        }

        Log.Info($"Anode Shell verified in child session {ChildSession.CurrentSessionId()}");
        Application.SetHighDpiMode(HighDpiMode.PerMonitorV2);
        Application.EnableVisualStyles();
        Application.SetCompatibleTextRenderingDefault(false);
        using var shell = new SeatShellWindow();
        Application.Run(shell);
        return 0;
    }

    internal static ProcessStartInfo BuildLaunchStartInfo(string executable, string channel, string stateDirectory, string workingDirectory)
    {
        if (string.IsNullOrWhiteSpace(executable) || !Path.IsPathFullyQualified(executable)
            || !string.Equals(Path.GetExtension(executable), ".exe", StringComparison.OrdinalIgnoreCase))
            throw new ArgumentException("Anode Shell needs an absolute anode.exe path.", nameof(executable));
        if (!Env.IsChannelName(channel))
            throw new ArgumentException("The Anode channel name is invalid.", nameof(channel));
        if (string.IsNullOrWhiteSpace(stateDirectory) || !Path.IsPathFullyQualified(stateDirectory))
            throw new ArgumentException("Anode Shell needs an absolute state directory.", nameof(stateDirectory));
        if (string.IsNullOrWhiteSpace(workingDirectory) || !Path.IsPathFullyQualified(workingDirectory)
            || !Directory.Exists(workingDirectory))
            throw new ArgumentException("Anode Shell needs an existing absolute working directory.", nameof(workingDirectory));

        var start = new ProcessStartInfo
        {
            FileName = Path.GetFullPath(executable),
            WorkingDirectory = Path.GetFullPath(workingDirectory),
            UseShellExecute = false,
            CreateNoWindow = true
        };
        start.ArgumentList.Add("--channel");
        start.ArgumentList.Add(channel);
        start.ArgumentList.Add("__seat-shell");
        start.ArgumentList.Add("--state-dir");
        start.ArgumentList.Add(Path.GetFullPath(stateDirectory));
        return start;
    }

    internal static string BuildStartProgram(string executable, string channel, string stateDirectory)
    {
        if (string.IsNullOrWhiteSpace(executable) || !Path.IsPathFullyQualified(executable))
            throw new ArgumentException("Anode Shell needs an absolute executable path.", nameof(executable));
        if (!Env.IsChannelName(channel))
            throw new ArgumentException("The Anode channel name is invalid.", nameof(channel));
        if (string.IsNullOrWhiteSpace(stateDirectory) || !Path.IsPathFullyQualified(stateDirectory))
            throw new ArgumentException("Anode Shell needs an absolute state directory.", nameof(stateDirectory));

        string[] arguments = { "--channel", channel, "__seat-shell", "--state-dir", stateDirectory };
        string command = DaemonLauncher.Quote(executable) + " "
            + string.Join(" ", arguments.Select(DaemonLauncher.Quote));
        if (command.Length >= 260)
            throw new ArgumentException("The Anode Shell start command exceeds the RDP StartProgram limit (259 characters).");
        return command;
    }

    internal static bool ManifestRequestsElevation(string executable)
    {
        if (!Path.IsPathFullyQualified(executable) || !File.Exists(executable)
            || !string.Equals(Path.GetExtension(executable), ".exe", StringComparison.OrdinalIgnoreCase))
            return false;

        IntPtr module = LoadLibraryEx(executable, IntPtr.Zero, LoadLibraryAsDataFile | LoadLibraryAsImageResource);
        if (module == IntPtr.Zero) return false;
        try
        {
            // CREATEPROCESS_MANIFEST_RESOURCE_ID is normally 1. Try the other documented
            // application manifest slots as well; never infer elevation from a filename.
            for (int id = 1; id <= 3; id++)
            {
                IntPtr resource = FindResource(module, new IntPtr(id), ResourceManifest);
                if (resource == IntPtr.Zero) continue;
                IntPtr loaded = LoadResource(module, resource);
                uint size = SizeofResource(module, resource);
                IntPtr pointer = loaded == IntPtr.Zero ? IntPtr.Zero : LockResource(loaded);
                if (pointer == IntPtr.Zero || size == 0 || size > 1_048_576) continue;

                byte[] bytes = new byte[checked((int)size)];
                Marshal.Copy(pointer, bytes, 0, bytes.Length);
                try
                {
                    using var stream = new MemoryStream(bytes, writable: false);
                    XDocument document = XDocument.Load(stream, LoadOptions.None);
                    string? level = document.Descendants()
                        .FirstOrDefault(element => element.Name.LocalName == "requestedExecutionLevel")
                        ?.Attribute("level")?.Value;
                    return level is "requireAdministrator" or "highestAvailable";
                }
                catch (Exception ex) when (ex is System.Xml.XmlException or IOException or ArgumentException)
                {
                    Log.Warn($"could not parse the application manifest for {executable}: {ex.Message}");
                }
            }
        }
        finally { FreeLibrary(module); }
        return false;
    }

    internal static bool ManifestXmlRequestsElevation(string xml)
    {
        if (string.IsNullOrWhiteSpace(xml)) return false;
        XDocument document = XDocument.Parse(xml, LoadOptions.None);
        string? level = document.Descendants()
            .FirstOrDefault(element => element.Name.LocalName == "requestedExecutionLevel")
            ?.Attribute("level")?.Value;
        return level is "requireAdministrator" or "highestAvailable";
    }

    private static string[] SplitArguments(string commandLine)
    {
        if (string.IsNullOrWhiteSpace(commandLine)) return Array.Empty<string>();
        IntPtr values = CommandLineToArgvW(commandLine, out int count);
        if (values == IntPtr.Zero) throw new InvalidOperationException("Windows could not split the shortcut arguments.");
        try
        {
            var result = new string[count];
            for (int i = 0; i < count; i++)
            {
                IntPtr value = Marshal.ReadIntPtr(values, i * IntPtr.Size);
                result[i] = Marshal.PtrToStringUni(value) ?? string.Empty;
            }
            return result;
        }
        finally { LocalFree(values); }
    }

    internal sealed record LaunchItem(
        string Name,
        string ShortcutPath,
        string TargetPath,
        string Arguments,
        string WorkingDirectory,
        string IconPath)
    {
        public string EffectivePath => string.IsNullOrWhiteSpace(TargetPath) ? ShortcutPath : TargetPath;
        public string EffectiveWorkingDirectory =>
            !string.IsNullOrWhiteSpace(WorkingDirectory) && Directory.Exists(WorkingDirectory)
                ? WorkingDirectory
                : Path.GetDirectoryName(EffectivePath) ?? Env.LocalAppData;
        public bool IsExecutable =>
            string.Equals(Path.GetExtension(EffectivePath), ".exe", StringComparison.OrdinalIgnoreCase)
            && File.Exists(EffectivePath);
    }

    private static LaunchItem? ReadItem(string shortcutPath)
    {
        string extension = Path.GetExtension(shortcutPath);
        string name = Path.GetFileNameWithoutExtension(shortcutPath);
        if (extension.Equals(".url", StringComparison.OrdinalIgnoreCase))
        {
            try
            {
                string? url = File.ReadLines(shortcutPath)
                    .FirstOrDefault(line => line.StartsWith("URL=", StringComparison.OrdinalIgnoreCase))?[4..].Trim();
                return string.IsNullOrWhiteSpace(url)
                    ? null
                    : new LaunchItem(name, shortcutPath, url, "", "", shortcutPath);
            }
            catch (IOException) { return null; }
            catch (UnauthorizedAccessException) { return null; }
        }

        if (!extension.Equals(".lnk", StringComparison.OrdinalIgnoreCase)) return null;
        object? wsh = null, shortcut = null;
        try
        {
            Type? type = Type.GetTypeFromProgID("WScript.Shell");
            if (type is null) return new LaunchItem(name, shortcutPath, "", "", "", shortcutPath);
            wsh = Activator.CreateInstance(type);
            if (wsh is null) return null;
            dynamic shell = wsh;
            shortcut = shell.CreateShortcut(shortcutPath);
            if (shortcut is null) return null;
            dynamic link = shortcut;
            string target = Convert.ToString(link.TargetPath) ?? "";
            string arguments = Convert.ToString(link.Arguments) ?? "";
            string working = Convert.ToString(link.WorkingDirectory) ?? "";
            string icon = Convert.ToString(link.IconLocation) ?? "";
            string iconPath = icon.Split(',')[0].Trim().Trim('"');
            if (iconPath.Length == 0) iconPath = target;
            target = Environment.ExpandEnvironmentVariables(target.Trim().Trim('"'));
            working = Environment.ExpandEnvironmentVariables(working.Trim().Trim('"'));
            if (!string.IsNullOrWhiteSpace(target) && !Path.IsPathFullyQualified(target)
                && !Uri.IsWellFormedUriString(target, UriKind.Absolute) && Directory.Exists(working))
            {
                try { target = Path.GetFullPath(Path.Combine(working, target)); }
                catch (Exception ex) when (ex is ArgumentException or IOException or NotSupportedException) { }
            }
            target = ResolveTargetPath(target);
            iconPath = Environment.ExpandEnvironmentVariables(iconPath);
            return new LaunchItem(name, shortcutPath, target, arguments, working, iconPath);
        }
        catch (Exception ex)
        {
            Log.Warn($"could not read shortcut {shortcutPath}: {ex.Message}");
            return new LaunchItem(name, shortcutPath, "", "", "", shortcutPath);
        }
        finally
        {
            ReleaseCom(shortcut);
            ReleaseCom(wsh);
        }
    }

    private static string ResolveTargetPath(string target)
    {
        if (string.IsNullOrWhiteSpace(target) || Path.IsPathFullyQualified(target) || Uri.IsWellFormedUriString(target, UriKind.Absolute))
            return target;

        string[] search = (Environment.GetEnvironmentVariable("PATH") ?? "")
            .Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries)
            .Prepend(Environment.SystemDirectory)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToArray();
        foreach (string directory in search)
        {
            try
            {
                string candidate = Path.GetFullPath(Path.Combine(directory.Trim().Trim('"'), target));
                if (File.Exists(candidate)) return candidate;
            }
            catch (Exception ex) when (ex is ArgumentException or IOException or NotSupportedException) { }
        }
        return target;
    }

    private static IEnumerable<string> ShortcutFiles(string folder)
    {
        if (!Directory.Exists(folder)) yield break;
        var pending = new Stack<string>();
        pending.Push(folder);
        int count = 0;
        while (pending.Count > 0 && count < 2000)
        {
            string current = pending.Pop();
            string[] files;
            string[] directories;
            try
            {
                files = Directory.GetFiles(current);
                directories = Directory.GetDirectories(current);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { continue; }

            foreach (string file in files)
            {
                if (++count > 2000) yield break;
                string extension = Path.GetExtension(file);
                if (extension.Equals(".lnk", StringComparison.OrdinalIgnoreCase)
                    || extension.Equals(".url", StringComparison.OrdinalIgnoreCase))
                    yield return file;
            }
            foreach (string directory in directories)
            {
                if (pending.Count + count >= 2000) break;
                pending.Push(directory);
            }
        }
    }

    private static IReadOnlyList<LaunchItem> ReadItems(IEnumerable<string> folders)
    {
        var items = new Dictionary<string, LaunchItem>(StringComparer.OrdinalIgnoreCase);
        foreach (string folder in folders)
        {
            foreach (string path in ShortcutFiles(folder))
            {
                var item = ReadItem(path);
                if (item is null || string.IsNullOrWhiteSpace(item.Name)) continue;
                items.TryAdd(Path.GetFullPath(path), item);
                if (items.Count >= 600) return items.Values.OrderBy(item => item.Name, StringComparer.CurrentCultureIgnoreCase).ToArray();
            }
        }
        return items.Values.OrderBy(item => item.Name, StringComparer.CurrentCultureIgnoreCase).ToArray();
    }

    private static void ReleaseCom(object? value)
    {
        if (value is not null && Marshal.IsComObject(value))
        {
            try { Marshal.FinalReleaseComObject(value); } catch { }
        }
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern IntPtr LoadLibraryEx(string file, IntPtr fileHandle, uint flags);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern IntPtr FindResource(IntPtr module, IntPtr name, IntPtr type);
    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern IntPtr LoadResource(IntPtr module, IntPtr resource);
    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern uint SizeofResource(IntPtr module, IntPtr resource);
    [DllImport("kernel32.dll")]
    private static extern IntPtr LockResource(IntPtr resource);
    [DllImport("kernel32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool FreeLibrary(IntPtr module);
    [DllImport("shell32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern IntPtr CommandLineToArgvW(string commandLine, out int argumentCount);
    [DllImport("kernel32.dll")]
    private static extern IntPtr LocalFree(IntPtr memory);

    private sealed class SeatShellWindow : Form
    {
        private readonly ImageList _icons = new() { ImageSize = new Size(48, 48), ColorDepth = ColorDepth.Depth32Bit };
        private readonly ListView _desktop = new();
        private readonly ListView _startItems = new();
        private readonly Panel _startPanel = new();
        private readonly TextBox _search = new();
        private readonly Button _startButton = new();
        private readonly List<LaunchItem> _desktopItems;
        private readonly List<LaunchItem> _allStartItems;
        private bool _stopping;

        public SeatShellWindow()
        {
            Text = "Anode Shell";
            Name = "AnodeShell";
            AccessibleName = "Anode seat desktop";
            FormBorderStyle = FormBorderStyle.None;
            WindowState = FormWindowState.Maximized;
            StartPosition = FormStartPosition.Manual;
            BackColor = Color.FromArgb(22, 27, 39);
            ForeColor = Color.White;
            KeyPreview = true;
            ShowInTaskbar = true;

            _desktopItems = ReadItems(new[]
            {
                Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory),
                Environment.GetFolderPath(Environment.SpecialFolder.CommonDesktopDirectory)
            }).ToList();
            _allStartItems = ReadItems(new[]
            {
                Environment.GetFolderPath(Environment.SpecialFolder.StartMenu),
                Environment.GetFolderPath(Environment.SpecialFolder.CommonStartMenu),
                Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory),
                Environment.GetFolderPath(Environment.SpecialFolder.CommonDesktopDirectory)
            }).ToList();

            BuildDesktop();
            BuildTaskbar();
            BuildStartPanel();
            Resize += (_, _) => PositionStartPanel();
            KeyDown += OnShellKeyDown;
            FormClosing += (_, e) =>
            {
                if (_stopping || e.CloseReason is CloseReason.WindowsShutDown or CloseReason.TaskManagerClosing or CloseReason.ApplicationExitCall)
                    return;
                e.Cancel = true;
                MessageBox.Show("Anode Shell 是 Seat 的桌面。使用任务栏中的“停止 Seat”结束整个会话。", "Anode Shell",
                    MessageBoxButtons.OK, MessageBoxIcon.Information);
            };
            Log.Info($"Anode Shell started in session {Process.GetCurrentProcess().SessionId}; desktop shortcuts={_desktopItems.Count}, start items={_allStartItems.Count}");
        }

        private void BuildDesktop()
        {
            _desktop.Dock = DockStyle.Fill;
            _desktop.Name = "DesktopShortcuts";
            _desktop.AccessibleName = "Desktop shortcuts";
            _desktop.View = View.LargeIcon;
            _desktop.MultiSelect = false;
            _desktop.HideSelection = false;
            _desktop.BorderStyle = BorderStyle.None;
            _desktop.BackColor = BackColor;
            _desktop.ForeColor = ForeColor;
            _desktop.LargeImageList = _icons;
            _desktop.ItemActivate += async (_, _) => await LaunchSelectedAsync(_desktop, forceElevated: false);
            _desktop.MouseUp += (_, e) => ShowContextMenu(_desktop, e.Location, e.Button);
            Controls.Add(_desktop);
            Populate(_desktop, _desktopItems);
        }

        private void BuildTaskbar()
        {
            var bar = new Panel
            {
                Name = "AnodeTaskbar",
                Dock = DockStyle.Bottom,
                Height = 58,
                BackColor = Color.FromArgb(15, 19, 29),
                Padding = new Padding(10, 7, 10, 7)
            };
            var layout = new FlowLayoutPanel
            {
                Dock = DockStyle.Fill,
                WrapContents = false,
                FlowDirection = FlowDirection.LeftToRight,
                BackColor = bar.BackColor,
                Margin = Padding.Empty
            };
            _startButton.Text = "开始";
            _startButton.Name = "StartMenuButton";
            _startButton.Width = 86;
            _startButton.Height = 42;
            _startButton.FlatStyle = FlatStyle.Flat;
            _startButton.FlatAppearance.BorderSize = 0;
            _startButton.BackColor = Color.FromArgb(49, 91, 157);
            _startButton.ForeColor = Color.White;
            _startButton.Click += (_, _) => ToggleStartMenu();
            layout.Controls.Add(_startButton);
            string commandPrompt = Path.Combine(Environment.SystemDirectory, "cmd.exe");
            layout.Controls.Add(PinnedButton("CMD", () => LaunchBuiltinAsync(commandPrompt, "", false)));
            layout.Controls.Add(PinnedButton("PowerShell", () => LaunchBuiltinAsync(
                Path.Combine(Environment.SystemDirectory, @"WindowsPowerShell\v1.0\powershell.exe"), "", false)));
            layout.Controls.Add(PinnedButton("管理员 CMD", () => LaunchBuiltinAsync(commandPrompt, "", true)));
            layout.Controls.Add(PinnedButton("管理员 PowerShell", () => LaunchBuiltinAsync(
                Path.Combine(Environment.SystemDirectory, @"WindowsPowerShell\v1.0\powershell.exe"), "", true)));
            layout.Controls.Add(PinnedButton("停止 Seat", StopSeatAsync));
            var identity = new Label
            {
                Dock = DockStyle.Right,
                Width = 250,
                TextAlign = ContentAlignment.MiddleRight,
                ForeColor = Color.Gainsboro,
                Text = $"Anode Seat · {Environment.UserName}",
                AutoEllipsis = true
            };
            bar.Controls.Add(layout);
            bar.Controls.Add(identity);
            Controls.Add(bar);
            bar.BringToFront();
        }

        private static Button PinnedButton(string caption, Func<Task> action)
        {
            var button = new Button
            {
                Text = caption,
                AutoSize = true,
                Height = 42,
                FlatStyle = FlatStyle.Flat,
                FlatAppearance = { BorderSize = 0 },
                BackColor = Color.FromArgb(35, 43, 59),
                ForeColor = Color.White,
                Margin = new Padding(4, 0, 4, 0)
            };
            button.Click += async (_, _) => await action();
            return button;
        }

        private void BuildStartPanel()
        {
            _startPanel.Name = "AnodeStartPanel";
            _startPanel.Size = new Size(560, 480);
            _startPanel.BackColor = Color.FromArgb(28, 35, 50);
            _startPanel.Padding = new Padding(12);
            _startPanel.Visible = false;

            _search.Name = "StartMenuSearch";
            _search.PlaceholderText = "搜索应用";
            _search.Dock = DockStyle.Top;
            _search.Margin = new Padding(0, 0, 0, 8);
            _search.TextChanged += (_, _) => RefreshStartItems();

            _startItems.Name = "StartMenuItems";
            _startItems.AccessibleName = "Start menu applications";
            _startItems.Dock = DockStyle.Fill;
            _startItems.View = View.LargeIcon;
            _startItems.MultiSelect = false;
            _startItems.HideSelection = false;
            _startItems.BorderStyle = BorderStyle.None;
            _startItems.BackColor = _startPanel.BackColor;
            _startItems.ForeColor = Color.White;
            _startItems.LargeImageList = _icons;
            _startItems.ItemActivate += async (_, _) => await LaunchSelectedAsync(_startItems, forceElevated: false);
            _startItems.MouseUp += (_, e) => ShowContextMenu(_startItems, e.Location, e.Button);

            _startPanel.Controls.Add(_startItems);
            _startPanel.Controls.Add(_search);
            Controls.Add(_startPanel);
            PositionStartPanel();
            RefreshStartItems();
        }

        private void PositionStartPanel()
        {
            _startPanel.Location = new Point(12, Math.Max(12, ClientSize.Height - 58 - _startPanel.Height - 8));
        }

        private void Populate(ListView list, IEnumerable<LaunchItem> items)
        {
            list.BeginUpdate();
            list.Items.Clear();
            foreach (var item in items)
            {
                int image = GetIcon(item);
                list.Items.Add(new ListViewItem(item.Name, image) { Tag = item, ToolTipText = item.EffectivePath });
            }
            list.EndUpdate();
        }

        private int GetIcon(LaunchItem item)
        {
            string source = File.Exists(item.IconPath) ? item.IconPath
                : File.Exists(item.EffectivePath) ? item.EffectivePath
                : item.ShortcutPath;
            try
            {
                using Icon? icon = Icon.ExtractAssociatedIcon(source);
                if (icon is not null)
                {
                    _icons.Images.Add(icon);
                    return _icons.Images.Count - 1;
                }
            }
            catch { }
            _icons.Images.Add(SystemIcons.Application);
            return _icons.Images.Count - 1;
        }

        private void RefreshStartItems()
        {
            string query = _search.Text.Trim();
            IEnumerable<LaunchItem> items = _allStartItems;
            if (query.Length > 0)
                items = items.Where(item => item.Name.Contains(query, StringComparison.CurrentCultureIgnoreCase)
                    || item.EffectivePath.Contains(query, StringComparison.CurrentCultureIgnoreCase));
            Populate(_startItems, items.Take(300));
        }

        private void ToggleStartMenu()
        {
            _startPanel.Visible = !_startPanel.Visible;
            if (_startPanel.Visible)
            {
                _startPanel.BringToFront();
                _search.Focus();
            }
            else
            {
                _search.Clear();
                _desktop.Focus();
            }
        }

        private void OnShellKeyDown(object? sender, KeyEventArgs e)
        {
            if (e.KeyCode == Keys.Escape && _startPanel.Visible)
            {
                ToggleStartMenu();
                e.Handled = true;
            }
            else if (e.KeyCode == Keys.F1)
            {
                ToggleStartMenu();
                e.Handled = true;
            }
        }

        private void ShowContextMenu(ListView list, Point location, MouseButtons button)
        {
            if (button != MouseButtons.Right || list.GetItemAt(location.X, location.Y) is not { } item) return;
            item.Selected = true;
            var launch = item.Tag as LaunchItem;
            if (launch is null) return;
            var menu = new ContextMenuStrip();
            menu.Items.Add("打开", null, async (_, _) => await LaunchItemAsync(launch, forceElevated: false));
            var admin = menu.Items.Add("以管理员身份运行", null, async (_, _) => await LaunchItemAsync(launch, forceElevated: true));
            admin.Enabled = launch.IsExecutable;
            menu.Items.Add("打开所在文件夹", null, (_, _) => OpenContainingFolder(launch));
            menu.Show(list, location);
        }

        private async Task LaunchSelectedAsync(ListView list, bool forceElevated)
        {
            if (list.SelectedItems.Count == 0 || list.SelectedItems[0].Tag is not LaunchItem item) return;
            await LaunchItemAsync(item, forceElevated);
        }

        private async Task LaunchItemAsync(LaunchItem item, bool forceElevated)
        {
            try
            {
                bool elevate = forceElevated || (item.IsExecutable && ManifestRequestsElevation(item.EffectivePath));
                if (elevate)
                {
                    if (!item.IsExecutable)
                    {
                        MessageBox.Show("该快捷方式没有指向可验证的 EXE，不能通过 Anode 管理员启动。", "Anode Shell",
                            MessageBoxButtons.OK, MessageBoxIcon.Warning);
                        return;
                    }
                    await LaunchElevatedAsync(item.EffectivePath, SplitArguments(item.Arguments), item.EffectiveWorkingDirectory);
                    return;
                }

                string target = item.EffectivePath;
                if (string.IsNullOrWhiteSpace(target)
                    || (!File.Exists(target) && !Directory.Exists(target) && !Uri.IsWellFormedUriString(target, UriKind.Absolute)))
                {
                    throw new InvalidOperationException(
                        "The shortcut target could not be resolved. Anode Shell will not delegate an unknown shortcut to Windows Explorer, "
                        + "because its elevation requirement cannot be checked. Use the shortcut's containing folder to inspect its target.");
                }
                var start = new ProcessStartInfo
                {
                    FileName = target,
                    Arguments = item.Arguments,
                    WorkingDirectory = item.EffectiveWorkingDirectory,
                    UseShellExecute = true
                };
                Process.Start(start)?.Dispose();
                _startPanel.Visible = false;
                Log.Info($"shell launched {target}");
            }
            catch (Exception ex)
            {
                Log.Error($"shell could not launch {item.Name}", ex);
                MessageBox.Show($"无法启动 {item.Name}。\n\n{ex.Message}", "Anode Shell", MessageBoxButtons.OK, MessageBoxIcon.Error);
            }
        }

        private Task LaunchBuiltinAsync(string executable, string arguments, bool elevated)
        {
            string path = executable;
            if (Path.IsPathRooted(path) && !File.Exists(path))
            {
                MessageBox.Show($"找不到程序：{path}", "Anode Shell", MessageBoxButtons.OK, MessageBoxIcon.Error);
                return Task.CompletedTask;
            }
            return elevated
                ? LaunchElevatedAsync(path, SplitArguments(arguments), Environment.SystemDirectory)
                : StartNormallyAsync(path, arguments);
        }

        private Task StartNormallyAsync(string path, string arguments)
        {
            try
            {
                Process.Start(new ProcessStartInfo
                {
                    FileName = path,
                    Arguments = arguments,
                    WorkingDirectory = Environment.SystemDirectory,
                    UseShellExecute = true
                })?.Dispose();
            }
            catch (Exception ex)
            {
                Log.Error($"shell could not launch {path}", ex);
                MessageBox.Show(ex.Message, "Anode Shell", MessageBoxButtons.OK, MessageBoxIcon.Error);
            }
            return Task.CompletedTask;
        }

        private async Task LaunchElevatedAsync(string path, string[] arguments, string workingDirectory)
        {
            using var daemon = await JsonPipeClient.TryConnectAsync(Env.ControlPipe, 3000).ConfigureAwait(true);
            if (daemon is null)
            {
                MessageBox.Show("Anode 的主会话服务当前不可用，不能请求管理员授权。", "Anode Shell",
                    MessageBoxButtons.OK, MessageBoxIcon.Warning);
                return;
            }

            var payload = new JsonObject
            {
                ["path"] = path,
                ["args"] = new JsonArray(arguments.Select(argument => (JsonNode?)JsonValue.Create(argument)).ToArray()),
                ["cwd"] = Directory.Exists(workingDirectory) ? workingDirectory : Environment.SystemDirectory
            };
            var response = await daemon.RequestAsync("run.elevated", payload, 180_000).ConfigureAwait(true);
            if (response.Bool("ok") == true)
            {
                string summary = response.Obj("result")?.Str("summary") ?? "管理员启动请求已提交。";
                Log.Info($"shell elevation request accepted: {path}");
                if (response.Obj("result")?.Bool("pending") == true)
                    MessageBox.Show(summary, "Anode Shell", MessageBoxButtons.OK, MessageBoxIcon.Information);
            }
            else
            {
                MessageBox.Show(response.Str("error") ?? "管理员启动请求失败。", "Anode Shell",
                    MessageBoxButtons.OK, MessageBoxIcon.Warning);
            }
        }

        private void OpenContainingFolder(LaunchItem item)
        {
            try
            {
                string folder = Path.GetDirectoryName(item.ShortcutPath) ?? Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory);
                Process.Start(new ProcessStartInfo("explorer.exe") { Arguments = DaemonLauncher.Quote(folder), UseShellExecute = true })?.Dispose();
            }
            catch (Exception ex) { Log.Warn($"could not open the shortcut folder: {ex.Message}"); }
        }

        private async Task StopSeatAsync()
        {
            if (MessageBox.Show("停止 Seat 会关闭其中的所有程序和未保存工作。继续吗？", "停止 Anode Seat",
                    MessageBoxButtons.YesNo, MessageBoxIcon.Warning, MessageBoxDefaultButton.Button2) != DialogResult.Yes)
                return;
            using var daemon = await JsonPipeClient.TryConnectAsync(Env.ControlPipe, 3000).ConfigureAwait(true);
            if (daemon is null)
            {
                MessageBox.Show("无法连接 Anode 主会话服务。", "Anode Shell", MessageBoxButtons.OK, MessageBoxIcon.Error);
                return;
            }
            _stopping = true;
            await daemon.RequestAsync("seat.stop", new JsonObject { ["reason"] = "stopped from Anode Shell" }, 15_000).ConfigureAwait(true);
        }
    }
}
