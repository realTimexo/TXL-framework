# TXL SelfTest — click "Run all tests". Every check shows PASS or FAIL below.
# It uses only your own machine (loopback sockets, files and a database in the app data folder).
# The last check needs internet and shows SKIP if you are offline.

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

state = report:
state = summary:Not run yet
state = passed:0
state = failed:0
state = running:false
state = t_flag:false

state = t_a:
state = t_list:[]
state = t_obj:{}
state = t_item:
state = t_file:
state = t_exists:
state = t_count:0
state = t_rows:
state = t_ticks:0
state = t_port:0
state = t_http:

onerror = onUnexpected

async = onUnexpected(message, source) (
  math = add,${failed},1,failed
  append = report,[FAIL] unexpected error in ${source}: ${message} ·
)

# ---------- helpers ----------

async = expect(name, actual, expected) (
  if = ${actual} == ${expected} (
    math = add,${passed},1,passed
    append = report,[PASS] ${name} ·
  ) else (
    math = add,${failed},1,failed
    append = report,[FAIL] ${name}: got "${actual}" but expected "${expected}" ·
  )
)

async = crash(name, message) (
  math = add,${failed},1,failed
  append = report,[FAIL] ${name} crashed: ${message} ·
)

# ---------- 1. plain state ----------

async = testState() (
  try (
    set = t_a,hello
    append = t_a," world"
    await = expect(set and append, ${t_a}, hello world)
    math = add,2,3,t_count
    await = expect(math add, ${t_count}, 5)
    toggle = t_flag
    await = expect(toggle, ${t_flag}, true)
    toggle = t_flag
    await = expect(toggle twice, ${t_flag}, false)
  ) catch = m (
    await = crash(state, ${m})
  )
)

# ---------- 2. JSON arrays and objects ----------

async = testCollections() (
  try (
    arrayAdd = t_list,one
    arrayAdd = t_list,two
    arrayGet = t_list,1,t_item
    await = expect(arrayAdd and arrayGet, ${t_item}, two)
    arrayRemove = t_list,0
    arrayGet = t_list,0,t_item
    await = expect(arrayRemove, ${t_item}, two)
    objectSet = t_obj,name,Ada
    objectGet = t_obj,name,t_item
    await = expect(objectSet and objectGet, ${t_item}, Ada)
  ) catch = m (
    await = crash(collections, ${m})
  )
)

# ---------- 3. files (asynchronous IO) ----------

async = testFiles() (
  try (
    fileWrite = selftest.txt,one
    fileAppend = selftest.txt,two
    fileRead = selftest.txt,t_file
    await = expect(fileWrite + fileAppend + fileRead, ${t_file}, onetwo)
    fileExists = selftest.txt,t_exists
    await = expect(fileExists true, ${t_exists}, true)
    fileDelete = selftest.txt
    fileExists = selftest.txt,t_exists
    await = expect(fileDelete, ${t_exists}, false)
  ) catch = m (
    await = crash(files, ${m})
  )
)

# ---------- 4. SQLite (named parameters, transactions, parallel writers) ----------

async = insertPerson(person) (
  dbExecute = selftest.db,"INSERT INTO people(name) VALUES ($name)",name,${person}
)

async = testDatabase() (
  try (
    dbExecute = selftest.db,DROP TABLE IF EXISTS people
    dbExecute = selftest.db,CREATE TABLE people (id INTEGER PRIMARY KEY, name TEXT)
    dbBegin = selftest.db
    dbExecute = selftest.db,"INSERT INTO people(name) VALUES ($name)",name,Ada
    dbCommit = selftest.db
    dbScalar = selftest.db,SELECT COUNT(*) FROM people,t_count
    await = expect(db insert + commit, ${t_count}, 1)
    dbBegin = selftest.db
    dbExecute = selftest.db,"INSERT INTO people(name) VALUES ($name)",name,Bob
    dbRollback = selftest.db
    dbScalar = selftest.db,SELECT COUNT(*) FROM people,t_count
    await = expect(db rollback undoes the insert, ${t_count}, 1)
    dbQuery = selftest.db,SELECT name FROM people,t_rows
    if = ${t_rows} contains Ada (
      math = add,${passed},1,passed
      append = report,[PASS] db query returns rows as JSON ·
    ) else (
      math = add,${failed},1,failed
      append = report,[FAIL] db query returned: ${t_rows} ·
    )
    start = insertPerson(Cy) as w1
    start = insertPerson(Di) as w2
    start = insertPerson(Ed) as w3
    awaitAll = w1,w2,w3
    dbScalar = selftest.db,SELECT COUNT(*) FROM people,t_count
    await = expect(three parallel db writers, ${t_count}, 4)
    dbExecute = selftest.db,"INSERT INTO people(name) VALUES ($name)",name,${t_a}
    dbScalar = selftest.db,"SELECT COUNT(*) FROM people WHERE name = $name",t_count,name,${t_a}
    await = expect(value is bound not spliced, ${t_count}, 1)
  ) catch = m (
    await = crash(database, ${m})
  )
)

# ---------- 5. async, tasks, errors ----------

async = slow(ms, tag) (
  delay = ${ms}
  return = ${tag}
)

