using Txl;
using TxlRuntime;

sealed class FakeGameHost : ITxlGameHost
{
    public string Root = "";
    public readonly Dictionary<int, string> Saves = new();
    public readonly List<string> Sounds = new(), Routines = new();
    public byte[]? ReadAsset(string path) => File.Exists(Path.Combine(Root, path)) ? File.ReadAllBytes(Path.Combine(Root, path)) : null;
    public TxlSprite? LoadImage(string path) => null;
    public void PlaySound(string nameOrPath, double volume) => Sounds.Add(nameOrPath);
    public void PlayMusic(string? path, double volume) { }
    public string? ReadSave(int slot) => Saves.GetValueOrDefault(slot);
    public void WriteSave(int slot, string json) => Saves[slot] = json;
    public void RunRoutine(string name) => Routines.Add(name);
    public void Quit() { }
}

static class GameTests
{
    private static string ExampleRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && !Directory.Exists(Path.Combine(dir.FullName, "Examples", "Adventure"))) dir = dir.Parent;
        return Path.Combine(dir!.FullName, "Examples", "Adventure");
    }

    private static (TxlGame Game, FakeGameHost Host) Adventure()
    {
        var root = ExampleRoot();
        Parser.ResetCatalogs();
        foreach (var file in new[] { "main.txl", "world.txl" })
        {
            var parsed = Parser.ParseAdditionalPage(File.ReadAllText(Path.Combine(root, file)), file);
            Check(parsed.Diagnostics.All(d => d.Severity != Severity.Error), string.Join("; ", parsed.Diagnostics.Select(d => d.Message)));
        }
        var problems = GameParser.Validate(root);
        Check(problems.Count == 0, string.Join("; ", problems.Select(d => d.Message)));
        var host = new FakeGameHost { Root = root };
        var game = new TxlGame(TxlGameDefinition.FromJson(GameCatalog.Definition.ToJson()), host);
        game.Execute("resume", "");
        return (game, host);
    }

    private static void Check(bool ok, string message) { if (!ok) throw new Exception(message); }

    private static void Run(TxlGame game, double seconds, params TxlButton[] held)
    {
        var input = new TxlInput();
        foreach (var b in held) input.Set(b, true);
        for (var t = 0.0; t < seconds; t += 1.0 / 60) game.Update(input, 1.0 / 60);
    }

    private static void Press(TxlGame game, TxlButton button)
    {
        var input = new TxlInput(); input.Set(button, true); game.Update(input, 1.0 / 60);
    }

    private static void Goto(TxlGame game, string map, int x, int y) { game.EnterMap(map, x, y); }

    public static IEnumerable<(string, Action)> All()
    {
        yield return ("game: example parses, validates and renders every map", () =>
        {
            var (game, _) = Adventure();
            var surface = new TxlSurface(game.ViewWidth, game.ViewHeight);
            foreach (var map in new[] { "village", "forest", "dungeon", "house" }) { Goto(game, map, 3, 5); Run(game, 0.2); game.Render(surface); }
            Check(surface.Pixels.Distinct().Count() > 3, "nothing drawn");
        });
        yield return ("game: movement uses deltaTime and walls block", () =>
        {
            var (game, _) = Adventure();
            var start = game.Player.X;
            Run(game, 0.5, TxlButton.Right);
            var moved = game.Player.X - start;
            Check(moved > 35 && moved < 75, "moved " + moved);
            Goto(game, "village", 1, 2);
            Run(game, 2, TxlButton.Left);
            Check(game.Player.X > 32, "walked into the tree border");
        });
        yield return ("game: dialogue choices start a quest and give equipment", () =>
        {
            var (game, _) = Adventure();
            game.Talk("greeting");
            Check(game.Screen is { Options.Count: 2 }, "no choices");
            Press(game, TxlButton.Interact);
            Check(game.Quests.ContainsKey("findTheKey") && game.Count("sword") == 1 && game.EquipmentBonus("attack") == 10, "quest or sword missing");
            Press(game, TxlButton.Interact);
            Check(game.Screen is null, "dialogue stays open");
        });
        yield return ("game: chest loot completes the quest, rewards XP and unlocks the locked door", () =>
        {
            var (game, _) = Adventure();
            game.StartQuest("findTheKey");
            Goto(game, "forest", 11, 1);
            Run(game, 1, TxlButton.Up);
            Check(game.Map.Name == "forest", "locked door opened without key");
            Goto(game, "forest", 20, 13);
            game.Entities.RemoveAll(e => e != game.Player);
            Press(game, TxlButton.Up);
            Goto(game, "forest", 20, 13);
            game.Player.Facing = 3; game.Interact();
            Check(game.Quests["findTheKey"].Status == "done" && game.Quests.ContainsKey("theCrown"), "quest not complete");
            Check(game.Level == 2 && game.Abilities.Contains("spin") && game.Count("coin") == 50, "no progression");
            Goto(game, "forest", 11, 1);
            Run(game, 1.5, TxlButton.Up);
            Check(game.Map.Name == "dungeon" && game.Count("forestKey") == 0, "door did not use the key: " + game.Map.Name);
        });
        yield return ("game: combat defeats enemies and enemies hurt the player", () =>
        {
            var (game, _) = Adventure();
            Goto(game, "forest", 8, 6);
            var slime = game.Entities.First(e => e.Def.Name == "slime");
            Run(game, 1.5);
            Check(game.Player.Health < game.Player.MaxHealth, "slime never attacked");
            for (var i = 0; i < 20 && game.Entities.Contains(slime); i++)
            {
                game.Player.Health = game.Player.MaxHealth;
                game.Player.X = slime.X; game.Player.Y = slime.Y - 26; game.Player.Facing = 0;
                Press(game, TxlButton.Attack); Run(game, 0.4);
            }
            Check(!game.Entities.Contains(slime) && game.Xp > 0, "slime survived");
        });
        yield return ("game: pushing the crate onto the plate opens the gate", () =>
        {
            var (game, _) = Adventure();
            Goto(game, "dungeon", 5, 6);
            Run(game, 3, TxlButton.Right);
            Check(game.Flags.ContainsKey("removed:gate"), "gate still closed; crate at " + game.Entities.First(e => e.Def.Name == "crate").X);
        });
        yield return ("game: doors, Tiled interior and save slots", () =>
        {
            var (game, host) = Adventure();
            Goto(game, "village", 7, 7);
            Run(game, 1, TxlButton.Up);
            Check(game.Map.Name == "house", "did not enter the house: " + game.Map.Name);
            game.Give("potion", 12);
            Check(game.Inventory.Count == 2, "stack limit ignored");
            game.SaveSlot(2);
            game.NewGame();
            Check(game.Count("potion") == 0, "new game kept items");
            Check(game.LoadSlot(2) && game.Map.Name == "house" && game.Count("potion") == 12, "load failed");
            Check(!game.LoadSlot(3), "empty slot loaded");
            Run(game, 1.5, TxlButton.Down);
            Check(game.Map.Name == "village", "Tiled door object did not lead out: " + game.Map.Name);
        });
        yield return ("game: night, side-view gravity, chunks and bad input are handled", () =>
        {
            var def = """
                game = g (
                  start = m
                  time = 1
                )
                player = p (
                  at = m 2,2
                )
                map = m (
                  size = 2000x2000
                  view = side
                  rect = ground brick 0,6 10x1
                )
                """;
            Parser.ResetCatalogs();
            var parsed = Parser.ParseAdditionalPage(def, "main.txl");
            Check(parsed.Diagnostics.Count == 0 && GameParser.Validate(".").Count == 0, "side view game invalid");
            var game = new TxlGame(GameCatalog.Definition, new FakeGameHost());
            Run(game, 2);
            Check(game.Player.OnGround && game.Player.Y < 6 * 32, "player fell through: " + game.Player.Y);
            Press(game, TxlButton.Jump); Run(game, 0.15);
            Check(!game.Player.OnGround, "no jump");
            Check(game.Darkness > 0.5 && game.Map.Layers[0].ChunkCount == 1, "night or chunking wrong");
            Parser.ResetCatalogs();
            var bad = Parser.ParseAdditionalPage("game = g (\n  start = nowhere\n  colour = 1\n)\nchest = c (\n  loot = ghost\n)", "main.txl");
            Check(bad.Diagnostics.Any(d => d.Message.Contains("colour")), "typo accepted");
            Check(GameParser.Validate(".").Count >= 3, "missing references accepted");
            Parser.ResetCatalogs();
        });
        yield return ("game: GAME.md examples parse", () =>
        {
            var text = File.ReadAllText(Path.Combine(ExampleRoot(), "..", "..", "Documentation", "GAME.md")).Replace("\r", "");
            var options = System.Text.RegularExpressions.RegexOptions.Singleline | System.Text.RegularExpressions.RegexOptions.Multiline;
            foreach (System.Text.RegularExpressions.Match m in System.Text.RegularExpressions.Regex.Matches(text, @"^```txl\n(.*?)^```", options))
            {
                Parser.ResetCatalogs();
                var errors = Parser.ParseAdditionalPage(m.Groups[1].Value, "doc.txl").Diagnostics.Where(d => d.Severity == Severity.Error).ToList();
                Check(errors.Count == 0, errors.FirstOrDefault()?.Message ?? "");
            }
            Parser.ResetCatalogs();
        });
        yield return ("game: normal TXL after game blocks keeps its line numbers", () =>
        {
            Parser.ResetCatalogs();
            var parsed = Parser.ParseAdditionalPage("item = a (\n  name = A\n)\nnonsense!!", "main.txl");
            Check(parsed.Diagnostics.Any(d => d.Line == 4), "line numbers moved");
            Parser.ResetCatalogs();
        });
        yield return ("game: generated app embeds the game and its view", () =>
        {
            var (_, _) = Adventure();
            var info = ProjectValidator.Validate(ExampleRoot()).Info!;
            var ast = new ProgramAst(new List<Node>());
            var code = WpfEmitter.Emit(info, ast, ExampleRoot());
            Check(code.Contains("new TxlGameView(") && code.Contains("MakeElement(\"canvas\""), "canvas missing");
            Check(WpfEmitter.SupportFiles(false, true).Any(f => f.Name == "TxlGame.Windows.cs"), "view not shipped");
            Check(!WpfEmitter.SupportFiles().Any(f => f.Name == "TxlGame.Windows.cs"), "view shipped without a game");
            Parser.ResetCatalogs();
        });
    }
}
