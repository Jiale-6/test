using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Forms;

namespace SafeBackendKeyHelper;

internal static class Program
{
    [STAThread]
    private static void Main()
    {
        ApplicationConfiguration.Initialize();
        Application.Run(new MainForm());
    }
}

internal enum TaskMode
{
    TapLoop,
    HoldUntilStopped
}

internal sealed class TaskEntry
{
    public IntPtr Hwnd { get; set; }
    public string TargetTitle { get; set; } = "";
    public string KeyText { get; set; } = "";
    public List<Keys> Keys { get; set; } = new();
    public TaskMode Mode { get; set; }
    public int HoldMs { get; set; }
    public int IntervalMs { get; set; }
    public CancellationTokenSource? Cts { get; set; }
    public bool KeysDown { get; set; }
    public DataGridViewRow? Row { get; set; }
}

internal sealed class SavedTask
{
    public string TargetTitle { get; set; } = "";
    public string KeyText { get; set; } = "";
    public string Mode { get; set; } = "TapLoop";
    public int HoldMs { get; set; } = 50;
    public int IntervalMs { get; set; } = 1500;
}

internal static class KeyParser
{
    private static readonly Dictionary<string, Keys> Aliases = new(StringComparer.OrdinalIgnoreCase)
    {
        ["CTRL"] = Keys.ControlKey,
        ["CONTROL"] = Keys.ControlKey,
        ["SHIFT"] = Keys.ShiftKey,
        ["ALT"] = Keys.Menu,
        ["SPACE"] = Keys.Space,
        ["ENTER"] = Keys.Enter,
        ["RETURN"] = Keys.Enter,
        ["ESC"] = Keys.Escape,
        ["ESCAPE"] = Keys.Escape,
        ["TAB"] = Keys.Tab,
        ["BACKSPACE"] = Keys.Back,
        ["DELETE"] = Keys.Delete,
        ["INSERT"] = Keys.Insert,
        ["HOME"] = Keys.Home,
        ["END"] = Keys.End,
        ["PAGEUP"] = Keys.PageUp,
        ["PAGEDOWN"] = Keys.PageDown,
        ["UP"] = Keys.Up,
        ["DOWN"] = Keys.Down,
        ["LEFT"] = Keys.Left,
        ["RIGHT"] = Keys.Right,
        ["CAPSLOCK"] = Keys.CapsLock,
        ["NUMLOCK"] = Keys.NumLock
    };

    public static List<Keys> Parse(string input)
    {
        var parts = input.Split('+', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        if (parts.Length == 0)
            throw new ArgumentException("请输入按键，例如 Ctrl+Shift+F。");

        var parsed = new List<Keys>();
        foreach (var part in parts)
        {
            Keys key;
            if (Aliases.TryGetValue(part, out var alias))
            {
                key = alias;
            }
            else if (part.Length == 1 && char.IsDigit(part[0]))
            {
                key = (Keys)((int)Keys.D0 + (part[0] - '0'));
            }
            else if (!Enum.TryParse(part, true, out key))
            {
                throw new ArgumentException($"无法识别按键：{part}");
            }

            key &= Keys.KeyCode;
            if (key == Keys.None)
                throw new ArgumentException($"无效按键：{part}");
            if (!parsed.Contains(key))
                parsed.Add(key);
        }

        if (!parsed.Any(k => !IsModifier(k)))
            throw new ArgumentException("组合键必须包含一个实际按键，例如 Ctrl+A。");

        var modifiers = parsed.Where(IsModifier).OrderBy(ModifierOrder);
        var normalKeys = parsed.Where(k => !IsModifier(k));
        return modifiers.Concat(normalKeys).ToList();
    }

    public static bool IsModifier(Keys key) =>
        key == Keys.ControlKey || key == Keys.ShiftKey || key == Keys.Menu;

    private static int ModifierOrder(Keys key) =>
        key == Keys.ControlKey ? 0 : key == Keys.ShiftKey ? 1 : 2;
}

internal static class NativeMethods
{
    internal const uint WM_KEYDOWN = 0x0100;
    internal const uint WM_KEYUP = 0x0101;
    internal const uint WM_SYSKEYDOWN = 0x0104;
    internal const uint WM_SYSKEYUP = 0x0105;
    internal const int WM_HOTKEY = 0x0312;
    internal const uint MOD_ALT = 0x0001;
    internal const uint MOD_CONTROL = 0x0002;
    internal const uint MOD_SHIFT = 0x0004;
    internal const uint MOD_NOREPEAT = 0x4000;
    internal const uint GA_ROOT = 2;

