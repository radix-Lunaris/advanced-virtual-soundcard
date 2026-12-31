// Read-only contract checks: no installation, registry access or signing.
const assert = require('node:assert/strict');
const fs = require('node:fs');
const path = require('node:path');
const driver = path.resolve(__dirname, '..');
let checks = 0;
function check(condition, message) { assert.ok(condition, message); checks++; }
const bytes = fs.readFileSync(path.join(driver, 'package', 'AuralisCable.inf'));
check(bytes[0] === 0xff && bytes[1] === 0xfe, 'Non-ASCII INF must have the UTF-16LE BOM.');
const inf = bytes.subarray(2).toString('utf16le');
check(!inf.includes('\uFFFD'), 'Chinese INF must decode without replacement characters.');
const sections = new Map();
let current;
for (const raw of inf.split(/\r?\n/)) {
  const line = raw.trim();
  if (!line || line.startsWith(';')) continue;
  const header = /^\[([^\]]+)\]$/.exec(line);
  if (header) {
    check(!sections.has(header[1]), 'INF sections must be unique: ' + header[1]);
    sections.set(header[1], current = []);
  } else {
    assert.ok(current, 'INF directive must occur in a section.');
    current.push(line);
  }
}
const strings = Object.fromEntries(sections.get('Strings').map(line => {
  const [, key, value] = /^([^=]+)="([^"]*)"$/.exec(line) || [];
  assert.ok(key, 'String entry must be well-formed: ' + line);
  return [key, value];
}));
const models = [];
for (const [role, chinese] of [['Input', '输入'], ['Bus', '总线']]) {
  for (let index = 1; index <= 10; index++) {
    const id = role + String(index).padStart(2, '0');
    models.push('%' + id + '.Desc%=' + id + ',ROOT\\AuralisCable_' + id);
    check(strings[id + '.Desc'] === '虚拟' + chinese + ' ' + index, id + ' must have the short unpadded Chinese adapter name.');
    check(sections.get(id + '.NT').includes('AddReg=Auralis.DeviceReg,' + id + '.Identity'), id + ' must register pin names and identity under its own software key.');
    const direction = role === 'Input' ? 'Render' : 'Capture';
    const wave = role === 'Input' ? 'WaveHdmi' : 'WaveMicIn';
    const topology = role === 'Input' ? 'TopologyHdmi' : 'TopologyMicIn';
    check(JSON.stringify(sections.get(id + '.Identity')) === JSON.stringify([
      'HKR,,AuralisRole,0x10001,' + (role === 'Input' ? 1 : 2), 'HKR,,AuralisIndex,0x10001,' + index]),
      id + ' must declare exact stable per-device role and index.');
    for (const kind of [direction, 'Topology' + direction]) {
      check(sections.get(id + '.' + kind + '.Reg').includes('HKR,,FriendlyName,,%' + id + '.Desc%'),
        id + ' ' + kind + ' must retain one complete role/index name without duplicated endpoint text.');
    }
    const interfaces = sections.get(id + '.NT.Interfaces');
    check(JSON.stringify(interfaces) === JSON.stringify([
      'AddInterface=%Audio%,' + wave + ',' + id + '.' + direction,
      'AddInterface=%Realtime%,' + wave + ',' + id + '.' + direction,
      'AddInterface=%' + direction + '%,' + wave + ',' + id + '.' + direction,
      'AddInterface=%Audio%,' + topology + ',' + id + '.Topology' + direction,
      'AddInterface=%Topology%,' + topology + ',' + id + '.Topology' + direction]),
      id + ' must expose exactly its public direction and its stable interfaces.');
    const reverse = role === 'Input' ? 'Capture' : 'Render';
    check(!sections.has(id + '.' + reverse) && !sections.has(id + '.Topology' + reverse),
      id + ' must not declare an accidental reverse MMDevice.');
  }
}
check(JSON.stringify(sections.get('Auralis.NTamd64.10.0...19041')) === JSON.stringify(models),
  'All twenty original hardware IDs and model sections must remain unchanged.');
const deviceReg = sections.get('Auralis.DeviceReg');
check(strings.PlaybackName === '播放' && strings.RecordingName === '录音', 'Pin labels must distinguish both flows without repeating the adapter name.');
check(deviceReg.includes('HKR,MediaCategories\\%RenderPinName%,Name,,%PlaybackName%') &&
  deviceReg.includes('HKR,MediaCategories\\%CapturePinName%,Name,,%RecordingName%'),
  'Both bridge pin names must use the device software MediaCategories key.');
const topo = path.join(driver, 'src', 'TabletAudioSample');
const renderTable = fs.readFileSync(path.join(topo, 'hdmitoptable.h'), 'utf8');
const captureTable = fs.readFileSync(path.join(topo, 'micintoptable.h'), 'utf8');
function guidFor(source, name) {
  const match = new RegExp('DEFINE_GUID\\(\\s*' + name + '\\s*,([\\s\\S]*?)\\);').exec(source);
  assert.ok(match, name + ' must be defined.');
  const values = match[1].match(/0x[0-9a-f]+/gi).map(value => Number(value));
  assert.equal(values.length, 11);
  const hex = (n, length) => n.toString(16).padStart(length, '0');
  return ('{' + hex(values[0], 8) + '-' + hex(values[1], 4) + '-' + hex(values[2], 4) + '-' +
    values.slice(3, 5).map(n => hex(n, 2)).join('') + '-' + values.slice(5).map(n => hex(n, 2)).join('') + '}').toUpperCase();
}
check(strings.RenderPinName === guidFor(renderTable, 'AURALIS_RENDER_PIN_NAME'), 'INF render pin GUID must match the native descriptor.');
check(strings.CapturePinName === guidFor(captureTable, 'MICIN_CUSTOM_NAME'), 'INF capture pin GUID must match the native descriptor.');
check(/&KSNODETYPE_HDMI_INTERFACE,\s*\/\/ Category\s*&AURALIS_RENDER_PIN_NAME,/.test(renderTable),
  'The custom render name must be attached to the external topology bridge pin.');
check(/&KSNODETYPE_MICROPHONE,\s*\/\/ Category\s*&MICIN_CUSTOM_NAME,/.test(captureTable),
  'The capture name must remain attached to its external topology bridge pin.');
for (const name of ['hdmitoptable.h', 'hdmitopo.h', 'hdmitopo.cpp']) {
  const source = fs.readFileSync(path.join(topo, name), 'utf8');
  check(!source.includes('KSPROPERTY_JACK_SINK_INFO') && !source.includes('PropertyHandlerJackSinkInfo') && !source.includes('SinkDescription Sample'),
    'Virtual cable must not expose the physical display sink sample: ' + name);
}
const args = process.argv.slice(2);
if (args.length) {
  assert.ok(args.length === 2 && args[0] === '--binary', 'Usage: endpoint_names_test.cjs [--binary <built SYS>]');
  const binary = fs.readFileSync(path.resolve(args[1]));
  check(!binary.includes(Buffer.from('SinkDescription Sample', 'utf16le')), 'Built SYS must not contain the old UTF-16 sample sink name.');
  check(!binary.includes(Buffer.from('SinkDescription Sample', 'ascii')), 'Built SYS must not contain the old ASCII sample sink name.');
}
console.log(JSON.stringify({ success: true, checks, installed: false, registryChanged: false, signed: false }));
