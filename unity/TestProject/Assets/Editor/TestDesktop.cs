#if UNITY_EDITOR_WIN
using System;
using System.Collections.Generic;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using UnityEditor;

// Test harness only, not part of the package: keeps the windows of a test editor on one virtual desktop of Windows,
// so that the windows tests open do not show up on the desktop the user works on.
// Active only in a test run (PWD_TEST_RUN=1, set by tools/test-unity.ps1 and by the E2E tests) and when the environment
// variable PWD_TEST_DESKTOP holds a 1-based desktop number. The variable may be set for the whole machine, and opening
// the project by hand must leave the windows where they are.
// PWD_TEST_DESKTOP_LOG names a file for a trace of what it did.
//
// A window hook (SetWinEventHook) reports a new window at once; a scan every 200 ms is the fallback.
// Every new top-level window of the editor is moved to the desktop (IVirtualDesktopManager.MoveWindowToDesktop).
// In -batchmode that is not enough: the windows tests open are owned by a hidden window that is on no desktop, so Windows
// shows them on every desktop, whatever desktop they report. Such windows are cloaked by the editor itself (DWMWA_CLOAK)
// while the user is on another desktop. Which desktop the user is on tells an invisible anchor window kept on the target desktop.
[InitializeOnLoad]
internal static class TestDesktop
{
    private const double Period = 0.2;
    private static readonly HashSet<IntPtr> Seen = new HashSet<IntPtr>();
    private static readonly Dictionary<IntPtr, double> Checks = new Dictionary<IntPtr, double>();
    private static readonly uint Pid;
    private static readonly string LogPath;
    private static Guid _desktop;
    private static IVirtualDesktopManager _manager;
    private static IntPtr _anchor;
    private static bool _userThere = true;
    // As if two scans had seen the user there, as _userThere says: after a domain reload the first scan must not cloak the windows for a moment.
    private static int _thereScans = 2;
    private static double _next;
    // Kept in a field: Windows holds only the unmanaged pointer to it.
    private static WinEventProc _onWindow;
    private static IntPtr _hook;

    static TestDesktop()
    {
        if (AssetDatabase.IsAssetImportWorkerProcess())
        {
            return;
        }

        if (Environment.GetEnvironmentVariable("PWD_TEST_RUN") != "1")
        {
            return;
        }

        if (!int.TryParse(Environment.GetEnvironmentVariable("PWD_TEST_DESKTOP"), out var number) || number < 1)
        {
            return;
        }

        var log = Environment.GetEnvironmentVariable("PWD_TEST_DESKTOP_LOG");
        LogPath = string.IsNullOrEmpty(log) ? null : log;
        Pid = (uint)System.Diagnostics.Process.GetCurrentProcess().Id;
        var desktops = DesktopIds();
        if (desktops.Count < number)
        {
            Log("no desktop " + number + ", there are " + desktops.Count);
            return;
        }

        _desktop = desktops[number - 1];
        try
        {
            _manager = (IVirtualDesktopManager)Activator.CreateInstance(
                Type.GetTypeFromCLSID(new Guid("AA509086-5CA9-4C25-8F95-589D3C07B48A")));
        }
        catch (Exception e)
        {
            Log("no virtual desktop manager: " + e.Message);
            return;
        }

        Log("desktop " + number + " " + _desktop);
        EditorApplication.update += Update;
        Hook();
    }

    // Tells of a new window as soon as the editor pumps messages; the scan in Update stays in case an event is missed.
    // Out of context: the callback runs on this thread, no library is injected anywhere.
    private static void Hook()
    {
        _onWindow = OnWindow;
        _hook = SetWinEventHook(EventObjectCreate, EventObjectShow, IntPtr.Zero, _onWindow, Pid, 0, WineventOutOfContext);
        Log(_hook == IntPtr.Zero ? "no window hook" : "window hook");

        // A hook that outlives its delegate would call into an unloaded domain.
        AssemblyReloadEvents.beforeAssemblyReload += Unhook;
        EditorApplication.quitting += Unhook;
    }

    private static void Unhook()
    {
        if (_hook != IntPtr.Zero)
        {
            UnhookWinEvent(_hook);
            _hook = IntPtr.Zero;
        }
    }

    private static void OnWindow(IntPtr hook, uint eventType, IntPtr w, int idObject, int idChild, uint thread, uint time)
    {
        // Top-level windows only; the anchor is left to CreateAnchor and the scan.
        if (idObject != 0 || idChild != 0 || w == IntPtr.Zero || GetAncestor(w, GaRoot) != w || w == _anchor)
        {
            return;
        }

        try
        {
            if (eventType == EventObjectCreate)
            {
                // Not shown yet: cloaked in advance while the user is elsewhere, so that it never appears.
                if (!_userThere)
                {
                    SetCloak(w, true);
                }
            }
            else if (eventType == EventObjectShow && IsWindowVisible(w) && !Seen.Contains(w))
            {
                Take(w, EditorApplication.timeSinceStartup, "hook");
                if (!_userThere && Cloak(w) == 0)
                {
                    SetCloak(w, true);
                }
            }
        }
        catch (Exception e)
        {
            // An exception must not unwind into Windows.
            Log("window event failed: " + e.Message);
        }
    }