    [StructLayout(LayoutKind.Sequential)]
    internal struct POINT
    {
        public int X;
        public int Y;
    }

    [DllImport("user32.dll", EntryPoint = "WindowFromPoint")]
    internal static extern IntPtr WindowFromPoint(POINT point);

    [DllImport("user32.dll", EntryPoint = "GetAncestor")]
    internal static extern IntPtr GetAncestor(IntPtr hwnd, uint flags);

    [DllImport("user32.dll", EntryPoint = "IsWindow")]
    internal static extern bool IsWindow(IntPtr hwnd);

    [DllImport("user32.dll", EntryPoint = "GetWindowTextW", CharSet = CharSet.Unicode)]
    private static extern int GetWindowTextW(IntPtr hwnd, StringBuilder text, int maxCount);

    [DllImport("user32.dll", EntryPoint = "GetClassNameW", CharSet = CharSet.Unicode)]
    private static extern int GetClassNameW(IntPtr hwnd, StringBuilder text, int maxCount);

    [DllImport("user32.dll", EntryPoint = "GetWindowThreadProcessId")]
    internal static extern uint GetWindowThreadProcessId(IntPtr hwnd, out uint processId);

    [DllImport("user32.dll", EntryPoint = "MapVirtualKeyW")]
    internal static extern uint MapVirtualKey(uint code, uint mapType);

    [DllImport("user32.dll", EntryPoint = "PostMessageW", SetLastError = true)]
    internal static extern bool PostMessage(IntPtr hwnd, uint message, IntPtr wParam, IntPtr lParam);

    [DllImport("user32.dll", EntryPoint = "RegisterHotKey", SetLastError = true)]
    internal static extern bool RegisterHotKey(IntPtr hwnd, int id, uint modifiers, uint virtualKey);

    [DllImport("user32.dll", EntryPoint = "UnregisterHotKey")]
    internal static extern bool UnregisterHotKey(IntPtr hwnd, int id);

    internal static string GetWindowTitle(IntPtr hwnd)
    {
        var sb = new StringBuilder(512);
        GetWindowTextW(hwnd, sb, sb.Capacity);
        return sb.ToString();
    }

    internal static string GetWindowClass(IntPtr hwnd)
    {
        var sb = new StringBuilder(256);
        GetClassNameW(hwnd, sb, sb.Capacity);
        return sb.ToString();
    }
}

internal sealed class MainForm : Form
{
    private const int HotkeyId = 0x4718;
    private readonly List<TaskEntry> _tasks = new();
    private readonly DataGridView _grid = new();
    private readonly Label _targetInfo = new();
    private readonly TextBox _keyBox = new();
    private readonly ComboBox _modeBox = new();
    private readonly NumericUpDown _holdBox = new();
    private readonly NumericUpDown _intervalBox = new();
    private readonly TextBox _hotkeyBox = new();
    private IntPtr _selectedHwnd = IntPtr.Zero;
    private string _selectedTitle = "";
    private Keys _hotkeyKey = Keys.F8;
    private uint _hotkeyModifiers = NativeMethods.MOD_CONTROL | NativeMethods.MOD_ALT;
    private bool _capturingHotkey;
    private bool _hotkeyRegistered;

    private static string ConfigPath =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "SafeBackendKeyHelper", "tasks.json");

