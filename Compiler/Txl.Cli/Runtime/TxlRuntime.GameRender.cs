#nullable enable
using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;

namespace TxlRuntime;

// Software renderer: draws the game into a BGRA pixel buffer that the host shows (and scales) in its window.

public static class TxlColor
{
    public static uint Parse(string? text, uint fallback)
    {
        text = text?.Trim().TrimStart('#');
        if (text is null || !uint.TryParse(text, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out var v)) return fallback;
        if (text.Length == 3) return 0xFF000000 | ((v >> 8 & 0xF) * 17 << 16) | ((v >> 4 & 0xF) * 17 << 8) | ((v & 0xF) * 17);
        return text.Length == 6 ? 0xFF000000 | v : text.Length == 8 ? v : fallback;
    }

    public static uint Shade(uint color, double factor)
    {
        uint C(int shift) => (uint)Math.Clamp((color >> shift & 255) * factor, 0, 255) << shift;
        return (color & 0xFF000000) | C(16) | C(8) | C(0);
    }

    public static uint Alpha(uint color, double alpha) => (color & 0x00FFFFFF) | (uint)(Math.Clamp(alpha, 0, 1) * 255) << 24;
}

public sealed class TxlSprite
{
    public readonly int Width, Height;
    public readonly uint[] Pixels; // BGRA as 0xAARRGGBB, not premultiplied
    public TxlSprite(int width, int height, uint[] pixels) { Width = width; Height = height; Pixels = pixels; }
}

public sealed class TxlSurface
{
    public readonly int Width, Height;
    public readonly uint[] Pixels;
    public TxlSurface(int width, int height) { Width = width; Height = height; Pixels = new uint[width * height]; }

    private static uint Blend(uint under, uint over)
    {
        var a = over >> 24;
        if (a == 255) return over;
        if (a == 0) return under;
        var rb = ((over & 0xFF00FF) * a + (under & 0xFF00FF) * (255 - a)) >> 8 & 0xFF00FF;
        var g = ((over & 0x00FF00) * a + (under & 0x00FF00) * (255 - a)) >> 8 & 0x00FF00;
        return 0xFF000000 | rb | g;
    }

    public void Clear(uint color) => Array.Fill(Pixels, color);

    public void Set(int x, int y, uint color)
    {
        if ((uint)x < (uint)Width && (uint)y < (uint)Height) Pixels[y * Width + x] = Blend(Pixels[y * Width + x], color);
    }

    public void Rect(int x, int y, int w, int h, uint color)
    {
        int x0 = Math.Max(0, x), y0 = Math.Max(0, y), x1 = Math.Min(Width, x + w), y1 = Math.Min(Height, y + h);
        for (var py = y0; py < y1; py++)
        {
            var row = py * Width;
            if (color >> 24 == 255) { if (x1 > x0) Array.Fill(Pixels, color, row + x0, x1 - x0); }
            else for (var px = x0; px < x1; px++) Pixels[row + px] = Blend(Pixels[row + px], color);
        }
    }

    public void Ellipse(int cx, int cy, int rx, int ry, uint color)
    {
        for (var y = -ry; y <= ry; y++)
        {
            var span = (int)(rx * Math.Sqrt(Math.Max(0, 1 - (double)y * y / Math.Max(1, ry * ry))));
            Rect(cx - span, cy + y, span * 2 + 1, 1, color);
        }
    }

    /// <summary>Draws part of a sprite scaled to the destination size (nearest neighbour).</summary>
    public void Draw(TxlSprite sprite, int sx, int sy, int sw, int sh, int dx, int dy, int dw, int dh, bool flash = false)
    {
        if (sw <= 0 || sh <= 0 || dw <= 0 || dh <= 0) return;
        for (var y = Math.Max(0, -dy); y < dh && dy + y < Height; y++)
        {
            var v = sy + y * sh / dh; if ((uint)v >= (uint)sprite.Height) continue;
            for (var x = Math.Max(0, -dx); x < dw && dx + x < Width; x++)
            {
                var u = sx + x * sw / dw; if ((uint)u >= (uint)sprite.Width) continue;
                var c = sprite.Pixels[v * sprite.Width + u];
                if (c >> 24 == 0) continue;
                if (flash) c = (c & 0xFF000000) | 0xFFFFFF;
                var i = (dy + y) * Width + dx + x;
                Pixels[i] = Blend(Pixels[i], c);
            }
        }
    }

