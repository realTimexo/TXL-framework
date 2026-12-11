#nullable enable
using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;

namespace TxlRuntime;

// The game simulation: movement, physics, collision, AI, combat, camera, particles, time and weather.
// It has no UI dependencies; a host feeds it input and a time step and draws the surface from TxlGame.Render.

public enum TxlButton { Left, Right, Up, Down, Attack, Interact, Run, Jump, Inventory, Pause, Ability1, Ability2, Ability3 }

public sealed class TxlInput
{
    private readonly HashSet<TxlButton> held = new(), pressed = new();
    public double AxisX, AxisY; // analog stick, -1..1
    public void Set(TxlButton button, bool down)
    {
        if (!down) held.Remove(button);
        else if (held.Add(button)) pressed.Add(button);
    }
    public bool Held(TxlButton b) => held.Contains(b);
    public bool Pressed(TxlButton b) => pressed.Contains(b);
    public void EndFrame() => pressed.Clear();
    public void Clear() { held.Clear(); pressed.Clear(); AxisX = AxisY = 0; }
}

/// <summary>What the game needs from the platform.</summary>
public interface ITxlGameHost
{
    byte[]? ReadAsset(string path);
    TxlSprite? LoadImage(string path);
    void PlaySound(string nameOrPath, double volume);
    void PlayMusic(string? path, double volume);
    string? ReadSave(int slot);
    void WriteSave(int slot, string json);
    void RunRoutine(string name);
    void Quit();
}

public sealed class TxlEntity
{
    public string Id = "";
    public TxlThing Def = null!;
    public double X, Y, VX, VY;          // pixel position of the centre of the feet box
    public int W = 20, H = 20;           // collision box
    public int Facing;                   // 0 down, 1 left, 2 right, 3 up (4-7 diagonals when directions = 8)
    public double Health = 1, MaxHealth = 1, Stamina, MaxStamina, Attack, Defense, Speed = 60;
    public double AttackTimer, Cooldown, HurtTimer, AiTimer, AnimTime;
    public double AiX, AiY;
    public int PatrolIndex;
    public bool Hostile, Solid = true, Pushable, OnGround, Moving, Running;
    public string Animation = "idle";
    public bool Alive => Health > 0;
}

public sealed class TxlParticle { public double X, Y, VX, VY, Life, MaxLife, Gravity; public uint Color; public int Size; public bool Glow; }

public sealed class TxlFloatText { public double X, Y, Life; public string Text = ""; public uint Color; }

public sealed partial class TxlGame
{
    public readonly TxlGameDefinition Definition;
    private readonly ITxlGameHost host;
    private readonly TxlThing settings;
    private readonly Random random;
    public readonly TxlTileSet Tiles = new();
    private readonly Dictionary<string, TxlMap> maps = new(StringComparer.OrdinalIgnoreCase);

    public int ViewWidth { get; }
    public int ViewHeight { get; }
    public int TileSize { get; }
    public string Title => settings.Text("title", settings.Name);

    public TxlMap Map { get; private set; } = null!;
    public TxlEntity Player { get; private set; } = null!;
    public readonly List<TxlEntity> Entities = new();
    public readonly List<TxlParticle> Particles = new();
    public readonly List<TxlFloatText> Floats = new();
    public double CameraX, CameraY;
    private double shake;
    public double Clock { get; private set; }
    public double TimeOfDay { get; private set; } = 12;
    private double dayLength;
    public string Weather { get; private set; } = "none";
    private double lightning;

    private double fade;            // 1 = black, fades back to 0
    private Action? afterFade;
    private bool fadingOut;

    public double MusicVolume { get; private set; } = 0.6;
    public double SoundVolume { get; private set; } = 0.8;
    private string? music;