    public MainForm()
    {
        Text = "后台按键助手 - 安全重构版 v2.0";
        StartPosition = FormStartPosition.CenterScreen;
        MinimumSize = new Size(900, 580);
        Size = new Size(1080, 700);
        Font = new Font("Microsoft YaHei UI", 9F);

        var root = new TableLayoutPanel
        {
            Dock = DockStyle.Fill,
            ColumnCount = 1,
            RowCount = 4,
            Padding = new Padding(10)
        };
        root.RowStyles.Add(new RowStyle(SizeType.Absolute, 78));
        root.RowStyles.Add(new RowStyle(SizeType.Absolute, 112));
        root.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
        root.RowStyles.Add(new RowStyle(SizeType.Absolute, 100));
        Controls.Add(root);

        root.Controls.Add(BuildTargetGroup(), 0, 0);
        root.Controls.Add(BuildEditorGroup(), 0, 1);
        root.Controls.Add(BuildGrid(), 0, 2);
        root.Controls.Add(BuildControlGroup(), 0, 3);

        LoadConfig();
        Shown += (_, _) => ApplyHotkey();
        FormClosing += (_, _) =>
        {
            foreach (var item in _tasks)
            {
                item.Cts?.Cancel();
                if (item.KeysDown && NativeMethods.IsWindow(item.Hwnd))
                {
                    SendComboUp(item.Hwnd, item.Keys);
                    item.KeysDown = false;
                }
            }
            if (_hotkeyRegistered)
                NativeMethods.UnregisterHotKey(Handle, HotkeyId);
        };
    }

    private Control BuildTargetGroup()
    {
        var group = new GroupBox { Text = "目标窗口", Dock = DockStyle.Fill, Padding = new Padding(8) };
        var flow = new FlowLayoutPanel { Dock = DockStyle.Fill, WrapContents = false, AutoScroll = true };
        var select = new Button { Text = "拖动准星选择窗口", Width = 165, Height = 32 };
        select.Click += (_, _) => SelectTargetWindow();
        _targetInfo.AutoSize = true;
        _targetInfo.Text = "尚未选择窗口";
        _targetInfo.Margin = new Padding(12, 9, 4, 4);
        flow.Controls.Add(select);
        flow.Controls.Add(_targetInfo);
        group.Controls.Add(flow);
        return group;
    }

    private Control BuildEditorGroup()
    {
        var group = new GroupBox { Text = "添加按键任务", Dock = DockStyle.Fill, Padding = new Padding(8) };
        var flow = new FlowLayoutPanel { Dock = DockStyle.Fill, WrapContents = true, AutoScroll = true };

        flow.Controls.Add(new Label { Text = "按键（例如 Ctrl+A）", AutoSize = true, Margin = new Padding(4, 9, 2, 2) });
        _keyBox.Width = 150;
        _keyBox.Text = "F";
        flow.Controls.Add(_keyBox);

        flow.Controls.Add(new Label { Text = "方式", AutoSize = true, Margin = new Padding(10, 9, 2, 2) });
        _modeBox.DropDownStyle = ComboBoxStyle.DropDownList;
        _modeBox.Width = 125;
        _modeBox.Items.Add("点按循环");
        _modeBox.Items.Add("持续按住");
        _modeBox.SelectedIndex = 0;
        flow.Controls.Add(_modeBox);

        flow.Controls.Add(new Label { Text = "按下时长(ms)", AutoSize = true, Margin = new Padding(10, 9, 2, 2) });
        _holdBox.Minimum = 1;
        _holdBox.Maximum = 60000;
        _holdBox.Value = 50;
        _holdBox.Width = 78;
        flow.Controls.Add(_holdBox);

        flow.Controls.Add(new Label { Text = "间隔(ms)", AutoSize = true, Margin = new Padding(10, 9, 2, 2) });
        _intervalBox.Minimum = 10;
        _intervalBox.Maximum = 3600000;
        _intervalBox.Value = 1500;
        _intervalBox.Width = 90;
        flow.Controls.Add(_intervalBox);

        var add = new Button { Text = "添加任务", Width = 100, Height = 30, Margin = new Padding(12, 3, 3, 3) };
        add.Click += (_, _) => AddTask();
        flow.Controls.Add(add);

        group.Controls.Add(flow);
        return group;
    }

