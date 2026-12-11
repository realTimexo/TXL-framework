#nullable enable
using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace TxlRuntime;

// RPG systems: inventory, equipment, quests, XP, scripts, dialogue, menus, chests, triggers, doors and save slots.

public sealed class TxlItemStack { public string Item { get; set; } = ""; public int Count { get; set; } }

public sealed class TxlQuestState { public string Status { get; set; } = "active"; public int[] Counts { get; set; } = Array.Empty<int>(); }

public sealed class TxlSaveData
{
    public string Map { get; set; } = ""; public double X { get; set; } public double Y { get; set; }
    public double Health { get; set; } public double MaxHealth { get; set; } public double Stamina { get; set; }
    public double Attack { get; set; } public double Defense { get; set; }
    public int Level { get; set; } = 1; public int Xp { get; set; } public double Time { get; set; }
    public List<TxlItemStack> Inventory { get; set; } = new();
    public Dictionary<string, string> Equipment { get; set; } = new();
    public Dictionary<string, TxlQuestState> Quests { get; set; } = new();
    public Dictionary<string, string> Flags { get; set; } = new();
    public List<string> Abilities { get; set; } = new();
    public double MusicVolume { get; set; } = 0.6; public double SoundVolume { get; set; } = 0.8;
}

public sealed record TxlMenuOption(string Label, Action Choose);

/// <summary>A modal screen drawn over the game: dialogue box or menu.</summary>
public sealed class TxlScreen
{
    public string Title = "";
    public string Text = "";
    public List<TxlMenuOption> Options = new();
    public int Selected;
    public bool Dialogue;
    public bool CanClose = true;
    public Action? Next; // dialogue without choices: what Enter does
}

public sealed class TxlFixture
{
    public string Kind = "", Key = "";
    public TxlThing Def = null!;
    public int X, Y, W = 1, H = 1;
    public bool Solid, Open;
}

public sealed partial class TxlGame
{
    public readonly List<TxlItemStack> Inventory = new();
    public readonly Dictionary<string, string> Equipment = new(StringComparer.OrdinalIgnoreCase); // slot -> item
    public readonly Dictionary<string, TxlQuestState> Quests = new(StringComparer.OrdinalIgnoreCase);
    public Dictionary<string, string> Flags { get; private set; } = new(StringComparer.OrdinalIgnoreCase);
    public readonly List<string> Abilities = new();
    private readonly Dictionary<string, double> cooldowns = new(StringComparer.OrdinalIgnoreCase);
    public int Level { get; private set; } = 1;
    public int Xp { get; private set; }
    public int XpForNextLevel => (int)settings.Number("xpPerLevel", 100) * Level;
    public TxlScreen? Screen { get; private set; }
    public string Message { get; private set; } = "";
    private double messageTime;
    private string? standingOn;

    private void ResetProgress()
    {
        Inventory.Clear(); Equipment.Clear(); Quests.Clear(); Flags.Clear(); Abilities.Clear(); cooldowns.Clear();
        Level = 1; Xp = 0; Screen = null; Message = ""; messageTime = 0; standingOn = null; fade = 0; fadingOut = false; afterFade = null; music = null;
    }

    public void Show(string text) { Message = text; messageTime = 3; }

    // ----- inventory and equipment -------------------------------------------------------------------------------

    private string NameOf(string item) => Definition.Find("item", item)?.Text("name", item) ?? item;

    public int Count(string item) => Inventory.Where(s => s.Item.Equals(item, StringComparison.OrdinalIgnoreCase)).Sum(s => s.Count);

    public void Give(string item, int count = 1, bool announce = true)
    {
        var def = Definition.Find("item", item);
        var max = (int)Math.Max(1, def?.Number("stack", 99) ?? 99);
        var left = count;
        foreach (var stack in Inventory.Where(s => s.Item.Equals(item, StringComparison.OrdinalIgnoreCase)))
        {
            var add = Math.Min(left, max - stack.Count); if (add > 0) { stack.Count += add; left -= add; }
        }
        while (left > 0) { var add = Math.Min(left, max); Inventory.Add(new TxlItemStack { Item = def?.Name ?? item, Count = add }); left -= add; }
        if (announce) { Show($"+{count} {NameOf(item)}"); Sound("pickup"); }
        Progress("collect", item, count);
    }

