using System.IO.Pipes;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

static class Program
{
    [STAThread] static void Main(string[] args)
    {
        if (args.Length != 1) throw new ArgumentException("Expected fixture store path");
        ApplicationConfiguration.Initialize();
        Application.Run(new Editor(Path.GetFullPath(args[0])));
    }
}

sealed class Store(string path)
{
    const string Protocol = "argus-links/v1";
    readonly string mutexName = "Local\\LinksFixture-" + Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(path.ToUpperInvariant())));
#if SAFE
    const bool Safe = true;
#else
    const bool Safe = false;
#endif
    JsonObject Transaction(Func<JsonObject, JsonObject> action, bool write)
    {
        using var mutex = new Mutex(false, mutexName);
        try { mutex.WaitOne(); } catch (AbandonedMutexException) { }
        try {
            var data = JsonNode.Parse(File.ReadAllText(path))!.AsObject();
            var result = action(data);
            if (write) {
                var temp = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
                using (var output = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None, 4096, FileOptions.WriteThrough)) {
                    var bytes = Encoding.UTF8.GetBytes(data.ToJsonString()); output.Write(bytes); output.Flush(true);
                }
                File.Move(temp, path, true);
            }
            return result;
        } finally { mutex.ReleaseMutex(); }
    }
    public JsonObject Handle(JsonObject req) => Transaction(data => {
        string op = (string?)req["op"] ?? "";
        string instance = (string)data["instance_id"]!;
        var reply = new JsonObject { ["protocol"] = Protocol, ["op"] = op, ["instance_id"] = instance };
        var records = data["records"]!.AsArray();
        var receipts = data["receipts"]!.AsObject();
        if (op == "snapshot_all") {
            reply["capabilities"] = new JsonObject { ["atomic_unique_cas"] = Safe };
            bool complete = records.Count <= 500 && !((bool?)data["partial"] ?? false);
            reply["complete"] = complete;
            var all = new JsonArray();
            if (complete) foreach (var group in records.OfType<JsonObject>().GroupBy(r => (string?)r["key"] ?? "")) {
                var items = group.ToArray(); var one = items.Length == 1 ? items[0] : null;
                all.Add(new JsonObject { ["key"] = group.Key, ["match_count"] = items.Length,
                    ["record_id"] = (string?)one?["id"], ["revision"] = (string?)one?["revision"],
                    ["fields"] = one?["fields"]?.DeepClone() ?? new JsonObject() });
            }
            reply["records"] = all; return reply;
        }
        if (op == "receipt") {
            string id = (string?)req["request_id"] ?? "";
            var receipt = receipts[id] as JsonObject;
            reply["request_id"] = id; reply["status"] = (string?)receipt?["status"] ?? "unknown";
            reply["revision"] = (string?)receipt?["revision"]; return reply;
        }
        string key = (string?)req["key"] ?? "";
        var matches = records.OfType<JsonObject>().Where(r => (string?)r["key"] == key).ToArray();
        if (op == "snapshot") {
            var r = matches.Length == 1 ? matches[0] : null;
            reply["capabilities"] = new JsonObject { ["atomic_unique_cas"] = Safe };
            reply["key"] = key; reply["complete"] = true; reply["match_count"] = matches.Length;
            reply["record_id"] = (string?)r?["id"]; reply["revision"] = (string?)r?["revision"];
            reply["fields"] = r?["fields"]?.DeepClone() ?? new JsonObject(); return reply;
        }
        if (op != "compare_save" && op != "editor_save") throw new InvalidDataException("Unknown operation");
        string requestId = (string?)req["request_id"] ?? "";
        if (receipts[requestId] is JsonObject previous) {
            reply["request_id"] = requestId; reply["status"] = (string?)previous["status"]; reply["revision"] = (string?)previous["revision"]; return reply;
        }
        data["compare_attempts"] = ((int?)data["compare_attempts"] ?? 0) + 1;
        data["last_expected_revision"] = (string?)req["expected_revision"];
        string? expected = (string?)req["expected_revision"];
        string? expectedId = (string?)req["expected_record_id"];
        string status = !Safe && op == "compare_save" ? "unsupported" : !Safe && op == "editor_save" ? "applied" : (string?)req["instance_id"] != instance || matches.Length > 1 ||
            (matches.Length == 0 ? expected != null || expectedId != null : expected != (string?)matches[0]["revision"] || expectedId != (string?)matches[0]["id"]) ? "conflict" : "applied";
        string? revision = matches.Length == 1 ? (string?)matches[0]["revision"] : null;
        if (status == "applied") {
            JsonObject record;
            if (matches.Length == 0 || (!Safe && op == "editor_save" && expected == null)) { record = new JsonObject { ["id"] = Guid.NewGuid().ToString(), ["key"] = key, ["fields"] = new JsonObject() }; records.Add(record); revision = "1"; }
            else { record = matches[0]; revision = (long.Parse(revision!) + 1).ToString(); }
            foreach (var field in req["fields"]!.AsObject()) record["fields"]![field.Key] = field.Value?.DeepClone();
            record["revision"] = revision;
            data["writes"] = ((int?)data["writes"] ?? 0) + 1;
        }
        receipts[requestId] = new JsonObject { ["status"] = status, ["revision"] = revision };
        reply["request_id"] = requestId; reply["status"] = status; reply["revision"] = revision;
        if (op == "compare_save" && status == "applied" && ((int?)data["drop_response"] ?? 0) > 0) {
            data["drop_response"] = (int)data["drop_response"]! - 1; reply["_drop_response"] = true;
        }
        if (op == "compare_save" && status == "applied" && (string?)data["signal_path"] is string signal && (string?)data["release_path"] is string release) {
            reply["_signal"] = signal; reply["_release"] = release;
            data.Remove("signal_path"); data.Remove("release_path");
        }
        return reply;
    }, (string?)req["op"] is "compare_save" or "editor_save");
    public JsonObject Snapshot(string key) => Handle(new JsonObject { ["op"] = "snapshot", ["key"] = key });
    public JsonObject Save(string key, string? id, string? revision, string value) => Handle(new JsonObject {
        ["op"] = "editor_save", ["instance_id"] = (string?)Snapshot(key)["instance_id"], ["key"] = key,
        ["expected_record_id"] = id, ["expected_revision"] = revision, ["fields"] = new JsonObject { ["value"] = value }, ["request_id"] = Guid.NewGuid().ToString() });
}