    private Control BuildGrid()
    {
        _grid.Dock = DockStyle.Fill;
        _grid.AllowUserToAddRows = false;
        _grid.AllowUserToDeleteRows = false;
        _grid.AllowUserToResizeRows = false;
        _grid.ReadOnly = true;
        _grid.MultiSelect = false;
        _grid.SelectionMode = DataGridViewSelectionMode.FullRowSelect;
        _grid.RowHeadersVisible = false;
        _grid.AutoSizeColumnsMode = DataGridViewAutoSizeColumnsMode.Fill;
        _grid.Columns.Add("target", "目标窗口");
        _grid.Columns.Add("keys", "按键");
        _grid.Columns.Add("mode", "方式");
        _grid.Columns.Add("hold", "按下时长(ms)");
        _grid.Columns.Add("interval", "间隔(ms)");
        _grid.Columns.Add("status", "状态");
        _grid.Columns["target"]!.FillWeight = 190;
        _grid.Columns["keys"]!.FillWeight = 90;
        _grid.Columns["status"]!.FillWeight = 100;
        return _grid;
    }

    private Control BuildControlGroup()
    {
        var group = new GroupBox { Text = "任务控制与全局快捷键", Dock = DockStyle.Fill, Padding = new Padding(8) };
        var panel = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 1, RowCount = 2 };
        panel.RowStyles.Add(new RowStyle(SizeType.Percent, 55));
        panel.RowStyles.Add(new RowStyle(SizeType.Percent, 45));

        var actions = new FlowLayoutPanel { Dock = DockStyle.Fill, WrapContents = false, AutoScroll = true };
        AddButton(actions, "启动选中", StartSelected);
        AddButton(actions, "停止选中", StopSelected);
        AddButton(actions, "启动全部", StartAll);
        AddButton(actions, "停止全部", StopAll);
        AddButton(actions, "绑定选中任务", BindSelectedTask);
        AddButton(actions, "删除选中", DeleteSelected);
        AddButton(actions, "保存配置", SaveConfig);

        var hotkeys = new FlowLayoutPanel { Dock = DockStyle.Fill, WrapContents = false, AutoScroll = true };
        hotkeys.Controls.Add(new Label { Text = "全局启停快捷键", AutoSize = true, Margin = new Padding(4, 8, 2, 2) });
        _hotkeyBox.ReadOnly = true;
        _hotkeyBox.Width = 130;
        _hotkeyBox.Text = "Ctrl+Alt+F8";
        _hotkeyBox.KeyDown += HotkeyBoxKeyDown;
        hotkeys.Controls.Add(_hotkeyBox);
        AddButton(hotkeys, "录制快捷键", () =>
        {
            _capturingHotkey = true;
            _hotkeyBox.Text = "请按组合键…";
            _hotkeyBox.Focus();
        });
        AddButton(hotkeys, "应用快捷键", ApplyHotkey);
        hotkeys.Controls.Add(new Label
        {
            Text = "提示：PostMessage 投递成功不代表游戏一定处理；不支持绕过反作弊。",
            AutoSize = true,
            ForeColor = Color.DimGray,
            Margin = new Padding(12, 8, 2, 2)
        });