    public TxlGame(TxlGameDefinition definition, ITxlGameHost host, int seed = 1)
    {
        Definition = definition; this.host = host; random = new Random(seed);
        settings = definition.OfKind("game").FirstOrDefault() ?? throw new InvalidOperationException("There is no game block.");
        var size = TxlGameText.Pair(settings.Get("size"), out var w, out var h) ? (w, h) : (480, 270);
        ViewWidth = Math.Clamp(size.Item1, 160, 1920); ViewHeight = Math.Clamp(size.Item2, 120, 1080);
        TileSize = Math.Clamp((int)settings.Number("tileSize", 32), 8, 128);
        MusicVolume = Math.Clamp(settings.Number("musicVolume", MusicVolume), 0, 1);
        SoundVolume = Math.Clamp(settings.Number("soundVolume", SoundVolume), 0, 1);
        foreach (var tile in definition.OfKind("tile")) Tiles.Define(tile);
        NewGame();
    }

    public void NewGame()
    {
        maps.Clear(); Entities.Clear(); Particles.Clear(); Floats.Clear();
        ResetProgress();
        TimeOfDay = settings.Number("time", 12); dayLength = settings.Number("dayLength", 0);
        var playerName = settings.Get("player") ?? Definition.OfKind("entity").First(e => e.Get("controller") == "keyboard" || e.Get("look") == "player").Name;
        var playerDef = Definition.Find("entity", playerName)!;
        Player = CreateEntity(playerDef, playerName);
        Player.Hostile = false;
        if (playerDef.Get("weapon") is { } weapon) { Give(weapon, 1, false); Equip(weapon); }

        var start = settings.Get("start") ?? settings.Get("startMap") ?? "";
        var startMenu = Definition.Find("menu", start);
        var first = startMenu is null ? start : null;
        if (TxlGameText.Place(playerDef.Get("at"), out var map, out var x, out var y)) { first ??= map; if (!first.Equals(map, StringComparison.OrdinalIgnoreCase)) { x = y = 1; } }
        else { x = y = 1; first ??= Definition.OfKind("map").First().Name; }
        EnterMap(first!, x, y);
        foreach (var quest in Definition.OfKind("quest")) if (quest.Text("status") == "active") StartQuest(quest.Name, false);
        if (startMenu is not null) OpenMenu(startMenu.Name);
    }

    public TxlMap LoadMap(string name)
    {
        if (maps.TryGetValue(name, out var map)) return map;
        var thing = Definition.Find("map", name) ?? throw new InvalidOperationException($"Unknown map '{name}'.");
        return maps[thing.Name] = TxlMapBuilder.Build(thing, Tiles, host.ReadAsset);
    }

    private TxlEntity CreateEntity(TxlThing def, string id)
    {
        var look = def.Text("look");
        var size = TxlGameText.Pair(def.Get("size"), out var w, out var h) ? (w, h) : (TileSize, TileSize);
        var enemy = look == "enemy";
        var e = new TxlEntity
        {
            Id = id, Def = def,
            W = Math.Max(4, size.Item1 * 5 / 8), H = Math.Max(4, size.Item2 * 5 / 8),
            MaxHealth = def.Number("health", enemy ? 30 : 100), MaxStamina = def.Number("stamina", 100),
            Attack = def.Number("attack", enemy ? 8 : 10), Defense = def.Number("defense", 0),
            Speed = def.Number("speed", enemy ? 55 : 120),
            Hostile = enemy, Solid = def.Flag("collision", true), Pushable = def.Flag("pushable")
        };
        e.Health = e.MaxHealth; e.Stamina = e.MaxStamina;
        return e;
    }

    private void Place(TxlEntity e, int tileX, int tileY)
    {
        e.X = (tileX + 0.5) * TileSize; e.Y = (tileY + 0.5) * TileSize; e.VX = e.VY = 0;
        e.AiX = e.X; e.AiY = e.Y;
    }

