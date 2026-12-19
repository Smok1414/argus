using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.IO.Pipes;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Win32;

namespace Argus.Core;

/// <summary>Length-prefixed messages (4-byte little-endian length + UTF-8 JSON): the browser's native-messaging framing, reused on the pipes.</summary>
public static class Frames
{
    public const int MaxToBrowser = 1024 * 1024;     // the browser refuses larger messages from a native host
    private const int MaxIncoming = 256 * 1024 * 1024;

    public static void Write(Stream s, byte[] payload)
    {
        Span<byte> len = stackalloc byte[4];
        BinaryPrimitives.WriteInt32LittleEndian(len, payload.Length);
        s.Write(len);
        s.Write(payload);
        s.Flush();
    }

    /// <summary>One message, or null at end of stream.</summary>
    public static byte[]? Read(Stream s)
    {
        var len = new byte[4];
        if (!Fill(s, len)) return null;
        int n = BinaryPrimitives.ReadInt32LittleEndian(len);
        if (n < 0 || n > MaxIncoming) throw new InvalidDataException($"bad message length {n}");
        var buf = new byte[n];
        return Fill(s, buf) ? buf : null;
    }

    private static bool Fill(Stream s, byte[] buf)
    {
        int off = 0;
        while (off < buf.Length)
        {
            int r = s.Read(buf, off, buf.Length - off);
            if (r <= 0) return false;
            off += r;
        }
        return true;
    }
}

/// <summary>
/// The browser bridge: Chrome / Edge start argus.exe as the extension's native-messaging host and talk to it over
/// stdin/stdout. The bridge opens a named pipe (current user only) that every Argus session on this PC connects to,
/// and relays between the sessions and the extension. Nothing listens on the network, and the browser never retries
/// a connection that fails (there is none to fail).
/// </summary>
public static class NativeHost
{
    public const string PipePrefix = "argus-bridge-";