        panel.Controls.Add(actions, 0, 0);
        panel.Controls.Add(hotkeys, 0, 1);
        group.Controls.Add(panel);
        return group;
    }

    private static void AddButton(FlowLayoutPanel panel, string text, Action action)
    {
        var button = new Button { Text = text, AutoSize = true, Height = 28, Margin = new Padding(3) };
        button.Click += (_, _) => action();
        panel.Controls.Add(button);
    }

    private void SelectTargetWindow()
    {
        using var selector = new DragSelector();
        if (selector.ShowDialog(this) != DialogResult.OK)
            return;

        var point = new NativeMethods.POINT { X = selector.ScreenPoint.X, Y = selector.ScreenPoint.Y };
        var hit = NativeMethods.WindowFromPoint(point);
        if (hit == IntPtr.Zero)
        {
            MessageBox.Show(this, "没有找到窗口，请重新选择。", "窗口选择", MessageBoxButtons.OK, MessageBoxIcon.Warning);
            return;
        }

        var root = NativeMethods.GetAncestor(hit, NativeMethods.GA_ROOT);
        if (root == Handle || hit == Handle)
        {
            MessageBox.Show(this, "不能选择按键助手自身。", "窗口选择", MessageBoxButtons.OK, MessageBoxIcon.Warning);
            return;
        }

        _selectedHwnd = hit;
        var titleHwnd = root != IntPtr.Zero ? root : hit;
        _selectedTitle = NativeMethods.GetWindowTitle(titleHwnd);
        if (string.IsNullOrWhiteSpace(_selectedTitle))
            _selectedTitle = NativeMethods.GetWindowClass(hit);

        uint pid;
        NativeMethods.GetWindowThreadProcessId(hit, out pid);
        _targetInfo.Text = $"{_selectedTitle} | HWND 0x{hit.ToInt64():X} | PID {pid}";
    }

    private void AddTask()
    {
        if (_selectedHwnd == IntPtr.Zero || !NativeMethods.IsWindow(_selectedHwnd))
        {
            MessageBox.Show(this, "请先使用准星选择目标窗口。", "添加任务", MessageBoxButtons.OK, MessageBoxIcon.Information);
            return;
        }

        try
        {
            var keys = KeyParser.Parse(_keyBox.Text);
            var mode = _modeBox.SelectedIndex == 1 ? TaskMode.HoldUntilStopped : TaskMode.TapLoop;
            var item = new TaskEntry
            {
                Hwnd = _selectedHwnd,
                TargetTitle = _selectedTitle,
                KeyText = _keyBox.Text.Trim(),
                Keys = keys,
                Mode = mode,
                HoldMs = (int)_holdBox.Value,
                IntervalMs = (int)_intervalBox.Value
            };
            AddGridRow(item, "等待");
            _tasks.Add(item);
            SaveConfig();
        }
        catch (Exception ex)
        {
            MessageBox.Show(this, ex.Message, "按键格式错误", MessageBoxButtons.OK, MessageBoxIcon.Warning);
        }
    }

    private void AddGridRow(TaskEntry item, string status)
    {
        int index = _grid.Rows.Add(
            string.IsNullOrWhiteSpace(item.TargetTitle) ? "需要重新选择窗口" : item.TargetTitle,
            item.KeyText,
            item.Mode == TaskMode.TapLoop ? "点按循环" : "持续按住",
            item.HoldMs,
            item.IntervalMs,
            status);
        item.Row = _grid.Rows[index];
        item.Row.Tag = item;
    }

    private TaskEntry? SelectedTask() => _grid.CurrentRow?.Tag as TaskEntry;

    private void BindSelectedTask()
    {
        var item = SelectedTask();
        if (item == null || _selectedHwnd == IntPtr.Zero || !NativeMethods.IsWindow(_selectedHwnd))
            return;
        if (item.Cts != null)
        {
            MessageBox.Show(this, "请先停止任务，再重新绑定窗口。");
            return;
        }

        item.Hwnd = _selectedHwnd;
        item.TargetTitle = _selectedTitle;
        UpdateRow(item);
        SetStatus(item, "等待");
        SaveConfig();
    }

    private void DeleteSelected()
    {
        var item = SelectedTask();
        if (item == null) return;
        StopTask(item);
        _tasks.Remove(item);
        if (item.Row != null)
            _grid.Rows.Remove(item.Row);
        SaveConfig();
    }

    private void StartSelected()
    {
        var item = SelectedTask();
        if (item != null) StartTask(item);
    }

    private void StopSelected()
    {
        var item = SelectedTask();
        if (item != null) StopTask(item);
    }

    private void StartAll()
    {
        foreach (var item in _tasks.ToArray())
            StartTask(item);
    }

    private void StopAll()
    {
        foreach (var item in _tasks.ToArray())
            StopTask(item);
    }

    private void ToggleAll()
    {
        if (_tasks.Any(t => t.Cts != null))
            StopAll();
        else
            StartAll();
    }

    private void StartTask(TaskEntry item)
    {
        if (item.Cts != null) return;
        if (item.Hwnd == IntPtr.Zero || !NativeMethods.IsWindow(item.Hwnd))
        {
            SetStatus(item, "需要重新选择窗口");
            return;
        }

        var cts = new CancellationTokenSource();
        item.Cts = cts;
        SetStatus(item, "启动中");
        _ = Task.Run(() => RunTaskAsync(item, cts.Token));
    }

    private void StopTask(TaskEntry item)
    {
        if (item.Cts == null) return;
        SetStatus(item, "正在停止");
        item.Cts.Cancel();
    }

    private async Task RunTaskAsync(TaskEntry item, CancellationToken token)
    {
        string endStatus = "已停止";
        try
        {
            if (item.Mode == TaskMode.HoldUntilStopped)
            {
                if (!NativeMethods.IsWindow(item.Hwnd))
                {
                    endStatus = "目标窗口失效";
                    return;
                }
                if (!SendComboDown(item.Hwnd, item.Keys, out var error))
                {
                    endStatus = "发送失败：" + error;
                    return;
                }
                item.KeysDown = true;
                SetStatus(item, "按住中");
                await Task.Delay(Timeout.Infinite, token);
            }
            else
            {
                while (true)
                {
                    token.ThrowIfCancellationRequested();
                    if (!NativeMethods.IsWindow(item.Hwnd))
                    {
                        endStatus = "目标窗口失效";
                        break;
                    }
                    if (!SendComboDown(item.Hwnd, item.Keys, out var error))
                    {
                        endStatus = "发送失败：" + error;
                        break;
                    }

                    item.KeysDown = true;
                    try
                    {
                        await Task.Delay(item.HoldMs, token);
                    }
                    finally
                    {
                        if (item.KeysDown)
                        {
                            if (!SendComboUp(item.Hwnd, item.Keys))
                                endStatus = "按键释放失败";
                            item.KeysDown = false;
                        }
                    }

                    int wait = Math.Max(0, item.IntervalMs - item.HoldMs);
                    if (wait > 0)
                        await Task.Delay(wait, token);
                }
            }
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception ex)
        {
            endStatus = "异常：" + ex.Message;
        }
        finally
        {
            if (item.KeysDown)
            {
                if (NativeMethods.IsWindow(item.Hwnd))
                    SendComboUp(item.Hwnd, item.Keys);
                item.KeysDown = false;
            }

            var old = item.Cts;
            item.Cts = null;
            old?.Dispose();
            SetStatus(item, endStatus);
        }
    }

    private bool SendComboDown(IntPtr hwnd, List<Keys> keys, out string error)
    {
        error = "";
        var sent = new List<Keys>();
        bool altActive = false;

        foreach (var key in keys)
        {
            bool isAlt = key == Keys.Menu;
            bool systemKey = isAlt || (altActive && !KeyParser.IsModifier(key));
            if (!PostKey(hwnd, key, keyUp: false, systemKey, out error))
            {
                ReleasePartial(hwnd, sent);
                return false;
            }
            sent.Add(key);
            if (isAlt) altActive = true;
        }
        return true;
    }

    private void ReleasePartial(IntPtr hwnd, List<Keys> sent)
    {
        bool altActive = sent.Contains(Keys.Menu);
        for (int i = sent.Count - 1; i >= 0; i--)
        {
            var key = sent[i];
            bool isAlt = key == Keys.Menu;
            bool systemKey = isAlt || (altActive && !KeyParser.IsModifier(key));
            PostKey(hwnd, key, keyUp: true, systemKey, out _);
            if (isAlt) altActive = false;
        }
    }

    private bool SendComboUp(IntPtr hwnd, List<Keys> keys)
    {
        bool ok = true;
        bool altActive = keys.Contains(Keys.Menu);
        for (int i = keys.Count - 1; i >= 0; i--)
        {
            var key = keys[i];
            bool isAlt = key == Keys.Menu;
            bool systemKey = isAlt || (altActive && !KeyParser.IsModifier(key));
            if (!PostKey(hwnd, key, keyUp: true, systemKey, out _))
                ok = false;
            if (isAlt) altActive = false;
        }
        return ok;
    }

    private static bool PostKey(IntPtr hwnd, Keys key, bool keyUp, bool systemKey, out string error)
    {
        uint vk = (uint)key;
        uint scan = NativeMethods.MapVirtualKey(vk, 0);
        long lParam = 1L | ((long)(scan & 0xFF) << 16);
        if (IsExtendedKey(key))
            lParam |= 1L << 24;
        if (keyUp)
            lParam |= (1L << 30) | (1L << 31);

        uint message = systemKey
            ? (keyUp ? NativeMethods.WM_SYSKEYUP : NativeMethods.WM_SYSKEYDOWN)
            : (keyUp ? NativeMethods.WM_KEYUP : NativeMethods.WM_KEYDOWN);

        bool success = NativeMethods.PostMessage(hwnd, message, (IntPtr)(int)vk, (IntPtr)lParam);
        error = success ? "" : $"Windows 错误码 {Marshal.GetLastWin32Error()}";
        return success;
    }

    private static bool IsExtendedKey(Keys key) =>
        key == Keys.RControlKey || key == Keys.RMenu ||
        key == Keys.Insert || key == Keys.Delete || key == Keys.Home ||
        key == Keys.End || key == Keys.PageUp || key == Keys.PageDown ||
        key == Keys.Left || key == Keys.Right || key == Keys.Up || key == Keys.Down ||
        key == Keys.NumLock || key == Keys.Divide || key == Keys.Snapshot ||
        key == Keys.LWin || key == Keys.RWin || key == Keys.Apps;

    private void SetStatus(TaskEntry item, string status)
    {
        if (IsDisposed) return;
        if (InvokeRequired)
        {
            try { BeginInvoke(new Action(() => SetStatus(item, status))); } catch { }
            return;
        }
        var ownerGrid = item.Row?.DataGridView;
        if (ownerGrid != null && !ownerGrid.IsDisposed)
            item.Row!.Cells["status"].Value = status;
    }

    private void UpdateRow(TaskEntry item)
    {
        if (item.Row == null) return;
        item.Row.Cells["target"].Value = item.TargetTitle;
    }

    private void HotkeyBoxKeyDown(object? sender, KeyEventArgs e)
    {
        if (!_capturingHotkey) return;
        if (e.KeyCode == Keys.Escape)
        {
            _capturingHotkey = false;
            _hotkeyBox.Text = FormatHotkey();
            e.SuppressKeyPress = true;
            return;
        }
        if (e.KeyCode == Keys.ControlKey || e.KeyCode == Keys.ShiftKey || e.KeyCode == Keys.Menu)
            return;

        _hotkeyKey = e.KeyCode;
        _hotkeyModifiers = 0;
        if (e.Control) _hotkeyModifiers |= NativeMethods.MOD_CONTROL;
        if (e.Shift) _hotkeyModifiers |= NativeMethods.MOD_SHIFT;
        if (e.Alt) _hotkeyModifiers |= NativeMethods.MOD_ALT;
        _hotkeyBox.Text = FormatHotkey();
        _capturingHotkey = false;
        e.Handled = true;
        e.SuppressKeyPress = true;
    }

    private string FormatHotkey()
    {
        var parts = new List<string>();
        if ((_hotkeyModifiers & NativeMethods.MOD_CONTROL) != 0) parts.Add("Ctrl");
        if ((_hotkeyModifiers & NativeMethods.MOD_SHIFT) != 0) parts.Add("Shift");
        if ((_hotkeyModifiers & NativeMethods.MOD_ALT) != 0) parts.Add("Alt");
        parts.Add(_hotkeyKey.ToString());
        return string.Join("+", parts);
    }

    private void ApplyHotkey()
    {
        if (!IsHandleCreated) return;
        if (_hotkeyRegistered)
        {
            NativeMethods.UnregisterHotKey(Handle, HotkeyId);
            _hotkeyRegistered = false;
        }

        uint mods = _hotkeyModifiers | NativeMethods.MOD_NOREPEAT;
        _hotkeyRegistered = NativeMethods.RegisterHotKey(Handle, HotkeyId, mods, (uint)_hotkeyKey);
        if (!_hotkeyRegistered)
            MessageBox.Show(this, $"快捷键注册失败，可能已被其他程序占用。错误码：{Marshal.GetLastWin32Error()}",
                "快捷键", MessageBoxButtons.OK, MessageBoxIcon.Warning);
        else
            _hotkeyBox.Text = FormatHotkey();
    }

    protected override void WndProc(ref Message m)
    {
        if (m.Msg == NativeMethods.WM_HOTKEY && m.WParam.ToInt32() == HotkeyId)
            ToggleAll();
        base.WndProc(ref m);
    }

    private void SaveConfig()
    {
        try
        {
            var folder = Path.GetDirectoryName(ConfigPath)!;
            Directory.CreateDirectory(folder);
            var saved = _tasks.Select(t => new SavedTask
            {
                TargetTitle = t.TargetTitle,
                KeyText = t.KeyText,
                Mode = t.Mode.ToString(),
                HoldMs = t.HoldMs,
                IntervalMs = t.IntervalMs
            }).ToList();
            File.WriteAllText(ConfigPath, JsonSerializer.Serialize(saved, new JsonSerializerOptions { WriteIndented = true }));
        }
        catch (Exception ex)
        {
            MessageBox.Show(this, "保存配置失败：" + ex.Message, "配置", MessageBoxButtons.OK, MessageBoxIcon.Warning);
        }
    }

    private void LoadConfig()
    {
        if (!File.Exists(ConfigPath)) return;
        try
        {
            var saved = JsonSerializer.Deserialize<List<SavedTask>>(File.ReadAllText(ConfigPath)) ?? new();
            foreach (var s in saved)
            {
                try
                {
                    var item = new TaskEntry
                    {
                        Hwnd = IntPtr.Zero,
                        TargetTitle = s.TargetTitle,
                        KeyText = s.KeyText,
                        Keys = KeyParser.Parse(s.KeyText),
                        Mode = Enum.TryParse<TaskMode>(s.Mode, out var mode) ? mode : TaskMode.TapLoop,
                        HoldMs = Math.Clamp(s.HoldMs, 1, 60000),
                        IntervalMs = Math.Clamp(s.IntervalMs, 10, 3600000)
                    };
                    _tasks.Add(item);
                    AddGridRow(item, "需要重新选择窗口");
                }
                catch { }
            }
        }
        catch (Exception ex)
        {
            MessageBox.Show(this, "读取配置失败：" + ex.Message, "配置", MessageBoxButtons.OK, MessageBoxIcon.Warning);
        }
    }
}

