using System;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;

struct HandyState
{
    public readonly bool Available;
    public readonly bool Recording;

    public HandyState(bool available, bool recording)
    {
        Available = available;
        Recording = recording;
    }
}

sealed class Handy
{
    readonly Func<HandyState> readState;
    readonly Action toggle;
    HandyState state;
    bool? requested;
    bool? sent;
    long nextPoll;
    long deadline;

    public Handy() : this(HandyNative.ReadState, HandyNative.Toggle) { }

    internal Handy(Func<HandyState> readState, Action toggle)
    {
        this.readState = readState;
        this.toggle = toggle;
    }

    public bool Available { get { return state.Available; } }
    public bool Recording { get { return state.Recording; } }
    public bool Pending { get { return requested.HasValue || sent.HasValue; } }
    public bool Failed { get; private set; }

    public void Request(bool recording)
    {
        requested = recording;
        Failed = false;
        nextPoll = 0;
    }

    public void Update(long now)
    {
        if (now < nextPoll) return;
        nextPoll = now + 200;
        state = readState();

        if (sent.HasValue)
        {
            if (Available && Recording == sent.Value)
                sent = null;
            else if (now < deadline)
                return;
            else
            {
                // A toggle is not idempotent. Wait for a new user action after a timeout.
                Fail("Handy did not confirm the requested recording state.");
                return;
            }
        }

        if (!requested.HasValue) return;
        bool target = requested.Value;
        requested = null;
        if (!Available) { Fail("Handy is not running."); return; }
        if (target == Recording) return;

        try { toggle(); }
        catch (InvalidOperationException ex) { Fail(ex.Message); return; }
        catch (System.ComponentModel.Win32Exception ex) { Fail(ex.Message); return; }
        sent = target;
        deadline = now + 6000;
    }

    void Fail(string message)
    {
        requested = null;
        sent = null;
        Failed = true;
        MicButton.Log(message);
    }
}

static class HandyNative
{
    static readonly int SessionId = Process.GetCurrentProcess().SessionId;

    delegate bool WindowVisitor(IntPtr window, IntPtr parameter);

    [DllImport("user32.dll")]
    static extern bool EnumWindows(WindowVisitor visitor, IntPtr parameter);

    [DllImport("user32.dll")]
    static extern bool IsWindowVisible(IntPtr window);

    [DllImport("user32.dll")]
    static extern uint GetWindowThreadProcessId(IntPtr window, out int processId);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    static extern int GetWindowText(IntPtr window, StringBuilder text, int capacity);

    public static HandyState ReadState()
    {
        Process[] processes = Process.GetProcessesByName("handy");
        try
        {
            bool available = false;
            foreach (Process process in processes)
            {
                if (!InThisSession(process)) continue;
                available = true;
                if (HasRecordingWindow(process.Id)) return new HandyState(true, true);
            }
            return new HandyState(available, false);
        }
        finally { foreach (Process process in processes) process.Dispose(); }
    }

    static bool InThisSession(Process process)
    {
        try { return !process.HasExited && process.SessionId == SessionId; }
        catch (InvalidOperationException) { return false; }
        catch (System.ComponentModel.Win32Exception) { return false; }
    }

    static bool HasRecordingWindow(int handyId)
    {
        bool recording = false;
        StringBuilder title = new StringBuilder(32);
        EnumWindows(delegate(IntPtr window, IntPtr unused)
        {
            int processId;
            GetWindowThreadProcessId(window, out processId);
            if (processId != handyId || !IsWindowVisible(window)) return true;
            GetWindowText(window, title, title.Capacity);
            recording = string.Equals(title.ToString(), "Recording", StringComparison.Ordinal);
            return !recording;
        }, IntPtr.Zero);
        return recording;
    }

    public static void Toggle()
    {
        Process[] processes = Process.GetProcessesByName("handy");
        try
        {
            foreach (Process process in processes)
            {
                if (!InThisSession(process)) continue;
                string path = process.MainModule.FileName;
                ProcessStartInfo start = new ProcessStartInfo(path, "--toggle-transcription");
                start.UseShellExecute = false;
                start.CreateNoWindow = true;
                using (Process invocation = Process.Start(start))
                    if (invocation == null) throw new InvalidOperationException("Could not invoke Handy.");
                return;
            }
        }
        finally { foreach (Process process in processes) process.Dispose(); }
        throw new InvalidOperationException("Handy is not running.");
    }
}