async = fails() (
  throw = boom
)

async = testAsync() (
  try (
    await = slow(50, done) into r
    await = expect(await returns a value, ${r}, done)
    start = slow(200, a) as s1
    start = slow(200, b) as s2
    start = slow(200, c) as s3
    awaitAll = s1,s2,s3
    await = s2 into r2
    await = expect(start + awaitAll + await handle, ${r2}, b)
    start = slow(400, late) as fast1
    start = slow(20, quick) as fast2
    awaitAny = fast1,fast2,winner
    await = expect(awaitAny picks the first to finish, ${winner}, ${fast2})
    cancel = fast1
  ) catch = m (
    await = crash(async tasks, ${m})
  )
  let = caught,no
  try (
    await = fails()
  ) catch = e (
    let = caught,${e}
  )
  await = expect(try/catch gets the thrown message, ${caught}, boom)
  let = cleaned,no
  try (
    throw = x
  ) catch = e2 (
    let = cleaned,half
  ) finally (
    let = cleaned,yes
  )
  await = expect(finally always runs, ${cleaned}, yes)
  let = timedOut,no
  try (
    timeout = 100 (
      delay = 1500
    )
  ) catch = e3 (
    let = timedOut,yes
  )
  await = expect(timeout block raises an error, ${timedOut}, yes)
  let = cancelled,no
  start = slow(3000, never) as victim
  cancel = victim
  try (
    await = victim
  ) catch = e4 (
    let = cancelled,yes
  )
  await = expect(cancel stops a task, ${cancelled}, yes)
  let = sum,0
  for = n in [1,2,3,4] (
    math = add,${sum},${n},sum
  )
  await = expect(for loop, ${sum}, 10)
)

# ---------- 6. background worker ----------

async = bump() (
  math = add,${t_ticks},1,t_ticks
)

async = testWorker() (
  try (
    set = t_ticks,0
    workerEvery = selftestWorker,50,bump()
    delay = 700
    workerStop = selftestWorker
    if = ${t_ticks} >= 3 (
      math = add,${passed},1,passed
      append = report,[PASS] workerEvery ran ${t_ticks} times on a background thread ·
    ) else (
      math = add,${failed},1,failed
      append = report,[FAIL] workerEvery ran only ${t_ticks} times ·
    )
  ) catch = m (
    await = crash(worker, ${m})
  )
)

# ---------- 7. TCP and UDP on localhost ----------

async = echoHandler(conn, remote) (
  try (
    while = true (
      tcpReadLine = conn,line
      tcpSendLine = conn,echo ${line}
    )
  ) catch = gone (
  ) finally (
    tcpClose = conn
  )
)

async = testTcp() (
  try (
    tcpListen = selftestServer,0,echoHandler
    tcpPort = selftestServer,t_port
    tcpConnect = selftestClient,127.0.0.1,${t_port},3000
    tcpSendLine = selftestClient,hi
    let = answer,
    tcpReadLine = selftestClient,answer,3000
    tcpClose = selftestClient
    tcpStop = selftestServer
    await = expect(tcp echo over loopback, ${answer}, echo hi)
  ) catch = m (
    await = crash(tcp, ${m})
  )
)

async = testUdp() (
  try (
    let = port,
    let = text,
    let = from,
    udpBind = selftestRx,0
    tcpPort = selftestRx,port
    udpSend = selftestTx,127.0.0.1,${port},hello udp
    udpReceive = selftestRx,text,from,2000
    udpClose = selftestRx
    udpClose = selftestTx
    await = expect(udp datagram over loopback, ${text}, hello udp)
  ) catch = m (
    await = crash(udp, ${m})
  )
)

# ---------- 8. HTTP (needs internet; offline = SKIP) ----------

async = testHttp() (
  try (
    timeout = 8000 (
      httpGet = https://example.com,t_http
    )
    if = ${t_http} contains Example (
      math = add,${passed},1,passed
      append = report,[PASS] httpGet downloaded a page without freezing the window ·
    ) else (
      math = add,${failed},1,failed
      append = report,[FAIL] httpGet returned something unexpected ·
    )
  ) catch = m (
    append = report,[SKIP] httpGet (no internet?): ${m} ·
  )
)

# ---------- run everything ----------

async = runAll() (
  if = ${running} == true (
    return = busy
  )
  set = running,true
  set = report,
  set = passed,0
  set = failed,0
  set = summary,Running...
  await = testState()
  await = testCollections()
  await = testFiles()
  await = testDatabase()
  await = testAsync()
  await = testWorker()
  await = testTcp()
  await = testUdp()
  await = testHttp()
  if = ${failed} == 0 (
    set = summary,ALL ${passed} CHECKS PASSED
  ) else (
    set = summary,${failed} CHECK(S) FAILED, ${passed} passed - see the list below
  )
  set = running,false
)

group = card (
  layout = vertical
  text.headline = TXL SelfTest
  text = Click the button. It takes about 5 seconds and the window stays responsive.
  button = Run all tests
  action = runAll()
  text = Result:
  text = Not run yet
  bind = summary
)

group = card (
  layout = vertical
  text = Details:
  text = Nothing yet
  bind = report
)
