using System.Text.RegularExpressions;
using TxlRuntime;

namespace Txl;

public static class GameCatalog
{
    public static readonly TxlGameDefinition Definition = new();
    public static bool HasGame => Definition.Things.Any(t => t.Kind == "game");
    public static void Reset() => Definition.Things.Clear();
}

/// <summary>
/// Reads the game blocks (`game = name (`, `map = name (`, ...) and blanks them out, so the normal TXL parser sees the
/// rest of the file with unchanged line numbers.
/// </summary>
public static class GameParser
{
    private static readonly Regex Opening = new(@"^(game|world|map|tile|entity|player|npc|enemy|item|quest|dialogue|chest|trigger|menu|ability|effect|sound)\s*=\s*([A-Za-z_]\w*)\s*\($", RegexOptions.IgnoreCase);
    private static readonly Regex ScriptOpening = new(@"^(on[A-Za-z]+|interact|use)\s*\($", RegexOptions.IgnoreCase);

    /// <summary>Allowed properties per block kind; typos are reported instead of being ignored.</summary>
    public static readonly Dictionary<string, string> Properties = new(StringComparer.OrdinalIgnoreCase)
    {
        ["game"] = "title size tileSize start startMap player camera music saveSlots time dayLength xpPerLevel font controls hud volume musicVolume soundVolume",
        ["map"] = "size tileset columns layer tiled music weather dark view rooms background light door fill rect put at gravity name time",
        ["tile"] = "char index frames fps solid color kind speed sway light shadow damage slippery",
        ["entity"] = "sprite size speed run controller directions health stamina attack defense collision at animation ai patrol sight range xp drop talk light gravity jump color name invincible pushable respawn cooldown knockback attribute weapon look",
        ["item"] = "name description icon color slot attack defense speed health stack heal stamina light value",
        ["quest"] = "title description reward status objective give next",
        ["dialogue"] = "say choice goto",
        ["chest"] = "at loot needs sprite color keep",
        ["trigger"] = "at size once look solid needs color sprite",
        ["menu"] = "title text option background music",
        ["ability"] = "name level key stamina cooldown type power",
        ["effect"] = "color count speed life size gravity spread glow",
        ["sound"] = "file volume"
    };

    public static readonly HashSet<string> Commands = new(StringComparer.OrdinalIgnoreCase)
    {
        "say", "choice", "goto", "end", "give", "take", "equip", "quest", "complete", "xp", "heal", "damage", "set", "add", "teleport", "sound", "music",
        "effect", "weather", "time", "unlock", "open", "close", "spawn", "remove", "save", "load", "run", "message", "shake", "fade", "menu", "volume", "resume", "newGame", "quit"
    };

    public static string Extract(string text, string file, List<Diagnostic> diagnostics)
    {
        var lines = text.Replace("\r\n", "\n").Replace('\r', '\n').Split('\n');
        var depth = 0;
        for (var i = 0; i < lines.Length; i++)
        {
            var line = Clean(lines[i]);
            var open = depth == 0 ? Opening.Match(line) : Match.Empty;
            if (!open.Success)
            {
                if (line == ")") depth = Math.Max(0, depth - 1);
                else if (line.EndsWith('(') && !line.StartsWith(')')) depth++;
                continue;
            }
            var kind = open.Groups[1].Value.ToLowerInvariant();
            var thing = new TxlThing { Kind = kind, Name = open.Groups[2].Value, File = file, Line = i + 1 };
            if (kind == "world") thing.Kind = "game";
            if (kind is "npc" or "enemy" or "player")
            {
                thing.Kind = "entity";
                thing.Props.Add(new[] { "look", kind });
            }
            lines[i] = "";
            i = ReadThing(lines, i + 1, thing, thing, diagnostics);
            if (GameCatalog.Definition.Find(thing.Kind, thing.Name) is not null)
                diagnostics.Add(new(file, thing.Line, 1, Severity.Error, $"{thing.Kind} '{thing.Name}' is already defined."));
            else GameCatalog.Definition.Things.Add(thing);
        }
        return string.Join("\n", lines);
    }

    /// <summary>Removes a trailing comment. `#` followed by a hex colour stays.</summary>
    private static string Clean(string line)
    {
        line = line.Trim();
        if (line.StartsWith('#')) return "";
        var comment = Regex.Match(line, @"\s#(?!(?:[0-9A-Fa-f]{6}|[0-9A-Fa-f]{8}|[0-9A-Fa-f]{3})\s*$)");
        return comment.Success ? line[..comment.Index].TrimEnd() : line;
    }