    public bool Take(string item, int count = 1)
    {
        if (Count(item) < count) return false;
        for (var i = Inventory.Count - 1; i >= 0 && count > 0; i--)
        {
            if (!Inventory[i].Item.Equals(item, StringComparison.OrdinalIgnoreCase)) continue;
            var take = Math.Min(count, Inventory[i].Count); Inventory[i].Count -= take; count -= take;
            if (Inventory[i].Count == 0) Inventory.RemoveAt(i);
        }
        if (Count(item) == 0)
            foreach (var slot in Equipment.Where(e => e.Value.Equals(item, StringComparison.OrdinalIgnoreCase)).Select(e => e.Key).ToList()) Equipment.Remove(slot);
        return true;
    }

    public void Equip(string item)
    {
        var def = Definition.Find("item", item);
        if (def?.Get("slot") is not { } slot || Count(item) == 0) return;
        if (Equipment.TryGetValue(slot, out var current) && current.Equals(def.Name, StringComparison.OrdinalIgnoreCase)) Equipment.Remove(slot);
        else Equipment[slot] = def.Name;
    }

    public double EquipmentBonus(string attribute)
        => Equipment.Values.Sum(item => Definition.Find("item", item)?.Number(attribute, 0) ?? 0);

    public void UseItem(string item)
    {
        var def = Definition.Find("item", item);
        if (def is null || Count(item) == 0) return;
        if (def.Get("slot") is not null) { Equip(item); Sound("pickup"); return; }
        var used = false;
        if (def.Number("heal", 0) is var heal && heal > 0) { Player.Health = Math.Min(Player.MaxHealth, Player.Health + heal); used = true; }
        if (def.Number("stamina", 0) is var stamina && stamina > 0) { Player.Stamina = Math.Min(Player.MaxStamina, Player.Stamina + stamina); used = true; }
        if (def.Script("use") is { } script) { Run(script); used = true; }
        if (used) { Take(item); Emit("sparkle", Player.X, Player.Y); }
    }

    // ----- quests and progression --------------------------------------------------------------------------------

    public void StartQuest(string name, bool announce = true)
    {
        var def = Definition.Find("quest", name);
        if (def is null || Quests.ContainsKey(def.Name)) return;
        var state = Quests[def.Name] = new TxlQuestState { Counts = new int[def.All("objective").Count()] };
        // Items that are already in the bag count.
        var i = 0;
        foreach (var objective in def.All("objective"))
        {
            var words = TxlGameText.Words(objective);
            if (words[0] == "collect") state.Counts[i] = Math.Min(Count(words[1]), Needed(words));
            i++;
        }
        if (announce) { Show("New quest: " + def.Text("title", name)); Sound("quest"); }
        CheckQuest(def, state);
    }

    private static int Needed(string[] words) => words.Length > 2 ? Math.Max(1, (int)TxlGameText.Number(words[2], 1)) : 1;

    private void Progress(string type, string target, int amount)
    {
        foreach (var (name, state) in Quests.ToList())
        {
            if (state.Status != "active" || Definition.Find("quest", name) is not { } def) continue;
            var i = 0;
            foreach (var objective in def.All("objective"))
            {
                var words = TxlGameText.Words(objective);
                if (words[0] == type && words[1].Equals(target, StringComparison.OrdinalIgnoreCase) && i < state.Counts.Length)
                    state.Counts[i] = Math.Min(state.Counts[i] + amount, Needed(words));
                i++;
            }
            CheckQuest(def, state);
        }
    }

