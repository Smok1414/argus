using System.Buffers.Binary;
using System.Diagnostics;
using System.IO.Pipes;
using System.Runtime.InteropServices;
using System.Text.Json;
using Argus.Core;
using Argus.Mcp;

namespace Argus.Tools;

internal sealed record LinkSourceSnapshot(string Identity, string Fingerprint, IReadOnlyList<Dictionary<string, string>> Rows);
internal sealed record LinkTargetBinding(IntPtr Hwnd, uint Pid, string ExecutablePath, long ProcessStartTicks);
internal sealed record LinkTargetSnapshot(string InstanceId, bool AtomicUniqueCas, string Key, bool Complete, int MatchCount, string? RecordId, string? Version, IReadOnlyDictionary<string, string> Fields);
internal sealed record LinkTargetCollection(string InstanceId, bool AtomicUniqueCas, bool Complete, IReadOnlyList<LinkTargetSnapshot> Records);
internal sealed record LinkSaveResult(string Status, string? Version, string InstanceId, string OperationId);

internal static class LinkSurfaces
{
    const string Protocol = "argus-links/v1";
    const int MaxFrame = 1024 * 1024;
    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool GetNamedPipeServerProcessId(Microsoft.Win32.SafeHandles.SafePipeHandle pipe, out uint pid);