    public int Text(string text, int x, int y, uint color, int scale = 1)
    {
        var cx = x;
        foreach (var ch in text)
        {
            var glyph = TxlFont.Glyph(ch);
            for (var col = 0; col < 5; col++)
                for (var row = 0; row < 7; row++)
                    if ((glyph[col] >> row & 1) != 0)
                    {
                        Rect(cx + col * scale + 1, y + row * scale + 1, scale, scale, 0xC0000000);
                        Rect(cx + col * scale, y + row * scale, scale, scale, color);
                    }
            cx += 6 * scale;
        }
        return cx - x;
    }

    public static int TextWidth(string text, int scale = 1) => text.Length * 6 * scale;
}

/// <summary>A small built-in 5x7 font, so games need no font files.</summary>
public static class TxlFont
{
    // 5 column bytes per character, ASCII 32..126.
    private static readonly byte[] Data = Convert.FromHexString(
        "000000000000005F00000007000700147F147F14242A7F2A12231308646236495522500005030000001C2241000041221C00082A1C2A0808083E08080050300000080808080800606000002010080402" +
        "3E5149453E00427F400042615149462141454B311814127F1027454545393C4A49493001710905033649494936064949291E003636000000563600000814224100141414141441221408000201510906" +
        "324979413E7E1111117E7F494949363E414141227F4141221C7F494949417F090909013E4149497A7F0808087F00417F41002040413F017F081422417F404040407F020C027F7F0408107F3E4141413E" +
        "7F090909063E4151215E7F09192946464949493101017F01013F4040403F1F2040201F3F4038403F631408146307087008076151494543007F41410002040810200041417F0004020102044040404040" +
        "400001020420545454787F484444383844444420384444487F3854545418087E0901020C5252523E7F0804047800447D40002040443D007F1028440000417F40007C041804787C080404783844444438" +
        "7C14141408081414187C7C080404084854545420043F4440203C4040207C1C2040201C3C4030403C44281028440C5050503C4464544C44000836410000007F0000004136080008082A1C08");

    private static readonly Dictionary<char, byte[]> Extra = new()
    {
        ['ä'] = new byte[] { 0x20, 0x55, 0x54, 0x55, 0x78 }, ['ö'] = new byte[] { 0x38, 0x45, 0x44, 0x45, 0x38 }, ['ü'] = new byte[] { 0x3C, 0x41, 0x40, 0x21, 0x7C },
        ['Ä'] = new byte[] { 0x78, 0x15, 0x14, 0x15, 0x78 }, ['Ö'] = new byte[] { 0x38, 0x45, 0x44, 0x45, 0x38 }, ['Ü'] = new byte[] { 0x3C, 0x41, 0x40, 0x41, 0x3C },
        ['ß'] = new byte[] { 0x7E, 0x01, 0x49, 0x49, 0x36 }
    };

    public static int Length => Data.Length;

    public static ReadOnlySpan<byte> Glyph(char c)
    {
        if (Extra.TryGetValue(c, out var special)) return special;
        var index = (c is >= ' ' and <= '~' ? c : '?') - 32;
        return Data.AsSpan(index * 5, 5);
    }
}

public sealed partial class TxlGame
{
    private readonly Dictionary<string, TxlSprite?> images = new(StringComparer.OrdinalIgnoreCase);
    private double[] light = Array.Empty<double>();

    private TxlSprite? Image(string? path)
    {
        if (string.IsNullOrWhiteSpace(path)) return null;
        if (!images.TryGetValue(path, out var sprite)) images[path] = sprite = host.LoadImage(path);
        return sprite;
    }