    private void CheckQuest(TxlThing def, TxlQuestState state)
    {
        var objectives = def.All("objective").Select(TxlGameText.Words).ToList();
        if (state.Status != "active" || objectives.Count == 0) return;
        if (objectives.Where((words, i) => state.Counts[i] < Needed(words)).Any()) return;
        CompleteQuest(def.Name);
    }

    public void CompleteQuest(string name)
    {
        var def = Definition.Find("quest", name);
        if (def is null) return;
        if (!Quests.TryGetValue(def.Name, out var state)) state = Quests[def.Name] = new TxlQuestState();
        if (state.Status == "done") return;
        state.Status = "done";
        Show("Quest complete: " + def.Text("title", name));
        Sound("quest"); Emit("sparkle", Player.X, Player.Y, 30);
        AddXp((int)def.Number("reward", 0));
        foreach (var give in def.All("give"))
        {
            var words = TxlGameText.Words(give);
            Give(words[0], words.Length > 1 ? (int)TxlGameText.Number(words[1], 1) : 1, false);
        }
        if (def.Script("onComplete") is { } script) Run(script);
        if (def.Get("next") is { } next) StartQuest(next);
    }

    public void AddXp(int amount)
    {
        if (amount <= 0) return;
        Xp += amount;
        while (Xp >= XpForNextLevel && Level < 99)
        {
            Xp -= XpForNextLevel; Level++;
            Player.MaxHealth += 10; Player.Health = Player.MaxHealth; Player.Attack += 2; Player.Defense += 1;
            Show($"Level {Level}!"); Sound("levelup"); Emit("magic", Player.X, Player.Y, 40);
            foreach (var ability in Definition.OfKind("ability"))
                if ((int)ability.Number("level", 0) == Level) Unlock(ability.Name);
        }
    }

    public void Unlock(string ability)
    {
        var def = Definition.Find("ability", ability);
        if (def is null || Abilities.Contains(def.Name)) return;
        Abilities.Add(def.Name);
        Show($"New ability: {def.Text("name", def.Name)} (key {(int)def.Number("key", 1)})");
    }

    // ----- chests, triggers and doors ----------------------------------------------------------------------------

    private readonly List<TxlFixture> fixtures = new();
    private TxlMap? fixtureMap;

    public IReadOnlyList<TxlFixture> Fixtures()
    {
        if (fixtureMap != Map)
        {
            fixtureMap = Map; fixtures.Clear();
            foreach (var def in Definition.OfKind("chest").Concat(Definition.OfKind("trigger"))) Add(def, def.Get("at"), def.Name);
            foreach (var o in Map.Objects.Where(o => o.Kind != "entity"))
                if (Definition.Find(o.Kind, o.Name) is { } def) Add(def, o.Get("at"), def.Name + "@" + o.Get("at"));
        }
        foreach (var f in fixtures)
        {
            f.Open = Flags.ContainsKey("open:" + f.Key);
            f.Solid = !Flags.ContainsKey("removed:" + f.Key) && (f.Kind == "chest" || f.Def.Flag("solid"));
        }
        return fixtures;

        void Add(TxlThing def, string? at, string key)
        {
            if (!TxlGameText.Place(at, out var map, out var x, out var y) || !map.Equals(Map.Name, StringComparison.OrdinalIgnoreCase)) return;
            var f = new TxlFixture { Kind = def.Kind, Key = key, Def = def, X = x, Y = y };
            if (TxlGameText.Pair(def.Get("size"), out var w, out var h)) { f.W = w; f.H = h; }
            fixtures.Add(f);
        }
    }

    private bool At(TxlFixture f, double x, double y, double margin = 0)
        => x >= f.X * TileSize - margin && x < (f.X + f.W) * TileSize + margin && y >= f.Y * TileSize - margin && y < (f.Y + f.H) * TileSize + margin;

