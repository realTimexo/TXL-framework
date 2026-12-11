#nullable enable
using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Text.Json;

namespace TxlRuntime;

// Maps, tiles (stored in chunks) and import of Tiled JSON maps (.tmj).

public sealed class TxlTile
{
    public string Name = "";
    public uint Color = 0xFF808080;
    public bool Solid, Sway, Shadow, Slippery;
    public double Speed = 1, Fps = 4, Light, Damage;
    public string Kind = "";
    public int[] Frames = Array.Empty<int>();   // indices into the tileset image
    public string? Image;                       // tileset image path
    public int Columns;                         // columns of the tileset image (0 = derive from width)
    public int SourceSize;                      // tile size inside the image (0 = game tile size)
}

/// <summary>A tile layer split into chunks, so huge or sparse worlds only use memory where there are tiles.</summary>
public sealed class TxlLayer
{
    public const int Chunk = 16;
    public string Name = "";
    private readonly Dictionary<(int, int), int[]> chunks = new();
    public int ChunkCount => chunks.Count;

    private static int Div(int v) => v >= 0 ? v / Chunk : (v - Chunk + 1) / Chunk;

    public int Get(int x, int y)
        => chunks.TryGetValue((Div(x), Div(y)), out var c) ? c[(y - Div(y) * Chunk) * Chunk + (x - Div(x) * Chunk)] : 0;

    public void Set(int x, int y, int tile)
    {
        var key = (Div(x), Div(y));
        if (!chunks.TryGetValue(key, out var c))
        {
            if (tile == 0) return;
            chunks[key] = c = new int[Chunk * Chunk];
        }
        c[(y - key.Item2 * Chunk) * Chunk + (x - key.Item1 * Chunk)] = tile;
    }
}

public sealed record TxlDoor(int X, int Y, string Map, int TargetX, int TargetY, string? Needs);

public sealed class TxlMap
{
    public string Name = "";
    public int Width, Height;
    public bool SideView, Dark;
    public double Gravity = 900;
    public string Weather = "none";
    public string? Music;
    public int RoomWidth, RoomHeight;
    public uint Background = 0xFF1B1B22;
    public readonly List<TxlLayer> Layers = new();
    public readonly List<TxlDoor> Doors = new();
    public readonly List<TxlThing> Objects = new(); // entities, chests and triggers placed by a Tiled object layer

    public TxlLayer Layer(string name)
    {
        var layer = Layers.FirstOrDefault(l => l.Name.Equals(name, StringComparison.OrdinalIgnoreCase));
        if (layer is null) Layers.Add(layer = new TxlLayer { Name = name });
        return layer;
    }
}

/// <summary>All tile types of a game. Id 0 means "no tile".</summary>
public sealed class TxlTileSet
{
    public readonly List<TxlTile> Tiles = new() { new TxlTile { Name = "none", Color = 0 } };
    private readonly Dictionary<string, int> names = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<char, int> chars = new();

    private static readonly (string Name, char Char, uint Color, bool Solid, string Kind, double Speed)[] BuiltIn =
    {
        ("grass", '.', 0xFF4C9A3F, false, "grass", 1), ("water", '~', 0xFF3274C9, true, "water", 0.5), ("sand", ',', 0xFFD8C27A, false, "sand", 0.8),
        ("path", ':', 0xFFB08D5B, false, "path", 1.1), ("tree", 'T', 0xFF24602A, true, "foliage", 1), ("bush", '*', 0xFF357A33, false, "foliage", 0.7),
        ("rock", 'o', 0xFF77777F, true, "rock", 1), ("wall", 'W', 0xFF8A6A55, true, "wall", 1), ("roof", 'R', 0xFFA8433A, true, "roof", 1),
        ("floor", '_', 0xFF9C7A54, false, "floor", 1), ("stone", '=', 0xFF5A5A66, false, "stone", 1), ("brick", '#', 0xFF4A4458, true, "wall", 1),
        ("doorway", 'D', 0xFF5B3A22, false, "door", 1), ("ice", 'i', 0xFFBFE6F5, false, "ice", 1.1), ("mud", 'm', 0xFF6B4E32, false, "mud", 0.55),
        ("lava", 'L', 0xFFE2571E, false, "lava", 0.6), ("flower", 'f', 0xFFE58AC0, false, "foliage", 1), ("torch", '!', 0xFFFFB347, true, "torch", 1)
    };