    public void Render(TxlSurface s)
    {
        s.Clear(Map.Background);
        var jitter = shake > 0 ? (int)(Math.Sin(Clock * 90) * shake * 14) : 0;
        int cx = (int)Math.Floor(CameraX) + jitter, cy = (int)Math.Floor(CameraY);

        // Only the visible tiles are touched, whatever the size of the world.
        int x0 = (int)Math.Floor((double)cx / TileSize), y0 = (int)Math.Floor((double)cy / TileSize);
        int x1 = (cx + s.Width) / TileSize + 1, y1 = (cy + s.Height) / TileSize + 1;
        var over = new List<TxlLayer>();
        foreach (var layer in Map.Layers)
        {
            if (layer.Name.Equals("collision", StringComparison.OrdinalIgnoreCase)) continue;
            if (layer.Name.Equals("decorations", StringComparison.OrdinalIgnoreCase) || layer.Name.Equals("above", StringComparison.OrdinalIgnoreCase)) { over.Add(layer); continue; }
            DrawLayer(s, layer, cx, cy, x0, y0, x1, y1);
        }

        foreach (var f in Fixtures()) DrawFixture(s, f, cx, cy);
        foreach (var e in Entities.OrderBy(e => e.Y)) DrawEntity(s, e, cx, cy);
        foreach (var layer in over) DrawLayer(s, layer, cx, cy, x0, y0, x1, y1);
        foreach (var p in Particles)
            s.Rect((int)p.X - cx - p.Size / 2, (int)p.Y - cy - p.Size / 2, p.Size, p.Size, TxlColor.Alpha(p.Color, (p.Color >> 24) / 255.0 * Math.Min(1, p.Life / p.MaxLife * 2)));

        DrawLight(s, cx, cy, x0, y0, x1, y1);
        DrawWeather(s, cx, cy);
        foreach (var f in Floats) s.Text(f.Text, (int)f.X - cx - TxlSurface.TextWidth(f.Text) / 2, (int)f.Y - cy, f.Color);
        DrawHud(s);
        DrawScreen(s);
        if (fade > 0) s.Rect(0, 0, s.Width, s.Height, TxlColor.Alpha(0, fade));
    }

    private void DrawLayer(TxlSurface s, TxlLayer layer, int cx, int cy, int x0, int y0, int x1, int y1)
    {
        for (var y = Math.Max(0, y0); y <= Math.Min(Map.Height - 1, y1); y++)
            for (var x = Math.Max(0, x0); x <= Math.Min(Map.Width - 1, x1); x++)
            {
                var id = layer.Get(x, y);
                if (id != 0) DrawTile(s, Tiles.Tiles[id], x * TileSize - cx, y * TileSize - cy, x, y);
            }
    }

