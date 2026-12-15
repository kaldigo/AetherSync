# Two-client appearance diagnostics

Use local builds containing the trace hooks. No server change is required.
Tracing is optional and never exchanges log files. The following behaviour runs even
when logging is disabled.

* For live player captures AetherSync checks the optional framework-thread
  `Aetherform.GetSyncRevision.V1` IPC before and after resource collection. A negative
  value means busy. Zero means conventional capture. A changed revision retries capture.
  After eight seconds continuously busy the client falls back until AF is ready.
* Changes to the skin shader, bone deformation, skeleton or physics request a hard redraw.
  Only a later event for the same actor after mutation can suppress the request.
* After a hard redraw the receiver verifies mapped player models and rig or shader files.
  One corrective redraw is allowed per application if two samples two frames apart
  report the same conflicting binding. Missing, ambiguous and swapped resources
  cannot trigger it. Look for `verify` and `corrective-redraw` in the receiver log.

## Capture

On both PCs create the opt-in marker in PowerShell before loading the plugins.

```powershell
$trace = Join-Path $env:APPDATA 'XIVLauncher\pluginConfigs\AetherAppearanceTrace'
New-Item -ItemType Directory -Path $trace -Force | Out-Null
New-Item -ItemType File -Path (Join-Path $trace 'enabled') -Force | Out-Null
```

Reload AetherSync on both clients and Aetherform on the sender. Start with the pair visible
and wait for the initial appearance. Change one thing at a time. Record the time of the
change and any visual defect. Pause before a manual redraw or outfit swap and record its time
separately. Try a shader-only edit, a body change with gloves equipped and a Customize+
profile change in separate captures. Compare a first encounter and a repeat encounter.

Remove the marker on both PCs and reload the plugins to stop recording.

```powershell
Remove-Item -LiteralPath (Join-Path $trace 'enabled')
```

The plugins sample the marker once on first use. Each produces a local JSONL file
named by plugin, process and random session. Allow writes to settle before closing.
Files remain until manually deleted. Each session stops after approximately 32 MiB.
The queue holds 512 events. A nonzero `lost` count or `limit` means repeat the test.
A crash or I/O failure can truncate a file. Trace only short sessions. Game paths,
content hashes, actor indices and timing can identify mods and activity for other visible pairs.
Keep the logs private. Local file paths, collection IDs and profile contents are fingerprinted.
No credentials, player names or raw profile bodies are requested by the trace.

## Compare

Run from the AetherSyncClient repository with Python 3.10 or later, passing the sender's
Aetherform file, sender's AetherSync file and receiver's AetherSync file in that order.

```powershell
python aethersync/tools/compare_appearance.py af.jsonl send.jsonl receive.jsonl
python aethersync/tools/compare_appearance.py af.jsonl send.jsonl receive.jsonl --operation <receiver-uuid>
```

The default is the last receiver `desired` operation across all visible pairs. Use
`--operation` to select an earlier one. Compare the manifest and field digests on the
`outbound`, `inbound` and `desired` rows. A manifest identifies the full normalized
player resource projection, including swaps, even for a sparse send. It is not a unique
message ID. Separate digests cover Glamourer, Customize+ and manipulation data.
The sender's `sent` result records transport success. The receiver's `inbound` records
the merged state before local policy. The receiver can buffer, ignore, alter or supersede it.

Use `seq` within one file and UTC between plugins on the same machine. The comparison
uses the last preceding player capture and most recent observed player collection as clues.
An earlier reused capture, a preview, competing overrides or an unused body variant can
explain differences. Repeated manifests are reported as ambiguous. Never infer a lost transfer
solely from an unmatched fingerprint.

| Evidence | Interpretation |
|---|---|
| AF `published`, `removed`, `readiness`, `appearance-job`, `refit-selected`, `refit-settings` | Reconstruct layer changes per collection, pending work and selected refits. AF publication lists candidate paths, including unused variants. |
| Sender `observed` and `capture` | Compare local tokens with AF. A missing path may be unrequested or overridden. An omitted hash indicates a capture failure. |
| `upload`, `upload-filter`, `outbound`, `sent` | Check hash verification results, exclusions and transport. Already verified files can skip upload. |
| `inbound`, `desired`, `progress`, `download`, `download-result`, `blocked` | Follow each receiver operation. Resolved before download indicates local availability. Managed paths can include derived assets. |
| `collection`, `customize-profile`, `customization` | Check prepared mappings and IPC results. Match profile digest and actor index. |
| `baseline`, `redraw-event`, `decision`, `hard-check`, `hard-request` | Compare sequence numbers for the actor index against mutation timing. An index can be reused. |
| `readback`, `settlement`, `end` | Check Penumbra's immediate resource view, commit and cancellation. Invalid readbacks are inconclusive. |

Readback is an extra Penumbra query while enabled. It can affect timing, and late loading,
file swaps, optimisation and game defaults can legitimately change the observed map.
It checks path identity, not bytes in memory or rendered pixels. Compare a failure with a
successful repeat before drawing conclusions. No automated live two-client checks run here.

Run the comparison tests with `python aethersync/tools/test_compare_appearance.py`.