    public TxlTileSet()
    {
        foreach (var b in BuiltIn)
        {
            var tile = new TxlTile { Name = b.Name, Color = b.Color, Solid = b.Solid, Kind = b.Kind, Speed = b.Speed };
            tile.Sway = b.Kind == "foliage";
            tile.Shadow = b.Name is "tree" or "roof" or "wall" or "rock";
            tile.Slippery = b.Name == "ice";
            if (b.Name == "lava") { tile.Damage = 15; tile.Light = 2; }
            if (b.Name == "torch") tile.Light = 4;
            names[b.Name] = Tiles.Count; chars[b.Char] = Tiles.Count; Tiles.Add(tile);
        }
    }

    public void Define(TxlThing thing)
    {
        if (!names.TryGetValue(thing.Name, out var id)) { id = Tiles.Count; names[thing.Name] = id; Tiles.Add(new TxlTile { Name = thing.Name }); }
        var tile = Tiles[id];
        if (thing.Get("char") is { Length: > 0 } c) chars[c[0]] = id;
        if (thing.Get("color") is { } color) tile.Color = TxlColor.Parse(color, tile.Color);
        tile.Solid = thing.Flag("solid", tile.Solid); tile.Sway = thing.Flag("sway", tile.Sway);
        tile.Shadow = thing.Flag("shadow", tile.Shadow); tile.Slippery = thing.Flag("slippery", tile.Slippery);
        tile.Speed = thing.Number("speed", tile.Speed); tile.Fps = thing.Number("fps", tile.Fps);
        tile.Light = thing.Number("light", tile.Light); tile.Damage = thing.Number("damage", tile.Damage);
        tile.Kind = thing.Text("kind", tile.Kind);
        if (thing.Get("frames") is { } frames) tile.Frames = TxlGameText.Args(frames).Select(f => (int)TxlGameText.Number(f, 0)).ToArray();
        else if (thing.Get("index") is { } index) tile.Frames = new[] { (int)TxlGameText.Number(index, 0) };
    }

    public int Id(string name) => names.TryGetValue(name, out var id) ? id : throw new InvalidOperationException($"Unknown tile '{name}'. Define it with `tile = {name} (`.");
    public int FromChar(char c) => c == ' ' || c == '-' ? 0 : chars.TryGetValue(c, out var id) ? id : throw new InvalidOperationException($"No tile uses the character '{c}'. Add `char = {c}` to a tile block.");

    public int Add(TxlTile tile) { Tiles.Add(tile); return Tiles.Count - 1; }
}

public static class TxlMapBuilder
{
    public static TxlMap Build(TxlThing thing, TxlTileSet tiles, Func<string, byte[]?> read)
    {
        var map = new TxlMap
        {
            Name = thing.Name, SideView = thing.Text("view") == "side", Dark = thing.Flag("dark"), Gravity = thing.Number("gravity", 900),
            Weather = thing.Text("weather", "none"), Music = thing.Get("music"), Background = TxlColor.Parse(thing.Get("background"), 0xFF1B1B22)
        };
        if (TxlGameText.Pair(thing.Get("rooms"), out var rw, out var rh)) { map.RoomWidth = rw; map.RoomHeight = rh; }
        if (TxlGameText.Pair(thing.Get("size"), out var w, out var h)) { map.Width = w; map.Height = h; }
        if (thing.Get("tiled") is { } tiled) TxlTiled.Import(map, tiles, tiled, read);

        // `tileset = assets/world.png`: tiles with an index take their picture from this image.
        var image = thing.Get("tileset");
        foreach (var layer in thing.All("layer")) map.Layer(layer);

        int Resolve(string name)
        {
            var id = tiles.Id(name);
            var tile = tiles.Tiles[id];
            if (image is not null && tile.Image is null && tile.Frames.Length > 0) { tile.Image = image; tile.Columns = (int)thing.Number("columns", 0); }
            return id;
        }
        foreach (var fill in thing.All("fill"))
        {
            var words = TxlGameText.Words(fill);
            if (words.Length != 2) throw new InvalidOperationException($"map '{map.Name}': write `fill = ground grass`.");
            var layer = map.Layer(words[0]); var id = Resolve(words[1]);
            for (var y = 0; y < map.Height; y++) for (var x = 0; x < map.Width; x++) layer.Set(x, y, id);
        }
        foreach (var (name, rows) in thing.Rows)
        {
            var layer = map.Layer(name);
            for (var y = 0; y < rows.Count && y < map.Height; y++)
                for (var x = 0; x < rows[y].Length && x < map.Width; x++)
                {
                    var id = tiles.FromChar(rows[y][x]);
                    if (id != 0) layer.Set(x, y, Resolve(tiles.Tiles[id].Name));
                }
        }
        foreach (var line in thing.All("rect").Concat(thing.All("put")))
        {
            var words = TxlGameText.Words(line);
            int rectW = 1, rectH = 1;
            if (words.Length < 3 || !TxlGameText.Pair(words[2], out var rx, out var ry) || (words.Length > 3 && !TxlGameText.Pair(words[3], out rectW, out rectH)))
                throw new InvalidOperationException($"map '{map.Name}': write `rect = objects tree 3,3 4x2` or `put = objects rock 5,5`.");
            var layer = map.Layer(words[0]); var id = words[1] == "none" ? 0 : Resolve(words[1]);
            for (var y = ry; y < ry + rectH; y++) for (var x = rx; x < rx + rectW; x++) layer.Set(x, y, id);
        }
        foreach (var door in thing.All("door"))
        {
            var parts = door.Split("->", StringSplitOptions.TrimEntries);
            if (parts.Length != 2 || !TxlGameText.Pair(parts[0], out var dx, out var dy)) continue;
            var words = TxlGameText.Words(parts[1]);
            string? needs = null;
            if (words.Length >= 4 && words[^2] == "needs") { needs = words[^1]; words = words[..^2]; }
            if (TxlGameText.Place(string.Join(" ", words), out var target, out var tx, out var ty)) map.Doors.Add(new TxlDoor(dx, dy, target, tx, ty, needs));
        }
        if (map.Width <= 0 || map.Height <= 0) throw new InvalidOperationException($"map '{map.Name}' has no size.");
        return map;
    }
}

