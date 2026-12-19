namespace Argus.Core;

/// <summary>
/// How this agent session looks to the person: a name and a colour, used by the on-screen agent pointer, the target
/// reticle, the Argus panel in the browser and the agent's tab group. Several agents at once can be told apart.
/// The agent chooses it with the identity tool; until then the name is its client's and the colour comes from config.
/// </summary>
public sealed class Identity
{
    /// <summary>Named colours the agent may pick; each maps to the closest browser tab-group colour of the same name.</summary>
    public static readonly IReadOnlyDictionary<string, Color> Palette = new Dictionary<string, Color>(StringComparer.OrdinalIgnoreCase)
    {
        ["teal"] = Color.FromArgb(45, 212, 191),
        ["blue"] = Color.FromArgb(59, 130, 246),
        ["purple"] = Color.FromArgb(168, 85, 247),
        ["pink"] = Color.FromArgb(236, 72, 153),
        ["red"] = Color.FromArgb(239, 68, 68),
        ["orange"] = Color.FromArgb(249, 115, 22),
        ["yellow"] = Color.FromArgb(234, 179, 8),
        ["green"] = Color.FromArgb(34, 197, 94),
        ["grey"] = Color.FromArgb(148, 163, 184),
    };

    private readonly object _gate = new();
    private string _name;
    private Color _color;

    /// <summary>The agent (or config) set the name itself: the client's name no longer replaces it.</summary>
    public bool NameChosen { get; private set; }
    public event Action? Changed;

    public Identity(string? configName, string? configColor)
    {
        _name = string.IsNullOrWhiteSpace(configName) ? "Argus" : Clean(configName);
        NameChosen = !string.IsNullOrWhiteSpace(configName);
        _color = TryParse(configColor, out var c) ? c : Palette["teal"];
    }

    public string Name { get { lock (_gate) return _name; } }
    public Color Color { get { lock (_gate) return _color; } }
    public string Hex { get { var c = Color; return $"#{c.R:x2}{c.G:x2}{c.B:x2}"; } }

    /// <summary>The colour's name when it is one of the palette, else its hex value.</summary>
    public string ColorName
    {
        get
        {
            var c = Color;
            foreach (var (k, v) in Palette) if (v.ToArgb() == c.ToArgb()) return k;
            return Hex;
        }
    }

    public void Set(string? name, Color? color)
    {
        lock (_gate)
        {
            if (name != null) { _name = Clean(name); NameChosen = true; }
            if (color != null) _color = color.Value;
        }
        Changed?.Invoke();
    }

    /// <summary>Until the agent picks a name, it is called like its client ("Claude Code", "opencode").</summary>
    public void DefaultTo(string client)
    {
        string pretty = Pretty(client);
        lock (_gate)
        {
            if (NameChosen || _name == pretty || pretty.Length == 0) return;
            _name = pretty;
        }
        Changed?.Invoke();
    }

    public static string Pretty(string client) => client.ToLowerInvariant() switch
    {
        "claude-code" => "Claude Code",
        "claude-ai" or "claude" => "Claude",
        "unknown" or "" => "",
        _ => client.Length > 24 ? client[..24] : client,
    };

    public static bool TryParse(string? s, out Color color)
    {
        color = default;
        if (string.IsNullOrWhiteSpace(s)) return false;
        s = s.Trim();
        if (Palette.TryGetValue(s == "gray" ? "grey" : s, out color)) return true;
        if (s.StartsWith('#')) s = s[1..];
        if (s.Length == 3) s = string.Concat(s.Select(ch => $"{ch}{ch}"));
        if (s.Length == 6 && int.TryParse(s, System.Globalization.NumberStyles.HexNumber, null, out int v))
        {
            color = Color.FromArgb((v >> 16) & 255, (v >> 8) & 255, v & 255);
            return true;
        }
        return false;
    }

    private static string Clean(string s)
    {
        var t = new string(s.Where(ch => !char.IsControl(ch)).ToArray()).Trim();
        return t.Length == 0 ? "Argus" : t.Length > 24 ? t[..24] : t;
    }
}
