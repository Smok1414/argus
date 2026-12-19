using System.Collections.Concurrent;
using System.Globalization;
using System.Text;
using System.Text.Json;
using Argus.Core;

namespace Argus.Safety;

/// <summary>Local recording settings. Recording requires explicit opt-in.</summary>
public sealed class RecordingConfig
{
    public bool Enabled { get; set; } = false;
    public int MaxDim { get; set; } = 1280;
    public int JpegQuality { get; set; } = 60;
    public int RetentionDays { get; set; } = 7;
    public int MaxMbPerDay { get; set; } = 300;
}

/// <summary>
/// Opt-in, best-effort recording of an explicitly authorized window. The window is rendered separately,
/// not captured from the desktop. Policy rectangles are masked before a frame enters the bounded queue.
/// This does not detect passwords or other secrets displayed within an allowed window. Callers must skip
/// sensitive sources and actions; browser URL policy, in particular, must be checked by the caller.
/// </summary>
public sealed class Recorder : IDisposable
{
    private sealed record Frame(Bitmap Bitmap, string Tool, DateTimeOffset Taken, string? SessionId,
        string? ActionId, long Generation, int Masked);

    private const int QueueCapacity = 4;
    private const int MaskPad = 2;
    private readonly Func<IEnumerable<Rectangle>> _blackout;
    private readonly BlockingCollection<Frame> _queue = new(QueueCapacity);
    private readonly ConcurrentDictionary<string, byte> _warned = new();
    private readonly object _gate = new();
    private readonly int _maxDim, _quality, _retentionDays;
    private readonly long _capBytes;
    private bool _enabled, _disposed;
    private long _generation;
    private Thread? _worker;
    private int _capturing, _written, _dropped;
    private DateTime _swept;

    public Recorder(RecordingConfig cfg, Func<IEnumerable<Rectangle>> blackout)
    {
        ArgumentNullException.ThrowIfNull(cfg);
        ArgumentNullException.ThrowIfNull(blackout);
        _blackout = blackout;
        _enabled = cfg.Enabled;
        _maxDim = Math.Clamp(cfg.MaxDim, 200, 4096);
        _quality = Math.Clamp(cfg.JpegQuality, 20, 95);
        // Keep resource limits finite even when configuration is zero or invalid.
        _retentionDays = Math.Clamp(cfg.RetentionDays, 1, 365);
        _capBytes = Math.Clamp(cfg.MaxMbPerDay, 1, 4096) * 1024L * 1024L;
        Dir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Argus", "frames");
    }

    public string Dir { get; }

    /// <summary>Disabling synchronously invalidates and disposes queued frames and waits for any active write.</summary>
    public bool Enabled
    {
        get { lock (_gate) return _enabled && !_disposed; }
        set
        {
            lock (_gate)
            {
                if (_disposed || _enabled == value) return;
                _enabled = value;
                if (!value) { _generation++; Drain(); }
            }
        }
    }

    public (int written, int dropped) Stats => (Volatile.Read(ref _written), Volatile.Read(ref _dropped));

    public static Func<IEnumerable<Rectangle>> BlackoutFor(Desk desk)
    {
        ArgumentNullException.ThrowIfNull(desk);
        return () => desk.Wins.List().Where(w => !w.Minimized && desk.IsDenied(w)).Select(w => w.Bounds).ToList();
    }

    /// <summary>Legacy rectangle capture is unavailable because an area does not establish window authorization.</summary>
    public void AfterAction(string tool, Rectangle area)
    {
        if (Enabled) Drop();
    }

