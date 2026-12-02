# TXL Async Network — async/await, background workers and sockets (all on localhost).
#
# Click "Start demo" first: it starts a local TCP echo server and a background worker.
# Everything runs off the UI thread, so the window never freezes.

style (
  main:
    font = Segoe UI
    background = #0F172A
    color = #E2E8F0
    size = 15
  button:
    background = #2563EB
    color = #FFFFFF
    weight = bold
    padding = 10
    margin = 5
  card:
    background = #1E293B
    margin = 8
)

state = log:
state = serverPort:0
state = ticks:0
state = reply:
state = status:Not started

# Any uncaught failure in a background task or worker ends up here instead of being lost.
onerror = report

async = report(message, source) (
  append = log,[error in ${source}] ${message} ·
)

# A TCP server handler: runs once per connection, in its own task.
async = echo(conn, remote) (
  try (
    while = true (
      tcpReadLine = conn,line
      tcpSendLine = conn,echo: ${line}
    )
  ) catch = ignored (
    # The client hung up; that is the normal way a connection ends.
  ) finally (
    tcpClose = conn
  )
)

# A tick that the worker repeats every second, off the UI thread.
async = tick() (
  math = add,${ticks},1,ticks
)

# An async routine that talks to the echo server and returns the reply.
# Connection names are global, so every call gets its own name (the second parameter) and always closes it.
async = askServer(text, name) (
  let = answer,
  try (
    tcpConnect = ${name},127.0.0.1,${serverPort},3000
    tcpSendLine = ${name},${text}
    tcpReadLine = ${name},answer,3000
  ) finally (
    tcpClose = ${name}
  )
  return = ${answer}
)

async = startDemo() (
  tcpListen = server,0,echo
  tcpPort = server,serverPort
  workerEvery = clock,1000,tick()
  set = status,Echo server on port ${serverPort} and worker running
  append = log,started echo server on 127.0.0.1:${serverPort} ·
)

async = sendHello() (
  try (
    timeout = 5000 (
      await = askServer(Hello from TXL, single) into answer
      set = reply,${answer}
      append = log,server answered: ${answer} ·
    )
  ) catch = problem (
    append = log,request failed: ${problem} ·
  )
)

# Three requests at the same time; awaitAll waits for all of them.
async = sendThree() (
  start = askServer(one, conn1) as a
  start = askServer(two, conn2) as b
  start = askServer(three, conn3) as c
  awaitAll = a,b,c
  await = a into ra
  await = b into rb
  await = c into rc
  append = log,parallel replies: ${ra} | ${rb} | ${rc} ·
)

async = stopDemo() (
  workerStop = clock
  tcpStop = server
  set = status,Stopped
  append = log,stopped ·
)

group = card (
  layout = vertical
  text.headline = Async, workers and sockets
  text = Status:
  text = Not started
  bind = status
  text = Worker ticks (updated once a second from a background worker):
  text = 0
  bind = ticks
)

group = card (
  layout = horizontal
  button = Start demo
  action = startDemo()
  button = Send one request
  action = sendHello()
  button = Send three at once
  action = sendThree()
  button = Stop demo
  action = stopDemo()
)

group = card (
  layout = vertical
  text = Last reply from the server:
  text = -
  bind = reply
  text = Log:
  text = Nothing yet
  bind = log
)