/// <summary>Imports orthogonal Tiled maps saved as JSON: tile layers (finite or infinite), embedded or .tsj tilesets, tile animations and objects.</summary>
public static class TxlTiled
{
    private const uint FlipMask = 0x1FFFFFFF;

    public static void Import(TxlMap map, TxlTileSet tiles, string path, Func<string, byte[]?> read)
    {
        JsonDocument Load(string p) => JsonDocument.Parse(read(p) ?? throw new FileNotFoundException($"Map file '{p}' was not found."));
        using var doc = Load(path);
        var root = doc.RootElement;
        var folder = (Path.GetDirectoryName(path) ?? "").Replace('\\', '/');
        string Join(string baseFolder, string file)
        {
            var parts = new List<string>();
            foreach (var part in (baseFolder + "/" + file).Replace('\\', '/').Split('/'))
                if (part == "..") { if (parts.Count > 0) parts.RemoveAt(parts.Count - 1); }
                else if (part is not ("" or ".")) parts.Add(part);
            return string.Join("/", parts);
        }
        map.Width = root.GetProperty("width").GetInt32(); map.Height = root.GetProperty("height").GetInt32();
        var ids = new Dictionary<uint, int>(); // Tiled global id -> TXL tile id

        foreach (var entry in root.GetProperty("tilesets").EnumerateArray())
        {
            var first = entry.GetProperty("firstgid").GetUInt32();
            var set = entry; var setFolder = folder; JsonDocument? external = null;
            if (entry.TryGetProperty("source", out var source))
            {
                var file = Join(folder, source.GetString()!);
                if (!file.EndsWith(".tsj", StringComparison.OrdinalIgnoreCase) && !file.EndsWith(".json", StringComparison.OrdinalIgnoreCase))
                    throw new InvalidOperationException($"Tileset '{file}' must be saved as JSON (.tsj) or embedded in the map.");
                external = Load(file); set = external.RootElement; setFolder = (Path.GetDirectoryName(file) ?? "").Replace('\\', '/');
            }
            if (!set.TryGetProperty("image", out var image)) throw new InvalidOperationException("Tiled tilesets must use one image (not an image collection).");
            var count = set.GetProperty("tilecount").GetInt32();
            var columns = set.GetProperty("columns").GetInt32();
            var size = set.GetProperty("tilewidth").GetInt32();
            var extra = new Dictionary<int, JsonElement>();
            if (set.TryGetProperty("tiles", out var list)) foreach (var t in list.EnumerateArray()) extra[t.GetProperty("id").GetInt32()] = t;
            for (var i = 0; i < count; i++)
            {
                var tile = new TxlTile { Name = $"tiled{first + i}", Image = Join(setFolder, image.GetString()!), Columns = columns, SourceSize = size, Frames = new[] { i } };
                if (extra.TryGetValue(i, out var info))
                {
                    if (info.TryGetProperty("animation", out var animation) && animation.GetArrayLength() > 0)
                    {
                        tile.Frames = animation.EnumerateArray().Select(f => f.GetProperty("tileid").GetInt32()).ToArray();
                        tile.Fps = 1000.0 / Math.Max(1, animation[0].GetProperty("duration").GetInt32());
                    }
                    tile.Solid = Property(info, "solid") == "True";
                    tile.Slippery = Property(info, "slippery") == "True";
                    tile.Sway = Property(info, "sway") == "True";
                    tile.Kind = Property(info, "kind") ?? "";
                    tile.Speed = TxlGameText.Number(Property(info, "speed"), 1);
                    tile.Light = TxlGameText.Number(Property(info, "light"), 0);
                    tile.Damage = TxlGameText.Number(Property(info, "damage"), 0);
                }
                ids[first + (uint)i] = tiles.Add(tile);
            }
            external?.Dispose();
        }

        void Layers(JsonElement layers)
        {
            foreach (var layer in layers.EnumerateArray())
            {
                var type = layer.GetProperty("type").GetString();
                var name = layer.TryGetProperty("name", out var n) ? n.GetString() ?? "layer" : "layer";
                if (type == "group") { Layers(layer.GetProperty("layers")); continue; }
                if (type == "tilelayer")
                {
                    var target = map.Layer(name);
                    void Fill(JsonElement holder, int ox, int oy, int width)
                    {
                        var data = Decode(layer, holder.GetProperty("data"));
                        for (var i = 0; i < data.Length; i++)
                            if (ids.TryGetValue(data[i] & FlipMask, out var id)) target.Set(ox + i % width, oy + i / width, id);
                    }
                    if (layer.TryGetProperty("chunks", out var chunks))
                        foreach (var chunk in chunks.EnumerateArray()) Fill(chunk, chunk.GetProperty("x").GetInt32(), chunk.GetProperty("y").GetInt32(), chunk.GetProperty("width").GetInt32());
                    else Fill(layer, 0, 0, layer.GetProperty("width").GetInt32());
                }
                else if (type == "objectgroup")
                {
                    var tileWidth = root.GetProperty("tilewidth").GetInt32(); var tileHeight = root.GetProperty("tileheight").GetInt32();
                    foreach (var o in layer.GetProperty("objects").EnumerateArray())
                    {
                        var kind = (o.TryGetProperty("type", out var t) && t.GetString() is { Length: > 0 } ts ? ts : o.TryGetProperty("class", out var c) ? c.GetString() ?? "" : "").ToLowerInvariant();
                        var x = (int)(o.GetProperty("x").GetDouble() / tileWidth); var y = (int)(o.GetProperty("y").GetDouble() / tileHeight);
                        if (kind == "door" && TxlGameText.Place(Property(o, "to"), out var to, out var tx, out var ty)) map.Doors.Add(new TxlDoor(x, y, to, tx, ty, Property(o, "needs")));
                        else if (kind is "entity" or "chest" or "trigger")
                        {
                            var thing = new TxlThing { Kind = kind, Name = o.GetProperty("name").GetString() ?? "" };
                            thing.Props.Add(new[] { "at", $"{map.Name} {x},{y}" });
                            map.Objects.Add(thing);
                        }
                    }
                }
            }
        }
        Layers(root.GetProperty("layers"));
    }

