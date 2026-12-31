const fs = require('fs');
const path = require('path');
const lines = [
 '; Auralis virtual stereo cable. Microsoft SysVAD derived, MIT.',
 '[Version]', 'Signature="$Windows NT$"', 'Class=MEDIA',
 'ClassGUID={4d36e96c-e325-11ce-bfc1-08002be10318}',
 'Provider=%Provider%', 'DriverVer=12/30/2026,0.3.4.0',
 'CatalogFile=AuralisCable.cat', 'PnpLockDown=1', '',
 '[Manufacturer]', '%Provider%=Auralis,NTamd64.10.0...19041', '',
 '[Auralis.NTamd64.10.0...19041]'
];
for (const role of ['Input','Bus']) for (let n=1;n<=10;n++) {
 const id=role+String(n).padStart(2,'0');
 lines.push('%'+id+'.Desc%='+id+',ROOT\\AuralisCable_'+id);
}
lines.push('', '[DestinationDirs]', 'Auralis.Copy=13', '',
 '[SourceDisksNames]', '1=%Disk%,,,', '', '[SourceDisksFiles]', 'AuralisCable.sys=1', '',
 '[Auralis.Copy]', 'AuralisCable.sys', '', '[Auralis.DeviceReg]',
 'HKR,,AssociatedFilters,,"wdmaud"', 'HKR,,Driver,,AuralisCable.sys',
 'HKR,Drivers,SubClasses,,"wave,mixer"',
 'HKR,Drivers\\wave\\wdmaud.drv,Driver,,wdmaud.drv',
 'HKR,Drivers\\mixer\\wdmaud.drv,Driver,,wdmaud.drv',
 '; Per-device software keys resolve the bridge pin names on Windows 10 1809+.',
 'HKR,MediaCategories\\%RenderPinName%,Name,,%PlaybackName%',
 'HKR,MediaCategories\\%CapturePinName%,Name,,%RecordingName%', '',
 '[Auralis.Service]', 'DisplayName=%Service%', 'ServiceType=1', 'StartType=3',
 'ErrorControl=1', 'ServiceBinary=%13%\\AuralisCable.sys', '',
 '[Auralis.Hardware]', 'HKR,,DeviceType,0x10001,0x1d',
 'HKR,,Security,,"D:P(A;;GA;;;SY)(A;;GRGWGX;;;BA)(A;;GRGWGX;;;WD)(A;;GRGWGX;;;RC)"', '',
 '[Auralis.Wdf]', 'KmdfLibraryVersion=1.15', '');
for (const role of ['Input','Bus']) for (let n=1;n<=10;n++) {
 const id=role+String(n).padStart(2,'0');
 lines.push('['+id+'.NT]', 'Include=ks.inf,wdmaudio.inf',
 'Needs=KS.Registration,WDMAUDIO.Registration', 'CopyFiles=Auralis.Copy',
 'AddReg=Auralis.DeviceReg,'+id+'.Identity', '',
 '['+id+'.Identity]',
 'HKR,,AuralisRole,0x10001,'+(role==='Input'?1:2),
 'HKR,,AuralisIndex,0x10001,'+n, '',
 '['+id+'.NT.Services]', 'AddService=AuralisCable,0x00000002,Auralis.Service', '',
 '['+id+'.NT.HW]', 'AddReg=Auralis.Hardware', '',
 '['+id+'.NT.Wdf]', 'KmdfService=AuralisCable,Auralis.Wdf', '',
 '['+id+'.NT.Interfaces]');
 const render=role==='Input';
 const direction=render?'Render':'Capture';
 const wave=render?'WaveHdmi':'WaveMicIn';
 const topologyName=render?'TopologyHdmi':'TopologyMicIn';
 lines.push('AddInterface=%Audio%,'+wave+','+id+'.'+direction,
  'AddInterface=%Realtime%,'+wave+','+id+'.'+direction,
  'AddInterface=%'+direction+'%,'+wave+','+id+'.'+direction,
  'AddInterface=%Audio%,'+topologyName+','+id+'.Topology'+direction,
  'AddInterface=%Topology%,'+topologyName+','+id+'.Topology'+direction, '');
 for (const kind of [direction,'Topology'+direction]) {
  const topology=kind.startsWith('Topology');
  lines.push('['+id+'.'+kind+']', 'AddReg='+id+'.'+kind+'.Reg', '',
   '['+id+'.'+kind+'.Reg]', 'HKR,,CLSID,,%Proxy%',
   'HKR,,FriendlyName,,%'+id+'.Desc%');
  if(topology) lines.push('HKR,EP\\0,%Association%,,%AnyNode%',
    'HKR,EP\\0,%EventDriven%,0x10001,1');
  lines.push('');
 }
}
lines.push('[Strings]', 'Provider="Auralis Audio"', 'Disk="Auralis virtual audio driver"',
 'Service="Auralis Virtual Audio Cable"',
 'Proxy="{17CCA71B-ECD7-11D0-B908-00A0C9223196}"',
 'Audio="{6994AD04-93EF-11D0-A3CC-00A0C9223196}"',
 'Render="{65E8773E-8F56-11D0-A3B9-00A0C9223196}"',
 'Capture="{65E8773D-8F56-11D0-A3B9-00A0C9223196}"',
 'Realtime="{EB115FFC-10C8-4964-831D-6DCB02E6F23F}"',
 'Topology="{DDA54A40-1E4C-11D1-A050-405705C10000}"',
 'AnyNode="{00000000-0000-0000-0000-000000000000}"',
 'RenderPinName="{6607B21E-FEC5-4EF6-AC99-37D9CB763510}"',
 'CapturePinName="{D48DEB08-FD1C-4D1E-B821-9064D49AE96E}"',
 'PlaybackName="播放"',
 'RecordingName="录音"',
 'Association="{1DA5D803-D492-4EDD-8C23-E0C0FFEE7F0E},2"',
 'EventDriven="{1DA5D803-D492-4EDD-8C23-E0C0FFEE7F0E},7"');
for (const role of ['Input','Bus']) for(let n=1;n<=10;n++) {
 const num=String(n).padStart(2,'0');
 lines.push(role+num+'.Desc="虚拟'+(role==='Input'?'输入':'总线')+' '+n+'"');
}
fs.mkdirSync(path.join(__dirname,'package'),{recursive:true});
// INF files containing non-ASCII characters must use UTF-16LE with a BOM.
fs.writeFileSync(path.join(__dirname,'package/AuralisCable.inf'), '\uFEFF'+lines.join('\r\n')+'\r\n', 'utf16le');
console.log('Generated 20 Chinese-named Auralis driver models (UTF-16LE).');