    /// <summary>Switches the map immediately (use Teleport for a faded transition).</summary>
    public void EnterMap(string name, int tileX, int tileY)
    {
        Map = LoadMap(name);
        Entities.Clear(); Particles.Clear(); Floats.Clear();
        Place(Player, tileX, tileY);
        Entities.Add(Player);

        foreach (var def in Definition.OfKind("entity"))
        {
            if (def.Name.Equals(Player.Def.Name, StringComparison.OrdinalIgnoreCase)) continue;
            var index = 0;
            foreach (var at in def.All("at")) Spawn(def, at, def.Name + "#" + index++);
        }
        var extra = 0;
        foreach (var o in Map.Objects.Where(o => o.Kind == "entity"))
            if (Definition.Find("entity", o.Name) is { } def) Spawn(def, o.Get("at")!, o.Name + "@" + extra++);

        Weather = Map.Weather;
        var wanted = Map.Music ?? settings.Get("music");
        if (wanted != music) { music = wanted; host.PlayMusic(music, MusicVolume); }
        SnapCamera();
        Progress("reach", Map.Name, 1);

        void Spawn(TxlThing def, string at, string id)
        {
            if (!TxlGameText.Place(at, out var map, out var x, out var y) || !map.Equals(Map.Name, StringComparison.OrdinalIgnoreCase)) return;
            if (Flags.ContainsKey("gone:" + Map.Name + ":" + id)) return;
            var entity = CreateEntity(def, id);
            Place(entity, x, y);
            Entities.Add(entity);
        }
    }

    public void Teleport(string map, int x, int y)
    {
        if (fadingOut) return;
        Sound("door");
        FadeThen(() => EnterMap(map, x, y));
    }

    private void FadeThen(Action action) { afterFade = action; fadingOut = true; }

    // ----- update ------------------------------------------------------------------------------------------------

    /// <summary>Advances the game by deltaTime seconds. Long hitches are cut so nothing tunnels through walls.</summary>
    public void Update(TxlInput input, double deltaTime)
    {
        var dt = Math.Clamp(deltaTime, 0, 0.05);
        Clock += dt;
        UpdateEffects(dt);
        if (fadingOut)
        {
            fade = Math.Min(1, fade + dt * 4);
            if (fade >= 1) { fadingOut = false; var action = afterFade; afterFade = null; action?.Invoke(); }
        }
        else if (fade > 0) fade = Math.Max(0, fade - dt * 4);

        if (!fadingOut)
        {
            if (!UpdateScreens(input)) UpdateWorld(input, dt);
        }
        UpdateCamera(dt);
        input.EndFrame();
    }

    private void UpdateWorld(TxlInput input, double dt)
    {
        if (dayLength > 0) TimeOfDay = (TimeOfDay + dt * 24 / dayLength) % 24;
        if (input.Pressed(TxlButton.Pause)) { OpenPause(); return; }
        if (input.Pressed(TxlButton.Inventory)) { OpenInventory(); return; }

        ControlPlayer(input, dt);
        var reach = Math.Max(ViewWidth, ViewHeight) + TileSize * 4;
        foreach (var e in Entities.ToList())
        {
            e.AttackTimer = Math.Max(0, e.AttackTimer - dt); e.Cooldown = Math.Max(0, e.Cooldown - dt); e.HurtTimer = Math.Max(0, e.HurtTimer - dt);
            // Only the area around the player is simulated, which keeps large worlds fast.
            if (e != Player && (Math.Abs(e.X - Player.X) > reach || Math.Abs(e.Y - Player.Y) > reach)) continue;
            if (e != Player) Think(e, dt);
            Move(e, dt);
            e.Moving = Math.Abs(e.VX) > 5 || (!Map.SideView && Math.Abs(e.VY) > 5);
            e.Animation = e.AttackTimer > 0 ? "attack" : e.HurtTimer > 0 ? "hurt" : e.Moving ? (e.Running ? "run" : "walk") : "idle";
            e.AnimTime += dt;
        }
        CheckTriggersAndDoors(dt);
        if (input.Pressed(TxlButton.Interact)) Interact();
        foreach (var ability in Abilities)
        {
            var def = Definition.Find("ability", ability);
            var index = (int)(def?.Number("key", 1) ?? 1);
            if (def is not null && input.Pressed((TxlButton)((int)TxlButton.Ability1 + Math.Clamp(index, 1, 3) - 1))) UseAbility(def);
        }
        if (!Player.Alive) GameOver();
    }

