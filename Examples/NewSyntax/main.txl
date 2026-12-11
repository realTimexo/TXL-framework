# Advanced power. Simple syntax.

theme = dark (
  background = #111827
  card = #1f2937
  text = #f9fafb
  accent = #38bdf8
)
theme = light (
  background = #f3f4f6
  card = #ffffff
  text = #111827
  accent = #0369a1
)

style (
  main (
    color = @text
    size = 16
  )
  hero (
    background = linear(135, @accent, #7c3aed)
    padding = 18
    radius = 12
  )
  card (
    background = @card
    padding = 14
    radius = 10
  )
)

state = count: 0
state = isAdmin: false
state = name: Anna
state = eventLog: []
state = q: 0
state = r: 0
state = newLog: 
state = price: 4
state = qty: 3
computed = total: price * qty

function = divide(a, b) (
  return = floor(a / b), a - floor(a / b) * b
)

async = shared(n) (
  repeat = n (
    sharedAdd = hits, 1
  )
)

async = runShared() (
  start = shared(100) as a
  start = shared(100) as b
  awaitAll = a, b
  sharedGet = hits, count
)

modal = rename (
  title = Rename
  width = 360
  text = Current name: {name}
  input = Name (bind = name)
  button = Done
  action = closeModal()
)

async = addLog() (
  count += 1
  newLog = Clicked {count} times
  eventLog += newLog
)
async = becomeAdmin() (
  isAdmin = true
)
async = logout() (
  isAdmin = false
)
async = divide7() (
  q, r = divide(17, 5)
  newLog = 17 / 5 = {q} remainder {r}
  eventLog += newLog
)

group = hero (
  text.headline1 = Hello {name}!
  text = Count: {count}   ·   Theme: {theme}
)
group = card (
  layout = responsive(700)
  button = Count up
  action = addLog()
  button = Become admin
  action = becomeAdmin()
  button = Log out
  action = logout()
  button = 17 ÷ 5
  action = divide7()
  button = Shared counter
  action = runShared()
  button = Switch theme
  action = toggleTheme()
  button = Rename
  action = showModal(rename)
)

if = isAdmin = true (
  text = Willkommen Admin!
) else (
  text = Kein Zugriff
)

text = Total: {total} (price {price} × qty {qty})
text = Log: {eventLog}
