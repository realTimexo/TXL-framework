'use strict';
// Installs the .NET global tool Txl.Cli (the real compiler). Never fails the npm install: it prints what to do instead.
const { spawnSync } = require('child_process');
const path = require('path');
const os = require('os');

const toolDir = path.join(os.homedir(), '.dotnet', 'tools');
const tool = path.join(toolDir, process.platform === 'win32' ? 'txl.exe' : 'txl');
const run = (cmd, args) => spawnSync(cmd, args, { stdio: 'inherit', shell: false });
const quiet = (cmd, args) => spawnSync(cmd, args, { encoding: 'utf8', shell: false });

const dotnet = quiet('dotnet', ['--list-sdks']);
if (dotnet.error || dotnet.status !== 0 || !/^9\./m.test(dotnet.stdout || '')) {
  console.log('\nTXL needs the .NET 9 SDK. Install it from https://dotnet.microsoft.com/download/dotnet/9.0');
  console.log('then run:  dotnet tool install -g Txl.Cli');
  console.log('(or use the TXL installer from https://github.com/realTimexo/TXL-framework/releases)\n');
  process.exit(0);
}
const installed = quiet('dotnet', ['tool', 'list', '-g']);
const has = /^txl\.cli\s/im.test(installed.stdout || '');
// Install the exact version this npm package was released with (works for prereleases too).
const version = require('./package.json').version;
const result = run('dotnet', ['tool', has ? 'update' : 'install', '-g', 'Txl.Cli', '--version', version]);
if (result.status !== 0) console.log('\nCould not install Txl.Cli automatically. Run:  dotnet tool install -g Txl.Cli');
else console.log('\nTXL is ready. Open a new terminal and run:  txl --help   (tool folder: ' + toolDir + ')');
