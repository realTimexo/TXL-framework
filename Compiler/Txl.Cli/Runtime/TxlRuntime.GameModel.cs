#nullable enable
using System;
using System.Collections.Generic;
using System.Text.Json;

namespace TxlRuntime;

// Data model of a TXL game. The compiler fills it from `game = ... (` blocks and the generated app loads it as JSON.

/// <summary>One script line, e.g. `give = key, 1`, or an `if = condition (` block.</summary>
public sealed class TxlCommand
{
    public string Op { get; set; } = "";
    public string Args { get; set; } = "";
    public int Line { get; set; }
    public List<TxlCommand>? Body { get; set; }
    public List<TxlCommand>? Else { get; set; }
}

/// <summary>A named block: its `key = value` lines (a key may repeat) and its script blocks.</summary>
public sealed class TxlThing
{
    public string Kind { get; set; } = "";
    public string Name { get; set; } = "";
    public string File { get; set; } = "";
    public int Line { get; set; }
    public List<string[]> Props { get; set; } = new();
    public Dictionary<string, List<TxlCommand>> Scripts { get; set; } = new(StringComparer.OrdinalIgnoreCase);
    public Dictionary<string, List<string>> Rows { get; set; } = new(StringComparer.OrdinalIgnoreCase);

    public string? Get(string key)
    {
        for (var i = Props.Count - 1; i >= 0; i--)
            if (Props[i][0].Equals(key, StringComparison.OrdinalIgnoreCase)) return Props[i][1];
        return null;
    }
    public string Text(string key, string fallback = "") => Get(key) ?? fallback;
    public IEnumerable<string> All(string key)
    {
        foreach (var p in Props) if (p[0].Equals(key, StringComparison.OrdinalIgnoreCase)) yield return p[1];
    }
    public double Number(string key, double fallback) => TxlGameText.Number(Get(key), fallback);
    public bool Flag(string key, bool fallback = false) => Get(key) is { } v ? v.Equals("true", StringComparison.OrdinalIgnoreCase) || v == "yes" || v == "on" : fallback;
    public List<TxlCommand>? Script(string name) => Scripts.TryGetValue(name, out var s) ? s : null;
}

public sealed class TxlGameDefinition
{
    public List<TxlThing> Things { get; set; } = new();
    public string ToJson() => JsonSerializer.Serialize(this, new JsonSerializerOptions { MaxDepth = 128 });
    public static TxlGameDefinition FromJson(string json) => JsonSerializer.Deserialize<TxlGameDefinition>(json, new JsonSerializerOptions { MaxDepth = 128 }) ?? new();

    public TxlThing? Find(string kind, string name)
    {
        foreach (var t in Things)
            if (t.Kind == kind && t.Name.Equals(name, StringComparison.OrdinalIgnoreCase)) return t;
        return null;
    }
    public IEnumerable<TxlThing> OfKind(string kind)
    {
        foreach (var t in Things) if (t.Kind == kind) yield return t;
    }
}

public static class TxlGameText
{
    public static double Number(string? text, double fallback)
        => double.TryParse(text?.Trim(), System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out var n) ? n : fallback;

    /// <summary>"10,5" or "10x5".</summary>
    public static bool Pair(string? text, out int x, out int y)
    {
        x = y = 0;
        var parts = (text ?? "").Split(new[] { ',', 'x', 'X' }, StringSplitOptions.TrimEntries);
        return parts.Length == 2 && int.TryParse(parts[0], out x) && int.TryParse(parts[1], out y);
    }

    public static string[] Words(string text) => text.Split(' ', StringSplitOptions.RemoveEmptyEntries);
    public static string[] Args(string text) => text.Split(',', StringSplitOptions.TrimEntries);

    /// <summary>"village 10,12" -> map and tile position.</summary>
    public static bool Place(string? text, out string map, out int x, out int y)
    {
        map = ""; x = y = 0;
        var words = Words(text ?? "");
        if (words.Length < 2) return false;
        map = words[0];
        return Pair(string.Concat(words[1..]), out x, out y);
    }
}
