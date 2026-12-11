# The Lost Key - a small top-down RPG written completely in TXL.
# Move: WASD/arrows  Run: Shift  Attack: J  Talk/open: E  Inventory: I  Pause/save: Esc  Abilities: 1 2
import = world

game = adventure (
  title = The Lost Key
  size = 480x270
  tileSize = 32
  start = title
  player = hero
  camera = follow
  saveSlots = 3
  time = 17
  dayLength = 600
  xpPerLevel = 60
)

menu = title (
  title = The Lost Key
  text = A tiny adventure made with TXL.
  option = Start -> resume
  option = Continue (slot 1) -> load 1
  option = Quit -> quit
)

entity = hero (
  size = 32x32
  speed = 120
  run = 1.6
  controller = keyboard
  directions = 8
  health = 100
  stamina = 100
  attack = 8
  defense = 1
  at = village 8,9
)

npc = elder (
  size = 32x32
  at = village 12,7
  talk = greeting
  ai = idle
)

enemy = slime (
  size = 32x32
  health = 28
  attack = 12
  speed = 45
  ai = chase
  sight = 5
  xp = 25
  respawn = false
  at = forest 8,5
  at = forest 14,10
  at = forest 17,4
)

enemy = guardian (
  size = 48x48
  color = #8855cc
  health = 90
  attack = 20
  defense = 3
  speed = 38
  xp = 80
  light = 2
  respawn = false
  at = dungeon 22,5
  drop = crown 1
)

entity = crate (
  look = crate
  size = 32x32
  color = #a9793f
  pushable = true
  invincible = true
  at = dungeon 6,6
)

item = sword (
  name = Iron Sword
  slot = weapon
  attack = 10
  stack = 1
)
item = lantern (
  name = Lantern
  slot = tool
  light = 3
  stack = 1
)
item = potion (
  name = Potion
  heal = 40
  stack = 10
)
item = forestKey (
  name = Forest Key
  stack = 1
)
item = crown (
  name = Old Crown
  stack = 1
)
item = coin (
  name = Coin
  stack = 999
)

dialogue = greeting (
  if = done(findTheKey) (
    say = Elder: The old ruins are open to you now. Be careful in the dark.
    end
  )
  if = active(findTheKey) (
    say = Elder: The key is in a chest in the eastern forest.
    end
  )
  say = Elder: I lost the key to the old ruins. Will you find it?
  choice = I will find it. -> accept
  choice = Not right now. -> end

  node = accept (
    quest = findTheKey
    give = sword
    equip = sword
    give = potion, 2
    say = Elder: Take my old sword. Press J to swing it!
  )
)

quest = findTheKey (
  title = The Lost Key
  description = Find the key in the forest.
  objective = collect forestKey
  reward = 100
  status = inactive
  give = coin 50
  next = theCrown
)

quest = theCrown (
  title = The Old Crown
  description = Defeat the guardian of the ruins.
  objective = collect crown
  reward = 150
  status = inactive
  onComplete (
    effect = magic, 60
    message = You finished the adventure!
  )
)

ability = spin (
  name = Spin Attack
  level = 2
  key = 1
  type = spin
  stamina = 35
  power = 1
)
ability = dash (
  name = Dash
  level = 3
  key = 2
  type = dash
  stamina = 25
)

chest = homeChest (
  at = house 9,3
  loot = potion 1
  loot = lantern 1
)
chest = keyChest (
  at = forest 20,12
  loot = forestKey 1
)
chest = vault (
  at = dungeon 9,3
  loot = potion 2
  loot = coin 100
)

trigger = sign (
  at = village 17,9
  look = sign
  solid = true
  onUse (
    say = Sign: East - the forest. North of it - the old ruins.
  )
)

# Dungeon puzzle: push the crate onto the plate to open the gate.
trigger = plate (
  at = dungeon 9,6
  look = plate
  once = true
  onStep (
    open = gate
    message = Something opened...
    shake = 0.4
  )
)
trigger = gate (
  at = dungeon 15,5
  size = 1x2
  look = gate
  solid = true
)
