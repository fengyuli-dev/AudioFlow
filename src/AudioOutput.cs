// AudioFlow - Windows audio output module.
// Language level: C# 5 (.NET Framework 4.x). Compiled with
// C:\Windows\Microsoft.NET\Framework64\v4.0.30319\csc.exe
//
// Public surface:
//   AudioFlow.OutputDevice, AudioFlow.InputDevice
//   AudioFlow.AudioOutput : IDisposable
//   AudioFlow.Toast.Show(string, int)
//
// COM declarations are deliberately prefixed with "Audio" so that they can never
// collide with declarations in the sibling AudioFlow.cs file.

using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Runtime.InteropServices;
using System.Threading;
using System.Windows.Forms;

namespace AudioFlow
{
    #region COM interop declarations (Core Audio + PolicyConfig)

    [StructLayout(LayoutKind.Sequential)]
    internal struct AudioPropertyKey
    {
        public Guid Format;
        public uint Id;
    }

    // PROPVARIANT is 24 bytes on x64 and x86; only the type tag and the pointer
    // field are needed for the friendly-name lookup.
    [StructLayout(LayoutKind.Explicit, Size = 24)]
    internal struct AudioPropVariant
    {
        [FieldOffset(0)] public ushort Type;
        [FieldOffset(8)] public IntPtr Pointer;
    }

    [ComImport, Guid("BCDE0395-E52F-467C-8E3D-C4579291692E")]
    internal class AudioDeviceEnumeratorClass
    {
    }

