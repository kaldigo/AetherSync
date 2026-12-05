# AetherSync generated fork

The upstream client source and history are preserved. Do not hand-edit it for the
rebrand: transformations live in `aethersync/tools/rebrand.py`, additions in
`aethersync/overlays`, and branding in `aethersync/assets`.

The owner explicitly authorized automatic upstream client updates, including
source and dependency changes, on 2026-12-05. This repository uses a generated
rebrand policy rather than documentation-only routine merges. Merge exact upstream
release commits without force pushes, preserve pinned submodules, run the exact
merged-source transformation/build/isolation/package checks, and keep failures
from replacing the last published package. Publishing infrastructure and
the transformation itself remain explicit fork changes.

The owner explicitly authorized stable distribution on 2026-12-05. Keep `testing`
as the source default branch; its name does not determine the installation channel.
Publish normal stable packages and GitHub releases, including automatic upstream
updates. Preserve wire
API definitions and upstream licenses. Never rename the external plugins' IPC
subscriber contracts. The official Lightless ownership subscriber is intentionally
kept under `LightlessSync.GetHandledAddresses`.

Use the commit-pinned shared release actions from kaldigo/DalamudPlugins. Register
and verify the central stable feed whenever publishing a plugin update. Native
in-game coexistence acceptance must be reported separately from CI checks.