    private void ControlPlayer(TxlInput input, double dt)
    {
        var p = Player;
        double x = (input.Held(TxlButton.Right) ? 1 : 0) - (input.Held(TxlButton.Left) ? 1 : 0);
        double y = (input.Held(TxlButton.Down) ? 1 : 0) - (input.Held(TxlButton.Up) ? 1 : 0);
        if (Math.Abs(input.AxisX) > 0.25) x = input.AxisX;
        if (Math.Abs(input.AxisY) > 0.25) y = input.AxisY;
        var eight = p.Def.Number("directions", 4) >= 8;
        if (!eight && !Map.SideView && Math.Abs(x) > 0 && Math.Abs(y) > 0)
        {
            // Four-direction movement: keep the axis the player already faces.
            if (p.Facing is 1 or 2) y = 0; else x = 0;
        }
        var length = Math.Sqrt(x * x + y * y);
        if (length > 1) { x /= length; y /= length; }

        p.Running = input.Held(TxlButton.Run) && p.Stamina > 0 && length > 0;
        if (p.Running) p.Stamina = Math.Max(0, p.Stamina - 25 * dt);
        else p.Stamina = Math.Min(p.MaxStamina, p.Stamina + 18 * dt);
        var speed = (p.Speed + EquipmentBonus("speed")) * (p.Running ? p.Def.Number("run", 1.6) : 1);
        var ground = GroundTile(p);
        speed *= ground?.Speed ?? 1;
        var grip = ground?.Slippery == true ? 2.0 : 18.0;
        if (p.HurtTimer > 0.15) grip = 2;

        p.VX += (x * speed - p.VX) * Math.Min(1, grip * dt);
        if (Map.SideView)
        {
            var jump = input.Pressed(TxlButton.Jump) || input.Pressed(TxlButton.Up);
            if (jump && p.OnGround) { p.VY = -p.Def.Number("jump", 330); p.OnGround = false; Emit("dust", p.X, p.Y + p.H / 2.0); Sound("jump"); }
        }
        else p.VY += (y * speed - p.VY) * Math.Min(1, grip * dt);

        if (length > 0.1) p.Facing = FacingOf(x, Map.SideView ? 0 : y, eight);
        if (p.Running && random.NextDouble() < dt * 12) Emit("dust", p.X, p.Y + p.H / 2.0, 2);
        if (input.Pressed(TxlButton.Attack) && p.Cooldown <= 0) Swing(p);
    }

    private static int FacingOf(double x, double y, bool eight)
    {
        if (eight && Math.Abs(x) > 0.4 && Math.Abs(y) > 0.4) return y > 0 ? (x < 0 ? 4 : 5) : (x < 0 ? 6 : 7);
        return Math.Abs(x) > Math.Abs(y) ? (x < 0 ? 1 : 2) : (y < 0 ? 3 : 0);
    }

    public static (double X, double Y) Direction(int facing) => facing switch
    {
        1 => (-1, 0), 2 => (1, 0), 3 => (0, -1), 4 => (-0.7, 0.7), 5 => (0.7, 0.7), 6 => (-0.7, -0.7), 7 => (0.7, -0.7), _ => (0, 1)
    };

