using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Threading;
using System.Web.Script.Serialization;

[assembly: AssemblyTitle("AudioFlow")]
[assembly: AssemblyDescription("Output hotkeys, automatic headset routing, and matching microphone selection.")]
[assembly: AssemblyVersion("2.2.0.0")]

namespace AudioFlow
{
    // ---------------------------------------------------------------------
    // Native interop
    // ---------------------------------------------------------------------

    // KBDLLHOOKSTRUCT is { DWORD vkCode; DWORD scanCode; DWORD flags; DWORD time; ULONG_PTR dwExtraInfo; }.
    // The first three DWORDs sit at offsets 0, 4 and 8 on both x86 and x64, so the hook callback reads them
    // with Marshal.ReadInt32 instead of PtrToStructure: no boxing, no allocation, O(1). The struct is
    // deliberately not declared, so nothing can start marshalling it on the hot path.

    [StructLayout(LayoutKind.Sequential)]
    internal struct MSG
    {
        public IntPtr hwnd;
        public uint message;
        public IntPtr wParam;
        public IntPtr lParam;
        public uint time;
        public int ptX;
        public int ptY;
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct KEYBDINPUT
    {
        public ushort wVk;
        public ushort wScan;
        public uint dwFlags;
        public uint time;
        public IntPtr dwExtraInfo;
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct MOUSEINPUT
    {
        public int dx;
        public int dy;
        public uint mouseData;
        public uint dwFlags;
        public uint time;
        public IntPtr dwExtraInfo;
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct HARDWAREINPUT
    {
        public uint uMsg;
        public ushort wParamL;
        public ushort wParamH;
    }

    // The union only has to be as large as its largest member; declaring all three keeps INPUT the
    // documented 40 bytes on x64 / 28 bytes on x86.
    [StructLayout(LayoutKind.Explicit)]
    internal struct InputUnion
    {
        [FieldOffset(0)] public MOUSEINPUT mi;
        [FieldOffset(0)] public KEYBDINPUT ki;
        [FieldOffset(0)] public HARDWAREINPUT hi;
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct INPUT
    {
        public uint type;
        public InputUnion U;
    }

    internal delegate IntPtr LowLevelKeyboardProc(int nCode, IntPtr wParam, IntPtr lParam);

    internal static class Native
    {
        public const int WH_KEYBOARD_LL = 13;

        public const int WM_KEYDOWN = 0x0100;
        public const int WM_KEYUP = 0x0101;
        public const int WM_SYSKEYDOWN = 0x0104;
        public const int WM_SYSKEYUP = 0x0105;
        public const int WM_QUIT = 0x0012;

        public const uint PM_REMOVE = 0x0001;
        public const uint QS_ALLINPUT = 0x04FF;
        public const uint WAIT_OBJECT_0 = 0;
        public const uint WAIT_FAILED = 0xFFFFFFFF;

        public const uint INPUT_KEYBOARD = 1;
        public const uint KEYEVENTF_EXTENDEDKEY = 0x0001;
        public const uint KEYEVENTF_KEYUP = 0x0002;

        public const int VK_F9 = 0x78;
        public const int VK_PAGEDOWN = 0x22;
        public const int VK_LCONTROL = 0xA2;

        [DllImport("user32.dll", SetLastError = true)]
        public static extern IntPtr SetWindowsHookEx(int idHook, LowLevelKeyboardProc lpfn, IntPtr hMod, uint dwThreadId);

        [DllImport("user32.dll", SetLastError = true)]
        public static extern bool UnhookWindowsHookEx(IntPtr hhk);

        [DllImport("user32.dll")]
        public static extern IntPtr CallNextHookEx(IntPtr hhk, int nCode, IntPtr wParam, IntPtr lParam);

        [DllImport("kernel32.dll", CharSet = CharSet.Auto, SetLastError = true)]
        public static extern IntPtr GetModuleHandle(string lpModuleName);

        [DllImport("user32.dll")]
        public static extern short GetAsyncKeyState(int vKey);

        [DllImport("user32.dll")]
        public static extern uint MsgWaitForMultipleObjects(uint nCount, IntPtr[] pHandles, bool bWaitAll, uint dwMilliseconds, uint dwWakeMask);

        [DllImport("user32.dll")]
        public static extern bool PeekMessage(out MSG lpMsg, IntPtr hWnd, uint wMsgFilterMin, uint wMsgFilterMax, uint wRemoveMsg);

        [DllImport("user32.dll")]
        public static extern bool TranslateMessage(ref MSG lpMsg);

        [DllImport("user32.dll")]
        public static extern IntPtr DispatchMessage(ref MSG lpMsg);

        [DllImport("user32.dll", SetLastError = true)]
        public static extern uint SendInput(uint nInputs, INPUT[] pInputs, int cbSize);

        [DllImport("kernel32.dll")]
        public static extern IntPtr GetCurrentProcess();

        [DllImport("kernel32.dll", SetLastError = true)]
        public static extern bool CloseHandle(IntPtr handle);

        [DllImport("advapi32.dll", SetLastError = true)]
        public static extern bool OpenProcessToken(IntPtr process, int access, out IntPtr token);

        [DllImport("advapi32.dll", SetLastError = true)]
        public static extern bool GetTokenInformation(IntPtr token, int infoClass, IntPtr info, int length, out int returned);

        [DllImport("advapi32.dll")]
        public static extern IntPtr GetSidSubAuthorityCount(IntPtr sid);

        [DllImport("advapi32.dll")]
        public static extern IntPtr GetSidSubAuthority(IntPtr sid, uint index);
    }

    // ---------------------------------------------------------------------
    // Key name <-> virtual key table (used for both "From" and "To")
    // ---------------------------------------------------------------------

    internal static class KeyTable
    {
        private static readonly Dictionary<string, int> ByName = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        private static readonly Dictionary<int, string> ByVk = new Dictionary<int, string>();

        static KeyTable()
        {
            for (int i = 1; i <= 24; i++) Add("F" + i.ToString(), 0x6F + i);
            Add("PageUp", 0x21);
            Add("PageDown", 0x22);
            Add("VolumeMute", 0xAD);
            Add("VolumeDown", 0xAE);
            Add("VolumeUp", 0xAF);
            Add("MediaNext", 0xB0);
            Add("MediaPrev", 0xB1);
            Add("MediaStop", 0xB2);
            Add("MediaPlayPause", 0xB3);
        }

        private static void Add(string name, int vk)
        {
            ByName[name] = vk;
            ByVk[vk] = name;
        }

        public static bool TryVk(string name, out int vk)
        {
            return ByName.TryGetValue(name, out vk);
        }

        public static string NameOf(int vk)
        {
            string name;
            return ByVk.TryGetValue(vk, out name) ? name : null;
        }
    }

    // ---------------------------------------------------------------------
    // Actions
    // ---------------------------------------------------------------------

    internal enum ActionKind
    {
        None = 0,
        OutputNext,
        OutputPrev
    }

    internal static class ActionTable
    {
        private static readonly Dictionary<string, ActionKind> ByName = new Dictionary<string, ActionKind>(StringComparer.OrdinalIgnoreCase);

        static ActionTable()
        {
            ByName["OutputNext"] = ActionKind.OutputNext;
            ByName["OutputPrev"] = ActionKind.OutputPrev;
        }

        public static bool TryParse(string name, out ActionKind action)
        {
            return ByName.TryGetValue(name, out action);
        }
    }

    // ---------------------------------------------------------------------
    // settings.json model
    // ---------------------------------------------------------------------

    public sealed class Mapping
    {
        public string From;
        public string To;
        public bool? PassThroughWithModifiers;
        public bool RequireModifier;
    }

    // Optional per-device loudness calibration. Every audio endpoint stores its own master volume,
    // so switching devices jumps in loudness unless the level is carried across or pinned here.
    public sealed class DeviceVolumeRule
    {
        public string Name;
        public double Volume;
    }

    public sealed class Settings
    {
        public List<Mapping> Mappings = new List<Mapping>();
        public bool PassThroughWithModifiers = true;
        public List<string> OutputCycle = new List<string>();
        public bool ShowDeviceToast = true;
        public bool LogInterceptedKeys = false;
        // Carry the current level onto the device being switched to, so all outputs stay in step.
        public bool CarryVolumeAcrossDevices = false;
        // Per-device overrides, matched by name substring. An entry wins over the carried level, so
        // sensitive in-ear buds can sit lower than desktop speakers and still sound equally loud.
        public List<DeviceVolumeRule> DeviceVolume = new List<DeviceVolumeRule>();

        // Unified audio automation. Exact endpoint ids are preferred; name fragments
        // allow recovery if Windows assigns a new endpoint id after a device change.
        public bool AutoSwitchOutput = true;
        public bool AutoSwitchMicrophone = true;
        public string HeadsetOutputId;
        public string HeadsetOutputNameContains;
        public string FallbackOutputId;
        public string FallbackOutputNameContains;
        public string DefaultMicrophoneId;
        public string DefaultMicrophoneNameContains;
        public string HeadsetMicrophoneId;
        public string HeadsetMicrophoneNameContains;
    }

    public sealed class Preferences
    {
        public string LastExternalOutputId;
        public string LastExternalOutputName;
    }

    // Flattened, validated mapping used by the hook callback.
    internal sealed class CompiledMapping
    {
        public string FromName;
        public ActionKind Action;
        // The action's name, not a key name. Named ToAction so the pair does not read as key-to-key
        // in the log line "Intercepted PageDown -> OutputNext".
        public string ToAction;
        public bool PassThroughWithModifiers;
        public bool RequireModifier;
    }

    // JSON shapes printed by /status and /selftest.
    public sealed class MappingView
    {
        public string From;
        public string To;
        public bool? PassThroughWithModifiers;
        public bool RequireModifier;
    }

    public sealed class Check
    {
        public string Name;
        public string Expected;
        public string Actual;
        public bool Pass;
    }

    // ---------------------------------------------------------------------
    // Engine
    // ---------------------------------------------------------------------

    internal static class Engine
    {
        public const string MutexName = @"Local\AudioFlow-Running-v1";
        public const string StopName = @"Local\AudioFlow-Stop-v1";
        public const string EnabledName = @"Local\AudioFlow-Enabled-v1";

        // File-based control channel. AudioFlow can run elevated so its hook sees keys in
        // applications that require administrator. Windows then gives its named kernel objects a High
        // mandatory label, and a normal console can no longer signal them - writing upwards is
        // blocked by no-write-up, so /stop and /toggle would fail with UnauthorizedAccessException.
        // A request file in the app folder works across integrity levels, because the folder is
        // writable by the user and reading downwards is always allowed.
        public const string StopRequestFile = "stop.request";
        public const string ToggleRequestFile = "toggle.request";

        private const int HookWatchdogSeconds = 300;
        private const int HookRetrySeconds = 5;
        private const int LogCapBytes = 262144;

        private static readonly string BaseDirectory = AppDomain.CurrentDomain.BaseDirectory;
        private static readonly int InputSize = Marshal.SizeOf(typeof(INPUT));

        // The hook callback may only touch these: a dictionary lookup, a few Interlocked
        // increments and a lock-free enqueue. No COM, no file I/O, no Toast, no device switching.
        // One documented exception: /probe is observe-only and formats a line (allocation plus
        // DateTimeOffset.Now) inside the callback. That is acceptable because probe mode never
        // swallows a key and is never the mode the user leaves running, but do not copy it into
        // the remapping path - the 300 ms hook budget is what keeps Windows from dropping the hook.
        private static readonly ConcurrentQueue<CompiledMapping> Actions = new ConcurrentQueue<CompiledMapping>();
        private static readonly ConcurrentQueue<string> ProbeLines = new ConcurrentQueue<string>();
        private static readonly AutoResetEvent ActionSignal = new AutoResetEvent(false);

        // Held in a static field so the GC can never collect the delegate while the hook is installed.
        private static LowLevelKeyboardProc hookProc;
        private static IntPtr hookHandle = IntPtr.Zero;

        // Which mapped keys the callback swallowed on their keydown. The keyup must mirror that
        // decision even if the modifier or paused state changed in between, otherwise an application
        // can be left believing a key is still held. Only ever touched from the hook callback thread,
        // which is the thread that installed the hook, so no synchronisation is needed.
        private static readonly bool[] swallowedVk = new bool[256];

        private static Dictionary<int, CompiledMapping> table = new Dictionary<int, CompiledMapping>();
        private static Settings currentSettings = new Settings();

        private static volatile bool remappingEnabled;
        private static volatile bool probeMode;
        private static volatile bool workerStop;
        private static volatile bool shuttingDown;

        private static long intercepted;
        private static long forwarded;
        private static long lastKeyTicks;
        private static DateTime startedUtc = DateTime.UtcNow;
        private static long lastStateWriteTicks;

        private static AudioOutput workerAudio;
        private static Thread workerThread;

        // Automatic audio runs on the SAME worker as hotkey actions. This serializes
        // manual and automatic changes and prevents two controllers fighting.
        private static bool autoAudioWorkerEnabled;
        private static DateTime nextAutoAudioPoll = DateTime.MinValue;
        private static bool autoOutputInitialized;
        private static bool autoHeadsetActive;
        private static bool preferencesLoaded;
        private static string lastExternalOutputId;
        private static string lastExternalOutputName;
        private static bool? inzoneConnected;
        private static string currentInputName;
        private static string lastLogLine;
        private static readonly object LogGate = new object();
        private static long pumpIterations;
        private static long pumpEmptySignals;
        // Touched only from the thread running Pump (Watch or SelfTest), so a plain int is fine.
        private static int consecutiveEmptySignals;

        // Ctrl/Alt/Shift/Win, generic and left/right variants: whichever form the modifier arrives as,
        // the high bit of GetAsyncKeyState is set while it is held.
        private static readonly int[] ModifierKeys = new int[]
        {
            0x11, 0xA2, 0xA3,   // Ctrl, LCtrl, RCtrl
            0x10, 0xA0, 0xA1,   // Shift, LShift, RShift
            0x12, 0xA4, 0xA5,   // Alt, LAlt, RAlt
            0x5B, 0x5C          // LWin, RWin
        };

        // -----------------------------------------------------------------
        // Integrity self-check
        //
        // A low-integrity process (token RID 0x1000, e.g. anything launched from a DSH sandbox)
        // cannot be trusted to run the injection-based self test: in most configurations UIPI
        // silently discards its SendInput keystrokes and Windows will not deliver key events to a
        // low-integrity low-level hook. The app is not broken in that case, the environment is, so
        // say so instead of failing mysteriously.
        //
        // This gate is deliberately conservative and is known to be pessimistic in at least one
        // sandbox that measured SendInput succeeding at low integrity. Refusing is safe - it
        // changes nothing - whereas running the test blind produces a wall of misleading FAILs.
        // -----------------------------------------------------------------

        public const int IntegrityLow = 0x1000;
        public const int IntegrityMedium = 0x2000;
        public const int IntegrityHigh = 0x3000;

        public static int CurrentIntegrityLevel()
        {
            try
            {
                IntPtr token;
                if (!Native.OpenProcessToken(Native.GetCurrentProcess(), 0x0008, out token)) return -1;
                try
                {
                    int size = 0;
                    Native.GetTokenInformation(token, 25, IntPtr.Zero, 0, out size);
                    if (size <= 0) return -1;
                    IntPtr buffer = Marshal.AllocHGlobal(size);
                    try
                    {
                        int returned;
                        if (!Native.GetTokenInformation(token, 25, buffer, size, out returned)) return -1;
                        IntPtr sid = Marshal.ReadIntPtr(buffer);
                        byte count = Marshal.ReadByte(Native.GetSidSubAuthorityCount(sid));
                        if (count == 0) return -1;
                        return Marshal.ReadInt32(Native.GetSidSubAuthority(sid, (uint)(count - 1)));
                    }
                    finally { Marshal.FreeHGlobal(buffer); }
                }
                finally { Native.CloseHandle(token); }
            }
            catch { return -1; }
        }

        public static string DescribeIntegrity(int level)
        {
            if (level == IntegrityLow) return "Low";
            if (level == IntegrityMedium) return "Medium";
            if (level == IntegrityHigh) return "High";
            if (level < 0) return "Unknown";
            return "0x" + level.ToString("X");
        }

        // Untrusted (RID 0x0000) is strictly more restrictive than Low, so anything at or below Low
        // is blocked. A negative value means the token could not be read at all and must NOT be
        // treated as blocked, or the gate would fire on a healthy process.
        public static bool IntegrityBlocksInput(int level)
        {
            return level >= 0 && level <= IntegrityLow;
        }

        public const string LowIntegrityWarning =
            "Warning: this process is running at low integrity; Windows will not deliver key events to the hook. Start AudioFlow from a normal window.";

        // -----------------------------------------------------------------
        // Logging
        // -----------------------------------------------------------------

        public static void Log(string message)
        {
            // The worker, state and main threads all log, and File.AppendAllText opens with
            // FileShare.Read, so concurrent appends would throw a sharing violation. Serialise them,
            // and only remember the line once it is actually on disk - otherwise a failed write is
            // suppressed forever by the dedupe check below.
            try
            {
                lock (LogGate)
                {
                    if (message == lastLogLine) return;
                    string path = Path.Combine(BaseDirectory, "activity.log");
                    if (File.Exists(path) && new FileInfo(path).Length > LogCapBytes) File.WriteAllText(path, "");
                    File.AppendAllText(path, DateTimeOffset.Now.ToString("o") + " " + message + Environment.NewLine);
                    lastLogLine = message;
                }
            }
            catch { }
        }

        // -----------------------------------------------------------------
        // Hook callback
        // -----------------------------------------------------------------

        private static bool ModifierHeld()
        {
            for (int i = 0; i < ModifierKeys.Length; i++)
                if ((Native.GetAsyncKeyState(ModifierKeys[i]) & 0x8000) != 0) return true;
            return false;
        }

        private static IntPtr HookProc(int nCode, IntPtr wParam, IntPtr lParam)
        {
            if (nCode < 0) return Native.CallNextHookEx(hookHandle, nCode, wParam, lParam);

            int message = wParam.ToInt32();
            bool isDown;
            if (message == Native.WM_KEYDOWN || message == Native.WM_SYSKEYDOWN) isDown = true;
            else if (message == Native.WM_KEYUP || message == Native.WM_SYSKEYUP) isDown = false;
            else return Native.CallNextHookEx(hookHandle, nCode, wParam, lParam);

            int vk = Marshal.ReadInt32(lParam, 0);

            // /probe is observe-only: never swallow, just record one line for the loop thread to print.
            if (probeMode)
            {
                ProbeLines.Enqueue(FormatProbeLine(isDown, vk, Marshal.ReadInt32(lParam, 4), Marshal.ReadInt32(lParam, 8)));
                return Native.CallNextHookEx(hookHandle, nCode, wParam, lParam);
            }

            // Unmapped keys pass through untouched; the balance table is never consulted for them.
            CompiledMapping mapping;
            if (vk < 0 || vk > 255 || !table.TryGetValue(vk, out mapping))
            {
                if (isDown) Interlocked.Increment(ref forwarded);
                return Native.CallNextHookEx(hookHandle, nCode, wParam, lParam);
            }

            // Keyup mirrors the decision taken on the matching keydown, whatever the modifier or
            // paused state is NOW. Without this the app can be left with an unbalanced key: hold
            // Ctrl, tap PageDown (passed through, app sees PageDown down), release Ctrl, release
            // PageDown -> the keyup would be swallowed and the app would still believe it is held. The mirror case
            // (swallowed down, modifier pressed, keyup with no matching down) is handled the same way.
            if (!isDown)
            {
                bool swallowed = swallowedVk[vk];
                swallowedVk[vk] = false;
                return swallowed ? (IntPtr)1 : Native.CallNextHookEx(hookHandle, nCode, wParam, lParam);
            }

            // Keydown, paused -> pass through.
            if (!remappingEnabled)
            {
                Interlocked.Increment(ref forwarded);
                swallowedVk[vk] = false;
                return Native.CallNextHookEx(hookHandle, nCode, wParam, lParam);
            }

            // Keydown, modifier policy (tri-state: per-mapping value overrides the global one).
            bool modifiers = ModifierHeld();
            if (mapping.PassThroughWithModifiers && modifiers)
            {
                Interlocked.Increment(ref forwarded);
                swallowedVk[vk] = false;
                return Native.CallNextHookEx(hookHandle, nCode, wParam, lParam);
            }
            if (mapping.RequireModifier && !modifiers)
            {
                Interlocked.Increment(ref forwarded);
                swallowedVk[vk] = false;
                return Native.CallNextHookEx(hookHandle, nCode, wParam, lParam);
            }

            // Keydown, swallow: remember it so the matching keyup is swallowed too, and queue the
            // work. Only keydown queues an action; Intercepted counts key presses, so three
            // PageDown presses are +3 even though six events are swallowed.
            swallowedVk[vk] = true;
            Interlocked.Increment(ref intercepted);
            Interlocked.Exchange(ref lastKeyTicks, DateTime.UtcNow.Ticks);
            Actions.Enqueue(mapping);
            ActionSignal.Set();
            return (IntPtr)1;
        }

        private static string FormatProbeLine(bool down, int vk, int scan, int flags)
        {
            string name = KeyTable.NameOf(vk);
            return DateTimeOffset.Now.ToString("o") + " " + (down ? "DOWN" : "UP") +
                " VK=0x" + vk.ToString("X2") +
                " (" + (name == null ? "unknown" : name) + ")" +
                " scan=0x" + (scan & 0xFF).ToString("X2") +
                " flags=0x" + (flags & 0xFF).ToString("X2");
        }

        // -----------------------------------------------------------------
        // Worker thread: the only place that may block, do COM or show a toast
        // -----------------------------------------------------------------

        private static void StartWorker()
        {
            workerStop = false;
            workerThread = new Thread(WorkerLoop);
            workerThread.IsBackground = true;
            workerThread.Name = "AudioFlow worker";
            workerThread.Start();
        }

        private static void WorkerLoop()
        {
            while (!workerStop || !Actions.IsEmpty)
            {
                CompiledMapping mapping;
                if (Actions.TryDequeue(out mapping))
                {
                    Perform(mapping);
                    continue;
                }
                if (autoAudioWorkerEnabled && DateTime.UtcNow >= nextAutoAudioPoll)
                {
                    nextAutoAudioPoll = DateTime.UtcNow.AddSeconds(1);
                    try { AutoAudioTick(); }
                    catch (Exception ex) { Log("Automatic audio check failed: " + ex.Message); }
                }
                ActionSignal.WaitOne(50);
            }
            autoAudioWorkerEnabled = false;
            if (workerAudio != null)
            {
                try { workerAudio.Dispose(); } catch { }
                workerAudio = null;
            }
        }

        private static void Perform(CompiledMapping mapping)
        {
            try
            {
                if (mapping.Action == ActionKind.OutputNext) CycleOutput(1);
                else if (mapping.Action == ActionKind.OutputPrev) CycleOutput(-1);
                if (currentSettings.LogInterceptedKeys) Log("Intercepted " + mapping.FromName + " -> " + mapping.ToAction);
            }
            catch (Exception ex)
            {
                Log("Action " + mapping.ToAction + " failed: " + ex.Message);
            }
        }

        private static void CycleOutput(int direction)
        {
            try
            {
                if (workerAudio == null) workerAudio = new AudioOutput();
                List<OutputDevice> cycle = ResolveCycle(workerAudio);
                if (cycle.Count == 0)
                {
                    Log("No active output devices match the configured cycle list; nothing to switch to.");
                    return;
                }
                // Every endpoint keeps its OWN master volume, so without this the level jumps on
                // every switch. Read it before the switch (it belongs to the device being left),
                // then write it onto the device being switched to.
                float carriedLevel = -1f;
                bool carriedMute = false;
                bool haveLevel = false;
                if (currentSettings.CarryVolumeAcrossDevices)
                {
                    try
                    {
                        carriedLevel = workerAudio.MasterVolume();
                        carriedMute = workerAudio.Muted();
                        haveLevel = true;
                    }
                    catch (Exception ex) { Log("Could not read the current volume: " + ex.Message); }
                }

                OutputDevice next = workerAudio.Cycle(cycle, direction);
                if (next == null)
                {
                    Log("Output cycle returned no device.");
                    return;
                }

                if (haveLevel) ApplyCarriedVolume(next, carriedLevel, carriedMute);
                if (autoAudioWorkerEnabled)
                {
                    RememberExternalOutput(next);
                    ReconcileMicrophone();
                }

                // 0 means "use Toast.DefaultDuration", so the duration lives in one place.
                if (currentSettings.ShowDeviceToast) Toast.Show("Output: " + ToastName(next.Name), 0);
                Log("Output: " + next.Name);
            }
            catch (Exception ex)
            {
                Log("Output switch failed: " + ex.Message);
                if (workerAudio != null)
                {
                    try { workerAudio.Dispose(); } catch { }
                    workerAudio = null;
                }
            }
        }

        // -----------------------------------------------------------------
        // Unified automatic output + microphone controller
        // -----------------------------------------------------------------

        private static bool Contains(string text, string fragment)
        {
            return !String.IsNullOrWhiteSpace(fragment) && text != null &&
                text.IndexOf(fragment, StringComparison.OrdinalIgnoreCase) >= 0;
        }

        private static bool IsHeadsetOutput(OutputDevice output)
        {
            return output != null &&
                (String.Equals(output.Id, currentSettings.HeadsetOutputId, StringComparison.OrdinalIgnoreCase) ||
                    Contains(output.Name, currentSettings.HeadsetOutputNameContains));
        }

        private static OutputDevice FindOutput(List<OutputDevice> outputs, string id, string name)
        {
            OutputDevice named = null;
            int matches = 0;
            for (int i = 0; i < outputs.Count; i++)
            {
                OutputDevice output = outputs[i];
                if (output == null) continue;
                if (String.Equals(output.Id, id, StringComparison.OrdinalIgnoreCase)) return output;
                if (Contains(output.Name, name)) { named = output; matches++; }
            }
            return matches == 1 ? named : null;
        }

        private static InputDevice FindInput(List<InputDevice> inputs, string id, string name)
        {
            InputDevice named = null;
            int matches = 0;
            for (int i = 0; i < inputs.Count; i++)
            {
                InputDevice input = inputs[i];
                if (input == null) continue;
                if (String.Equals(input.Id, id, StringComparison.OrdinalIgnoreCase)) return input;
                if (Contains(input.Name, name)) { named = input; matches++; }
            }
            return matches == 1 ? named : null;
        }

        private static OutputDevice CurrentOutput(List<OutputDevice> outputs)
        {
            string id = workerAudio.DefaultOutputId(1) ?? workerAudio.DefaultOutputId(0);
            if (id == null) return null;
            for (int i = 0; i < outputs.Count; i++)
                if (String.Equals(outputs[i].Id, id, StringComparison.OrdinalIgnoreCase)) return outputs[i];
            return null;
        }

        private static void LoadPreferences()
        {
            if (preferencesLoaded) return;
            preferencesLoaded = true;
            try
            {
                string path = Path.Combine(BaseDirectory, "preferences.json");
                if (!File.Exists(path)) return;
                Preferences saved = new JavaScriptSerializer().Deserialize<Preferences>(File.ReadAllText(path));
                if (saved != null)
                {
                    lastExternalOutputId = saved.LastExternalOutputId;
                    lastExternalOutputName = saved.LastExternalOutputName;
                }
            }
            catch (Exception ex) { Log("Could not load preferences.json: " + ex.Message); }
        }

        private static void RememberExternalOutput(OutputDevice output)
        {
            LoadPreferences();
            if (output == null || IsHeadsetOutput(output)) return;
            if (String.Equals(lastExternalOutputId, output.Id, StringComparison.OrdinalIgnoreCase)) return;
            lastExternalOutputId = output.Id;
            lastExternalOutputName = output.Name;
            try
            {
                Preferences state = new Preferences();
                state.LastExternalOutputId = output.Id;
                state.LastExternalOutputName = output.Name;
                File.WriteAllText(Path.Combine(BaseDirectory, "preferences.json"),
                    new JavaScriptSerializer().Serialize(state));
            }
            catch (Exception ex) { Log("Could not save preferences.json: " + ex.Message); }
        }

        private static void ReconcileMicrophone()
        {
            if (!currentSettings.AutoSwitchMicrophone) return;
            if (workerAudio == null) workerAudio = new AudioOutput();
            string outputId = workerAudio.DefaultOutputId(1) ?? workerAudio.DefaultOutputId(0);
            OutputDevice output = new OutputDevice();
            output.Id = outputId;
            output.Name = workerAudio.CurrentOutputName();
            bool headset = outputId != null && IsHeadsetOutput(output);
            List<InputDevice> inputs = workerAudio.ActiveInputs();
            InputDevice desk = FindInput(inputs, currentSettings.DefaultMicrophoneId,
                currentSettings.DefaultMicrophoneNameContains);
            InputDevice target = headset
                ? FindInput(inputs, currentSettings.HeadsetMicrophoneId, currentSettings.HeadsetMicrophoneNameContains)
                : desk;
            if (headset && target == null) target = desk;
            if (target == null)
            {
                currentInputName = null;
                return;
            }
            bool changed = false;
            for (int role = 0; role <= 2; role++)
            {
                if (!String.Equals(workerAudio.DefaultInputId(role), target.Id, StringComparison.OrdinalIgnoreCase))
                {
                    workerAudio.SetDefault(target.Id, role);
                    changed = true;
                }
            }
            currentInputName = target.Name;
            if (changed) Log("Microphone: " + target.Name + "; output: " + (output.Name ?? "none"));
        }

        private static void SelectAutomaticOutput(OutputDevice target, string reason)
        {
            float carriedLevel = -1f;
            bool carriedMute = false;
            bool haveLevel = false;
            if (currentSettings.CarryVolumeAcrossDevices)
            {
                carriedLevel = workerAudio.MasterVolume();
                carriedMute = workerAudio.Muted();
                haveLevel = true;
            }
            for (int role = 0; role <= 2; role++) workerAudio.SetDefault(target.Id, role);
            if (haveLevel) ApplyCarriedVolume(target, carriedLevel, carriedMute);
            RememberExternalOutput(target);
            if (currentSettings.ShowDeviceToast) Toast.Show("Auto output: " + ToastName(target.Name), 0);
            Log("Output: " + target.Name + " (" + reason + ")");
        }

        private static void AutoAudioTick()
        {
            LoadPreferences();
            if (!currentSettings.AutoSwitchOutput && !currentSettings.AutoSwitchMicrophone) return;
            if (workerAudio == null) workerAudio = new AudioOutput();

            bool? link = null;
            if (currentSettings.AutoSwitchOutput) link = InzoneHid.GetConnected();
            inzoneConnected = link;
            List<OutputDevice> outputs = workerAudio.ActiveOutputs();
            OutputDevice current = CurrentOutput(outputs);

            if (currentSettings.AutoSwitchOutput)
            {
                OutputDevice headset = FindOutput(outputs, currentSettings.HeadsetOutputId,
                    currentSettings.HeadsetOutputNameContains);
                bool budsNow = headset != null && (link.HasValue
                    ? link.Value : autoOutputInitialized && autoHeadsetActive);
                bool knownOff = headset == null || (link.HasValue && !link.Value);
                bool wasBuds = autoOutputInitialized ? autoHeadsetActive : IsHeadsetOutput(current);
                bool disconnected = knownOff && wasBuds && !budsNow;

                // Windows may choose its own fallback when the link drops. Do not
                // mistake that automatic choice for a manual speaker/TV preference.
                if (!disconnected && current != null && !IsHeadsetOutput(current))
                    RememberExternalOutput(current);

                if (budsNow && (!autoOutputInitialized || !autoHeadsetActive))
                {
                    if (current == null || !String.Equals(current.Id, headset.Id, StringComparison.OrdinalIgnoreCase))
                        SelectAutomaticOutput(headset, "headset connected");
                }
                else if (disconnected)
                {
                    OutputDevice target = null;
                    for (int i = 0; i < outputs.Count; i++)
                    {
                        OutputDevice candidate = outputs[i];
                        if (String.Equals(candidate.Id, lastExternalOutputId, StringComparison.OrdinalIgnoreCase) &&
                            !IsHeadsetOutput(candidate)) { target = candidate; break; }
                    }
                    if (target == null)
                        target = FindOutput(outputs, currentSettings.FallbackOutputId,
                            currentSettings.FallbackOutputNameContains);
                    if (target != null)
                    {
                        if (current == null || !String.Equals(current.Id, target.Id, StringComparison.OrdinalIgnoreCase))
                            SelectAutomaticOutput(target, "headset disconnected");
                    }
                    else Log("Headset disconnected; no previous or fallback output is available.");
                }
                autoOutputInitialized = true;
                autoHeadsetActive = budsNow;
            }
            ReconcileMicrophone();
        }

        // Windows adds an "N- " ordinal to a device name when several devices share it, and the
        // CoreAudio friendly name repeats the device name in parentheses. Neither helps in a short
        // on-screen toast, so fold them into one clean label:
        //   "Headphones (2- USB Headset)"                -> "Headphones (USB Headset)"
        //   "Speakers (Realtek(R) Audio)"                -> "Speakers"
        //   "USB Speakers (USB Audio)"                   -> "USB Speakers"
        private static string ToastName(string friendlyName)
        {
            if (String.IsNullOrEmpty(friendlyName)) return friendlyName;
            string trimmed = friendlyName.Trim();
            if (trimmed.Length == 0 || trimmed[trimmed.Length - 1] != ')') return StripOrdinal(trimmed);

            // Find the '(' matching the trailing ')'. A plain LastIndexOf('(') would cut a name
            // that already contains parentheses, e.g. "Realtek Digital Output (Realtek(R) Audio)".
            int depth = 0;
            int open = -1;
            for (int i = trimmed.Length - 1; i >= 0; i--)
            {
                if (trimmed[i] == ')') depth++;
                else if (trimmed[i] == '(')
                {
                    depth--;
                    if (depth == 0) { open = i; break; }
                }
            }
            if (open <= 0) return StripOrdinal(trimmed);

            string main = trimmed.Substring(0, open).Trim();
            string inner = StripOrdinal(trimmed.Substring(open + 1, trimmed.Length - open - 2).Trim());
            if (main.Length == 0) return inner;
            if (inner.Length == 0) return main;
            if (main.IndexOf(inner, StringComparison.OrdinalIgnoreCase) >= 0) return main;
            // The endpoint name is what the user renamed in Windows, so it wins whenever it is a
            // real name. Only a generic form-factor name ("Speakers", "Headphones") needs the
            // device name alongside it to stay meaningful.
            if (!IsGenericEndpointName(main)) return main;
            if (inner.IndexOf(main, StringComparison.OrdinalIgnoreCase) >= 0) return inner;
            return main + " (" + inner + ")";
        }

        private static readonly string[] GenericEndpointNames = new string[] {
            "speakers", "headphones", "headset", "microphone", "line in", "line out",
            "digital audio", "digital output", "spdif", "stereo mix", "aux", "primary sound"
        };

        private static bool IsGenericEndpointName(string name)
        {
            string lower = name.ToLowerInvariant();
            for (int i = 0; i < GenericEndpointNames.Length; i++)
                if (lower.StartsWith(GenericEndpointNames[i], StringComparison.Ordinal)) return true;
            return false;
        }

        // Removes the leading "2- " style ordinal Windows uses to disambiguate duplicate names.
        private static string StripOrdinal(string name)
        {
            if (String.IsNullOrEmpty(name)) return name;
            int i = 0;
            while (i < name.Length && name[i] >= '0' && name[i] <= '9') i++;
            if (i == 0 || i >= name.Length || name[i] != '-') return name;
            i++;
            while (i < name.Length && name[i] == ' ') i++;
            string rest = name.Substring(i);
            return rest.Length == 0 ? name : rest;
        }

        // The default output has already moved to `device` by the time this runs, and AudioOutput
        // acts on whatever the default is at the moment of the call, so this writes the level onto
        // the new device. A DeviceVolume entry, if one matches, overrides the carried level.
        private static void ApplyCarriedVolume(OutputDevice device, float carriedLevel, bool carriedMute)
        {
            try
            {
                float level = carriedLevel;
                DeviceVolumeRule pinned = MatchDeviceVolume(device.Name);
                if (pinned != null) level = (float)pinned.Volume;
                workerAudio.SetMasterVolume(level);
                workerAudio.SetMute(carriedMute);
                Log(string.Format("Volume {0:0.00}{1} on {2}{3}",
                    level, carriedMute ? " (muted)" : "", device.Name,
                    pinned != null ? " (from DeviceVolume)" : " (carried over)"));
            }
            catch (Exception ex)
            {
                Log("Could not apply the volume to the new device: " + ex.Message);
            }
        }

        private static DeviceVolumeRule MatchDeviceVolume(string friendlyName)
        {
            List<DeviceVolumeRule> settings = currentSettings.DeviceVolume;
            if (settings == null || String.IsNullOrEmpty(friendlyName)) return null;
            for (int i = 0; i < settings.Count; i++)
            {
                DeviceVolumeRule rule = settings[i];
                if (rule == null || String.IsNullOrWhiteSpace(rule.Name)) continue;
                if (friendlyName.IndexOf(rule.Name.Trim(), StringComparison.OrdinalIgnoreCase) >= 0) return rule;
            }
            return null;
        }

        // OutputCycle is an ordered list of name substrings. Non-empty: the active outputs whose
        // friendly name contains one of the substrings, in list order. Empty: every active output
        // in Windows enumeration order. Re-resolved on every switch so device changes are picked up.
        private static List<OutputDevice> ResolveCycle(AudioOutput audio)
        {
            List<OutputDevice> active = audio.ActiveOutputs();
            if (active == null) active = new List<OutputDevice>();
            List<string> filters = currentSettings.OutputCycle;
            if (filters == null || filters.Count == 0) return active;

            List<OutputDevice> result = new List<OutputDevice>();
            for (int i = 0; i < filters.Count; i++)
            {
                string token = filters[i];
                if (String.IsNullOrEmpty(token)) continue;
                for (int j = 0; j < active.Count; j++)
                {
                    OutputDevice device = active[j];
                    if (device == null || device.Name == null) continue;
                    if (device.Name.IndexOf(token, StringComparison.OrdinalIgnoreCase) < 0) continue;
                    bool seen = false;
                    for (int k = 0; k < result.Count; k++) if (result[k] == device) { seen = true; break; }
                    if (!seen) result.Add(device);
                }
            }
            return result;
        }

        // -----------------------------------------------------------------
        // Hook install / message pump
        // -----------------------------------------------------------------

        private static void InstallHook()
        {
            if (hookProc == null) hookProc = new LowLevelKeyboardProc(HookProc);
            hookHandle = Native.SetWindowsHookEx(Native.WH_KEYBOARD_LL, hookProc, Native.GetModuleHandle(null), 0);
        }

        private static void UninstallHook()
        {
            if (hookHandle != IntPtr.Zero)
            {
                Native.UnhookWindowsHookEx(hookHandle);
                hookHandle = IntPtr.Zero;
            }
        }

        // Windows silently drops low-level hooks whose callback exceeds LowLevelHooksTimeout
        // (300 ms by default), so the hook is re-installed every 300 s.
        private static void ReinstallHook()
        {
            UninstallHook();
            InstallHook();
            if (hookHandle == IntPtr.Zero) Log("Hook re-install failed (error " + Marshal.GetLastWin32Error() + "); retrying.");
            else Log("Hook re-installed by the 300 s watchdog.");
        }

        // Waits for the stop handle and/or input while keeping the thread pumpable, which is what
        // lets Windows deliver low-level hook callbacks. Never a bare GetMessage loop.
        // Returns false when the stop handle was signalled or WM_QUIT arrived.
        private static bool Pump(uint timeoutMs, IntPtr[] handles)
        {
            Interlocked.Increment(ref pumpIterations);
            uint count = handles == null ? 0u : (uint)handles.Length;
            // QS_ALLINPUT is required, not just convenient: an A/B run with a narrower mask
            // (QS_ALLINPUT minus QS_SENDMESSAGE) made Windows stop delivering low-level hook
            // callbacks entirely, so /selftest saw zero intercepted keys. Do not narrow it.
            uint result = Native.MsgWaitForMultipleObjects(count, handles == null ? new IntPtr[0] : handles,
                false, timeoutMs, Native.QS_ALLINPUT);
            if (result == Native.WAIT_FAILED)
            {
                // Without this the loop would treat the failure as an ordinary timeout and spin
                // forever with a silently dead remap. Fail loudly so Watch/SelfTest can exit.
                Log("MsgWaitForMultipleObjects failed (error " + Marshal.GetLastWin32Error() + "); stopping.");
                return false;
            }
            if (count > 0 && result == Native.WAIT_OBJECT_0) return false;
            if (result == Native.WAIT_OBJECT_0 + count)
            {
                bool dispatched = false;
                MSG msg;
                while (Native.PeekMessage(out msg, IntPtr.Zero, 0, 0, Native.PM_REMOVE))
                {
                    dispatched = true;
                    if (msg.message == Native.WM_QUIT) return false;
                    Native.TranslateMessage(ref msg);
                    Native.DispatchMessage(ref msg);
                }
                // MsgWaitForMultipleObjects reported input but the queue yielded nothing to
                // retrieve. That is the signature of a message PeekMessage cannot remove (a sent
                // message, QS_SENDMESSAGE), and it makes the caller's loop spin at a full core.
                if (!dispatched)
                {
                    Interlocked.Increment(ref pumpEmptySignals);
                    // Belt and braces: even if some other wake-up source behaves the same way, a
                    // spurious wake-up must never become a busy loop. Sleeping here only delays
                    // hook callbacks by 10 ms, well inside the 300 ms budget Windows allows.
                    if (++consecutiveEmptySignals > 3) Thread.Sleep(10);
                }
                else consecutiveEmptySignals = 0;
            }
            return true;
        }

        // -----------------------------------------------------------------
        // settings.json
        // -----------------------------------------------------------------

        public static Settings LoadSettings()
        {
            string path = Path.Combine(BaseDirectory, "settings.json");
            if (!File.Exists(path))
                throw new InvalidOperationException("settings.json was not found next to the executable (" + path +
                    "). Run AudioFlow.CommandLine.exe /setup to create it.");

            Settings settings;
            try
            {
                settings = new JavaScriptSerializer().Deserialize<Settings>(File.ReadAllText(path));
            }
            catch (Exception ex)
            {
                throw new InvalidOperationException("settings.json is not valid JSON: " + ex.Message);
            }
            if (settings == null) throw new InvalidOperationException("settings.json is empty.");
            if (settings.Mappings == null || settings.Mappings.Count == 0)
                throw new InvalidOperationException("settings.json must contain at least one entry in \"Mappings\".");
            if (settings.OutputCycle == null) settings.OutputCycle = new List<string>();
            if (settings.DeviceVolume == null) settings.DeviceVolume = new List<DeviceVolumeRule>();
            if (settings.AutoSwitchOutput && String.IsNullOrWhiteSpace(settings.HeadsetOutputId) &&
                String.IsNullOrWhiteSpace(settings.HeadsetOutputNameContains))
                throw new InvalidOperationException("AutoSwitchOutput is enabled but no headset output is configured. " +
                    "Run AudioFlow.CommandLine.exe /setup or set HeadsetOutputNameContains in settings.json.");
            if (settings.AutoSwitchMicrophone &&
                String.IsNullOrWhiteSpace(settings.DefaultMicrophoneNameContains) &&
                String.IsNullOrWhiteSpace(settings.DefaultMicrophoneId))
                throw new InvalidOperationException("AutoSwitchMicrophone is enabled but no default microphone is configured. " +
                    "Run AudioFlow.CommandLine.exe /setup or set DefaultMicrophoneNameContains in settings.json.");
            for (int i = 0; i < settings.DeviceVolume.Count; i++)
            {
                DeviceVolumeRule volumeRule = settings.DeviceVolume[i];
                string where = "DeviceVolume[" + i.ToString() + "]";
                if (volumeRule == null) throw new InvalidOperationException(where + " is null.");
                if (String.IsNullOrWhiteSpace(volumeRule.Name))
                    throw new InvalidOperationException(where + " has no \"Name\" device-name fragment.");
                if (volumeRule.Volume < 0.0 || volumeRule.Volume > 1.0)
                    throw new InvalidOperationException(where + ": \"Volume\" must be between 0 and 1.");
            }

            HashSet<int> seen = new HashSet<int>();
            for (int i = 0; i < settings.Mappings.Count; i++)
            {
                Mapping mapping = settings.Mappings[i];
                string where = "Mappings[" + i.ToString() + "]";
                if (mapping == null) throw new InvalidOperationException(where + " is null.");
                if (String.IsNullOrWhiteSpace(mapping.From))
                    throw new InvalidOperationException(where + " has no \"From\" key name.");
                if (String.IsNullOrWhiteSpace(mapping.To))
                    throw new InvalidOperationException(where + " has no \"To\" action.");

                int vk;
                if (!KeyTable.TryVk(mapping.From.Trim(), out vk))
                    throw new InvalidOperationException(where + ": unknown source key \"" + mapping.From +
                        "\". Use F1..F24, PageUp, PageDown or a media key name.");
                if (!seen.Add(vk))
                    throw new InvalidOperationException(where + ": duplicate source key \"" + mapping.From + "\".");

                ActionKind action;
                if (!ActionTable.TryParse(mapping.To.Trim(), out action))
                    throw new InvalidOperationException(where + ": unknown target \"" + mapping.To +
                        "\". Use OutputNext or OutputPrev.");

                // Both true means the key passes through whether or not a modifier is held, so it can
                // never fire. Reject it here rather than shipping a key that silently does nothing.
                bool effectivePassThrough = mapping.PassThroughWithModifiers.HasValue
                    ? mapping.PassThroughWithModifiers.Value
                    : settings.PassThroughWithModifiers;
                if (mapping.RequireModifier && effectivePassThrough)
                    throw new InvalidOperationException(where + ": \"RequireModifier\": true cannot be combined with an effective " +
                        "\"PassThroughWithModifiers\": true - the key would pass through whether or not a modifier is held.");
            }
            return settings;
        }

        public static Dictionary<int, CompiledMapping> BuildTable(Settings settings)
        {
            Dictionary<int, CompiledMapping> result = new Dictionary<int, CompiledMapping>();
            for (int i = 0; i < settings.Mappings.Count; i++)
            {
                Mapping mapping = settings.Mappings[i];
                int vk;
                KeyTable.TryVk(mapping.From.Trim(), out vk);
                ActionKind action;
                ActionTable.TryParse(mapping.To.Trim(), out action);

                CompiledMapping compiled = new CompiledMapping();
                compiled.FromName = KeyTable.NameOf(vk);
                compiled.Action = action;
                compiled.ToAction = mapping.To.Trim();
                compiled.PassThroughWithModifiers = mapping.PassThroughWithModifiers.HasValue
                    ? mapping.PassThroughWithModifiers.Value
                    : settings.PassThroughWithModifiers;
                compiled.RequireModifier = mapping.RequireModifier;
                result[vk] = compiled;
            }
            return result;
        }

        public static List<MappingView> MappingViews(Settings settings)
        {
            List<MappingView> views = new List<MappingView>();
            for (int i = 0; i < settings.Mappings.Count; i++)
            {
                Mapping mapping = settings.Mappings[i];
                MappingView view = new MappingView();
                view.From = mapping.From;
                view.To = mapping.To;
                view.PassThroughWithModifiers = mapping.PassThroughWithModifiers;
                view.RequireModifier = mapping.RequireModifier;
                views.Add(view);
            }
            return views;
        }

        // -----------------------------------------------------------------
        // status.json
        // -----------------------------------------------------------------

        public static void WriteState(bool force)
        {
            long now = DateTime.UtcNow.Ticks;
            if (!force && now - lastStateWriteTicks < TimeSpan.TicksPerSecond) return;
            lastStateWriteTicks = now;
            try
            {
                long last = Interlocked.Read(ref lastKeyTicks);
                Dictionary<string, object> state = new Dictionary<string, object>();
                state["Utc"] = DateTime.UtcNow.ToString("o");
                state["StartedUtc"] = startedUtc.ToString("o");
                state["RemappingEnabled"] = remappingEnabled;
                state["AutomaticAudio"] = autoAudioWorkerEnabled;
                state["InzoneConnected"] = inzoneConnected.HasValue ? (object)inzoneConnected.Value : null;
                state["DefaultInput"] = currentInputName;
                state["LastExternalOutput"] = lastExternalOutputName;
                state["Intercepted"] = Interlocked.Read(ref intercepted);
                state["Forwarded"] = Interlocked.Read(ref forwarded);
                state["LastKeyUtc"] = last == 0 ? null : new DateTime(last, DateTimeKind.Utc).ToString("o");
                // The watcher reports its OWN cpu here, because /status runs in a different process
                // and would otherwise report its own (meaningless) numbers. A healthy AudioFlow sits
                // at a fraction of one percent; anything near 100 means a spinning loop.
                try
                {
                    using (Process self = Process.GetCurrentProcess())
                    {
                        double cpu = self.TotalProcessorTime.TotalSeconds;
                        double wall = (DateTime.Now - self.StartTime).TotalSeconds;
                        state["CpuSeconds"] = Math.Round(cpu, 1);
                        state["UptimeSeconds"] = Math.Round(wall, 1);
                        state["AverageCpuPercent"] = wall > 1 ? Math.Round(cpu / wall * 100.0, 2) : 0.0;
                        state["PumpIterations"] = Interlocked.Read(ref pumpIterations);
                        state["PumpEmptySignals"] = Interlocked.Read(ref pumpEmptySignals);
                    }
                }
                catch { }

                string path = Path.Combine(BaseDirectory, "status.json");
                string temp = path + ".tmp";
                File.WriteAllText(temp, new JavaScriptSerializer().Serialize(state));
                try
                {
                    if (File.Exists(path)) File.Replace(temp, path, null);
                    else File.Move(temp, path);
                }
                catch (Exception)
                {
                    // File.Replace (ReplaceFile) needs DELETE access to the destination, which some
                    // sandboxes deny. Delete + Move is not atomic: a reader can briefly see no file
                    // at all, which TryReadState treats as "no data" and /status reports as null
                    // counters. That window is a few microseconds and is accepted.
                    if (File.Exists(path)) File.Delete(path);
                    File.Move(temp, path);
                }
            }
            catch (Exception ex)
            {
                Log("status.json write failed: " + ex.Message);
            }
        }

        private static bool TryReadState(out long interceptedValue, out long forwardedValue)
        {
            interceptedValue = 0;
            forwardedValue = 0;
            try
            {
                string path = Path.Combine(BaseDirectory, "status.json");
                if (!File.Exists(path)) return false;
                Dictionary<string, object> state =
                    new JavaScriptSerializer().Deserialize<Dictionary<string, object>>(File.ReadAllText(path));
                if (state == null) return false;
                object value;
                if (!state.TryGetValue("Intercepted", out value) || value == null) return false;
                interceptedValue = Convert.ToInt64(value);
                if (state.TryGetValue("Forwarded", out value) && value != null) forwardedValue = Convert.ToInt64(value);
                lastStateSnapshot = state;
                return true;
            }
            catch { return false; }
        }

        // The watcher's own numbers, as of the last status.json write. /status runs in a different
        // process, so this is the only way it can report the watcher's cpu rather than its own.
        private static Dictionary<string, object> lastStateSnapshot;

        private static object StateValue(string key)
        {
            if (lastStateSnapshot == null) return null;
            object value;
            return lastStateSnapshot.TryGetValue(key, out value) ? value : null;
        }

        // -----------------------------------------------------------------
        // Named kernel object probes
        // -----------------------------------------------------------------

        public static bool IsWatchRunning()
        {
            try
            {
                using (Mutex mutex = Mutex.OpenExisting(MutexName))
                {
                    bool free;
                    try { free = mutex.WaitOne(0, false); }
                    catch (AbandonedMutexException) { free = true; }
                    if (free)
                    {
                        mutex.ReleaseMutex();
                        return false;
                    }
                    return true;
                }
            }
            catch (WaitHandleCannotBeOpenedException) { return false; }
        }

        public static bool IsRemappingEnabled()
        {
            try
            {
                using (EventWaitHandle enabled = EventWaitHandle.OpenExisting(EnabledName))
                    return enabled.WaitOne(0);
            }
            catch (WaitHandleCannotBeOpenedException) { return false; }
        }

        // -----------------------------------------------------------------
        // Commands
        // -----------------------------------------------------------------

        public static int Stop()
        {
            // The event is the fast path; the request file is the path that still works when this
            // process is not allowed to signal an elevated AudioFlow.
            WriteRequest(StopRequestFile);
            try
            {
                using (EventWaitHandle stop = EventWaitHandle.OpenExisting(StopName)) stop.Set();
            }
            catch (WaitHandleCannotBeOpenedException) { }
            catch (UnauthorizedAccessException) { }
            return 0;
        }

        private static void WriteRequest(string fileName)
        {
            try { File.WriteAllText(Path.Combine(BaseDirectory, fileName), DateTime.UtcNow.ToString("o")); }
            catch { }
        }

        // True when the request file was present. The file is consumed either way, so a stale
        // request cannot fire twice.
        private static bool ConsumeRequest(string fileName)
        {
            try
            {
                string path = Path.Combine(BaseDirectory, fileName);
                if (!File.Exists(path)) return false;
                File.Delete(path);
                return true;
            }
            catch { return false; }
        }

        private static void ClearRequests()
        {
            ConsumeRequest(StopRequestFile);
            ConsumeRequest(ToggleRequestFile);
        }

        public static int Toggle()
        {
            Dictionary<string, object> result = new Dictionary<string, object>();
            if (!IsWatchRunning())
            {
                result["Running"] = false;
                result["RemappingEnabled"] = false;
                result["Message"] = "AudioFlow /watch is not running, so there is nothing to toggle.";
                Console.WriteLine(new JavaScriptSerializer().Serialize(result));
                return 0;
            }
            try
            {
                using (EventWaitHandle enabled = EventWaitHandle.OpenExisting(EnabledName))
                {
                    bool now;
                    if (enabled.WaitOne(0)) { enabled.Reset(); now = false; }
                    else { enabled.Set(); now = true; }
                    result["Running"] = true;
                    result["RemappingEnabled"] = now;
                    Console.WriteLine(new JavaScriptSerializer().Serialize(result));
                }
            }
            catch (WaitHandleCannotBeOpenedException)
            {
                result["Running"] = true;
                result["RemappingEnabled"] = false;
                result["Message"] = "AudioFlow /watch is running but its enabled event is missing.";
                Console.WriteLine(new JavaScriptSerializer().Serialize(result));
            }
            catch (UnauthorizedAccessException)
            {
                // AudioFlow is elevated, so a normal console may not write to its event. Ask the
                // watcher to flip it instead; reading the state is still allowed.
                WriteRequest(ToggleRequestFile);
                result["Running"] = true;
                result["RemappingEnabled"] = IsRemappingEnabled();
                result["Message"] = "AudioFlow is running elevated, so the toggle was requested through the app folder. " +
                    "Run /status again in a moment to see the new state.";
                Console.WriteLine(new JavaScriptSerializer().Serialize(result));
            }
            return 0;
        }

        public static int Status()
        {
            Dictionary<string, object> status = new Dictionary<string, object>();
            status["Utc"] = DateTime.UtcNow.ToString("o");
            status["Running"] = IsWatchRunning();
            status["RemappingEnabled"] = IsRemappingEnabled();

            bool configOk = true;
            string configError = null;
            try
            {
                status["Mappings"] = MappingViews(LoadSettings());
            }
            catch (Exception ex)
            {
                configOk = false;
                configError = ex.Message;
                status["Mappings"] = null;
                status["ConfigError"] = configError;
            }

            long interceptedValue;
            long forwardedValue;
            bool haveState = TryReadState(out interceptedValue, out forwardedValue);
            status["Intercepted"] = haveState ? (object)interceptedValue : null;
            status["Forwarded"] = haveState ? (object)forwardedValue : null;
            status["AutomaticAudio"] = StateValue("AutomaticAudio");
            status["InzoneConnected"] = StateValue("InzoneConnected");
            status["DefaultInput"] = StateValue("DefaultInput");
            status["LastExternalOutput"] = StateValue("LastExternalOutput");

            try
            {
                using (AudioOutput audio = new AudioOutput())
                {
                    status["DefaultOutput"] = audio.CurrentOutputName();
                    status["MasterVolume"] = audio.MasterVolume();
                    status["Muted"] = audio.Muted();
                }
            }
            catch (Exception ex)
            {
                status["DefaultOutput"] = null;
                status["MasterVolume"] = null;
                status["Muted"] = null;
                status["AudioError"] = ex.Message;
            }

            // Reported by the watcher through status.json, so these describe the background process
            // rather than this short-lived /status process.
            status["CpuSeconds"] = StateValue("CpuSeconds");
            status["UptimeSeconds"] = StateValue("UptimeSeconds");
            status["AverageCpuPercent"] = StateValue("AverageCpuPercent");
            status["PumpIterations"] = StateValue("PumpIterations");
            status["PumpEmptySignals"] = StateValue("PumpEmptySignals");

            Console.WriteLine(new JavaScriptSerializer().Serialize(status));
            if (!configOk)
            {
                Console.Error.WriteLine(configError);
                return 1;
            }
            return 0;
        }

        public static int Watch()
        {
            using (Mutex mutex = new Mutex(false, MutexName))
            {
                bool owned;
                try { owned = mutex.WaitOne(0, false); }
                catch (AbandonedMutexException) { owned = true; }
                if (!owned)
                {
                    // Say so rather than returning a silent success: this is the one case where a
                    // caller cannot tell "started" from "already running".
                    Console.Error.WriteLine("AudioFlow /watch is already running; this instance exits.");
                    return 0;
                }

                // Drop any request left behind by a previous session, so a stale file cannot stop
                // this instance the moment it starts.
                ClearRequests();

                try
                {
                    using (EventWaitHandle stop = new EventWaitHandle(false, EventResetMode.ManualReset, StopName))
                    using (EventWaitHandle enabled = new EventWaitHandle(true, EventResetMode.ManualReset, EnabledName))
                    {
                        stop.Reset();
                        enabled.Set();

                        Settings settings = LoadSettings();
                        currentSettings = settings;
                        table = BuildTable(settings);
                        remappingEnabled = true;
                        probeMode = false;
                        shuttingDown = false;
                        startedUtc = DateTime.UtcNow;
                        Interlocked.Exchange(ref intercepted, 0);
                        Interlocked.Exchange(ref forwarded, 0);
                        Interlocked.Exchange(ref lastKeyTicks, 0);
                        Log("Started with " + settings.Mappings.Count + " mapping(s) from settings.json.");
                        int integrity = CurrentIntegrityLevel();
                        if (IntegrityBlocksInput(integrity)) Log(LowIntegrityWarning);

                        autoAudioWorkerEnabled = true;
                        nextAutoAudioPoll = DateTime.MinValue;
                        autoOutputInitialized = false;
                        autoHeadsetActive = false;
                        preferencesLoaded = false;
                        inzoneConnected = null;
                        currentInputName = null;
                        StartWorker();
                        Thread stateThread = new Thread(StateLoop);
                        stateThread.IsBackground = true;
                        stateThread.Name = "AudioFlow state writer";
                        stateThread.Start();
                        Thread monitorThread = new Thread(EnabledMonitorLoop);
                        monitorThread.IsBackground = true;
                        monitorThread.Name = "AudioFlow enabled monitor";
                        monitorThread.Start(enabled);

                        InstallHook();
                        if (hookHandle == IntPtr.Zero)
                            Log("Hook install failed (error " + Marshal.GetLastWin32Error() + "); retrying.");
                        else
                            Log("Keyboard hook installed.");

                        IntPtr[] handles = new IntPtr[] { stop.SafeWaitHandle.DangerousGetHandle() };
                        DateTime nextHookCheck = DateTime.UtcNow.AddSeconds(hookHandle == IntPtr.Zero ? HookRetrySeconds : HookWatchdogSeconds);
                        DateTime nextRateCheck = DateTime.UtcNow.AddSeconds(1);
                        long lastIterations = 0, lastEmptySignals = 0;
                        while (true)
                        {
                            if (stop.WaitOne(0)) break;
                            if (!Pump(1000, handles)) break;
                            // Requests written by a normal console while this process is elevated.
                            if (ConsumeRequest(StopRequestFile)) break;
                            if (ConsumeRequest(ToggleRequestFile))
                            {
                                if (enabled.WaitOne(0)) enabled.Reset();
                                else enabled.Set();
                            }
                            if (DateTime.UtcNow >= nextRateCheck)
                            {
                                // Self-diagnostic: a healthy pump wakes about once a second. Anything
                                // far above that means the loop is spinning and burning a core, which
                                // is worth a log line rather than silent battery drain.
                                long iterations = Interlocked.Read(ref pumpIterations);
                                long emptySignals = Interlocked.Read(ref pumpEmptySignals);
                                long delta = iterations - lastIterations;
                                if (delta > 50)
                                    Log("Pump loop ran " + delta + " times in one second (" +
                                        (emptySignals - lastEmptySignals) + " of them with nothing to dispatch).");
                                lastIterations = iterations;
                                lastEmptySignals = emptySignals;
                                nextRateCheck = DateTime.UtcNow.AddSeconds(1);
                            }
                            if (DateTime.UtcNow >= nextHookCheck)
                            {
                                ReinstallHook();
                                nextHookCheck = DateTime.UtcNow.AddSeconds(hookHandle == IntPtr.Zero ? HookRetrySeconds : HookWatchdogSeconds);
                            }
                        }

                        UninstallHook();
                        shuttingDown = true;
                        workerStop = true;
                        ActionSignal.Set();
                        if (workerThread != null) workerThread.Join(3000);
                        stateThread.Join(3000);
                        monitorThread.Join(3000);
                        // Only after the enabled-monitor thread has stopped, so it cannot set this
                        // back to true between here and the final status.json write.
                        remappingEnabled = false;
                        WriteState(true);
                        Log("Stopped.");
                    }
                }
                finally { mutex.ReleaseMutex(); }
            }
            return 0;
        }

        private static void StateLoop()
        {
            while (!shuttingDown)
            {
                WriteState(false);
                for (int i = 0; i < 10 && !shuttingDown; i++) Thread.Sleep(100);
            }
        }

        private static void EnabledMonitorLoop(object state)
        {
            EventWaitHandle enabled = (EventWaitHandle)state;
            while (!shuttingDown)
            {
                // WaitOne(100) returns IMMEDIATELY while the event is set - and "set" is the normal,
                // remapping-enabled state - so waiting on it turned this into a busy loop that burned
                // a full CPU core for as long as remapping was on (measured: 96% of a core, 105 hours
                // over a week). Poll the state and sleep explicitly instead; ten checks a second is
                // free and the hook reads the cached flag, so the toggle still takes effect at once.
                remappingEnabled = enabled.WaitOne(0);
                Thread.Sleep(100);
            }
        }

        public static int Probe(int seconds)
        {
            if (seconds < 1) seconds = 1;
            if (seconds > 60) seconds = 60;

            probeMode = true;
            remappingEnabled = false;
            Console.WriteLine("AudioFlow observe-only probe: nothing is intercepted or swallowed in this mode.");
            if (IntegrityBlocksInput(CurrentIntegrityLevel()))
            {
                Console.WriteLine("Warning: this process is running at low integrity; Windows will not deliver key events to the hook.");
                Console.WriteLine("This probe will therefore report 0 events. Start AudioFlow from a normal window to see your keys.");
            }
            Console.WriteLine("Press your mapped output-switch keys now (Page Up / Page Down by default).");
            Console.WriteLine("Observing for " + seconds + " second(s)...");

            InstallHook();
            if (hookHandle == IntPtr.Zero)
            {
                Console.Error.WriteLine("Failed to install the keyboard hook (error " + Marshal.GetLastWin32Error() + ").");
                return 1;
            }

            DateTime deadline = DateTime.UtcNow.AddSeconds(seconds);
            int count = 0;
            while (DateTime.UtcNow < deadline)
            {
                double remaining = (deadline - DateTime.UtcNow).TotalMilliseconds;
                uint wait = (uint)Math.Max(50.0, Math.Min(200.0, remaining));
                if (!Pump(wait, null)) break;
                count += DrainProbeLines();
            }
            UninstallHook();
            count += DrainProbeLines();
            Console.WriteLine("Probe finished. " + count + " key event(s) observed.");
            return 0;
        }

        private static int DrainProbeLines()
        {
            int count = 0;
            string line;
            while (ProbeLines.TryDequeue(out line))
            {
                Console.WriteLine(line);
                count++;
            }
            return count;
        }

        // -----------------------------------------------------------------
        // /selftest
        // -----------------------------------------------------------------

        private static ManualResetEvent selfTestStop;
        private static ManualResetEvent selfTestReady;
        private static bool selfTestHookInstalled;
        private static int selfTestHookError;

        public static int SelfTest()
        {
            List<Check> checks = new List<Check>();
            bool restoredVolume = false;
            bool restoredOutput = false;
            string originalOutputName = null;
            string finalOutputName = null;
            float originalVolume = 0f;
            bool originalMute = false;
            List<string> originalDefaults = new List<string>();
            bool haveOriginal = false;
            AudioOutput audio = null;
            Thread hookThread = null;

            // Environment gate: in most configurations a low-integrity process cannot inject keys
            // (UIPI drops them silently) and cannot receive them in a low-level hook. Reporting a
            // wall of FAILs would be misleading, so skip with a distinct exit code instead.
            int integrity = CurrentIntegrityLevel();
            if (IntegrityBlocksInput(integrity))
            {
                Dictionary<string, object> blocked = new Dictionary<string, object>();
                blocked["Checks"] = checks;
                blocked["OverallPass"] = false;
                blocked["Skipped"] = true;
                blocked["EnvironmentBlocked"] = true;
                blocked["IntegrityLevel"] = DescribeIntegrity(integrity);
                blocked["Reason"] = "This process is running at low integrity. In most configurations Windows then discards " +
                    "SendInput keystrokes and will not deliver key events to a low-integrity low-level hook, so the end-to-end " +
                    "assertions cannot give a trustworthy result here. Start AudioFlow from a normal (non-sandboxed) window " +
                    "and run /selftest there.";
                blocked["AudioStateTouched"] = false;
                Console.Error.WriteLine("AudioFlow /selftest: skipped (exit code 2). " + blocked["Reason"]);
                Console.WriteLine(new JavaScriptSerializer().Serialize(blocked));
                return 2;
            }

            if (IsWatchRunning())
            {
                Console.Error.WriteLine("AudioFlow /watch is running. Run /stop first: /selftest refuses to run while another instance holds the single-instance mutex.");
                Console.WriteLine(new JavaScriptSerializer().Serialize(SelfTestResult(checks, false, false, false, null, null, 0f, false)));
                return 1;
            }

            Settings settings;
            try
            {
                settings = LoadSettings();
            }
            catch (Exception ex)
            {
                Console.Error.WriteLine(ex.Message);
                Console.WriteLine(new JavaScriptSerializer().Serialize(SelfTestResult(checks, false, false, false, null, null, 0f, false)));
                return 1;
            }

            currentSettings = settings;
            table = BuildTable(settings);
            remappingEnabled = true;
            probeMode = false;
            shuttingDown = false;
            Interlocked.Exchange(ref intercepted, 0);
            Interlocked.Exchange(ref forwarded, 0);
            Interlocked.Exchange(ref lastKeyTicks, 0);

            try
            {
                audio = new AudioOutput();
                originalVolume = audio.MasterVolume();
                originalMute = audio.Muted();
                originalOutputName = audio.CurrentOutputName();
                for (int role = 0; role < 3; role++) originalDefaults.Add(audio.DefaultOutputId(role));
                haveOriginal = true;

                audio.SetMasterVolume(0.50f);
                audio.SetMute(false);
                Thread.Sleep(150);

                autoAudioWorkerEnabled = false; // selftest owns every audio change and restores it
                StartWorker();
                selfTestStop = new ManualResetEvent(false);
                selfTestReady = new ManualResetEvent(false);
                hookThread = new Thread(SelfTestHookThread);
                hookThread.IsBackground = true;
                hookThread.Name = "AudioFlow selftest hook";
                hookThread.Start();
                if (!selfTestReady.WaitOne(5000))
                    throw new InvalidOperationException("The keyboard hook did not install within 5 seconds.");
                // Distinguish "the hook never installed" from "the hook installed but saw nothing":
                // the former would otherwise show up as a wall of misleading FAILs.
                if (!selfTestHookInstalled)
                    throw new InvalidOperationException("The keyboard hook failed to install (error " +
                        selfTestHookError.ToString() + "); the selftest cannot run.");

                // --- unmapped key: passed through unchanged ------------------------------
                float nativeVolume = audio.MasterVolume();
                bool nativeMute = audio.Muted();
                long nativeBefore = Intercepted();
                InjectKey(Native.VK_F9, false);
                Thread.Sleep(150);
                long nativeDelta = Intercepted() - nativeBefore;
                AddCheck(checks, "Unmapped F9 is NOT intercepted",
                    "Intercepted +0", "Intercepted +" + nativeDelta.ToString(), nativeDelta == 0);
                AddCheck(checks, "Unmapped F9 leaves volume and mute unchanged",
                    "volume and mute unchanged", "volume=" + Format(audio.MasterVolume()) + ", muted=" + audio.Muted(),
                    Math.Abs(audio.MasterVolume() - nativeVolume) < 0.0001f && audio.Muted() == nativeMute);

                // --- Ctrl+PageDown: Page Down is taken over completely -------------------
                // The action itself may switch the user's output device (that is the point of the
                // mapping); the device is restored in the finally block and the check only asserts
                // the interception counter.
                List<OutputDevice> active = null;
                try { active = audio.ActiveOutputs(); }
                catch (Exception ex) { Log("ActiveOutputs failed during /selftest: " + ex.Message); }
                if (active != null && active.Count >= 2)
                {
                    long takeoverBefore = Intercepted();
                    InjectWithCtrl(Native.VK_PAGEDOWN, true);
                    Thread.Sleep(150);
                    long takeoverAfter = Intercepted();
                    AddCheck(checks, "Ctrl+PageDown IS intercepted (Page Down fully taken over)",
                        "Intercepted +1", "Intercepted +" + (takeoverAfter - takeoverBefore).ToString(),
                        takeoverAfter > takeoverBefore);
                    Thread.Sleep(500);   // let the device switch and the toast settle before restoring
                }
                else
                {
                    AddCheck(checks, "Ctrl+PageDown IS intercepted (Page Down fully taken over)",
                        "Intercepted +1", "skipped: fewer than 2 active output devices", true);
                }

            }
            catch (Exception ex)
            {
                AddCheck(checks, "Selftest ran to completion", "no exception", ex.Message, false);
                Log("Selftest error: " + ex.ToString());
            }
            finally
            {
                if (selfTestStop != null) selfTestStop.Set();
                if (hookThread != null) hookThread.Join(3000);
                UninstallHook();
                workerStop = true;
                ActionSignal.Set();
                if (workerThread != null) workerThread.Join(3000);

                try
                {
                    if (haveOriginal && audio != null)
                    {
                        // Order matters. AudioOutput resolves the default multimedia endpoint on every
                        // call, so MasterVolume/SetMasterVolume/Muted/SetMute always act on whatever the
                        // default is AT THAT MOMENT. The Ctrl+PageDown check has already switched it, so
                        // the three default roles must be restored FIRST; restoring the volume first
                        // would apply it to the device we are about to switch away from and leave the
                        // original device at the selftest's 0.50/unmuted state.
                        for (int role = 0; role < 3; role++)
                        {
                            string id = originalDefaults[role];
                            if (!String.IsNullOrEmpty(id) && audio.DefaultOutputId(role) != id) audio.SetDefault(id, role);
                        }
                        Thread.Sleep(300);
                    }
                }
                catch (Exception ex)
                {
                    Console.Error.WriteLine("Restoring the default output device failed: " + ex.Message);
                    Log("Restoring the default output device failed: " + ex.Message);
                }

                // Deliberately a separate try block. If the device restore above throws - for
                // instance because a device disappeared between the snapshot and now - the volume
                // and mute must still be put back, or the user is left at the selftest's
                // 0.50/unmuted state. That is the one failure path that must never happen.
                try
                {
                    if (haveOriginal && audio != null)
                    {
                        audio.SetMasterVolume(originalVolume);
                        audio.SetMute(originalMute);
                        Thread.Sleep(300);
                    }
                }
                catch (Exception ex)
                {
                    Console.Error.WriteLine("Restoring the volume failed: " + ex.Message);
                    Log("Restoring the volume failed: " + ex.Message);
                }

                try
                {
                    if (audio != null)
                    {
                        restoredVolume = haveOriginal &&
                            Math.Abs(audio.MasterVolume() - originalVolume) < 0.01f &&
                            audio.Muted() == originalMute;
                        finalOutputName = audio.CurrentOutputName();
                        restoredOutput = true;
                        for (int role = 0; role < 3; role++)
                        {
                            string id = originalDefaults[role];
                            if (!String.IsNullOrEmpty(id) && audio.DefaultOutputId(role) != id) restoredOutput = false;
                        }
                    }
                }
                catch (Exception ex)
                {
                    Console.Error.WriteLine("Restore verification failed: " + ex.Message);
                    Log("Restore verification failed: " + ex.Message);
                }

                if (audio != null)
                {
                    try { audio.Dispose(); } catch { }
                }
            }

            bool overall = true;
            for (int i = 0; i < checks.Count; i++) if (!checks[i].Pass) overall = false;
            if (!restoredVolume) overall = false;
            if (!restoredOutput) overall = false;

            Console.WriteLine(new JavaScriptSerializer().Serialize(
                SelfTestResult(checks, overall, restoredVolume, restoredOutput, originalOutputName, finalOutputName, originalVolume, originalMute)));
            return overall ? 0 : 1;
        }

        private static Dictionary<string, object> SelfTestResult(List<Check> checks, bool overall, bool restoredVolume,
            bool restoredOutput, string originalOutput, string finalOutput, float originalVolume, bool originalMute)
        {
            Dictionary<string, object> result = new Dictionary<string, object>();
            result["Checks"] = checks;
            result["OverallPass"] = overall;
            result["RestoredOriginalVolume"] = restoredVolume;
            result["RestoredOriginalOutput"] = restoredOutput;
            result["OriginalVolume"] = originalVolume;
            result["OriginalMuted"] = originalMute;
            result["OriginalOutput"] = originalOutput;
            result["FinalOutput"] = finalOutput;
            return result;
        }

        private static void SelfTestHookThread()
        {
            InstallHook();
            selfTestHookInstalled = hookHandle != IntPtr.Zero;
            if (!selfTestHookInstalled) selfTestHookError = Marshal.GetLastWin32Error();
            selfTestReady.Set();
            IntPtr[] handles = new IntPtr[] { selfTestStop.SafeWaitHandle.DangerousGetHandle() };
            while (!selfTestStop.WaitOne(0))
            {
                if (!Pump(200, handles)) break;
            }
            UninstallHook();
        }

        private static void AddCheck(List<Check> checks, string name, string expected, string actual, bool pass)
        {
            Check check = new Check();
            check.Name = name;
            check.Expected = expected;
            check.Actual = actual;
            check.Pass = pass;
            checks.Add(check);
        }

        private static string Format(float value)
        {
            return value.ToString("0.000");
        }

        private static long Intercepted()
        {
            return Interlocked.Read(ref intercepted);
        }

        // Only function keys, Page Up / Page Down and Ctrl combinations are ever injected, so a key
        // that leaks past a broken hook cannot type into whatever window has focus.
        private static void InjectKey(int vk, bool extended)
        {
            SendKeyEvent(vk, extended, false);
            Thread.Sleep(30);
            SendKeyEvent(vk, extended, true);
            Thread.Sleep(30);
        }

        private static void InjectWithCtrl(int vk, bool extended)
        {
            SendKeyEvent(Native.VK_LCONTROL, false, false);
            try
            {
                Thread.Sleep(30);
                InjectKey(vk, extended);
            }
            finally
            {
                // The key-up must be sent even if the injection in between threw, or Ctrl would stay
                // logically held system-wide until the user physically taps it.
                SendKeyEvent(Native.VK_LCONTROL, false, true);
            }
            Thread.Sleep(30);
        }

        private static void SendKeyEvent(int vk, bool extended, bool up)
        {
            INPUT[] inputs = new INPUT[1];
            inputs[0].type = Native.INPUT_KEYBOARD;
            inputs[0].U.ki.wVk = (ushort)vk;
            inputs[0].U.ki.wScan = 0;
            inputs[0].U.ki.dwFlags = (extended ? Native.KEYEVENTF_EXTENDEDKEY : 0u) | (up ? Native.KEYEVENTF_KEYUP : 0u);
            inputs[0].U.ki.time = 0;
            inputs[0].U.ki.dwExtraInfo = IntPtr.Zero;
            uint sent = Native.SendInput(1, inputs, InputSize);
            if (sent != 1)
                throw new InvalidOperationException("SendInput failed for VK 0x" + vk.ToString("X2") +
                    " (error " + Marshal.GetLastWin32Error() + ").");
        }

        // -----------------------------------------------------------------
        // Setup and device discovery
        // -----------------------------------------------------------------

        // A short, stable fragment for matching a device again if Windows assigns
        // a new endpoint id. Prefer the product name inside the trailing parentheses.
        private static string MatchName(string friendlyName)
        {
            if (String.IsNullOrWhiteSpace(friendlyName)) return friendlyName;
            string trimmed = friendlyName.Trim();
            if (trimmed[trimmed.Length - 1] != ')') return StripOrdinal(trimmed);
            int depth = 0;
            int open = -1;
            for (int i = trimmed.Length - 1; i >= 0; i--)
            {
                if (trimmed[i] == ')') depth++;
                else if (trimmed[i] == '(')
                {
                    depth--;
                    if (depth == 0) { open = i; break; }
                }
            }
            if (open <= 0) return StripOrdinal(trimmed);
            string main = trimmed.Substring(0, open).Trim();
            string inner = StripOrdinal(trimmed.Substring(open + 1, trimmed.Length - open - 2).Trim());
            if (main.Length == 0) return inner;
            if (inner.Length == 0) return main;
            if (IsGenericEndpointName(main)) return inner;
            return main;
        }

        public static int ListDevices()
        {
            using (AudioOutput audio = new AudioOutput())
            {
                Console.WriteLine("Active output devices:");
                List<OutputDevice> outputs = audio.ActiveOutputs();
                for (int i = 0; i < outputs.Count; i++)
                    Console.WriteLine("  " + (i + 1).ToString() + ". " + outputs[i].Name + "  [" + outputs[i].Id + "]");
                if (outputs.Count == 0) Console.WriteLine("  (none)");
                Console.WriteLine();
                Console.WriteLine("Active input devices:");
                List<InputDevice> inputs = audio.ActiveInputs();
                for (int i = 0; i < inputs.Count; i++)
                    Console.WriteLine("  " + (i + 1).ToString() + ". " + inputs[i].Name + "  [" + inputs[i].Id + "]");
                if (inputs.Count == 0) Console.WriteLine("  (none)");
            }
            return 0;
        }

        private static int FindIndexById<T>(List<T> devices, Func<T, string> idOf, string id)
        {
            if (String.IsNullOrWhiteSpace(id)) return -1;
            for (int i = 0; i < devices.Count; i++)
                if (String.Equals(idOf(devices[i]), id, StringComparison.OrdinalIgnoreCase)) return i;
            return -1;
        }

        private static int FindIndexByName<T>(List<T> devices, Func<T, string> nameOf, string fragment)
        {
            if (String.IsNullOrWhiteSpace(fragment)) return -1;
            for (int i = 0; i < devices.Count; i++)
                if (Contains(nameOf(devices[i]), fragment)) return i;
            return -1;
        }

        private static int ChooseIndex(string title, List<string> names, int defaultIndex)
        {
            if (names.Count == 0) return -1;
            if (defaultIndex < 0 || defaultIndex >= names.Count) defaultIndex = 0;
            while (true)
            {
                Console.WriteLine();
                Console.WriteLine(title);
                for (int i = 0; i < names.Count; i++)
                    Console.WriteLine("  " + (i + 1).ToString() + ". " + names[i] + (i == defaultIndex ? "  (default)" : ""));
                Console.Write("Choose 1-" + names.Count.ToString() + " [Enter = " + (defaultIndex + 1).ToString() + "]: ");
                string input = Console.ReadLine();
                if (input == null) return defaultIndex;
                input = input.Trim();
                if (input.Length == 0) return defaultIndex;
                int choice;
                if (Int32.TryParse(input, out choice) && choice >= 1 && choice <= names.Count) return choice - 1;
                Console.WriteLine("Please enter a number from 1 to " + names.Count.ToString() + ".");
            }
        }

        public static int Setup()
        {
            List<OutputDevice> outputs;
            List<InputDevice> inputs;
            using (AudioOutput audio = new AudioOutput())
            {
                outputs = audio.ActiveOutputs();
                inputs = audio.ActiveInputs();
            }
            if (outputs.Count == 0)
            {
                Console.Error.WriteLine("No active Windows output devices were found. Connect a device and try again.");
                return 1;
            }

            Settings settings = new Settings();
            string path = Path.Combine(BaseDirectory, "settings.json");
            if (File.Exists(path))
            {
                try
                {
                    Settings existing = new JavaScriptSerializer().Deserialize<Settings>(File.ReadAllText(path));
                    if (existing != null) settings = existing;
                }
                catch { }
            }
            if (settings.Mappings == null || settings.Mappings.Count == 0)
            {
                settings.Mappings = new List<Mapping>();
                Mapping next = new Mapping();
                next.From = "PageDown"; next.To = "OutputNext"; next.PassThroughWithModifiers = false;
                settings.Mappings.Add(next);
                Mapping prev = new Mapping();
                prev.From = "PageUp"; prev.To = "OutputPrev"; prev.PassThroughWithModifiers = false;
                settings.Mappings.Add(prev);
            }
            if (settings.OutputCycle == null) settings.OutputCycle = new List<string>();
            if (settings.DeviceVolume == null) settings.DeviceVolume = new List<DeviceVolumeRule>();
            settings.AutoSwitchOutput = true;
            settings.AutoSwitchMicrophone = inputs.Count > 0;

            Console.WriteLine("AudioFlow setup");
            Console.WriteLine("===============");
            Console.WriteLine("Select the devices you want AudioFlow to manage. Enter accepts the default.");

            List<string> outputNames = new List<string>();
            for (int i = 0; i < outputs.Count; i++) outputNames.Add(outputs[i].Name);

            int headsetDefault = FindIndexById(outputs, delegate(OutputDevice d) { return d.Id; }, settings.HeadsetOutputId);
            if (headsetDefault < 0) headsetDefault = FindIndexByName(outputs, delegate(OutputDevice d) { return d.Name; }, "INZONE");
            if (headsetDefault < 0) headsetDefault = FindIndexByName(outputs, delegate(OutputDevice d) { return d.Name; }, "Buds");
            int headsetIndex = ChooseIndex("Headset output (for example, INZONE Buds - Game):", outputNames, headsetDefault);
            OutputDevice headset = outputs[headsetIndex];
            settings.HeadsetOutputId = headset.Id;
            settings.HeadsetOutputNameContains = MatchName(headset.Name);

            int fallbackDefault = FindIndexById(outputs, delegate(OutputDevice d) { return d.Id; }, settings.FallbackOutputId);
            if (fallbackDefault < 0)
            {
                fallbackDefault = 0;
                for (int i = 0; i < outputs.Count; i++)
                    if (i != headsetIndex) { fallbackDefault = i; break; }
            }
            int fallbackIndex = ChooseIndex("Fallback output when the headset disconnects (for example, speakers or TV):", outputNames, fallbackDefault);
            OutputDevice fallback = outputs[fallbackIndex];
            settings.FallbackOutputId = fallback.Id;
            settings.FallbackOutputNameContains = MatchName(fallback.Name);

            if (inputs.Count > 0)
            {
                List<string> inputNames = new List<string>();
                for (int i = 0; i < inputs.Count; i++) inputNames.Add(inputs[i].Name);

                int headsetMicDefault = FindIndexById(inputs, delegate(InputDevice d) { return d.Id; }, settings.HeadsetMicrophoneId);
                if (headsetMicDefault < 0) headsetMicDefault = FindIndexByName(inputs, delegate(InputDevice d) { return d.Name; }, "INZONE");
                if (headsetMicDefault < 0) headsetMicDefault = FindIndexByName(inputs, delegate(InputDevice d) { return d.Name; }, "Buds");
                int headsetMicIndex = ChooseIndex("Headset microphone (used while the headset output is active):", inputNames, headsetMicDefault);
                InputDevice headsetMic = inputs[headsetMicIndex];
                settings.HeadsetMicrophoneId = headsetMic.Id;
                settings.HeadsetMicrophoneNameContains = MatchName(headsetMic.Name);

                int deskMicDefault = FindIndexById(inputs, delegate(InputDevice d) { return d.Id; }, settings.DefaultMicrophoneId);
                if (deskMicDefault < 0)
                {
                    deskMicDefault = 0;
                    for (int i = 0; i < inputs.Count; i++)
                        if (i != headsetMicIndex) { deskMicDefault = i; break; }
                }
                int deskMicIndex = ChooseIndex("Default microphone (used for speakers/TV):", inputNames, deskMicDefault);
                InputDevice deskMic = inputs[deskMicIndex];
                settings.DefaultMicrophoneId = deskMic.Id;
                settings.DefaultMicrophoneNameContains = MatchName(deskMic.Name);
            }
            else
            {
                Console.WriteLine();
                Console.WriteLine("No active microphones found; automatic microphone switching is disabled.");
            }

            File.WriteAllText(path, new JavaScriptSerializer().Serialize(settings));
            Console.WriteLine();
            Console.WriteLine("Saved settings.json");
            Console.WriteLine("  Headset output: " + headset.Name);
            Console.WriteLine("  Fallback output: " + fallback.Name);
            if (inputs.Count > 0)
            {
                Console.WriteLine("  Headset microphone: " + settings.HeadsetMicrophoneNameContains);
                Console.WriteLine("  Default microphone: " + settings.DefaultMicrophoneNameContains);
            }
            Console.WriteLine();
            Console.WriteLine("Restart AudioFlow to apply: run Stop AudioFlow.cmd, then Start AudioFlow.cmd.");
            Console.WriteLine("For automatic elevated startup, run Install AudioFlow startup.cmd once.");
            return 0;
        }

        // -----------------------------------------------------------------
        // Entry point
        // -----------------------------------------------------------------

        [MTAThread]
        public static int Main(string[] args)
        {
            try
            {
                string command = args.Length == 0 ? "/status" : args[0].ToLowerInvariant();
                if (command == "/watch") return Watch();
                if (command == "/stop") return Stop();
                if (command == "/status") return Status();
                if (command == "/toggle") return Toggle();
                if (command == "/probe") return Probe(args.Length > 1 ? ParseSeconds(args[1]) : 10);
                if (command == "/selftest") return SelfTest();
                if (command == "/setup") return Setup();
                if (command == "/devices") return ListDevices();
                Console.Error.WriteLine("Unknown command \"" + args[0] +
                    "\". Use /setup, /devices, /watch, /stop, /status, /toggle, /probe [seconds] or /selftest.");
                return 1;
            }
            catch (Exception ex)
            {
                Log("Error: " + ex.ToString());
                Console.Error.WriteLine(ex.Message);
                return 1;
            }
        }

        private static int ParseSeconds(string text)
        {
            int seconds;
            if (!Int32.TryParse(text, out seconds)) return 10;
            if (seconds < 1) return 1;
            if (seconds > 60) return 60;
            return seconds;
        }
    }
}
