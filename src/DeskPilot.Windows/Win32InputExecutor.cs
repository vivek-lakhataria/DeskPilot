using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using DeskPilot.Core;

namespace DeskPilot.Windows;

public sealed class Win32InputExecutor : IInputExecutor
{
    /// <summary>
    /// Tag placed in every injected event's dwExtraInfo so the kill-switch hook
    /// can tell agent key presses apart from the user's own. Same value as
    /// Freefall's clients.
    /// </summary>
    public const long EventTag = 0x05C7D1FE;

    private const int SM_XVIRTUALSCREEN = 76;
    private const int SM_YVIRTUALSCREEN = 77;
    private const int SM_CXVIRTUALSCREEN = 78;
    private const int SM_CYVIRTUALSCREEN = 79;

    private const uint INPUT_MOUSE = 0;
    private const uint INPUT_KEYBOARD = 1;

    private const uint MOUSEEVENTF_MOVE = 0x0001;
    private const uint MOUSEEVENTF_LEFTDOWN = 0x0002;
    private const uint MOUSEEVENTF_LEFTUP = 0x0004;
    private const uint MOUSEEVENTF_RIGHTDOWN = 0x0008;
    private const uint MOUSEEVENTF_RIGHTUP = 0x0010;
    private const uint MOUSEEVENTF_MIDDLEDOWN = 0x0020;
    private const uint MOUSEEVENTF_MIDDLEUP = 0x0040;
    private const uint MOUSEEVENTF_WHEEL = 0x0800;
    private const uint MOUSEEVENTF_VIRTUALDESK = 0x4000;
    private const uint MOUSEEVENTF_ABSOLUTE = 0x8000;

    private const uint KEYEVENTF_EXTENDEDKEY = 0x0001;
    private const uint KEYEVENTF_KEYUP = 0x0002;
    private const uint KEYEVENTF_UNICODE = 0x0004;

    private const ushort VK_SHIFT = 0x10;
    private const ushort VK_CONTROL = 0x11;
    private const ushort VK_MENU = 0x12;
    private const ushort VK_LWIN = 0x5B;
    private const ushort VK_RWIN = 0x5C;

    private const ushort VK_RETURN = 0x0D;
    private const ushort VK_TAB = 0x09;

    private const int SW_RESTORE = 9;

    /// <summary>
    /// Pause between typed characters. Freefall found that Windows 11 Notepad
    /// drops or repeats characters when Unicode input is sent in bursts; one
    /// character per SendInput call with ~15 ms between characters was exact.
    /// </summary>
    public const int TypeGapMilliseconds = 15;

    private const int UserModifierReleaseWaitMs = 600;

    private static readonly IntPtr TagPointer = new(EventTag);

    private static readonly ushort[] ModifierVirtualKeys =
    [
        VK_SHIFT, VK_CONTROL, VK_MENU, VK_LWIN, VK_RWIN
    ];

    private long _takeoverCount;

    // App launched most recently; used to refuse typing if the user switched
    // away before the agent's next keyboard action, and for re-checking focus.
    private IntPtr _focusTargetWindow;
    private uint _focusTargetPid;
    private string[] _focusProcessNames = [];
    private bool _focusIsCalculator;
    private bool _agentActedSinceLaunch;

    public long TakeoverCount => Interlocked.Read(ref _takeoverCount);

    public ScreenPoint? GetPointerPosition()
    {
        return GetCursorPos(out POINT point) ? new ScreenPoint(point.X, point.Y) : null;
    }

    public string? GetForegroundAppName()
    {
        var hwnd = GetForegroundWindow();
        if (hwnd == IntPtr.Zero)
            return null;

        _ = GetWindowThreadProcessId(hwnd, out uint pid);
        if (pid == 0)
            return null;

        try
        {
            using var process = Process.GetProcessById((int)pid);
            return process.ProcessName.ToLowerInvariant();
        }
        catch
        {
            return null;
        }
    }

    public static (int Left, int Top, int Width, int Height) GetVirtualScreenBounds() => (
        GetSystemMetrics(SM_XVIRTUALSCREEN),
        GetSystemMetrics(SM_YVIRTUALSCREEN),
        GetSystemMetrics(SM_CXVIRTUALSCREEN),
        GetSystemMetrics(SM_CYVIRTUALSCREEN));