    private void DrawTile(TxlSurface s, TxlTile t, int x, int y, int tx, int ty)
    {
        var size = TileSize;
        var sway = t.Sway ? (int)Math.Round(Math.Sin(Clock * 2 + tx * 0.7 + ty * 0.4) * 1.4) : 0;
        if (Image(t.Image) is { } image && t.Frames.Length > 0)
        {
            var source = t.SourceSize > 0 ? t.SourceSize : size;
            var columns = t.Columns > 0 ? t.Columns : Math.Max(1, image.Width / source);
            var frame = t.Frames[(int)(Clock * t.Fps) % t.Frames.Length];
            s.Draw(image, frame % columns * source, frame / columns * source, source, source, x + sway, y, size, size);
            return;
        }
        // Built-in pixel art, used when there is no tileset image.
        var hash = unchecked((uint)(tx * 73856093 ^ ty * 19349663));
        var u = size / 16.0;
        int P(double v) => (int)Math.Round(v * u);
        void Box(double bx, double by, double bw, double bh, uint c) => s.Rect(x + P(bx), y + P(by), Math.Max(1, P(bw)), Math.Max(1, P(bh)), c);
        var c1 = t.Color;
        switch (t.Name)
        {
            case "water":
                s.Rect(x, y, size, size, c1);
                for (var i = 0; i < 3; i++) Box((Clock * 5 + i * 6 + (hash >> i & 7)) % 12, 2 + i * 5, 4, 1, TxlColor.Shade(c1, 1.35));
                break;
            case "lava":
                s.Rect(x, y, size, size, TxlColor.Shade(c1, 0.9 + 0.15 * Math.Sin(Clock * 3 + tx + ty)));
                Box(3 + hash % 8, 3 + (hash >> 4) % 8, 3, 3, 0xFFFFC040);
                break;
            case "tree":
                s.Ellipse(x + P(8), y + P(13), P(6), P(2), 0x50000000);
                Box(7, 9, 3, 6, 0xFF6B4423);
                s.Ellipse(x + P(8) + sway, y + P(6), P(7), P(6), c1);
                s.Ellipse(x + P(6) + sway, y + P(4), P(3), P(2), TxlColor.Shade(c1, 1.4));
                break;
            case "bush":
                s.Ellipse(x + P(5) + sway, y + P(10), P(4), P(4), c1);
                s.Ellipse(x + P(11) + sway, y + P(11), P(4), P(3), TxlColor.Shade(c1, 1.2));
                break;
            case "flower":
                Box(4 + sway / 2.0, 8, 1, 5, 0xFF2F7A2F); Box(3 + sway / 2.0, 6, 3, 3, c1);
                Box(11 + sway / 2.0, 5, 1, 5, 0xFF2F7A2F); Box(10 + sway / 2.0, 3, 3, 3, 0xFFF5E663);
                break;
            case "rock":
                s.Ellipse(x + P(8), y + P(10), P(6), P(5), c1); s.Ellipse(x + P(6), y + P(8), P(2), P(2), TxlColor.Shade(c1, 1.35));
                break;
            case "wall" or "brick":
                s.Rect(x, y, size, size, c1);
                for (var row = 0; row < 4; row++) { Box(0, row * 4 + 3, 16, 1, TxlColor.Shade(c1, 0.65)); Box(row % 2 == 0 ? 7 : 2, row * 4, 1, 3, TxlColor.Shade(c1, 0.65)); }
                break;
            case "roof":
                s.Rect(x, y, size, size, c1);
                for (var row = 0; row < 4; row++) Box(0, row * 4 + 3, 16, 1, TxlColor.Shade(c1, 0.7));
                break;
            case "doorway":
                s.Rect(x, y, size, size, TxlColor.Shade(c1, 0.6)); Box(2, 1, 12, 15, c1); Box(11, 8, 2, 2, 0xFFE8C15A);
                break;
            case "torch":
                Box(7, 8, 2, 8, 0xFF6B4423);
                s.Ellipse(x + P(8), y + P(6), P(2 + Math.Sin(Clock * 11 + tx) * 0.5), P(3), c1);
                break;
            case "floor":
                s.Rect(x, y, size, size, c1); Box(0, 7, 16, 1, TxlColor.Shade(c1, 0.8)); Box(0, 15, 16, 1, TxlColor.Shade(c1, 0.8)); Box(hash % 14, 0, 1, 7, TxlColor.Shade(c1, 0.8));
                break;
            default:
                s.Rect(x, y, size, size, c1);
                for (var i = 0; i < 4; i++) Box(hash >> i * 5 & 15, hash >> i * 5 + 3 & 15, 1, t.Kind == "grass" ? 2 : 1, TxlColor.Shade(c1, i % 2 == 0 ? 0.82 : 1.18));
                break;
        }
    }

    private void DrawFixture(TxlSurface s, TxlFixture f, int cx, int cy)
    {
        if (f.Kind == "trigger" && Flags.ContainsKey("removed:" + f.Key)) return;
        int x = f.X * TileSize - cx, y = f.Y * TileSize - cy, w = f.W * TileSize, h = f.H * TileSize;
        if (Image(f.Def.Get("sprite")) is { } image)
        {
            // Chest sheets hold closed and open pictures side by side.
            var frames = f.Kind == "chest" && image.Width >= image.Height * 2 ? 2 : 1;
            s.Draw(image, f.Open && frames == 2 ? image.Width / 2 : 0, 0, image.Width / frames, image.Height, x, y, w, h);
            return;
        }
        var u = TileSize / 16;
        if (f.Kind == "chest")
        {
            var color = TxlColor.Parse(f.Def.Get("color"), 0xFFA5682A);
            s.Rect(x + 2 * u, y + 5 * u, 12 * u, 9 * u, color);
            s.Rect(x + 2 * u, y + (f.Open ? 2 : 5) * u, 12 * u, 3 * u, TxlColor.Shade(color, f.Open ? 0.5 : 1.3));
            s.Rect(x + 7 * u, y + 8 * u, 2 * u, 3 * u, 0xFFF2D14E);
            return;
        }
        switch (f.Def.Text("look", "none"))
        {
            case "switch": s.Ellipse(x + w / 2, y + h / 2, 5 * u, 4 * u, Flags.ContainsKey("used:" + f.Key) ? 0xFF55CC66 : 0xFFCC5544); break;
            case "plate": s.Rect(x + 2 * u, y + 2 * u, w - 4 * u, h - 4 * u, Flags.ContainsKey("used:" + f.Key) ? 0xFF7FA0A8 : 0xFF9AA0A8); break;
            case "gate": for (var i = u; i < w; i += 4 * u) s.Rect(x + i, y, 2 * u, h, 0xFF8890A0); s.Rect(x, y + 3 * u, w, u, 0xFF606878); break;
            case "sign": s.Rect(x + 7 * u, y + 8 * u, 2 * u, 7 * u, 0xFF6B4423); s.Rect(x + 3 * u, y + 3 * u, 10 * u, 6 * u, 0xFFC49A5A); break;
        }
    }

