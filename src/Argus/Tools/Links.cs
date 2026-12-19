using System.Text.Json;
using System.Security.Cryptography;
using System.Text;
using Argus.Core;
using Argus.Mcp;

namespace Argus.Tools;

/// <summary>Private, bounded session plans. Only row ordinals and aggregate outcomes leave this class.</summary>
internal static class Links
{
    private sealed record Row(string Key, IReadOnlyDictionary<string,string> Values, LinkTargetSnapshot Before, string Kind);
    private sealed record Plan(McpServer Server, DateTimeOffset Expires, JsonElement Source, string SourceIdentity, string Fingerprint,
        LinkTargetBinding Target, IReadOnlyDictionary<string,string> Mapping, List<Row> Rows);
    private static readonly object Gate = new();
    private static readonly Dictionary<string, Plan> Plans = new();
    private static readonly HashSet<string> Applying = new();
    private const int Limit = 200;
    private sealed record Pending(string Operation, string Instance, string Salt, string KeyHash, string ValuesHash, string? ActionId, int Ordinal);
    private static string Hash(string value) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(value)));
    private static string ValueHash(string salt, IReadOnlyDictionary<string,string> values) => Hash(salt + JsonSerializer.Serialize(values.OrderBy(x => x.Key, StringComparer.Ordinal).ToArray()));
    private static string PendingPath(LinkTargetBinding target, string instance) => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Argus", "links-pending", Hash(target.ExecutablePath.ToUpperInvariant() + "\0" + instance) + ".json");
    private sealed class TargetLease : IDisposable
    {
        private readonly Mutex _mutex;
        public TargetLease(LinkTargetBinding target, string instance)
        {
            _mutex = new Mutex(false, "Local\\ArgusLinks-" + Hash(target.ExecutablePath.ToUpperInvariant() + "\0" + instance));
            try { if (!_mutex.WaitOne(TimeSpan.FromSeconds(5))) throw new ToolError("Target is busy with another Links operation."); }
            catch (AbandonedMutexException) { /* durable marker is reconciled below */ }
            catch { _mutex.Dispose(); throw; }
        }
        public void Dispose() { _mutex.ReleaseMutex(); _mutex.Dispose(); }
    }

    // A target-scoped, value-free write-ahead marker makes a lost reply or process crash fail closed across restarts.
    private static string MarkPending(LinkTargetBinding target, Row row, string operation, string? actionId, int ordinal)
    {
        string path = PendingPath(target, row.Before.InstanceId);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        try
        {
            string salt = Convert.ToHexString(RandomNumberGenerator.GetBytes(32));
            using var stream = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.Read, 4096, FileOptions.WriteThrough);
            JsonSerializer.Serialize(stream, new Pending(operation, row.Before.InstanceId, salt, Hash(salt + row.Key), ValueHash(salt, row.Values), actionId, ordinal));
            stream.Flush(true);
            return path;
        }
        catch (IOException) { throw new ToolError("This target has an unresolved Links write; no further write was attempted."); }
    }

    private static void Reconcile(ToolCtx c, Plan plan)
    {
        if (plan.Rows.Count == 0) return;
        string instance = plan.Rows[0].Before.InstanceId;
        string path = PendingPath(plan.Target, instance);
        if (!File.Exists(path)) return;
        Pending pending;
        try { pending = JsonSerializer.Deserialize<Pending>(File.ReadAllText(path)) ?? throw new InvalidDataException(); }
        catch { throw new ToolError("The target has an unreadable pending Links operation; no write was attempted."); }
        if (pending.Instance != instance) throw new ToolError("Pending Links operation belongs to another target instance.");
        var receipt = LinkSurfaces.Receipt(c, plan.Target, pending.Operation);
        if (receipt.InstanceId != instance) throw new ToolError("Pending Links receipt belongs to another target instance.");
        if (receipt.Status == "conflict") { c.Server.RecordLinksStep(pending.ActionId, pending.Operation, pending.Ordinal, "reconciled_conflict"); File.Delete(path); return; }
        if (receipt.Status == "applied")
        {
            var snap = LinkSurfaces.Snapshot(c, plan.Target);
            var rows = plan.Rows.Where(r => Hash(pending.Salt + r.Key) == pending.KeyHash && ValueHash(pending.Salt, r.Values) == pending.ValuesHash).ToArray();
            if (snap.InstanceId == instance && snap.Complete && rows.Length == 1)
            {
                var matches = snap.Records.Where(r => Hash(pending.Salt + r.Key) == pending.KeyHash).ToArray();
                if (matches.Length == 1 && matches[0].MatchCount == 1 && matches[0].Version == receipt.Version && rows[0].Values.All(v => matches[0].Fields.TryGetValue(v.Key, out var x) && x == v.Value)) { c.Server.RecordLinksStep(pending.ActionId, pending.Operation, pending.Ordinal, "reconciled_verified"); File.Delete(path); return; }
            }
        }
        throw new ToolError("The target has an unresolved Links write; no further write was attempted. Reconcile it before retrying.");
    }

    public static ToolResult Run(ToolCtx c, string action)
    {
        if (c.InBatch) throw new ToolError("Links actions must be called directly, not inside batch.");
        return action == "links_preview" ? Preview(c) : Apply(c);
    }

    private static JsonElement Object(ToolCtx c, string name)
    {
        if (!c.Args.TryGetProperty(name, out var value) || value.ValueKind != JsonValueKind.Object)
            throw new ToolError($"{name} must be an object.");
        return value;
    }
    private static string Required(JsonElement value, string name)
    {
        if (!value.TryGetProperty(name, out var v) || v.ValueKind != JsonValueKind.String || string.IsNullOrWhiteSpace(v.GetString()))
            throw new ToolError($"Missing or invalid {name}.");
        return v.GetString()!;
    }
    private static void Check(ToolCtx c) { c.Ct.ThrowIfCancellationRequested(); c.Desk.Guard.EnsureRunning(); }
    private static ToolResult Json(object value) => ToolResult.Of(JsonSerializer.Serialize(value));
    private static object Counts(IEnumerable<string> kinds) { var a = kinds.ToArray(); return new { unchanged = a.Count(x => x == "unchanged"), create = a.Count(x => x == "create"), update = a.Count(x => x == "update"), unknown = a.Count(x => x == "unknown"), conflict = a.Count(x => x == "conflict") }; }

    private static ToolResult Preview(ToolCtx c)
    {
        Check(c);
        var source = Object(c, "source");
        string keyHeader = Required(source, "key");
        var target = LinkSurfaces.BindTarget(c, Object(c, "target"));
        var fields = Object(c, "fields");
        var mapping = new Dictionary<string,string>(StringComparer.Ordinal);
        foreach (var p in fields.EnumerateObject())
        {
            if (p.Value.ValueKind != JsonValueKind.String || string.IsNullOrWhiteSpace(p.Name) || string.IsNullOrWhiteSpace(p.Value.GetString()) || !mapping.TryAdd(p.Name, p.Value.GetString()!))
                throw new ToolError("Invalid field mapping.");
        }
        if (mapping.Count == 0 || mapping.Count > 50 || mapping.Values.Distinct(StringComparer.Ordinal).Count() != mapping.Count) throw new ToolError("Map 1–50 distinct target fields.");
        var table = LinkSurfaces.ReadTable(c, source, mapping.Keys);
        if (table.Rows.Count > Limit) throw new ToolError($"Source exceeds the {Limit}-row limit.");
        var targetSnapshot = LinkSurfaces.Snapshot(c, target);
        var keys = new HashSet<string>(StringComparer.Ordinal);
        var rows = new List<Row>();
        foreach (var item in table.Rows)
        {
            Check(c);
            if (!item.TryGetValue(keyHeader, out string? key) || string.IsNullOrWhiteSpace(key)) throw new ToolError("A source row lacks a key.");
            var values = new Dictionary<string,string>(StringComparer.Ordinal);
            foreach (var pair in mapping)
                if (item.TryGetValue(pair.Key, out var value)) values.Add(pair.Value, value);
                else throw new ToolError("A mapped source field is missing.");
            var matches = targetSnapshot.Records.Where(r => string.Equals(r.Key, key, StringComparison.Ordinal)).ToArray();
            var snap = matches.Length == 1 ? matches[0] with { Complete = targetSnapshot.Complete && matches[0].Complete } : new LinkTargetSnapshot(targetSnapshot.InstanceId, targetSnapshot.AtomicUniqueCas, key, targetSnapshot.Complete, matches.Length, null, null, new Dictionary<string,string>());
            string kind = !keys.Add(key) || snap.MatchCount > 1 ? "conflict" : !snap.Complete || (snap.MatchCount == 1 && (string.IsNullOrEmpty(snap.RecordId) || (snap.AtomicUniqueCas && string.IsNullOrEmpty(snap.Version)))) ? "unknown" : snap.MatchCount == 0 ? "create" :
                values.Any(v => !snap.Fields.ContainsKey(v.Key)) ? "unknown" : values.All(v => snap.Fields[v.Key] == v.Value) ? "unchanged" : "update";
            rows.Add(new(key, values, snap, kind));
        }
        // Mark all occurrences of a repeated source key as conflicted.
        var dup = rows.GroupBy(r => r.Key, StringComparer.Ordinal).Where(g => g.Count() > 1).Select(g => g.Key).ToHashSet(StringComparer.Ordinal);
        rows = rows.Select(r => dup.Contains(r.Key) ? r with { Kind = "conflict" } : r).ToList();
        var id = Guid.NewGuid().ToString("N");
        lock (Gate)
        {
            foreach (var old in Plans.Where(x => x.Value.Expires <= DateTimeOffset.UtcNow).Select(x => x.Key).ToArray()) Plans.Remove(old);
            if (Plans.Count >= 32) throw new ToolError("Too many active Links plans; wait for expiry.");
            Plans.Add(id, new(c.Server, DateTimeOffset.UtcNow.AddMinutes(10), source.Clone(), table.Identity, table.Fingerprint, target, mapping, rows));
        }
        return Json(new { plan_id = id, counts = Counts(rows.Select(r => r.Kind)), rows = rows.Select((r, i) => new { row = i + 1, status = r.Kind }) });
    }

    private static ToolResult Apply(ToolCtx c)
    {
        c.Desk.Cfg.RequireWritable("window.links_apply");
        Check(c);
        string id = c.Need("plan_id");
        Plan plan;
        lock (Gate)
        {
            if (!Plans.TryGetValue(id, out plan!) || plan.Server != c.Server || plan.Expires <= DateTimeOffset.UtcNow) throw new ToolError("Plan is missing or expired; preview again.");
            if (!Applying.Add(id)) throw new ToolError("This plan is already being applied.");
        }
        try
        {
            var allowed = c.Desk.Cfg.Links.WriteApps.Any(path => Path.IsPathFullyQualified(path) && string.Equals(Path.GetFullPath(path), plan.Target.ExecutablePath, StringComparison.OrdinalIgnoreCase));
            if (!allowed) throw new ToolError("Target executable is not in links.write_apps; writes are denied by default.");
            if (plan.Rows.Any(r => !r.Before.AtomicUniqueCas)) throw new ToolError("Target does not advertise atomic unique conditional writes.");
            c.Confirm($"Transfer mapped table data to {plan.Target.ExecutablePath}; plan {id}, {plan.Rows.Count} rows. Fields: {string.Join(", ", plan.Mapping.Select(p => p.Key + " → " + p.Value))}. Apply creates and updates according to this plan?");
            Check(c);
            if (plan.Expires <= DateTimeOffset.UtcNow) throw new ToolError("Plan expired while awaiting approval; preview again.");
            LinkSurfaces.ValidateBinding(c, plan.Target);
            var sourceNow = LinkSurfaces.ReadTable(c, plan.Source, plan.Mapping.Keys);
            if (sourceNow.Identity != plan.SourceIdentity || sourceNow.Fingerprint != plan.Fingerprint) throw new ToolError("Source changed since preview; preview again.");
            using var lease = plan.Rows.Count > 0 ? new TargetLease(plan.Target, plan.Rows[0].Before.InstanceId) : null;
            Reconcile(c, plan);
            var current = LinkSurfaces.Snapshot(c, plan.Target);
            var results = new List<string>();
            foreach (var row in plan.Rows)
            {
                Check(c);
                if (row.Kind == "unchanged")
                {
                    var matches = current.Records.Where(r => r.Key == row.Key).ToArray();
                    results.Add(!current.Complete || current.InstanceId != row.Before.InstanceId ? "unknown" :
                        matches.Length != 1 || matches[0].MatchCount != 1 || matches[0].RecordId != row.Before.RecordId || matches[0].Version != row.Before.Version || row.Values.Any(v => !matches[0].Fields.TryGetValue(v.Key, out var x) || x != v.Value) ? "conflict" : "unchanged");
                    continue;
                }
                if (row.Kind is not ("create" or "update")) { results.Add(row.Kind); continue; }
                LinkSurfaces.ValidateBinding(c, plan.Target);
                string operation = Guid.NewGuid().ToString("D");
                int ordinal = results.Count + 1;
                string? pendingPath = null;
                var receipt = LinkSurfaces.CompareSave(c, plan.Target, row.Before.InstanceId, row.Key, row.Before.RecordId, row.Before.Version, row.Values, operation, () =>
                {
                    pendingPath = MarkPending(plan.Target, row, operation, c.ActionId, ordinal);
                    c.Server.RecordLinksStep(c.ActionId, operation, ordinal, "attempting");
                });
                results.Add(receipt.Status == "conflict" ? "conflict" : receipt.Status == "applied" ? "unknown" : "unknown");
                if (receipt.Status == "applied")
                {
                    Check(c);
                    var after = LinkSurfaces.Lookup(c, plan.Target, row.Key);
                    if (after.Complete && after.InstanceId == row.Before.InstanceId && after.MatchCount == 1 && after.Version == receipt.Version && row.Values.All(v => after.Fields.TryGetValue(v.Key, out var x) && x == v.Value)) results[^1] = "verified";
                }
                c.Server.RecordLinksStep(c.ActionId, operation, ordinal, results[^1]);
                if (pendingPath != null && results[^1] is ("conflict" or "verified")) File.Delete(pendingPath);
                if (results[^1] == "unknown") break;
            }
            while (results.Count < plan.Rows.Count) results.Add("unknown");
            lock (Gate) Plans.Remove(id); // one-shot even when outcome is uncertain
            return Json(new { counts = Counts(results), verified = results.Count(x => x == "verified"), unknown = results.Count(x => x == "unknown"), conflict = results.Count(x => x == "conflict"), rows = results.Select((s, i) => new { row = i + 1, status = s }) });
        }
        finally { lock (Gate) Applying.Remove(id); }
    }
}