    /// <summary>Reads the body of a block; returns the index of its closing line.</summary>
    private static int ReadThing(string[] lines, int i, TxlThing root, TxlThing thing, List<Diagnostic> diagnostics, string? node = null)
    {
        for (; i < lines.Length; i++)
        {
            var line = Clean(lines[i]);
            lines[i] = "";
            if (line.Length == 0) continue;
            if (line == ")") return i;
            void Error(string message) => diagnostics.Add(new(root.File, i + 1, 1, Severity.Error, message));

            // Tile rows: `layer = ground (` ... `)`
            var rows = Regex.Match(line, @"^layer\s*=\s*([A-Za-z_]\w*)\s*\($", RegexOptions.IgnoreCase);
            if (rows.Success && thing.Kind == "map")
            {
                var name = rows.Groups[1].Value;
                thing.Props.Add(new[] { "layer", name });
                var list = thing.Rows[name] = new List<string>();
                for (i++; i < lines.Length && lines[i].Trim() != ")"; i++) { list.Add(lines[i].Trim()); lines[i] = ""; }
                if (i >= lines.Length) Error($"Missing ')' after the rows of layer '{name}'.");
                else lines[i] = "";
                continue;
            }
            var script = ScriptOpening.Match(line);
            if (script.Success)
            {
                var body = new List<TxlCommand>();
                i = ReadScript(lines, i + 1, root, body, diagnostics, out _);
                thing.Scripts[(node is null ? "" : node + ".") + script.Groups[1].Value] = body;
                continue;
            }
            var child = Regex.Match(line, @"^node\s*=\s*([A-Za-z_]\w*)\s*\($", RegexOptions.IgnoreCase);
            if (child.Success && root.Kind == "dialogue")
            {
                var body = new List<TxlCommand>();
                i = ReadScript(lines, i + 1, root, body, diagnostics, out _);
                root.Scripts[child.Groups[1].Value] = body;
                continue;
            }
            // A dialogue may be written without nodes: say/choice lines form the start node.
            if (root.Kind == "dialogue")
            {
                var start = root.Scripts.TryGetValue("start", out var s) ? s : root.Scripts["start"] = new List<TxlCommand>();
                lines[i] = line;
                i = ReadCommand(lines, i, root, start, diagnostics);
                continue;
            }
            var property = Regex.Match(line, @"^([A-Za-z_]\w*)\s*=\s*(.*)$");
            if (!property.Success) { Error($"Expected `name = value` inside {root.Kind} '{root.Name}', found '{line}'."); continue; }
            var key = property.Groups[1].Value;
            var allowed = Properties.TryGetValue(thing.Kind, out var keys) ? TxlGameText.Words(keys) : Array.Empty<string>();
            if (!allowed.Contains(key, StringComparer.OrdinalIgnoreCase))
                Error($"Unknown {thing.Kind} property '{key}'. Allowed: {string.Join(", ", allowed)}.");
            thing.Props.Add(new[] { key, property.Groups[2].Value.Trim().Trim('"') });
        }
        diagnostics.Add(new(root.File, root.Line, 1, Severity.Error, $"Missing closing ')' for {root.Kind} '{root.Name}'."));
        return lines.Length - 1;
    }

    private static int ReadScript(string[] lines, int i, TxlThing root, List<TxlCommand> into, List<Diagnostic> diagnostics, out bool elseFollows)
    {
        elseFollows = false;
        for (; i < lines.Length; i++)
        {
            var line = Clean(lines[i]);
            if (line.Length == 0) { lines[i] = ""; continue; }
            if (line == ")") { lines[i] = ""; return i; }
            if (Regex.IsMatch(line, @"^\)\s*else\s*\($")) { lines[i] = ""; elseFollows = true; return i; }
            lines[i] = line;
            i = ReadCommand(lines, i, root, into, diagnostics);
        }
        diagnostics.Add(new(root.File, root.Line, 1, Severity.Error, $"Missing closing ')' for a script in {root.Kind} '{root.Name}'."));
        return lines.Length - 1;
    }