    public async Task ExecuteAsync(AgentCommand command, CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();

        switch (command)
        {
            case ClickCommand c:
                _agentActedSinceLaunch = true;
                Click(c.X, c.Y, c.Button, c.Count);
                break;
            case MoveCommand m:
                _agentActedSinceLaunch = true;
                MoveTo(m.X, m.Y);
                break;
            case DragCommand d:
                _agentActedSinceLaunch = true;
                await DragAsync(d, ct);
                break;
            case TypeCommand t:
                await TypeTextAsync(t.Text, ct);
                break;
            case PressCommand p:
                _agentActedSinceLaunch = true;
                PressKeys(p.Keys);
                break;
            case LaunchCommand l:
                await LaunchAsync(l.Application, ct);
                break;
            case ScrollCommand s:
                _agentActedSinceLaunch = true;
                Scroll(s.DeltaY, s.X, s.Y, s.DeltaX);
                break;
            case WaitCommand w:
                await Task.Delay(w.Milliseconds, ct);
                break;
        }
    }

    public void MoveTo(int screenX, int screenY)
    {
        var bounds = GetVirtualScreenBounds();
        SendInputs([MoveInput(screenX, screenY, bounds)]);
    }

    public void Click(int screenX, int screenY, string button = "left", int count = 1)
    {
        var bounds = GetVirtualScreenBounds();

        uint downFlag;
        uint upFlag;
        switch (button.ToLowerInvariant())
        {
            case "right":
                downFlag = MOUSEEVENTF_RIGHTDOWN;
                upFlag = MOUSEEVENTF_RIGHTUP;
                break;
            case "middle":
                downFlag = MOUSEEVENTF_MIDDLEDOWN;
                upFlag = MOUSEEVENTF_MIDDLEUP;
                break;
            default:
                downFlag = MOUSEEVENTF_LEFTDOWN;
                upFlag = MOUSEEVENTF_LEFTUP;
                break;
        }

        int clicks = Math.Clamp(count, 1, 3);
        var move = MoveInput(screenX, screenY, bounds);

        for (int i = 0; i < clicks; i++)
        {
            if (i > 0)
                Thread.Sleep(80);

            INPUT[] inputs = i == 0
                ? [move, ButtonInput(downFlag), ButtonInput(upFlag)]
                : [ButtonInput(downFlag), ButtonInput(upFlag)];
            SendInputs(inputs);
        }
    }

    public void Scroll(int wheelDelta, int? screenX = null, int? screenY = null, int horizontalDelta = 0)
    {
        if (wheelDelta == 0 && horizontalDelta == 0)
            return;

        var inputs = new List<INPUT>(3);
        if (screenX is int x && screenY is int y)
            inputs.Add(MoveInput(x, y, GetVirtualScreenBounds()));

        if (wheelDelta != 0)
            inputs.Add(MouseInput(0, 0, unchecked((uint)wheelDelta), MOUSEEVENTF_WHEEL));
        if (horizontalDelta != 0)
            inputs.Add(MouseInput(0, 0, unchecked((uint)horizontalDelta), 0x01000 /* MOUSEEVENTF_HWHEEL */));

        SendInputs(inputs.ToArray());
    }

    public async Task DragAsync(DragCommand drag, CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();

        uint downFlag;
        uint upFlag;
        switch (drag.Button.ToLowerInvariant())
        {
            case "right":
                downFlag = MOUSEEVENTF_RIGHTDOWN;
                upFlag = MOUSEEVENTF_RIGHTUP;
                break;
            case "middle":
                downFlag = MOUSEEVENTF_MIDDLEDOWN;
                upFlag = MOUSEEVENTF_MIDDLEUP;
                break;
            default:
                downFlag = MOUSEEVENTF_LEFTDOWN;
                upFlag = MOUSEEVENTF_LEFTUP;
                break;
        }

        var bounds = GetVirtualScreenBounds();
        SendInputs([MoveInput(drag.X1, drag.Y1, bounds)]);
        await Task.Delay(30, ct);

        SendInputs([ButtonInput(downFlag)]);
        try
        {
            const int steps = 12;
            for (int step = 1; step <= steps; step++)
            {
                ct.ThrowIfCancellationRequested();
                double t = step / (double)steps;
                int x = (int)Math.Round(drag.X1 + (drag.X2 - drag.X1) * t);
                int y = (int)Math.Round(drag.Y1 + (drag.Y2 - drag.Y1) * t);
                SendInputs([MoveInput(x, y, bounds)]);
                await Task.Delay(15, ct);
            }
        }
        finally
        {
            // Always release the button, even when cancelled mid-drag.
            SendInputs([ButtonInput(upFlag)]);
        }
    }