    private void DrawEntity(TxlSurface s, TxlEntity e, int cx, int cy)
    {
        var size = TxlGameText.Pair(e.Def.Get("size"), out var w, out var h) ? (W: w, H: h) : (W: TileSize, H: TileSize);
        int x = (int)Math.Round(e.X) - cx - size.W / 2, y = (int)Math.Round(e.Y) - cy + e.H / 2 - size.H;
        if (x > s.Width || y > s.Height || x + size.W < 0 || y + size.H < 0) return;
        var flash = e.HurtTimer > 0 && (int)(Clock * 20) % 2 == 0;
        s.Ellipse(x + size.W / 2, y + size.H - 2, size.W / 3, Math.Max(2, size.H / 10), 0x60000000); // shadow

        // animation = name first-last fps   (columns of the sheet; rows are directions: down, left, right, up, ...)
        int first = 0, last = 0; double fps = 8;
        foreach (var line in e.Def.All("animation"))
        {
            var words = TxlGameText.Words(line);
            var matches = words.Length > 0 && (words[0] == e.Animation || (e.Animation == "run" && words[0] == "walk" && !e.Def.All("animation").Any(a => a.StartsWith("run ", StringComparison.Ordinal))) || words[0] == "idle");
            if (!matches) continue;
            if (words.Length > 1)
            {
                var range = words[1].Split('-');
                first = (int)TxlGameText.Number(range[0], 0); last = range.Length > 1 ? (int)TxlGameText.Number(range[1], first) : first;
            }
            fps = words.Length > 2 ? TxlGameText.Number(words[2], 8) : 8;
            if (words[0] != "idle") break;
        }
        var frame = first + (last > first ? (int)(e.AnimTime * fps * (e.Running ? 1.4 : 1)) % (last - first + 1) : 0);

        if (Image(e.Def.Get("sprite")) is { } image)
        {
            var columns = Math.Max(1, image.Width / size.W);
            var rows = Math.Max(1, image.Height / size.H);
            var facing = e.Facing < rows ? e.Facing : e.Facing >= 4 ? (e.Facing is 4 or 6 ? 1 : 2) : 0;
            var row = rows >= 4 ? facing : frame / columns;
            s.Draw(image, frame % columns * size.W, (rows >= 4 ? facing : Math.Min(row, rows - 1)) * size.H, size.W, size.H, x, y, size.W, size.H, flash);
        }
        else DrawFigure(s, e, x, y, size.W, size.H, flash);

        if (e.Hostile && e.Health < e.MaxHealth)
        {
            s.Rect(x + 4, y - 4, size.W - 8, 3, 0xFF301010);
            s.Rect(x + 4, y - 4, (int)((size.W - 8) * e.Health / e.MaxHealth), 3, 0xFFE04444);
        }
        if (e != Player && !e.Hostile && e.Def.Get("talk") is not null && Math.Abs(e.X - Player.X) + Math.Abs(e.Y - Player.Y) < TileSize * 2)
            s.Text("E", x + size.W / 2 - 3, y - 10, 0xFFFFFFFF);
        if (e == Player && e.AttackTimer > 0)
        {
            var (dx, dy) = Direction(e.Facing);
            for (var i = 6; i < TileSize; i += 2)
                s.Rect((int)(e.X - cx + dx * i) - 1, (int)(e.Y - cy + dy * i) - 1, 3, 3, 0xFFE8E8F0);
        }
    }