    private void Think(TxlEntity e, double dt)
    {
        if (e.Pushable) { e.VX *= Math.Max(0, 1 - 12 * dt); e.VY *= Math.Max(0, 1 - 12 * dt); return; }
        var ai = e.Def.Text("ai", e.Hostile ? "chase" : "idle");
        var dx = Player.X - e.X; var dy = Player.Y - e.Y;
        var distance = Math.Sqrt(dx * dx + dy * dy);
        var sight = e.Def.Number("sight", 5) * TileSize;
        double wx = 0, wy = 0, factor = 1;
        e.AiTimer -= dt;

        if (ai == "chase" && distance < sight) { wx = dx; wy = dy; }
        else if (ai == "flee" && distance < sight) { wx = -dx; wy = -dy; }
        else if (ai == "follow" && distance > TileSize * 1.5) { wx = dx; wy = dy; }
        else if (ai == "patrol")
        {
            var points = e.Def.All("patrol").SelectMany(TxlGameText.Words).ToList();
            if (points.Count > 0 && TxlGameText.Pair(points[e.PatrolIndex % points.Count], out var px, out var py))
            {
                wx = (px + 0.5) * TileSize - e.X; wy = (py + 0.5) * TileSize - e.Y;
                if (wx * wx + wy * wy < 16 || e.AiTimer < -6) { e.PatrolIndex++; e.AiTimer = 0; wx = wy = 0; }
            }
            factor = 0.7;
        }
        else if (ai is "wander" or "chase" or "flee")
        {
            if (e.AiTimer <= 0)
            {
                e.AiTimer = 1 + random.NextDouble() * 2;
                var home = Math.Abs(e.AiX - e.X) + Math.Abs(e.AiY - e.Y) > TileSize * 4;
                var angle = random.NextDouble() * Math.PI * 2;
                e.VX = home ? Math.Sign(e.AiX - e.X) : random.NextDouble() < 0.4 ? 0 : Math.Cos(angle);
                e.VY = home ? Math.Sign(e.AiY - e.Y) : random.NextDouble() < 0.4 ? 0 : Math.Sin(angle);
                e.VX *= e.Speed * 0.5; e.VY *= e.Speed * 0.5;
            }
            if (Math.Abs(e.VX) + Math.Abs(e.VY) > 5) e.Facing = FacingOf(e.VX, e.VY, false);
            return;
        }

        if (e.HurtTimer > 0.1) { e.VX *= Math.Max(0, 1 - 6 * dt); e.VY *= Math.Max(0, 1 - 6 * dt); return; } // knocked back
        var length = Math.Sqrt(wx * wx + wy * wy);
        if (length > 1) { wx /= length; wy /= length; e.Facing = FacingOf(wx, wy, false); }
        else wx = wy = 0;
        e.VX = wx * e.Speed * factor;
        if (!Map.SideView) e.VY = wy * e.Speed * factor;

        // Hostile creatures hurt the player on contact.
        if (e.Hostile && e.Cooldown <= 0 && Overlaps(e, Player, 3))
        {
            e.Cooldown = e.Def.Number("cooldown", 1); e.AttackTimer = 0.2;
            Damage(Player, e.Attack, e);
        }
    }

    // ----- physics and collision ---------------------------------------------------------------------------------

    private void Move(TxlEntity e, double dt)
    {
        if (Map.SideView && e.Def.Flag("gravity", true)) e.VY = Math.Min(900, e.VY + Map.Gravity * dt);
        e.OnGround = false;
        Axis(e, e.VX * dt, 0);
        Axis(e, 0, e.VY * dt);
    }

    private void Axis(TxlEntity e, double dx, double dy)
    {
        var distance = Math.Abs(dx + dy);
        var steps = Math.Max(1, (int)Math.Ceiling(distance / 4));
        for (var i = 0; i < steps; i++)
        {
            var nx = e.X + dx / steps; var ny = e.Y + dy / steps;
            if (Blocked(e, nx, ny, out var other))
            {
                if (e == Player && other is { Pushable: true })
                {
                    var px = other.X + dx / steps; var py = other.Y + dy / steps;
                    if (!Blocked(other, px, py, out _)) { other.X = px; other.Y = py; return; }
                }
                if (dy > 0) e.OnGround = true;
                if (dx != 0) e.VX = 0; else e.VY = 0;
                return;
            }
            e.X = nx; e.Y = ny;
        }
    }

