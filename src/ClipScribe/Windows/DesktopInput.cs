using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Input;
using WpfKey = System.Windows.Input.Key;
using System.Windows.Interop;
using System.Windows.Threading;

namespace ClipScribe.Windows;

internal readonly record struct Target(nint Window, nint Focus, uint ProcessId, string App, string? Field = null)
{
    public bool IsCurrent
    {
        get
        {
            var current = DesktopInput.Foreground();
            return Window != 0 && current.Window == Window && current.Focus == Focus && current.ProcessId == ProcessId;
        }
    }
}

internal static class DesktopInput
{
    public static Target Foreground()
    {
        var window = GetForegroundWindow();
        if (window == 0) return default;
        var thread = GetWindowThreadProcessId(window, out var pid);
        var info = new GuiThreadInfo { Size = Marshal.SizeOf<GuiThreadInfo>() };
        var focus = GetGUIThreadInfo(thread, ref info) ? info.Focus : 0;
        try
        {
            using var process = Process.GetProcessById((int)pid);
            return new Target(window, focus, pid, process.ProcessName);
        }
        catch (Exception e) when (e is ArgumentException or InvalidOperationException or Win32Exception)
        { return new Target(window, focus, pid, ""); }
    }

    public static bool Chord(ushort key)
    {
        if (ChordKeysAreDown(key)) return false;
        Input[] events = [Input.Key(0x11, false), Input.Key(key, false), Input.Key(key, true), Input.Key(0x11, true)];
        var sent = SendInput((uint)events.Length, events, Marshal.SizeOf<Input>());
        if (sent is > 0 and < 4)
        {
            Input[] release = sent == 2 ? [Input.Key(key, true), Input.Key(0x11, true)] : [Input.Key(0x11, true)];
            SendInput((uint)release.Length, release, Marshal.SizeOf<Input>());
        }
        return sent == events.Length;
    }

    public static bool ChordKeysAreDown(ushort key) =>
        IsDown(key) || IsDown(0x10) || IsDown(0x11) || IsDown(0x12) || IsDown(0x5b) || IsDown(0x5c);

    public static bool IsDown(int key) => (GetAsyncKeyState(key) & 0x8000) != 0;

    [StructLayout(LayoutKind.Sequential)]
    private struct GuiThreadInfo
    {
        public int Size;
        public uint Flags;
        public nint Active, Focus, Capture, MenuOwner, MoveSize, Caret;
        public int Left, Top, Right, Bottom;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct Input
    {
        public int Type;
        public InputData Data;

        public static Input Key(ushort key, bool up) => new()
        {
            Type = 1,
            Data = new InputData { Keyboard = new KeyboardInput { Key = key, Flags = up ? 2u : 0u } }
        };
    }

    [StructLayout(LayoutKind.Explicit)]
    private struct InputData
    {
        [FieldOffset(0)] public KeyboardInput Keyboard;
        [FieldOffset(0)] public MouseInput Mouse;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct KeyboardInput
    {
        public ushort Key, Scan;
        public uint Flags, Time;
        public nint ExtraInfo;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct MouseInput
    {
        public int X, Y;
        public uint Data, Flags, Time;
        public nint ExtraInfo;
    }

    [DllImport("user32.dll")] private static extern nint GetForegroundWindow();
    [DllImport("user32.dll")] private static extern uint GetWindowThreadProcessId(nint window, out uint process);
    [DllImport("user32.dll")] private static extern bool GetGUIThreadInfo(uint thread, ref GuiThreadInfo info);
    [DllImport("user32.dll")] private static extern short GetAsyncKeyState(int key);
    [DllImport("user32.dll", SetLastError = true)] private static extern uint SendInput(uint count, Input[] inputs, int size);
}

internal readonly record struct Shortcut(uint Modifiers, uint Key)
{
    public static Shortcut Parse(string value)
    {
        var parts = value.Split('+', StringSplitOptions.TrimEntries);
        uint modifiers = 0;
        foreach (var part in parts.SkipLast(1))
        {
            var code = part.ToUpperInvariant() switch
            {
                "ALT" => 1u, "CTRL" or "CONTROL" => 2u, "SHIFT" => 4u, "WIN" or "WINDOWS" => 8u,
                _ => throw new FormatException($"Unknown modifier in “{value}”.")
            };
            if ((modifiers & code) != 0) throw new FormatException($"Repeated modifier in “{value}”.");
            modifiers |= code;
        }

        var last = parts[^1];
        if (last is { Length: 1 } && char.IsAsciiDigit(last[0])) last = "D" + last;
        if (last.Equals("Esc", StringComparison.OrdinalIgnoreCase)) last = "Escape";
        if (!Enum.TryParse<WpfKey>(last, true, out var key) || !Enum.IsDefined(key) ||
            key is WpfKey.None or WpfKey.Escape or WpfKey.F12 or WpfKey.LeftCtrl or WpfKey.RightCtrl or WpfKey.LeftAlt or WpfKey.RightAlt
            or WpfKey.LeftShift or WpfKey.RightShift or WpfKey.LWin or WpfKey.RWin)
            throw new FormatException($"Choose a valid key for “{value}”. Escape and F12 are reserved.");
        var virtualKey = KeyInterop.VirtualKeyFromKey(key);
        if (virtualKey == 0 || modifiers == 0 && key is not (>= WpfKey.F1 and <= WpfKey.F24))
            throw new FormatException("Use a modifier with the shortcut, for example Ctrl+Alt+Space.");
        return new Shortcut(modifiers, (uint)virtualKey);
    }

    public bool AnyKeyIsDown => DesktopInput.IsDown((int)Key) ||
        (Modifiers & 1) != 0 && DesktopInput.IsDown(0x12) ||
        (Modifiers & 2) != 0 && DesktopInput.IsDown(0x11) ||
        (Modifiers & 4) != 0 && DesktopInput.IsDown(0x10) ||
        (Modifiers & 8) != 0 && (DesktopInput.IsDown(0x5b) || DesktopInput.IsDown(0x5c));
}

internal sealed class GlobalShortcuts : IDisposable
{
    private const int EscapeId = 0x3ffe;
    private const uint NoRepeat = 0x4000;
    private readonly HwndSource window = new(new HwndSourceParameters("ClipScribe shortcuts") { ParentWindow = new nint(-3) });
    private readonly Dictionary<Shortcut, (int Id, string Command)> registered = [];
    private readonly DispatcherTimer releaseTimer = new() { Interval = TimeSpan.FromMilliseconds(15) };
    private int nextId = 1;
    private Shortcut? watched;
    private long pressTime;
    private bool escapeRegistered;
    public event Action<string, Shortcut>? Pressed;
    public event Action<TimeSpan>? Released;