    public async Task TypeTextAsync(string text, CancellationToken ct = default)
    {
        if (string.IsNullOrEmpty(text))
            return;

        // If the agent launched an app and has not clicked or pressed anything
        // since, focus must still be on that app. Anything else means the user
        // switched away after the launch: stop rather than type into their window.
        if (_focusTargetWindow != IntPtr.Zero && !_agentActedSinceLaunch &&
            !IsExpectedForeground(GetForegroundWindow(), _focusTargetWindow, _focusTargetPid,
                _focusProcessNames, _focusIsCalculator))
        {
            MarkTakeover();
            throw new UserTakeoverException();
        }

        var startForeground = GetForegroundWindow();

        for (int i = 0; i < text.Length; i++)
        {
            ct.ThrowIfCancellationRequested();
            char ch = text[i];

            if (ch == '\r')
                continue;

            await EnsureUserModifiersClearAsync(ct);

            if (startForeground != IntPtr.Zero && GetForegroundWindow() != startForeground)
            {
                MarkTakeover();
                throw new UserTakeoverException();
            }

            if (ch == '\n')
            {
                SendInputs([KeyInput(VK_RETURN, keyUp: false), KeyInput(VK_RETURN, keyUp: true)]);
            }
            else if (ch == '\t')
            {
                SendInputs([KeyInput(VK_TAB, keyUp: false), KeyInput(VK_TAB, keyUp: true)]);
            }
            else if (char.IsHighSurrogate(ch) && i + 1 < text.Length && char.IsLowSurrogate(text[i + 1]))
            {
                // A surrogate pair is sent in one call as four Unicode events so the
                // pair is never split across SendInput calls.
                SendInputs(
                [
                    UnicodeKeyInput(ch, keyUp: false),
                    UnicodeKeyInput(ch, keyUp: true),
                    UnicodeKeyInput(text[i + 1], keyUp: false),
                    UnicodeKeyInput(text[i + 1], keyUp: true)
                ]);
                i++;
            }
            else if (char.IsSurrogate(ch))
            {
                // A lone surrogate cannot be represented as Unicode text.
                continue;
            }
            else
            {
                // Exactly one character per SendInput call with a short pause;
                // Windows 11 Notepad loses/repeats characters on larger bursts.
                SendInputs([UnicodeKeyInput(ch, keyUp: false), UnicodeKeyInput(ch, keyUp: true)]);
            }

            await Task.Delay(TypeGapMilliseconds, ct);
        }
    }

    public void PressKeys(IReadOnlyList<string> keys)
    {
        if (keys.Count == 0)
            return;

        if (AnyUserModifierDown())
        {
            MarkTakeover();
            throw new UserTakeoverException();
        }

        var vks = new ushort[keys.Count];
        for (int i = 0; i < keys.Count; i++)
        {
            if (!KeyNames.TryGetVirtualKey(keys[i], out vks[i]))
                throw new InvalidOperationException($"Unknown key name '{keys[i]}'.");
        }

        var inputs = new List<INPUT>(vks.Length * 2);
        for (int i = 0; i < vks.Length; i++)
            inputs.Add(KeyInput(vks[i], keyUp: false));
        for (int i = vks.Length - 1; i >= 0; i--)
            inputs.Add(KeyInput(vks[i], keyUp: true));

        SendInputs(inputs.ToArray());
    }

    private async Task EnsureUserModifiersClearAsync(CancellationToken ct)
    {
        if (!AnyUserModifierDown())
            return;

        var deadline = DateTime.UtcNow.AddMilliseconds(UserModifierReleaseWaitMs);
        while (AnyUserModifierDown() && DateTime.UtcNow < deadline)
        {
            ct.ThrowIfCancellationRequested();
            await Task.Delay(30, ct);
        }

        if (AnyUserModifierDown())
        {
            MarkTakeover();
            throw new UserTakeoverException();
        }
    }