    private void DrawFigure(TxlSurface s, TxlEntity e, int x, int y, int w, int h, bool flash)
    {
        var look = e.Def.Text("look", e == Player ? "player" : e.Hostile ? "enemy" : "npc");
        var body = TxlColor.Parse(e.Def.Get("color"), look == "enemy" ? 0xFF55B85A : look == "player" ? 0xFF2F6FD0 : 0xFFB0559E);
        if (flash) body = 0xFFFFFFFF;
        double u = w / 16.0, v = h / 16.0;
        void Box(double bx, double by, double bw, double bh, uint c) => s.Rect(x + (int)(bx * u), y + (int)(by * v), Math.Max(1, (int)(bw * u)), Math.Max(1, (int)(bh * v)), c);
        var step = e.Moving ? (int)(e.AnimTime * 8) % 2 : 0;
        if (e.Pushable) { Box(2, 2, 12, 13, body); Box(4, 4, 8, 9, TxlColor.Shade(body, 0.8)); return; }
        if (look == "enemy")
        {
            var squash = Math.Sin(e.AnimTime * 8) * (e.Moving ? 1 : 0.4);
            s.Ellipse(x + w / 2, y + (int)((11 - squash / 2) * v), (int)((6 + squash / 2) * u), (int)((5 - squash / 2) * v), body);
            if (e.Facing != 3) { Box(5, 8, 2, 3, 0xFF101018); Box(9, 8, 2, 3, 0xFF101018); }
            return;
        }
        Box(5, 13 - step, 2, 3, 0xFF30283A); Box(9, 13 - (e.Moving ? 1 - step : 0), 2, 3, 0xFF30283A);
        Box(4, 7, 8, 6, body);
        Box(4, 1, 8, 7, 0xFFF0C097);
        Box(4, 1, 8, 2, 0xFF6B3E1F);
        if (e.Facing == 3) Box(4, 1, 8, 6, 0xFF6B3E1F);
        else if (e.Facing is 1 or 4 or 6) { Box(5, 4, 1, 2, 0xFF101018); Box(10, 1, 2, 5, 0xFF6B3E1F); }
        else if (e.Facing is 2 or 5 or 7) { Box(10, 4, 1, 2, 0xFF101018); Box(4, 1, 2, 5, 0xFF6B3E1F); }
        else { Box(6, 4, 1, 2, 0xFF101018); Box(9, 4, 1, 2, 0xFF101018); }
    }

    /// <summary>0 = bright day, up to 0.75 = deep night.</summary>
    public double Darkness
    {
        get
        {
            if (Map.Dark) return 0.88;
            var noonDistance = Math.Abs(TimeOfDay - 13);
            if (noonDistance > 12) noonDistance = 24 - noonDistance;
            return Math.Clamp((noonDistance - 5) / 4, 0, 1) * 0.72;
        }
    }

