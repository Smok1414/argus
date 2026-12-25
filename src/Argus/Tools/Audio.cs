using System.Runtime.InteropServices;
using Argus.Core;
using Argus.Mcp;

namespace Argus.Tools;

/// <summary>Records what the computer is playing (WASAPI loopback, never the microphone) to a WAV file.</summary>
internal static class Audio
{
    public static void Register(McpServer s) => s.Register(new ToolDef("audio", "Record system audio",
        "Record what the computer is playing (loopback, not the microphone) to a WAV file, to check that something plays. record = capture for duration_ms; " +
        "start / stop = capture while you do other things. The person approves every recording. The result gives the file and its peak level.",
        S.Obj(["action"],
            ("action", S.Enum("record, start or stop.", "record", "start", "stop")),
            ("duration_ms", S.Int("record: length (default 5000). start: stops by itself after this long (default 60000). Max 300000."))),
        ReadOnly: false, Destructive: false, Run));

    private static readonly object Gate = new();
    private static Capture? _running;

    private static ToolResult Run(ToolCtx c)
    {
        string action = c.Need("action");
        if (action is not ("record" or "start" or "stop")) throw new ToolError($"Unknown action \"{action}\". Use record, start or stop.");
        if (action == "stop")
        {
            lock (Gate)
            {
                var run = _running ?? throw new ToolError("No recording is running.");
                _running = null;
                return ToolResult.Of(run.Finish());
            }
        }
        c.Desk.Cfg.RequireWritable("audio");
        c.Desk.Guard.EnsureRunning();
        int ms = Math.Clamp(c.Int("duration_ms", action == "start" ? 60_000 : 5_000), 500, 300_000);
        c.Confirm($"record the computer's sound for up to {ms / 1000.0:0.#} s (everything being played, including calls)");
        lock (Gate)
        {
            if (_running is { Done: false }) throw new ToolError("A recording is already running; stop it first.");
            var capture = new Capture(ms, () => c.Desk.Guard.Halted);
            if (action == "start") { _running = capture; return ToolResult.Of($"OK recording started (stops by itself after {ms} ms); read it with audio action=stop"); }
            using (c.Ct.Register(capture.Stop)) return ToolResult.Of(capture.Finish(wait: true));
        }
    }

    private sealed class Capture
    {
        private const int Rate = 24_000;
        private readonly MemoryStream _pcm = new();
        private readonly ManualResetEventSlim _stop = new();
        private readonly Thread _thread;
        private Exception? _error;

        public bool Done => !_thread.IsAlive;

        public Capture(int maxMs, Func<bool> halted)
        {
            _thread = new Thread(() => { try { Record(maxMs, halted); } catch (Exception e) { _error = e; } }) { IsBackground = true };
            _thread.SetApartmentState(ApartmentState.MTA);
            _thread.Start();
        }

        public void Stop() => _stop.Set();

        public string Finish(bool wait = false)
        {
            if (!wait) Stop();
            _thread.Join();
            if (_error != null) throw new ToolError("Audio capture failed: " + _error.Message);
            var data = _pcm.ToArray();
            int peak = 0;
            for (int i = 0; i + 1 < data.Length; i += 2) peak = Math.Max(peak, Math.Abs((int)BitConverter.ToInt16(data, i)));
            string dir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Argus", "audio");
            Directory.CreateDirectory(dir);
            string file = Path.Combine(dir, $"{DateTime.Now:yyyyMMdd-HHmmss-fff}.wav");
            using (var w = new BinaryWriter(File.Create(file)))
            {
                w.Write("RIFF"u8); w.Write(36 + data.Length); w.Write("WAVEfmt "u8); w.Write(16);
                w.Write((short)1); w.Write((short)1); w.Write(Rate); w.Write(Rate * 2); w.Write((short)2); w.Write((short)16);
                w.Write("data"u8); w.Write(data.Length); w.Write(data);
            }
            string level = peak < 33 ? "silent" : $"peak {20 * Math.Log10(peak / 32768.0):0} dBFS";
            return $"OK recorded {data.Length / 2.0 / Rate:0.0} s, {level} -> {file}";
        }