    private static bool AnyUserModifierDown()
    {
        foreach (ushort vk in ModifierVirtualKeys)
        {
            if ((GetAsyncKeyState(vk) & 0x8000) != 0)
                return true;
        }
        return false;
    }

    private void MarkTakeover() => Interlocked.Increment(ref _takeoverCount);

    private async Task LaunchAsync(string application, CancellationToken ct)
    {
        _focusTargetWindow = IntPtr.Zero;
        _focusTargetPid = 0;
        _focusProcessNames = [];
        _focusIsCalculator = false;
        _agentActedSinceLaunch = false;

        if (LaunchTarget.IsWebUrl(application))
        {
            Process.Start(new ProcessStartInfo(application) { UseShellExecute = true });
            await Task.Delay(1800, ct);
            return;
        }

        if (LaunchTarget.HasUnsupportedScheme(application))
            throw new InvalidOperationException($"URL scheme is not supported: '{application}'.");

        var executable = application.ToLowerInvariant() switch
        {
            "notepad" => "notepad.exe",
            "calculator" or "calc" => "calc.exe",
            "paint" => "mspaint.exe",
            "explorer" => "explorer.exe",
            "chrome" => "chrome.exe",
            "msedge" or "edge" => "msedge.exe",
            "firefox" => "firefox.exe",
            "brave" => "brave.exe",
            _ => throw new InvalidOperationException($"Application '{application}' is not supported.")
        };

        // Windows 11 apps such as Notepad are single-instance: the launcher
        // process may hand off to an already running process and exit, so also
        // look for an existing window owned by the app's process. UWP apps such
        // as Calculator draw inside an ApplicationFrameHost window, so for those
        // accept a foreground change to the Calculator frame as success too.
        string[] processNames = executable.ToLowerInvariant() switch
        {
            "calc.exe" => ["CalculatorApp", "calc"],
            "notepad.exe" => ["notepad", "Notepad"],
            _ => [Path.GetFileNameWithoutExtension(executable)]
        };
        bool isCalculator = executable.Equals("calc.exe", StringComparison.OrdinalIgnoreCase);

        var foregroundBefore = GetForegroundWindow();
        var process = Process.Start(new ProcessStartInfo(executable) { UseShellExecute = true });
        if (process is null)
        {
            await Task.Delay(800, ct);
            return;
        }

        // Wait for the new window and bring it to the foreground so following
        // typing goes to the launched app.
        IntPtr targetWindow = IntPtr.Zero;
        uint targetPid = 0;
        bool foregrounded = false;
        var deadline = DateTime.UtcNow.AddSeconds(10);
        while (DateTime.UtcNow < deadline)
        {
            ct.ThrowIfCancellationRequested();

            IntPtr found = FindAppWindow(process, processNames, out uint foundPid);
            if (found != IntPtr.Zero)
            {
                if (targetWindow == IntPtr.Zero)
                {
                    targetWindow = found;
                    targetPid = foundPid;
                }

                if (GetForegroundWindow() != found)
                    ForceForeground(found);
            }

            var foreground = GetForegroundWindow();
            if (foreground != IntPtr.Zero &&
                (foreground != foregroundBefore || targetWindow != IntPtr.Zero || isCalculator) &&
                IsExpectedForeground(foreground, targetWindow, targetPid, processNames, isCalculator))
            {
                foregrounded = true;
                break;
            }

            await Task.Delay(120, ct);
        }

        if (!foregrounded && targetWindow != IntPtr.Zero)
        {
            var focusDeadline = DateTime.UtcNow.AddSeconds(2);
            while (DateTime.UtcNow < focusDeadline)
            {
                ct.ThrowIfCancellationRequested();
                ForceForeground(targetWindow);
                if (IsExpectedForeground(GetForegroundWindow(), targetWindow, targetPid, processNames, isCalculator))
                {
                    foregrounded = true;
                    break;
                }
                await Task.Delay(120, ct);
            }
        }

        if (!foregrounded)
            throw new InvalidOperationException($"Could not bring '{application}' to the foreground.");

        _focusTargetWindow = targetWindow;
        _focusTargetPid = targetPid;
        _focusProcessNames = processNames;
        _focusIsCalculator = isCalculator;

        // Give the app a short moment to finish opening and accept keyboard input.
        await Task.Delay(350, ct);
    }

