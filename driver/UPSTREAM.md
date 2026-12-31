# Driver provenance

The source in src/ derives from Microsoft's Windows-driver-samples SysVAD sample, MIT licensed.

Repository: https://github.com/microsoft/Windows-driver-samples

Pinned commit: bc620750290b6bd463a8168ade5e54255ab9cac7.

The Microsoft license is preserved in LICENSE.microsoft and original source copyright notices are retained. Auralis changes select one render/capture pair per adapter, advertise192 exact PCM/float formats through8channels384kHz32bit, replace sample tones and audio file recording with a per-adapter resident PCM ring, enforce a shared format lease, support multiple adapter instances, and quiesce stream callbacks before destroying dependencies.

The editable and buildable source is maintained in src/. The sparse pinned checkout in upstream/ is reference material and is not a build dependency. Generate-Inf.cjs generates the20 explicit Input01–10/Bus01–10 installation models; Generate-Formats.cjs generates the native format tables.

The kernel transport is experimental until installed and exercised in a dedicated Windows test environment. Compilation and user-mode ring tests do not establish timing, device restart, sleep/wake, multi-device stability, or HVCI/HLK compliance.
