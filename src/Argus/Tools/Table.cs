using System.Security.Cryptography;
using System.Text;
using Argus.Core;

namespace Argus.Tools;

// Extracts only already-observed nodes. It never invokes UIA patterns or realizes items.
internal static class TableSnapshot
{
    internal const int MaxNodes = 12000, MaxRows = 2000, MaxColumns = 50, MaxText = 4096;

    internal sealed class Data
    {
        public List<string> Headers = [];
        public List<Row> Rows = [];
        public bool Truncated;
        public bool ColumnsTruncated;
        public bool TextTruncated;
    }

    internal sealed record Row(string Key, string[] Cells);

    internal static Data Extract(UiNode root)
    {
        var data = new Data();
        var pending = new Stack<UiNode>();
        for (int i = root.Children.Count - 1; i >= 0; i--) pending.Push(root.Children[i]);
        int visited = 0;
        while (pending.Count > 0)
        {
            if (++visited > MaxNodes) { data.Truncated = true; break; }
            var node = pending.Pop();
            // A nested table is a separate source, not part of this table's rows.
            if (node.Role is Roles.Table or Roles.DataGrid or Roles.List) continue;
            if (node.Role == Roles.HeaderItem)
            {
                if (data.Headers.Count < MaxColumns) data.Headers.Add(Text(node, data));
                else data.ColumnsTruncated = true;
                continue;
            }
            if (node.Role is Roles.DataItem or Roles.ListItem or Roles.TreeItem)
            {
                if (data.Rows.Count >= MaxRows) { data.Truncated = true; break; }
                var cells = node.Children.Where(n => n.Role is not (Roles.ScrollBar or Roles.Header)).ToList();
                if (cells.Count > MaxColumns) data.ColumnsTruncated = true;
                data.Rows.Add(new Row(node.Key, cells.Count == 0 ? [Text(node, data)] : cells.Take(MaxColumns).Select(n => Text(n, data)).ToArray()));
                continue;
            }
            for (int i = node.Children.Count - 1; i >= 0; i--) pending.Push(node.Children[i]);
        }
        return data;
    }

    private static string Text(UiNode node, Data data)
    {
        if (node.Password) return "[protected]";
        string value = node.Value.Length > 0 ? node.Value : node.Name;
        if (value.Length == 0)
        {
            var parts = new List<string>();
            var pending = new Stack<(UiNode Node, int Depth)>();
            pending.Push((node, 0));
            int visited = 0;
            while (pending.Count > 0)
            {
                if (++visited > 128) { data.TextTruncated = true; break; }
                var (child, depth) = pending.Pop();
                if (child.Password) { parts.Add("[protected]"); continue; }
                if (child.Children.Count == 0)
                {
                    var part = child.Value.Length > 0 ? child.Value : child.Name;
                    if (part.Length > 0) parts.Add(part.Length > MaxText ? part[..MaxText] : part);
                    if (part.Length > MaxText) data.TextTruncated = true;
                }
                else if (depth < 8)
                    for (int i = child.Children.Count - 1; i >= 0; i--) pending.Push((child.Children[i], depth + 1));
                else data.TextTruncated = true;
            }
            value = string.Join(" ", parts);
        }
        if (value.Length > MaxText) { data.TextTruncated = true; value = value[..MaxText]; }
        return value;
    }

    internal static string Fingerprint(WinInfo win, UiNode node, Data data)
    {
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        void Add(string value)
        {
            var bytes = Encoding.UTF8.GetBytes(value);
            hash.AppendData(BitConverter.GetBytes(bytes.Length));
            hash.AppendData(bytes);
        }
        Add(win.Hwnd.ToInt64().ToString()); Add(win.Pid.ToString()); Add(node.Key); Add(data.Headers.Count.ToString());
        foreach (var header in data.Headers) Add(header);
        Add("rows");
        foreach (var row in data.Rows)
        {
            Add(row.Key); Add(row.Cells.Length.ToString());
            foreach (var cell in row.Cells) Add(cell);
        }
        return Convert.ToHexString(hash.GetHashAndReset());
    }
}