    private void CheckTriggersAndDoors(double dt)
    {
        int tx = (int)(Player.X / TileSize), ty = (int)(Player.Y / TileSize);
        var ground = GroundTile(Player);
        if (ground is { Damage: > 0 }) Damage(Player, ground.Damage + EquipmentBonus("defense"), null);

        string? on = null;
        foreach (var door in Map.Doors)
        {
            // A solid door tile is entered by walking against it.
            var (dx, dy) = Direction(Player.Facing);
            var here = door.X == tx && door.Y == ty;
            var bump = !here && SolidTile(door.X, door.Y) && (int)((Player.X + dx * (Player.W / 2.0 + 3)) / TileSize) == door.X && (int)((Player.Y + dy * (Player.H / 2.0 + 3)) / TileSize) == door.Y;
            if (!here && !bump) continue;
            on = "door:" + door.X + "," + door.Y;
            if (standingOn == on) break;
            if (door.Needs is not null && !Flags.ContainsKey($"unlocked:{Map.Name}:{on}"))
            {
                if (!Take(door.Needs)) { Show("Locked. You need: " + NameOf(door.Needs)); Sound("locked"); break; }
                Flags[$"unlocked:{Map.Name}:{on}"] = "true";
            }
            standingOn = on;
            Teleport(door.Map, door.TargetX, door.TargetY);
            return;
        }
        foreach (var f in Fixtures())
        {
            if (f.Kind != "trigger" || Flags.ContainsKey("removed:" + f.Key)) continue;
            // A pushable block resting on a pressure plate activates it too.
            var stepped = At(f, Player.X, Player.Y) || Entities.Any(e => e.Pushable && At(f, e.X, e.Y));
            if (!stepped) continue;
            on = "trigger:" + f.Key;
            if (standingOn != on && f.Def.Script("onStep") is { } script && !(f.Def.Flag("once") && Flags.ContainsKey("used:" + f.Key)))
            {
                standingOn = on; Flags["used:" + f.Key] = "true"; Run(script);
            }
            break;
        }
        standingOn = on;
    }

    public void Interact()
    {
        var (dx, dy) = Direction(Player.Facing);
        double x = Player.X + dx * TileSize * 0.8, y = Player.Y + dy * TileSize * 0.8;
        var npc = Entities.Where(e => e != Player && !e.Hostile && (e.Def.Get("talk") is not null || e.Def.Script("interact") is not null) && Math.Abs(e.X - x) < TileSize * 0.8 && Math.Abs(e.Y - y) < TileSize * 0.8).FirstOrDefault();
        if (npc is not null)
        {
            Progress("talk", npc.Def.Name, 1);
            if (npc.Def.Script("interact") is { } script) Run(script);
            else Talk(npc.Def.Get("talk")!);
            return;
        }
        foreach (var f in Fixtures())
        {
            if (!At(f, x, y, 2) || Flags.ContainsKey("removed:" + f.Key)) continue;
            if (f.Def.Get("needs") is { } needs && !Flags.ContainsKey("unlocked:" + f.Key))
            {
                if (!Take(needs)) { Show("Locked. You need: " + NameOf(needs)); Sound("locked"); return; }
                Flags["unlocked:" + f.Key] = "true";
            }
            if (f.Kind == "chest") OpenChest(f);
            else if (f.Def.Script("onUse") is { } script && !(f.Def.Flag("once") && Flags.ContainsKey("used:" + f.Key))) { Flags["used:" + f.Key] = "true"; Run(script); }
            return;
        }
    }

    private void OpenChest(TxlFixture chest)
    {
        if (chest.Open) { Show("Empty."); return; }
        Flags["open:" + chest.Key] = "true";
        Sound("chest"); Emit("sparkle", (chest.X + 0.5) * TileSize, (chest.Y + 0.5) * TileSize);
        var got = new List<string>();
        foreach (var loot in chest.Def.All("loot"))
        {
            var words = TxlGameText.Words(loot);
            var count = words.Length > 1 ? (int)TxlGameText.Number(words[1], 1) : 1;
            Give(words[0], count, false); got.Add($"{count} {NameOf(words[0])}");
        }
        if (got.Count > 0) Show("Found " + string.Join(", ", got));
        Progress("open", chest.Def.Name, 1);
        if (chest.Def.Script("onOpen") is { } script) Run(script);
    }