    private static void Take(IntPtr w, double now, string by)
    {
        Seen.Add(w);
        var before = LogPath == null ? null : Describe(w);
        var hr = _manager.MoveWindowToDesktop(w, ref _desktop);
        if (LogPath != null)
        {
            Log("new (" + by + ") " + before + " -> move=" + Hr(hr));
            Checks[w] = now + 1;
        }
    }

    private static void SetCloak(IntPtr w, bool cloak)
    {
        var value = cloak ? 1 : 0;
        var hr = DwmSetWindowAttribute(w, DwmwaCloak, ref value, 4);
        Log((cloak ? "cloak " : "uncloak ") + w.ToString("X") + " hr=" + Hr(hr) + " cloaked=" + Cloak(w));
    }

    private static void Update()
    {
        var now = EditorApplication.timeSinceStartup;
        if (now < _next)
        {
            return;
        }

        _next = now + Period;
        if (_anchor == IntPtr.Zero)
        {
            _anchor = CreateAnchor();
        }

        var found = new List<IntPtr>();
        EnumWindows((w, l) =>
        {
            GetWindowThreadProcessId(w, out var pid);
            if (pid == Pid && IsWindowVisible(w) && !Seen.Contains(w))
            {
                found.Add(w);
            }

            return true;
        }, IntPtr.Zero);
        foreach (var w in found)
        {
            Take(w, now, "scan");
        }

        Follow();
        foreach (var w in new List<IntPtr>(Checks.Keys))
        {
            if (now >= Checks[w])
            {
                Log("1 s later " + (IsWindow(w) ? Describe(w) : w.ToString("X") + " gone"));
                Checks.Remove(w);
            }
        }
    }

    // A window of the editor that Windows keeps on the target desktop. Cloaked before it is shown, so nobody sees it.
    // A tool window would not do: Windows keeps no desktop for it.
    private static IntPtr CreateAnchor()
    {
        // The anchor of this editor outlives a domain reload.
        var anchor = IntPtr.Zero;
        while ((anchor = FindWindowEx(IntPtr.Zero, anchor, "Static", AnchorTitle)) != IntPtr.Zero)
        {
            GetWindowThreadProcessId(anchor, out var pid);
            if (pid == Pid)
            {
                Log("anchor " + anchor.ToString("X") + " again");
                return anchor;
            }
        }

        anchor = CreateWindowEx(0, "Static", AnchorTitle, WsOverlappedWindow, 0, 0, 1, 1,
            IntPtr.Zero, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero);
        if (anchor == IntPtr.Zero)
        {
            Log("no anchor: " + Marshal.GetLastWin32Error());
            return new IntPtr(-1);
        }

        var on = 1;
        DwmSetWindowAttribute(anchor, DwmwaCloak, ref on, 4);
        ShowWindow(anchor, SwShowNoActivate);
        Log("anchor " + anchor.ToString("X"));
        return anchor;
    }

    private static void Follow()
    {
        if (_anchor == new IntPtr(-1) || !Seen.Contains(_anchor))
        {
            return;
        }

        // The shell cloaks the anchor while the user is on another desktop. Coming back counts after two scans in a row.
        var cloaks = Cloak(_anchor);
        var there = cloaks >= 0 && (cloaks & DwmCloakedShell) == 0;
        _thereScans = there ? _thereScans + 1 : 0;

        var userThere = _thereScans >= 2;
        if (userThere != _userThere)
        {
            _userThere = userThere;
            Log("user " + (_userThere ? "came to" : "is not on") + " the desktop");
        }

        foreach (var w in new List<IntPtr>(Seen))
        {
            if (w == _anchor)
            {
                continue;
            }

            if (!IsWindow(w))
            {
                Seen.Remove(w);
                continue;
            }

            // Only this script cloaks windows of the editor (DWM_CLOAKED_APP), so the flag survives a domain reload.
            // A window that the shell cloaks by itself is left alone.
            var cloaked = Cloak(w);
            var cloak = !_userThere && cloaked == 0;
            var uncloak = _userThere && cloaked > 0 && (cloaked & DwmCloakedApp) != 0;
            if (!cloak && !uncloak)
            {
                continue;
            }

            SetCloak(w, cloak);
        }
    }