    public static int Run(string[] args)
    {
        Log.Init(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Argus", "logs"));
        Log.Info($"browser bridge {Environment.ProcessId} started for {args.FirstOrDefault() ?? "?"}");
        var stdin = Console.OpenStandardInput();
        var stdout = Console.OpenStandardOutput();
        var outGate = new object();
        var sessions = new ConcurrentDictionary<int, (NamedPipeServerStream pipe, object gate)>();
        int next = 0;

        void ToBrowser(string json)
        {
            var bytes = Encoding.UTF8.GetBytes(json);
            if (bytes.Length > Frames.MaxToBrowser) { Log.Warn($"browser bridge: dropped a {bytes.Length}-byte message (over the browser's limit)"); return; }
            lock (outGate)
            {
                try { Frames.Write(stdout, bytes); }
                catch { Environment.Exit(0); } // the browser is gone
            }
        }

        void Pump(int id, NamedPipeServerStream pipe)
        {
            try
            {
                while (Frames.Read(pipe) is { } f)
                    ToBrowser($"{{\"s\":{id},\"m\":{Encoding.UTF8.GetString(f)}}}");
            }
            catch (Exception e) { Log.Debug("browser bridge session: " + e.Message); }
            finally
            {
                sessions.TryRemove(id, out _);
                pipe.Dispose();
                ToBrowser($"{{\"s\":{id},\"t\":\"close\"}}");
            }
        }

        string pipeName = PipePrefix + Environment.ProcessId;
        var accept = new Thread(() =>
        {
            while (true)
            {
                NamedPipeServerStream pipe;
                try
                {
                    // Overlapped (Asynchronous): with a synchronous handle Windows serializes I/O on it, so the pump blocked
                    // in Read would hold up every Write to the same session.
                    pipe = new NamedPipeServerStream(pipeName, PipeDirection.InOut, NamedPipeServerStream.MaxAllowedServerInstances,
                        PipeTransmissionMode.Byte, PipeOptions.CurrentUserOnly | PipeOptions.Asynchronous);
                    pipe.WaitForConnection();
                }
                catch (Exception e) { Log.Warn("browser bridge pipe: " + e.Message); Thread.Sleep(1000); continue; }
                int id = Interlocked.Increment(ref next);
                sessions[id] = (pipe, new object());
                ToBrowser($"{{\"s\":{id},\"t\":\"open\"}}");
                new Thread(() => Pump(id, pipe)) { IsBackground = true, Name = $"bridge-session-{id}" }.Start();
            }
        }) { IsBackground = true, Name = "bridge-accept" };
        accept.Start();

        // Browser → sessions. End of stdin means the browser (or the extension) closed the connection.
        while (true)
        {
            byte[]? f;
            try { f = Frames.Read(stdin); } catch (Exception e) { Log.Debug("browser bridge stdin: " + e.Message); break; }
            if (f == null) break;
            try
            {
                using var doc = JsonDocument.Parse(f);
                var root = doc.RootElement;
                if (!root.TryGetProperty("s", out var s) || !s.TryGetInt32(out int id) || !root.TryGetProperty("m", out var m)) continue;
                if (!sessions.TryGetValue(id, out var session)) continue;
                var bytes = Encoding.UTF8.GetBytes(m.GetRawText());
                lock (session.gate)
                {
                    try { Frames.Write(session.pipe, bytes); } catch { /* that session ended; its pump reports it */ }
                }
            }
            catch (JsonException e) { Log.Debug("browser bridge: bad message from the browser: " + e.Message); }
        }
        Log.Info($"browser bridge {Environment.ProcessId}: the browser closed the connection");
        return 0;
    }
}

/// <summary>Registers the bridge with Chrome and Edge for the current user (HKCU, no admin rights).</summary>
public static class BridgeRegistry
{
    public const string HostName = "com.qinob.argus";
    private static readonly string[] Keys =
    [
        @"Software\Google\Chrome\NativeMessagingHosts\" + HostName,
        @"Software\Microsoft\Edge\NativeMessagingHosts\" + HostName,
    ];

    public static string ManifestPath =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Argus", "browser-bridge", HostName + ".json");

    public static void Register(string exe, IEnumerable<string> extensionIds)
    {
        var manifest = new JsonObject
        {
            ["name"] = HostName,
            ["description"] = "Argus computer use: connects the Argus browser extension to Argus on this PC",
            ["path"] = exe,
            ["type"] = "stdio",
            ["allowed_origins"] = new JsonArray(extensionIds.Select(id => (JsonNode)JsonValue.Create($"chrome-extension://{id}/")!).ToArray()),
        };
        Directory.CreateDirectory(Path.GetDirectoryName(ManifestPath)!);
        File.WriteAllText(ManifestPath, manifest.ToJsonString(new JsonSerializerOptions { WriteIndented = true }), new UTF8Encoding(false));
        foreach (var k in Keys)
        {
            using var key = Registry.CurrentUser.CreateSubKey(k);
            key.SetValue("", ManifestPath);
        }
    }

    public static void Unregister()
    {
        foreach (var k in Keys) Registry.CurrentUser.DeleteSubKeyTree(k, throwOnMissingSubKey: false);
        try { File.Delete(ManifestPath); } catch { }
    }

    /// <summary>The exe the browsers will start as the bridge, or null when it is not registered (or that file is gone).</summary>
    public static string? RegisteredExe()
    {
        foreach (var k in Keys)
        {
            try
            {
                using var key = Registry.CurrentUser.OpenSubKey(k);
                if (key?.GetValue("") is not string manifest || !File.Exists(manifest)) continue;
                var path = JsonNode.Parse(File.ReadAllText(manifest))?["path"]?.GetValue<string>();
                if (path != null && File.Exists(path)) return path;
            }
            catch { /* unreadable: treat as not registered */ }
        }
        return null;
    }
}