    // ----- scripts and dialogue ----------------------------------------------------------------------------------

    public void Talk(string dialogue, string node = "start")
    {
        var def = Definition.Find("dialogue", dialogue);
        if (def is null) return;
        var commands = def.Script(node) ?? def.Scripts.Values.FirstOrDefault();
        if (commands is not null) Run(commands, def);
    }

    /// <summary>Runs commands until a `say` (which waits for the player) or the end.</summary>
    public void Run(List<TxlCommand> commands, TxlThing? dialogue = null) => Step(new List<TxlCommand>(commands), dialogue, 0);

    private void Step(List<TxlCommand> queue, TxlThing? dialogue, int guard)
    {
        while (queue.Count > 0)
        {
            if (++guard > 500) { Show("Script stopped: it loops forever."); return; }
            var c = queue[0]; queue.RemoveAt(0);
            if (c.Op == "if")
            {
                var branch = Condition(c.Args) ? c.Body : c.Else;
                if (branch is not null) queue.InsertRange(0, branch);
                continue;
            }
            if (c.Op == "say")
            {
                var colon = c.Args.IndexOf(':');
                var screen = new TxlScreen { Dialogue = true, CanClose = false, Title = colon is > 0 and < 24 ? c.Args[..colon].Trim() : "", Text = Fill(colon is > 0 and < 24 ? c.Args[(colon + 1)..].Trim() : c.Args) };
                // Choices that follow belong to this line.
                while (queue.Count > 0 && queue[0].Op == "choice")
                {
                    var parts = queue[0].Args.Split("->", StringSplitOptions.TrimEntries); queue.RemoveAt(0);
                    var target = parts.Length > 1 ? parts[1] : "end";
                    screen.Options.Add(new TxlMenuOption(Fill(parts[0]), () => { Screen = null; if (target != "end" && dialogue is not null) Talk(dialogue.Name, target); }));
                }
                var rest = queue.ToList();
                if (screen.Options.Count == 0) screen.Next = () => { Screen = null; Step(rest, dialogue, 0); };
                Screen = screen;
                return;
            }
            if (c.Op == "goto")
            {
                if (c.Args != "end" && dialogue?.Script(c.Args) is { } node) { queue.Clear(); queue.AddRange(node); continue; }
                return;
            }
            if (c.Op == "end") return;
            Execute(c.Op, Fill(c.Args));
        }
    }

    /// <summary>`{coins}` in texts is replaced by the game value.</summary>
    private string Fill(string text) => Regex.Replace(text, @"\$?\{([A-Za-z_]\w*)\}", m => Value(m.Groups[1].Value) ?? m.Value);

    public string? Value(string name) => name.ToLowerInvariant() switch
    {
        "health" => ((int)Player.Health).ToString(CultureInfo.InvariantCulture),
        "stamina" => ((int)Player.Stamina).ToString(CultureInfo.InvariantCulture),
        "level" => Level.ToString(CultureInfo.InvariantCulture),
        "xp" => Xp.ToString(CultureInfo.InvariantCulture),
        "time" => ((int)TimeOfDay).ToString(CultureInfo.InvariantCulture),
        "map" => Map.Name,
        _ => Flags.TryGetValue(name, out var v) ? v : Definition.Find("item", name) is not null ? Count(name).ToString(CultureInfo.InvariantCulture) : null
    };

    /// <summary>`has(key)`, `done(quest)`, `active(quest)` plus normal TXL expressions over flags and values.</summary>
    public bool Condition(string expression)
    {
        expression = Regex.Replace(expression, @"\b(has|done|active|equipped)\(\s*([A-Za-z_]\w*)\s*\)", m =>
        {
            var name = m.Groups[2].Value;
            var result = m.Groups[1].Value switch
            {
                "has" => Count(name) > 0,
                "done" => Quests.TryGetValue(name, out var q) && q.Status == "done",
                "active" => Quests.TryGetValue(name, out var a) && a.Status == "active",
                _ => Equipment.Values.Contains(name, StringComparer.OrdinalIgnoreCase)
            };
            return result ? "true" : "false";
        });
        return TxlExpression.IsTrue(TxlExpression.Evaluate(expression, n => n is "true" or "false" ? n : Value(n) ?? "0"));
    }