        private void Record(int maxMs, Func<bool> halted)
        {
            var devices = (IMMDeviceEnumerator)Activator.CreateInstance(Type.GetTypeFromCLSID(new Guid("BCDE0395-E52F-467C-8E3D-C4579291692E"))!)!;
            Check(devices.GetDefaultAudioEndpoint(0 /*eRender*/, 0 /*eConsole*/, out var device));
            var iid = typeof(IAudioClient).GUID;
            Check(device.Activate(ref iid, 23 /*CLSCTX_ALL*/, IntPtr.Zero, out var o));
            var client = (IAudioClient)o;
            var format = Marshal.AllocHGlobal(18);
            try
            {
                Marshal.WriteInt16(format, 0, 1); Marshal.WriteInt16(format, 2, 1);
                Marshal.WriteInt32(format, 4, Rate); Marshal.WriteInt32(format, 8, Rate * 2);
                Marshal.WriteInt16(format, 12, 2); Marshal.WriteInt16(format, 14, 16); Marshal.WriteInt16(format, 16, 0);
                // loopback + let Windows convert the mix format to 24 kHz mono 16-bit
                Check(client.Initialize(0, 0x00020000 | unchecked((int)0x80000000) | 0x08000000, 10_000_000, 0, format, IntPtr.Zero));
            }
            finally { Marshal.FreeHGlobal(format); }
            var captureIid = typeof(IAudioCaptureClient).GUID;
            Check(client.GetService(ref captureIid, out var service));
            var reader = (IAudioCaptureClient)service;
            var clock = System.Diagnostics.Stopwatch.StartNew();
            long written = 0;
            Check(client.Start());
            try
            {
                while (clock.ElapsedMilliseconds < maxMs && !_stop.Wait(20) && !halted())
                {
                    Check(reader.GetNextPacketSize(out int frames));
                    while (frames > 0)
                    {
                        Check(reader.GetBuffer(out var ptr, out int got, out int flags, out _, out _));
                        var chunk = new byte[got * 2];
                        if ((flags & 2 /*SILENT*/) == 0) Marshal.Copy(ptr, chunk, 0, chunk.Length);
                        _pcm.Write(chunk);
                        written += got;
                        Check(reader.ReleaseBuffer(got));
                        Check(reader.GetNextPacketSize(out frames));
                    }
                    // Loopback delivers nothing while nothing plays: pad so the file keeps real time.
                    long due = clock.ElapsedMilliseconds * Rate / 1000 - written;
                    if (due > Rate / 5) { _pcm.Write(new byte[due * 2]); written += due; }
                }
            }
            finally { client.Stop(); }
        }

        private static void Check(int hr) => Marshal.ThrowExceptionForHR(hr);
    }

    [ComImport, Guid("A95664D2-9614-4F35-A746-DE8DB63617E6"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IMMDeviceEnumerator
    {
        [PreserveSig] int EnumAudioEndpoints(int flow, int state, out IntPtr devices);
        [PreserveSig] int GetDefaultAudioEndpoint(int flow, int role, out IMMDevice device);
    }

    [ComImport, Guid("D666063F-1587-4E43-81F1-B948E807363F"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IMMDevice
    {
        [PreserveSig] int Activate(ref Guid iid, int context, IntPtr parameters, [MarshalAs(UnmanagedType.IUnknown)] out object instance);
    }

    [ComImport, Guid("1CB9AD4C-DBFA-4C32-B178-C2F568A703B2"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IAudioClient
    {
        [PreserveSig] int Initialize(int shareMode, int flags, long bufferDuration, long periodicity, IntPtr format, IntPtr session);
        [PreserveSig] int GetBufferSize(out int frames);
        [PreserveSig] int GetStreamLatency(out long latency);
        [PreserveSig] int GetCurrentPadding(out int frames);
        [PreserveSig] int IsFormatSupported(int shareMode, IntPtr format, out IntPtr closest);
        [PreserveSig] int GetMixFormat(out IntPtr format);
        [PreserveSig] int GetDevicePeriod(out long normal, out long minimum);
        [PreserveSig] int Start();
        [PreserveSig] int Stop();
        [PreserveSig] int Reset();
        [PreserveSig] int SetEventHandle(IntPtr handle);
        [PreserveSig] int GetService(ref Guid iid, [MarshalAs(UnmanagedType.IUnknown)] out object service);
    }

    [ComImport, Guid("C8ADBD64-E71E-48A0-A4DE-185C395CD317"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IAudioCaptureClient
    {
        [PreserveSig] int GetBuffer(out IntPtr data, out int frames, out int flags, out long devicePosition, out long qpcPosition);
        [PreserveSig] int ReleaseBuffer(int frames);
        [PreserveSig] int GetNextPacketSize(out int frames);
    }
}