    private static int ReadCommand(string[] lines, int i, TxlThing root, List<TxlCommand> into, List<Diagnostic> diagnostics)
    {
        var line = lines[i];
        var number = i + 1;
        lines[i] = "";
        var condition = Regex.Match(line, @"^if\s*=\s*(.*?)\s*\($", RegexOptions.IgnoreCase);
        if (condition.Success)
        {
            var command = new TxlCommand { Op = "if", Args = condition.Groups[1].Value, Line = number, Body = new() };
            into.Add(command);
            i = ReadScript(lines, i + 1, root, command.Body, diagnostics, out var hasElse);
            if (hasElse) i = ReadScript(lines, i + 1, root, command.Else = new(), diagnostics, out _);
            return i;
        }
        var match = Regex.Match(line, @"^([A-Za-z]+)\s*(?:=\s*(.*))?$");
        if (!match.Success || !Commands.Contains(match.Groups[1].Value))
            diagnostics.Add(new(root.File, number, 1, Severity.Error, $"Unknown game command '{line}'. Commands: {string.Join(", ", Commands)}."));
        else into.Add(new TxlCommand { Op = match.Groups[1].Value.ToLowerInvariant(), Args = match.Groups[2].Value.Trim(), Line = number });
        return i;
    }

    /// <summary>Checks that every name used in the game exists.</summary>
    public static List<Diagnostic> Validate(string projectRoot)
    {
        var result = new List<Diagnostic>();
        var def = GameCatalog.Definition;
        if (def.Things.Count == 0) return result;
        var games = def.OfKind("game").ToList();
        if (games.Count == 0) { var t = def.Things[0]; result.Add(new(t.File, t.Line, 1, Severity.Error, "Game blocks need one `game = name (` block.")); return result; }

        void Need(TxlThing from, string kind, string? name, int line = 0)
        {
            if (string.IsNullOrWhiteSpace(name) || def.Find(kind, name) is not null) return;
            result.Add(new(from.File, line > 0 ? line : from.Line, 1, Severity.Error, $"Unknown {kind} '{name}' used in {from.Kind} '{from.Name}'."));
        }
        void NeedFile(TxlThing from, string? path)
        {
            if (string.IsNullOrWhiteSpace(path)) return;
            if (Path.IsPathRooted(path) || path.Split('/', '\\').Contains("..") || !File.Exists(Path.Combine(projectRoot, path)))
                result.Add(new(from.File, from.Line, 1, Severity.Error, $"Game file '{path}' was not found inside the project."));
        }
        void Script(TxlThing from, List<TxlCommand> commands)
        {
            foreach (var c in commands)
            {
                var first = TxlGameText.Args(c.Args)[0];
                switch (c.Op)
                {
                    case "give" or "take" or "equip": Need(from, "item", first, c.Line); break;
                    case "quest" or "complete": Need(from, "quest", first, c.Line); break;
                    case "unlock": Need(from, "ability", first, c.Line); break;
                    case "menu": Need(from, "menu", first, c.Line); break;
                    case "run":
                        if (!RoutineCatalog.Definitions.ContainsKey(first)) result.Add(new(from.File, c.Line, 1, Severity.Error, $"`run = {first}` needs an `async = {first}() (` routine."));
                        break;
                    case "teleport": Need(from, "map", TxlGameText.Words(c.Args).FirstOrDefault(), c.Line); break;
                    case "goto":
                        if (from.Kind == "dialogue" && first != "end" && !from.Scripts.ContainsKey(first))
                            result.Add(new(from.File, c.Line, 1, Severity.Error, $"Dialogue '{from.Name}' has no node '{first}'."));
                        break;
                    case "choice":
                        var arrow = c.Args.Split("->", StringSplitOptions.TrimEntries);
                        if (from.Kind == "dialogue" && arrow.Length == 2 && arrow[1] != "end" && !from.Scripts.ContainsKey(arrow[1]))
                            result.Add(new(from.File, c.Line, 1, Severity.Error, $"Dialogue '{from.Name}' has no node '{arrow[1]}'."));
                        break;
                }
                if (c.Body is not null) Script(from, c.Body);
                if (c.Else is not null) Script(from, c.Else);
            }
        }

        var game = games[0];
        if (games.Count > 1) result.Add(new(games[1].File, games[1].Line, 1, Severity.Error, "A project has one game block."));
        var start = game.Get("start") ?? game.Get("startMap");
        if (start is null || (def.Find("map", start) is null && def.Find("menu", start) is null))
            result.Add(new(game.File, game.Line, 1, Severity.Error, "game needs `start = mapName` (or a menu name) that exists."));
        var player = game.Get("player") ?? def.OfKind("entity").FirstOrDefault(e => e.Get("controller") == "keyboard" || e.Get("look") == "player")?.Name;
        if (player is null) result.Add(new(game.File, game.Line, 1, Severity.Error, "The game has no player. Add `entity = player (` with `controller = keyboard`."));
        else Need(game, "entity", player);

        foreach (var thing in def.Things)
        {
            foreach (var script in thing.Scripts.Values) Script(thing, script);
            switch (thing.Kind)
            {
                case "entity":
                    NeedFile(thing, thing.Get("sprite")); Need(thing, "dialogue", thing.Get("talk")); Need(thing, "item", thing.Get("weapon"));
                    foreach (var drop in thing.All("drop")) Need(thing, "item", TxlGameText.Words(drop).FirstOrDefault());
                    foreach (var at in thing.All("at"))
                        if (TxlGameText.Place(at, out var map, out _, out _)) Need(thing, "map", map);
                        else result.Add(new(thing.File, thing.Line, 1, Severity.Error, $"Write positions as `at = mapName x,y` (entity '{thing.Name}')."));
                    break;
                case "chest" or "trigger":
                    if (TxlGameText.Place(thing.Get("at"), out var where, out _, out _)) Need(thing, "map", where);
                    else result.Add(new(thing.File, thing.Line, 1, Severity.Error, $"{thing.Kind} '{thing.Name}' needs `at = mapName x,y`."));
                    foreach (var loot in thing.All("loot")) Need(thing, "item", TxlGameText.Words(loot).FirstOrDefault());
                    Need(thing, "item", thing.Get("needs"));
                    break;
                case "map":
                    NeedFile(thing, thing.Get("tileset")); NeedFile(thing, thing.Get("tiled"));
                    if (thing.Get("tiled") is null && !TxlGameText.Pair(thing.Get("size"), out _, out _))
                        result.Add(new(thing.File, thing.Line, 1, Severity.Error, $"map '{thing.Name}' needs `size = 40x30` or `tiled = assets/map.tmj`."));
                    else if (TxlGameText.Pair(thing.Get("size"), out var w, out var h) && (w < 1 || h < 1 || w > 2048 || h > 2048))
                        result.Add(new(thing.File, thing.Line, 1, Severity.Error, "Map size must be between 1x1 and 2048x2048."));
                    foreach (var door in thing.All("door"))
                    {
                        var parts = door.Split("->", StringSplitOptions.TrimEntries);
                        if (parts.Length != 2 || !TxlGameText.Pair(parts[0], out _, out _) || !TxlGameText.Place(Regex.Replace(parts[1], @"\s+needs\s+\w+$", ""), out var target, out _, out _))
                            result.Add(new(thing.File, thing.Line, 1, Severity.Error, "Write doors as `door = 10,5 -> house 3,6` (optionally ` needs key`)."));
                        else Need(thing, "map", target);
                        var needs = Regex.Match(door, @"\s+needs\s+(\w+)$");
                        if (needs.Success) Need(thing, "item", needs.Groups[1].Value);
                    }
                    break;
                case "quest":
                    foreach (var objective in thing.All("objective"))
                    {
                        var words = TxlGameText.Words(objective);
                        if (words.Length < 2 || words[0] is not ("collect" or "defeat" or "talk" or "reach" or "flag" or "open"))
                            result.Add(new(thing.File, thing.Line, 1, Severity.Error, "Objectives are `collect item n`, `defeat enemy n`, `talk npc`, `reach map`, `open chest` or `flag name`."));
                    }
                    Need(thing, "quest", thing.Get("next"));
                    break;
                case "item": NeedFile(thing, thing.Get("icon")); break;
                case "sound": NeedFile(thing, thing.Get("file")); break;
            }
        }

        // Build every map once, so a wrong tile character or a broken Tiled file is reported now and not while playing.
        if (result.Count == 0)
        {
            var tiles = new TxlTileSet();
            foreach (var tile in def.OfKind("tile")) tiles.Define(tile);
            foreach (var map in def.OfKind("map"))
            {
                try { TxlMapBuilder.Build(map, tiles, p => File.Exists(Path.Combine(projectRoot, p)) ? File.ReadAllBytes(Path.Combine(projectRoot, p)) : null); }
                catch (Exception e) { result.Add(new(map.File, map.Line, 1, Severity.Error, $"map '{map.Name}': {e.Message}")); }
            }
        }
        return result;
    }
}