    /// <summary>Executes one game command. Also used by the `gameRun` action of TXL apps.</summary>
    public void Execute(string op, string args)
    {
        var a = TxlGameText.Args(args);
        var first = a.Length > 0 ? a[0] : "";
        int Amount(int index, int fallback) => a.Length > index ? (int)TxlGameText.Number(a[index], fallback) : fallback;
        switch (op.ToLowerInvariant())
        {
            case "give": Give(first, Amount(1, 1)); break;
            case "take": Take(first, Amount(1, 1)); break;
            case "equip": Equip(first); break;
            case "quest": StartQuest(first); break;
            case "complete": CompleteQuest(first); break;
            case "xp": AddXp(Amount(0, 0)); break;
            case "heal": Player.Health = Math.Min(Player.MaxHealth, Player.Health + Amount(0, 0)); Emit("sparkle", Player.X, Player.Y); break;
            case "damage": Player.HurtTimer = 0; Damage(Player, Amount(0, 0) + Player.Defense + EquipmentBonus("defense"), null); break;
            case "set": Flags[first] = a.Length > 1 ? a[1] : "true"; Progress("flag", first, 1); break;
            case "add":
                Flags[first] = (TxlGameText.Number(Flags.GetValueOrDefault(first), 0) + (a.Length > 1 ? TxlGameText.Number(a[1], 1) : 1)).ToString(CultureInfo.InvariantCulture);
                break;
            case "teleport": if (TxlGameText.Place(args, out var map, out var x, out var y)) Teleport(map, x, y); break;
            case "sound": Sound(first); break;
            case "music": music = first == "none" ? null : first; host.PlayMusic(music, MusicVolume); break;
            case "effect": Emit(first, Player.X, Player.Y, Amount(1, 0)); break;
            case "weather": Weather = first; break;
            case "time": TimeOfDay = ((TxlGameText.Number(first, 12) % 24) + 24) % 24; break;
            case "unlock": Unlock(first); break;
            case "open": Flags["open:" + first] = "true"; Flags["removed:" + first] = "true"; Sound("door"); break;
            case "close": Flags.Remove("open:" + first); Flags.Remove("removed:" + first); break;
            case "remove":
                Flags["removed:" + first] = "true";
                foreach (var e in Entities.Where(e => e != Player && e.Def.Name.Equals(first, StringComparison.OrdinalIgnoreCase)).ToList())
                { Flags["gone:" + Map.Name + ":" + e.Id] = "true"; Entities.Remove(e); }
                break;
            case "spawn":
                if (Definition.Find("entity", first) is { } def && a.Length > 2)
                {
                    var entity = CreateEntity(def, def.Name + "!" + Entities.Count);
                    Place(entity, Amount(1, 0), Amount(2, 0)); Entities.Add(entity); Emit("smoke", entity.X, entity.Y);
                }
                break;
            case "save": SaveSlot(Amount(0, 1)); break;
            case "load": LoadSlot(Amount(0, 1)); break;
            case "run": host.RunRoutine(first); break;
            case "message": Show(args); break;
            case "shake": shake = TxlGameText.Number(first, 0.4); break;
            case "fade": FadeThen(() => { }); break;
            case "menu": OpenMenu(first); break;
            case "volume": SetVolume(first, a.Length > 1 ? TxlGameText.Number(a[1], 1) : 1); break;
            case "resume": Screen = null; break;
            case "newgame": FadeThen(NewGame); break;
            case "quit": host.Quit(); break;
            default: throw new InvalidOperationException($"Unknown game command '{op}'.");
        }
    }

    // ----- menus -------------------------------------------------------------------------------------------------

