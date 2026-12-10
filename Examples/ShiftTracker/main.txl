# ShiftTracker demo: a coloured marker on your shifter becomes a gear.
# 1) Start camera  2) Pick marker colour  3) Move shifter to a gear, press "Train gear"  4) Press "Output on"
import = shifttracker

state = gearToTrain: 1
state = stGear: N
state = stStatus: idle
state = stArea: 0
state = stX: 0
state = stY: 0
state = stHue: 0
state = stSat: 0
state = stVal: 0
state = stTol: 0
state = camOk: false

async = startCam() (
  camOpen = cam, 0, 640, 480, 60
  camAuto = cam, on
  stSetup(v2)
  shiftMapKey = gear, 1, a
  shiftMapKey = gear, 2, b
  shiftMapKey = gear, 3, c
  shiftMapButton = gear, 4, 1, 1
  camStart = cam, 60, stProcess(F)
  camOk = true
)

async = pickColor() (
  camRead = cam, shot
  stFindColor(shot)
)

async = train() (
  stTrain(gearToTrain)
)

async = outputOn() (
  shiftOutput = gear, on
)
async = outputOff() (
  shiftOutput = gear, off
)

text.headline1 = ShiftTracker
frame = F
text = Gear: {stGear}   Status: {stStatus}   Marker area: {stArea}
text = Marker colour H{stHue} S{stSat} V{stVal} ±{stTol}
button = 1. Start camera
action = startCam()
button = 2. Pick marker colour
action = pickColor()
input = Gear to train (bind = gearToTrain)
button = 3. Train gear
action = train()
button = 4. Output on
action = outputOn()
button = Output off
action = outputOff()
text = ☕ Free & open source: timexo.wuaze.com/coffee
