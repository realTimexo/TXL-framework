# TXL 2D games

TXL stays a language for Windows apps. A game is a few extra blocks, written like everything else: `kind = name (` with `name = value` lines.
The engine is C# inside the runtime (own pixel renderer, no extra packages). `Examples/Adventure` is a complete game.

## Smallest game

```txl
game = demo (
  start = field
)
player = hero (
  at = field 3,3
)
map = field (
  size = 20x12
  fill = ground grass
  rect = objects tree 8,4 3x2
)
```

The game fills the start page. To mix it with normal controls, place `canvas = demo` where you want it.
Positions are in tiles: `mapName x,y`. Paths are relative to the project folder.

## Controls

| Action | Keyboard | Controller |
|---|---|---|
| Move | WASD, arrows | stick, D-pad |
| Run | Shift | B |
| Attack | J, X, Ctrl | X |
| Talk, open, confirm | E, Enter | A |
| Jump (side view) | Space | Y |
| Inventory | I, Tab | Back |
| Pause, save, load, volume | Esc, P | Start |
| Abilities 1-3 | 1/K, 2/L, 3 | LB, RB |

## Blocks

| Block | Properties |
|---|---|
| `game` (or `world`) | `start`/`startMap`, `player`, `title`, `size` (pixels drawn, default 480x270), `tileSize`, `camera` (`follow`, `fixed`), `music`, `musicVolume`, `soundVolume`, `saveSlots`, `time` (0-24), `dayLength` (seconds per day, 0 = stands still), `xpPerLevel`, `hud` |
| `map` | `size`, `layer`, `fill`, `rect`, `put`, `door`, `tiled`, `tileset`, `columns`, `music`, `weather` (`rain`, `snow`, `storm`, `fog`, `leaves`), `dark`, `rooms` (camera locks per room), `view = side`, `gravity`, `background` |
| `tile` | `char`, `color`, `index`, `frames`, `fps`, `solid`, `kind`, `speed`, `slippery`, `sway`, `shadow`, `light`, `damage` |
| `player`, `npc`, `enemy`, `entity` | `at` (repeat for several), `sprite`, `size`, `animation`, `speed`, `run`, `controller`, `directions` (4/8), `health`, `stamina`, `attack`, `defense`, `range`, `cooldown`, `knockback`, `ai` (`idle`, `wander`, `chase`, `patrol`, `flee`, `follow`), `patrol`, `sight`, `xp`, `drop`, `respawn`, `talk`, `weapon`, `light`, `color`, `collision`, `pushable`, `invincible`, `gravity`, `jump`; scripts `interact`, `onDefeat` |
| `item` | `name`, `slot` (makes it equipment), `attack`, `defense`, `speed`, `light`, `stack`, `heal`, `stamina`; script `use` |
| `quest` | `title`, `description`, `objective`, `reward` (XP), `give`, `next`, `status = active`; script `onComplete` |
| `dialogue` | `say`, `choice = text -> node`, `node = name (` |
| `chest` | `at`, `loot = item count`, `needs = item`, `sprite`, `color`; script `onOpen` |
| `trigger` | `at`, `size`, `look` (`switch`, `plate`, `gate`, `sign`), `solid`, `once`, `needs`; scripts `onStep`, `onUse` |
| `menu` | `title`, `text`, `option = Label -> command` |
| `ability` | `name`, `level` (unlocks at), `key` (1-3), `type` (`spin`, `dash`, `heal`), `stamina`, `cooldown`, `power`; script `use` |
| `effect` | particle effect: `color`, `count`, `speed`, `life`, `size`, `gravity`, `glow` |
| `sound` | `file`, `volume` |

Built-in effects: `dust hit slash smoke magic leaves splash fire sparkle`.
Built-in sounds (no files needed): `hit hurt swing pickup chest door locked jump magic quest levelup thunder`.
Music has no built-in track: use `music = assets/theme.mp3`.

## Maps

Draw rows with characters, or use `fill`, `rect` and `put`:

```txl
map = village (
  size = 8x4
  layer = ground (
    ........
    ..~~....
    ::::::::
    ........
  )
  rect = objects tree 0,0 8x1
  put = objects rock 5,1
  door = 7,2 -> cave 1,1 needs smallKey
)
```

Built-in tiles: `.` grass, `~` water, `,` sand, `:` path, `T` tree, `*` bush, `f` flower, `o` rock, `W` wall, `R` roof,
`D` doorway, `_` floor, `=` stone floor, `#` brick wall, `!` torch, `i` ice, `m` mud, `L` lava, `-` empty.

- Layers draw in order. A layer named `collision` is invisible and solid; `decorations` or `above` draws over characters.
- Large worlds are stored in 16x16 chunks; only the visible area is drawn and only nearby characters are updated.
- **Tiled import:** `tiled = assets/house.tmj` (orthogonal, JSON; embedded or `.tsj` tilesets; finite or infinite).
  Tile properties `solid`, `kind`, `speed`, `slippery`, `sway`, `light`, `damage` and tile animations are read.
  Objects with class `door` (properties `to = village 7,7`, `needs`), `entity`, `chest` or `trigger` (object name = TXL block name) are placed.

## Sprites

PNG sheets. Frames are `size` large, numbered left to right. With 4 or more rows, the rows are directions: down, left, right, up (then the 4 diagonals).

```txl
entity = hero (
  sprite = assets/hero.png
  size = 32x32
  controller = keyboard
  animation = idle 0
  animation = walk 1-4 8
  animation = attack 5-7 14
)
```

Without `sprite`, a built-in character is drawn.

## Scripts

Used in `dialogue`, `interact`, `onDefeat`, `onOpen`, `onStep`, `onUse`, `onComplete`, `use`:

`say = Name: text` · `choice` · `goto = node` · `end` · `if = condition (` ... `) else (` · `give = item, n` · `take` · `equip` ·
`quest = name` · `complete` · `xp` · `heal` · `damage` · `set = flag, value` · `add = flag, n` · `teleport = map x,y` ·
`spawn = enemy, x, y` · `remove = name` · `open = triggerName` · `close` · `unlock = ability` · `sound` · `music` · `effect` ·
`weather` · `time` · `shake` · `fade` · `message` · `menu` · `volume = music, 0.5` · `save = slot` · `load = slot` ·
`run = asyncRoutine` · `resume` · `newGame` · `quit`

Conditions: `has(item)`, `done(quest)`, `active(quest)`, `equipped(item)`, flags and values (`level`, `health`, `time`, item counts):
`if = has(key) && level >= 2 (`. In texts, `{coin}` inserts a value.

## Using the game from TXL

`gameSave = 1` · `gameLoad = 1` · `gamePause` · `gameResume` · `gameRun = give, potion, 2` · `gameGet = level, levelState`.
A game script calls TXL with `run = routineName`.

`txl --check` reports unknown names, bad positions, unknown properties and broken maps.

## Limits

- No visual map editor; use Tiled or text rows. TMX (XML) maps must be saved as JSON.
- One game per project. The key bindings are fixed.