    internal static LinkSourceSnapshot ReadTable(ToolCtx c, JsonElement source, IEnumerable<string> headers) => BrowserTools.ReadLinkTable(c, source, headers);
    internal static LinkTargetBinding BindTarget(ToolCtx c, JsonElement target)
    {
        c.Desk.Guard.EnsureRunning();
        string selector = Required(target, "window");
        if (selector.Length < 2 || selector[0] != 'w' || !selector[1..].All(char.IsAsciiDigit)) throw new ToolError("Links requires an explicit window reference.");
        var win = c.Desk.Wins.Resolve(selector); c.Desk.Cfg.CheckApp(win.Process, win.Title);
        string path = Native.ProcessPath(win.Pid) ?? throw new ToolError("Cannot verify target process image.");
        if (!Path.IsPathFullyQualified(path)) throw new ToolError("Cannot verify target process image.");
        try { using var p = Process.GetProcessById((int)win.Pid); return new(win.Hwnd, win.Pid, Path.GetFullPath(path), p.StartTime.ToUniversalTime().Ticks); }
        catch { throw new ToolError("Cannot bind target process."); }
    }
    internal static void ValidateBinding(ToolCtx c, LinkTargetBinding b)
    {
        c.Ct.ThrowIfCancellationRequested(); c.Desk.Guard.EnsureRunning();
        if (!Native.IsWindow(b.Hwnd)) throw new ToolError("Target window is gone.");
        var w = c.Desk.Wins.Info(b.Hwnd); c.Desk.Cfg.CheckApp(w.Process, w.Title);
        if (w.Pid != b.Pid) throw new ToolError("Target window changed process.");
        try
        {
            using var p = Process.GetProcessById((int)b.Pid);
            var path = Native.ProcessPath(b.Pid);
            if (p.StartTime.ToUniversalTime().Ticks != b.ProcessStartTicks || path == null ||
                !string.Equals(Path.GetFullPath(path), b.ExecutablePath, StringComparison.OrdinalIgnoreCase))
                throw new ToolError("Target process binding changed.");
        }
        catch (ToolError) { throw; } catch { throw new ToolError("Target process is no longer available."); }
    }
    internal static LinkTargetSnapshot Lookup(ToolCtx c, LinkTargetBinding b, string key)
    {
        CheckValue(key, 4096); using var d = Exchange(c, b, new { protocol = Protocol, op = "snapshot", key }); var r = d.RootElement; Verify(r, "snapshot");
        var instance = Required(r, "instance_id"); if (Required(r, "key") != key) throw new ToolError("Target returned a mismatched lookup key.");
        bool complete = Bool(r, "complete"), cas = Bool(r.GetProperty("capabilities"), "atomic_unique_cas"); int count = r.GetProperty("match_count").GetInt32();
        if (count < 0 || count > 100000) throw new ToolError("Invalid match count.");
        string? id = Nullable(r, "record_id"), version = Nullable(r, "revision");
        if (count == 1 && (string.IsNullOrWhiteSpace(id) || (cas && string.IsNullOrWhiteSpace(version)))) throw new ToolError("Target omitted record identity or revision.");
        if (count == 0 && (id != null || version != null)) throw new ToolError("Inconsistent absent record.");
        var fields = new Dictionary<string,string>(StringComparer.Ordinal); var f = r.GetProperty("fields");
        if (f.ValueKind != JsonValueKind.Object) throw new ToolError("Invalid target fields.");
        foreach (var x in f.EnumerateObject())
        {
            if (fields.Count >= 128 || x.Value.ValueKind != JsonValueKind.String || !fields.TryAdd(x.Name, x.Value.GetString()!))
                throw new ToolError("Invalid target fields.");
            CheckValue(x.Name, 256);
            if (x.Value.GetString()!.Length > 65536) throw new ToolError("Invalid field length.");
        }
        return new(instance, cas, key, complete, count, id, version, fields);
    }
    internal static LinkTargetCollection Snapshot(ToolCtx c, LinkTargetBinding b)
    {
        using var d = Exchange(c, b, new { protocol = Protocol, op = "snapshot_all" }); var r = d.RootElement; Verify(r, "snapshot_all");
        string instance = Required(r, "instance_id"); bool complete = Bool(r, "complete"), cas = Bool(r.GetProperty("capabilities"), "atomic_unique_cas");
        var a = r.GetProperty("records"); if (a.ValueKind != JsonValueKind.Array || a.GetArrayLength() > 500) throw new ToolError("Invalid Links snapshot.");
        var records = new List<LinkTargetSnapshot>(); var keys = new HashSet<string>(StringComparer.Ordinal);
        foreach (var item in a.EnumerateArray())
        {
            string key = Required(item, "key"); if (!keys.Add(key)) throw new ToolError("Duplicate snapshot key.");
            int count = item.GetProperty("match_count").GetInt32(); if (count < 1 || count > 100000) throw new ToolError("Invalid snapshot match count.");
            string? id = Nullable(item, "record_id"), version = Nullable(item, "revision");
            if (count == 1 && (string.IsNullOrWhiteSpace(id) || (cas && string.IsNullOrWhiteSpace(version)))) throw new ToolError("Target omitted record identity or revision.");
            var fields = new Dictionary<string,string>(StringComparer.Ordinal); var f = item.GetProperty("fields"); if (f.ValueKind != JsonValueKind.Object) throw new ToolError("Invalid target fields.");
            foreach (var x in f.EnumerateObject())
            {
                if (fields.Count >= 128 || x.Value.ValueKind != JsonValueKind.String || !fields.TryAdd(x.Name, x.Value.GetString()!))
                    throw new ToolError("Invalid target fields.");
                CheckValue(x.Name, 256);
                if (x.Value.GetString()!.Length > 65536) throw new ToolError("Invalid field length.");
            }
            records.Add(new(instance,cas,key,complete,count,id,version,fields));
        }
        return new(instance,cas,complete,records);
    }
    internal static LinkSaveResult CompareSave(ToolCtx c, LinkTargetBinding b, string instanceId, string key, string? expectedRecordId, string? expectedVersion, IReadOnlyDictionary<string,string> fields, string operationId, Action beforeSend)
    {
        CheckOperation(operationId); CheckValue(key, 4096); CheckValue(instanceId, 256);
        if ((expectedRecordId == null) != (expectedVersion == null)) throw new ToolError("Expected identity and revision must be supplied together.");
        if (expectedRecordId != null) CheckValue(expectedRecordId, 256); if (expectedVersion != null) CheckValue(expectedVersion, 256);
        if (fields.Count == 0 || fields.Count > 128) throw new ToolError("Invalid field count.");
        foreach (var f in fields) { CheckValue(f.Key, 256); if (f.Value.Length > 65536) throw new ToolError("Invalid field length."); }
        c.Desk.Cfg.RequireWritable("links.compare_save"); c.Desk.Guard.BeforeAction(c.Ct);
        try
        {
            using var d = Exchange(c, b, new
            {
                protocol = Protocol, op = "compare_save", instance_id = instanceId, key,
                expected_record_id = expectedRecordId, expected_revision = expectedVersion,
                fields, request_id = operationId
            }, isWrite: true, beforeSend: beforeSend);
            var result = ParseReceipt(d.RootElement, "compare_save", operationId);
            return result.InstanceId == instanceId ? result : new("unknown", null, instanceId, operationId);
        }
        catch (Exception ex) when (ex is not OperationCanceledException) { return new("unknown", null, instanceId, operationId); }
    }
    internal static LinkSaveResult Receipt(ToolCtx c, LinkTargetBinding b, string operationId) { CheckOperation(operationId); using var d = Exchange(c, b, new { protocol = Protocol, op = "receipt", request_id = operationId }); return ParseReceipt(d.RootElement, "receipt", operationId); }
    private static LinkSaveResult ParseReceipt(JsonElement r, string op, string operationId)
    {
        Verify(r, op); if (Required(r, "request_id") != operationId) throw new ToolError("Mismatched receipt."); var status = Required(r, "status");
        if (status is not ("applied" or "conflict" or "unsupported" or "unknown")) throw new ToolError("Invalid receipt status.");
        var version = Nullable(r, "revision"); if (status == "applied" && string.IsNullOrWhiteSpace(version)) throw new ToolError("Applied receipt omitted revision.");
        return new(status, version, Required(r, "instance_id"), operationId);
    }
    private static JsonDocument Exchange(ToolCtx c, LinkTargetBinding b, object request, bool isWrite = false, Action? beforeSend = null)
    {
        ValidateBinding(c, b); byte[] payload = JsonSerializer.SerializeToUtf8Bytes(request); if (payload.Length > MaxFrame) throw new ToolError("Links request exceeds size limit.");
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(c.Ct); timeout.CancelAfter(TimeSpan.FromSeconds(5));
        try
        {
            using var p = new NamedPipeClientStream(".", $"argus-links-v1-{b.Pid}", PipeDirection.InOut, PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
            p.ConnectAsync(timeout.Token).GetAwaiter().GetResult();
            if (!GetNamedPipeServerProcessId(p.SafePipeHandle, out var pid) || pid != b.Pid)
                throw new ToolError("Links pipe does not belong to selected window.");
            ValidateBinding(c, b);
            if (isWrite && c.Desk.Guard.HumanTookOver) throw new ToolError("The person took over; Links stopped before sending the write.");
            beforeSend?.Invoke();
            byte[] h = new byte[4];
            BinaryPrimitives.WriteInt32LittleEndian(h, payload.Length);
            p.WriteAsync(h, timeout.Token).AsTask().GetAwaiter().GetResult();
            p.WriteAsync(payload, timeout.Token).AsTask().GetAwaiter().GetResult();
            p.FlushAsync(timeout.Token).GetAwaiter().GetResult();
            p.ReadExactlyAsync(h, timeout.Token).AsTask().GetAwaiter().GetResult();
            int n = BinaryPrimitives.ReadInt32LittleEndian(h);
            if (n <= 0 || n > MaxFrame) throw new ToolError("Invalid Links response size.");
            var data = new byte[n];
            p.ReadExactlyAsync(data, timeout.Token).AsTask().GetAwaiter().GetResult();
            ValidateBinding(c, b);
            return JsonDocument.Parse(data, new JsonDocumentOptions { MaxDepth = 16 });
        }
        catch (OperationCanceledException) when (!c.Ct.IsCancellationRequested) { throw new ToolError("Links target timed out."); }
        catch (ToolError) { throw; } catch (Exception ex) when (ex is IOException or JsonException or UnauthorizedAccessException) { throw new ToolError("Links target connection or response failed."); }
    }
    private static void Verify(JsonElement r, string op) { if (Required(r,"protocol") != Protocol || Required(r,"op") != op) throw new ToolError("Invalid Links protocol response."); }
    private static string Required(JsonElement o, string name) { if (o.ValueKind != JsonValueKind.Object || !o.TryGetProperty(name,out var v) || v.ValueKind != JsonValueKind.String || string.IsNullOrEmpty(v.GetString())) throw new ToolError("Invalid Links message."); var s=v.GetString()!; CheckValue(s,4096); return s; }
    private static bool Bool(JsonElement o,string name) { if (!o.TryGetProperty(name,out var v) || v.ValueKind is not (JsonValueKind.True or JsonValueKind.False)) throw new ToolError("Invalid Links message."); return v.GetBoolean(); }
    private static string? Nullable(JsonElement o,string name) { if (!o.TryGetProperty(name,out var v)) throw new ToolError("Invalid Links message."); if(v.ValueKind==JsonValueKind.Null)return null; if(v.ValueKind!=JsonValueKind.String)throw new ToolError("Invalid Links message."); var s=v.GetString()!; CheckValue(s,4096); return s; }
    private static void CheckValue(string s,int max) { if(string.IsNullOrEmpty(s)||s.Length>max)throw new ToolError("Invalid Links value length."); }
    private static void CheckOperation(string s) { if(!Guid.TryParseExact(s,"D",out _))throw new ToolError("Invalid Links operation id."); }
}