    /// <summary>
    /// Capture only the specified authorized window. Pass the exact audit session/action IDs for report association.
    /// Set sensitiveSource for any sensitive action or source, including disallowed browser URLs. The caller must
    /// independently establish that this window is the action's authorized target; unknown targets must be skipped.
    /// A type action is always skipped. No screenshot fallback is used if window rendering fails.
    /// </summary>
    public void AfterAction(string tool, Desk desk, WinInfo target, string? sessionId = null,
        string? actionId = null, bool sensitiveSource = false)
    {
        long generation;
        lock (_gate)
        {
            if (!_enabled || _disposed) return;
            generation = _generation;
        }
        if (sensitiveSource || string.Equals(tool, "type", StringComparison.OrdinalIgnoreCase) ||
            sessionId?.Length > 256 || actionId?.Length > 256) { Drop(); return; }
        if (Interlocked.CompareExchange(ref _capturing, 1, 0) != 0) { Drop(); return; }
        Bitmap? bitmap = null;
        try
        {
            ArgumentNullException.ThrowIfNull(desk);
            ArgumentNullException.ThrowIfNull(target);
            if (target.Hwnd == IntPtr.Zero || !Native.IsWindow(target.Hwnd) || WinMgr.SecureDesktopActive()) { Drop(); return; }
            var before = desk.Wins.Info(target.Hwnd);
            if (before.Pid != target.Pid || before.Minimized || desk.IsDenied(before) ||
                !Native.GetWindowRect(target.Hwnd, out var windowRect)) { Drop(); return; }
            long width = (long)windowRect.Right - windowRect.Left, height = (long)windowRect.Bottom - windowRect.Top;
            if (width <= 0 || height <= 0 || width > 8192 || height > 8192 || width * height > 16_000_000)
            { Drop(); return; }
            // Resolve masks before capture; checking again immediately afterwards fails closed on changes.
            var masks = (_blackout() ?? throw new InvalidOperationException("No policy masks")).ToList();
            bitmap = ScreenCap.CaptureWindowOffscreen(before.Hwnd);
            if (bitmap == null) { Drop(); return; }
            var after = desk.Wins.Info(target.Hwnd);
            var masksAfter = (_blackout() ?? throw new InvalidOperationException("No policy masks")).ToList();
            if (!Native.IsWindow(target.Hwnd) || after.Pid != before.Pid || after.Bounds != before.Bounds ||
                after.Title != before.Title || after.Minimized || desk.IsDenied(after) ||
                bitmap.Size != before.Bounds.Size || !masks.SequenceEqual(masksAfter)) { Drop(); return; }
            int masked = Mask(bitmap, before.Bounds.Location, masks);
            var frame = new Frame(bitmap, SafeName(tool), DateTimeOffset.Now, sessionId, actionId, generation, masked);
            lock (_gate)
            {
                if (_disposed || !_enabled || generation != _generation) { Drop(); return; }
                StartWorker();
                if (!_queue.TryAdd(frame)) { Drop(); return; }
                bitmap = null;
            }
        }
        catch (Exception ex)
        {
            Drop();
            WarnOnce("capture", $"capture failed, frame dropped: {ex.GetType().Name}");
        }
        finally { bitmap?.Dispose(); Volatile.Write(ref _capturing, 0); }
    }

    /// <summary>Disables recording and drops queued frames. An in-flight capture cannot enqueue afterwards.</summary>
    public void Dispose()
    {
        Thread? worker;
        lock (_gate)
        {
            if (_disposed) return;
            _disposed = true;
            _enabled = false;
            _generation++;
            Drain();
            _queue.CompleteAdding();
            worker = _worker;
        }
        // The worker owns the collection for its remaining lifetime; avoid disposing it under an active worker.
        if (worker == null) _queue.Dispose();
        else if (worker != Thread.CurrentThread && worker.Join(2000)) _queue.Dispose();
    }

    // Called with _gate held.
    private void StartWorker()
    {
        if (_worker != null) return;
        _worker = new Thread(Run) { IsBackground = true, Name = "argus-recorder", Priority = ThreadPriority.BelowNormal };
        _worker.Start();
    }

    private void Run()
    {
        try
        {
            foreach (var frame in _queue.GetConsumingEnumerable())
            {
                try { Record(frame); }
                finally { frame.Bitmap.Dispose(); }
            }
        }
        catch (Exception ex) { WarnOnce("worker", $"worker stopped: {ex.GetType().Name}"); }
    }

    private void Record(Frame frame)
    {
        try
        {
            double scale = Math.Min(1.0, _maxDim / (double)Math.Max(frame.Bitmap.Width, frame.Bitmap.Height));
            byte[] data;
            if (scale < 1)
            {
                using var small = ScreenCap.Resize(frame.Bitmap, Math.Max(1, (int)Math.Round(frame.Bitmap.Width * scale)),
                    Math.Max(1, (int)Math.Round(frame.Bitmap.Height * scale)));
                data = ScreenCap.Encode(small, "jpeg", _quality).data;
            }
            else data = ScreenCap.Encode(frame.Bitmap, "jpeg", _quality).data;

            // The gate serializes all disk writes with disable/dispose. Generation prevents old frames from
            // being written after a disable followed by a quick re-enable.
            lock (_gate)
            {
                if (_disposed || !_enabled || frame.Generation != _generation) { Drop(); return; }
                Save(frame, data);
            }
        }
        catch (Exception ex) { Drop(); WarnOnce("write", $"frame dropped: {ex.GetType().Name}"); }
    }