    /// <summary>Handles input while a dialogue or menu is open. Returns true if the world is paused.</summary>
    private bool UpdateScreens(TxlInput input)
    {
        var screen = Screen;
        if (screen is null) return false;
        if (screen.Options.Count > 0)
        {
            if (input.Pressed(TxlButton.Up)) screen.Selected = (screen.Selected + screen.Options.Count - 1) % screen.Options.Count;
            if (input.Pressed(TxlButton.Down)) screen.Selected = (screen.Selected + 1) % screen.Options.Count;
        }
        if (input.Pressed(TxlButton.Interact) || input.Pressed(TxlButton.Jump) || input.Pressed(TxlButton.Attack))
        {
            if (screen.Options.Count > 0) screen.Options[Math.Clamp(screen.Selected, 0, screen.Options.Count - 1)].Choose();
            else if (screen.Next is not null) screen.Next();
            else Screen = null;
        }
        else if ((input.Pressed(TxlButton.Pause) || input.Pressed(TxlButton.Inventory)) && screen.CanClose) Screen = null;
        return true;
    }

    public void OpenMenu(string name)
    {
        var def = Definition.Find("menu", name);
        if (def is null) return;
        var screen = new TxlScreen { Title = def.Text("title", name), Text = def.Text("text"), CanClose = false };
        foreach (var option in def.All("option"))
        {
            var parts = option.Split("->", 2, StringSplitOptions.TrimEntries);
            var command = parts.Length > 1 ? parts[1] : "resume";
            var split = command.IndexOf(' ');
            screen.Options.Add(new TxlMenuOption(parts[0], () =>
            {
                Screen = null;
                Execute(split < 0 ? command : command[..split], split < 0 ? "" : command[(split + 1)..].Trim());
            }));
        }
        if (def.Get("music") is { } track) { music = track; host.PlayMusic(track, MusicVolume); }
        Screen = screen;
    }

    private void OpenList(string title, string text, IEnumerable<TxlMenuOption> options, int selected = 0)
    {
        var screen = new TxlScreen { Title = title, Text = text };
        screen.Options.AddRange(options);
        screen.Selected = Math.Clamp(selected, 0, Math.Max(0, screen.Options.Count - 1));
        Screen = screen;
    }

    public void OpenPause(int selected = 0)
    {
        var slots = Math.Clamp((int)settings.Number("saveSlots", 3), 1, 9);
        OpenList("Paused", "", new[]
        {
            new TxlMenuOption("Resume", () => Screen = null),
            new TxlMenuOption("Save game", () => OpenList("Save to slot", "", Enumerable.Range(1, slots).Select(s => new TxlMenuOption(SlotLabel(s), () => { Screen = null; SaveSlot(s); })))),
            new TxlMenuOption("Load game", () => OpenList("Load slot", "", Enumerable.Range(1, slots).Select(s => new TxlMenuOption(SlotLabel(s), () => { Screen = null; LoadSlot(s); })))),
            new TxlMenuOption("Quest log", () => OpenList("Quests", Quests.Count == 0 ? "No quests yet." : "", Quests.Select(q => new TxlMenuOption(QuestLine(q.Key, q.Value), () => OpenPause(3))))),
            new TxlMenuOption($"Music volume  {(int)Math.Round(MusicVolume * 100)}%", () => { SetVolume("music", MusicVolume >= 0.99 ? 0 : MusicVolume + 0.2); OpenPause(4); }),
            new TxlMenuOption($"Sound volume  {(int)Math.Round(SoundVolume * 100)}%", () => { SetVolume("sound", SoundVolume >= 0.99 ? 0 : SoundVolume + 0.2); Sound("pickup"); OpenPause(5); }),
            new TxlMenuOption("New game", () => { Screen = null; FadeThen(NewGame); }),
            new TxlMenuOption("Quit", host.Quit)
        }, selected);
    }