    private static IntPtr FindAppWindow(Process process, string[] processNames, out uint pid)
    {
        pid = 0;
        try
        {
            process.Refresh();
            if (!process.HasExited && process.MainWindowHandle != IntPtr.Zero)
            {
                pid = (uint)process.Id;
                return process.MainWindowHandle;
            }
        }
        catch (InvalidOperationException)
        {
            // The process exited (e.g. handed off to a single-instance app).
        }

        foreach (var name in processNames)
        {
            Process[] candidates;
            try
            {
                candidates = Process.GetProcessesByName(name);
            }
            catch
            {
                continue;
            }

            foreach (var candidate in candidates)
            {
                using (candidate)
                {
                    IntPtr handle;
                    try
                    {
                        candidate.Refresh();
                        handle = candidate.MainWindowHandle;
                    }
                    catch (InvalidOperationException)
                    {
                        continue;
                    }

                    if (handle != IntPtr.Zero)
                    {
                        pid = (uint)candidate.Id;
                        return handle;
                    }
                }
            }
        }

        return IntPtr.Zero;
    }

    private static bool IsExpectedForeground(
        IntPtr foreground,
        IntPtr targetWindow,
        uint targetPid,
        string[] processNames,
        bool isCalculator)
    {
        if (foreground == IntPtr.Zero)
            return false;
        if (targetWindow != IntPtr.Zero && foreground == targetWindow)
            return true;

        _ = GetWindowThreadProcessId(foreground, out uint foregroundPid);
        if (targetPid != 0 && foregroundPid == targetPid)
            return true;

        string? name = null;
        try
        {
            using var foregroundProcess = Process.GetProcessById((int)foregroundPid);
            name = foregroundProcess.ProcessName;
        }
        catch
        {
            // Process may have exited or be inaccessible.
        }

        if (name is not null &&
            processNames.Any(n => n.Equals(name, StringComparison.OrdinalIgnoreCase)))
        {
            return true;
        }

        // Windows 11 Calculator is a UWP app: its visible frame belongs to
        // ApplicationFrameHost, not CalculatorApp. The window title is localized,
        // so accept the frame once the foreground has moved to it.
        if (isCalculator && name is not null &&
            name.Equals("ApplicationFrameHost", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        return false;
    }

    private static void ForceForeground(IntPtr hwnd)
    {
        if (IsIconic(hwnd))
            ShowWindow(hwnd, SW_RESTORE);

        var foreground = GetForegroundWindow();
        uint foregroundThread = foreground == IntPtr.Zero ? 0 : GetWindowThreadProcessId(foreground, out _);
        uint targetThread = GetWindowThreadProcessId(hwnd, out _);
        uint currentThread = GetCurrentThreadId();

        // A background process is normally denied SetForegroundWindow; briefly
        // sharing input state with the foreground/target threads lifts that.
        bool attachForeground = foregroundThread != 0 && foregroundThread != currentThread &&
            AttachThreadInput(currentThread, foregroundThread, true);
        bool attachTarget = targetThread != 0 && targetThread != currentThread && targetThread != foregroundThread &&
            AttachThreadInput(currentThread, targetThread, true);
        try
        {
            BringWindowToTop(hwnd);
            SetForegroundWindow(hwnd);
        }
        finally
        {
            if (attachTarget)
                AttachThreadInput(currentThread, targetThread, false);
            if (attachForeground)
                AttachThreadInput(currentThread, foregroundThread, false);
        }
    }

    private static INPUT MoveInput(int screenX, int screenY, (int Left, int Top, int Width, int Height) bounds)
    {
        int left = bounds.Left;
        int top = bounds.Top;
        int width = Math.Max(1, bounds.Width);
        int height = Math.Max(1, bounds.Height);

        int nx = (int)Math.Round((screenX - left) * 65535.0 / Math.Max(1, width - 1));
        int ny = (int)Math.Round((screenY - top) * 65535.0 / Math.Max(1, height - 1));
        nx = Math.Clamp(nx, 0, 65535);
        ny = Math.Clamp(ny, 0, 65535);

        return MouseInput(nx, ny, 0, MOUSEEVENTF_MOVE | MOUSEEVENTF_ABSOLUTE | MOUSEEVENTF_VIRTUALDESK);
    }

    private static INPUT ButtonInput(uint flag) => MouseInput(0, 0, 0, flag);

    private static void SendInputs(INPUT[] inputs)
    {
        if (inputs.Length == 0)
            return;

        uint sent = SendInput((uint)inputs.Length, inputs, Marshal.SizeOf<INPUT>());
        if (sent != inputs.Length)
        {
            int error = Marshal.GetLastWin32Error();
            string hint = error == 0
                ? "The target window may be running as administrator."
                : new Win32Exception(error).Message;
            throw new InvalidOperationException($"Windows blocked simulated input. {hint}");
        }
    }

    private static INPUT MouseInput(int dx, int dy, uint mouseData, uint flags) => new()
    {
        type = INPUT_MOUSE,
        u = new InputUnion
        {
            mi = new MOUSEINPUT
            {
                dx = dx,
                dy = dy,
                mouseData = mouseData,
                dwFlags = flags,
                dwExtraInfo = TagPointer
            }
        }
    };

    private static INPUT UnicodeKeyInput(char ch, bool keyUp) => new()
    {
        type = INPUT_KEYBOARD,
        u = new InputUnion
        {
            ki = new KEYBDINPUT
            {
                wVk = 0,
                wScan = ch,
                dwFlags = KEYEVENTF_UNICODE | (keyUp ? KEYEVENTF_KEYUP : 0),
                dwExtraInfo = TagPointer
            }
        }
    };

    private static INPUT KeyInput(ushort vk, bool keyUp)
    {
        uint flags = keyUp ? KEYEVENTF_KEYUP : 0;
        if (KeyNames.IsExtendedKey(vk))
            flags |= KEYEVENTF_EXTENDEDKEY;

        return new INPUT
        {
            type = INPUT_KEYBOARD,
            u = new InputUnion
            {
                ki = new KEYBDINPUT
                {
                    wVk = vk,
                    wScan = (ushort)MapVirtualKey(vk, 0),
                    dwFlags = flags,
                    dwExtraInfo = TagPointer
                }
            }
        };
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct POINT
    {
        public int X;
        public int Y;
    }

    [DllImport("user32.dll", SetLastError = true)]
    private static extern uint SendInput(uint nInputs, INPUT[] pInputs, int cbSize);

    [DllImport("user32.dll")]
    private static extern int GetSystemMetrics(int nIndex);

    [DllImport("user32.dll")]
    private static extern bool GetCursorPos(out POINT lpPoint);

    [DllImport("user32.dll")]
    private static extern IntPtr GetForegroundWindow();

    [DllImport("user32.dll")]
    private static extern uint GetWindowThreadProcessId(IntPtr hWnd, out uint lpdwProcessId);

    [DllImport("user32.dll")]
    private static extern short GetAsyncKeyState(int vKey);

    [DllImport("user32.dll")]
    private static extern bool SetForegroundWindow(IntPtr hWnd);

    [DllImport("user32.dll")]
    private static extern bool BringWindowToTop(IntPtr hWnd);

    [DllImport("user32.dll")]
    private static extern bool ShowWindow(IntPtr hWnd, int nCmdShow);

    [DllImport("user32.dll")]
    private static extern bool IsIconic(IntPtr hWnd);

    [DllImport("user32.dll")]
    private static extern uint MapVirtualKey(uint uCode, uint uMapType);

    [DllImport("user32.dll")]
    private static extern bool AttachThreadInput(uint idAttach, uint idAttachTo, bool fAttach);

    [DllImport("kernel32.dll")]
    private static extern uint GetCurrentThreadId();

    [StructLayout(LayoutKind.Sequential)]
    private struct INPUT
    {
        public uint type;
        public InputUnion u;
    }

    [StructLayout(LayoutKind.Explicit)]
    private struct InputUnion
    {
        [FieldOffset(0)] public MOUSEINPUT mi;
        [FieldOffset(0)] public KEYBDINPUT ki;
        [FieldOffset(0)] public HARDWAREINPUT hi;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct MOUSEINPUT
    {
        public int dx, dy;
        public uint mouseData, dwFlags, time;
        public IntPtr dwExtraInfo;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct KEYBDINPUT
    {
        public ushort wVk, wScan;
        public uint dwFlags, time;
        public IntPtr dwExtraInfo;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct HARDWAREINPUT
    {
        public uint uMsg;
        public ushort wParamL, wParamH;
    }
}
