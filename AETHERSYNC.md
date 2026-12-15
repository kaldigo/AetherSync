# AetherSync

See [two-client appearance diagnostics](aethersync/AppearanceTrace.md) for opt-in
Aetherform tracing, local log comparison and privacy considerations.

A separate, automatically rebuilt Lightless client for `lightless.kaldigo.co.uk`.
Install from kaldigo/DalamudPlugins through the normal plugin installation channel.
Testing builds are not required. Commands are
`/aethersync` and `/aethsync`. The default server uses a personal secret key from
the private server's `account.sh` tool. Official Lightless can remain installed.

Upstream source, ancestry, API contracts and submodule pins are retained. The
repeatable build transformation changes the plugin identity, commands, IPC labels,
Penumbra temporary collection names and Glamourer lock key. Source UI integrations
remain upstream; transformation anchors fail closed if upstream changes them.
The official plugin receives priority for player effects on actors it reports as
handled. Pairing the same actor on both still requires in-game acceptance testing,
including owned objects, redraws, reconnects and disabling either plugin.

Six-hour automatic upstream updates merge the official branch into the testing
fork, build and validate the exact merged commit, and publish immutable stable
packages through the central repository's pinned shared release actions. Upstream
dependencies remain pinned by submodule revisions and package manifests. The
documented ImageSharp 4.1.3 -> 4.1.4 security correction is applied only when needed.
Failed/conflicting updates do not replace the last published package. This is an
owner-authorized automatic rebrand policy, rather than the documentation-only
routine-merge policy used by other forks. The owner authorized stable distribution
on 2026-12-05; automatic updates continue to publish through the stable channel.

The separate Aethersync workspace directory is XIV Sync Manager; it is unrelated
to this plugin and is not modified by the rebrand.

XIV Sync Manager can approve actor handoff through its optional
`XivSyncManager.AllowAetherSyncForActor` call gate. AetherSync 3.3.3.6 and the
updated manager are required together. Without the manager, or when it cannot
confirm the official route is paused and hidden, official Lightless retains priority.
