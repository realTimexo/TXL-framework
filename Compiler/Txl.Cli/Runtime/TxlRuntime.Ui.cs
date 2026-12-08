#nullable enable
using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text.RegularExpressions;

namespace TxlRuntime;

/// <summary>`linear(90, #ff0000, #0000ff 60%)` and `radial(#ffffff, #000000)` colour values.</summary>
public sealed class TxlGradient
{
    public bool Radial { get; init; }
    /// <summary>CSS style angle: 0 = to top, 90 = to right, 180 = to bottom.</summary>
    public double Angle { get; init; } = 180;
    public List<(string Color, double Offset)> Stops { get; init; } = new();

    public static bool TryParse(string text, out TxlGradient gradient) => TryParse(text, out gradient, out _);

    public static bool TryParse(string text, out TxlGradient gradient, out string error)
    {
        gradient = null!; error = "";
        var m = Regex.Match(text.Trim(), @"^(linear|radial)\s*\((.*)\)$", RegexOptions.IgnoreCase | RegexOptions.Singleline);
        if (!m.Success) return false;
        var radial = m.Groups[1].Value.Equals("radial", StringComparison.OrdinalIgnoreCase);
        var parts = TxlArgs.Split(m.Groups[2].Value);
        var angle = 180.0;
        if (!radial && parts.Count > 0 && Regex.IsMatch(parts[0], @"^-?\d+(\.\d+)?(deg)?$", RegexOptions.IgnoreCase))
        {
            angle = double.Parse(parts[0].Replace("deg", "", StringComparison.OrdinalIgnoreCase), CultureInfo.InvariantCulture);
            parts.RemoveAt(0);
        }
        if (parts.Count < 2) { error = "A gradient needs at least two colours, for example linear(90, #ff0000, #0000ff)."; return Fail(out gradient); }
        var stops = new List<(string, double)>();
        for (var i = 0; i < parts.Count; i++)
        {
            var part = parts[i].Trim();
            var at = Regex.Match(part, @"^(.*?)\s+(\d+(?:\.\d+)?)%$");
            double offset = parts.Count == 1 ? 0 : (double)i / (parts.Count - 1);
            if (at.Success) { part = at.Groups[1].Value.Trim(); offset = Math.Clamp(double.Parse(at.Groups[2].Value, CultureInfo.InvariantCulture) / 100.0, 0, 1); }
            stops.Add((part, offset));
        }
        gradient = new TxlGradient { Radial = radial, Angle = angle, Stops = stops };
        return true;
    }

    private static bool Fail(out TxlGradient gradient) { gradient = null!; return false; }

    /// <summary>Start and end point (0..1 box) for a linear gradient angle.</summary>
    public (double X1, double Y1, double X2, double Y2) Points()
    {
        var rad = Angle * Math.PI / 180.0;
        var dx = Math.Sin(rad); var dy = -Math.Cos(rad);
        return (0.5 - dx / 2, 0.5 - dy / 2, 0.5 + dx / 2, 0.5 + dy / 2);
    }
}

/// <summary>Theme palettes: `@name` in a colour or style value is replaced by the active theme's value.</summary>
public static class TxlTheme
{
    private static readonly Regex Reference = new(@"@([A-Za-z_][\w-]*)", RegexOptions.CultureInvariant);

    public static string Resolve(string value, IReadOnlyDictionary<string, string>? palette)
    {
        if (palette is null || value.IndexOf('@') < 0) return value;
        return Reference.Replace(value, m => palette.TryGetValue(m.Groups[1].Value, out var found) ? found : m.Value);
    }

    public static IEnumerable<string> References(string value) => Reference.Matches(value).Select(m => m.Groups[1].Value);
}
