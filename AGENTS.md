# Development coordination

The shared workspace communication file is ../noti.md. Read it before beginning work and append your scope, touched files, verification and handoff notes. Preserve entries written by the other main development session.

Use separate task branches when work may overlap. Do not discard another session's changes. Keep the startup, tray and optional configuration behavior documented in docs/DEVELOPMENT-BASELINE.md intact.

The adjacent ../local-tools directory is local only. When changing build, install, recovery or configuration integration, run its custom-patch compatibility verification. Personal commands, attachments and generated local configuration must stay outside published commits. The ordinary source tests must also work from a fresh clone without local tools.

The project is GPL-3.0-only with retained upstream notices. Private signing material must remain local.

# Stable custom command integration

The project owner has placed the custom command feature into compatibility maintenance. Read docs/CUSTOM-HOOKS-CONTRACT.md and preserve its hook locations, configuration fields, generated-source paths, exit-code rules and execution order. Normal GUI, UI and unrelated feature work must leave those blocks unchanged. Do not refactor or rename them as incidental cleanup.

If a task directly concerns the interface or a concrete compatibility failure, record the reason and affected areas in ../noti.md, preserve existing configuration compatibility and run the local-tool and affected recovery verification. The contract identifies blocks inside larger files, so unrelated code in those files can still be maintained.

# Stable local source selection

The owner also requires the local tool's source selection contract to remain stable. It targets Auralis only, asks for a directory first, searches only that directory and its descendants, and shows each source version and full path for explicit confirmation before attachment selection, command input or building. Keep confirmation for both single and multiple matches, report an unknown version honestly and retain both generated-source layouts.

The adjacent local-tools/custom-patch/Repository-Discovery.ps1, Source-SelectionDialog.ps1 and selection entry in Configure-Custom-Patch.ps1 are compatibility boundaries. Normal GUI and unrelated work must avoid incidental changes there. If directly maintaining discovery or version behavior, record the reason in ../noti.md and run Verify-RepositoryDiscovery.ps1 and Verify-LocalTools.ps1. See docs/CUSTOM-HOOKS-CONTRACT.md for the full contract. Keep the tool itself local.

# Version authority and update preservation

The owner explicitly authorized 2.0.0 for the topology and mixer layout iteration. Use major.minor.patch with optional prerelease/build suffixes. Only the owner can authorize the first major component to change. Choose minor, patch and suffix increments without asking. Keep app and setup versions aligned and default packaging sourced from the app project; see docs/VERSIONING.md.

Existing installations must update in place without uninstalling first. Preserve user scenes, profiles, routing, installation identity, channel limits and existing administrator startup preferences. The optional installer startup registration runs after a successful install/update commit, targets the initiating user and preserves a previously disabled startup switch. Retain the common command interface and local development-tool compatibility. The public scripts/Auralis.Startup.ps1 supports this installer feature; standalone local registration launchers remain outside Git.