    public GlobalShortcuts()
    {
        window.AddHook(ProcessMessage);
        releaseTimer.Tick += (_, _) =>
        {
            if (watched is not { } shortcut || DesktopInput.IsDown((int)shortcut.Key)) return;
            StopWatching();
            Released?.Invoke(Stopwatch.GetElapsedTime(pressTime));
        };
    }

    public void Configure(IEnumerable<(string Command, string Chord)> requested)
    {
        var next = new Dictionary<Shortcut, string>();
        foreach (var (command, chord) in requested)
        {
            if (string.IsNullOrWhiteSpace(chord)) continue;
            if (!next.TryAdd(Shortcut.Parse(chord), command))
                throw new FormatException($"“{chord}” is assigned to more than one action.");
        }

        var added = new Dictionary<Shortcut, (int Id, string Command)>();
        try
        {
            foreach (var (shortcut, command) in next.Where(pair => !registered.ContainsKey(pair.Key)))
            {
                var id = nextId++;
                if (id >= EscapeId) { nextId = 1; id = nextId++; }
                while (registered.Values.Any(item => item.Id == id) || added.Values.Any(item => item.Id == id)) id = nextId++;
                if (!RegisterHotKey(window.Handle, id, shortcut.Modifiers | NoRepeat, shortcut.Key))
                    throw new InvalidOperationException($"Windows could not register the shortcut for {command}. Choose another combination.");
                added.Add(shortcut, (id, command));
            }
        }
        catch
        {
            foreach (var item in added.Values) UnregisterHotKey(window.Handle, item.Id);
            throw;
        }

        foreach (var (key, item) in registered.ToArray())
        {
            if (next.TryGetValue(key, out var command)) registered[key] = (item.Id, command);
            else
            {
                UnregisterHotKey(window.Handle, item.Id);
                registered.Remove(key);
            }
        }
        foreach (var item in added) registered.Add(item.Key, item.Value);
    }

    public void WatchRelease(Shortcut shortcut)
    {
        pressTime = Stopwatch.GetTimestamp();
        watched = shortcut;
        releaseTimer.Start();
    }

    public void StopWatching()
    {
        watched = null;
        releaseTimer.Stop();
    }

    public void SetEscape(bool enable)
    {
        if (enable == escapeRegistered) return;
        if (enable) escapeRegistered = RegisterHotKey(window.Handle, EscapeId, NoRepeat, 0x1b);
        else
        {
            UnregisterHotKey(window.Handle, EscapeId);
            escapeRegistered = false;
        }
    }

    private nint ProcessMessage(nint hwnd, int message, nint wParam, nint lParam, ref bool handled)
    {
        if (message != 0x0312) return 0;
        handled = true;
        if (wParam == EscapeId) Pressed?.Invoke("Cancel", default);
        else
        {
            foreach (var (key, item) in registered)
                if (item.Id == wParam) { Pressed?.Invoke(item.Command, key); break; }
        }
        return 0;
    }

    public void Dispose()
    {
        StopWatching();
        SetEscape(false);
        foreach (var item in registered.Values) UnregisterHotKey(window.Handle, item.Id);
        window.Dispose();
    }

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool RegisterHotKey(nint window, int id, uint modifiers, uint key);
    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool UnregisterHotKey(nint window, int id);
}