    private void DrawLight(TxlSurface s, int cx, int cy, int x0, int y0, int x1, int y1)
    {
        var dark = Darkness;
        if (Weather is "rain" or "storm") dark = Math.Max(dark, 0.22);
        if (lightning > 0) dark = 0;
        var dusk = !Map.Dark && (Math.Abs(TimeOfDay - 19) < 1.5 || Math.Abs(TimeOfDay - 6.5) < 1);
        if (dusk) s.Rect(0, 0, s.Width, s.Height, 0x28FF7A30);
        if (dark <= 0.01) return;

        // A coarse light map (4x4 pixel cells) keeps this fast.
        const int cell = 4;
        int lw = s.Width / cell + 1, lh = s.Height / cell + 1;
        if (light.Length != lw * lh) light = new double[lw * lh];
        Array.Clear(light);
        void Add(double px, double py, double radius)
        {
            if (radius <= 0) return;
            for (var gy = Math.Max(0, (int)((py - radius) / cell)); gy < Math.Min(lh, (int)((py + radius) / cell) + 1); gy++)
                for (var gx = Math.Max(0, (int)((px - radius) / cell)); gx < Math.Min(lw, (int)((px + radius) / cell) + 1); gx++)
                {
                    var d = Math.Sqrt(Math.Pow(gx * cell - px, 2) + Math.Pow(gy * cell - py, 2)) / radius;
                    if (d < 1) light[gy * lw + gx] = Math.Max(light[gy * lw + gx], Math.Min(1, (1 - d) * 1.8));
                }
        }
        Add(Player.X - cx, Player.Y - cy, (Player.Def.Number("light", 2.5) + EquipmentBonus("light")) * TileSize);
        foreach (var e in Entities) if (e != Player) Add(e.X - cx, e.Y - cy, e.Def.Number("light", 0) * TileSize);
        foreach (var layer in Map.Layers)
            for (var y = y0 - 4; y <= y1 + 4; y++)
                for (var x = x0 - 4; x <= x1 + 4; x++)
                {
                    var id = layer.Get(x, y);
                    if (id != 0 && Tiles.Tiles[id].Light > 0)
                        Add((x + 0.5) * TileSize - cx, (y + 0.5) * TileSize - cy, Tiles.Tiles[id].Light * TileSize * (1 + 0.04 * Math.Sin(Clock * 9 + x)));
                }
        for (var y = 0; y < s.Height; y++)
            for (var x = 0; x < s.Width; x++)
            {
                var keep = 1 - dark * (1 - light[y / cell * lw + x / cell]);
                if (keep >= 0.999) continue;
                var c = s.Pixels[y * s.Width + x];
                var k = (uint)(keep * 256);
                var blue = (uint)((keep + (1 - keep) * 0.18) * 256); // nights are bluish
                s.Pixels[y * s.Width + x] = 0xFF000000 | ((c >> 16 & 255) * k >> 8) << 16 | ((c >> 8 & 255) * k >> 8) << 8 | Math.Min(255, (c & 255) * blue >> 8);
            }
    }

    private void DrawWeather(TxlSurface s, int cx, int cy)
    {
        if (Weather is "none" or "clear" || Map.Dark) return;
        if (Weather == "fog") { for (var i = 0; i < 6; i++) s.Ellipse((int)((i * 131 + Clock * 9) % (s.Width + 240)) - 120, i * 53 % s.Height, 130, 40, 0x30D8DEE8); s.Rect(0, 0, s.Width, s.Height, 0x28C8D0DC); return; }
        var count = Weather == "leaves" ? 25 : Weather == "storm" ? 220 : 140;
        for (var i = 0; i < count; i++)
        {
            var h = unchecked((uint)(i * 2654435761u));
            var speed = Weather switch { "snow" => 28.0, "leaves" => 34.0, _ => 340.0 };
            var y = (int)(((h >> 8) % 1000 + Clock * speed * (1 + i % 3 * 0.2) - cy) % s.Height); if (y < 0) y += s.Height;
            var x = (int)((h % 1000 + Math.Sin(Clock + i) * (Weather is "snow" or "leaves" ? 14 : 0) - Clock * (Weather == "storm" ? 90 : 0) - cx) % s.Width); if (x < 0) x += s.Width;
            if (Weather == "snow") s.Rect(x, y, 2, 2, 0xD0FFFFFF);
            else if (Weather == "leaves") s.Rect(x, y, 3, 2, i % 2 == 0 ? 0xFFD08A30 : 0xFF86A838);
            else { s.Rect(x, y, 1, 4, 0x90A8C8FF); s.Rect(x - 1, y + 4, 1, 3, 0x60A8C8FF); }
        }
        if (lightning > 0) s.Rect(0, 0, s.Width, s.Height, 0x70FFFFFF);
    }