    private bool Blocked(TxlEntity e, double x, double y, out TxlEntity? other)
    {
        other = null;
        double left = x - e.W / 2.0, right = x + e.W / 2.0 - 0.01, top = y - e.H / 2.0, bottom = y + e.H / 2.0 - 0.01;
        if (left < 0 || top < 0 || right >= Map.Width * TileSize || bottom >= Map.Height * TileSize) return true;
        for (var ty = (int)(top / TileSize); ty <= (int)(bottom / TileSize); ty++)
            for (var tx = (int)(left / TileSize); tx <= (int)(right / TileSize); tx++)
                if (SolidTile(tx, ty)) return true;
        foreach (var thing in Fixtures())
            if (thing.Solid && right > thing.X * TileSize && left < (thing.X + thing.W) * TileSize && bottom > thing.Y * TileSize && top < (thing.Y + thing.H) * TileSize) return true;
        if (!e.Solid) return false;
        foreach (var o in Entities)
        {
            if (o == e || !o.Solid) continue;
            // Hostile creatures may touch the player so that contact damage works.
            if ((e.Hostile && o == Player) || (o.Hostile && e == Player)) continue;
            if (Math.Abs(o.X - x) * 2 >= o.W + e.W || Math.Abs(o.Y - y) * 2 >= o.H + e.H) continue;
            if (Math.Abs(o.X - e.X) * 2 < o.W + e.W && Math.Abs(o.Y - e.Y) * 2 < o.H + e.H) continue; // already overlapping: let them separate
            other = o; return true;
        }
        return false;
    }

    public bool SolidTile(int x, int y)
    {
        foreach (var layer in Map.Layers)
        {
            var id = layer.Get(x, y);
            if (id == 0) continue;
            if (Tiles.Tiles[id].Solid || layer.Name.Equals("collision", StringComparison.OrdinalIgnoreCase)) return true;
        }
        return false;
    }

    private TxlTile? GroundTile(TxlEntity e)
    {
        var tx = (int)(e.X / TileSize); var ty = (int)((e.Y + (Map.SideView ? e.H / 2.0 + 1 : e.H / 4.0)) / TileSize);
        for (var i = Map.Layers.Count - 1; i >= 0; i--)
        {
            var id = Map.Layers[i].Get(tx, ty);
            if (id != 0 && !Map.Layers[i].Name.Equals("collision", StringComparison.OrdinalIgnoreCase)) return Tiles.Tiles[id];
        }
        return null;
    }

    private static bool Overlaps(TxlEntity a, TxlEntity b, double margin)
        => Math.Abs(a.X - b.X) * 2 < a.W + b.W + margin * 2 && Math.Abs(a.Y - b.Y) * 2 < a.H + b.H + margin * 2;

    // ----- combat ------------------------------------------------------------------------------------------------

    private void Swing(TxlEntity attacker)
    {
        attacker.Cooldown = attacker.Def.Number("cooldown", 0.35); attacker.AttackTimer = 0.2;
        var (dx, dy) = Direction(attacker.Facing);
        var reach = attacker.Def.Number("range", 1) * TileSize * 0.75;
        var cx = attacker.X + dx * reach; var cy = attacker.Y + dy * reach;
        Sound("swing");
        Emit("slash", cx, cy);
        foreach (var target in Entities.ToList())
            if (target != attacker && target.Hostile && Math.Abs(target.X - cx) < reach * 0.8 + target.W / 2.0 && Math.Abs(target.Y - cy) < reach * 0.8 + target.H / 2.0)
                Damage(target, attacker.Attack + EquipmentBonus("attack"), attacker);
    }