    [ComImport, Guid("A95664D2-9614-4F35-A746-DE8DB63617E6"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    internal interface AudioIMMDeviceEnumerator
    {
        [PreserveSig] int EnumAudioEndpoints(int flow, uint stateMask, out AudioIMMDeviceCollection devices);
        [PreserveSig] int GetDefaultAudioEndpoint(int flow, int role, out AudioIMMDevice device);
        [PreserveSig] int GetDevice([MarshalAs(UnmanagedType.LPWStr)] string id, out AudioIMMDevice device);
        [PreserveSig] int RegisterEndpointNotificationCallback(IntPtr client);
        [PreserveSig] int UnregisterEndpointNotificationCallback(IntPtr client);
    }

    [ComImport, Guid("0BD7A1BE-7A1A-44DB-8397-CC5392387B5E"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    internal interface AudioIMMDeviceCollection
    {
        [PreserveSig] int GetCount(out uint count);
        [PreserveSig] int Item(uint index, out AudioIMMDevice device);
    }

    [ComImport, Guid("D666063F-1587-4E43-81F1-B948E807363F"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    internal interface AudioIMMDevice
    {
        [PreserveSig] int Activate(ref Guid iid, uint context, IntPtr activation, out IntPtr result);
        [PreserveSig] int OpenPropertyStore(uint access, out AudioIPropertyStore properties);
        [PreserveSig] int GetId([MarshalAs(UnmanagedType.LPWStr)] out string id);
        [PreserveSig] int GetState(out uint state);
    }

    [ComImport, Guid("886D8EEB-8CF2-4446-8D02-CDBA1DBDCF99"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    internal interface AudioIPropertyStore
    {
        [PreserveSig] int GetCount(out uint count);
        [PreserveSig] int GetAt(uint index, out AudioPropertyKey key);
        [PreserveSig] int GetValue(ref AudioPropertyKey key, out AudioPropVariant value);
        [PreserveSig] int SetValue(ref AudioPropertyKey key, ref AudioPropVariant value);
        [PreserveSig] int Commit();
    }

    [ComImport, Guid("870AF99C-171D-4F9E-AF0D-E63DF40C2BC9")]
    internal class AudioPolicyConfigClass
    {
    }

    // The ten preceding slots are retained in their native order. Only
    // SetDefaultEndpoint is called; format, volume and privacy are untouched.
    [ComImport, Guid("F8679F50-850A-41CF-9C72-430F290290C8"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    internal interface AudioIPolicyConfig
    {
        [PreserveSig] int GetMixFormat();
        [PreserveSig] int GetDeviceFormat();
        [PreserveSig] int ResetDeviceFormat();
        [PreserveSig] int SetDeviceFormat();
        [PreserveSig] int GetProcessingPeriod();
        [PreserveSig] int SetProcessingPeriod();
        [PreserveSig] int GetShareMode();
        [PreserveSig] int SetShareMode();
        [PreserveSig] int GetPropertyValue();
        [PreserveSig] int SetPropertyValue();
        [PreserveSig] int SetDefaultEndpoint([MarshalAs(UnmanagedType.LPWStr)] string id, int role);
        [PreserveSig] int SetEndpointVisibility();
    }

    // Every vtable slot that precedes GetMute is declared, in native order.
    [ComImport, Guid("5CDF2C82-841E-4546-9722-0CF74078229A"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    internal interface AudioIAudioEndpointVolume
    {
        [PreserveSig] int RegisterControlChangeNotify(IntPtr notify);
        [PreserveSig] int UnregisterControlChangeNotify(IntPtr notify);
        [PreserveSig] int GetChannelCount(out uint channelCount);
        [PreserveSig] int SetMasterVolumeLevel(float level, IntPtr eventContext);
        [PreserveSig] int SetMasterVolumeLevelScalar(float level, IntPtr eventContext);
        [PreserveSig] int GetMasterVolumeLevel(out float level);
        [PreserveSig] int GetMasterVolumeLevelScalar(out float level);
        [PreserveSig] int SetChannelVolumeLevel(uint channel, float level, IntPtr eventContext);
        [PreserveSig] int SetChannelVolumeLevelScalar(uint channel, float level, IntPtr eventContext);
        [PreserveSig] int GetChannelVolumeLevel(uint channel, out float level);
        [PreserveSig] int GetChannelVolumeLevelScalar(uint channel, out float level);
        [PreserveSig] int SetMute([MarshalAs(UnmanagedType.Bool)] bool mute, IntPtr eventContext);
        [PreserveSig] int GetMute([MarshalAs(UnmanagedType.Bool)] out bool mute);
    }

    #endregion

    /// <summary>One render endpoint: stable endpoint id plus the friendly name.</summary>
    public sealed class OutputDevice
    {
        public string Id;
        public string Name;
    }

    /// <summary>One capture endpoint, used to keep the microphone with the selected output.</summary>
    public sealed class InputDevice
    {
        public string Id;
        public string Name;
    }

    /// <summary>
    /// Render-endpoint enumeration, default-device switching and master volume
    /// control for the Windows default multimedia render endpoint.
    /// </summary>
    /// <remarks>
    /// Behaviour notes:
    ///  * MasterVolume()/Muted() return 0.0f / false when there is no default
    ///    render endpoint; the setters throw InvalidOperationException instead.
    ///  * SetMasterVolume clamps to 0.0..1.0 and rejects NaN.
    ///  * An instance caches one IMMDeviceEnumerator; use it from the thread that
    ///    first used it (the COM object is apartment bound).
    /// </remarks>
    public sealed class AudioOutput : IDisposable
    {
        private const int FlowRender = 0;
        private const int FlowCapture = 1;
        private const uint StateActive = 1;
        private const uint ClsCtxAll = 23;
        private const int RoleConsole = 0;
        private const int RoleMultimedia = 1;
        private const int RoleCommunications = 2;
        private const int ElementNotFound = unchecked((int)0x80070490);
        private const ushort VariantTypeString = 31;

        private static readonly AudioPropertyKey FriendlyNameKey = new AudioPropertyKey
        {
            Format = new Guid("A45C254E-DF1C-4EFD-8020-67D146A850E0"),
            Id = 14
        };

        private static readonly Guid IID_IAudioEndpointVolume = new Guid("5CDF2C82-841E-4546-9722-0CF74078229A");

        [DllImport("ole32.dll")]
        private static extern int PropVariantClear(ref AudioPropVariant value);

        private readonly object gate = new object();
        private AudioIMMDeviceEnumerator enumerator;
        private bool disposed;

        private static void Release(object item)
        {
            if (item == null || !Marshal.IsComObject(item)) return;
            try { Marshal.ReleaseComObject(item); }
            catch { }
        }

        private AudioIMMDeviceEnumerator Enumerator()
        {
            lock (gate)
            {
                if (disposed) throw new ObjectDisposedException("AudioOutput");
                if (enumerator == null)
                    enumerator = (AudioIMMDeviceEnumerator)new AudioDeviceEnumeratorClass();
                return enumerator;
            }
        }

        private static string DeviceId(AudioIMMDevice device)
        {
            string id;
            Marshal.ThrowExceptionForHR(device.GetId(out id));
            return id;
        }

        private static string FriendlyName(AudioIMMDevice device, string fallback)
        {
            AudioIPropertyStore store = null;
            try
            {
                Marshal.ThrowExceptionForHR(device.OpenPropertyStore(0, out store));
                AudioPropertyKey key = FriendlyNameKey;
                AudioPropVariant value;
                Marshal.ThrowExceptionForHR(store.GetValue(ref key, out value));
                try
                {
                    if (value.Type == VariantTypeString && value.Pointer != IntPtr.Zero)
                    {
                        string name = Marshal.PtrToStringUni(value.Pointer);
                        if (!String.IsNullOrEmpty(name)) return name;
                    }
                }
                finally { PropVariantClear(ref value); }
            }
            finally { Release(store); }
            return fallback;
        }

        private static void ValidateRole(int role)
        {
            if (role < RoleConsole || role > RoleCommunications)
                throw new ArgumentOutOfRangeException("role",
                    "Role must be 0 (Console), 1 (Multimedia) or 2 (Communications).");
        }

        /// <summary>ACTIVE render endpoints, in Windows enumeration order.</summary>
        public List<OutputDevice> ActiveOutputs()
        {
            List<OutputDevice> result = new List<OutputDevice>();
            AudioIMMDeviceCollection collection = null;
            try
            {
                Marshal.ThrowExceptionForHR(
                    Enumerator().EnumAudioEndpoints(FlowRender, StateActive, out collection));
                uint count;
                Marshal.ThrowExceptionForHR(collection.GetCount(out count));
                for (uint i = 0; i < count; i++)
                {
                    AudioIMMDevice device = null;
                    try
                    {
                        Marshal.ThrowExceptionForHR(collection.Item(i, out device));
                        OutputDevice item = new OutputDevice();
                        item.Id = DeviceId(device);
                        item.Name = FriendlyName(device, item.Id);
                        result.Add(item);
                    }
                    finally { Release(device); }
                }
            }
            finally { Release(collection); }
            return result;
        }

        /// <summary>ACTIVE capture endpoints, in Windows enumeration order.</summary>
        public List<InputDevice> ActiveInputs()
        {
            List<InputDevice> result = new List<InputDevice>();
            AudioIMMDeviceCollection collection = null;
            try
            {
                Marshal.ThrowExceptionForHR(
                    Enumerator().EnumAudioEndpoints(FlowCapture, StateActive, out collection));
                uint count;
                Marshal.ThrowExceptionForHR(collection.GetCount(out count));
                for (uint i = 0; i < count; i++)
                {
                    AudioIMMDevice device = null;
                    try
                    {
                        Marshal.ThrowExceptionForHR(collection.Item(i, out device));
                        InputDevice item = new InputDevice();
                        item.Id = DeviceId(device);
                        item.Name = FriendlyName(device, item.Id);
                        result.Add(item);
                    }
                    finally { Release(device); }
                }
            }
            finally { Release(collection); }
            return result;
        }

        /// <summary>Default capture endpoint id for a role; null when Windows has none.</summary>
        public string DefaultInputId(int role)
        {
            ValidateRole(role);
            AudioIMMDevice device = null;
            int hr = Enumerator().GetDefaultAudioEndpoint(FlowCapture, role, out device);
            if (hr == ElementNotFound) return null;
            Marshal.ThrowExceptionForHR(hr);
            try
            {
                if (device == null) return null;
                return DeviceId(device);
            }
            finally { Release(device); }
        }

        /// <summary>Default render endpoint id for a role; null when Windows has none.</summary>
        public string DefaultOutputId(int role)
        {
            ValidateRole(role);
            AudioIMMDevice device = null;
            int hr = Enumerator().GetDefaultAudioEndpoint(FlowRender, role, out device);
            if (hr == ElementNotFound) return null;
            Marshal.ThrowExceptionForHR(hr);
            try
            {
                if (device == null) return null;
                return DeviceId(device);
            }
            finally { Release(device); }
        }

        /// <summary>Friendly name of the default multimedia render endpoint; null when none.</summary>
        public string CurrentOutputName()
        {
            AudioIMMDevice device = null;
            int hr = Enumerator().GetDefaultAudioEndpoint(FlowRender, RoleMultimedia, out device);
            if (hr == ElementNotFound) return null;
            Marshal.ThrowExceptionForHR(hr);
            try
            {
                if (device == null) return null;
                return FriendlyName(device, DeviceId(device));
            }
            finally { Release(device); }
        }

        /// <summary>Sets the default render endpoint for one role. Throws on failure.</summary>
        public void SetDefault(string deviceId, int role)
        {
            ValidateRole(role);
            if (String.IsNullOrEmpty(deviceId))
                throw new ArgumentException("A device id is required.", "deviceId");

            AudioIMMDevice device = null;
            Marshal.ThrowExceptionForHR(Enumerator().GetDevice(deviceId, out device));
            try
            {
                uint state;
                Marshal.ThrowExceptionForHR(device.GetState(out state));
                if (state != StateActive)
                    throw new InvalidOperationException("Target audio endpoint is not active.");
            }
            finally { Release(device); }

            AudioIPolicyConfig policy = (AudioIPolicyConfig)new AudioPolicyConfigClass();
            try { Marshal.ThrowExceptionForHR(policy.SetDefaultEndpoint(deviceId, role)); }
            finally { Release(policy); }
        }

        /// <summary>
        /// Moves to the next (+1) or previous (-1) entry of <paramref name="cycle"/>,
        /// sets it as the default for all three roles and returns it.
        /// </summary>
        public OutputDevice Cycle(List<OutputDevice> cycle, int direction)
        {
            if (cycle == null) throw new ArgumentNullException("cycle");
            if (cycle.Count == 0)
                throw new ArgumentException("The cycle list must contain at least one output device.", "cycle");

            int step = direction < 0 ? -1 : 1;

            string currentId = DefaultOutputId(RoleMultimedia);
            if (String.IsNullOrEmpty(currentId)) currentId = DefaultOutputId(RoleConsole);

            int index = -1;
            for (int i = 0; i < cycle.Count; i++)
            {
                if (cycle[i] != null && cycle[i].Id == currentId) { index = i; break; }
            }
            if (index < 0) index = step > 0 ? -1 : 0;

            int next = index + step;
            if (next >= cycle.Count) next = 0;
            if (next < 0) next = cycle.Count - 1;

            OutputDevice target = cycle[next];
            if (target == null)
                throw new ArgumentException("The cycle list contains a null entry.", "cycle");

            for (int role = RoleConsole; role <= RoleCommunications; role++) SetDefault(target.Id, role);
            return target;
        }

        private AudioIAudioEndpointVolume OpenEndpointVolume()
        {
            AudioIMMDevice device = null;
            int hr = Enumerator().GetDefaultAudioEndpoint(FlowRender, RoleMultimedia, out device);
            if (hr == ElementNotFound) return null;
            Marshal.ThrowExceptionForHR(hr);
            try
            {
                if (device == null) return null;
                Guid iid = IID_IAudioEndpointVolume;
                IntPtr pointer;
                Marshal.ThrowExceptionForHR(device.Activate(ref iid, ClsCtxAll, IntPtr.Zero, out pointer));
                try
                {
                    object activated = Marshal.GetObjectForIUnknown(pointer);
                    return (AudioIAudioEndpointVolume)activated;
                }
                finally { Marshal.Release(pointer); }
            }
            finally { Release(device); }
        }

        /// <summary>Master volume scalar (0.0..1.0) of the default multimedia render endpoint.</summary>
        public float MasterVolume()
        {
            AudioIAudioEndpointVolume volume = OpenEndpointVolume();
            if (volume == null) return 0.0f;
            try
            {
                float level;
                Marshal.ThrowExceptionForHR(volume.GetMasterVolumeLevelScalar(out level));
                return level;
            }
            finally { Release(volume); }
        }

        /// <summary>Mute state of the default multimedia render endpoint.</summary>
        public bool Muted()
        {
            AudioIAudioEndpointVolume volume = OpenEndpointVolume();
            if (volume == null) return false;
            try
            {
                bool mute;
                Marshal.ThrowExceptionForHR(volume.GetMute(out mute));
                return mute;
            }
            finally { Release(volume); }
        }

        /// <summary>Sets the master volume scalar; values outside 0.0..1.0 are clamped.</summary>
        public void SetMasterVolume(float level)
        {
            if (Single.IsNaN(level))
                throw new ArgumentException("Volume level must be a number between 0.0 and 1.0.", "level");
            if (level < 0.0f) level = 0.0f;
            if (level > 1.0f) level = 1.0f;

            AudioIAudioEndpointVolume volume = OpenEndpointVolume();
            if (volume == null)
                throw new InvalidOperationException("No default render endpoint is available for volume control.");
            try { Marshal.ThrowExceptionForHR(volume.SetMasterVolumeLevelScalar(level, IntPtr.Zero)); }
            finally { Release(volume); }
        }

        /// <summary>Sets the mute state of the default multimedia render endpoint.</summary>
        public void SetMute(bool mute)
        {
            AudioIAudioEndpointVolume volume = OpenEndpointVolume();
            if (volume == null)
                throw new InvalidOperationException("No default render endpoint is available for volume control.");
            try { Marshal.ThrowExceptionForHR(volume.SetMute(mute, IntPtr.Zero)); }
            finally { Release(volume); }
        }

        public void Dispose()
        {
            lock (gate)
            {
                if (disposed) return;
                disposed = true;
                Release(enumerator);
                enumerator = null;
            }
        }
    }

    /// <summary>
    /// Fire-and-forget on-screen message, modelled on the Windows volume OSD.
    /// Show() never blocks and never throws; it is safe to call from a worker
    /// thread while a low-level keyboard hook is installed.
    /// </summary>
    public static class Toast
    {
        private const int DefaultDuration = 2000;
        private const int MaxDuration = 60000;

        /// <summary>
        /// Message size in points. Points are DPI-independent, so this is the apparent size on
        /// any display; the pixel constants below are the ones scaled by dpi/96.
        /// </summary>
        public const float DefaultFontPoints = 15.75f;

        // DPI_AWARENESS_CONTEXT_PER_MONITOR_AWARE_V2
        private static readonly IntPtr PerMonitorAwareV2 = new IntPtr(-4);

        [DllImport("user32.dll", SetLastError = true)]
        private static extern bool SetProcessDpiAwarenessContext(IntPtr awarenessContext);

        [DllImport("user32.dll")]
        private static extern bool SetProcessDPIAware();

        private static readonly object Gate = new object();
        private static Thread worker;
        private static ToastForm form;
        private static string pendingText = String.Empty;
        private static int pendingDuration = DefaultDuration;
        private static float pendingFontPoints = DefaultFontPoints;
        private static bool hasPending;

        /// <summary>Shows <paramref name="text"/> for <paramref name="milliseconds"/>. Returns immediately.</summary>
        public static void Show(string text, int milliseconds)
        {
            Show(text, milliseconds, DefaultFontPoints);
        }

        /// <summary>
        /// Same, with an explicit message size in points. Kept for the preview tooling under
        /// ab\ToastPreview.cs; the shipped app always uses the two-argument overload.
        /// </summary>
        public static void Show(string text, int milliseconds, float fontPoints)
        {
            try
            {
                if (text == null) text = String.Empty;
                int duration = milliseconds <= 0 ? DefaultDuration : milliseconds;
                if (duration > MaxDuration) duration = MaxDuration;
                if (fontPoints <= 0) fontPoints = DefaultFontPoints;
                if (fontPoints > 72) fontPoints = 72;

                ToastForm target = null;
                lock (Gate)
                {
                    pendingText = text;
                    pendingDuration = duration;
                    pendingFontPoints = fontPoints;
                    hasPending = true;

                    if (worker == null || !worker.IsAlive)
                    {
                        // Runs once, before this process owns any window. Without it
                        // Windows treats the toast as a DPI-unaware window and bitmap
                        // scales it (175% here), which is what made it look blurry.
                        EnsureProcessDpiAwareness();

                        Thread thread = new Thread(new ThreadStart(RunMessageLoop));
                        thread.IsBackground = true;
                        thread.Name = "AudioFlow.Toast";
                        try { thread.SetApartmentState(ApartmentState.STA); }
                        catch { }
                        worker = thread;
                        thread.Start();
                    }
                    target = form;
                }

                // Asynchronous: posts to the toast thread, never waits for it.
                if (target != null) target.PostRefresh();
            }
            catch { }
        }

        /// <summary>
        /// Makes the process DPI aware so Windows renders the toast at native
        /// resolution instead of bitmap-scaling it. Must run before the first window
        /// exists; every failure is ignored, because a host that already set its own
        /// awareness (or already owns a window) is perfectly fine as it is.
        /// </summary>
        private static void EnsureProcessDpiAwareness()
        {
            try
            {
                if (SetProcessDpiAwarenessContext(PerMonitorAwareV2)) return;
            }
            catch { }
            try { SetProcessDPIAware(); }
            catch { }
        }

        private static void RunMessageLoop()
        {
            ToastForm created = null;
            try
            {
                created = new ToastForm();
                created.CreateControl();
                lock (Gate) { form = created; }
                created.RefreshFromPending();
                Application.Run();
            }
            catch { }
            finally
            {
                lock (Gate)
                {
                    if (Object.ReferenceEquals(form, created)) form = null;
                    if (Object.ReferenceEquals(worker, Thread.CurrentThread)) worker = null;
                }
                try { if (created != null) created.Dispose(); }
                catch { }
            }
        }

        /// <summary>Borderless, topmost, never-activated notification window.</summary>
        private sealed class ToastForm : Form
        {
            private const int WS_EX_TRANSPARENT = 0x00000020;
            private const int WS_EX_TOOLWINDOW = 0x00000080;
            private const int WS_EX_NOACTIVATE = 0x08000000;
            private const uint SWP_NOACTIVATE = 0x0010;
            private const uint SWP_SHOWWINDOW = 0x0040;
            private const uint SWP_NOSIZE = 0x0001;
            private const uint SWP_NOMOVE = 0x0002;
            private const int GWL_EXSTYLE = -20;
            private const int WS_EX_TOPMOST = 0x00000008;
            private const int TopMostCheckInterval = 200;

            // Design constants, expressed for a 96 dpi display. The pixel constants below are
            // multiplied by dpi/96 so the toast keeps its apparent size on any display while the
            // glyphs are rasterised at the real DPI (never upscaled). The message size is in
            // points, which are already DPI-independent, so it is NOT scaled here.
            private const int BaseDpi = 96;
            private float fontPoints = Toast.DefaultFontPoints;
            private const int BasePaddingX = 52;
            private const int BasePaddingY = 28;
            private const int BaseMinWidth = 200;
            private const int BaseMinHeight = 52;
            private const int BaseMaxWidth = 900;
            private const int BaseBottomMargin = 72;
            private const int BaseCornerRadius = 10;
            private const int LogPixelsX = 88;

            private static readonly IntPtr HWND_TOPMOST = new IntPtr(-1);

            [DllImport("user32.dll", SetLastError = true)]
            private static extern bool SetWindowPos(IntPtr hWnd, IntPtr insertAfter,
                int x, int y, int width, int height, uint flags);

            [DllImport("user32.dll")]
            private static extern uint GetDpiForSystem();

            [DllImport("user32.dll")]
            private static extern IntPtr GetDC(IntPtr hWnd);

            [DllImport("gdi32.dll")]
            private static extern int GetDeviceCaps(IntPtr hdc, int index);

            [DllImport("user32.dll")]
            private static extern int ReleaseDC(IntPtr hWnd, IntPtr hdc);

            [DllImport("user32.dll")]
            private static extern int GetWindowLong(IntPtr hWnd, int index);

            private readonly System.Windows.Forms.Timer hideTimer;
            private readonly System.Windows.Forms.Timer topMostTimer;
            private string message = String.Empty;
            private int dpi;
            private float scale = 1.0f;
            private Font messageFont;

            public ToastForm()
            {
                FormBorderStyle = FormBorderStyle.None;
                StartPosition = FormStartPosition.Manual;
                ShowInTaskbar = false;
                TopMost = true;
                // The box is positioned and sized by hand in physical pixels, so
                // autoscaling on the DPI-sized font would only fight LayoutToast.
                AutoScaleMode = AutoScaleMode.None;
                BackColor = Color.FromArgb(28, 28, 28);
                ForeColor = Color.White;
                Text = "AudioFlow";
                DoubleBuffered = true;
                SetStyle(ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer |
                    ControlStyles.UserPaint | ControlStyles.ResizeRedraw, true);
                // Placeholder only: LayoutToast() replaces this before the window is shown, so it
                // deliberately ignores the dpi/96 rule the other sizes follow.
                Size = new Size(240, 56);
                hideTimer = new System.Windows.Forms.Timer();
                hideTimer.Interval = DefaultDuration;
                hideTimer.Tick += new EventHandler(OnHideTick);
                topMostTimer = new System.Windows.Forms.Timer();
                topMostTimer.Interval = TopMostCheckInterval;
                topMostTimer.Tick += new EventHandler(OnTopMostTick);
            }

            /// <summary>
            /// Belt and braces: an OSD that ends up behind a maximised window is useless, so while
            /// the toast is visible, re-assert the topmost band if anything took it away. This is
            /// not a workaround for our own show sequence - that was fixed by not creating the
            /// window handle before showing (see EnsureMetrics) - it only covers another process
            /// entering the topmost band during the toast's short lifetime.
            /// </summary>
            private void OnTopMostTick(object sender, EventArgs e)
            {
                try
                {
                    if (!Visible)
                    {
                        topMostTimer.Stop();
                        return;
                    }
                    if ((GetWindowLong(Handle, GWL_EXSTYLE) & WS_EX_TOPMOST) != 0) return;
                    SetWindowPos(Handle, HWND_TOPMOST, 0, 0, 0, 0,
                        SWP_NOMOVE | SWP_NOSIZE | SWP_NOACTIVATE);
                }
                catch { }
            }

            /// <summary>
            /// Resolves the DPI once and builds the message font at it, so the box and the glyphs
            /// are sized in physical pixels. Uses the system DPI because the toast always sits on
            /// the primary screen; it deliberately does not create the window handle (see below).
            /// </summary>
            private void EnsureMetrics()
            {
                if (dpi > 0) return;
                // Deliberately does NOT create the window handle. Creating it before the
                // show path stops WinForms applying the topmost band: an A/B run measured
                // exstyle 0x080100A0 with an early handle and 0x080100A8 without it.
                // The toast always sits on the primary screen, so the system DPI is the
                // right value and needs no window.
                dpi = EffectiveDpi();
                scale = dpi / (float)BaseDpi;
                // The point size is NOT multiplied by scale: GDI+ already converts points to
                // pixels using the process DPI, so scaling it here would apply the DPI twice
                // (measured: 9 pt rendered as 15.75 pt at 168 dpi). Only the pixel constants
                // below go through Scaled().
                messageFont = new Font("Segoe UI", fontPoints, FontStyle.Regular, GraphicsUnit.Point);
                Font = messageFont;
            }

            /// <summary>Rebuilds the message font when the caller asks for a different size.</summary>
            public void ApplyFontPoints(float points)
            {
                if (points <= 0) points = Toast.DefaultFontPoints;
                if (Math.Abs(points - fontPoints) < 0.001f && messageFont != null) return;
                fontPoints = points;
                if (messageFont != null)
                {
                    try { messageFont.Dispose(); }
                    catch { }
                    messageFont = null;
                }
                dpi = 0;          // force EnsureMetrics to rebuild at the new size
                EnsureMetrics();
            }

            private static int EffectiveDpi()
            {
                try
                {
                    uint systemDpi = GetDpiForSystem();
                    if (systemDpi >= 48 && systemDpi <= 480) return (int)systemDpi;
                }
                catch { }

                IntPtr screen = IntPtr.Zero;
                try
                {
                    screen = GetDC(IntPtr.Zero);
                    if (screen != IntPtr.Zero)
                    {
                        int screenDpi = GetDeviceCaps(screen, LogPixelsX);
                        if (screenDpi >= 48 && screenDpi <= 480) return screenDpi;
                    }
                }
                catch { }
                finally
                {
                    if (screen != IntPtr.Zero)
                    {
                        try { ReleaseDC(IntPtr.Zero, screen); }
                        catch { }
                    }
                }
                return BaseDpi;
            }

            private int Scaled(int value)
            {
                return (int)Math.Round(value * scale);
            }

            // Never take the foreground when shown.
            protected override bool ShowWithoutActivation
            {
                get { return true; }
            }

            protected override CreateParams CreateParams
            {
                get
                {
                    CreateParams parameters = base.CreateParams;
                    parameters.ExStyle |= WS_EX_NOACTIVATE;   // never activated
                    parameters.ExStyle |= WS_EX_TOOLWINDOW;   // no taskbar button, no Alt+Tab
                    parameters.ExStyle |= WS_EX_TRANSPARENT;  // click-through
                    return parameters;
                }
            }

            /// <summary>Non-blocking request: the toast thread repaints from the pending state.</summary>
            public void PostRefresh()
            {
                try
                {
                    if (IsHandleCreated) BeginInvoke(new MethodInvoker(RefreshFromPending));
                }
                catch { }
            }

            /// <summary>Runs on the toast thread: show/refresh the pending message.</summary>
            public void RefreshFromPending()
            {
                string text;
                int duration;
                float points;
                lock (Gate)
                {
                    if (!hasPending) return;
                    text = pendingText;
                    duration = pendingDuration;
                    points = pendingFontPoints;
                    hasPending = false;
                }

                message = text;
                ApplyFontPoints(points);
                LayoutToast();
                hideTimer.Stop();
                hideTimer.Interval = duration;
                hideTimer.Start();

                if (!Visible) Visible = true;
                try
                {
                    SetWindowPos(Handle, HWND_TOPMOST, Left, Top, Width, Height,
                        SWP_NOACTIVATE | SWP_SHOWWINDOW);
                }
                catch { }
                topMostTimer.Start();
                Invalidate(true);
                Update();
            }

            private void LayoutToast()
            {
                EnsureMetrics();

                Size textSize = TextRenderer.MeasureText(message, Font, new Size(4096, 1024),
                    TextFormatFlags.NoPadding | TextFormatFlags.SingleLine);

                int width = textSize.Width + Scaled(BasePaddingX);
                int minWidth = Scaled(BaseMinWidth);
                int maxWidth = Scaled(BaseMaxWidth);
                if (width < minWidth) width = minWidth;
                if (width > maxWidth) width = maxWidth;

                int height = textSize.Height + Scaled(BasePaddingY);
                int minHeight = Scaled(BaseMinHeight);
                if (height < minHeight) height = minHeight;

                Rectangle area = Screen.PrimaryScreen.WorkingArea;
                int x = area.Left + (area.Width - width) / 2;
                int y = area.Bottom - height - Scaled(BaseBottomMargin);
                if (y < area.Top) y = area.Top;

                Bounds = new Rectangle(x, y, width, height);
                ApplyRoundedRegion(width, height, Scaled(BaseCornerRadius));
            }

            private void ApplyRoundedRegion(int width, int height, int radius)
            {
                if (radius < 1) radius = 1;
                if (radius * 2 >= width || radius * 2 >= height)
                    radius = Math.Max(1, Math.Min(width, height) / 4);

                int diameter = radius * 2;
                using (GraphicsPath path = new GraphicsPath())
                {
                    path.AddArc(0, 0, diameter, diameter, 180, 90);
                    path.AddArc(width - diameter - 1, 0, diameter, diameter, 270, 90);
                    path.AddArc(width - diameter - 1, height - diameter - 1, diameter, diameter, 0, 90);
                    path.AddArc(0, height - diameter - 1, diameter, diameter, 90, 90);
                    path.CloseFigure();

                    System.Drawing.Region previous = Region;
                    Region = new System.Drawing.Region(path);
                    if (previous != null) previous.Dispose();
                }
            }

            private void OnHideTick(object sender, EventArgs e)
            {
                try
                {
                    hideTimer.Stop();
                    topMostTimer.Stop();
                    Visible = false;
                }
                catch { }
            }

            protected override void OnPaint(PaintEventArgs e)
            {
                try
                {
                    e.Graphics.Clear(BackColor);
                    using (Pen border = new Pen(Color.FromArgb(90, 90, 90)))
                        e.Graphics.DrawRectangle(border, 0, 0, ClientSize.Width - 1, ClientSize.Height - 1);
                    TextRenderer.DrawText(e.Graphics, message, Font, ClientRectangle, Color.White,
                        TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter |
                        TextFormatFlags.SingleLine | TextFormatFlags.EndEllipsis | TextFormatFlags.NoPadding);
                }
                catch { }
            }

            protected override void Dispose(bool disposing)
            {
                if (disposing)
                {
                    try { hideTimer.Stop(); }
                    catch { }
                    try { hideTimer.Dispose(); }
                    catch { }
                    try { topMostTimer.Stop(); }
                    catch { }
                    try { topMostTimer.Dispose(); }
                    catch { }
                }
                base.Dispose(disposing);
                if (disposing && messageFont != null)
                {
                    try { messageFont.Dispose(); }
                    catch { }
                    messageFont = null;
                }
            }
        }
    }
}