    private void Save(Frame frame, byte[] data)
    {
        // The named mutex coordinates daily accounting across recorder instances and processes.
        using var mutex = new Mutex(false, @"Global\ArgusRecorderFramesV2");
        bool held = false;
        try
        {
            try { held = mutex.WaitOne(0); }
            catch (AbandonedMutexException) { held = true; }
            if (!held) { Drop(); return; }
            if (_swept != DateTime.Today) Sweep();
            string day = frame.Taken.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
            string dir = Path.Combine(Dir, day);
            Directory.CreateDirectory(dir);
            string name = frame.Taken.ToString("HHmmssfff", CultureInfo.InvariantCulture) + "-" + frame.Tool + "-" + Guid.NewGuid().ToString("N");
            string imagePath = Path.Combine(dir, name + ".jpg");
            string metaPath = Path.Combine(dir, name + ".json");
            byte[] metadata = JsonSerializer.SerializeToUtf8Bytes(new
            {
                version = 1, image = name + ".jpg", captured_at = frame.Taken.ToString("o", CultureInfo.InvariantCulture),
                tool = frame.Tool, session_id = frame.SessionId, action_id = frame.ActionId, masked_windows = frame.Masked
            });
            long used = 0;
            foreach (var file in new DirectoryInfo(dir).EnumerateFiles()) used = checked(used + file.Length);
            if (used + data.LongLength + metadata.LongLength > _capBytes) { Drop(); return; }
            string imageTmp = imagePath + ".tmp", metaTmp = metaPath + ".tmp";
            bool complete = false;
            try
            {
                using (var stream = new FileStream(imageTmp, FileMode.CreateNew, FileAccess.Write, FileShare.None)) stream.Write(data);
                using (var stream = new FileStream(metaTmp, FileMode.CreateNew, FileAccess.Write, FileShare.None)) stream.Write(metadata);
                File.Move(imageTmp, imagePath);
                File.Move(metaTmp, metaPath); // sidecar is the commit marker for report readers
                complete = true;
                Interlocked.Increment(ref _written);
            }
            finally
            {
                TryDelete(imageTmp); TryDelete(metaTmp);
                if (!complete) { TryDelete(imagePath); TryDelete(metaPath); }
            }
        }
        finally { if (held) mutex.ReleaseMutex(); }
    }

    private static int Mask(Bitmap bitmap, Point origin, List<Rectangle> rectangles)
    {
        using var graphics = Graphics.FromImage(bitmap);
        var bounds = new Rectangle(Point.Empty, bitmap.Size);
        int count = 0;
        foreach (var rectangle in rectangles)
        {
            var rect = Rectangle.Inflate(rectangle, MaskPad, MaskPad);
            rect.Offset(-origin.X, -origin.Y);
            rect.Intersect(bounds);
            if (rect.Width <= 0 || rect.Height <= 0) continue;
            graphics.FillRectangle(Brushes.Black, rect);
            count++;
        }
        return count;
    }

    private void Sweep()
    {
        _swept = DateTime.Today;
        if (!Directory.Exists(Dir)) return;
        var cutoff = DateTime.Today.AddDays(-_retentionDays);
        foreach (var dir in Directory.EnumerateDirectories(Dir))
        {
            string name = Path.GetFileName(dir);
            if (!DateTime.TryParseExact(name, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var day) || day >= cutoff) continue;
            try { Directory.Delete(dir, recursive: true); }
            catch (Exception ex) { WarnOnce("retention", $"retention cleanup failed: {ex.GetType().Name}"); }
        }
    }

    // Called with _gate held; the worker may already own one frame and checks the generation before writing.
    private void Drain()
    {
        while (_queue.TryTake(out var frame)) { frame.Bitmap.Dispose(); Drop(); }
    }

    private static void TryDelete(string path) { try { File.Delete(path); } catch { } }
    private void Drop() => Interlocked.Increment(ref _dropped);
    private void WarnOnce(string kind, string message) { if (_warned.TryAdd(kind, 0)) Log.Warn("Recorder: " + message); }

    private static string SafeName(string? tool)
    {
        if (string.IsNullOrEmpty(tool)) return "action";
        var result = new StringBuilder(Math.Min(tool.Length, 32));
        foreach (char ch in tool)
        {
            if (result.Length >= 32) break;
            char c = char.ToLowerInvariant(ch);
            result.Append(c is (>= 'a' and <= 'z') or (>= '0' and <= '9') or '_' ? c : '_');
        }
        return result.ToString();
    }
}