    private static string? Property(JsonElement element, string name)
    {
        if (element.TryGetProperty("properties", out var list))
            foreach (var p in list.EnumerateArray())
                if (string.Equals(p.GetProperty("name").GetString(), name, StringComparison.OrdinalIgnoreCase)) return p.GetProperty("value").ToString();
        return null;
    }

    private static uint[] Decode(JsonElement layer, JsonElement data)
    {
        if (data.ValueKind == JsonValueKind.Array) return data.EnumerateArray().Select(v => v.GetUInt32()).ToArray();
        var bytes = Convert.FromBase64String(data.GetString()!);
        var compression = layer.TryGetProperty("compression", out var c) ? c.GetString() : "";
        if (!string.IsNullOrEmpty(compression))
        {
            using var input = new MemoryStream(bytes);
            using Stream unzip = compression switch
            {
                "gzip" => new GZipStream(input, CompressionMode.Decompress),
                "zlib" => new ZLibStream(input, CompressionMode.Decompress),
                _ => throw new InvalidOperationException($"Tiled compression '{compression}' is not supported; use CSV, gzip or zlib.")
            };
            using var output = new MemoryStream(); unzip.CopyTo(output); bytes = output.ToArray();
        }
        var result = new uint[bytes.Length / 4];
        Buffer.BlockCopy(bytes, 0, result, 0, result.Length * 4);
        return result;
    }
}
