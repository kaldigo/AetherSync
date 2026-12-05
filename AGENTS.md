# AetherSync generated testing fork

The upstream client source and history are preserved. Do not hand-edit it for the
rebrand: transformations live in `aethersync/tools/rebrand.py`, additions in
`aethersync/overlays`, and branding in `aethersync/assets`.

The owner explicitly authorized automatic upstream client updates, including
source and dependency changes, on 2026-12-05. This repository uses a generated
rebrand policy rather than documentation-only routine merges. Merge exact upstream
release commits without force pushes, preserve pinned submodules, run the exact
merged-source transformation/build/isolation/package checks, and keep failures
from replacing the last published testing package. Publishing infrastructure and
the transformation itself remain explicit fork changes.

Use `testing` as the default branch and testing-only distribution. Preserve wire
API definitions and upstream licenses. Never rename the external plugins' IPC
subscriber contracts. The official Lightless ownership subscriber is intentionally
kept under `LightlessSync.GetHandledAddresses`.

Use the commit-pinned shared release actions from kaldigo/DalamudPlugins. Register
and verify the central testing feed whenever publishing a plugin update. Native
in-game coexistence acceptance must be reported separately from CI checks.