    private static string Describe(IntPtr w)
    {
        var title = new StringBuilder(256);
        GetWindowText(w, title, title.Capacity);
        var owner = GetWindow(w, GwOwner);
        var desk = _manager.GetWindowDesktopId(w, out var id) == 0 ? (id == _desktop ? "target" : id.ToString()) : "none";
        var on = _manager.IsWindowOnCurrentVirtualDesktop(w, out var current) == 0 ? current.ToString() : "?";
        return string.Format("{0:X} '{1}' owner={2:X} cloaked={3} desktop={4} onCurrent={5}", w.ToInt64(), title, owner.ToInt64(), Cloak(w), desk, on);
    }

    private static int Cloak(IntPtr w)
    {
        return DwmGetWindowAttribute(w, DwmwaCloaked, out var value, 4) == 0 ? value : -1;
    }

    private static string Hr(int hr)
    {
        return hr == 0 ? "ok" : "0x" + hr.ToString("X8");
    }

    // Desktops in the order of the task view, as Explorer keeps them.
    private static List<Guid> DesktopIds()
    {
        var ids = new List<Guid>();
        var data = new byte[16 * 64];
        var size = data.Length;
        var status = RegGetValue(new IntPtr(unchecked((int)0x80000001)),
            @"Software\Microsoft\Windows\CurrentVersion\Explorer\VirtualDesktops", "VirtualDesktopIDs", RrfRtRegBinary, IntPtr.Zero, data, ref size);
        if (status != 0)
        {
            return ids;
        }

        for (var i = 0; i + 16 <= size; i += 16)
        {
            var bytes = new byte[16];
            Array.Copy(data, i, bytes, 0, 16);
            ids.Add(new Guid(bytes));
        }

        return ids;
    }

    private static void Log(string text)
    {
        if (LogPath != null)
        {
            File.AppendAllText(LogPath, DateTime.Now.ToString("HH:mm:ss.fff") + " " + text + Environment.NewLine);
        }
    }

    private const string AnchorTitle = "UAB test desktop";
    private const uint GwOwner = 4;
    private const int SwShowNoActivate = 4;
    private const int WsOverlappedWindow = 0x00CF0000;
    private const int DwmwaCloak = 13;
    private const int DwmwaCloaked = 14;
    private const int DwmCloakedApp = 1;
    private const int DwmCloakedShell = 2;
    private const uint RrfRtRegBinary = 0x8;
    private const uint EventObjectCreate = 0x8000;
    private const uint EventObjectShow = 0x8002;
    private const uint WineventOutOfContext = 0;
    private const uint GaRoot = 2;

    private delegate void WinEventProc(IntPtr hook, uint eventType, IntPtr w, int idObject, int idChild, uint thread, uint time);

    private delegate bool EnumProc(IntPtr w, IntPtr l);

    [ComImport, Guid("A5CD92FF-29BE-454C-8D04-D82879FB3F1B"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IVirtualDesktopManager
    {
        [PreserveSig] int IsWindowOnCurrentVirtualDesktop(IntPtr w, out int on);
        [PreserveSig] int GetWindowDesktopId(IntPtr w, out Guid id);
        [PreserveSig] int MoveWindowToDesktop(IntPtr w, ref Guid id);
    }

    [DllImport("user32.dll")]
    private static extern IntPtr SetWinEventHook(uint min, uint max, IntPtr module, WinEventProc proc, uint process, uint thread, uint flags);
    [DllImport("user32.dll")] private static extern bool UnhookWinEvent(IntPtr hook);
    [DllImport("user32.dll")] private static extern IntPtr GetAncestor(IntPtr w, uint flags);
    [DllImport("user32.dll")] private static extern bool EnumWindows(EnumProc proc, IntPtr l);
    [DllImport("user32.dll")] private static extern uint GetWindowThreadProcessId(IntPtr w, out uint pid);
    [DllImport("user32.dll")] private static extern bool IsWindowVisible(IntPtr w);
    [DllImport("user32.dll")] private static extern bool IsWindow(IntPtr w);
    [DllImport("user32.dll")] private static extern IntPtr GetWindow(IntPtr w, uint cmd);
    [DllImport("user32.dll")] private static extern bool ShowWindow(IntPtr w, int cmd);
    [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern IntPtr CreateWindowEx(int ex, string cls, string title, int style, int x, int y, int w, int h, IntPtr parent, IntPtr menu, IntPtr instance, IntPtr param);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern IntPtr FindWindowEx(IntPtr parent, IntPtr after, string cls, string title);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern int GetWindowText(IntPtr w, StringBuilder text, int size);
    [DllImport("dwmapi.dll")] private static extern int DwmGetWindowAttribute(IntPtr w, int attribute, out int value, int size);
    [DllImport("dwmapi.dll")] private static extern int DwmSetWindowAttribute(IntPtr w, int attribute, ref int value, int size);
    [DllImport("advapi32.dll", CharSet = CharSet.Unicode)]
    private static extern int RegGetValue(IntPtr key, string subKey, string value, uint flags, IntPtr type, byte[] data, ref int size);
}
#endif