    public void Damage(TxlEntity target, double amount, TxlEntity? source)
    {
        if (!target.Alive || target.Def.Flag("invincible") || (target == Player && target.HurtTimer > 0)) return;
        var defense = target.Defense + (target == Player ? EquipmentBonus("defense") : 0);
        var dealt = Math.Max(1, amount - defense);
        target.Health = Math.Max(0, target.Health - dealt);
        target.HurtTimer = target == Player ? 0.8 : 0.3;
        if (source is not null)
        {
            var dx = target.X - source.X; var dy = target.Y - source.Y; var length = Math.Max(1, Math.Sqrt(dx * dx + dy * dy));
            var force = source.Def.Number("knockback", 180);
            target.VX = dx / length * force; target.VY = dy / length * force;
        }
        Floats.Add(new TxlFloatText { X = target.X, Y = target.Y - target.H, Life = 0.8, Text = ((int)Math.Round(dealt)).ToString(CultureInfo.InvariantCulture), Color = target == Player ? 0xFFFF5555 : 0xFFFFE066 });
        Emit("hit", target.X, target.Y);
        Sound(target == Player ? "hurt" : "hit");
        if (target == Player) shake = 0.25;
        if (!target.Alive && target != Player) Defeat(target);
    }

    private void Defeat(TxlEntity target)
    {
        Entities.Remove(target);
        Emit("smoke", target.X, target.Y);
        if (!target.Def.Flag("respawn", true)) Flags["gone:" + Map.Name + ":" + target.Id] = "true";
        foreach (var drop in target.Def.All("drop"))
        {
            var words = TxlGameText.Words(drop);
            if (words.Length > 0) Give(words[0], words.Length > 1 ? (int)TxlGameText.Number(words[1], 1) : 1);
        }
        AddXp((int)target.Def.Number("xp", 10));
        Progress("defeat", target.Def.Name, 1);
        if (target.Def.Script("onDefeat") is { } script) Run(script);
    }

    private void UseAbility(TxlThing def)
    {
        var cost = def.Number("stamina", 20);
        if (Player.Stamina < cost || cooldowns.GetValueOrDefault(def.Name) > Clock) return;
        Player.Stamina -= cost; cooldowns[def.Name] = Clock + def.Number("cooldown", 1);
        var power = def.Number("power", 1);
        switch (def.Text("type", "spin"))
        {
            case "dash":
                var (dx, dy) = Direction(Player.Facing);
                Player.VX = dx * 520 * power; Player.VY = dy * 520 * power; Player.HurtTimer = Math.Max(Player.HurtTimer, 0.12);
                Emit("dust", Player.X, Player.Y, 12); Sound("swing"); break;
            case "heal":
                Player.Health = Math.Min(Player.MaxHealth, Player.Health + 30 * power); Emit("sparkle", Player.X, Player.Y); Sound("pickup"); break;
            default: // spin: hits everything around the player
                Emit("magic", Player.X, Player.Y, 30); Sound("magic"); Player.AttackTimer = 0.25;
                foreach (var target in Entities.Where(t => t.Hostile && Math.Abs(t.X - Player.X) < TileSize * 2 && Math.Abs(t.Y - Player.Y) < TileSize * 2).ToList())
                    Damage(target, (Player.Attack + EquipmentBonus("attack")) * power, Player);
                break;
        }
        if (def.Script("use") is { } script) Run(script);
    }

    // ----- particles, floating text, weather ---------------------------------------------------------------------