    private void DrawHud(TxlSurface s)
    {
        if (!settings.Flag("hud", true)) return;
        void Bar(int y, double value, double max, uint color)
        {
            s.Rect(8, y, 82, 7, 0xC0000000);
            s.Rect(9, y + 1, (int)(80 * Math.Clamp(value / Math.Max(1, max), 0, 1)), 5, color);
        }
        Bar(8, Player.Health, Player.MaxHealth, 0xFFE0434E);
        Bar(17, Player.Stamina, Player.MaxStamina, 0xFF52C26A);
        s.Text($"Lv {Level}", 95, 9, 0xFFFFFFFF);
        var quest = Quests.FirstOrDefault(q => q.Value.Status == "active");
        if (quest.Key is not null)
        {
            var line = QuestLine(quest.Key, quest.Value);
            s.Text(line, s.Width - TxlSurface.TextWidth(line) - 8, 8, 0xFFF5E39A);
        }
        if (messageTime > 0)
        {
            var width = TxlSurface.TextWidth(Message);
            s.Rect((s.Width - width) / 2 - 6, 30, width + 12, 15, 0xB0101018);
            s.Text(Message, (s.Width - width) / 2, 34, 0xFFFFFFFF);
        }
    }

    public static List<string> Wrap(string text, int columns)
    {
        var lines = new List<string>();
        foreach (var paragraph in text.Replace("\\n", "\n").Split('\n'))
        {
            var line = "";
            foreach (var word in paragraph.Split(' '))
            {
                if (line.Length > 0 && line.Length + word.Length + 1 > columns) { lines.Add(line); line = ""; }
                line += (line.Length > 0 ? " " : "") + word;
                while (line.Length > columns) { lines.Add(line[..columns]); line = line[columns..]; }
            }
            lines.Add(line);
        }
        return lines;
    }

    private void DrawScreen(TxlSurface s)
    {
        var screen = Screen;
        if (screen is null) return;
        var width = screen.Dialogue ? s.Width - 24 : Math.Min(300, s.Width - 24);
        var text = screen.Text.Length > 0 ? Wrap(screen.Text, (width - 20) / 6) : new List<string>();
        var visible = Math.Min(screen.Options.Count, Math.Max(3, (s.Height - 80) / 12 - text.Count));
        var height = 14 + (screen.Title.Length > 0 ? 14 : 0) + text.Count * 10 + visible * 12;
        int x = (s.Width - width) / 2, y = screen.Dialogue ? s.Height - height - 8 : (s.Height - height) / 2;
        if (!screen.Dialogue) s.Rect(0, 0, s.Width, s.Height, 0x80000000);
        s.Rect(x - 2, y - 2, width + 4, height + 4, 0xFFD8C080);
        s.Rect(x, y, width, height, 0xF0181826);
        var line = y + 7;
        if (screen.Title.Length > 0) { s.Text(screen.Title, x + 10, line, 0xFFF5D76E); line += 14; }
        foreach (var part in text) { s.Text(part, x + 10, line, 0xFFFFFFFF); line += 10; }
        var from = Math.Clamp(screen.Selected - visible + 1, 0, Math.Max(0, screen.Options.Count - visible));
        MenuHits.Clear();
        for (var i = from; i < from + visible; i++)
        {
            var selected = i == screen.Selected;
            MenuHits.Add((x, line, width, 12, i));
            s.Text((selected ? "> " : "  ") + screen.Options[i].Label, x + 10, line + 2, selected ? 0xFF8FE3FF : 0xFFC8C8D8);
            line += 12;
        }
        if (screen.Dialogue && screen.Options.Count == 0) s.Text("[E] / click", x + width - 60, y + height - 11, 0xFF9090A0);
        else if (screen.Options.Count > 0 && !screen.Dialogue) s.Text("Up/Down + Enter, or click", x + 10, y + height + 6, 0xFF9090A0);
    }

    /// <summary>Menu rows drawn last frame (game pixels), so the mouse can hover and click them.</summary>
    public readonly List<(int X, int Y, int W, int H, int Index)> MenuHits = new();

    /// <summary>Mouse/touch in game pixels. Returns true when a menu or dialogue used it.</summary>
    public bool Pointer(double gx, double gy, bool click)
    {
        var screen = Screen;
        if (screen is null) { MenuHits.Clear(); return false; }
        foreach (var hit in MenuHits)
        {
            if (gx < hit.X || gx >= hit.X + hit.W || gy < hit.Y || gy >= hit.Y + hit.H) continue;
            screen.Selected = hit.Index;
            if (click && hit.Index < screen.Options.Count) screen.Options[hit.Index].Choose();
            return true;
        }
        if (click && screen.Options.Count == 0) { if (screen.Next is not null) screen.Next(); else Screen = null; return true; }
        return click;
    }
}
