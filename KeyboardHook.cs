using System.Diagnostics;
using System.Runtime.InteropServices;
using Microsoft.Win32;
using Application = System.Windows.Application;

namespace Run;

internal sealed class KeyboardHook : IDisposable
{
    // Windows 7 and later silently remove a low-level hook whose callback
    // misses LowLevelHooksTimeout (at most 1 s on Windows 10 1709+), and give
    // no way to find out. After that every Win+R goes to the built-in Run
    // dialog until the app restarts. Re-installing the hook on a timer, and
    // after resume and unlock (when such stalls are most likely), bounds how
    // long that can last.
    private const int ReinstallIntervalMs = 30_000;

    private readonly Action _callback;
    private readonly NativeMethods.LowLevelKeyboardProc _proc;
    private IntPtr _hookHandle;
    private IntPtr _moduleHandle;
    private uint _hookThreadId;
    private Thread? _thread;
    private System.Windows.Forms.Control? _invoker;
    private bool _suppressWinKeyUp;

    public KeyboardHook(Action callback)
    {
        _callback = callback;
        _proc = HookCallback;
    }

    public void Install()
    {
        var ready = new ManualResetEventSlim(false);
        _thread = new Thread(() =>
        {
            using (var mod = Process.GetCurrentProcess().MainModule!)
                _moduleHandle = NativeMethods.GetModuleHandle(mod.ModuleName);

            // A control that is never shown gives other threads a way to run
            // work on this thread, which owns the hook.
            var invoker = new System.Windows.Forms.Control();
            _ = invoker.Handle;
            _invoker = invoker;

            InstallHook();

            var timer = new System.Windows.Forms.Timer { Interval = ReinstallIntervalMs };
            timer.Tick += (_, _) => Reinstall();
            timer.Start();

            _hookThreadId = NativeMethods.GetCurrentThreadId();
            ready.Set();

            System.Windows.Forms.Application.Run();

            timer.Stop();
            timer.Dispose();
            RemoveHook(_hookHandle);
            _hookHandle = IntPtr.Zero;
            _invoker = null;
            invoker.Dispose();
        });
        _thread.IsBackground = true;
        _thread.SetApartmentState(ApartmentState.STA);
        _thread.Start();
        ready.Wait();

        SystemEvents.PowerModeChanged += OnPowerModeChanged;
        SystemEvents.SessionSwitch    += OnSessionSwitch;
    }

    public void Uninstall()
    {
        SystemEvents.PowerModeChanged -= OnPowerModeChanged;
        SystemEvents.SessionSwitch    -= OnSessionSwitch;

        if (_hookThreadId != 0)
        {
            NativeMethods.PostThreadMessage(_hookThreadId, 0x0012 /* WM_QUIT */, IntPtr.Zero, IntPtr.Zero);
            _hookThreadId = 0;
            _thread?.Join(1000);
            _thread = null;
        }
    }

    private void OnPowerModeChanged(object sender, PowerModeChangedEventArgs e)
    {
        if (e.Mode == PowerModes.Resume)
            RequestReinstall();
    }

    private void OnSessionSwitch(object sender, SessionSwitchEventArgs e)
    {
        if (e.Reason is SessionSwitchReason.SessionUnlock
                     or SessionSwitchReason.ConsoleConnect
                     or SessionSwitchReason.RemoteConnect)
            RequestReinstall();
    }

    private void RequestReinstall()
    {
        try
        {
            if (_invoker is { IsHandleCreated: true, IsDisposed: false } inv)
                inv.BeginInvoke(new Action(Reinstall));
        }
        // Also covers ObjectDisposedException: the hook thread is shutting down.
        catch (InvalidOperationException) { }
    }

    // Runs on the hook thread. No hook callback can run between the two calls,
    // because callbacks are delivered on this thread, so one key press is
    // never seen by both the old and the new hook.
    private void Reinstall()
    {
        var old = _hookHandle;
        InstallHook();
        if (_hookHandle != IntPtr.Zero)
            RemoveHook(old);
        else
            _hookHandle = old;
    }

    private void InstallHook()
    {
        _hookHandle = NativeMethods.SetWindowsHookEx(
            NativeMethods.WH_KEYBOARD_LL,
            _proc,
            _moduleHandle,
            0);
    }

    private static void RemoveHook(IntPtr handle)
    {
        // Fails harmlessly if Windows already removed the hook.
        if (handle != IntPtr.Zero)
            NativeMethods.UnhookWindowsHookEx(handle);
    }

    private IntPtr HookCallback(int nCode, IntPtr wParam, IntPtr lParam)
    {
        if (nCode >= 0)
        {
            int msg = wParam.ToInt32();
            var kbs = Marshal.PtrToStructure<NativeMethods.KBDLLHOOKSTRUCT>(lParam);

            if (msg == NativeMethods.WM_KEYDOWN || msg == NativeMethods.WM_SYSKEYDOWN)
            {
                if (kbs.vkCode == NativeMethods.VK_R)
                {
                    bool lwin = (NativeMethods.GetAsyncKeyState(NativeMethods.VK_LWIN) & 0x8000) != 0;
                    bool rwin = (NativeMethods.GetAsyncKeyState(NativeMethods.VK_RWIN) & 0x8000) != 0;
                    if (lwin || rwin)
                    {
                        _suppressWinKeyUp = true;
                        byte winVk = lwin ? (byte)NativeMethods.VK_LWIN : (byte)NativeMethods.VK_RWIN;
                        NativeMethods.keybd_event(0x88, 0, 0, IntPtr.Zero);
                        NativeMethods.keybd_event(0x88, 0, NativeMethods.KEYEVENTF_KEYUP, IntPtr.Zero);
                        NativeMethods.keybd_event(winVk, 0, NativeMethods.KEYEVENTF_KEYUP, IntPtr.Zero);
                        Application.Current.Dispatcher.BeginInvoke(_callback);
                        return new IntPtr(1);
                    }
                }
            }
            else if (msg == NativeMethods.WM_KEYUP || msg == NativeMethods.WM_SYSKEYUP)
            {
                if (_suppressWinKeyUp &&
                    (kbs.vkCode == NativeMethods.VK_LWIN || kbs.vkCode == NativeMethods.VK_RWIN))
                {
                    bool injected = (kbs.flags & NativeMethods.LLKHF_INJECTED) != 0;
                    if (injected)
                        return NativeMethods.CallNextHookEx(_hookHandle, nCode, wParam, lParam);
                    _suppressWinKeyUp = false;
                    return new IntPtr(1);
                }
            }
        }
        return NativeMethods.CallNextHookEx(_hookHandle, nCode, wParam, lParam);
    }

    public void Dispose() => Uninstall();
}