    public void Emit(string effect, double x, double y, int count = 0)
    {
        var def = Definition.Find("effect", effect);
        var (color, number, speed, life, size, gravity, glow) = effect switch
        {
            "dust" => (0xB0C9B28Au, 5, 25.0, 0.4, 2, -10.0, false),
            "hit" => (0xFFFFE066u, 10, 110.0, 0.3, 2, 0.0, true),
            "slash" => (0xE0FFFFFFu, 8, 70.0, 0.15, 2, 0.0, false),
            "smoke" => (0xA0888888u, 16, 40.0, 0.8, 3, -30.0, false),
            "magic" => (0xFFB07CFFu, 24, 90.0, 0.8, 3, 0.0, true),
            "leaves" => (0xFF6FAE45u, 8, 40.0, 1.5, 2, 30.0, false),
            "splash" => (0xFFBFE6FFu, 10, 60.0, 0.5, 2, 180.0, false),
            "fire" => (0xFFFF8A30u, 20, 35.0, 0.7, 3, -90.0, true),
            _ => (0xFFFFFFA0u, 14, 55.0, 0.7, 2, -20.0, true)
        };
        if (def is not null)
        {
            color = TxlColor.Parse(def.Get("color"), color); number = (int)def.Number("count", number); speed = def.Number("speed", speed);
            life = def.Number("life", life); size = (int)def.Number("size", size); gravity = def.Number("gravity", gravity); glow = def.Flag("glow", glow);
        }
        if (count > 0) number = count;
        for (var i = 0; i < number && Particles.Count < 1500; i++)
        {
            var angle = random.NextDouble() * Math.PI * 2; var v = speed * (0.3 + random.NextDouble() * 0.7);
            var l = life * (0.6 + random.NextDouble() * 0.4);
            Particles.Add(new TxlParticle { X = x, Y = y, VX = Math.Cos(angle) * v, VY = Math.Sin(angle) * v, Life = l, MaxLife = l, Color = color, Size = size, Gravity = gravity, Glow = glow });
        }
    }

    private void UpdateEffects(double dt)
    {
        shake = Math.Max(0, shake - dt);
        messageTime = Math.Max(0, messageTime - dt);
        foreach (var p in Particles) { p.Life -= dt; p.VY += p.Gravity * dt; p.X += p.VX * dt; p.Y += p.VY * dt; }
        Particles.RemoveAll(p => p.Life <= 0);
        foreach (var f in Floats) { f.Life -= dt; f.Y -= 24 * dt; }
        Floats.RemoveAll(f => f.Life <= 0);
        lightning = Math.Max(0, lightning - dt);
        if (Weather == "storm" && random.NextDouble() < dt * 0.15) { lightning = 0.15; Sound("thunder"); }
    }

    // ----- camera ------------------------------------------------------------------------------------------------

    private (double X, double Y) CameraTarget()
    {
        double x = Player.X - ViewWidth / 2.0, y = Player.Y - ViewHeight / 2.0;
        double minX = 0, minY = 0, width = Map.Width * TileSize, height = Map.Height * TileSize;
        if (Map.RoomWidth > 0 && Map.RoomHeight > 0)
        {
            // Zelda style rooms: the camera stays inside the room the player is in.
            double rw = Map.RoomWidth * TileSize, rh = Map.RoomHeight * TileSize;
            minX = Math.Floor(Player.X / rw) * rw; minY = Math.Floor(Player.Y / rh) * rh; width = rw; height = rh;
        }
        x = width <= ViewWidth ? minX - (ViewWidth - width) / 2 : Math.Clamp(x, minX, minX + width - ViewWidth);
        y = height <= ViewHeight ? minY - (ViewHeight - height) / 2 : Math.Clamp(y, minY, minY + height - ViewHeight);
        return (x, y);
    }

    private void SnapCamera() => (CameraX, CameraY) = CameraTarget();

    private void UpdateCamera(double dt)
    {
        var (x, y) = CameraTarget();
        if (settings.Text("camera").Equals("fixed", StringComparison.OrdinalIgnoreCase)) return;
        var follow = Math.Min(1, dt * 8);
        CameraX += (x - CameraX) * follow; CameraY += (y - CameraY) * follow;
    }

    // ----- audio -------------------------------------------------------------------------------------------------

    public void Sound(string name)
    {
        var def = Definition.Find("sound", name);
        host.PlaySound(def?.Get("file") ?? name, SoundVolume * (def?.Number("volume", 1) ?? 1));
    }

    public void SetVolume(string channel, double value)
    {
        value = Math.Clamp(value, 0, 1);
        if (channel == "music") { MusicVolume = value; host.PlayMusic(music, value); }
        else SoundVolume = value;
    }
}