    public string QuestLine(string name, TxlQuestState state)
    {
        var def = Definition.Find("quest", name);
        if (def is null) return name;
        var title = def.Text("title", name);
        if (state.Status == "done") return title + "  (done)";
        var objectives = def.All("objective").Select(TxlGameText.Words).ToList();
        return title + "  " + string.Join(" ", objectives.Select((w, i) => $"{(i < state.Counts.Length ? state.Counts[i] : 0)}/{Needed(w)}"));
    }

    public void OpenInventory(int selected = 0)
    {
        var options = Inventory.Select((stack, i) =>
        {
            var equipped = Equipment.Values.Contains(stack.Item, StringComparer.OrdinalIgnoreCase) ? " [E]" : "";
            return new TxlMenuOption($"{NameOf(stack.Item)} x{stack.Count}{equipped}", () => { UseItem(stack.Item); if (Screen is not null && !Screen.Dialogue) OpenInventory(i); });
        }).ToList();
        options.Add(new TxlMenuOption("Close", () => Screen = null));
        OpenList("Inventory", $"Level {Level}   XP {Xp}/{XpForNextLevel}\nAttack {(int)(Player.Attack + EquipmentBonus("attack"))}   Defense {(int)(Player.Defense + EquipmentBonus("defense"))}", options, selected);
    }

    private void GameOver()
    {
        var screen = new TxlScreen { Title = "Game over", CanClose = false };
        if (host.ReadSave(1) is not null) screen.Options.Add(new TxlMenuOption("Load slot 1", () => { Screen = null; LoadSlot(1); }));
        screen.Options.Add(new TxlMenuOption("New game", () => { Screen = null; FadeThen(NewGame); }));
        Screen = screen;
    }

    // ----- save slots --------------------------------------------------------------------------------------------

    private string SlotLabel(int slot)
    {
        var data = ReadData(slot);
        return data is null ? $"Slot {slot}  empty" : $"Slot {slot}  {data.Map}  Lv {data.Level}";
    }

    private TxlSaveData? ReadData(int slot)
    {
        try { return host.ReadSave(slot) is { } json ? JsonSerializer.Deserialize<TxlSaveData>(json) : null; }
        catch (JsonException) { return null; }
    }

    public void SaveSlot(int slot)
    {
        var data = new TxlSaveData
        {
            Map = Map.Name, X = Player.X, Y = Player.Y, Health = Player.Health, MaxHealth = Player.MaxHealth, Stamina = Player.Stamina,
            Attack = Player.Attack, Defense = Player.Defense, Level = Level, Xp = Xp, Time = TimeOfDay,
            Inventory = Inventory.ToList(), Equipment = new(Equipment), Quests = new(Quests), Flags = new(Flags), Abilities = Abilities.ToList(),
            MusicVolume = MusicVolume, SoundVolume = SoundVolume
        };
        host.WriteSave(slot, JsonSerializer.Serialize(data));
        Show($"Saved to slot {slot}.");
    }

    public bool LoadSlot(int slot)
    {
        var data = ReadData(slot);
        if (data is null || Definition.Find("map", data.Map) is null) { Show($"Slot {slot} is empty."); return false; }
        ResetProgress();
        Inventory.AddRange(data.Inventory);
        foreach (var e in data.Equipment) Equipment[e.Key] = e.Value;
        foreach (var q in data.Quests) Quests[q.Key] = q.Value;
        Flags = new Dictionary<string, string>(data.Flags, StringComparer.OrdinalIgnoreCase);
        Abilities.AddRange(data.Abilities);
        Level = data.Level; Xp = data.Xp; TimeOfDay = data.Time; MusicVolume = data.MusicVolume; SoundVolume = data.SoundVolume;
        fixtureMap = null;
        EnterMap(data.Map, 0, 0);
        (Player.X, Player.Y, Player.Health, Player.MaxHealth, Player.Stamina, Player.Attack, Player.Defense) = (data.X, data.Y, data.Health, data.MaxHealth, data.Stamina, data.Attack, data.Defense);
        SnapCamera();
        Show($"Loaded slot {slot}.");
        return true;
    }
}
