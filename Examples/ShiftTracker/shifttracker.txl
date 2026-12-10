# ShiftTracker library: import = shifttracker  (copy this file next to your main.txl or into lib/)
# Reads a coloured marker from a camera frame and turns it into a gear (1..N or N = neutral).
#
#   stSetup(gears)            create tracker "gear" with features x,y,size (mode v2)
#   stTrain(g)                record 30 samples for gear g (marker must be in that position)
#   stProcess(frame)          call this from camStart: find marker, feed the tracker
#   stSave(file) / stLoad(file)  keep the training between runs
#
# Declare these states in your main.txl (modules cannot own state):
#   state = stGear: N
#   state = stStatus: idle
#   state = stArea: 0
#   state = stX: 0
#   state = stY: 0
#   state = stHue: 0
#   state = stSat: 0
#   state = stVal: 0
#   state = stTol: 0
#
# Modes: v1 = tap the key once per gear change, v2 = hold the key while in the gear, hold = keep last gear.


async = stSetup(mode) (
  shiftNew = gear, mode
  shiftFeatures = gear, x, y, size
  shiftSet = gear, smooth, 0.4
  shiftSet = gear, confirm, 3
  shiftSet = gear, lostFrames, 10
)

async = stFindColor(frame) (
  cvAutoColor = frame, 0, 0, 0, 0, stHue, stSat, stVal, stTol
)

async = stTrain(g) (
  shiftRecord = gear, g, 30, 5000
)

async = stProcess(frame) (
  cvToHsv = frame, hsv
  cvColorMask = hsv, mask, stHue, stSat, stVal, stTol
  cvMoments = mask, stArea, stX, stY
  if = stArea > 30 (
    shiftFeed = gear, stX, stY, stArea
  ) else (
    shiftLost = gear
  )
  shiftGear = gear, stGear
  shiftStatus = gear, stStatus
)

async = stSave(file) (
  shiftExport = gear, data
  fileWrite = file, data
)

async = stLoad(file) (
  fileRead = file, data
  shiftImport = gear, data
)