sealed class Editor : Form
{
    readonly Store store;
    readonly TextBox key = new() { Name = "key", Text = "K01" };
    readonly TextBox value = new() { Name = "value" };
    readonly Label status = new() { Name = "status", AutoSize = true };
    string? revision;
    string? recordId;
    public Editor(string path)
    {
        store = new Store(path); Text = "Links fixture editor " + Environment.ProcessId; Width = 480; Height = 260;
        var panel = new FlowLayoutPanel { Dock = DockStyle.Fill, FlowDirection = FlowDirection.TopDown, WrapContents = false };
        var load = new Button { Name = "load", Text = "Load" }; var save = new Button { Name = "save", Text = "Save" };
        panel.Controls.AddRange([new Label { Text = "Key" }, key, load, new Label { Text = "Value" }, value, save, status]); Controls.Add(panel);
        load.Click += (_, _) => { var r = store.Snapshot(key.Text); revision = (string?)r["revision"]; recordId = (string?)r["record_id"]; value.Text = (string?)r["fields"]?["value"] ?? ""; status.Text = "Matches " + (int)r["match_count"]! + "; revision " + revision; };
        save.Click += (_, _) => { var r = store.Save(key.Text, recordId, revision, value.Text); status.Text = (string?)r["status"] ?? "error"; revision = (string?)r["revision"]; };
        _ = Task.Run(PipeLoop);
    }
    async Task PipeLoop()
    {
        while (!IsDisposed) {
            try {
                await using var pipe = new NamedPipeServerStream("argus-links-v1-" + Environment.ProcessId, PipeDirection.InOut, 1, PipeTransmissionMode.Byte, PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
                await pipe.WaitForConnectionAsync();
                byte[] length = new byte[4]; await pipe.ReadExactlyAsync(length); int n = BitConverter.ToInt32(length);
                if (n < 1 || n > 1024 * 1024) continue;
                byte[] payload = new byte[n]; await pipe.ReadExactlyAsync(payload);
                var req = JsonNode.Parse(payload)!.AsObject();
                if ((string?)req["protocol"] != "argus-links/v1") continue;
                if ((string?)req["op"] is not ("snapshot" or "snapshot_all" or "compare_save" or "receipt")) continue;
                var result = store.Handle(req);
                if ((bool?)result["_drop_response"] == true) continue;
                if ((string?)result["_signal"] is string signal && (string?)result["_release"] is string release) {
                    result.Remove("_signal"); result.Remove("_release"); File.WriteAllText(signal, "committed");
                    var timeout = DateTime.UtcNow.AddSeconds(15);
                    while (!File.Exists(release) && DateTime.UtcNow < timeout) await Task.Delay(25);
                }
                byte[] response = JsonSerializer.SerializeToUtf8Bytes(result);
                await pipe.WriteAsync(BitConverter.GetBytes(response.Length)); await pipe.WriteAsync(response); await pipe.FlushAsync();
            } catch (Exception) { await Task.Delay(100); }
        }
    }
}