internal sealed class DragSelector : Form
{
    private bool _pressed;
    public Point ScreenPoint { get; private set; }

    public DragSelector()
    {
        FormBorderStyle = FormBorderStyle.None;
        StartPosition = FormStartPosition.Manual;
        Bounds = SystemInformation.VirtualScreen;
        TopMost = true;
        ShowInTaskbar = false;
        BackColor = Color.FromArgb(30, 55, 75);
        Opacity = 0.32;
        Cursor = Cursors.Cross;
        KeyPreview = true;

        var instruction = new Label
        {
            AutoSize = true,
            Text = "按住鼠标左键拖到目标窗口，再松开完成选择；按 Esc 取消",
            ForeColor = Color.White,
            BackColor = Color.FromArgb(210, 20, 35, 50),
            Padding = new Padding(12),
            Location = new Point(20, 20)
        };
        Controls.Add(instruction);

        MouseDown += (_, _) => _pressed = true;
        MouseUp += (_, _) =>
        {
            if (!_pressed) return;
            ScreenPoint = Cursor.Position;
            DialogResult = DialogResult.OK;
            Close();
        };
        KeyDown += (_, e) =>
        {
            if (e.KeyCode == Keys.Escape)
            {
                DialogResult = DialogResult.Cancel;
                Close();
            }
        };
    }
}
